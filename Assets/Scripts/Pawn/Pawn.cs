using System;
using System.Collections;
using System.Collections.Generic;
using FishNet.CodeGenerating;
using FishNet.Connection;
using FishNet.Managing.Timing;
using FishNet.Object;
using FishNet.Object.Synchronizing;
using UnityEngine;
using UnityEngine.Serialization;

/// <summary>
/// All data and logic for Pawns besides input.
/// </summary>
public class Pawn : NetworkBehaviour
{
    public readonly SyncVar<NetworkPlayer> ControllingPlayer = new();

    [SerializeField] private CharacterController controller;

    [Header("Health")]

    [AllowMutableSyncType]
    public SyncVar<int> CurrentHealth = new(1, new SyncTypeSettings(WritePermission.ServerOnly));

    [AllowMutableSyncType]
    public SyncVar<int> MaxHealth = new(21, new SyncTypeSettings(WritePermission.ServerOnly));

    [Tooltip("When enabled, this pawn regenerates health at Health Regen Per Second without needing an upgrade.")]
    [SerializeField] private bool enableHealthRegen;

    [Tooltip("Health per second regenerated when Enable Health Regen is checked.")]
    [Min(0)]
    [SerializeField] private float healthRegenPerSecond = 3f;

    [Tooltip("Seconds without taking damage before health regeneration starts.")]
    [FormerlySerializedAs("regenDelay")]
    [Min(0)]
    [SerializeField] private float healthRegenDelay = 3f;

    [Header("Weapon")]

    [Tooltip("Spawned into the pawn's slots when it spawns. Either may be empty. The primary is in hand if there is one.")]
    [SerializeField] private Weapon startingPrimaryWeapon;

    [SerializeField] private Weapon startingSecondaryWeapon;

    [Tooltip("Where a held weapon's origin (the top of its grip) goes. Both slots hold here; the stowed one is hidden.")]
    [FormerlySerializedAs("primaryHoldPoint")]
    [SerializeField] private Transform holdPoint;

    [Tooltip("Scrolling counts as a new weapon switch only after this many seconds without scrolling, " +
             "since one flick of a wheel or trackpad scrolls for many frames.")]
    [SerializeField] private float scrollSwitchPause = 0.15f;

    [Tooltip("How far ahead of the camera a weapon can be picked up or a chest opened.")]
    [SerializeField] private float pickupRange = 3f;

    [Header("Interaction")]

    [Tooltip("Layers the interact raycast hits: weapons, chests, and the geometry that hides them.")]
    [SerializeField] private LayerMask pickupLayers;

    [Header("Movement")]

    [SerializeField] private MovementConfig config = MovementConfig.Default;

    [Header("Rotation")]
    [SerializeField] private Transform characterControllerTransform;
    
    [SerializeField] Transform cameraTransform;
    private Camera PawnCamera => cameraTransform.GetComponent<Camera>();

    [Header("Viewmodel Lag")]

    [Tooltip("Shifts the held weapon opposite to camera turns, like Half-Life 2's CalcViewModelLag.")]
    [SerializeField] private bool enableViewmodelLag = true;

    [Tooltip("How fast the lagged facing vector catches up to the camera (1/s). HL2 uses 5.")]
    [Min(0f)]
    [SerializeField] private float viewmodelLagSpeed = 5f;

    [Tooltip("Maximum angle (degrees) the lagged facing can trail behind the camera. Prevents fast spins from lapping the lag vector.")]
    [Range(0f, 89f)]
    [SerializeField] private float viewmodelMaxLagAngle = 30f;

    [Tooltip("Meters of viewmodel offset per unit of facing lag. HL2's 5 HU is ~0.14 m at 2/72 m/HU.")]
    [Min(0f)]
    [SerializeField] private float viewmodelLagScale = 0.14f;

    [Tooltip("Meters the viewmodel dips downward when jumping. 0 disables.")]
    [Min(0f)]
    [SerializeField] private float viewmodelJumpOffset = 0.04f;

    [Tooltip("Meters the viewmodel pushes upward when landing. 0 disables.")]
    [Min(0f)]
    [SerializeField] private float viewmodelLandOffset = 0.04f;

    [Tooltip("How quickly the jump/land viewmodel nudge peaks and settles back to rest (1/s).")]
    [Min(0f)]
    [SerializeField] private float viewmodelJumpLandSpeed = 12f;

    // VFX events (predicted client-side)
    public event Action<DamageInfo> OnDamageTaken;
    public event Action<DamageInfo> OnDeath;

    private bool _isReceivingUserInput;
    private float _horizontalRotation = 0f;
    private float _verticalRotation = 0f;
    private bool _isPaused = false;
    // Server only: this life's despawn has dropped its weapons (see OnDespawnServer).
    private bool _despawnHandled;
    // Knockback received since the last movement tick, consumed by MovementProcessor as one impulse. Owner only.
    private Vector3 _pendingImpulse;
    // Movement runs in fixed ticks of config.TickInterval, as HL2's does. Owner only.
    private MovementState _movement;

    /// <summary>Suit power (shown as "Energy") from 0 to 1. Only meaningful on the owner, which runs movement.</summary>
    public float SuitPowerFraction => _movement.SuitPower / MovementConfig.MaxSuitPower;
    private CharacterControllerBody _body;
    private float _tickAccumulator;
    // Jump was pressed since the last tick, so a tap between two ticks still jumps.
    private bool _jumpLatched;
    private bool _jumpPressedLatched;
    // Feet and eye height before and after the last tick, to draw the camera between them.
    private Vector3 _previousFeet;
    private Vector3 _currentFeet;
    private float _previousEyeHeight;
    private float _currentEyeHeight;
    // Follow each weapon's synced hold; see Weapon.ApplyHold.
    private Weapon _primaryWeapon;
    private Weapon _secondaryWeapon;
    // Which slot is in hand. The owner decides, client-authoritative like firing, and keeps its own copy
    // in _ownerHeldSlot; the server carries it to everyone else in _syncedHeldSlot.
    private readonly SyncVar<Weapon.Slot> _syncedHeldSlot =
        new(Weapon.Slot.Primary, new SyncTypeSettings(WritePermission.ServerOnly));
    private Weapon.Slot _ownerHeldSlot = Weapon.Slot.Primary;
    // Whether the trigger is held. Owner updates immediately; server carries transitions to everyone else.
    private readonly SyncVar<bool> _syncedIsFiring =
        new(false, new SyncTypeSettings(WritePermission.ServerOnly));
    private bool _ownerIsFiring;

    /// <summary>Whether this pawn is currently holding its fire trigger.</summary>
    public bool IsFiring => IsOwner ? _ownerIsFiring : _syncedIsFiring.Value;
    // The free weapon this pawn's owner asked to pick up; it goes in hand when its hold arrives. Owner only.
    private Weapon _pendingPickup;
    private float _lastScrollAt = float.NegativeInfinity;
    // What the local player is aiming at to interact with. Compared by reference: a despawned target still differs from null.
    private Component _interactTarget;
    // Viewmodel lag & jump/land state. Local player only.
    private Vector3 _holdPointRestLocalPosition;
    private Vector3 _viewmodelLastFacing;
    private bool _hasViewmodelLastFacing;
    private float _viewmodelVerticalOffset;
    private float _viewmodelVerticalVelocity;
    private float _viewmodelVerticalTarget;

    /// <summary>The center of the pawn's body, in world space.</summary>
    public Vector3 Center => controller.transform.TransformPoint(controller.center);

    // --------------------- API - HEALTH ---------------------------

    public void TakeDamage(DamageInfo damageInfo)
    {
        if (CurrentHealth.Value <= 0) return;

        OnDamageTaken?.Invoke(damageInfo);

        if (!IsServerInitialized)
            return;

        if (damageInfo.Amount > 0)
        {
            int prevHealth = CurrentHealth.Value;
            CurrentHealth.Value = Mathf.Max(0, prevHealth - damageInfo.Amount);
            _lastDamagedAt = Time.time;
            _regenProgress = 0f;
            GameEventStream.RecordPawnDamaged(asServer: true, ObjectId, Owner.IsLocalClient, damageInfo.Amount, prevHealth, CurrentHealth.Value, damageInfo.HitPoint);
        }

        if (CurrentHealth.Value <= 0)
        {
            // Read before OnDeath, which takes the drop off the victim's reported experience.
            _deathDropSize = DeathDropSize();
            GameEventStream.RecordPawnDied(asServer: true, ObjectId, (int)damageInfo.Type, transform.position);
            OnDeath?.Invoke(damageInfo);
            Despawn(DespawnType.Pool);
        }
    }


    // --------------------- EXPERIENCE DROP (stream D: progression) ---------------------

    [Header("Experience drop")]
    [Tooltip("When false, this pawn drops no experience on death (configured per pawn prefab).")]
    [SerializeField] private bool dropExperienceOnDeath = true;
    [Tooltip("Instantiated locally on every client when this pawn dies, not spawned over the network.")]
    [SerializeField] private Pickup experiencePickup;
    [SerializeField] private float experienceLaunchSpeed = 15f;

    // Server only: the death drop, read before the server takes it off the victim's reported experience.
    private int _deathDropSize;

    private int DeathDropSize()
    {
        NetworkPlayer victim = ControllingPlayer.Value;
        return victim != null ? Levels.DeathDrop(victim.ReportedExperience.Value) : 0;
    }

    /// <summary>
    /// Bursts this pawn's death drop where it died: half its player's experience, at least 15. Every client does this
    /// once, when the dead pawn despawns. Nobody is given the pickups: each client's copies go to whoever comes near
    /// them there, and give experience only on that player's own client. The victim's experience goes down on its own
    /// client (NetworkPlayer), not here.
    /// </summary>
    private void InstantiateExperience(int amount)
    {
        if (!dropExperienceOnDeath || experiencePickup == null) return;

        for (int i = 0; i < amount; i++)
        {
            Vector3 direction = new Vector3(
                UnityEngine.Random.Range(-1f, 1f),
                UnityEngine.Random.Range(0.5f, 1f),
                UnityEngine.Random.Range(-1f, 1f)
            ).normalized;

            Pickup pickup = Instantiate(experiencePickup, Center, Quaternion.LookRotation(direction));
            pickup.Launch(null, experienceLaunchSpeed * direction);
        }
    }


    // --------------------- API - HEAL (stream C: supply pickups) ---------------------

    /// <summary>
    /// Client-authoritative, like ammo and experience: the owner's <see cref="Pickup"/> asks, and the
    /// server trusts it. Clamps to <see cref="MaxHealth"/>.
    /// </summary>
    [ServerRpc]
    public void ServerHeal(int amount)
    {
        if (CurrentHealth.Value <= 0 || amount <= 0) return;

        CurrentHealth.Value = Mathf.Min(CurrentHealth.Value + amount, MaxHealth.Value);
    }


    // --------------------- UPGRADE FIELDS (stream G2: upgrades) ---------------------
    // Written by Upgrade hooks, which the player pushes when it gets this pawn and when it picks one mid-life.
    // Upgrade values start neutral every life (ResetState); the base values are the prefab's.

    /// <summary>Scales max speed on the ground and in the air. Read by the owner, which moves the pawn.</summary>
    [NonSerialized] public float MoveSpeedMultiplier = 1f;

    /// <summary>Health per second once <see cref="healthRegenDelay"/> passes without damage. Read by the server, which ticks it.</summary>
    [NonSerialized] public float RegenPerSecond;

    /// <summary>Scales <see cref="basePickupRadius"/>. Read on every peer, since each one claims its own pickups.</summary>
    [NonSerialized] public float PickupRadiusMultiplier = 1f;

    [Header("Pickups")]
    [Tooltip("A waiting pickup homes in on this pawn once it is this close.")]
    [SerializeField] private float basePickupRadius = 5f;

    /// <summary>How close a waiting <see cref="Pickup"/> has to be to home in on this pawn.</summary>
    public float PickupRadius => basePickupRadius * PickupRadiusMultiplier;


    // --------------------- REGENERATION ---------------------

    // Server only. Health regenerated but not yet added, since health is whole numbers.
    private float _regenProgress;
    // Server only. Time.time of the last damage taken.
    private float _lastDamagedAt = float.NegativeInfinity;

    [Server]
    private void Regenerate(float deltaTime)
    {
        int health = CurrentHealth.Value;
        float regenRate = (enableHealthRegen ? healthRegenPerSecond : 0f) + RegenPerSecond;
        if (regenRate <= 0f || health <= 0 || Time.time - _lastDamagedAt < healthRegenDelay)
            return;

        if (health >= MaxHealth.Value)
        {
            _regenProgress = 0f;
            return;
        }

        _regenProgress += regenRate * deltaTime;
        int whole = Mathf.FloorToInt(_regenProgress);
        if (whole <= 0)
            return;

        _regenProgress -= whole;
        CurrentHealth.Value = Mathf.Min(health + whole, MaxHealth.Value);
    }


    // --------------------- API - KNOCKBACK ---------------------

    /// <summary>
    /// Adds a velocity change (m/s) to this pawn. Called on every peer that resolves the cause
    /// (e.g. an <see cref="Explosion"/>); only the owner moves the pawn, and the client-authoritative
    /// NetworkTransform carries the result to everyone else.
    /// </summary>
    public void ApplyKnockback(Vector3 impulse)
    {
        if (IsOwner)
        {
            _pendingImpulse += impulse;
        }
        else
        {
            // Observers: no-op for now. Step 2 predicts the knockback on the pawn's visuals here.
        }
    }


    // --------------------- API - WEAPONS ---------------------

    /// <summary>The weapon in hand, from whichever slot that is: the only one that fires. Null when that slot is empty.</summary>
    public Weapon PrimaryWeapon => WeaponIn(HeldSlot);

    /// <summary>The weapon in the slot that isn't in hand, or null.</summary>
    public Weapon StowedWeapon => WeaponIn(OtherSlot(HeldSlot));

    /// <summary>Records a weapon in a slot and returns the hold point to parent it to.</summary>
    public Transform Equip(Weapon weapon, Weapon.Slot slot)
    {
        if (slot == Weapon.Slot.Primary)
            _primaryWeapon = weapon;
        else
            _secondaryWeapon = weapon;

        if (IsOwner && weapon == _pendingPickup)
        {
            _pendingPickup = null;
            _ownerHeldSlot = slot;
            weapon.GivePickupAmmo(ControllingPlayer.Value);
        }

        RefreshHeldWeapon();
        return holdPoint;
    }

    /// <summary>Forgets a weapon that left this pawn's hands.</summary>
    public void Release(Weapon weapon)
    {
        if (_primaryWeapon == weapon)
            _primaryWeapon = null;
        if (_secondaryWeapon == weapon)
            _secondaryWeapon = null;

        RefreshHeldWeapon();
    }


    // --------------------- OBJECT CREATION ---------------------

    private void Awake()
    {
        if (holdPoint != null)
            _holdPointRestLocalPosition = holdPoint.localPosition;
    }

    public override void OnStartNetwork()
    {
        base.OnStartNetwork();

        ResetMovement();

        _syncedHeldSlot.OnChange += OnSyncedHeldSlotChanged;

        // Weapons whose holds arrived before this pawn spawned here.
        Weapon.ApplyHoldsFor(this);
    }

    public override void OnStartServer()
    {
        base.OnStartServer();

        _despawnHandled = false;

        _syncedHeldSlot.Value = startingPrimaryWeapon == null && startingSecondaryWeapon != null
            ? Weapon.Slot.Secondary
            : Weapon.Slot.Primary;
        ServerSpawnStartingWeapon(startingPrimaryWeapon, Weapon.Slot.Primary);
        ServerSpawnStartingWeapon(startingSecondaryWeapon, Weapon.Slot.Secondary);
        GameEventStream.RecordPawnSpawned(asServer: true, ObjectId, Owner.IsLocalClient, CurrentHealth.Value, transform.position);
    }

    public override void OnStartClient() 
    {
        base.OnStartClient();

        // The owner takes over the slot the server spawned it holding.
        if (IsOwner)
        {
            _ownerHeldSlot = _syncedHeldSlot.Value;
            RefreshHeldWeapon();
        }

        bool isNotReceivingUserInput = !IsOwner || (IsOwner && ControllingPlayer.Value != null && ControllingPlayer.Value.IsBot);
        _isReceivingUserInput = !isNotReceivingUserInput;
        if (_isReceivingUserInput)
        {
            InputManager.PawnControls.Enable();

            CameraDirector.Request(PawnCamera, CameraDirector.Priority.Pawn);

            // Spawned goes first: the view it brings up subscribes to health during this call.
            NetworkUIEvents.OnLocalPawnSpawned?.Invoke(this);
            CurrentHealth.OnChange += ClientOnHealthChanged;
            NetworkUIEvents.OnLocalHealthChanged?.Invoke(CurrentHealth.Value);
            NetworkUIEvents.OnLocalWeaponsChanged?.Invoke(PrimaryWeapon, StowedWeapon);
        }

        // NetworkTransform's CharacterController configuration disables the CharacterController on observers :/
        // So we're working around that here by adding a CapsuleCollider for client-side collision prediction.
        if (!IsOwner)
        {
            var collider = gameObject.AddComponent<CapsuleCollider>();
            collider.radius = controller.radius;
            collider.height = controller.height;
            collider.center = controller.center;
            collider.includeLayers = controller.includeLayers;
            collider.excludeLayers = controller.excludeLayers;
        }

        LocalUIEvents.OnPause += OnPause;
        LocalUIEvents.OnUnpause += OnUnpause;
        GameEventStream.RecordPawnSpawned(asServer: false, ObjectId, IsOwner, CurrentHealth.Value, transform.position);
    }


    // --------------------- OBJECT DELETION ---------------------

    public override void OnStopNetwork()
    {
        base.OnStopNetwork();

        _syncedHeldSlot.OnChange -= OnSyncedHeldSlotChanged;

        // The pawn may be pooled before its weapons' drops arrive; it never takes a weapon with it.
        if (_primaryWeapon != null)
            _primaryWeapon.DetachFromHolder();
        if (_secondaryWeapon != null)
            _secondaryWeapon.DetachFromHolder();
    }

    public override void OnStopClient()
    {
        base.OnStopClient();

        LocalUIEvents.OnPause -= OnPause;
        LocalUIEvents.OnUnpause -= OnUnpause;
        _isPaused = false;

        // Pooled pawns come back for other players, so this one gives the screen up now.
        CameraDirector.Release(PawnCamera);

        // FishNet sends a despawning object's pending SyncVars before the despawn, so a pawn that died gets here
        // with no health; one despawned for any other reason (match end, new level, its player left) has some.
        // A client's view of the victim's reported experience still predates the death: the server's cut is on
        // another object, sent after the despawn. The host's isn't, so it uses the size the server read.
        if (CurrentHealth.Value <= 0)
            InstantiateExperience(IsServerStarted ? _deathDropSize : DeathDropSize());
        if (_isReceivingUserInput)
        {
            InputManager.PawnControls.Disable();
            CurrentHealth.OnChange -= ClientOnHealthChanged;
            SetInteractTarget(null);
        }
        GameEventStream.RecordPawnDespawned(ObjectId, IsOwner, CurrentHealth.Value, transform.position);
    }

    public override void ResetState(bool asServer)
    {
        base.ResetState(asServer);

        // Pawns are pooled: don't carry knockback or movement into the next life.
        _pendingImpulse = Vector3.zero;
        ResetMovement();
        ResetViewmodelLag();
        _ownerHeldSlot = Weapon.Slot.Primary;
        _ownerIsFiring = false;
        if (asServer)
            _syncedIsFiring.Value = false;
        _pendingPickup = null;
        _lastScrollAt = float.NegativeInfinity;
        _interactTarget = null;
        // Upgrades are applied again to each new life.
        MoveSpeedMultiplier = 1f;
        RegenPerSecond = 0f;
        PickupRadiusMultiplier = 1f;
        _regenProgress = 0f;
        _lastDamagedAt = float.NegativeInfinity;
    }

    // FishNet calls this once per observer, and not only on despawn: also whenever one stops observing, as a client
    // that leaves does. Only a despawn leaves the connection among the observers. That first call comes before
    // FishNet tears the pawn down; OnStopServer comes after, too late to hand off weapon ownership.
    public override void OnDespawnServer(NetworkConnection connection)
    {
        base.OnDespawnServer(connection);

        if (_despawnHandled || !Observers.Contains(connection))
            return;
        _despawnHandled = true;

        // Held weapons drop where they are.
        ServerDropWeapon(_primaryWeapon);
        ServerDropWeapon(_secondaryWeapon);

        // Guard: ControllingPlayer may not be set if the pawn is despawned before initialization.
        if (ControllingPlayer.Value != null)
            ControllingPlayer.Value.ControlledPawn.Value = null;
    }


    // --------------------- TICK ---------------------

    private void Update()
    {
        if (IsServerInitialized)
            Regenerate(Time.deltaTime);

        if (_isReceivingUserInput)
        {
            bool canAttack = false;
            if (InputManager.PawnControls.Pause.WasPressedThisFrame())
            {
                HandlePauseInput();
            }
            else if (!_isPaused && InputManager.PawnControls.Reload.IsPressed())
            {
                HandleReload(TimeManager.GetPreciseTick(TickType.Tick));
            }
            else
            {
                canAttack = !_isPaused;
            }

            if (!_isPaused && InputManager.PawnControls.Interact.WasPressedThisFrame())
                TryInteract();

            SetInteractTarget(_isPaused ? null : FindInteractable());

            if (!_isPaused)
                HandleWeaponSwitchInput();

            // Weapons are ticked every frame, even while attacking is blocked, so they can tell
            // a fresh click from a held button.
            HandleTriggers(canAttack);
        }

        var movementData = GetMovementInputData();

        Rotate(movementData);
        Move(movementData);
        UpdateViewmodelLag(Time.deltaTime);
    }

    // --------------------- NETWORKED HEALTH PROCESSING ---------------------

    private void ClientOnHealthChanged(int prev, int next, bool asServer)
    {
        // A host keeps one copy of the value, so its client-side callback arrives with prev == next.
        // The host reacts to the server-side callback instead; remote clients to the client-side one.
        if (asServer != IsHostStarted) return;

        NetworkUIEvents.OnLocalHealthChanged?.Invoke(next);
        if (next < prev)
        {
            GameEventStream.RecordPawnDamaged(asServer: false, ObjectId, IsOwner, prev - next, prev, next, transform.position);
            NetworkUIEvents.OnLocalDamageTaken?.Invoke(prev - next);
        }
        if (next <= 0)
        {
            GameEventStream.RecordPawnDied(asServer: false, ObjectId, prev, transform.position);
            NetworkUIEvents.OnLocalDeath?.Invoke();
        }
        else if (next > prev)
            NetworkUIEvents.OnLocalHeal?.Invoke(next - prev);
    }


    // --------------------- INPUT PROCESSING ---------------------

    private MovementInputData GetMovementInputData()
    {
        if (!_isReceivingUserInput || _isPaused)
            return new();

        if (TestController.InputActive)
        {
            return new MovementInputData
            {
                Move = TestController.Move,
                Jump = TestController.JumpHeld || TestController.JumpPressedThisFrame,
                JumpPressed = TestController.JumpPressedThisFrame,
            };
        }

        float sensitivity = SettingsManager.Instance.Settings.MouseSensitivity;
        Vector2 rawLook = InputManager.PawnControls.Look.ReadValue<Vector2>();
        Vector2 look = rawLook * sensitivity;

        #if UNITY_WEBGL && !UNITY_EDITOR
            // Mouse-look delta in WebGL is ~an order of magnitude larger than editor/standalone, so scale it down.
            const float webGLLookDivisor = 10f;
            look /= webGLLookDivisor;
        #endif

        return new MovementInputData
        {
            Move = InputManager.PawnControls.Move.ReadValue<Vector2>(),
            Jump = InputManager.PawnControls.Jump.IsPressed() || InputManager.PawnControls.Jump.WasPressedThisFrame(),
            JumpPressed = InputManager.PawnControls.Jump.WasPressedThisFrame(),
            Crouch = InputManager.PawnControls.Crouch.IsPressed(),
            Sprint = InputManager.PawnControls.Sprint.IsPressed(),
            Look = look,
        };
    }

    private void HandlePauseInput()
    {
        if (!_isReceivingUserInput)
            return;

        if (_isPaused)
        {
            LocalUIEvents.OnUnpause?.Invoke();
        }
        else
        {
            LocalUIEvents.OnPause?.Invoke();
        }
    }

    private void OnPause()
    {
        if(_isPaused)
            return;

        _isPaused = true;
        SetIsFiring(false);
        InputManager.PawnControls.Disable();
        // The pause key still closes the menu.
        InputManager.PawnControls.Pause.Enable();
    }

    private void OnUnpause()
    {
        if(!_isPaused)
            return;

        _isPaused = false;
        InputManager.PawnControls.Enable();
    }


    // --------------------- WEAPON ---------------------

    private Weapon.Slot HeldSlot => IsOwner ? _ownerHeldSlot : _syncedHeldSlot.Value;

    private Weapon WeaponIn(Weapon.Slot slot) => slot switch
    {
        Weapon.Slot.Primary => _primaryWeapon,
        Weapon.Slot.Secondary => _secondaryWeapon,
        _ => null,
    };

    private static Weapon.Slot OtherSlot(Weapon.Slot slot) =>
        slot == Weapon.Slot.Primary ? Weapon.Slot.Secondary : Weapon.Slot.Primary;

    /// <summary>Shows the weapon in hand, stows the other, and tells the local player's HUD.</summary>
    private void RefreshHeldWeapon()
    {
        Weapon.Slot held = HeldSlot;
        if (_primaryWeapon != null)
            _primaryWeapon.SetStowed(held != Weapon.Slot.Primary);
        if (_secondaryWeapon != null)
            _secondaryWeapon.SetStowed(held != Weapon.Slot.Secondary);

        if (_isReceivingUserInput)
            NetworkUIEvents.OnLocalWeaponsChanged?.Invoke(PrimaryWeapon, StowedWeapon);
    }

    private void OnSyncedHeldSlotChanged(Weapon.Slot prev, Weapon.Slot next, bool asServer)
    {
        // The owner already shows its own choice.
        if (!IsOwner)
            RefreshHeldWeapon();
    }

    private void HandleTriggers(bool canAttack)
    {
        bool firing;
        bool pressedThisFrame;
        bool releasedThisFrame;
        if (TestController.InputActive)
        {
            firing = canAttack && TestController.AttackHeld;
            pressedThisFrame = canAttack && TestController.AttackPressedThisFrame;
            releasedThisFrame = canAttack && TestController.AttackReleasedThisFrame;
        }
        else
        {
            var attack = InputManager.PawnControls.Attack;
            firing = canAttack && attack.IsPressed();
            pressedThisFrame = canAttack && attack.WasPressedThisFrame();
            releasedThisFrame = canAttack && attack.WasReleasedThisFrame();
        }
        SetIsFiring(firing);

        Weapon held = PrimaryWeapon;
        if (held != null)
            held.TickTrigger(
                this,
                firing,
                pressedThisFrame,
                releasedThisFrame);
    }

    private void SetIsFiring(bool firing)
    {
        if (_ownerIsFiring == firing)
            return;

        _ownerIsFiring = firing;
        if (IsSpawned)
            ServerSetIsFiring(firing);
    }

    [ServerRpc]
    private void ServerSetIsFiring(bool firing)
    {
        _syncedIsFiring.Value = firing;
    }

    private void HandleReload(PreciseTick tick)
    {
        Weapon held = PrimaryWeapon;
        if (held != null)
            held.TryReload(this, tick);
    }

    private void HandleWeaponSwitchInput()
    {
        var controls = InputManager.PawnControls;
        bool switchPressed = controls.Next.WasPressedThisFrame() || controls.Previous.WasPressedThisFrame();

        if (controls.WeaponScroll.ReadValue<float>() != 0f)
        {
            if (Time.time - _lastScrollAt >= scrollSwitchPause)
                switchPressed = true;
            _lastScrollAt = Time.time;
        }

        // With two slots, next and previous are the same switch.
        if (switchPressed && WeaponIn(OtherSlot(HeldSlot)) != null)
            SetHeldSlot(OtherSlot(HeldSlot));
    }

    /// <summary>Owner: switches hands at once, then tells everyone else.</summary>
    private void SetHeldSlot(Weapon.Slot slot)
    {
        _ownerHeldSlot = slot;
        RefreshHeldWeapon();
        ServerSetHeldSlot(slot);
    }

    [ServerRpc]
    private void ServerSetHeldSlot(Weapon.Slot slot)
    {
        if (slot is Weapon.Slot.Primary or Weapon.Slot.Secondary)
            _syncedHeldSlot.Value = slot;
    }

    // --------------------- INTERACTION ---------------------

    /// <summary>The chest or free weapon in front of the camera and within reach, or null.</summary>
    private Component FindInteractable()
    {
        if (!Physics.Raycast(cameraTransform.position, cameraTransform.forward, out RaycastHit hit,
                pickupRange, pickupLayers, QueryTriggerInteraction.Ignore))
            return null;

        if (hit.collider.TryGetComponent(out Chest chest))
            return chest;

        Rigidbody body = hit.collider.attachedRigidbody;
        if (body != null && body.TryGetComponent(out Weapon weapon) && weapon.IsFree)
            return weapon;

        return null;
    }

    /// <summary>Opens the chest or picks up the weapon in front of the camera.</summary>
    private void TryInteract()
    {
        switch (FindInteractable())
        {
            case Chest chest:
                chest.Open(this);
                break;
            case Weapon weapon:
                PickUp(weapon);
                break;
        }
    }

    private void SetInteractTarget(Component target)
    {
        if (ReferenceEquals(target, _interactTarget))
            return;

        _interactTarget = target;
        NetworkUIEvents.OnLocalInteractTargetChanged?.Invoke(target);
    }

    private void PickUp(Weapon weapon)
    {
        // An empty slot first, so no weapon is thrown away; with both full, the one in hand.
        // Either way the new weapon goes in hand, once its hold arrives (see Equip).
        Weapon.Slot slot = _primaryWeapon == null ? Weapon.Slot.Primary
            : _secondaryWeapon == null ? Weapon.Slot.Secondary
            : HeldSlot;
        _pendingPickup = weapon;
        ServerPickUpWeapon(weapon, slot);
    }

    /// <summary>
    /// Client-authoritative: the server trusts that the weapon was in reach and the owner's choice of slot.
    /// A weapon already in that slot drops where the new weapon lay.
    /// </summary>
    [ServerRpc]
    private void ServerPickUpWeapon(Weapon weapon, Weapon.Slot slot)
    {
        // Another pawn may have claimed it first.
        if (weapon == null || !weapon.IsFree)
            return;
        if (slot is not (Weapon.Slot.Primary or Weapon.Slot.Secondary))
            return;

        // Hold the new weapon first, so its collider is off before the old one lands in its place.
        Weapon replaced = WeaponIn(slot);
        Vector3 position = weapon.transform.position;
        Quaternion rotation = weapon.transform.rotation;
        weapon.ServerHold(this, slot);
        if (replaced != null)
            replaced.ServerDrop(position, rotation);

        _syncedHeldSlot.Value = slot;
    }

    [Server]
    private void ServerSpawnStartingWeapon(Weapon prefab, Weapon.Slot slot)
    {
        if (prefab == null)
            return;

        Weapon weapon = Instantiate(prefab, holdPoint.position, holdPoint.rotation);
        Spawn(weapon.gameObject, Owner);
        weapon.ServerHold(this, slot);
    }

    [Server]
    private void ServerDropWeapon(Weapon weapon)
    {
        // A leaving player's weapons are theirs, so FishNet despawns them with the player, before or after this pawn.
        if (weapon != null && weapon.IsSpawned && !weapon.Owner.Disconnecting)
            weapon.ServerDrop(weapon.transform.position, weapon.transform.rotation);
    }


    // --------------------- MOVEMENT ---------------------

    // A long frame runs at most this much movement, instead of a burst of ticks.
    private const float MaxMovementCatchUp = 0.25f;

    private void Move(MovementInputData inputData)
    {
        // We're using NetworkTransform to sync Pawns' movement over the network,
        // which requires the the CharacterController to be disabled.
        if (!IsOwner)
            return;

        float tick = config.TickInterval;
        _jumpLatched |= inputData.Jump;
        _jumpPressedLatched |= inputData.JumpPressed;
        _tickAccumulator = Mathf.Min(_tickAccumulator + Time.deltaTime, MaxMovementCatchUp);

        int ticks = Mathf.FloorToInt(_tickAccumulator / tick);
        float startYaw = _movement.HasPreviousYaw
            ? _movement.PreviousYaw
            : SourceMovement.YawDegrees(transform.rotation);
        float targetYaw = SourceMovement.YawDegrees(transform.rotation);

        for (int i = 1; i <= ticks; i++)
        {
            _tickAccumulator -= tick;

            MovementInputData tickInput = inputData;
            tickInput.Jump = _jumpLatched;
            tickInput.JumpPressed = _jumpPressedLatched;
            _jumpLatched = inputData.Jump;
            _jumpPressedLatched = false;

            _previousFeet = _body.Feet;
            _previousEyeHeight = _movement.EyeHeight;

            // Spread this frame's yaw change evenly across sub-ticks so air-strafing stays smooth at any framerate.
            float tickYaw = ticks > 1 ? Mathf.LerpAngle(startYaw, targetYaw, (float)i / ticks) : targetYaw;
            bool hadPreviousTick = _movement.HasPreviousYaw;
            bool wasGrounded = _movement.IsGrounded;
            MovementProcessor.Tick(ref _movement, _body, in tickInput, in config, Quaternion.Euler(0f, tickYaw, 0f),
                MoveSpeedMultiplier, _pendingImpulse, tick);
            _pendingImpulse = Vector3.zero;

            if (hadPreviousTick && _isReceivingUserInput)
            {
                if (wasGrounded && !_movement.IsGrounded && _movement.Velocity.y > 0f)
                    SetViewmodelVerticalTarget(-viewmodelJumpOffset);
                else if (!wasGrounded && _movement.IsGrounded)
                    SetViewmodelVerticalTarget(viewmodelLandOffset);
            }

            _currentFeet = _body.Feet;
            _currentEyeHeight = _movement.EyeHeight;
        }

        // Ticks don't line up with frames: draw the view between the last two
        float alpha = _tickAccumulator / tick;
        Vector3 feet = Vector3.Lerp(_previousFeet, _currentFeet, alpha);
        float eyeHeight = Mathf.Lerp(_previousEyeHeight, _currentEyeHeight, alpha);
        cameraTransform.position = feet + Vector3.up * eyeHeight;
    }

    // Unity forwards collisions from CharacterController.Move here; movement uses them to slide along walls.
    private void OnControllerColliderHit(ControllerColliderHit hit)
    {
        _body?.OnHit(hit);
    }

    /// <summary>Sizes the CharacterController to the standing hull and starts movement afresh.</summary>
    private void ResetMovement()
    {
        float u = config.MetersPerUnit;
        controller.radius = config.HullWidth * u / 2f;
        controller.height = config.StandHeight * u;
        controller.center = Vector3.up * (controller.height / 2f);
        controller.stepOffset = config.StepSize * u;
        controller.slopeLimit = Mathf.Acos(config.MinGroundNormalY) * Mathf.Rad2Deg;

        _body = new CharacterControllerBody(controller, config.GroundMask);
        _movement = MovementState.Initial(config);
        _tickAccumulator = 0f;
        _jumpLatched = false;
        _jumpPressedLatched = false;
        _previousFeet = _currentFeet = _body.Feet;
        _previousEyeHeight = _currentEyeHeight = _movement.EyeHeight;
    }


    // --------------------- ROTATION -----------------------

    void Rotate(MovementInputData inputData)
    {
        // this should eventually use a stream of inputs and reconciliations to turn the pawn
        // and camera
        if (!_isReceivingUserInput) return;

        if (TestController.HasLook)
        {
            _horizontalRotation = TestController.LookYaw;
            _verticalRotation = Mathf.Clamp(TestController.LookPitch, -90f, 90f);
        }
        else
        {
            float mouseX = inputData.Look.x;
            float mouseY = inputData.Look.y;

            // Rotate Body (Yaw)
            _horizontalRotation += mouseX;

            // Rotate Camera / Aim Point (Pitch)
            _verticalRotation -= mouseY;
            _verticalRotation = Mathf.Clamp(_verticalRotation, -90f, 90f);
        }

        characterControllerTransform.rotation = Quaternion.Euler(0f, _horizontalRotation, 0f);
        cameraTransform.rotation = Quaternion.Euler(_verticalRotation, _horizontalRotation, 0f);
    }


    // --------------------- VIEWMODEL LAG -----------------------

    /// <summary>
    /// Half-Life 2's CBaseViewModel::CalcViewModelLag plus critically damped jump/land vertical nudges.
    /// Pure translation on holdPoint, so weapon aim rotation is untouched.
    /// </summary>
    private void UpdateViewmodelLag(float dt)
    {
        if (!_isReceivingUserInput || holdPoint == null)
            return;

        Vector3 localOffset = Vector3.zero;

        if (enableViewmodelLag)
        {
            Vector3 forward = cameraTransform.forward;
            if (!_hasViewmodelLastFacing)
            {
                _viewmodelLastFacing = forward;
                _hasViewmodelLastFacing = true;
            }
            else if (dt > 0f)
            {
                // Keep the lagged facing within maxLagAngle of forward so fast spins never lap it.
                float maxRad = viewmodelMaxLagAngle * Mathf.Deg2Rad;
                _viewmodelLastFacing = Vector3.RotateTowards(forward, _viewmodelLastFacing, maxRad, 0f).normalized;

                Vector3 diff = forward - _viewmodelLastFacing;

                float t = 1f - Mathf.Exp(-viewmodelLagSpeed * dt);
                _viewmodelLastFacing = Vector3.Slerp(_viewmodelLastFacing, forward, t).normalized;

                Vector3 worldOffset = -diff * viewmodelLagScale;
                localOffset += Quaternion.Inverse(cameraTransform.rotation) * worldOffset;
            }
        }
        else
        {
            _hasViewmodelLastFacing = false;
        }

        if (dt > 0f && viewmodelJumpLandSpeed > 0f)
        {
            // Faster critically damped attack toward the jump/land peak, smoother settle back to 0.
            // Preserves both offset and velocity across target changes so bunny-hops never snap or cancel out.
            float w = _viewmodelVerticalTarget != 0f ? viewmodelJumpLandSpeed * 3.5f : viewmodelJumpLandSpeed;
            float d = _viewmodelVerticalOffset - _viewmodelVerticalTarget;
            float e = Mathf.Exp(-w * dt);
            float v = _viewmodelVerticalVelocity;
            _viewmodelVerticalOffset = _viewmodelVerticalTarget + (d + (v + w * d) * dt) * e;
            _viewmodelVerticalVelocity = (v - (v + w * d) * w * dt) * e;

            if (_viewmodelVerticalTarget != 0f &&
                Mathf.Sign(_viewmodelVerticalOffset) == Mathf.Sign(_viewmodelVerticalTarget) &&
                Mathf.Abs(_viewmodelVerticalOffset) >= Mathf.Abs(_viewmodelVerticalTarget) * 0.95f)
            {
                _viewmodelVerticalTarget = 0f;
            }
        }
        else if (viewmodelJumpLandSpeed <= 0f)
        {
            _viewmodelVerticalOffset = 0f;
            _viewmodelVerticalVelocity = 0f;
            _viewmodelVerticalTarget = 0f;
        }

        localOffset.y += _viewmodelVerticalOffset;
        holdPoint.localPosition = _holdPointRestLocalPosition + localOffset;
    }

    private void SetViewmodelVerticalTarget(float targetOffset)
    {
        if (targetOffset == 0f || viewmodelJumpLandSpeed <= 0f)
            return;

        _viewmodelVerticalTarget = targetOffset;
    }

    private void ResetViewmodelLag()
    {
        _hasViewmodelLastFacing = false;
        _viewmodelVerticalOffset = 0f;
        _viewmodelVerticalVelocity = 0f;
        _viewmodelVerticalTarget = 0f;
        if (holdPoint != null)
            holdPoint.localPosition = _holdPointRestLocalPosition;
    }
}

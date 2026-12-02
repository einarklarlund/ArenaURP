using System;
using System.Collections.Generic;
using FishNet.Object;
using UnityEngine;

/// <summary>
/// All logic + data for pickups, in one class:
/// <list type="bullet">
/// <item>Local kinds (<see cref="Kind.Health"/>, <see cref="Kind.Ammo"/>, <see cref="Kind.Experience"/>):
/// instantiated locally, never spawned over the network. A launched pickup tumbles briefly, then homes in on its
/// claimant; an unlaunched pickup waits for the nearest pawn within <see cref="Pawn.PickupRadius"/>.</item>
/// <item><see cref="Kind.DevilDaggers"/>: spawned over the network with a <see cref="NetworkObject"/> and a
/// server-authoritative <c>NetworkTransform</c> (<c>ComponentConfiguration = Rigidbody</c>). The server applies
/// constant-magnitude magnet forces toward every non-firing living pawn (equal forces when both stop firing),
/// handles authoritative collection to grant a temporary fire-rate boost, and exposes <see cref="ServerRepelAllFrom"/>
/// for shotgun blasts to push active powerups away from the shooter.</item>
/// </list>
/// </summary>
[RequireComponent(typeof(Rigidbody))]
public class Pickup : NetworkBehaviour
{
    public enum Kind
    {
        Health,
        Ammo,
        Experience,
        DevilDaggers,
    }

    [Serializable]
    private struct AmmoReward
    {
        public AmmoType type;
        public int amount;
    }

    [Header("Kind")]
    public Kind kind = Kind.Health;

    [Header("Health")]
    [SerializeField] private int healthAmount = 3;

    [Header("Ammo")]
    [Tooltip("Ammo given for the held weapon's ammo type, read when the pickup is collected.")]
    [SerializeField] private AmmoReward[] ammoRewards =
    {
        new() { type = AmmoType.Bullet, amount = 8 },
        new() { type = AmmoType.Shell, amount = 4 },
        new() { type = AmmoType.Bolt, amount = 3 },
        new() { type = AmmoType.Explosive, amount = 3 },
        new() { type = AmmoType.Energy, amount = 5 },
    };

    [Header("Experience")]
    [SerializeField] private int experienceAmount = 1;

    [Header("Devil Daggers")]
    [Tooltip("Constant acceleration magnitude pulling this pickup toward each non-firing player.")]
    [SerializeField] private float magnetForce = 18f;
    [Tooltip("Maximum speed while pulled by players, in units per second.")]
    [SerializeField] private float magnetMaxSpeed = 14f;
    [Tooltip("Velocity damping applied while magnetized so the pickup settles instead of orbiting.")]
    [SerializeField] private float magnetDamping = 1.5f;
    [Tooltip("Fire-rate multiplier granted to the collecting player's held weapon.")]
    [SerializeField] private float fireRateMultiplier = 1.5f;
    [Tooltip("Spread multiplier granted to the collecting player's held weapon while the boost is active.")]
    [SerializeField] private float spreadMultiplier = 2f;
    [Tooltip("Seconds the fire-rate and spread boost lasts.")]
    [SerializeField] private float fireRateDuration = 8f;

    [Header("Tumble")]
    [Tooltip("How long a launched pickup tumbles as a non-kinematic rigidbody before it homes in or magnetizes.")]
    [SerializeField] private float tumbleDuration = 0.5f;

    [Header("Homing")]
    [Tooltip("How fast the pickup flies towards the collecting pawn, in units per second.")]
    [SerializeField] private float homingSpeed = 20f;
    [Tooltip("How close to the pawn's center the pickup must get to be collected.")]
    [SerializeField] private float collectDistance = 0.75f;

    // Server-only registry of live networked DevilDaggers pickups (for shotgun repulsion and match-end cleanup).
    private static readonly List<Pickup> ActiveDevilDaggers = new();

    private Rigidbody _rb;
    private NetworkPlayer _claimant;
    private float _homingStartTime;


    // -------------------- OBJECT CREATION --------------------

    private void Awake()
    {
        _rb = GetComponent<Rigidbody>();
        // Local pickups stay kinematic until launched; networked DevilDaggers pickups become dynamic on the server.
        _rb.isKinematic = true;
    }

    public override void OnStartServer()
    {
        base.OnStartServer();

        if (kind == Kind.DevilDaggers)
        {
            if (!ActiveDevilDaggers.Contains(this))
                ActiveDevilDaggers.Add(this);
            _rb.isKinematic = false;
            _rb.detectCollisions = true;
        }
    }

    public override void OnStopServer()
    {
        base.OnStopServer();
        ActiveDevilDaggers.Remove(this);
    }


    // -------------------- API --------------------

    /// <summary>Whether a player has claimed it on this peer.</summary>
    public bool Claimed => _claimant != null;

    /// <summary>Claims the pickup for <paramref name="collector"/> (for local kinds) and tumbles it out before homing/magnetizing.</summary>
    public void Launch(NetworkPlayer collector, Vector3 velocity)
    {
        if (kind != Kind.DevilDaggers)
            Claim(collector);

        _homingStartTime = Time.fixedTime + tumbleDuration;

        _rb.isKinematic = false;
        _rb.useGravity = true;
        _rb.detectCollisions = true;
        _rb.AddForce(velocity, ForceMode.VelocityChange);
    }

    /// <summary>Gives the pickup to one player for good. Later claims are ignored.</summary>
    public void Claim(NetworkPlayer player)
    {
        if (_claimant == null)
            _claimant = player;
    }

    /// <summary>
    /// Server: applies a constant-magnitude impulse directly away from <paramref name="origin"/>
    /// to every active <see cref="Kind.DevilDaggers"/> pickup.
    /// </summary>
    public static void ServerRepelAllFrom(Vector3 origin, float impulse)
    {
        if (impulse <= 0f)
            return;

        for (int i = ActiveDevilDaggers.Count - 1; i >= 0; i--)
        {
            Pickup pickup = ActiveDevilDaggers[i];
            if (pickup == null || !pickup.IsServerInitialized || !pickup.IsSpawned)
                continue;

            Vector3 away = pickup._rb.position - origin;
            away.y = 0f;
            Vector3 direction = away.sqrMagnitude > 0.0001f ? away.normalized : Vector3.forward;
            pickup._rb.AddForce(direction * impulse, ForceMode.Impulse);
        }
    }

    /// <summary>Server: despawns every active <see cref="Kind.DevilDaggers"/> pickup (e.g. when a match ends).</summary>
    public static void ServerDespawnAll()
    {
        for (int i = ActiveDevilDaggers.Count - 1; i >= 0; i--)
        {
            Pickup pickup = ActiveDevilDaggers[i];
            if (pickup != null && pickup.IsServerInitialized && pickup.IsSpawned)
                pickup.Despawn();
        }
        ActiveDevilDaggers.Clear();
    }


    // -------------------- TICK --------------------

    private void FixedUpdate()
    {
        if (kind == Kind.DevilDaggers)
        {
            // Server-authoritative physics; remote clients interpolate via NetworkTransform.
            if (NetworkObject == null || !IsServerInitialized || !IsSpawned)
                return;

            if (Time.fixedTime < _homingStartTime)
                return;

            ServerTickDevilDaggersMagnet();
            return;
        }

        if (Time.fixedTime < _homingStartTime)
            return;

        if (_claimant == null)
        {
            TryClaimPlayer();
            return;
        }

        Pawn pawn = _claimant.ControlledPawn.Value;
        if (pawn == null)
        {
            // Nobody to fly to (they're dead or gone).
            Destroy(gameObject);
            return;
        }

        Home(pawn);
    }


    // -------------------- MOVEMENT (DEVIL DAGGERS) (SERVER) --------------------

    private void ServerTickDevilDaggersMagnet()
    {
        // we might want to predict this movement client-side, especially since we want pickup pulling to feel instant
        if (_rb.isKinematic)
            _rb.isKinematic = false;
        if (_rb.useGravity)
            _rb.useGravity = false;

        MatchManager match = MatchManager.Instance;
        if (match == null)
            return;

        foreach (NetworkPlayer player in match.ActivePlayers)
        {
            Pawn pawn = player != null ? player.ControlledPawn.Value : null;
            if (pawn == null || !pawn.IsSpawned)
                continue;

            Vector3 toPawn = pawn.Center - _rb.position;
            if (toPawn.magnitude <= collectDistance)
            {
                pawn.PrimaryWeapon?.ServerApplyFireRateBoost(fireRateMultiplier, fireRateDuration, spreadMultiplier);
                Despawn();
                return;
            }

            if (!pawn.IsFiring && toPawn.sqrMagnitude > 0.0001f)
                _rb.AddForce(toPawn.normalized * magnetForce, ForceMode.Acceleration);
        }

        if (magnetDamping > 0f)
            _rb.linearVelocity *= 1f / (1f + magnetDamping * Time.fixedDeltaTime);

        if (_rb.linearVelocity.sqrMagnitude > magnetMaxSpeed * magnetMaxSpeed)
            _rb.linearVelocity = _rb.linearVelocity.normalized * magnetMaxSpeed;
    }


    // -------------------- MOVEMENT (LOCAL KINDS) --------------------

    private void Home(Pawn pawn)
    {
        if (_rb.detectCollisions)
        {
            _rb.isKinematic = true;
            _rb.detectCollisions = false; // fly through walls and pawns
        }

        Vector3 target = pawn.Center;
        Vector3 next = Vector3.MoveTowards(_rb.position, target, homingSpeed * Time.fixedDeltaTime);
        _rb.MovePosition(next);

        if (Vector3.Distance(next, target) <= collectDistance)
            Collect(pawn);
    }


    // -------------------- CLAIMING (LOCAL KINDS) --------------------

    /// <summary>
    /// Claims the nearest player whose spawned pawn is within its own <see cref="Pawn.PickupRadius"/>, as this
    /// peer sees it. Launched pickups are already claimed.
    /// </summary>
    private void TryClaimPlayer()
    {
        MatchManager match = MatchManager.Instance;
        if (match == null)
            return;

        NetworkPlayer nearest = null;
        float nearestDistance = float.PositiveInfinity;
        foreach (NetworkPlayer player in match.ActivePlayers)
        {
            Pawn pawn = player != null ? player.ControlledPawn.Value : null;
            if (pawn == null || !pawn.IsSpawned)
                continue;

            float distance = Vector3.Distance(_rb.position, pawn.Center);
            if (distance <= pawn.PickupRadius && distance < nearestDistance)
            {
                nearest = player;
                nearestDistance = distance;
            }
        }

        if (nearest != null)
            Claim(nearest);
    }


    // -------------------- COLLECTION (LOCAL KINDS) --------------------

    /// <summary>Always consumed, even when it gives nothing (full health, full ammo, no held weapon).</summary>
    private void Collect(Pawn pawn)
    {
        // Ammo and experience are client-authoritative, and the heal is an owner's ServerRpc:
        // only the claimant's owner applies them.
        if (_claimant.IsOwner)
        {
            switch (kind)
            {
                case Kind.Health:
                    pawn.ServerHeal(healthAmount);
                    break;
                case Kind.Ammo:
                    GiveAmmo(pawn);
                    break;
                case Kind.Experience:
                    _claimant.AddExperience(experienceAmount);
                    break;
            }
        }

        Destroy(gameObject);
    }

    private void GiveAmmo(Pawn pawn)
    {
        Weapon weapon = pawn.PrimaryWeapon;
        if (weapon == null)
            return;

        foreach (AmmoReward reward in ammoRewards)
        {
            if (reward.type == weapon.ammoType)
            {
                _claimant.AddAmmo(reward.type, reward.amount);
                return;
            }
        }
    }
}

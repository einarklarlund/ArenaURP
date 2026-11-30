using System;
using System.Collections.Generic;
using FishNet.Component.Ownership;
using FishNet.Connection;
using FishNet.Managing.Timing;
using FishNet.Object;
using FishNet.Object.Synchronizing;
using UnityEngine;

/// <summary>
/// All logic + data for chests, in one class: what a chest drops when opened is set by its <see cref="Kind"/>.
/// <list type="bullet">
/// <item><see cref="Kind.Supply"/> drops small health and ammo pickups for the pawn that opens it. The pickups
/// exist on the opener's side only, already claimed by the opener.</item>
/// <item><see cref="Kind.Weapon"/> drops random weapons, one by default, spawned by the server. They come from a
/// pool that grows as the match goes on: each tier joins the pool once the match has run for its unlock time.</item>
/// </list>
/// Only the server spawns chests. Any client may despawn one: that is the predicted despawn
/// that <see cref="PredictedSpawn"/> provides, so this component is the object's PredictedSpawn.
/// <para>
/// A chest has a limited life: the server despawns it once <see cref="ExpireTime"/> passes. <see cref="ChestDirector"/>
/// spawns the chest and starts its life; if the server's expiry lands before an open, the open doesn't happen.
/// On clients the chest shows its life running out on a bar above it, and a beam that marks where it appeared.
/// Both run off the synced times, so a late joiner sees them where everyone else does. Only the player the chest
/// was spawned for sees its beam, for as long as that player's upgrades say; anyone can open it.
/// </para>
/// </summary>
public class Chest : PredictedSpawn
{
    public enum Kind
    {
        Supply,
        Weapon,
    }

    [Serializable]
    private struct PoolTier
    {
        [Tooltip("Seconds into the match after which these weapons can drop.")]
        public float unlockTime;
        public Weapon[] weapons;
    }

    /// <summary>
    /// When the chest's life began, on the network clock. A slot's first chest starts partway
    /// through its life, so this can be earlier than the spawn.
    /// </summary>
    public readonly SyncVar<double> StartTime = new();
    /// <summary>When the chest spawned, on the network clock: its spawn beam plays from here.</summary>
    public readonly SyncVar<double> SpawnTime = new();
    /// <summary>When the server despawns the chest, on the network clock. 0 until the life starts.</summary>
    public readonly SyncVar<double> ExpireTime = new();
    /// <summary>The player whose chest slot this fills. Null once they leave.</summary>
    public readonly SyncVar<NetworkPlayer> ForPlayer = new();

    [Header("Kind")]
    public Kind kind = Kind.Supply;

    [Header("Supply")]
    [SerializeField] private Pickup healthPickup;
    [SerializeField] private Pickup ammoPickup;
    [Tooltip("Pickups per open, before upgrades: at least one health and one ammo, the rest a coin flip.")]
    [SerializeField] private int pickupCount = 4;
    [Tooltip("How fast pickups tumble out of the chest, in units per second.")]
    [SerializeField] private float launchSpeed = 8f;

    [Header("Weapon")]
    [SerializeField] private PoolTier[] pool;
    [Tooltip("Weapons per open, before upgrades.")]
    [SerializeField] private int weaponCount = 1;
    [Tooltip("Weapons spawn this far above the chest's center, spread along its right axis.")]
    [SerializeField] private float dropHeight = 0.75f;
    [SerializeField] private float dropSpacing = 0.6f;

    [Header("Timer bar")]
    [Tooltip("Turned to face the camera. Holds the bar's background and fill.")]
    [SerializeField] private Transform timerBar;
    [Tooltip("Pivoted at its left end; its X scale at full life is the bar's width.")]
    [SerializeField] private Transform timerFill;
    [Tooltip("Beyond this distance from the camera the bar grows with distance, so it keeps the size on screen it has here.")]
    [SerializeField] private float timerBarFullSizeDistance = 10f;

    [Header("Spawn beam")]
    [Tooltip("Vertical, with its widthCurve thick at the bottom and thin at the top.")]
    [SerializeField] private LineRenderer beam;
    [Tooltip("Seconds, before upgrades.")]
    [SerializeField] private float beamDuration = 2.5f;

    // Upgrades reach a chest through one hook, Upgrade.ApplyTo(Chest), at two moments: when it is opened (the
    // opener's upgrades, for the drop) and when it comes alive on a client (its ForPlayer's upgrades, for the beam).
    // Each upgrade writes only its own field, and each field is reset by the code that reads it just before it
    // applies upgrades, so the two moments don't mix.

    /// <summary>
    /// Written by the opener's upgrades as it opens; scales this kind's drop count. Supply chests apply upgrades on
    /// the opener's client, where the pickups appear; weapon chests on the server, which spawns the weapons.
    /// </summary>
    [NonSerialized] public float DropMultiplier = 1f;

    /// <summary>Written on each client by <see cref="ForPlayer"/>'s upgrades; scales <see cref="beamDuration"/>.</summary>
    [NonSerialized] public float BeamDurationMultiplier = 1f;

    private float fullFillWidth;
    private Gradient beamColor;
    private float beamAlpha;
    private float beamWidth;

    // The server writes the times from its tick. A client's Tick is its estimate of the server's;
    // its LocalTick counts from when it connected, so it would put every chest out by that much.
    private double Now => TimeManager.TicksToTime(TickType.Tick);

    // -------------------- OBJECT LIFECYCLE --------------------

    private void Awake()
    {
        fullFillWidth = timerFill.localScale.x;
        beamColor = beam.colorGradient;
        beamAlpha = beamColor.alphaKeys[0].alpha;
        beamWidth = beam.widthMultiplier;

        // Hidden until the life's times arrive.
        timerBar.gameObject.SetActive(false);
        beam.enabled = false;
    }

    public override void OnStartClient()
    {
        base.OnStartClient();

        // The player may arrive after the spawn, with the life's times.
        ForPlayer.OnChange += OnForPlayerChanged;
        ClientApplyBeamUpgrades();
    }

    public override void OnStopClient()
    {
        base.OnStopClient();

        ForPlayer.OnChange -= OnForPlayerChanged;
    }

    private void Update()
    {
        if (ExpireTime.Value <= 0)
            return;

        if (IsServerInitialized && Now >= ExpireTime.Value)
        {
            Despawn();
            return;
        }

        if (IsClientInitialized)
        {
            UpdateTimerBar();
            UpdateBeam();
        }
    }

    private void LateUpdate()
    {
        if (!timerBar.gameObject.activeSelf)
            return;

        // Upright, and square to the view: turn only about Y.
        Camera camera = Camera.main;
        if (camera == null)
            return;

        Vector3 forward = Vector3.ProjectOnPlane(camera.transform.forward, Vector3.up);
        if (forward.sqrMagnitude > 0.0001f)
            timerBar.rotation = Quaternion.LookRotation(forward);

        float distance = Vector3.Distance(camera.transform.position, timerBar.position);
        timerBar.localScale = Vector3.one * Mathf.Max(1f, distance / timerBarFullSizeDistance);
    }

    // -------------------- API --------------------

    /// <summary>Starts the chest's life. Called by <see cref="ChestDirector"/> right after it spawns the chest.</summary>
    [Server]
    public void ServerStartLife(NetworkPlayer forPlayer, double startTime, double expireTime)
    {
        ForPlayer.Value = forPlayer;
        StartTime.Value = startTime;
        SpawnTime.Value = Now;
        ExpireTime.Value = expireTime;
    }

    /// <summary>
    /// Called by the opening pawn's owner. The despawn is all that reaches the server: supply pickups are local
    /// (ammo is client-authoritative, and health goes through the pawn's own ServerRpc), and the server spawns a
    /// weapon chest's weapons when it accepts the despawn.
    /// </summary>
    public void Open(Pawn opener)
    {
        if (!IsSpawned || IsDeinitializing)
            return;

        switch (kind)
        {
            case Kind.Supply:
                NetworkPlayer player = opener.ControllingPlayer.Value;
                if (player == null)
                    return;
                DropPickups(player);
                break;

            case Kind.Weapon:
                // A host's despawn is not predicted, so OnTryDespawnServer never runs for it.
                if (IsServerStarted)
                    ServerDropWeapons(opener.ControllingPlayer.Value);
                break;
        }

        Despawn();
    }

    // -------------------- PREDICTED SPAWN --------------------

    public override bool OnTrySpawnClient(NetworkConnection owner = null) => false;

    public override bool OnTrySpawnServer(NetworkConnection spawner, NetworkConnection owner = null) => false;

    public override bool OnTryDespawnServer(NetworkConnection despawner)
    {
        if (!base.OnTryDespawnServer(despawner))
            return false;

        if (kind == Kind.Weapon)
            ServerDropWeapons(ServerPlayerOf(despawner));
        return true;
    }

    // -------------------- DROPS --------------------

    /// <summary>Resets <see cref="DropMultiplier"/> and applies <paramref name="opener"/>'s upgrades, if any.</summary>
    private int DropCount(int baseCount, NetworkPlayer opener)
    {
        DropMultiplier = 1f;
        if (opener != null)
            opener.ApplyUpgradesTo(this);
        return Mathf.RoundToInt(baseCount * DropMultiplier);
    }

    private void DropPickups(NetworkPlayer player)
    {
        // The chest's origin is a bottom corner (see ChestPlacement), so drops go from above its body's center,
        // clear of its collider.
        Bounds bounds = GetComponent<Collider>().bounds;
        Vector3 origin = new(bounds.center.x, bounds.max.y + 0.25f, bounds.center.z);
        int count = DropCount(pickupCount, player);
        for (int i = 0; i < count; i++)
        {
            Pickup prefab = i switch
            {
                0 => healthPickup,
                1 => ammoPickup,
                _ => UnityEngine.Random.value < 0.5f ? healthPickup : ammoPickup,
            };

            Vector3 direction = new Vector3(UnityEngine.Random.Range(-1f, 1f), UnityEngine.Random.Range(1f, 2f),
                UnityEngine.Random.Range(-1f, 1f)).normalized;
            Pickup pickup = Instantiate(prefab, origin, Quaternion.LookRotation(direction));
            pickup.Launch(player, launchSpeed * direction);
        }
    }

    /// <param name="opener">The player whose upgrades set the count; null for the base count.</param>
    private void ServerDropWeapons(NetworkPlayer opener)
    {
        int count = DropCount(weaponCount, opener);

        // The chest's origin is a bottom corner (see ChestPlacement), so drops go from its body's center.
        Vector3 center = GetComponent<Collider>().bounds.center;
        List<Weapon> unlocked = new();
        for (int i = 0; i < count; i++)
        {
            // Distinct picks while the pool lasts, then it starts over.
            if (unlocked.Count == 0)
                unlocked = UnlockedWeapons();
            if (unlocked.Count == 0)
                break;

            int index = UnityEngine.Random.Range(0, unlocked.Count);
            Weapon prefab = unlocked[index];
            unlocked.RemoveAt(index);

            float offset = (i - (count - 1) * 0.5f) * dropSpacing;
            Vector3 position = center + transform.up * dropHeight + transform.right * offset;
            Weapon weapon = Instantiate(prefab, position, transform.rotation);
            Spawn(weapon.gameObject);
        }
    }

    /// <summary>The player a client despawner plays as, or null.</summary>
    private static NetworkPlayer ServerPlayerOf(NetworkConnection connection)
    {
        if (MatchManager.Instance == null || connection == null)
            return null;

        foreach (NetworkPlayer player in MatchManager.Instance.ActivePlayers)
        {
            if (player != null && player.Owner == connection)
                return player;
        }
        return null;
    }

    private List<Weapon> UnlockedWeapons()
    {
        double matchTime = MatchManager.Instance != null ? MatchManager.Instance.ServerMatchTime : 0;

        List<Weapon> unlocked = new();
        foreach (PoolTier tier in pool)
        {
            if (tier.unlockTime > matchTime)
                continue;

            foreach (Weapon weapon in tier.weapons)
            {
                if (weapon != null)
                    unlocked.Add(weapon);
            }
        }

        return unlocked;
    }

    // -------------------- TIMER BAR AND BEAM (CLIENT) --------------------

    private void OnForPlayerChanged(NetworkPlayer prev, NetworkPlayer next, bool asServer)
    {
        if (!asServer)
            ClientApplyBeamUpgrades();
    }

    private void ClientApplyBeamUpgrades()
    {
        BeamDurationMultiplier = 1f;
        if (ForPlayer.Value != null)
            ForPlayer.Value.ApplyUpgradesTo(this);
    }

    private void UpdateTimerBar()
    {
        double life = ExpireTime.Value - StartTime.Value;
        float left = life > 0 ? Mathf.Clamp01((float)((ExpireTime.Value - Now) / life)) : 0f;

        timerBar.gameObject.SetActive(true);
        Vector3 scale = timerFill.localScale;
        scale.x = fullFillWidth * left;
        timerFill.localScale = scale;
    }

    /// <summary>For its own player only: flashes up at spawn, then thins and fades out over the beam's duration.</summary>
    private void UpdateBeam()
    {
        bool mine = ForPlayer.Value != null && ForPlayer.Value == NetworkPlayer.LocalInstance;
        float t = (float)((Now - SpawnTime.Value) / (beamDuration * BeamDurationMultiplier));
        if (!mine || SpawnTime.Value <= 0 || t >= 1f || t < 0f)
        {
            beam.enabled = false;
            return;
        }

        float fade = 1f - t;
        beam.enabled = true;
        beam.widthMultiplier = beamWidth * fade * fade;

        GradientAlphaKey[] alphas = beamColor.alphaKeys;
        for (int i = 0; i < alphas.Length; i++)
            alphas[i].alpha = beamAlpha * fade;
        beamColor.SetKeys(beamColor.colorKeys, alphas);
        beam.colorGradient = beamColor;
    }
}

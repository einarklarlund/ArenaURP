using System;
using System.Collections.Generic;
using FishNet.Component.Ownership;
using FishNet.Connection;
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
/// A chest's limited life is its <see cref="ChestTimer"/>'s job.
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

    /// <summary>
    /// Written by the opener's upgrades as it opens; scales this kind's drop count. Supply chests apply upgrades on
    /// the opener's client, where the pickups appear; weapon chests on the server, which spawns the weapons.
    /// </summary>
    [NonSerialized] public float DropMultiplier = 1f;

    // -------------------- API --------------------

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
}

using System.Collections.Generic;
using FishNet.Object;
using UnityEngine;

/// <summary>
/// Server-only director that spawns <see cref="DestructibleHurtbox"/> towers at configured spawn points
/// during matches where <see cref="MatchManager.UsesTowers"/> is true. Each spawn point keeps one tower
/// alive and respawns it after <see cref="respawnDelay"/> once destroyed.
/// </summary>
public sealed class TowerDirector : NetworkBehaviour
{
    private sealed class Slot
    {
        public Transform Point;
        /// <summary>The slot's current tower. Compared with <c>is null</c> to tell empty from destroyed.</summary>
        public DestructibleHurtbox Tower;
        public double NextSpawnTime;
    }

    [SerializeField] private DestructibleHurtbox towerPrefab;
    [Tooltip("Where towers spawn. Each point maintains one tower and respawns it after it is destroyed.")]
    [SerializeField] private Transform[] spawnPoints;
    [Tooltip("Seconds into the match before the first tower(s) spawn.")]
    [SerializeField] private float initialSpawnDelay = 3f;
    [Tooltip("Seconds after a tower is destroyed before it respawns at that point.")]
    [SerializeField] private float respawnDelay = 10f;

    private readonly List<Slot> slots = new();
    private bool supplying;

    private double Now => TimeManager.TicksToTime();

    public override void OnStopServer()
    {
        base.OnStopServer();
        slots.Clear();
        supplying = false;
    }

    private void Update()
    {
        if (!IsServerInitialized) return;

        MatchManager match = MatchManager.Instance;
        if (match == null || !match.UsesTowers || match.State != MatchState.During)
        {
            if (supplying)
                ServerEndSupply();
            return;
        }

        if (!supplying)
            ServerBeginSupply();

        foreach (Slot slot in slots)
            ServerTickSlot(slot);
    }

    [Server]
    private void ServerBeginSupply()
    {
        supplying = true;
        slots.Clear();

        if (spawnPoints == null) return;
        double firstSpawn = Now + initialSpawnDelay;
        foreach (Transform point in spawnPoints)
        {
            if (point == null) continue;
            slots.Add(new Slot { Point = point, NextSpawnTime = firstSpawn });
        }
    }

    [Server]
    private void ServerTickSlot(Slot slot)
    {
        if (slot.Tower is not null)
        {
            if (slot.Tower != null && slot.Tower.IsSpawned)
                return;

            // Destroyed: schedule the next spawn.
            slot.Tower = null;
            slot.NextSpawnTime = Now + respawnDelay;
        }

        if (towerPrefab == null || slot.Point == null || Now < slot.NextSpawnTime)
            return;

        DestructibleHurtbox tower = Instantiate(towerPrefab, slot.Point.position, slot.Point.rotation);
        Spawn(tower.gameObject);
        slot.Tower = tower;
    }

    [Server]
    private void ServerEndSupply()
    {
        foreach (Slot slot in slots)
        {
            if (slot.Tower != null && slot.Tower.IsSpawned)
                slot.Tower.Despawn();
        }
        slots.Clear();
        Pickup.ServerDespawnAll();
        supplying = false;
    }
}

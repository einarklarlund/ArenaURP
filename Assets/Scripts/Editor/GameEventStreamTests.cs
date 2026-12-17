using System.Collections.Generic;
using System.Runtime.InteropServices;
using NUnit.Framework;
using UnityEngine;

public class GameEventStreamTests
{
    [SetUp]
    public void SetUp()
    {
        GameEventStream.Clear();
    }

    [TearDown]
    public void TearDown()
    {
        GameEventStream.Clear();
    }

    [Test]
    public void Records_AreExactly32Bytes()
    {
        Assert.AreEqual(32, Marshal.SizeOf<LifecycleRecord>());
        Assert.AreEqual(32, Marshal.SizeOf<ProjectileRecord>());
    }

    [Test]
    public void ProjectileRecord_PacksObjectIdDurationAndExactPositions()
    {
        var spawn = new Vector3(12.25f, -3.5f, 99.75f);
        var end = new Vector3(-40.125f, 18.0f, 150.5f);

        GameEventStream.RecordProjectileAt(objectId: 4321, startMs: 10000u, endMs: 10250u, spawn, end);

        var results = new List<ProjectileRecord>();
        int lastSeq = GameEventStream.ReadProjectiles(-1, results);

        Assert.AreEqual(0, lastSeq);
        Assert.AreEqual(1, results.Count);
        ProjectileRecord r = results[0];
        Assert.AreEqual(4321, r.ObjectId);
        Assert.AreEqual(10000u, r.StartMs);
        Assert.AreEqual(250, r.DurationMs);
        Assert.AreEqual(10250u, r.EndMs);
        Assert.AreEqual(spawn, r.SpawnPos);
        Assert.AreEqual(end, r.EndPos);
    }

    [Test]
    public void ProjectileRecord_ClampsDurationBounds()
    {
        // Underflow (endMs < startMs) clamps to 0.
        GameEventStream.RecordProjectileAt(1, startMs: 5000u, endMs: 4900u, Vector3.zero, Vector3.one);
        // Overflow (> 65535ms) clamps to ushort.MaxValue.
        GameEventStream.RecordProjectileAt(2, startMs: 1000u, endMs: 100000u, Vector3.zero, Vector3.one);

        var results = new List<ProjectileRecord>();
        GameEventStream.ReadProjectiles(-1, results);

        Assert.AreEqual(2, results.Count);
        Assert.AreEqual(0, results[0].DurationMs);
        Assert.AreEqual(ushort.MaxValue, results[1].DurationMs);
    }

    [Test]
    public void ProjectileFlood_DoesNotEvictLifecycleEvents()
    {
        var pawnPos = new Vector3(1.5f, -18.25f, -7.75f);
        GameEventStream.RecordMatchState(MatchState.During, GameMode.DevilDaggers);
        GameEventStream.RecordTriggerHurt(pawnObjectId: 77, damage: 9999, healthBefore: 7, pos: pawnPos);

        int overflow = GameEventStream.ProjectileCapacity + 250;
        for (int i = 0; i < overflow; i++)
            GameEventStream.RecordProjectileAt(i, (uint)i, (uint)(i + 100), Vector3.zero, Vector3.forward);

        var life = new List<LifecycleRecord>();
        GameEventStream.ReadLifecycle(-1, life);
        Assert.AreEqual(2, life.Count, "Bullet spam must never overwrite lifecycle events");
        Assert.AreEqual(GameEventType.MatchState, life[0].Type);
        Assert.AreEqual((int)MatchState.During, life[0].P0);
        Assert.AreEqual((int)GameMode.DevilDaggers, life[0].P1);

        Assert.AreEqual(GameEventType.TriggerHurtEntered, life[1].Type);
        Assert.AreEqual(77, life[1].P0);
        Assert.AreEqual(9999, life[1].P1);
        Assert.AreEqual(7, life[1].Sub);
        Assert.AreEqual(pawnPos, life[1].PosFromP2P3P4);

        var proj = new List<ProjectileRecord>();
        int lastProjSeq = GameEventStream.ReadProjectiles(-1, proj);
        Assert.AreEqual(overflow - 1, lastProjSeq);
        Assert.AreEqual(GameEventStream.ProjectileCapacity, proj.Count);
        Assert.AreEqual((uint)250, proj[0].StartMs);
        Assert.AreEqual((uint)(overflow - 1), proj[proj.Count - 1].StartMs);
    }

    [Test]
    public void LifecycleRingBuffer_WrapsCleanlyAndSupportsCursors()
    {
        int total = GameEventStream.LifecycleCapacity + 15;
        for (int i = 0; i < total; i++)
            GameEventStream.RecordRespawnText(RespawnDisplayKind.Spawning, remainingSec: -i * 0.1, picksPending: i);

        var all = new List<LifecycleRecord>();
        int cursor = GameEventStream.ReadLifecycle(-1, all);
        Assert.AreEqual(total - 1, cursor);
        Assert.AreEqual(GameEventStream.LifecycleCapacity, all.Count);
        Assert.AreEqual(15, all[0].P2);
        Assert.AreEqual(total - 1, all[all.Count - 1].P2);

        // Reading after current cursor returns empty.
        var tail = new List<LifecycleRecord>();
        GameEventStream.ReadLifecycle(cursor, tail);
        Assert.AreEqual(0, tail.Count);

        // One more event returns just that event.
        GameEventStream.RecordRespawnText(RespawnDisplayKind.RespawningIn, remainingSec: 1.5, picksPending: 0);
        GameEventStream.ReadLifecycle(cursor, tail);
        Assert.AreEqual(1, tail.Count);
        Assert.AreEqual((int)RespawnDisplayKind.RespawningIn, tail[0].P0);
        Assert.AreEqual(1500, tail[0].P1);
    }

    [Test]
    public void PawnDamaged_PacksAmountPrevNextHealthAndPosition()
    {
        var hitPos = new Vector3(-22.5f, 42.25f, 15.75f);
        GameEventStream.RecordPawnDamaged(asServer: true, objectId: 106, isOwner: false, amount: 2, prevHealth: 7, nextHealth: 5, hitPos);
        GameEventStream.RecordPawnDamaged(asServer: false, objectId: 106, isOwner: true, amount: 2, prevHealth: 7, nextHealth: 5, hitPos);

        var life = new List<LifecycleRecord>();
        GameEventStream.ReadLifecycle(-1, life);

        Assert.AreEqual(2, life.Count);

        LifecycleRecord serverEvt = life[0];
        Assert.AreEqual(GameEventType.PawnDamaged, serverEvt.Type);
        Assert.AreEqual(1, serverEvt.Sub);
        Assert.AreEqual(GameEventFlags.None, serverEvt.Flags & GameEventFlags.IsOwner);
        Assert.AreEqual(106, serverEvt.P0);
        Assert.AreEqual(2, (serverEvt.P1 >> 16) & 0xFFFF);
        Assert.AreEqual(7, (serverEvt.P1 >> 8) & 0xFF);
        Assert.AreEqual(5, serverEvt.P1 & 0xFF);
        Assert.AreEqual(hitPos, serverEvt.PosFromP2P3P4);

        LifecycleRecord clientEvt = life[1];
        Assert.AreEqual(GameEventType.PawnDamaged, clientEvt.Type);
        Assert.AreEqual(0, clientEvt.Sub);
        Assert.AreEqual(GameEventFlags.IsOwner, clientEvt.Flags & GameEventFlags.IsOwner);
    }
}

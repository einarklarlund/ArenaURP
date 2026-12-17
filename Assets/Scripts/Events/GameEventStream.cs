using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using FishNet.Managing;
using FishNet.Managing.Timing;
using UnityEngine;

/// <summary>
/// Event kinds stored in <see cref="GameEventStream"/>'s low-frequency lifecycle ring buffer.
/// Values are serialized into the binary header byte; keep them in sync with GameEventStream.jslib.
/// </summary>
public enum GameEventType : byte
{
    None = 0,
    MatchState = 1,
    ViewChanged = 2,
    RespawnTimerStarted = 3,
    RespawnTextChanged = 4,
    PawnSpawned = 5,
    PawnDied = 6,
    PawnDespawned = 7,
    TriggerHurtEntered = 8,
    PawnDamaged = 9,
}

[Flags]
public enum GameEventFlags : byte
{
    None = 0,
    IsServer = 1 << 0,
    IsClient = 1 << 1,
    IsOwner = 1 << 2,
}

/// <summary>
/// Compact view identifiers for <see cref="GameEventType.ViewChanged"/>.
/// Keep in sync with GameEventStream.jslib.
/// </summary>
public enum GameViewId : byte
{
    None = 0,
    MainMenu = 1,
    Loading = 2,
    Lobby = 3,
    PregameCountdown = 4,
    FirstSpawn = 5,
    Main = 6,
    Death = 7,
    PostgameCountdown = 8,
    Pause = 9,
    Settings = 10,
    RoomBrowser = 11,
    HostOptions = 12,
    Debug = 13,
    CharacterSelector = 14,
}

/// <summary>
/// Which banner state <see cref="UpgradeChooser"/> is displaying.
/// Keep in sync with GameEventStream.jslib.
/// </summary>
public enum RespawnDisplayKind : byte
{
    Spawning = 0,
    RespawningIn = 1,
    PickUpgrades = 2,
}

/// <summary>
/// Fixed 32-byte (8 x int32) record for the low-frequency lifecycle ring buffer.
/// Sequence numbers are implicit from the ring buffer's monotonic write counter.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct LifecycleRecord
{
    public readonly uint TimeMs;
    public readonly uint Tick;
    public readonly uint Header; // (Type << 24) | (Flags << 16) | (TickRate << 8) | Sub
    public readonly int P0;
    public readonly int P1;
    public readonly int P2;
    public readonly int P3;
    public readonly int P4;

    public LifecycleRecord(uint timeMs, uint tick, uint header, int p0, int p1, int p2, int p3, int p4)
    {
        TimeMs = timeMs;
        Tick = tick;
        Header = header;
        P0 = p0;
        P1 = p1;
        P2 = p2;
        P3 = p3;
        P4 = p4;
    }

    public GameEventType Type => (GameEventType)((Header >> 24) & 0xFF);
    public GameEventFlags Flags => (GameEventFlags)((Header >> 16) & 0xFF);
    public byte TickRate => (byte)((Header >> 8) & 0xFF);
    public byte Sub => (byte)(Header & 0xFF);

    public Vector3 PosFromP2P3P4 => new(
        BitConverter.Int32BitsToSingle(P2),
        BitConverter.Int32BitsToSingle(P3),
        BitConverter.Int32BitsToSingle(P4)
    );
}

/// <summary>
/// Fixed 32-byte (8 x int32) kinematic summary for a single projectile:
/// when/where it spawned and died, with ObjectId (uint16) and durationMs (uint16) packed into one word.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct ProjectileRecord
{
    public readonly uint StartMs;
    public readonly uint ObjectIdAndDuration; // ((objectId & 0xFFFF) << 16) | (durationMs & 0xFFFF)
    public readonly float SpawnX;
    public readonly float SpawnY;
    public readonly float SpawnZ;
    public readonly float EndX;
    public readonly float EndY;
    public readonly float EndZ;

    public ProjectileRecord(uint startMs, uint objectIdAndDuration, Vector3 spawnPos, Vector3 endPos)
    {
        StartMs = startMs;
        ObjectIdAndDuration = objectIdAndDuration;
        SpawnX = spawnPos.x;
        SpawnY = spawnPos.y;
        SpawnZ = spawnPos.z;
        EndX = endPos.x;
        EndY = endPos.y;
        EndZ = endPos.z;
    }

    public ushort ObjectId => (ushort)((ObjectIdAndDuration >> 16) & 0xFFFF);
    public ushort DurationMs => (ushort)(ObjectIdAndDuration & 0xFFFF);
    public uint EndMs => StartMs + DurationMs;
    public Vector3 SpawnPos => new(SpawnX, SpawnY, SpawnZ);
    public Vector3 EndPos => new(EndX, EndY, EndZ);
}

/// <summary>
/// Always-on, zero-allocation binary event stream with two independent ring buffers:
/// <list type="bullet">
/// <item><description>Lifecycle buffer (4,096 x 32B = 128 KB): match, UI, pawn, respawn, and hazard transitions — never evicted by bullet fire.</description></item>
/// <item><description>Projectile buffer (65,536 x 32B = 2 MB): one kinematic record per projectile (spawn/death time + position, packed ObjectId + duration).</description></item>
/// </list>
/// Records are stored in-memory for EditMode/PlayMode inspection and forwarded as raw int32s to
/// <c>window.__arenaEvents</c> in WebGL builds with zero string marshaling or JSON parsing at runtime.
/// </summary>
public static class GameEventStream
{
    public const int LifecycleCapacity = 4096;
    public const int ProjectileCapacity = 65536;

    private static readonly LifecycleRecord[] _lifecycle = new LifecycleRecord[LifecycleCapacity];
    private static readonly ProjectileRecord[] _projectiles = new ProjectileRecord[ProjectileCapacity];

    private static int _lifecycleTotal;
    private static int _projectileTotal;

    public static int LifecycleTotal => _lifecycleTotal;
    public static int ProjectileTotal => _projectileTotal;

    public static uint NowMs => (uint)Math.Max(0.0, Math.Round(Time.realtimeSinceStartupAsDouble * 1000.0));

#if UNITY_WEBGL && !UNITY_EDITOR
    [DllImport("__Internal")]
    private static extern void Arena_PushLifecycleEvent(
        int timeMs, int tick, int header, int p0, int p1, int p2, int p3, int p4);

    [DllImport("__Internal")]
    private static extern void Arena_PushProjectileRecord(
        int startMs, int objectIdAndDuration,
        int spawnXBits, int spawnYBits, int spawnZBits,
        int endXBits, int endYBits, int endZBits);

    [DllImport("__Internal")]
    private static extern void Arena_ClearGameEvents();
#endif

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetOnLoad()
    {
        Clear();
    }

    public static void Clear()
    {
        _lifecycleTotal = 0;
        _projectileTotal = 0;
#if UNITY_WEBGL && !UNITY_EDITOR
        Arena_ClearGameEvents();
#endif
    }

    // -------------------- LIFECYCLE RECORDERS --------------------

    public static void RecordMatchState(MatchState state, GameMode mode)
    {
        PushLifecycle(GameEventType.MatchState, GameEventFlags.None, sub: 0, (int)state, (int)mode, 0, 0, 0);
    }

    public static void RecordViewChanged(View from, View to)
    {
        PushLifecycle(GameEventType.ViewChanged, GameEventFlags.None, sub: 0, (int)ToViewId(from), (int)ToViewId(to), 0, 0, 0);
    }

    public static void RecordRespawnTimer(bool asServer, double endTimeSec, double remainingSec, float respawnTimeSec)
    {
        int endMs = ClampSecondsToMs(endTimeSec);
        int remMs = ClampSecondsToMs(remainingSec);
        int durMs = ClampSecondsToMs(respawnTimeSec);
        PushLifecycle(GameEventType.RespawnTimerStarted, GameEventFlags.None, sub: (byte)(asServer ? 1 : 0), endMs, remMs, durMs, 0, 0);
    }

    public static void RecordRespawnText(RespawnDisplayKind kind, double remainingSec, int picksPending)
    {
        int remMs = ClampSecondsToMs(remainingSec);
        PushLifecycle(GameEventType.RespawnTextChanged, GameEventFlags.None, sub: 0, (int)kind, remMs, picksPending, 0, 0);
    }

    public static void RecordPawnSpawned(bool asServer, int objectId, bool isOwner, int health, Vector3 pos)
    {
        GameEventFlags extra = isOwner ? GameEventFlags.IsOwner : GameEventFlags.None;
        PushLifecycle(
            GameEventType.PawnSpawned,
            extra,
            sub: (byte)(asServer ? 1 : 0),
            objectId,
            health,
            BitConverter.SingleToInt32Bits(pos.x),
            BitConverter.SingleToInt32Bits(pos.y),
            BitConverter.SingleToInt32Bits(pos.z)
        );
    }

    public static void RecordPawnDied(bool asServer, int objectId, int detail, Vector3 pos)
    {
        PushLifecycle(
            GameEventType.PawnDied,
            GameEventFlags.None,
            sub: (byte)(asServer ? 1 : 0),
            objectId,
            detail,
            BitConverter.SingleToInt32Bits(pos.x),
            BitConverter.SingleToInt32Bits(pos.y),
            BitConverter.SingleToInt32Bits(pos.z)
        );
    }

    public static void RecordPawnDespawned(int objectId, bool isOwner, int health, Vector3 pos)
    {
        GameEventFlags extra = isOwner ? GameEventFlags.IsOwner : GameEventFlags.None;
        PushLifecycle(
            GameEventType.PawnDespawned,
            extra,
            sub: 0,
            objectId,
            health,
            BitConverter.SingleToInt32Bits(pos.x),
            BitConverter.SingleToInt32Bits(pos.y),
            BitConverter.SingleToInt32Bits(pos.z)
        );
    }

    public static void RecordTriggerHurt(int pawnObjectId, int damage, int healthBefore, Vector3 pos)
    {
        byte clampedHealth = (byte)Mathf.Clamp(healthBefore, 0, 255);
        PushLifecycle(
            GameEventType.TriggerHurtEntered,
            GameEventFlags.None,
            sub: clampedHealth,
            pawnObjectId,
            damage,
            BitConverter.SingleToInt32Bits(pos.x),
            BitConverter.SingleToInt32Bits(pos.y),
            BitConverter.SingleToInt32Bits(pos.z)
        );
    }

    public static void RecordPawnDamaged(bool asServer, int objectId, bool isOwner, int amount, int prevHealth, int nextHealth, Vector3 pos)
    {
        GameEventFlags extra = isOwner ? GameEventFlags.IsOwner : GameEventFlags.None;
        int packed = ((Mathf.Clamp(amount, 0, 0xFFFF) & 0xFFFF) << 16)
            | ((Mathf.Clamp(prevHealth, 0, 255) & 0xFF) << 8)
            | (Mathf.Clamp(nextHealth, 0, 255) & 0xFF);
        PushLifecycle(
            GameEventType.PawnDamaged,
            extra,
            sub: (byte)(asServer ? 1 : 0),
            objectId,
            packed,
            BitConverter.SingleToInt32Bits(pos.x),
            BitConverter.SingleToInt32Bits(pos.y),
            BitConverter.SingleToInt32Bits(pos.z)
        );
    }

    // -------------------- PROJECTILE RECORDER --------------------

    public static void RecordProjectile(int objectId, uint startMs, Vector3 spawnPos, Vector3 endPos)
    {
        RecordProjectileAt(objectId, startMs, NowMs, spawnPos, endPos);
    }

    public static void RecordProjectileAt(int objectId, uint startMs, uint endMs, Vector3 spawnPos, Vector3 endPos)
    {
        uint delta = endMs >= startMs ? endMs - startMs : 0u;
        ushort durationMs = delta > ushort.MaxValue ? ushort.MaxValue : (ushort)delta;
        ushort packedId = (ushort)(objectId & 0xFFFF);
        uint idAndDuration = ((uint)packedId << 16) | durationMs;

        var record = new ProjectileRecord(startMs, idAndDuration, spawnPos, endPos);
        int slot = _projectileTotal % ProjectileCapacity;
        _projectiles[slot] = record;
        _projectileTotal++;

#if UNITY_WEBGL && !UNITY_EDITOR
        Arena_PushProjectileRecord(
            unchecked((int)startMs),
            unchecked((int)idAndDuration),
            BitConverter.SingleToInt32Bits(spawnPos.x),
            BitConverter.SingleToInt32Bits(spawnPos.y),
            BitConverter.SingleToInt32Bits(spawnPos.z),
            BitConverter.SingleToInt32Bits(endPos.x),
            BitConverter.SingleToInt32Bits(endPos.y),
            BitConverter.SingleToInt32Bits(endPos.z)
        );
#endif
    }

    // -------------------- READBACK (FOR TESTS & DIAGNOSTICS) --------------------

    public static int ReadLifecycle(int afterSeq, List<LifecycleRecord> destination)
    {
        if (destination == null) throw new ArgumentNullException(nameof(destination));
        destination.Clear();

        int oldest = Math.Max(0, _lifecycleTotal - LifecycleCapacity);
        int start = Math.Max(oldest, afterSeq + 1);
        for (int seq = start; seq < _lifecycleTotal; seq++)
            destination.Add(_lifecycle[seq % LifecycleCapacity]);

        return _lifecycleTotal - 1;
    }

    public static int ReadProjectiles(int afterSeq, List<ProjectileRecord> destination)
    {
        if (destination == null) throw new ArgumentNullException(nameof(destination));
        destination.Clear();

        int oldest = Math.Max(0, _projectileTotal - ProjectileCapacity);
        int start = Math.Max(oldest, afterSeq + 1);
        for (int seq = start; seq < _projectileTotal; seq++)
            destination.Add(_projectiles[seq % ProjectileCapacity]);

        return _projectileTotal - 1;
    }

    // -------------------- INTERNALS --------------------

    private static void PushLifecycle(
        GameEventType type,
        GameEventFlags extraFlags,
        byte sub,
        int p0,
        int p1,
        int p2,
        int p3,
        int p4)
    {
        uint timeMs = NowMs;
        ReadNetworkClock(out uint tick, out byte tickRate, out GameEventFlags netFlags);
        GameEventFlags flags = netFlags | extraFlags;
        uint header = ((uint)type << 24) | ((uint)flags << 16) | ((uint)tickRate << 8) | sub;

        int slot = _lifecycleTotal % LifecycleCapacity;
        _lifecycle[slot] = new LifecycleRecord(timeMs, tick, header, p0, p1, p2, p3, p4);
        _lifecycleTotal++;

#if UNITY_WEBGL && !UNITY_EDITOR
        Arena_PushLifecycleEvent(
            unchecked((int)timeMs),
            unchecked((int)tick),
            unchecked((int)header),
            p0, p1, p2, p3, p4
        );
#endif
    }

    private static void ReadNetworkClock(out uint tick, out byte tickRate, out GameEventFlags flags)
    {
        tick = 0;
        tickRate = 0;
        flags = GameEventFlags.None;

        var instances = NetworkManager.Instances;
        if (instances == null || instances.Count == 0)
            return;

        NetworkManager nm = instances[0];
        if (nm == null)
            return;

        if (nm.IsServerStarted) flags |= GameEventFlags.IsServer;
        if (nm.IsClientStarted) flags |= GameEventFlags.IsClient;

        TimeManager tm = nm.TimeManager;
        if (tm != null)
        {
            tick = tm.Tick;
            tickRate = (byte)Math.Min((int)tm.TickRate, 255);
        }
    }

    public static GameViewId ToViewId(View view)
    {
        if (view == null) return GameViewId.None;
        return view switch
        {
            MainMenuView => GameViewId.MainMenu,
            LoadingView => GameViewId.Loading,
            LobbyView => GameViewId.Lobby,
            PregameCountdownView => GameViewId.PregameCountdown,
            FirstSpawnView => GameViewId.FirstSpawn,
            MainView => GameViewId.Main,
            DeathView => GameViewId.Death,
            PostgameCountdownView => GameViewId.PostgameCountdown,
            PauseView => GameViewId.Pause,
            SettingsView => GameViewId.Settings,
            RoomBrowserView => GameViewId.RoomBrowser,
            HostOptionsView => GameViewId.HostOptions,
            DebugView => GameViewId.Debug,
            CharacterSelectorView => GameViewId.CharacterSelector,
            _ => GameViewId.None,
        };
    }

    private static int ClampSecondsToMs(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds))
            return 0;
        double ms = Math.Round(seconds * 1000.0);
        if (ms > int.MaxValue) return int.MaxValue;
        if (ms < int.MinValue) return int.MinValue;
        return (int)ms;
    }
}

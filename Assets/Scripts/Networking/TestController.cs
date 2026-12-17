using System;
using System.Globalization;
using System.Runtime.InteropServices;
using UnityEngine;

/// <summary>
/// Debug-only virtual controller that drives the local player through the same input seam a human uses
/// (movement, look angles, fire trigger, ready-up, upgrade picks). Active only when <see cref="Debug.isDebugBuild"/>
/// is true; completely inactive in release builds.
/// </summary>
public sealed class TestController : MonoBehaviour
{
    public static bool InputActive { get; private set; }
    public static Vector2 Move { get; private set; }
    public static bool HasLook { get; private set; }
    public static float LookYaw { get; private set; }
    public static float LookPitch { get; private set; }
    public static bool AttackHeld { get; private set; }
    public static bool AttackPressedThisFrame { get; private set; }
    public static bool AttackReleasedThisFrame { get; private set; }
    public static bool JumpHeld { get; private set; }
    public static bool JumpPressedThisFrame { get; private set; }

    private static bool _prevAttackHeld;
    private static bool _prevJumpHeld;
    private static bool _pendingReady;
    private static TestController _instance;

#if UNITY_WEBGL && !UNITY_EDITOR
    [DllImport("__Internal")]
    private static extern void ArenaTest_EnsureInit();

    [DllImport("__Internal")]
    private static extern string ArenaTest_PopCommand();
#endif

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics()
    {
        Clear();
        _instance = null;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        if (!Debug.isDebugBuild || _instance != null)
            return;

        var go = new GameObject(nameof(TestController));
        DontDestroyOnLoad(go);
        _instance = go.AddComponent<TestController>();

#if UNITY_WEBGL && !UNITY_EDITOR
        ArenaTest_EnsureInit();
#endif
    }

    public static void Clear()
    {
        InputActive = false;
        Move = Vector2.zero;
        HasLook = false;
        LookYaw = 0f;
        LookPitch = 0f;
        AttackHeld = false;
        AttackPressedThisFrame = false;
        AttackReleasedThisFrame = false;
        JumpHeld = false;
        JumpPressedThisFrame = false;
        _prevAttackHeld = false;
        _prevJumpHeld = false;
        _pendingReady = false;
    }

    public static void SetReady()
    {
        if (!Debug.isDebugBuild) return;
        _pendingReady = true;
        TrySendReady();
    }

    public static void SetLook(float yaw, float pitch)
    {
        if (!Debug.isDebugBuild) return;
        InputActive = true;
        HasLook = true;
        LookYaw = yaw;
        LookPitch = Mathf.Clamp(pitch, -90f, 90f);
    }

    public static void SetMove(float x, float y)
    {
        if (!Debug.isDebugBuild) return;
        InputActive = true;
        Move = new Vector2(Mathf.Clamp(x, -1f, 1f), Mathf.Clamp(y, -1f, 1f));
    }

    public static void SetAttack(bool held)
    {
        if (!Debug.isDebugBuild) return;
        InputActive = true;
        AttackHeld = held;
    }

    public static void SetJump(bool held)
    {
        if (!Debug.isDebugBuild) return;
        InputActive = true;
        JumpHeld = held;
    }

    public static void PickUpgrade(int slot)
    {
        if (!Debug.isDebugBuild) return;
        NetworkPlayer local = NetworkPlayer.LocalInstance;
        if (local != null && local.IsSpawned)
            local.PickUpgrade(slot);
    }

    /// <summary>
    /// Advances per-frame trigger edges. Called from <see cref="Update"/> (and directly in unit tests).
    /// </summary>
    public static void StepFrame()
    {
        AttackPressedThisFrame = AttackHeld && !_prevAttackHeld;
        AttackReleasedThisFrame = !AttackHeld && _prevAttackHeld;
        _prevAttackHeld = AttackHeld;

        JumpPressedThisFrame = JumpHeld && !_prevJumpHeld;
        _prevJumpHeld = JumpHeld;
    }

    /// <summary>
    /// Parses and executes a single space-delimited command from JS or a test harness.
    /// </summary>
    public static bool ExecuteCommand(string command)
    {
        if (!Debug.isDebugBuild || string.IsNullOrWhiteSpace(command))
            return false;

        string[] parts = command.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return false;

        switch (parts[0].ToLowerInvariant())
        {
            case "ready":
                SetReady();
                return true;

            case "look":
                if (parts.Length >= 3
                    && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float yaw)
                    && float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float pitch))
                {
                    SetLook(yaw, pitch);
                    return true;
                }
                return false;

            case "move":
                if (parts.Length >= 3
                    && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float mx)
                    && float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float my))
                {
                    SetMove(mx, my);
                    return true;
                }
                return false;

            case "attack":
                if (parts.Length >= 2)
                {
                    bool held = parts[1] == "1" || parts[1].Equals("true", StringComparison.OrdinalIgnoreCase);
                    SetAttack(held);
                    return true;
                }
                return false;

            case "jump":
                if (parts.Length >= 2)
                {
                    bool held = parts[1] == "1" || parts[1].Equals("true", StringComparison.OrdinalIgnoreCase);
                    SetJump(held);
                    return true;
                }
                return false;

            case "pick":
                if (parts.Length >= 2 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int slot))
                {
                    PickUpgrade(slot);
                    return true;
                }
                return false;

            case "clear":
                Clear();
                return true;

            default:
                return false;
        }
    }

    private void Update()
    {
        if (!Debug.isDebugBuild)
            return;

#if UNITY_WEBGL && !UNITY_EDITOR
        while (true)
        {
            string cmd = ArenaTest_PopCommand();
            if (string.IsNullOrEmpty(cmd))
                break;
            ExecuteCommand(cmd);
        }
#endif

        if (_pendingReady)
            TrySendReady();

        StepFrame();
    }

    private static void TrySendReady()
    {
        NetworkPlayer local = NetworkPlayer.LocalInstance;
        if (local == null || !local.IsSpawned)
            return;

        _pendingReady = false;
        if (!local.IsReady.Value)
            local.ServerSetIsReady(true);
    }
}

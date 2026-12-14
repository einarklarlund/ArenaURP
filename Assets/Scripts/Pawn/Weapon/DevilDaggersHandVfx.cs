using UnityEngine;

/// <summary>
/// What the Devil Daggers hand is physically doing right now.
/// Drives the Animator, charge particles, and charge capacitor from one shared state.
/// </summary>
public enum DevilDaggersHandPosture : byte
{
    Idle,
    Charging,
    Streaming,
}

/// <summary>
/// Physical parameters for the Devil Daggers hand's visual response:
/// a charge capacitor that builds while holding in the tap window,
/// a thermal reservoir that warms with firing and cools exponentially,
/// and a critically damped flash spring kicked by discrete shots and alt-fire discharges.
/// </summary>
[System.Serializable]
public struct DevilDaggersVfxConfig
{
    [Header("Charge Capacitor")]
    [Tooltip("Exponential rate (1/s) at which stored charge builds while holding during the alt-fire tap window.")]
    [Min(0f)] public float chargeRate;

    [Tooltip("Exponential rate (1/s) at which unspent charge bleeds off when charging ends without an alt-fire blast.")]
    [Min(0f)] public float chargeDrainRate;

    [Header("Thermal Reservoir")]
    [Tooltip("Exponential rate (1/s) at which firing heat radiates away back to darkest.")]
    [Min(0f)] public float heatCoolRate;

    [Tooltip("Thermal heat added by each primary shot. Sustains a warm glow that naturally runs hotter under fire-rate haste.")]
    [Range(0f, 1f)] public float primaryShotHeat;

    [Tooltip("Maximum steady-state thermal warmth built up by primary fire alone.")]
    [Range(0f, 1f)] public float primaryHeatCap;

    [Tooltip("Thermal heat left in the hand immediately after an alt-fire blast, cooling down during recovery.")]
    [Range(0f, 1f)] public float altFireDischargeHeat;

    [Tooltip("Multiplier converting thermal Heat (0..1) into the thermal point light's intensity. 0 disables the light.")]
    [Min(0f)] public float thermalLightIntensityMultiplier;

    [Header("Shot Flash Spring")]
    [Tooltip("Natural frequency (1/s) of the critically damped flash spring. An impulse crests at 1 / speed seconds (~0.029s at 35). 0 disables the spring.")]
    [Min(0f)] public float flashSpringSpeed;

    [Tooltip("Peak amplitude of each primary-fire flash impulse above the thermal baseline.")]
    [Range(0f, 1f)] public float primaryFlashPeak;

    [Tooltip("Emit a flash impulse every Nth primary shot (2 = every other shot, 1 = every shot).")]
    [Min(1)] public int primaryFlashStride;

    [Tooltip("Flash impulse layered onto an alt-fire discharge so the blast flares smoothly to full brightest.")]
    [Range(0f, 1f)] public float altFireFlashPeak;

    public static DevilDaggersVfxConfig Default => new()
    {
        chargeRate = 12f,
        chargeDrainRate = 10f,
        heatCoolRate = 6.5f,
        primaryShotHeat = 0.035f,
        primaryHeatCap = 0.25f,
        altFireDischargeHeat = 0.75f,
        thermalLightIntensityMultiplier = 2f,
        flashSpringSpeed = 35f,
        primaryFlashPeak = 0.38f,
        primaryFlashStride = 2,
        altFireFlashPeak = 0.6f,
    };
}

/// <summary>
/// Pure physical simulation of the Devil Daggers hand's visual state.
/// Combines a first-order charge capacitor and thermal reservoir with a critically damped flash spring
/// (matching Pawn's viewmodel jump/land spring), then projects the resulting energy onto shader blend weights.
/// </summary>
public struct DevilDaggersHandVfx
{
    private const float EulerE = 2.7182818f;
    private const float RestEpsilon = 1e-4f;

    /// <summary>Current physical posture of the hand.</summary>
    public DevilDaggersHandPosture Posture { get; private set; }

    /// <summary>Stored capacitor charge (0..1) built while holding during the alt-fire tap window.</summary>
    public float Charge { get; private set; }

    /// <summary>Thermal warmth (0..1) accumulated from shots and alt-fire discharges, cooling exponentially to 0.</summary>
    public float Heat { get; private set; }

    /// <summary>Transient luminous impulse from the critically damped shot-flash spring.</summary>
    public float Flash { get; private set; }

    /// <summary>Current velocity of the critically damped shot-flash spring.</summary>
    public float FlashVelocity { get; private set; }

    /// <summary>Combined luminous intensity (0..1): 0 = Darkest, 0.5 = Brighter, 1 = Brightest.</summary>
    public float Glow => Mathf.Clamp01(Mathf.Max(Charge, Heat + Mathf.Max(0f, Flash)));

    /// <summary>Shader _BlendWeights vector (x = Darkest, y = Brightest, z = Brighter) projected from <see cref="Glow"/>.</summary>
    public Vector4 BlendWeights => GlowToBlendWeights(Glow);

    /// <summary>Point light intensity derived directly from the thermal reservoir's <see cref="Heat"/>.</summary>
    public float EvaluateThermalLightIntensity(in DevilDaggersVfxConfig config) =>
        Mathf.Max(0f, config.thermalLightIntensityMultiplier) * Heat;

    /// <summary>Whether the hand's charge particle effect should currently be emitting.</summary>
    public bool ShouldPlayChargeEffect => Posture == DevilDaggersHandPosture.Charging;

    /// <summary>True when the hand is idle and every physical quantity has settled back to rest.</summary>
    public bool IsAtRest =>
        Posture == DevilDaggersHandPosture.Idle
        && Charge == 0f
        && Heat == 0f
        && Flash == 0f
        && FlashVelocity == 0f
        && !_altFiredPending;

    private bool _altFiredPending;
    private int _shotsSinceFlash;

    // Remote-observer inference state (when driving the hand solely from Pawn.IsFiring).
    private bool _remoteWasFiring;
    private float _remoteHoldTime;
    private float _remoteShotTimer;
    private float _remoteLockoutRemaining;

    /// <summary>Sets the hand's current posture (driven directly by owner firing logic or inferred remotely).</summary>
    public void SetPosture(DevilDaggersHandPosture posture)
    {
        if (posture == DevilDaggersHandPosture.Charging && Posture != DevilDaggersHandPosture.Charging)
            _shotsSinceFlash = 0;

        Posture = posture;
    }

    /// <summary>Injects thermal warmth and (every <see cref="DevilDaggersVfxConfig.primaryFlashStride"/> shots) a flash spring impulse.</summary>
    public void ImpulsePrimaryShot(in DevilDaggersVfxConfig config)
    {
        float warmed = Mathf.Min(config.primaryHeatCap, Heat + Mathf.Max(0f, config.primaryShotHeat));
        Heat = Mathf.Clamp01(Mathf.Max(Heat, warmed));

        int stride = Mathf.Max(1, config.primaryFlashStride);
        if (_shotsSinceFlash % stride == 0)
            AddFlashImpulse(config.primaryFlashPeak, config.flashSpringSpeed);

        _shotsSinceFlash = (_shotsSinceFlash + 1) % stride;
    }

    /// <summary>Discharges stored charge into an alt-fire thermal surge and flash spring kick, and queues the AltFired animator trigger.</summary>
    public void ImpulseAltFire(in DevilDaggersVfxConfig config)
    {
        Posture = DevilDaggersHandPosture.Idle;
        Charge = 0f;
        Heat = Mathf.Clamp01(Mathf.Max(Heat, config.altFireDischargeHeat));
        AddFlashImpulse(config.altFireFlashPeak, config.flashSpringSpeed);
        _altFiredPending = true;
        _shotsSinceFlash = 0;
    }

    /// <summary>Returns true once after an alt-fire discharge so the weapon can trigger its Animator.</summary>
    public bool ConsumeAltFiredTrigger()
    {
        if (!_altFiredPending)
            return false;

        _altFiredPending = false;
        return true;
    }

    /// <summary>
    /// Infers posture and firing impulses on remote observers from the holder's synced <see cref="Pawn.IsFiring"/> flag,
    /// feeding the exact same physical simulation the owner runs.
    /// </summary>
    public void ObserveRemoteTrigger(
        bool firing,
        float dt,
        float tapWindow,
        float shotCooldown,
        float altFireCooldown,
        bool hasAltFire,
        in DevilDaggersVfxConfig config)
    {
        if (dt > 0f && _remoteLockoutRemaining > 0f)
            _remoteLockoutRemaining = Mathf.Max(0f, _remoteLockoutRemaining - dt);

        bool releasedThisFrame = !firing && _remoteWasFiring;
        _remoteWasFiring = firing;

        if (releasedThisFrame)
        {
            if (hasAltFire && Posture == DevilDaggersHandPosture.Charging && _remoteHoldTime <= tapWindow)
            {
                ImpulseAltFire(in config);
                _remoteLockoutRemaining = Mathf.Max(0f, altFireCooldown);
            }
            else
            {
                SetPosture(DevilDaggersHandPosture.Idle);
            }
            return;
        }

        if (!firing)
        {
            SetPosture(DevilDaggersHandPosture.Idle);
            return;
        }

        // Still cooling down after an inferred alt-fire blast; wait before starting the next charge.
        if (hasAltFire && _remoteLockoutRemaining > 0f)
        {
            SetPosture(DevilDaggersHandPosture.Idle);
            return;
        }

        if (Posture == DevilDaggersHandPosture.Idle)
        {
            _remoteHoldTime = 0f;
            _remoteShotTimer = 0f;

            if (hasAltFire && tapWindow > 0f)
            {
                SetPosture(DevilDaggersHandPosture.Charging);
                return;
            }

            SetPosture(DevilDaggersHandPosture.Streaming);
            ImpulsePrimaryShot(in config);
            _remoteShotTimer = Mathf.Max(shotCooldown, 0.01f);
            return;
        }

        if (dt <= 0f)
            return;

        if (Posture == DevilDaggersHandPosture.Charging)
        {
            _remoteHoldTime += dt;
            if (_remoteHoldTime >= tapWindow)
            {
                SetPosture(DevilDaggersHandPosture.Streaming);
                ImpulsePrimaryShot(in config);
                _remoteShotTimer = Mathf.Max(shotCooldown, 0.01f);
            }
            return;
        }

        // Posture == Streaming
        float interval = Mathf.Max(shotCooldown, 0.01f);
        _remoteShotTimer -= dt;
        while (_remoteShotTimer <= 0f)
        {
            ImpulsePrimaryShot(in config);
            _remoteShotTimer += interval;
        }
    }

    /// <summary>Advances the charge capacitor, thermal decay, and critically damped flash spring by <paramref name="dt"/> seconds.</summary>
    public void Step(float dt, in DevilDaggersVfxConfig config)
    {
        if (dt <= 0f)
            return;

        // 1. Charge capacitor: RC charge while holding in the tap window, exponential bleed otherwise.
        if (Posture == DevilDaggersHandPosture.Charging)
        {
            Charge = config.chargeRate > 0f
                ? 1f - (1f - Charge) * Mathf.Exp(-config.chargeRate * dt)
                : 1f;
        }
        else
        {
            Charge = config.chargeDrainRate > 0f
                ? Charge * Mathf.Exp(-config.chargeDrainRate * dt)
                : 0f;
        }

        // 2. Thermal reservoir: continuous exponential cooling toward 0.
        Heat = config.heatCoolRate > 0f
            ? Heat * Mathf.Exp(-config.heatCoolRate * dt)
            : 0f;

        // 3. Critically damped shot-flash spring returning to 0 (same analytical step as Pawn's jump/land).
        float w = config.flashSpringSpeed;
        if (w > 0f)
        {
            float d = Flash;
            float v = FlashVelocity;
            float e = Mathf.Exp(-w * dt);
            Flash = (d + (v + w * d) * dt) * e;
            FlashVelocity = (v - (v + w * d) * w * dt) * e;
        }
        else
        {
            Flash = 0f;
            FlashVelocity = 0f;
        }

        // Snap microscopic tails to exact zero so the hand settles cleanly to rest.
        if (Posture != DevilDaggersHandPosture.Charging && Charge < RestEpsilon)
            Charge = 0f;
        if (Heat < RestEpsilon)
            Heat = 0f;
        if (Mathf.Abs(Flash) < RestEpsilon && Mathf.Abs(FlashVelocity) < RestEpsilon)
        {
            Flash = 0f;
            FlashVelocity = 0f;
        }
    }

    /// <summary>Resets all posture, energy, spring, and remote-inference state back to cold rest.</summary>
    public void Reset()
    {
        this = default;
    }

    /// <summary>
    /// Maps a 1D luminous intensity (0..1) across the three BirdHand textures:
    /// 0 = Darkest (1,0,0,0), 0.5 = Brighter (0,0,1,0), 1 = Brightest (0,1,0,0).
    /// </summary>
    public static Vector4 GlowToBlendWeights(float glow)
    {
        float g = Mathf.Clamp01(glow);
        if (g <= 0.5f)
        {
            float t = g * 2f;
            return new Vector4(1f - t, 0f, t, 0f);
        }
        else
        {
            float t = (g - 0.5f) * 2f;
            return new Vector4(0f, t, 1f - t, 0f);
        }
    }

    private void AddFlashImpulse(float peak, float springSpeed)
    {
        if (peak <= 0f || springSpeed <= 0f)
            return;

        // For a critically damped spring x(t) = v0 * t * exp(-w * t), peak height is v0 / (e * w) at t = 1 / w.
        FlashVelocity += peak * EulerE * springSpeed;
    }
}

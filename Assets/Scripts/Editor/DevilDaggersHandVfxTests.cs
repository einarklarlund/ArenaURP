using NUnit.Framework;
using UnityEngine;

/// <summary>
/// Unit tests for the pure physical Devil Daggers hand VFX core (<see cref="DevilDaggersHandVfx"/>).
/// </summary>
public class DevilDaggersHandVfxTests
{
    private readonly DevilDaggersVfxConfig _config = DevilDaggersVfxConfig.Default;

    [Test]
    public void StartsAtRest_WithDarkestBlendWeights()
    {
        var hand = new DevilDaggersHandVfx();

        Assert.AreEqual(DevilDaggersHandPosture.Idle, hand.Posture);
        Assert.IsTrue(hand.IsAtRest);
        Assert.IsFalse(hand.ShouldPlayChargeEffect);
        Assert.AreEqual(0f, hand.Glow);
        Assert.AreEqual(new Vector4(1f, 0f, 0f, 0f), hand.BlendWeights);
    }

    [Test]
    public void Charging_BuildsCapacitorTowardBrightest_AndPlaysChargeEffect()
    {
        var hand = new DevilDaggersHandVfx();
        hand.SetPosture(DevilDaggersHandPosture.Charging);

        Assert.IsTrue(hand.ShouldPlayChargeEffect);

        float prev = 0f;
        for (int i = 0; i < 12; i++) // 0.20s at 60 fps
        {
            hand.Step(1f / 60f, in _config);
            Assert.That(hand.Charge, Is.GreaterThan(prev));
            prev = hand.Charge;
        }

        Assert.That(hand.Charge, Is.GreaterThan(0.85f));
        Assert.That(hand.Glow, Is.GreaterThan(0.85f));
        Assert.That(hand.BlendWeights.y, Is.GreaterThan(0.7f), "should be mostly Brightest near end of tap window");
    }

    [Test]
    public void ChargingCanceled_BleedsOffSmoothlyToRest()
    {
        var hand = new DevilDaggersHandVfx();
        hand.SetPosture(DevilDaggersHandPosture.Charging);
        StepFor(ref hand, 0.2f);
        float peak = hand.Charge;

        hand.SetPosture(DevilDaggersHandPosture.Idle);
        Assert.IsFalse(hand.ShouldPlayChargeEffect);

        hand.Step(0.05f, in _config);
        Assert.That(hand.Charge, Is.LessThan(peak).And.GreaterThan(0.1f), "charge bleeds smoothly instead of snapping");

        StepFor(ref hand, 1.5f);
        Assert.IsTrue(hand.IsAtRest);
    }

    [Test]
    public void PrimaryShot_FlashSpringCrestsSmoothlyAtInverseOmega_AndDecays()
    {
        var config = DevilDaggersVfxConfig.Default;
        config.primaryShotHeat = 0f; // isolate the critically damped flash spring

        var hand = new DevilDaggersHandVfx();
        hand.ImpulsePrimaryShot(in config);

        // Immediately before stepping, position is still 0 (smooth attack, no 1-frame snap).
        Assert.AreEqual(0f, hand.Flash);
        Assert.That(hand.FlashVelocity, Is.GreaterThan(0f));

        // Critically damped impulse peaks at t = 1 / w with height = primaryFlashPeak.
        float peakTime = 1f / config.flashSpringSpeed;
        hand.Step(peakTime, in config);
        Assert.AreEqual(config.primaryFlashPeak, hand.Flash, 0.005f);

        // After settling, decays smoothly back to 0 without going negative.
        for (int i = 0; i < 60; i++)
        {
            hand.Step(1f / 60f, in config);
            Assert.That(hand.Flash, Is.GreaterThanOrEqualTo(0f));
        }

        Assert.IsTrue(hand.IsAtRest);
    }

    [Test]
    public void PrimaryFireStride_OnlyKicksFlashSpringEveryNthShot()
    {
        var config = DevilDaggersVfxConfig.Default;
        config.primaryFlashStride = 2;

        var hand = new DevilDaggersHandVfx();

        hand.ImpulsePrimaryShot(in config);
        float velAfterFirst = hand.FlashVelocity;
        Assert.That(velAfterFirst, Is.GreaterThan(0f), "first shot kicks the flash spring");

        hand.ImpulsePrimaryShot(in config);
        Assert.AreEqual(velAfterFirst, hand.FlashVelocity, 1e-5f, "second shot skips the flash spring");
        Assert.That(hand.Heat, Is.GreaterThan(config.primaryShotHeat), "every shot still contributes thermal heat");

        hand.ImpulsePrimaryShot(in config);
        Assert.That(hand.FlashVelocity, Is.GreaterThan(velAfterFirst), "third shot kicks the flash spring again");
    }

    [Test]
    public void HigherFireRate_RunsVisiblyHotter_PurelyFromPhysics()
    {
        float normalAvgGlow = MeasureSteadyStreamingGlow(shotInterval: 0.05f);
        float hastedAvgGlow = MeasureSteadyStreamingGlow(shotInterval: 0.05f / 1.5f);

        Assert.That(hastedAvgGlow, Is.GreaterThan(normalAvgGlow + 0.05f));
    }

    [Test]
    public void AltFireDischarge_DumpsCharge_FlaresToBrightest_QueuesTriggerOnce_AndCoolsDown()
    {
        var hand = new DevilDaggersHandVfx();
        hand.SetPosture(DevilDaggersHandPosture.Charging);
        StepFor(ref hand, 0.08f);
        Assert.That(hand.Charge, Is.GreaterThan(0.5f));

        hand.ImpulseAltFire(in _config);

        Assert.AreEqual(DevilDaggersHandPosture.Idle, hand.Posture);
        Assert.AreEqual(0f, hand.Charge, "stored capacitor charge is consumed by the blast");
        Assert.IsTrue(hand.ConsumeAltFiredTrigger());
        Assert.IsFalse(hand.ConsumeAltFiredTrigger(), "AltFired trigger should only fire once");

        // Flares smoothly to full Brightest within ~20ms.
        hand.Step(0.02f, in _config);
        Assert.AreEqual(1f, hand.Glow, 0.01f);
        Assert.AreEqual(new Vector4(0f, 1f, 0f, 0f), hand.BlendWeights);

        // Cools through Brighter back toward Darkest over recovery.
        StepFor(ref hand, 0.15f);
        Assert.That(hand.Glow, Is.LessThan(0.75f).And.GreaterThan(0.15f));

        StepFor(ref hand, 1.5f);
        Assert.IsTrue(hand.IsAtRest);
    }

    [Test]
    public void GlowToBlendWeights_MapsStopsCleanly_AndSumsToOne()
    {
        Assert.AreEqual(new Vector4(1f, 0f, 0f, 0f), DevilDaggersHandVfx.GlowToBlendWeights(0f));
        Assert.AreEqual(new Vector4(0f, 0f, 1f, 0f), DevilDaggersHandVfx.GlowToBlendWeights(0.5f));
        Assert.AreEqual(new Vector4(0f, 1f, 0f, 0f), DevilDaggersHandVfx.GlowToBlendWeights(1f));
        Assert.AreEqual(new Vector4(1f, 0f, 0f, 0f), DevilDaggersHandVfx.GlowToBlendWeights(-0.5f));
        Assert.AreEqual(new Vector4(0f, 1f, 0f, 0f), DevilDaggersHandVfx.GlowToBlendWeights(2f));

        for (int i = 0; i <= 20; i++)
        {
            Vector4 w = DevilDaggersHandVfx.GlowToBlendWeights(i / 20f);
            Assert.AreEqual(1f, w.x + w.y + w.z, 1e-5f);
            Assert.AreEqual(0f, w.w);
        }
    }

    [Test]
    public void RemoteObserver_ShortTapFiresAltFire_AndRespectsLockoutCooldown()
    {
        var hand = new DevilDaggersHandVfx();
        const float dt = 1f / 60f;
        const float tapWindow = 0.2f;
        const float cooldown = 0.05f;
        const float altFireCooldown = 0.4f;

        // Press and hold for 0.08s -> Charging
        for (int i = 0; i < 5; i++)
        {
            hand.ObserveRemoteTrigger(true, dt, tapWindow, cooldown, altFireCooldown, true, in _config);
            hand.Step(dt, in _config);
        }
        Assert.AreEqual(DevilDaggersHandPosture.Charging, hand.Posture);

        // Release within tap window -> AltFire discharge
        hand.ObserveRemoteTrigger(false, dt, tapWindow, cooldown, altFireCooldown, true, in _config);
        Assert.AreEqual(DevilDaggersHandPosture.Idle, hand.Posture);
        Assert.IsTrue(hand.ConsumeAltFiredTrigger());

        // Immediately holding again during altFireCooldown stays Idle until lockout expires
        for (int i = 0; i < 12; i++) // 0.2s < 0.4s
        {
            hand.ObserveRemoteTrigger(true, dt, tapWindow, cooldown, altFireCooldown, true, in _config);
            hand.Step(dt, in _config);
        }
        Assert.AreEqual(DevilDaggersHandPosture.Idle, hand.Posture);

        // Once lockout completes, holding enters Charging
        for (int i = 0; i < 15; i++) // another 0.25s -> past 0.4s
        {
            hand.ObserveRemoteTrigger(true, dt, tapWindow, cooldown, altFireCooldown, true, in _config);
            hand.Step(dt, in _config);
        }
        Assert.AreEqual(DevilDaggersHandPosture.Charging, hand.Posture);
    }

    [Test]
    public void RemoteObserver_HoldPastTapWindow_TransitionsToStreamingAndPulses()
    {
        var hand = new DevilDaggersHandVfx();
        const float dt = 1f / 60f;

        for (int i = 0; i < 24; i++) // 0.40s > 0.20s tap window
        {
            hand.ObserveRemoteTrigger(true, dt, 0.2f, 0.05f, 0.4f, true, in _config);
            hand.Step(dt, in _config);
        }

        Assert.AreEqual(DevilDaggersHandPosture.Streaming, hand.Posture);
        Assert.IsFalse(hand.ConsumeAltFiredTrigger());
        Assert.That(hand.Heat, Is.GreaterThan(0f));
        Assert.That(hand.Glow, Is.GreaterThan(0.15f));
    }

    [Test]
    public void ThermalLightIntensity_ReflectsHeatReservoir_NotCapacitorCharge()
    {
        var hand = new DevilDaggersHandVfx();
        Assert.AreEqual(0f, hand.EvaluateThermalLightIntensity(in _config));

        // Charging builds capacitor Charge, not thermal Heat, so the thermal light stays off.
        hand.SetPosture(DevilDaggersHandPosture.Charging);
        StepFor(ref hand, 0.2f);
        Assert.That(hand.Charge, Is.GreaterThan(0.8f));
        Assert.AreEqual(0f, hand.EvaluateThermalLightIntensity(in _config));

        // Alt-fire dumps thermal heat -> light flares proportionally to Heat * thermalLightIntensityMultiplier.
        hand.ImpulseAltFire(in _config);
        Assert.AreEqual(2f, _config.thermalLightIntensityMultiplier);
        float expected = _config.thermalLightIntensityMultiplier * _config.altFireDischargeHeat;
        Assert.AreEqual(expected, hand.EvaluateThermalLightIntensity(in _config), 1e-4f);

        // Cools back to 0 as Heat decays.
        StepFor(ref hand, 1.5f);
        Assert.AreEqual(0f, hand.EvaluateThermalLightIntensity(in _config));
    }

    [Test]
    public void Reset_ClearsAllState()
    {
        var hand = new DevilDaggersHandVfx();
        hand.SetPosture(DevilDaggersHandPosture.Charging);
        StepFor(ref hand, 0.1f);
        hand.ImpulseAltFire(in _config);

        hand.Reset();

        Assert.IsTrue(hand.IsAtRest);
        Assert.IsFalse(hand.ConsumeAltFiredTrigger());
        Assert.AreEqual(new Vector4(1f, 0f, 0f, 0f), hand.BlendWeights);
    }

    // -------------------- HELPERS --------------------

    private void StepFor(ref DevilDaggersHandVfx hand, float duration)
    {
        const float dt = 1f / 60f;
        int steps = Mathf.CeilToInt(duration / dt);
        for (int i = 0; i < steps; i++)
            hand.Step(dt, in _config);
    }

    private float MeasureSteadyStreamingGlow(float shotInterval)
    {
        var hand = new DevilDaggersHandVfx();
        hand.SetPosture(DevilDaggersHandPosture.Streaming);

        const float dt = 1f / 60f;
        float shotTimer = 0f;
        float glowSum = 0f;
        int sampleCount = 0;

        for (int i = 0; i < 60; i++) // 1.0s of streaming; sample the second half after warmup
        {
            shotTimer -= dt;
            while (shotTimer <= 0f)
            {
                hand.ImpulsePrimaryShot(in _config);
                shotTimer += shotInterval;
            }
            hand.Step(dt, in _config);

            if (i >= 30)
            {
                glowSum += hand.Glow;
                sampleCount++;
            }
        }

        return glowSum / sampleCount;
    }
}

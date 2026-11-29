using SchoolVJ.Core;
using SchoolVJ.Core.Sources;

namespace SchoolVJ.Tests;

/// <summary>
/// The strobe path drives real projectors at a real audience, so the frequency cap
/// is the single most important invariant in the program. These tests attack it from
/// every direction an attacker (or a careless operator) could come from: a project
/// file, a UI slider, a generator parameter, or a default-constructed context.
/// </summary>
public class StrobeSafetyTests
{
    private static BeamSource StrobeSource(float hz, float depth = 1f) => new()
    {
        StrobeHz = new AnimatedParam(hz, 0f, 60f),
        StrobeDepth = new AnimatedParam(depth, 0f, 1f),
    };

    /// <summary>Counts on/off transitions of the square gate over a sampling window.</summary>
    private static int CountTransitions(Func<double, float> sample, double duration, double hz)
    {
        int transitions = 0;
        bool previous = sample(0.0) > 0.5f;
        double dt = 1.0 / (hz * 20.0);
        for (double t = dt; t < duration; t += dt)
        {
            bool now = sample(t) > 0.5f;
            if (now != previous) transitions++;
            previous = now;
        }
        return transitions;
    }

    [Fact]
    public void ZeroDepth_never_gates()
    {
        var src = StrobeSource(12f, depth: 0f);
        var f = new FrameContext { Time = 0.03, StrobeMaxHz = 12f };
        Assert.Equal(1f, src.StrobeFactor(f), 5);
    }

    [Fact]
    public void ZeroRate_never_gates()
    {
        var src = StrobeSource(0f);
        var f = new FrameContext { Time = 0.03, StrobeMaxHz = 12f };
        Assert.Equal(1f, src.StrobeFactor(f), 5);
    }

    [Fact]
    public void RequestedRateAboveCap_is_clamped_to_the_cap()
    {
        // The UI strobe pad deliberately asks for twice the cap; the engine must win.
        float cap = 8f;
        var src = StrobeSource(cap * 2f);
        var f = new FrameContext { Time = 0.0, StrobeMaxHz = cap };

        int transitions = CountTransitions(t => src.StrobeFactor(f with { Time = t }), duration: 4.0, hz: 2000);
        double hz = transitions / 2.0 / 4.0;
        Assert.True(hz <= cap + 0.001, $"measured {hz:0.###} Hz, cap was {cap} Hz");
    }

    [Fact]
    public void DefaultFrameContext_is_bounded_by_the_absolute_ceiling()
    {
        // default(FrameContext) is what a careless caller would pass. It must not
        // be a licence to strobe at any rate.
        var src = StrobeSource(60f);
        var f = default(FrameContext);
        Assert.Equal((float)StrobeLimiter.AbsoluteMaxHz, f.StrobeMaxHz, 3);

        int transitions = CountTransitions(t => src.StrobeFactor(f with { Time = t }), duration: 4.0, hz: 4000);
        double hz = transitions / 2.0 / 4.0;
        Assert.True(hz <= StrobeLimiter.AbsoluteMaxHz + 0.001,
            $"measured {hz:0.###} Hz, absolute ceiling was {StrobeLimiter.AbsoluteMaxHz} Hz");
    }

    [Fact]
    public void NonPositiveContextCap_falls_back_to_the_absolute_ceiling()
    {
        var f = new FrameContext { StrobeMaxHz = 0f };
        Assert.Equal((float)StrobeLimiter.AbsoluteMaxHz, f.StrobeMaxHz, 3);
    }

    [Fact]
    public void StrobeFactor_always_stays_in_range()
    {
        var src = StrobeSource(15f, depth: 1f);
        var f = new FrameContext { Time = 0, StrobeMaxHz = 12f };
        for (int i = 0; i < 5000; i++)
        {
            double t = i * 0.0007;
            float v = src.StrobeFactor(f with { Time = t });
            Assert.InRange(v, 0f, 1f);
        }
    }

    [Fact]
    public void ReducedMotion_keeps_the_beat_but_never_goes_fully_dark()
    {
        var src = StrobeSource(10f, depth: 1f);
        var full = new FrameContext { Time = 0, StrobeMaxHz = 12f };
        var reduced = full with { ReducedMotion = true };

        // Find a frame where the unrestricted gate is fully off.
        double offTime = -1;
        for (int i = 0; i < 1000; i++)
        {
            double t = i * 0.001;
            if (src.StrobeFactor(full with { Time = t }) < 1e-4f) { offTime = t; break; }
        }
        Assert.True(offTime >= 0, "expected the square wave to have an off phase");

        float reducedValue = src.StrobeFactor(reduced with { Time = offTime });
        Assert.True(reducedValue > 0f, "reduced motion must not black the beam out completely");
    }

    [Fact]
    public void StrobeDepth_partial_depth_limits_the_swing()
    {
        var half = StrobeSource(10f, depth: 0.5f);
        var f = new FrameContext { Time = 0, StrobeMaxHz = 12f };
        float lo = float.MaxValue, hi = float.MinValue;
        for (int i = 0; i < 1000; i++)
        {
            float v = half.StrobeFactor(f with { Time = i * 0.001 });
            lo = MathF.Min(lo, v);
            hi = MathF.Max(hi, v);
        }
        Assert.InRange(lo, 0.49f, 0.51f);
        Assert.InRange(hi, 0.99f, 1.01f);
    }

    [Fact]
    public void StrobeShape_sine_spends_more_time_mid_range_than_square()
    {
        // Both shapes span the full 0..1 range. The difference that matters for
        // photosensitivity is dwell time: a square snaps between the extremes,
        // a sine passes through the middle, so a sine at the same rate is gentler.
        var square = StrobeSource(10f);
        var sine = StrobeSource(10f);
        sine.StrobeShape = StrobeWave.Sine;

        var f = new FrameContext { Time = 0, StrobeMaxHz = 12f };
        int squareMid = 0, sineMid = 0;
        const int samples = 2000;
        for (int i = 0; i < samples; i++)
        {
            double t = i * 0.0005;
            if (square.StrobeFactor(f with { Time = t }) is > 0.15f and < 0.85f) squareMid++;
            if (sine.StrobeFactor(f with { Time = t }) is > 0.15f and < 0.85f) sineMid++;
        }

        Assert.True(sineMid > squareMid,
            $"sine should dwell mid-range more often: sine {sineMid}, square {squareMid}");
        // A hard square should essentially never sit between the rails.
        Assert.True(squareMid < samples * 0.02, $"square dwelled mid-range {squareMid}/{samples}");
    }

    [Fact]
    public void PhaseOffset_shifts_the_gate_but_not_the_rate()
    {
        var a = StrobeSource(10f);
        var b = StrobeSource(10f);
        b.PhaseOffset = new AnimatedParam(180f);
        var f = new FrameContext { Time = 0, StrobeMaxHz = 12f };
        // Half a period apart, so the two gates are complements.
        for (int i = 0; i < 100; i++)
        {
            double t = i * 0.001;
            float va = a.StrobeFactor(f with { Time = t });
            float vb = b.StrobeFactor(f with { Time = t });
            Assert.True(MathF.Abs(va - vb) > 0.9f, $"expected complementary gates at t={t}: {va} vs {vb}");
        }
    }

    [Fact]
    public void ModulationFactor_is_pulse_times_strobe()
    {
        var src = new BeamSource
        {
            PulseSpeed = new AnimatedParam(1f),
            PulseDepth = new AnimatedParam(1f),
            StrobeHz = new AnimatedParam(5f),
            StrobeDepth = new AnimatedParam(1f),
        };
        var f = new FrameContext { Time = 0.37, StrobeMaxHz = 12f };
        Assert.Equal(src.PulseFactor(f) * src.StrobeFactor(f), src.ModulationFactor(f), 5);
    }

    [Fact]
    public void StrobeParameters_survive_a_serialisation_round_trip()
    {
        var src = new BeamSource
        {
            StrobeHz = new AnimatedParam(7.5f, 0f, 60f),
            StrobeDepth = new AnimatedParam(0.6f, 0f, 1f),
            StrobeShape = StrobeWave.Sine,
        };
        var show = new Show();
        show.AddSource(src, show.Outputs);

        var back = ProjectSerializer.Clone(show);
        Assert.Single(back.Sources);

        var b = back.Sources.OfType<BeamSource>().Single();
        Assert.Equal(7.5f, b.StrobeHz.Base, 4);
        Assert.Equal(0.6f, b.StrobeDepth.Base, 4);
        Assert.Equal(StrobeWave.Sine, b.StrobeShape);
    }
}

/// <summary>The limiter that gates discrete transitions (the white flash pad).</summary>
public class StrobeLimiterTests
{
    [Fact]
    public void Configure_clamps_to_the_absolute_ceiling()
    {
        var l = new StrobeLimiter();
        l.Configure(1000);
        Assert.Equal(StrobeLimiter.AbsoluteMaxHz, l.MaxHz, 5);
    }

    [Fact]
    public void Configure_clamps_the_lower_bound()
    {
        var l = new StrobeLimiter();
        l.Configure(0);
        Assert.Equal(1.0, l.MaxHz, 5);
    }

    [Fact]
    public void Step_holds_the_state_when_the_gap_is_too_short()
    {
        var l = new StrobeLimiter();
        l.Configure(10);                       // 100 ms minimum gap
        Assert.True(l.Step(true, 0.0));
        Assert.False(l.Step(false, 0.05));    // 50 ms later: refused
        Assert.True(l.Step(false, 0.15));     // 150 ms later: granted
    }

    [Fact]
    public void Step_is_idempotent_while_the_state_is_unchanged()
    {
        var l = new StrobeLimiter();
        l.Configure(2);                        // very slow
        Assert.True(l.Step(true, 0.0));
        // Re-requesting the same state is not a transition and must not be blocked,
        // otherwise a held flash would flicker.
        Assert.True(l.Step(true, 0.001));
        Assert.True(l.Step(true, 0.002));
    }

    [Fact]
    public void Step_never_exceeds_the_cap_under_a_pathological_caller()
    {
        // Worst case: a caller that asks for a transition on every single sample,
        // i.e. someone mashing the flash key at 240 Hz.
        const double cap = 12;
        const int samples = 10000;
        const double hz = 240;

        var l = new StrobeLimiter();
        l.Configure(cap);
        l.Reset();

        bool state = false;
        int granted = 0;
        for (int i = 0; i < samples; i++)
        {
            double now = i / hz;
            if (!l.Step(!state, now)) continue;   // refused: the caller holds
            state = !state;
            granted++;
        }

        double measured = granted / (samples / hz);
        Assert.True(measured <= cap + 0.01,
            $"measured {measured:0.###} granted transitions/s, cap was {cap}");
    }

    [Fact]
    public void ReducedMotion_never_allows_a_higher_rate_than_normal()
    {
        var normal = new StrobeLimiter();
        var reduced = new StrobeLimiter();
        normal.Configure(4);
        reduced.Configure(4);
        reduced.ReducedMotion = true;

        int normalGranted = 0, reducedGranted = 0;
        for (int i = 0; i < 2000; i++)
        {
            double now = i / 120.0;
            if ((i / 2) % 2 == 0 && normal.Step(true, now)) normalGranted++;
            if ((i / 2) % 2 == 0 && reduced.Step(true, now)) reducedGranted++;
        }
        Assert.True(reducedGranted <= normalGranted);
    }

    [Fact]
    public void Reset_reopens_the_gate()
    {
        var l = new StrobeLimiter();
        l.Configure(2);
        l.Step(true, 0.0);
        l.Reset();
        // Immediately after a reset the very next request must be granted.
        Assert.True(l.Step(true, 0.0001));
    }
}

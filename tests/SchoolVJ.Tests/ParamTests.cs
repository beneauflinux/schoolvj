using SchoolVJ.Core;

namespace SchoolVJ.Tests;

/// <summary>
/// <see cref="AnimatedParam"/> is the single editing surface for every generator
/// parameter, so a bug here shows up as "the beam won't move" in front of an audience.
/// </summary>
public class AnimatedParamTests
{
    [Fact]
    public void Bare_param_returns_its_base_value()
    {
        var p = new AnimatedParam(2.5f);
        Assert.Equal(2.5f, p.Evaluate(0));
        Assert.Equal(2.5f, p.Evaluate(123.456));
        Assert.False(p.IsAnimated);
    }

    [Fact]
    public void Evaluate_respects_min_and_max()
    {
        var p = new AnimatedParam(1f, 0f, 2f) { Base = 99f };
        Assert.Equal(2f, p.Evaluate(0));

        p.Base = -99f;
        Assert.Equal(0f, p.Evaluate(0));
    }

    [Fact]
    public void Unbounded_params_accept_anything_finite()
    {
        var p = new AnimatedParam(0f) { Base = 1e9f };
        Assert.Equal(1e9f, p.Evaluate(0));
    }

    [Fact]
    public void Modulators_are_additive_and_animated()
    {
        var p = new AnimatedParam(1f, -10f, 10f);
        p.Modulators.Add(new OscillatorModulator { Kind = ModulatorKind.Sine, Rate = 1f, Amount = 2f });
        Assert.True(p.IsAnimated);

        // A sine with Amount 2 swings between 1-2 and 1+2.
        float lo = float.MaxValue, hi = float.MinValue;
        for (int i = 0; i < 1000; i++)
        {
            float v = p.Evaluate(i * 0.001);
            lo = MathF.Min(lo, v);
            hi = MathF.Max(hi, v);
        }
        Assert.InRange(lo, -1.001f, -0.999f);
        Assert.InRange(hi, 2.999f, 3.001f);
    }

    [Fact]
    public void Clamping_is_applied_after_the_modulators()
    {
        // Modulators can push outside the range; the clamp is the last word.
        var p = new AnimatedParam(1f, 0f, 2f);
        p.Modulators.Add(new OscillatorModulator { Kind = ModulatorKind.Sine, Rate = 1f, Amount = 5f });
        for (int i = 0; i < 200; i++)
            Assert.InRange(p.Evaluate(i * 0.01), 0f, 2f);
    }

    [Fact]
    public void Square_modulator_spends_half_its_time_on_each_rail()
    {
        const float rate = 4f;                 // one cycle every 0.25 s
        var m = new OscillatorModulator { Kind = ModulatorKind.Square, Rate = rate };

        // Sample exactly four whole cycles at 1000 samples per cycle, so the
        // measurement is the duty cycle and not where the grid happened to land.
        const int samplesPerCycle = 1000;
        const int cycles = 4;
        int high = 0, low = 0;
        for (int i = 0; i < samplesPerCycle * cycles; i++)
        {
            double t = i / (double)(samplesPerCycle * rate);
            if (m.Evaluate(t) > 0f) high++; else low++;
        }

        Assert.Equal(samplesPerCycle * cycles / 2, high);
        Assert.Equal(samplesPerCycle * cycles / 2, low);
    }

    [Fact]
    public void Square_modulator_swings_the_full_range()
    {
        // Every shape is documented as roughly [-1, 1]. A square that only ever
        // returned 0..1 would silently bias every parameter it drives upwards.
        var m = new OscillatorModulator { Kind = ModulatorKind.Square, Rate = 2f };
        float lo = float.MaxValue, hi = float.MinValue;
        for (int i = 0; i < 200; i++)
        {
            float v = m.Evaluate(i * 0.005);
            lo = MathF.Min(lo, v);
            hi = MathF.Max(hi, v);
        }
        Assert.Equal(-1f, lo, 4);
        Assert.Equal(1f, hi, 4);
    }

    [Fact]
    public void Modulator_phase_offsets_the_waveform()
    {
        var a = new OscillatorModulator { Kind = ModulatorKind.Sine, Rate = 1f, Phase = 0f };
        var b = new OscillatorModulator { Kind = ModulatorKind.Sine, Rate = 1f, Phase = 90f };
        // A quarter period apart, so at t=0 one is at zero and the other at its peak.
        Assert.Equal(0f, a.Evaluate(0), 3);
        Assert.Equal(1f, b.Evaluate(0), 3);
    }

    [Fact]
    public void Oscillators_stay_in_the_documented_range()
    {
        foreach (var kind in Enum.GetValues<ModulatorKind>())
        {
            var m = new OscillatorModulator { Kind = kind, Rate = 3.7f, Amount = 1f };
            for (int i = 0; i < 2000; i++)
            {
                float v = m.Evaluate(i * 0.0013);
                Assert.InRange(v, -1.001f, 1.001f);
            }
        }
    }

    [Fact]
    public void Value_noise_is_deterministic_and_bounded()
    {
        var m = new ValueNoiseModulator { Rate = 1f, Seed = 7 };
        for (int i = 0; i < 500; i++)
        {
            float a = m.Evaluate(i * 0.01);
            Assert.Equal(a, m.Evaluate(i * 0.01), 6);
            Assert.InRange(a, -1.001f, 1.001f);
        }
    }

    [Fact]
    public void Different_seeds_produce_different_noise()
    {
        var a = new ValueNoiseModulator { Rate = 1f, Seed = 1 };
        var b = new ValueNoiseModulator { Rate = 1f, Seed = 2 };
        bool differ = false;
        for (int i = 0; i < 100; i++)
            if (MathF.Abs(a.Evaluate(i * 0.05) - b.Evaluate(i * 0.05)) > 0.01f) differ = true;
        Assert.True(differ);
    }

    [Fact]
    public void Track_is_evaluated_before_modulators()
    {
        var p = new AnimatedParam(0f, -10f, 10f);
        p.Track = new AnimationTrack
        {
            Loop = false,
            Keys = { new Keyframe(0, 4f), new Keyframe(1, 6f) },
        };
        p.Modulators.Add(new OscillatorModulator { Kind = ModulatorKind.Sine, Rate = 0f, Amount = 0f });
        Assert.Equal(5f, p.Evaluate(0.5), 3);
    }

    [Fact]
    public void An_empty_track_is_ignored()
    {
        var p = new AnimatedParam(3f);
        p.Track = new AnimationTrack();
        Assert.Equal(3f, p.Evaluate(1));
        Assert.False(p.IsAnimated);
    }

    [Fact]
    public void Clone_is_deep()
    {
        var p = new AnimatedParam(1f, 0f, 5f);
        p.Modulators.Add(new OscillatorModulator { Kind = ModulatorKind.Saw, Rate = 2f, Amount = 1f });
        p.Track = new AnimationTrack { Keys = { new Keyframe(0, 0f), new Keyframe(2, 1f) } };

        var c = p.Clone();
        c.Base = 4f;
        c.Modulators[0].Amount = 9f;
        c.Track!.Keys[0].Value = 99f;

        Assert.Equal(1f, p.Base, 5);
        Assert.Equal(1f, p.Modulators[0].Amount, 5);
        Assert.Equal(0f, p.Track!.Keys[0].Value, 5);
    }
}

/// <summary>Keyframe interpolation.</summary>
public class AnimationTrackTests
{
    [Fact]
    public void Empty_track_is_zero()
    {
        Assert.Equal(0f, new AnimationTrack().Evaluate(1));
    }

    [Fact]
    public void Single_key_is_a_constant()
    {
        var t = new AnimationTrack { Keys = { new Keyframe(0, 7f) } };
        Assert.Equal(7f, t.Evaluate(0));
        Assert.Equal(7f, t.Evaluate(99));
    }

    [Fact]
    public void Times_before_and_after_the_ends_are_clamped()
    {
        var t = new AnimationTrack { Loop = false, Keys = { new Keyframe(1, 0f), new Keyframe(2, 10f) } };
        Assert.Equal(0f, t.Evaluate(0), 4);
        Assert.Equal(10f, t.Evaluate(3), 4);
    }

    [Fact]
    public void Interpolation_is_monotonic_between_two_keys()
    {
        var t = new AnimationTrack
        {
            Loop = false,
            Keys = { new Keyframe(0, 0f, EasingKind.Linear), new Keyframe(1, 100f, EasingKind.Linear) },
        };
        float previous = -1;
        for (int i = 0; i <= 100; i++)
        {
            float v = t.Evaluate(i / 100.0);
            Assert.True(v >= previous - 1e-4f, $"value went backwards at {i / 100.0}: {v} < {previous}");
            previous = v;
        }
        Assert.Equal(0f, t.Evaluate(0), 4);
        Assert.Equal(100f, t.Evaluate(1), 4);
    }

    [Fact]
    public void Looping_wraps_the_time_range()
    {
        var t = new AnimationTrack
        {
            Loop = true,
            Duration = 2,
            Keys = { new Keyframe(0, 0f, EasingKind.Linear), new Keyframe(2, 10f, EasingKind.Linear) },
        };
        Assert.Equal(t.Evaluate(0.5), t.Evaluate(2.5), 4);
        Assert.Equal(t.Evaluate(0.5), t.Evaluate(4.5), 4);
    }

    [Fact]
    public void Non_looping_does_not_wrap()
    {
        var t = new AnimationTrack
        {
            Loop = false,
            Duration = 2,
            Keys = { new Keyframe(0, 0f, EasingKind.Linear), new Keyframe(2, 10f, EasingKind.Linear) },
        };
        Assert.Equal(10f, t.Evaluate(9), 4);
    }

    [Fact]
    public void A_zero_length_span_does_not_divide_by_zero()
    {
        var t = new AnimationTrack
        {
            Loop = false,
            Keys = { new Keyframe(1, 5f), new Keyframe(1, 9f) },
        };
        float v = t.Evaluate(1);
        Assert.True(float.IsFinite(v));
    }

    [Fact]
    public void Out_of_order_keys_still_interpolate()
    {
        var t = new AnimationTrack
        {
            Loop = false,
            Keys = { new Keyframe(2, 10f, EasingKind.Linear), new Keyframe(0, 0f, EasingKind.Linear) },
        };
        Assert.Equal(5f, t.Evaluate(1), 3);
    }

    [Fact]
    public void Every_easing_stays_inside_its_endpoints()
    {
        foreach (var easing in Enum.GetValues<EasingKind>())
        {
            var t = new AnimationTrack
            {
                Loop = false,
                Keys = { new Keyframe(0, 0f, easing), new Keyframe(1, 1f, easing) },
            };
            for (int i = 0; i <= 20; i++)
            {
                float v = t.Evaluate(i / 20.0);
                Assert.InRange(v, -0.001f, 1.001f);
            }
            Assert.Equal(0f, t.Evaluate(0), 4);
            Assert.Equal(1f, t.Evaluate(1), 4);
        }
    }

    [Fact]
    public void Negative_and_large_times_are_finite()
    {
        var t = new AnimationTrack { Keys = { new Keyframe(0, 0f), new Keyframe(5, 1f) } };
        foreach (double time in new[] { -1e6, -1.0, 0.0, 1e6 })
            Assert.True(float.IsFinite(t.Evaluate(time)));
    }
}

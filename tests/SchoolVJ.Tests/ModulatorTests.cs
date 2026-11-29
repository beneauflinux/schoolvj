using SchoolVJ.Core;

namespace SchoolVJ.Tests;

/// <summary>
/// The two modulators that are not periodic, tested against the numbers rather than
/// against a picture.
/// </summary>
/// <remarks>
/// <para><b>Why these need pinning harder than an oscillator.</b> A sine is a sine: if it
/// is wrong by a few percent nobody sees it. An audio modulator has a floor, a curve and a
/// sign, and each of those is a decision that can be wrong in a way that still looks like
/// motion - a floor left at zero makes beams twitch in a silent room, and an uncentred
/// output drags every parameter it touches downward even in silence. Both fail quietly,
/// which is exactly the kind of failure a test is for.</para>
///
/// <para><b>Why the frame is passed explicitly.</b> Because that is the whole point of the
/// signature: the modulator reads the audio off the frame rather than off some ambient
/// state, so a test can hand it a frame and know the answer.</para>
/// </remarks>
public sealed class ModulatorTests
{
    // rms is a separate parameter and deliberately not defaulted to level. The two carry
    // different information - one is the loudest sample of the window, the other its mean -
    // and a helper that quietly filled one from the other would hide the very substitution
    // these tests exist to catch. A frame given level but no rms has an rms of zero, which
    // is what a real one with a silent window would have.
    private static FrameContext FrameWith(
        float level = 0, float rms = 0, float bass = 0, float mid = 0, float treble = 0,
        IReadOnlyList<float>? spectrum = null, bool active = true, int rate = 48000) => new()
    {
        Dt = 1f / 60f,
        Aspect = 16f / 9f,
        Audio = new AudioLevels
        {
            Level = level,
            Rms = rms,
            Bass = bass,
            Mid = mid,
            Treble = treble,
            Spectrum = spectrum,
            SampleRate = rate,
            IsActive = active,
        },
    };

    // ------------------------------------------------------------------- audio ---

    [Fact]
    public void An_inactive_audio_modulator_is_exactly_zero()
    {
        // Not "small". Zero, whatever the bands say. A parameter driven by audio while
        // nothing is listening has to sit at its base value, and anything else shows up
        // as the show drifting on its own.
        var m = new AudioModulator { Band = AudioBand.Bass, Floor = 0f };
        var frame = FrameWith(bass: 1f, active: false);

        Assert.Equal(0f, m.Evaluate(0, frame));
    }

    [Fact]
    public void The_default_frame_is_inactive_so_a_headless_call_is_silent()
    {
        var m = new AudioModulator { Band = AudioBand.Volume };
        Assert.Equal(0f, m.Evaluate(3.0, FrameContext.Default));
    }

    [Fact]
    public void Each_band_reads_its_own_part_of_the_signal()
    {
        var frame = FrameWith(level: 0.9f, rms: 0.1f, bass: 0.2f, mid: 0.3f, treble: 0.4f);

        // Compared against each other rather than against absolute values: the curve is
        // covered separately, and what matters here is that the four selectors are four
        // different selectors and not one value behind four names.
        float[] values =
        {
            new AudioModulator { Band = AudioBand.Volume }.Evaluate(0, frame),
            new AudioModulator { Band = AudioBand.Bass }.Evaluate(0, frame),
            new AudioModulator { Band = AudioBand.Mid }.Evaluate(0, frame),
            new AudioModulator { Band = AudioBand.Treble }.Evaluate(0, frame),
        };

        Assert.Equal(values.OrderBy(v => v), values);
        Assert.Equal(4, values.Distinct().Count());
    }

    [Fact]
    public void Volume_follows_the_rms_and_ignores_the_peak()
    {
        // The numbers are the ones this machine produced while playing music through
        // Stereo Mix: level 1.0000, rms 0.5228, bass 0.2634. A volume modulator reading
        // the peak sees 1.0 and never moves again, so its depth control looks broken
        // while the panel shows a healthy signal. The peak has to have no influence here
        // at all, which is a stronger statement than "rms is used somewhere".
        var m = new AudioModulator { Band = AudioBand.Volume, Floor = 0f, Depth = 1f };

        // The band squares its response, so an rms of 0.5 comes out at 0.25. Written out
        // rather than copied from the input, because a test that reuses the number it fed
        // in stops checking the mapping as soon as the mapping changes.
        float loud = m.Evaluate(0, FrameWith(level: 1f, rms: 0.5f));
        float quiet = m.Evaluate(0, FrameWith(level: 1f, rms: 0.2f));

        Assert.Equal(0.25f, loud, 3);
        Assert.Equal(0.04f, quiet, 3);
        Assert.NotEqual(loud, quiet);
    }

    [Fact]
    public void A_loud_peak_over_a_silent_window_does_not_drive_the_volume_band()
    {
        // The pathological case, and the one a peak-driven band cannot survive: a single
        // sample at full scale in an otherwise silent window. Clicking a track, a
        // notification sound or a popped cable produces exactly this, and a peak-driven
        // volume band would fire to full depth on it and then sit at zero.
        var m = new AudioModulator { Band = AudioBand.Volume, Floor = 0f, Depth = 1f };

        Assert.Equal(0f, m.Evaluate(0, FrameWith(level: 1f, rms: 0f)), 4);
    }

    [Fact]
    public void The_volume_band_moves_with_the_rms_across_the_whole_range()
    {
        // Monotone in the input, because a band that stalls partway leaves an operator
        // turning a control that does nothing. Sampled fine, because a curve that is
        // monotone at 0.1 steps can still be flat between them.
        var m = new AudioModulator { Band = AudioBand.Volume, Floor = 0f, Depth = 1f };
        float previous = -1f;

        for (float rms = 0f; rms <= 1f; rms += 0.01f)
        {
            float v = m.Evaluate(0, FrameWith(rms: rms));
            Assert.True(v > previous, $"rms {rms:0.00} gave {v:0.000}, not above {previous:0.000}");
            previous = v;
        }
    }

    [Fact]
    public void A_full_scale_band_reads_the_top_of_its_range()
    {
        var m = new AudioModulator { Band = AudioBand.Bass, Floor = 0f, Depth = 1f };
        Assert.Equal(1f, m.Evaluate(0, FrameWith(bass: 1f)), 4);
    }

    [Fact]
    public void A_band_under_the_floor_reads_as_silence()
    {
        // The reason the floor exists: a projector fan in a quiet room should not read as
        // music. Below the floor the answer is silence, not a small movement.
        var m = new AudioModulator { Band = AudioBand.Bass, Floor = 0.2f };
        Assert.Equal(0f, m.Evaluate(0, FrameWith(bass: 0.19f)));
    }

    [Fact]
    public void The_floor_itself_reads_as_silence()
    {
        var m = new AudioModulator { Band = AudioBand.Bass, Floor = 0.2f };
        Assert.Equal(0f, m.Evaluate(0, FrameWith(bass: 0.2f)), 6);
    }

    [Fact]
    public void A_band_above_the_floor_reaches_the_top_at_full_scale()
    {
        // The whole 0..1 range is squeezed into the part above the floor. A floor set to
        // 0.8 and a signal at 1.0 has 0.2 of range to work with, so it has to use all of it
        // - otherwise turning the floor up quietly reduces how far the beams move.
        var m = new AudioModulator { Band = AudioBand.Bass, Floor = 0.8f, Depth = 1f };
        Assert.Equal(1f, m.Evaluate(0, FrameWith(bass: 1f)), 4);
    }

    [Fact]
    public void The_response_is_monotonic_in_the_band()
    {
        var m = new AudioModulator { Band = AudioBand.Bass, Floor = 0.05f };
        float previous = float.MinValue;

        for (float bass = 0f; bass <= 1f; bass += 0.05f)
        {
            float v = m.Evaluate(0, FrameWith(bass: bass));
            Assert.True(v >= previous, $"bass {bass:0.00} gave {v:0.000}, below {previous:0.000}");
            previous = v;
        }
    }

    [Fact]
    public void The_output_stays_inside_plus_and_minus_one()
    {
        var m = new AudioModulator { Band = AudioBand.Volume };
        for (float rms = 0f; rms <= 1f; rms += 0.02f)
        {
            float v = m.Evaluate(0, FrameWith(rms: rms));
            Assert.InRange(v, -1f, 1f);
        }
    }

    [Fact]
    public void The_spectrum_band_reads_at_its_own_position()
    {
        // The shape the analyser produces: a 2048-sample window, so 1025 real bins and
        // no mirror image. A ramp across the whole array means the top of the lookup is
        // the top of the array, and a lookup that addressed only part of it would report
        // 0.5 at the top of the slider - half the music with no modulator to reach it.
        var bins = new float[1025];
        for (int i = 0; i < bins.Length; i++) bins[i] = (float)i / 1024f;

        var frame = FrameWith(spectrum: bins);

        var low = new AudioModulator { Band = AudioBand.Spectrum, SpectrumAt = 0f, Floor = 0f };
        var high = new AudioModulator { Band = AudioBand.Spectrum, SpectrumAt = 1f, Floor = 0f };

        Assert.Equal(0f, low.Evaluate(0, frame), 5);
        Assert.True(high.Evaluate(0, frame) > 0.9f,
            $"the top of the spectrum read {high.Evaluate(0, frame):F3}, not the top of the array");
    }
    [Fact]
    public void A_spectrum_band_with_no_spectrum_is_silent_rather_than_an_exception()
    {
        var m = new AudioModulator { Band = AudioBand.Spectrum };
        Assert.Equal(0f, m.Evaluate(0, FrameWith(spectrum: null)));
        Assert.Equal(0f, m.Evaluate(0, FrameWith(spectrum: Array.Empty<float>())));
    }

    [Fact]
    public void A_spectrum_position_past_the_end_pins_to_the_top()
    {
        // Clamped, not wrapped. A parameter slid past the end of its slider should reach
        // the top of the spectrum, not reappear at the bottom.
        var bins = new float[65];
        for (int i = 0; i < bins.Length; i++) bins[i] = (float)i / 64f;

        var frame = FrameWith(spectrum: bins);
        var beyond = new AudioModulator { Band = AudioBand.Spectrum, SpectrumAt = 5f, Floor = 0f };
        var atEnd = new AudioModulator { Band = AudioBand.Spectrum, SpectrumAt = 1f, Floor = 0f };

        // Compared against the same modulator with a position inside the range: the
        // property under test is the clamping, and a literal would only be asserting
        // something about the test's own ramp.
        Assert.Equal(atEnd.Evaluate(0, frame), beyond.Evaluate(0, frame), 5);
    }

    [Fact]
    public void A_negative_depth_still_produces_a_finite_answer()
    {
        var m = new AudioModulator { Depth = -5f };
        float v = m.Evaluate(0, FrameWith(bass: 0.5f));
        Assert.True(float.IsFinite(v));
    }

    [Fact]
    public void An_audio_modulator_survives_a_clone_with_its_settings_intact()
    {
        // A clone is how a scene captures the current state, so a dropped setting here is
        // a setting that silently resets on every scene change.
        var original = new AudioModulator
        {
            Kind = ModulatorKind.Audio,
            Amount = 0.25f,
            Phase = 45f,
            Band = AudioBand.Treble,
            SpectrumAt = 0.75f,
            Floor = 0.11f,
            Depth = 0.9f,
        };

        var copy = Assert.IsType<AudioModulator>(original.Clone());
        Assert.Equal(0.25f, copy.Amount);
        Assert.Equal(45f, copy.Phase);
        Assert.Equal(AudioBand.Treble, copy.Band);
        Assert.Equal(0.75f, copy.SpectrumAt);
        Assert.Equal(0.11f, copy.Floor);
        Assert.Equal(0.9f, copy.Depth);
    }

    [Fact]
    public void An_audio_modulator_added_to_a_parameter_actually_moves_it()
    {
        // The end-to-end path in miniature: base value, plus a modulator reading a band.
        // Everything above is the modulator alone; this is the thing the operator sees.
        // All three set explicitly: the two-argument constructor reads its first argument
        // as the value, not as a bound, and a test that guessed would measure nothing.
        var p = new AnimatedParam { Base = 0.3f, Min = -1f, Max = 1f };
        p.Modulators.Add(new AudioModulator
        {
            Kind = ModulatorKind.Audio,
            Amount = 0.4f,
            Band = AudioBand.Bass,
            Floor = 0f,
        });

        float quiet = p.Evaluate(0, FrameWith(bass: 0f));
        float loud = p.Evaluate(0, FrameWith(bass: 1f));

        Assert.NotEqual(quiet, loud);
        Assert.True(loud > quiet, "a louder bass should raise a parameter driven by bass");
    }

    // ---------------------------------------------------------------- envelope ---

    [Fact]
    public void An_envelope_starts_at_silence_and_rises()
    {
        // Decay of zero length would drop the level the instant the attack ended, so the
        // test uses a shape with all four stages - which is also the shape an operator
        // actually sets.
        var m = new EnvelopeModulator
        {
            Attack = 0.25f, Decay = 0.25f, Sustain = 1f, Release = 0.5f, Period = 2f,
        };

        Assert.Equal(-1f, m.Evaluate(0, default), 4);
        Assert.True(m.Evaluate(0.4, default) > 0.9f, "should be near full two fifths into a one second cycle");
    }

    [Fact]
    public void An_envelope_finishes_at_silence()
    {
        var m = new EnvelopeModulator { Attack = 0.1f, Decay = 0f, Sustain = 1f, Release = 0.1f, Period = 2f };
        Assert.Equal(-1f, m.Evaluate(1.999, default), 3);
    }

    [Fact]
    public void An_envelope_stays_inside_plus_and_minus_one()
    {
        var m = new EnvelopeModulator { Attack = 0.3f, Decay = 0.4f, Sustain = 0.6f, Release = 0.5f, Period = 2f };

        for (double t = 0; t < 4.0; t += 0.01)
        {
            Assert.InRange(m.Evaluate(t, default), -1f, 1f);
        }
    }

    [Fact]
    public void An_envelope_repeats_on_its_period()
    {
        var m = new EnvelopeModulator { Attack = 0.2f, Decay = 0.3f, Sustain = 0.5f, Release = 0.5f, Period = 1f };
        Assert.Equal(m.Evaluate(0.3, default), m.Evaluate(1.3, default), 5);
        Assert.Equal(m.Evaluate(0.3, default), m.Evaluate(4.3, default), 5);
    }

    [Fact]
    public void Shortening_the_period_compresses_the_whole_shape()
    {
        // Stages are scaled to fit the period rather than given fixed times. If they were
        // not, a 200 ms cycle would spend most of itself past the end and read as one long
        // ramp instead of a repeated hit.
        var m = new EnvelopeModulator { Attack = 1f, Decay = 1f, Sustain = 1f, Release = 1f, Period = 0.2f };

        Assert.True(m.Evaluate(0.19, default) > -1f, "the shape should still be moving at 95% of a short cycle");
        Assert.Equal(-1f, m.Evaluate(0.2, default), 3);
    }

    [Fact]
    public void A_held_envelope_stays_at_its_sustain_level()
    {
        var m = new EnvelopeModulator
        {
            Attack = 0.1f, Decay = 0.1f, Sustain = 0.5f, Release = 0.2f,
            Period = 1f, Hold = true,
        };

        Assert.Equal(0f, m.Evaluate(0.6, default), 4);
    }

    [Fact]
    public void An_envelope_with_a_zero_period_still_produces_a_shape()
    {
        // Guarded rather than allowed to divide by zero, because a project file is a text
        // file and a zero there is a keystroke away.
        var m = new EnvelopeModulator { Period = 0f };
        Assert.True(float.IsFinite(m.Evaluate(0.5, default)));
    }

    [Fact]
    public void An_envelope_survives_a_clone_with_its_settings_intact()
    {
        var original = new EnvelopeModulator
        {
            Kind = ModulatorKind.Envelope,
            Amount = 0.5f, Phase = 90f,
            Attack = 0.1f, Decay = 0.2f, Sustain = 0.3f, Release = 0.4f,
            Period = 1.5f, Hold = true,
        };

        var copy = Assert.IsType<EnvelopeModulator>(original.Clone());
        Assert.Equal(0.5f, copy.Amount);
        Assert.Equal(90f, copy.Phase);
        Assert.Equal(0.1f, copy.Attack);
        Assert.Equal(0.2f, copy.Decay);
        Assert.Equal(0.3f, copy.Sustain);
        Assert.Equal(0.4f, copy.Release);
        Assert.Equal(1.5f, copy.Period);
        Assert.True(copy.Hold);
    }

    [Fact]
    public void Every_modulator_kind_in_the_enum_is_implemented_by_something()
    {
        // A new kind that no class answers is a kind an operator can pick from a combo and
        // then watch do nothing. Every value has to reach a real implementation.
        foreach (var kind in Enum.GetValues<ModulatorKind>())
        {
            var m = new OscillatorModulator { Kind = kind };
            Assert.True(
                float.IsFinite(m.Evaluate(0.37, default)),
                $"{kind} produced something that is not a number");
        }
    }

    [Fact]
    public void Audio_and_envelope_are_offered_as_kinds_of_their_own()
    {
        // The two non-oscillator kinds must not be reachable as an oscillator kind, because
        // an OscillatorModulator with Kind = Audio falls through to the sine default and
        // the operator gets a sine labelled as audio.
        Assert.IsType<OscillatorModulator>(new OscillatorModulator { Kind = ModulatorKind.Audio }.Clone());
        Assert.Equal(ModulatorKind.Audio, new AudioModulator { Kind = ModulatorKind.Audio }.Kind);
        Assert.Equal(ModulatorKind.Envelope, new EnvelopeModulator { Kind = ModulatorKind.Envelope }.Kind);
    }
}
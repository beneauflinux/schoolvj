using SchoolVJ.Core;
using SchoolVJ.Core.Sources;

namespace SchoolVJ.Tests;

/// <summary>
/// The tempo reaching motion: spin, orbit and oscillators running at the speed of the song
/// rather than at a fixed rate.
/// </summary>
/// <remarks>
/// <para><b>Why motion is driven by a clock and not by a scale factor on every generator.</b>
/// Multiplying each generator's speed would mean every generator, every modulator and every
/// parameter a user wired up had to know about tempo, and the next one added would forget.
/// The tests below are on the two shapes that cannot read a clock - an accumulated angle
/// and a per-frame integration - because those are where the scale has to be applied by
/// hand and where forgetting it would leave the beams turning at the wrong speed.</para>
/// </remarks>
public sealed class TempoMotionTests
{
    private static SourceNode Spinning(float degreesPerSecond)
    {
        var source = new BeamSource();
        source.SpinSpeed = new AnimatedParam(degreesPerSecond, -1440f, 1440f);
        source.OrbitSpeed = new AnimatedParam(0f, -1440f, 1440f);
        return source;
    }

    [Fact]
    public void A_spin_at_real_time_turns_at_its_own_speed()
    {
        var source = Spinning(90f);
        for (int i = 0; i < 60; i++) source.Advance(i / 60.0, 1f / 60f, tempoScale: 1f);

        Assert.Equal(90f, source.MotionAngle, 1);
    }

    [Fact]
    public void A_half_tempo_spins_at_half_speed()
    {
        // This is the requirement in one number: a slow song has to turn the beams slowly.
        var source = Spinning(90f);
        for (int i = 0; i < 60; i++) source.Advance(i / 60.0, 1f / 60f, tempoScale: 0.5f);

        Assert.Equal(45f, source.MotionAngle, 1);
    }

    [Fact]
    public void A_nonsense_scale_does_not_stop_time()
    {
        // A zero or negative ratio is what a missing initialiser produces, and a stopped
        // clock would freeze every spinning source in the show.
        foreach (float scale in new[] { 0f, -1f, float.NaN })
        {
            var source = Spinning(90f);
            for (int i = 0; i < 60; i++) source.Advance(i / 60.0, 1f / 60f, tempoScale: scale);

            Assert.Equal(90f, source.MotionAngle, 1);
        }
    }

    [Fact]
    public void The_frame_overload_uses_the_frames_motion_clock_and_scale()
    {
        var source = Spinning(90f);
        var frame = new FrameContext
        {
            Time = 5.0,
            MotionTime = 5.0,
            Dt = 1f / 60f,
            MotionScale = 0.5f,
        };

        for (int i = 0; i < 60; i++) source.Advance(frame);

        Assert.Equal(45f, source.MotionAngle, 1);
    }

    [Fact]
    public void An_oscillator_reads_the_motion_clock_when_the_frame_has_one()
    {
        // One cycle per second: at motion time 0.25 it is at the top of its sine, and at
        // show time 0 it is at zero. The two answers are different only if the frame's
        // clock is actually read.
        var modulator = new OscillatorModulator { Kind = ModulatorKind.Sine, Rate = 1f };
        var frame = new FrameContext { Time = 0.0, MotionTime = 0.25 };

        Assert.Equal(1f, modulator.Evaluate(frame.Time, frame), 3);
    }

    [Fact]
    public void A_frame_without_a_motion_clock_evaluates_at_the_time_it_was_given()
    {
        // Every probe and every test builds a frame without a clock, and "evaluate at t"
        // has to keep meaning exactly that.
        var modulator = new OscillatorModulator { Kind = ModulatorKind.Sine, Rate = 1f };
        var frame = new FrameContext { Time = 0.25 };

        Assert.Equal(1f, modulator.Evaluate(0.25, frame), 3);
    }
}


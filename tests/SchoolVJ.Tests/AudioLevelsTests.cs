using SchoolVJ.Core;

namespace SchoolVJ.Tests;

/// <summary>
/// The audio contract the modulators read: bin addressing, the default, and the round
/// trip from an analysis through the wire into a frame.
/// </summary>
public sealed class AudioLevelsTests
{
    private static float[] Ramp(int count) =>
        Enumerable.Range(0, count).Select(i => (float)i / count).ToArray();

    [Fact]
    public void The_default_is_the_silent_inactive_case()
    {
        // Not a plausible-looking set of zeroes. default(AudioLevels) is what a parameter
        // gets when nothing is listening, and it must be unambiguously "nothing here"
        // rather than "a very quiet room".
        var levels = default(AudioLevels);
        Assert.False(levels.IsActive);
        Assert.Null(levels.Spectrum);
        Assert.Equal(0f, levels.Band(0.5f));
        Assert.Equal(0f, levels.Level);
    }

    [Fact]
    public void Silent_is_the_default()
    {
        Assert.False(AudioLevels.Silent.IsActive);
        Assert.Null(AudioLevels.Silent.Spectrum);
    }

    [Fact]
    public void Every_bin_in_the_spectrum_is_a_real_bin()
    {
        // A transform of N real samples can only produce N/2 + 1 distinct bins, so the
        // audio layer sends exactly those and there is no mirrored half to subtract.
        // Halving again would silently discard the top of the spectrum - a hat would be
        // reported as a bass note, and the panel would still draw bars that move.
        Assert.Equal(1025, new AudioLevels { Spectrum = Ramp(1025) }.RealBins);
        Assert.Equal(1, new AudioLevels { Spectrum = Ramp(1) }.RealBins);
        Assert.Equal(0, new AudioLevels { Spectrum = null }.RealBins);
        Assert.Equal(0, new AudioLevels { Spectrum = Array.Empty<float>() }.RealBins);
    }

    [Fact]
    public void The_transform_length_is_recovered_from_the_bin_count()
    {
        // This is the shape the analyser actually produces: a 2048-sample window.
        var levels = new AudioLevels { Spectrum = Ramp(1025), SampleRate = 48000 };

        // 2048 = 2 * (1025 - 1), so 48000 / 2048 = 23.4375 Hz per bin. Dividing by the
        // bin count would have said 46.875, which puts the last bin at 48 kHz instead of
        // the 24 kHz that Nyquist requires - every frequency doubled, nothing visibly
        // broken.
        Assert.Equal(23.4375, levels.HertzPerBin, 6);
    }

    [Fact]
    public void The_last_bin_is_nyquist()
    {
        // The check that catches a factor of two, stated in the one unit that cannot be
        // argued with: the last bin of a real transform is half the sample rate by
        // definition, whatever the bin count suggests.
        const int Rate = 48000;
        var levels = new AudioLevels { Spectrum = Ramp(1025), SampleRate = Rate };

        double nyquist = (levels.RealBins - 1) * levels.HertzPerBin;
        Assert.Equal(Rate / 2.0, nyquist, 6);
    }

    [Fact]
    public void Hertz_per_bin_is_zero_when_the_rate_was_never_stated()
    {
        // Zero rather than a guess. Endpoints negotiate between 44.1 and 48 kHz, so a
        // default would silently label a bass note as a hat on the other rate.
        Assert.Equal(0.0, new AudioLevels { Spectrum = Ramp(1025) }.HertzPerBin);
        Assert.Equal(0.0, new AudioLevels { Spectrum = Ramp(1025), SampleRate = 0 }.HertzPerBin);
    }

    [Fact]
    public void A_band_position_spans_the_whole_spectrum()
    {
        // The top of the slider is the top of the music, which is the last bin. Reading
        // only part of the array would mean part of the music had no modulator.
        var levels = new AudioLevels { Spectrum = Ramp(1025) };

        Assert.Equal(0f, levels.Band(0f), 6);
        Assert.Equal(1024f / 1025f, levels.Band(1f), 6);
    }

    [Fact]
    public void A_band_position_is_clamped_at_both_ends()
    {
        var levels = new AudioLevels { Spectrum = Ramp(1025) };

        Assert.Equal(levels.Band(0f), levels.Band(-3f), 6);
        Assert.Equal(levels.Band(1f), levels.Band(9f), 6);
    }

    [Fact]
    public void A_spectrum_of_one_bin_still_answers()
    {
        var levels = new AudioLevels { Spectrum = new[] { 0.6f } };
        Assert.Equal(0.6f, levels.Band(0f), 6);
        Assert.Equal(0.6f, levels.Band(1f), 6);
    }

    [Fact]
    public void An_empty_spectrum_answers_zero_rather_than_throwing()
    {
        Assert.Equal(0f, new AudioLevels { Spectrum = Array.Empty<float>() }.Band(0.5f));
    }

    [Fact]
    public void A_frame_defaults_to_silent_audio()
    {
        Assert.False(FrameContext.Default.Audio.IsActive);
    }

    [Fact]
    public void Audio_travels_on_the_frame_and_not_on_the_model()
    {
        // The reason audio is a frame property: a project file opened on a machine with no
        // sound card has to render exactly as it always did. Nothing here is persisted,
        // which is also what keeps a saved show free of a machine's audio setup.
        var frame = new FrameContext { Time = 1.0, Audio = new AudioLevels { Level = 0.75f, IsActive = true } };
        Assert.Equal(0.75f, frame.Audio.Level);
        Assert.True(frame.Audio.IsActive);
    }

    [Fact]
    public void The_frame_can_be_replaced_with_a_different_aspect_and_keeps_its_audio()
    {
        // The render path does exactly this per output, and a context that dropped its
        // audio on the way would make audio work on one monitor and not another.
        var frame = new FrameContext
        {
            Audio = new AudioLevels { Bass = 0.6f, IsActive = true },
        };

        var other = frame with { Aspect = 4f / 3f };
        Assert.Equal(0.6f, other.Audio.Bass);
        Assert.True(other.Audio.IsActive);
        Assert.Equal(4f / 3f, other.Aspect);
    }

    [Fact]
    public void A_silent_frame_has_no_tempo_and_runs_motion_at_real_time()
    {
        // The compatibility promise of the whole beat feature: with no audio, a show plays
        // exactly as it did before there was one. TempoScale 1 is that promise in one
        // number - every oscillator and spin uses it.
        var audio = AudioLevels.Silent;

        Assert.Equal(0f, audio.Bpm);
        Assert.Equal(0f, audio.Beat);
        Assert.Equal(0f, audio.BeatConfidence);
        Assert.Equal(1f, audio.TempoScale);
    }

    [Fact]
    public void The_tempo_scale_follows_a_locked_tempo_and_ignores_an_unlocked_one()
    {
        Assert.Equal(1f, new AudioLevels { Bpm = 128, BeatConfidence = 1 }.TempoScale, 3);
        Assert.Equal(0.5f, new AudioLevels { Bpm = 64, BeatConfidence = 1 }.TempoScale, 3);
        Assert.Equal(1.25f, new AudioLevels { Bpm = 160, BeatConfidence = 1 }.TempoScale, 3);

        // A tempo the analyser is not sure of must not slow the show down: an uncertain 64
        // is more likely a wrong answer than a slow song, and a show that visibly lurches
        // whenever the tracker guesses is worse than one that ignores it.
        Assert.Equal(1f, new AudioLevels { Bpm = 64, BeatConfidence = 0.2f }.TempoScale, 3);
    }

    [Fact]
    public void The_beat_is_a_band_a_modulator_can_follow()
    {
        // The band an operator picks when they want "pulse on every beat", which is a more
        // direct request than any single frequency band can answer.
        var frame = new FrameContext
        {
            Audio = new AudioLevels { Beat = 0.8f, IsActive = true },
        };

        var modulator = new AudioModulator { Band = AudioBand.Beat, Floor = 0f, Depth = 1f };
        Assert.Equal(0.64f, modulator.Evaluate(0, frame), 3);   // the squared response
    }

    [Fact]
    public void Motion_time_falls_back_to_show_time_when_nothing_provides_a_clock()
    {
        // Probes and tests build a context without a tempo clock. They must still evaluate
        // at the time they asked for, or every existing headless check would move.
        Assert.Equal(3.5, new FrameContext { Time = 3.5 }.Motion, 6);
        Assert.Equal(2.0, new FrameContext { Time = 3.5, MotionTime = 2.0 }.Motion, 6);
    }

    [Fact]
    public void The_motion_scale_is_one_unless_a_frame_says_otherwise()
    {
        // A default frame is a frame with no tempo, and a zero - which is what a missing
        // init produces - must not stop time.
        Assert.Equal(1f, default(FrameContext).MotionScale);
        Assert.Equal(1f, new FrameContext { MotionScale = 0f }.MotionScale);
        Assert.Equal(1.5f, new FrameContext { MotionScale = 1.5f }.MotionScale);
    }
}
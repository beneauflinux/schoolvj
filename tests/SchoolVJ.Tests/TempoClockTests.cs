using SchoolVJ.Core;

namespace SchoolVJ.Tests;

/// <summary>
/// The two clocks the beat feature is built on: the one that says where the beat is now,
/// and the one that says how fast motion should run.
/// </summary>
/// <remarks>
/// <para><b>Why these are tested away from audio.</b> Both are pure state machines. The
/// measurement that steers <see cref="BeatClock"/> is noisy by nature, so the behaviour
/// worth pinning down is what the clock does with a given measurement - accept it, partly
/// accept it, or refuse it - and that can be asked exactly, at any tempo, without a sound
/// card or a song.</para>
/// </remarks>
public sealed class TempoClockTests
{
    // ---------------------------------------------------------------- BeatClock ---

    [Fact]
    public void A_clock_with_no_measurement_does_not_run()
    {
        var clock = new BeatClock();
        for (int i = 0; i < 60; i++) clock.Step(1f / 60f);

        Assert.Equal(0f, clock.Bpm);
        Assert.Equal(0f, clock.Confidence);
        Assert.Equal(0f, clock.Pulse);
        Assert.Equal(1f, clock.TempoScale);
    }

    [Fact]
    public void A_confident_measurement_locks_the_clock()
    {
        var clock = new BeatClock();
        clock.Observe(1, 128, 0.0, 0.9);

        Assert.Equal(128f, clock.Bpm, 3);
        Assert.Equal(0.0, clock.Phase, 6);
        Assert.Equal(0.9f, clock.Confidence, 3);
        Assert.Equal(1f, clock.TempoScale, 3);
    }

    [Fact]
    public void The_grid_advances_at_the_measured_tempo()
    {
        var clock = new BeatClock();
        clock.Observe(1, 128, 0.0, 0.9);

        // Half a second of frames. Step is called once per frame in production, and its
        // guard replaces a delta over a quarter second with a single frame - so the test
        // drives it the way the render loop does rather than in one big step.
        for (int i = 0; i < 15; i++) clock.Step(0.5f / 15f);

        // Half a second at 128 BPM is 1.067 beats, so the grid is a fifteenth of a beat
        // past the beat it started on.
        Assert.Equal(0.5 * 128.0 / 60.0 % 1.0, clock.Phase, 3);
    }

    [Fact]
    public void A_stalled_frame_does_not_jump_the_grid_by_a_whole_beat()
    {
        // A machine that froze for two seconds must not come back with the beat grid
        // rewritten; one frame of advance is the conservative answer, and the next
        // measurement pulls it back anyway.
        var clock = new BeatClock();
        clock.Observe(1, 128, 0.0, 0.9);

        clock.Step(2f);

        Assert.Equal(128.0 / 60.0 / 60.0, clock.Phase, 4);
    }

    [Fact]
    public void The_pulse_is_on_the_beat_and_gone_before_the_next_one()
    {
        var clock = new BeatClock();
        clock.Observe(1, 128, 0.0, 0.9);

        Assert.Equal(1f, clock.Pulse, 3);

        clock.Step(0.25f);   // about half a beat later
        Assert.InRange(clock.Pulse, 0.05f, 0.35f);

        clock.Step(0.20f);   // close to the next beat
        Assert.True(clock.Pulse < 0.02f, $"the pulse was still {clock.Pulse:0.000} just before the beat");
    }

    [Fact]
    public void A_phase_jump_of_more_than_a_quarter_beat_is_refused()
    {
        // An off-beat accent, a tempo estimate on the half-bar or a song change all look
        // like this. Adopting them would move the flash to the wrong side of the beat.
        var clock = new BeatClock();
        clock.Observe(1, 128, 0.5, 0.9);

        clock.Observe(2, 128, 0.9, 0.9);   // 0.4 of a beat out

        Assert.Equal(0.5, clock.Phase, 6);
    }

    [Fact]
    public void A_small_phase_error_is_corrected_by_a_fraction_only()
    {
        // Correcting it whole would make the grid jump by up to a quarter of a beat on
        // every noisy measurement, ten times a second. That jitter is visible.
        var clock = new BeatClock();
        clock.Observe(1, 128, 0.5, 0.9);

        clock.Observe(2, 128, 0.52, 0.9);

        Assert.Equal(0.5 + 0.02 * BeatClock.PhaseGain, clock.Phase, 6);
    }

    [Fact]
    public void A_phase_error_is_taken_the_short_way_round()
    {
        var clock = new BeatClock();
        clock.Observe(1, 128, 0.02, 0.9);

        clock.Observe(2, 128, 0.98, 0.9);   // 0.04 early, not 0.96 late

        Assert.Equal(0.02 - 0.04 * BeatClock.PhaseGain + 1.0, clock.Phase + 1.0, 5);
    }

    [Fact]
    public void An_unconfident_measurement_is_ignored()
    {
        var clock = new BeatClock();
        clock.Observe(1, 128, 0.0, 0.2);

        Assert.Equal(0f, clock.Bpm);
        Assert.Equal(0f, clock.Confidence);
    }

    [Fact]
    public void A_measurement_outside_the_range_is_ignored()
    {
        foreach (double bpm in new[] { 10.0, 400.0, 0.0, double.NaN })
        {
            var clock = new BeatClock();
            clock.Observe(1, bpm, 0.0, 1.0);
            Assert.Equal(0f, clock.Bpm);
        }
    }

    [Fact]
    public void A_phase_outside_zero_to_one_is_ignored()
    {
        var clock = new BeatClock();
        clock.Observe(1, 128, 1.4, 1.0);
        clock.Observe(2, 128, -0.1, 1.0);
        Assert.Equal(0f, clock.Bpm);
    }

    [Fact]
    public void A_tempo_change_of_more_than_a_fifth_relocks_instead_of_creeping()
    {
        // Holding a 90 BPM grid through a change to 140 would leave the flash on the wrong
        // side of the beat for as long as the song lasted.
        var clock = new BeatClock();
        clock.Observe(1, 90, 0.0, 0.9);
        clock.Observe(2, 140, 0.25, 0.9);

        Assert.Equal(140f, clock.Bpm, 3);
        Assert.Equal(0.25, clock.Phase, 6);
    }

    [Fact]
    public void A_small_tempo_difference_is_adopted_gradually()
    {
        var clock = new BeatClock();
        clock.Observe(1, 128, 0.0, 0.9);
        clock.Observe(2, 130, 0.0, 0.9);   // inside twenty percent

        Assert.Equal(128f + (130f - 128f) * BeatClock.BpmGain, clock.Bpm, 3);
    }

    [Fact]
    public void The_same_measurement_twice_is_only_counted_once()
    {
        var clock = new BeatClock();
        clock.Observe(7, 128, 0.0, 0.9);
        clock.Observe(7, 90, 0.5, 0.9);   // same analysis, cannot be a second opinion

        Assert.Equal(128f, clock.Bpm, 3);
        Assert.Equal(0.0, clock.Phase, 6);
    }

    [Fact]
    public void A_clock_that_stops_being_fed_fades_out()
    {
        var clock = new BeatClock();
        clock.Observe(1, 128, 0.0, 0.9);

        for (int i = 0; i < 180; i++) clock.Step(1f / 60f);   // three seconds

        Assert.Equal(0f, clock.Confidence, 3);
        Assert.Equal(0f, clock.Pulse);
        Assert.Equal(1f, clock.TempoScale);
    }

    [Fact]
    public void The_tempo_scale_is_clamped_to_half_and_double_speed()
    {
        Assert.Equal(0.5f, BeatClock.ScaleFor(60, 1f), 3);
        Assert.Equal(1.5625f, BeatClock.ScaleFor(200, 1f), 3);
        Assert.Equal(1f, BeatClock.ScaleFor(128, 1f), 3);
        Assert.Equal(1f, BeatClock.ScaleFor(128, 0.1f), 3);
        Assert.Equal(1f, BeatClock.ScaleFor(0, 1f), 3);
    }

    [Fact]
    public void Reset_forgets_the_lock()
    {
        var clock = new BeatClock();
        clock.Observe(1, 128, 0.0, 0.9);
        clock.Reset();

        Assert.Equal(0f, clock.Bpm);
        Assert.Equal(0f, clock.Confidence);
    }

    // --------------------------------------------------------------- MusicClock ---

    [Fact]
    public void The_first_step_seeds_the_motion_clock_from_show_time()
    {
        var clock = new MusicClock();
        double t = clock.Step(12.5, 1.0 / 60.0, 1f);

        Assert.Equal(12.5, t, 6);
        Assert.True(clock.Started);
    }

    [Fact]
    public void Motion_advances_at_the_tempo_ratio()
    {
        var clock = new MusicClock();
        clock.Step(10.0, 0.5, 1f);

        Assert.Equal(10.25, clock.Step(10.5, 0.5, 0.5f), 6);
    }

    [Fact]
    public void A_ratio_outside_the_clamp_is_brought_inside_it()
    {
        var clock = new MusicClock();
        clock.Step(0.0, 0.0, 1f);

        Assert.Equal(0.5 * MusicClock.MaxScale, clock.Step(0.0, 0.5, 5f), 6);
    }

    [Fact]
    public void A_nonsense_delta_adds_one_frame_instead_of_a_jump()
    {
        var clock = new MusicClock();
        clock.Step(0.0, 0.016, 1f);

        Assert.Equal(1.0 / 60.0, clock.Step(0.016, double.NaN, 1f), 6);
    }

    [Fact]
    public void Reset_makes_the_next_step_seed_again()
    {
        var clock = new MusicClock();
        clock.Step(100.0, 0.016, 1f);
        clock.Reset();

        Assert.Equal(3.0, clock.Step(3.0, 0.016, 1f), 6);
    }
}

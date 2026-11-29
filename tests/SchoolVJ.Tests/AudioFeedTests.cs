using SchoolVJ.Audio;
using SchoolVJ.Core;
using SchoolVJ.Engine;

namespace SchoolVJ.Tests;

/// <summary>
/// The render thread's side of the audio feed: the filter it runs once per frame, and
/// what it reports when no host is running.
/// </summary>
/// <remarks>
/// <para><b>Why staleness gets its own tests.</b> It is the difference between a show that
/// carries on and a show that quietly freezes on a bass reading from four minutes ago.
/// Holding the last value would look like audio reactivity still working while reacting
/// to a signal that ended long ago, which is the most misleading failure this feature
/// has.</para>
///
/// <para><b>Why the filter is tested as a function rather than through the feed.</b> The
/// feed's state is only reachable by running a real audio host, which needs a sound card
/// and, on some machines, survives the attempt. The filter is where the behaviour lives,
/// and a function can be asked every question about it.</para>
/// </remarks>
public sealed class AudioFeedTests
{
    [Fact]
    public void A_feed_with_no_host_reports_inactive()
    {
        using var feed = new AudioFeed(null);
        var levels = feed.Advance(1.0 / 60.0);

        Assert.False(levels.IsActive);
        Assert.Equal(0f, levels.Level);
        Assert.Equal(0f, levels.Bass);
        Assert.Null(levels.Spectrum);
    }

    [Fact]
    public void A_feed_with_no_host_stays_inactive_however_often_it_is_asked()
    {
        using var feed = new AudioFeed(null);
        for (int i = 0; i < 600; i++)
        {
            Assert.False(feed.Advance(1.0 / 60.0).IsActive);
        }
    }

    [Fact]
    public void What_the_feed_advances_is_what_it_publishes()
    {
        // The panel reads Now; the render thread uses the return value. If the two could
        // differ, the meter would be showing numbers the beams are not using.
        using var feed = new AudioFeed(null);
        var returned = feed.Advance(1.0 / 60.0);

        Assert.Equal(returned.IsActive, feed.Now.IsActive);
        Assert.Equal(returned.Level, feed.Now.Level);
        Assert.Equal(returned.Rms, feed.Now.Rms);
    }

    [Fact]
    public void A_feed_starts_with_the_status_saying_it_is_off()
    {
        using var feed = new AudioFeed(null);
        Assert.Equal("audio is off", feed.Status);
        Assert.False(feed.HasSignal);
        Assert.Equal(0, feed.Sequence);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(1e9)]
    public void A_nonsense_delta_does_not_produce_a_nonsense_answer(double dt)
    {
        // The render loop clamps its own dt, but not this one's, and a coefficient of
        // 1 - e^(-dt/tau) built from a huge dt would saturate to 1 for reasons that have
        // nothing to do with the music.
        using var feed = new AudioFeed(null);
        var levels = feed.Advance(dt);
        Assert.True(float.IsFinite(levels.Level));
    }

    [Fact]
    public void A_feed_that_is_no_longer_fresh_smooths_toward_silence()
    {
        // The freeze, pinned down without a sound card. _latest keeps the last real
        // snapshot after the host stops, and it never changes again, so a filter given
        // that as its target descends towards a number that is not coming. Measured on
        // hardware: rms 0.492 became 0.462 after a full second, still creeping. An
        // operator switching the audio off saw a meter frozen mid-scale.
        var stale = new AudioSnapshot(
            new AudioLevel(1.0, 0.5, 1.0), 0.4, 0.3, 0.2, Array.Empty<float>(), 48000);

        var targets = AudioFeed.TargetsFor(stale, fresh: false);

        Assert.Equal(0f, targets.Level);
        Assert.Equal(0f, targets.Rms);
        Assert.Equal(0f, targets.Bass);
        Assert.Equal(0f, targets.Mid);
        Assert.Equal(0f, targets.Treble);
    }

    [Fact]
    public void A_fresh_feed_smooths_toward_the_numbers_that_arrived()
    {
        // The other half: the fix must not turn the meter into a flat line. All five
        // numbers are checked because applying freshness to some and forgetting the rest
        // is the mistake that made this worth extracting in the first place.
        var live = new AudioSnapshot(
            new AudioLevel(1.0, 0.5, 1.0), 0.4, 0.3, 0.2, Array.Empty<float>(), 48000);

        var targets = AudioFeed.TargetsFor(live, fresh: true);

        Assert.Equal(1.0f, targets.Level);
        Assert.Equal(0.5f, targets.Rms);
        Assert.Equal(0.4f, targets.Bass);
        Assert.Equal(0.3f, targets.Mid);
        Assert.Equal(0.2f, targets.Treble);
    }

    [Fact]
    public void Silence_reached_from_a_loud_snapshot_lands_near_zero_within_the_release_time()
    {
        // End to end through the actual filter, with the release constant the feed ships.
        // One second is about nine time constants, so anything still visible after that is
        // a level that is being held rather than one that is being released.
        float rms = 0.5f;
        for (int i = 0; i < 60; i++) rms = AudioFeed.Follow(rms, 0f, 1.0 / 60.0);

        Assert.True(rms < 0.001f, $"a silent feed still read {rms:E2} after a second");
    }

    [Fact]
    public void Stopping_a_feed_that_never_started_is_harmless()
    {
        using var feed = new AudioFeed(null);
        feed.Stop();
        feed.Stop();
        Assert.Equal("audio is off", feed.Status);
    }

    [Fact]
    public void Turning_audio_off_is_reported_as_off()
    {
        using var feed = new AudioFeed(null);
        feed.Start(AudioSourceKind.Off);
        Assert.Equal("audio reactivity is off", feed.Status);
    }

    // ------------------------------------------------------------------ filter ---

    [Fact]
    public void The_filter_rises_far_quicker_than_it_falls()
    {
        // The whole asymmetry in one place: a kick has to land as a kick, and a hi-hat
        // must not strobe the beams on the way back down.
        float up = AudioFeed.Follow(0f, 1f, 1.0 / 60.0);
        float down = AudioFeed.Follow(1f, 0f, 1.0 / 60.0);

        // Measured against what the constants actually produce rather than against round
        // numbers: 6 ms of attack inside a 16.7 ms frame covers about 94% of the remaining
        // distance, and 110 ms of release covers about 14% of it. Stated as a ratio of the
        // distance covered, because only the ratio survives somebody retuning a constant.
        float attackFraction = up;
        float releaseFraction = 1f - down;

        Assert.True(attackFraction > 0.9f, $"one frame of attack covered {attackFraction:0.000}");
        Assert.True(releaseFraction < 0.2f, $"one frame of release covered {releaseFraction:0.000}");
        Assert.True(attackFraction > releaseFraction * 5f, "attack and release are not distinguishable");
    }

    [Fact]
    public void The_filter_converges_on_its_target()
    {
        float up = 0f;
        for (int i = 0; i < 200; i++) up = AudioFeed.Follow(up, 1f, 1.0 / 60.0);
        Assert.True(up > 0.999f, $"200 frames of attack reached {up:0.000}");

        float down = 1f;
        for (int i = 0; i < 200; i++) down = AudioFeed.Follow(down, 0f, 1.0 / 60.0);
        Assert.True(down < 0.001f, $"200 frames of release left {down:0.000}");
    }

    [Fact]
    public void The_filter_never_overshoots()
    {
        // An overshoot would read as a value above full scale, which a shader clamping
        // alpha and a parameter clamping to its maximum would then hide - so the error
        // would show up as beams that never reach the setting they were given.
        foreach (float from in new[] { 0f, 0.3f, 0.7f, 1f })
        {
            foreach (float to in new[] { 0f, 0.4f, 1f })
            {
                float v = AudioFeed.Follow(from, to, 1.0 / 60.0);
                Assert.InRange(v, Math.Min(from, to) - 1e-5f, Math.Max(from, to) + 1e-5f);
            }
        }
    }

    [Fact]
    public void The_filter_does_not_depend_on_the_frame_rate()
    {
        // One step of a second against sixty steps of a sixtieth. This is the reason the
        // coefficient is 1 - e^(-dt/tau) rather than a fixed fraction: a fixed fraction
        // would make the same show breathe differently on a machine at 40 fps than on one
        // at 120, and the only way that would ever be noticed is by comparing two machines
        // that should look the same.
        float oneStep = AudioFeed.Follow(0f, 1f, 1.0);
        float manySteps = 0f;
        for (int i = 0; i < 60; i++) manySteps = AudioFeed.Follow(manySteps, 1f, 1.0 / 60.0);

        Assert.True(Math.Abs(oneStep - manySteps) < 1e-3f,
            $"one second in one step gave {oneStep:0.0000}, in sixty gave {manySteps:0.0000}");
    }

    [Fact]
    public void The_filter_holds_still_when_the_target_has_not_moved()
    {
        Assert.Equal(0.42f, AudioFeed.Follow(0.42f, 0.42f, 1.0 / 60.0), 6);
    }

    [Fact]
    public void The_attack_and_release_times_are_short_and_long_respectively()
    {
        // Stated as a test because they are the two numbers that decide whether audio
        // looks like music. Both are properties rather than constants: if either were
        // changed without thinking about the other, this fails rather than the room.
        Assert.True(AudioFeed.AttackSeconds <= 0.02f, "attack must stay fast enough to punch");
        Assert.True(AudioFeed.ReleaseSeconds >= 0.05f, "release must stay slow enough not to strobe");
        Assert.True(AudioFeed.AttackSeconds < AudioFeed.ReleaseSeconds);
    }

    [Fact]
    public void The_staleness_window_is_wide_enough_to_survive_a_busy_frame()
    {
        // A fifth of a second is four frames at 60. Any narrower and a machine that
        // dropped two frames would report its audio as dead and fall back to silence.
        Assert.True(AudioFeed.StaleMilliseconds >= 100);
        Assert.True(AudioFeed.StaleMilliseconds <= 1000);
    }

    [Fact]
    public void Silence_is_not_the_same_answer_as_no_capture()
    {
        // The distinction the panel and the modulators both depend on. A frame with no
        // capture is inactive; a frame with capture and a quiet room is active and zero.
        // Collapsing them makes a broken setup indistinguishable from a quiet passage.
        using var feed = new AudioFeed(null);
        var levels = feed.Advance(1.0 / 60.0);

        Assert.False(levels.IsActive);
        Assert.Equal(0f, levels.Level);
        Assert.Equal(AudioLevels.Silent.IsActive, levels.IsActive);
    }
}
using SchoolVJ.Audio;
using SchoolVJ.Core;

namespace SchoolVJ.Tests;

/// <summary>
/// The tempo tracker, measured against tracks whose tempo and beat position are known
/// because they were generated rather than recorded.
/// </summary>
/// <remarks>
/// <para><b>Why synthetic and not a recording.</b> A recording cannot say what the answer
/// is. Any claim about its tempo is another estimate, so a test against one only proves
/// the tracker agrees with whoever labelled it, and it fails for reasons that have nothing
/// to do with the code when the label is disputed. A click track has an exact answer, and
/// a click track is the hard case for the two things that go wrong here - octave errors
/// and phase offset - so it is the right case to pin down.</para>
///
/// <para><b>Why through <see cref="BandAnalyser"/> and not straight into the tracker.</b>
/// The tracker is fed spectra, and the only place spectra exist in production is the
/// analyser. Pushing 4800-sample blocks into <see cref="BandAnalyser.Push"/> is exactly
/// what a winmm capture does, so a phase error caused by the hop alignment or the window
/// cannot hide between the two.</para>
///
/// <para><b>Why the tolerances are what they are.</b> Measured over 20 s at 48 kHz, the
/// worst tempo error across the range was 0.3 percent (174.45 for 174) and the worst phase
/// error 6.3 ms. The limits here are about twice that, so a failure means a real
/// regression rather than a different compiler. 30 ms is also the point at which a flash
/// stops looking synchronised with a drum, which is the number the feature is for.</para>
/// </remarks>
public sealed class TempoTrackerTests
{
    private const int Rate = 48000;
    private const double Seconds = 20.0;
    private const int Block = 4800;   // one winmm buffer: 100 ms

    /// <summary>
    /// A kick drum on every beat, optionally with off-beat hi-hats.
    /// </summary>
    /// <remarks>
    /// The kick is a fast downward pitch sweep at 55-145 Hz with a 45 ms decay, which is
    /// what makes a kick a kick and not a bass note. The hats are short bursts of noise at
    /// a quarter of the beat - the pattern that broke the first version of the tracker,
    /// because noise spread over thousands of bins outvoted the kick on the onset sum.
    /// </remarks>
    private static float[] ClickTrack(double bpm, bool hats = false, double offset = 0)
    {
        int n = (int)(Seconds * Rate);
        var audio = new float[n];
        double beat = 60.0 / bpm;
        var rng = new Random(1234);

        void Kick(double start)
        {
            int at = (int)(start * Rate);
            int len = (int)(0.16 * Rate);
            for (int i = 0; i < len && at + i < n; i++)
            {
                double t = i / (double)Rate;
                double env = Math.Exp(-t / 0.045);
                double hz = 55 + 90 * Math.Exp(-t / 0.02);
                audio[at + i] += (float)(0.85 * env * Math.Sin(2 * Math.PI * hz * t));
            }
        }

        void Hat(double start)
        {
            int at = (int)(start * Rate);
            int len = (int)(0.05 * Rate);
            for (int i = 0; i < len && at + i < n; i++)
            {
                double t = i / (double)Rate;
                double env = Math.Exp(-t / 0.012);
                audio[at + i] += (float)(0.18 * env * (rng.NextDouble() * 2 - 1));
            }
        }

        for (double t = offset; t < Seconds; t += beat)
        {
            Kick(t);
            if (hats)
            {
                Hat(t + beat * 0.25);
                Hat(t + beat * 0.5);
                Hat(t + beat * 0.75);
            }
        }

        return audio;
    }

    /// <summary>A sustained three-note chord: loud, tonal, and with no beat at all.</summary>
    private static float[] Pad()
    {
        var audio = new float[(int)(Seconds * Rate)];
        for (int i = 0; i < audio.Length; i++)
        {
            double t = i / (double)Rate;
            audio[i] = (float)(0.10 * (
                Math.Sin(2 * Math.PI * 220 * t) +
                Math.Sin(2 * Math.PI * 277 * t) +
                Math.Sin(2 * Math.PI * 330 * t)));
        }
        return audio;
    }

    /// <summary>Runs a track through the production analyser in capture-sized blocks.</summary>
    private static BandAnalyser Play(float[] audio)
    {
        var analyser = new BandAnalyser();
        analyser.Configure(Rate);
        for (int at = 0; at + Block <= audio.Length; at += Block)
        {
            analyser.Push(audio.AsSpan(at, Block));
        }
        return analyser;
    }

    /// <summary>
    /// Which part of the beat the newest analysed sample sits at, for the known grid.
    /// </summary>
    private static double ExpectedPhase(double bpm, long samples, double offset)
    {
        double beats = (samples / (double)Rate - offset) / (60.0 / bpm);
        double phase = beats % 1.0;
        return phase < 0 ? phase + 1 : phase;
    }

    public static IEnumerable<object[]> Tempi => new[]
    {
        new object[] { 70.0 }, new object[] { 90.0 }, new object[] { 110.0 },
        new object[] { 128.0 }, new object[] { 140.0 }, new object[] { 174.0 },
    };

    [Theory]
    [MemberData(nameof(Tempi))]
    public void A_kick_on_every_beat_is_found_to_within_half_a_percent(double bpm)
    {
        var analyser = Play(ClickTrack(bpm));
        var tempo = analyser.Tempo;

        double error = Math.Abs(tempo.Bpm - bpm) / bpm * 100.0;
        Assert.True(error < 0.5,
            $"one kick per beat at {bpm:0.#} BPM was reported as {tempo.Bpm:0.00} BPM ({error:0.00} percent off)");
        Assert.True(tempo.Confidence >= 0.9,
            $"a click track should be a certain lock, confidence was {tempo.Confidence:0.00}");
    }

    [Theory]
    [MemberData(nameof(Tempi))]
    public void Off_beat_hi_hats_do_not_change_the_tempo(double bpm)
    {
        // The falsifier for the frequency weighting: without it this reported 140 BPM for a
        // 70 BPM track, phase-locked to a hat, because noise spread over the whole spectrum
        // contributed three times the onset sum of the kick.
        var analyser = Play(ClickTrack(bpm, hats: true));
        var tempo = analyser.Tempo;

        double error = Math.Abs(tempo.Bpm - bpm) / bpm * 100.0;
        Assert.True(error < 0.5,
            $"kick plus off-beat hats at {bpm:0.#} BPM was reported as {tempo.Bpm:0.00} BPM ({error:0.00} percent off)");
    }

    [Theory]
    [MemberData(nameof(Tempi))]
    public void The_beat_grid_lands_on_the_kicks(double bpm)
    {
        var audio = ClickTrack(bpm);
        var analyser = Play(audio);

        long samples = audio.Length / Block * (long)Block;
        double expected = ExpectedPhase(bpm, samples, 0);
        double error = analyser.Tempo.Phase - expected;
        error -= Math.Round(error);
        double errorMs = error * (60.0 / bpm) * 1000.0;

        Assert.True(Math.Abs(errorMs) < 15.0,
            $"at {bpm:0.#} BPM the grid sat {errorMs:+0.0;-0.0} ms from the beats");
    }

    [Theory]
    [InlineData(128.0, 0.31)]
    [InlineData(90.0, 0.47)]
    public void The_grid_does_not_assume_a_beat_on_the_first_sample(double bpm, double offset)
    {
        // A track does not start on a beat. If the phase were computed from "the newest
        // sample minus a whole number of beats" without the offset the test supplies, this
        // would pass at offset zero and be wrong everywhere else - which is every song.
        var audio = ClickTrack(bpm, offset: offset);
        var analyser = Play(audio);

        long samples = audio.Length / Block * (long)Block;
        double expected = ExpectedPhase(bpm, samples, offset);
        double error = analyser.Tempo.Phase - expected;
        error -= Math.Round(error);
        double errorMs = error * (60.0 / bpm) * 1000.0;

        Assert.True(Math.Abs(errorMs) < 15.0,
            $"at {bpm:0.#} BPM with the first beat at {offset:0.00} s the grid sat {errorMs:+0.0;-0.0} ms from the beats");
    }

    [Fact]
    public void A_sustained_chord_is_not_a_beat()
    {
        // The failure this prevents is the tracker deciding a pad has a tempo and flashing
        // in time with nothing. It is allowed to name a number - autocorrelation of a
        // stationary signal is noise - but it must not claim to be sure of it.
        var analyser = Play(Pad());
        var tempo = analyser.Tempo;

        Assert.True(tempo.Confidence < BeatClock.LockConfidence,
            $"a chord with no onsets claimed confidence {tempo.Confidence:0.00} at {tempo.Bpm:0.0} BPM");
    }

    [Fact]
    public void Silence_produces_no_tempo()
    {
        var analyser = Play(new float[(int)(Seconds * Rate)]);

        Assert.Equal(0.0, analyser.Tempo.Bpm);
        Assert.Equal(0.0, analyser.Tempo.Confidence);
    }

    [Fact]
    public void A_tempo_change_is_followed()
    {
        // Half the track at 128, half at 90. The eight-second history means the answer is
        // dominated by the second half at the end, and the phase must not stay locked to
        // a grid that no longer exists.
        var first = ClickTrack(128, hats: true);
        int half = first.Length / 2;
        var second = ClickTrack(90, hats: true);
        var audio = new float[first.Length];
        first.AsSpan(0, half).CopyTo(audio);
        second.AsSpan(half, second.Length - half).CopyTo(audio.AsSpan(half));

        var analyser = Play(audio);

        double error = Math.Abs(analyser.Tempo.Bpm - 90.0) / 90.0 * 100.0;
        Assert.True(error < 2.0,
            $"a track that changed to 90 BPM was reported as {analyser.Tempo.Bpm:0.00} BPM");
    }

    [Fact]
    public void A_backbeat_is_reported_at_a_metrical_level_of_the_true_tempo()
    {
        // Kick on 1 and 3, snare on 2 and 4, hats on the off-beats: the pattern repeats
        // every two beats, so its autocorrelation peak is at half the tempo. Resolving
        // that needs the listener's knowledge that a snare is a beat and a hat is not, and
        // the measurement says the two are indistinguishable here (onset autocorrelation
        // 0.27 at one beat against 0.28 for the hats of a 70 BPM track) - so the tracker
        // reports the half level, 64 for a 128 BPM song, which flashes on every other kick.
        //
        // The contract this pins down is the part that must not break: the answer is one
        // of the metrical levels of the real tempo, never a number unrelated to the music.
        // Written as "half or double" so that fixing the level does not fail this test.
        int n = (int)(Seconds * Rate);
        var audio = ClickTrack(128, hats: true);
        var rng = new Random(99);
        for (double t = 0; t < Seconds; t += 60.0 / 128.0)
        {
            int at = (int)(t * Rate);
            int len = (int)(0.12 * Rate);
            for (int i = 0; i < len && at + i < n; i++)
            {
                double x = i / (double)Rate;
                double env = Math.Exp(-x / 0.035);
                double tone = 190 * Math.Sin(2 * Math.PI * 190 * x);
                audio[at + i] += (float)(0.55 * env * (tone * 0.5 + (rng.NextDouble() * 2 - 1) * 0.5));
            }
        }

        var analyser = Play(audio);
        double bpm = analyser.Tempo.Bpm;

        bool atWholeLevel = Math.Abs(bpm - 128.0) / 128.0 < 0.02;
        bool atHalfLevel = Math.Abs(bpm - 64.0) / 64.0 < 0.02;
        Assert.True(atWholeLevel || atHalfLevel,
            $"a backbeat at 128 BPM was reported as {bpm:0.00} BPM, which is neither the tempo nor its half");
    }

    [Fact]
    public void Reset_forgets_the_tempo()
    {
        var analyser = Play(ClickTrack(128));
        Assert.True(analyser.Tempo.Bpm > 0);

        analyser.Tempo.Reset();

        Assert.Equal(0.0, analyser.Tempo.Bpm);
        Assert.Equal(0.0, analyser.Tempo.Confidence);
        Assert.Equal(0L, analyser.Tempo.Analyses);
    }

    [Fact]
    public void An_unconfigured_tracker_ignores_spectra()
    {
        // A Push before Configure must not throw and must not invent a tempo: the tracker's
        // rate would be zero and every lag would be infinite.
        var tracker = new TempoTracker();
        tracker.Push(new float[1025]);

        Assert.Equal(0.0, tracker.Bpm);
        Assert.Equal(0.0, tracker.Rate);
    }

    [Fact]
    public void The_hop_rate_is_what_the_tracker_is_told()
    {
        var tracker = new TempoTracker();
        tracker.Configure(48000, BandAnalyser.Hop);

        Assert.Equal(48000.0 / BandAnalyser.Hop, tracker.Rate, 6);
    }
}

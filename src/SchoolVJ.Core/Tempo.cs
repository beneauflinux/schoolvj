namespace SchoolVJ.Core;

/// <summary>
/// Turns a stream of measured tempos and phases into this frame's beat.
/// </summary>
/// <remarks>
/// <para><b>Why a clock and not the measurement itself.</b> An analysis arrives about ten
/// times a second, and a frame is drawn sixty. A flash sent at the moment a beat was
/// measured would fire on the next analysis, up to a hundred milliseconds late, and a
/// flash is only worth having if it is on the beat. So the measurement is used to steer a
/// clock that runs at frame rate: the clock says where the beat is <i>now</i>, and each
/// new measurement pulls it back into line.</para>
///
/// <para><b>Why a phase-locked loop and not a snap.</b> Every measurement is noisy - the
/// analysis window is 43 ms long and the onsets inside it are not all equally strong - so
/// adopting each phase outright would make the beat jitter by tens of milliseconds ten
/// times a second. Correcting a fraction of the error on each measurement trades that
/// jitter for a few hundred milliseconds of settling time, which nobody watching a light
/// show will ever see, and keeps the flash steady, which everybody will.</para>
///
/// <para><b>What is rejected and why.</b> A measurement that claims the beats have moved
/// by more than a quarter of a beat is not a correction, it is a different answer - an
/// off-beat accent, a tempo estimate landing on the half-bar, a song change. The clock
/// ignores those and keeps counting; a tempo that differs by more than twenty percent is
/// treated as a new song and adopted whole, phase included, because holding a 90 BPM
/// grid through a change to 140 would leave the flash on the wrong side of the beat for
/// as long as the song lasted.</para>
/// </remarks>
public sealed class BeatClock
{
    /// <summary>The tempo every speed ratio is measured against.</summary>
    /// <remarks>
    /// 128 rather than 120 because that is where most dance music sits and it is the
    /// tempo the demo show was built at, so "follows the tempo" means "unchanged" there
    /// and visibly slower or faster around it.
    /// </remarks>
    public const float ReferenceBpm = 128f;

    /// <summary>Confidence below which nothing is believed.</summary>
    public const float LockConfidence = 0.35f;

    /// <summary>Slowest and fastest tempo the clock will run at.</summary>
    /// <remarks>
    /// Wider than the tracker's own range on purpose: this is a guard against a nonsense
    /// sample, not a second tempo detector, and a value inside the range that the tracker
    /// can never produce is still safer than a clock that stops.
    /// </remarks>
    public const float MinBpm = 50f, MaxBpm = 220f;

    /// <summary>Fraction of the phase error corrected per measurement.</summary>
    public const double PhaseGain = 0.35;

    /// <summary>Fraction of the tempo difference adopted per measurement.</summary>
    public const float BpmGain = 0.25f;

    /// <summary>A tempo difference larger than this fraction is a new song, not a drift.</summary>
    public const float RelockFraction = 0.20f;

    /// <summary>Largest phase error that is treated as a correction rather than an answer.</summary>
    public const double MaxPhaseError = 0.25;

    /// <summary>Seconds without a measurement before the lock fades.</summary>
    public const float StaleSeconds = 0.75f;

    /// <summary>Time constant of the flash envelope after a beat, in seconds.</summary>
    /// <remarks>
    /// 110 ms is a flash that is clearly over before the next beat at any tempo above
    /// 60 BPM, and long enough to be seen rather than being one frame of a 60 Hz display.
    /// </remarks>
    public const float PulseDecaySeconds = 0.11f;

    private long _sequence = long.MinValue;
    private double _phase;
    private float _bpm;
    private float _confidence;
    private float _sinceObservation = StaleSeconds;

    /// <summary>The tempo the clock is running at, or zero before the first lock.</summary>
    public float Bpm => _bpm;

    /// <summary>Where the beat grid sits right now: 0 is a beat, 0.5 halfway between two.</summary>
    public double Phase => _phase;

    /// <summary>How much the current tempo and phase are trusted, 0..1.</summary>
    public float Confidence => _confidence;

    /// <summary>
    /// How fast motion should run, relative to <see cref="ReferenceBpm"/>.
    /// </summary>
    /// <remarks>
    /// 1.0 when there is no lock, so a show without music looks exactly as it did before
    /// there was a tempo feature. Clamped to half and double speed: a tempo that is
    /// correct but at the edge of the range should slow the beams down, not stop them,
    /// and a wrong one should not make the show unwatchable until the next bar.
    /// </remarks>
    /// <summary>
    /// How fast motion should run, relative to <see cref="ReferenceBpm"/>, or 1 when
    /// nothing is locked.
    /// </summary>
    public float TempoScale => ScaleFor(_bpm, _confidence);

    /// <summary>
    /// The tempo ratio for a measured tempo and confidence.
    /// </summary>
    /// <remarks>
    /// A static function rather than only a property because <see cref="AudioLevels"/>
    /// carries the same three numbers and needs the same answer. Two implementations of
    /// "how fast should the beams move" would disagree the first time one of them was
    /// tuned, and the disagreement would look like the motion lagging the music.
    /// </remarks>
    public static float ScaleFor(float bpm, float confidence) =>
        confidence >= LockConfidence && bpm > 0
            ? Math.Clamp(bpm / ReferenceBpm, 0.5f, 2f)
            : 1f;

    /// <summary>
    /// The flash envelope: 1 at the beat, decaying to 0 before the next one.
    /// </summary>
    /// <remarks>
    /// Zero rather than decayed history when the lock is gone, because a flash that
    /// repeats at a tempo nobody is playing is worse than no flash: it reads as the show
    /// being out of time, which is the one thing this feature exists to prevent.
    /// </remarks>
    public float Pulse
    {
        get
        {
            if (_confidence < LockConfidence || _bpm <= 0) return 0f;

            double seconds = _phase * 60.0 / _bpm;
            return Math.Clamp((float)Math.Exp(-seconds / PulseDecaySeconds), 0f, 1f);
        }
    }

    /// <summary>
    /// Offers one measurement. Repeated measurements with the same sequence are ignored.
    /// </summary>
    /// <param name="sequence">The analysis counter the numbers came with.</param>
    /// <param name="bpm">Tempo in beats per minute.</param>
    /// <param name="phase">Grid position at the newest analysed sample, 0..1.</param>
    /// <param name="confidence">How much the analyser trusts itself, 0..1.</param>
    public void Observe(long sequence, double bpm, double phase, double confidence)
    {
        if (sequence == _sequence) return;
        _sequence = sequence;

        if (!(bpm >= MinBpm && bpm <= MaxBpm)) return;
        if (!(confidence >= LockConfidence)) return;
        if (!(phase >= 0 && phase <= 1)) return;

        _sinceObservation = 0f;

        if (_bpm <= 0 || Math.Abs((float)bpm - _bpm) > _bpm * RelockFraction)
        {
            _bpm = (float)bpm;
            _phase = Wrap(phase);
            _confidence = (float)confidence;
            return;
        }

        _bpm += ((float)bpm - _bpm) * BpmGain;

        // The shortest way round the circle: a measurement at 0.98 against a clock at
        // 0.02 is 0.04 early, not 0.96 late.
        double error = phase - _phase;
        error -= Math.Round(error);

        if (Math.Abs(error) <= MaxPhaseError)
        {
            _phase = Wrap(_phase + error * PhaseGain);
        }

        _confidence += ((float)confidence - _confidence) * 0.5f;
    }

    /// <summary>Advances the grid by one frame. Call once per frame and nowhere else.</summary>
    public void Step(float dt)
    {
        if (!(dt > 0f) || dt > 0.25f) dt = 1f / 60f;

        if (_bpm > 0)
        {
            _phase += dt * _bpm / 60.0;
            _phase -= Math.Floor(_phase);
        }

        _sinceObservation += dt;
        if (_sinceObservation > StaleSeconds)
        {
            // Faded rather than snapped, so a host that drops one message does not blink
            // the flash off and back on.
            _confidence = Math.Max(0f, _confidence - dt / StaleSeconds);
        }
    }

    /// <summary>Forgets the lock. The next measurement starts from scratch.</summary>
    public void Reset()
    {
        _sequence = long.MinValue;
        _phase = 0;
        _bpm = 0;
        _confidence = 0;
        _sinceObservation = StaleSeconds;
    }

    private static double Wrap(double phase)
    {
        phase %= 1.0;
        return phase < 0 ? phase + 1.0 : phase;
    }
}

/// <summary>
/// The show's motion clock: it advances at real time multiplied by the tempo ratio, so
/// that everything driven by it moves with the music.
/// </summary>
/// <remarks>
/// <para><b>Why time itself and not each generator's speed.</b> Motion in this application
/// is already expressed as "a function of time" - an oscillator's rate, a spin speed, a
/// sway, a pulse. Multiplying the speed of each one would mean every generator and every
/// modulator had to know about tempo, and the next generator added would forget. Advancing
/// the clock everything already reads reaches all of them at once, including params a user
/// has wired up themselves.</para>
///
/// <para><b>Why it is separate from <see cref="FrameContext.Time"/>.</b> Keyframes and the
/// timeline are authored against real seconds - a dissolve that takes two seconds takes
/// two seconds - and stretching those with the song would make a saved show play back
/// differently at a different tempo. Only motion reads this clock.</para>
///
/// <para><b>Why it is integrated rather than computed.</b> <c>time * scale</c> jumps
/// whenever the scale changes, because the whole history is multiplied by the new number.
/// Integrating <c>dt * scale</c> keeps the clock continuous, which is what makes a tempo
/// that re-locks mid-song bend the motion instead of teleporting it.</para>
/// </remarks>
public sealed class MusicClock
{
    /// <summary>Range of the tempo ratio. See <see cref="BeatClock.TempoScale"/>.</summary>
    public const float MinScale = 0.5f, MaxScale = 2f;

    /// <summary>The clock's current value, in seconds of "musical time".</summary>
    public double Time { get; private set; }

    /// <summary>True once the clock has been given its starting value.</summary>
    public bool Started { get; private set; }

    /// <summary>
    /// Advances the clock by one frame and returns its new value.
    /// </summary>
    /// <param name="now">Real show time, used once to seed the clock.</param>
    /// <param name="dt">Seconds since the last frame.</param>
    /// <param name="scale">Tempo ratio, 1 = real time.</param>
    public double Step(double now, double dt, float scale)
    {
        if (!Started)
        {
            Time = now;
            Started = true;
            return Time;
        }

        if (!(dt > 0) || dt > 0.5) dt = 1.0 / 60.0;
        Time += dt * Math.Clamp(scale, MinScale, MaxScale);
        return Time;
    }

    /// <summary>Returns to "not started", so the next frame seeds from show time again.</summary>
    public void Reset()
    {
        Time = 0;
        Started = false;
    }
}

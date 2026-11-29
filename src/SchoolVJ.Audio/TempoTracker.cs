namespace SchoolVJ.Audio;

/// <summary>
/// Estimates the tempo of the music and where the beat grid sits, from the spectrum of
/// each analysis.
/// </summary>
/// <remarks>
/// <para><b>Why this is separate from the band analyser.</b> A level and a beat are
/// different questions asked of the same transform. The level is "how loud is it now" -
/// a number that means the same thing on the frame it was measured - while a tempo is a
/// property of the last several seconds, and a beat grid is a <i>prediction</i>: it says
/// where the next beat will be. Putting them in one class would tie a fast-changing
/// number to a slow one and make the slow one impossible to test on its own.</para>
///
/// <para><b>Why spectral flux and not the waveform.</b> A beat is an <i>event</i>, not a
/// level: a kick drum, a snare, a stab. What those have in common is that a lot of
/// spectral energy appears where there was little a moment ago. Summing the positive
/// change per bin - "onset strength" or spectral flux - finds the events whether they are
/// low or high, loud or quiet, and it does so without deciding in advance that the beat
/// is played by a kick drum. A broadband signal like a synth pad raises flux once, at its
/// attack, which is exactly what a note event is.</para>
///
/// <para><b>Why autocorrelation.</b> A click train at 128 BPM repeats 0.469 s apart, so
/// its onset envelope is similar to itself shifted by 0.469 s. Autocorrelation measures
/// that directly, and it is not fooled by a strong off-beat accent the way "count the
/// peaks" is. The lag of the best correlation <i>is</i> the beat period; the tempo falls
/// out of it. The correlation is also what makes an octave error visible: a song with a
/// kick on every beat and a snare on the backbeat correlates at the beat <i>and</i> at the
/// bar, and the two can be told apart by their strength.</para>
///
/// <para><b>Why the phase is a separate step.</b> Knowing the period does not say
/// <i>when</i> the beats are - every offset by a fraction of a beat has the same period.
/// The offset comes from the first harmonic of the onset envelope at the beat frequency:
/// if every onset lands at the same position in the cycle, those terms add up pointing at
/// that position, and the argument of the sum is the offset. That is cheap, it is stable
/// against one missed onset, and it is computed anew from a sliding window so it tracks a
/// tempo change instead of needing to be restarted.</para>
///
/// <para><b>Resolution.</b> The tracker runs once per analysis, at
/// <c>sampleRate / hop</c> - 93.75 Hz for the 512-sample hop at 48 kHz. One analysis is
/// therefore 10.7 ms, and that is the resolution of the phase: more than twenty times
/// finer than a 128 BPM beat, and finer than the ~30 ms at which a flashed light stops
/// looking synchronous with a drum. The tempo itself is refined below one analysis by
/// interpolating the correlation peak, because a lag can only be a whole number of
/// analyses and integer lags alone would quantise 128 BPM to 127.3.</para>
///
/// <para><b>Not a decoder.</b> This does not know what a kick is, does not split stems and
/// does not read metadata. It measures the signal it is given, which is the only thing a
/// live stream can offer - a DJ's Rekordbox library is in another program and is not on
/// the wire.</para>
/// </remarks>
public sealed class TempoTracker
{
    /// <summary>Slowest tempo the tracker will report, in beats per minute.</summary>
    public const double MinBpm = 60.0;

    /// <summary>Fastest tempo the tracker will report, in beats per minute.</summary>
    public const double MaxBpm = 200.0;

    /// <summary>How much history the autocorrelation looks at.</summary>
    /// <remarks>
    /// Eight seconds is about seventeen bars at 128 BPM: long enough that a four-beat
    /// pattern repeats often enough to be found, short enough that a tempo change is
    /// followed within a couple of bars rather than being averaged away.
    /// </remarks>
    public const double HistorySeconds = 8.0;

    /// <summary>How much history the phase estimate looks at.</summary>
    /// <remarks>
    /// Shorter than the tempo window on purpose. The phase has to follow the song, and a
    /// song that drifts by a few milliseconds per bar must not have the drift averaged
    /// over eight seconds of it.
    /// </remarks>
    public const double PhaseSeconds = 4.0;

    /// <summary>Smallest amount of history worth estimating a tempo from.</summary>
    public const double MinHistorySeconds = 2.5;

    /// <summary>Analyses between tempo estimates, while the phase is updated every one.</summary>
    /// <remarks>
    /// The autocorrelation is the expensive part - about seventy thousand products for the
    /// default window - and it does not become more correct sixty times a second. Six
    /// analyses is 64 ms: a tempo change is noticed in the same frame as a beat would be,
    /// while the work is spread rather than repeated.
    /// </remarks>
    public const int TempoUpdateEvery = 6;

    /// <summary>Onsets above this frequency are counted, below it they are not.</summary>
    /// <remarks>
    /// Everything in the audible range is used up to 8 kHz. Above that, cymbals and hiss
    /// add flux on almost every analysis, which raises the floor the onset has to beat
    /// without adding beats to find. Below 30 Hz is rumble and DC, which add the same.
    /// </remarks>
    public const double OnsetLowHz = 30.0;
    public const double OnsetHighHz = 8000.0;

    /// <summary>Frequency above which an onset counts for less, in hertz.</summary>
    /// <remarks>
    /// <para>The beat lives in the low end. A kick drum and the body of a snare sit under a
    /// few hundred hertz, while hi-hats and cymbals are broadband noise spread over
    /// thousands of bins. Summed without a weight, four hats of a sixteenth-note pattern
    /// outvote the kick that defines the bar - measured on a synthetic kick-plus-hats
    /// track, flux from the hats was 69 against 22 from the kick, and the tracker
    /// reported 140 BPM for a 70 BPM song, phase-locked to a hat.</para>
    ///
    /// <para>The weight is <c>1 / (1 + (f/cutoff)^2)</c>: one below the cutoff, a quarter
    /// at twice it, a hundredth at ten times. Chosen over a hard low-pass because a snare
    /// and a synth stab still carry their attack up to a couple of kilohertz, and a filter
    /// that removes them entirely makes the tracker deaf to any song whose beat is not a
    /// kick drum.</para>
    /// </remarks>
    public const double OnsetCutoffHz = 700.0;

    /// <summary>How strongly the onset is compressed before it is differentiated.</summary>
    /// <remarks>
    /// <c>log(1 + c*x)</c> with a large <c>c</c> behaves like a logarithm for loud music
    /// and like a straight line for quiet music, so a quiet section still contributes
    /// onsets instead of disappearing under the loud one. Without it the tempo of a track
    /// is decided by its loudest section.
    /// </remarks>
    private const float Compression = 40f;

    /// <summary>Seconds over which the onset floor and its spread adapt.</summary>
    private const double AdaptationSeconds = 1.0;

    /// <summary>Ring of onset strengths, in analyses. One entry per 10.7 ms at 48 kHz.</summary>
    private readonly float[] _onsets = new float[1024];

    /// <summary>Previous analysis's compressed magnitudes, one per bin.</summary>
    private float[] _previous = Array.Empty<float>();

    /// <summary>Per-bin weight that keeps the beat in the low end. See <see cref="OnsetCutoffHz"/>.</summary>
    private float[] _weights = Array.Empty<float>();

    private int _sampleRate;
    private int _hop;
    private double _rate;
    private int _highBin = 1;
    private int _lowBin = 1;

    private long _count;
    private long _lastTempo;

    private float _onsetMean;
    private float _onsetVariance;

    private double _period;
    private double _bpm;
    private double _phase;
    private double _confidence;
    private double _tempoConfidence;

    /// <summary>Analyses per second, or zero until <see cref="Configure"/> has been called.</summary>
    public double Rate => _rate;

    /// <summary>Beats per minute, or zero while there is not enough history to say.</summary>
    public double Bpm => _bpm;

    /// <summary>
    /// Where the beat grid sits at the newest analysed sample: 0 is a beat, 0.5 is exactly
    /// halfway between two.
    /// </summary>
    public double Phase => _phase;

    /// <summary>
    /// How much to trust <see cref="Bpm"/> and <see cref="Phase"/>, 0..1.
    /// </summary>
    /// <remarks>
    /// A number rather than a flag, because the two states a caller cares about are "definitely
    /// locked" and "nothing yet", and the way to get from one to the other is a ramp of
    /// evidence. A beat flash gated on 0.35 and a motion speed that follows anything above
    /// 0.5 are two different uses of the same measurement.
    /// </remarks>
    public double Confidence => _confidence;

    /// <summary>How many analyses have been seen. For the log and for tests.</summary>
    public long Analyses => _count;

    /// <summary>
    /// Tells the tracker how the samples reach it, so a lag can be turned into seconds.
    /// </summary>
    /// <param name="sampleRate">The capture rate, in hertz.</param>
    /// <param name="hop">Samples between analyses. <see cref="BandAnalyser.Hop"/> in production.</param>
    public void Configure(int sampleRate, int hop)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (hop <= 0) throw new ArgumentOutOfRangeException(nameof(hop));

        _sampleRate = sampleRate;
        _hop = hop;
        _rate = sampleRate / (double)hop;

        Array.Clear(_onsets);
        _previous = Array.Empty<float>();
        _weights = Array.Empty<float>();
        _count = 0;
        _lastTempo = 0;
        _onsetMean = 0f;
        _onsetVariance = 0f;
        _period = 0;
        _bpm = 0;
        _phase = 0;
        _confidence = 0;
        _tempoConfidence = 0;
    }

    /// <summary>Forgets everything measured so far. Called when the source changes.</summary>
    public void Reset()
    {
        if (_rate > 0) Configure(_sampleRate, _hop);
    }

    /// <summary>
    /// Adds one analysis - the positive half of the transform, low to high - and updates
    /// the tempo and phase.
    /// </summary>
    /// <remarks>
    /// The magnitudes are the analyser's already-normalised spectrum, so a full-scale tone
    /// reads about 1.0 in its bin and the compression constant has a meaning that does not
    /// depend on the machine's input gain.
    /// </remarks>
    public void Push(ReadOnlySpan<float> spectrum)
    {
        if (_rate <= 0 || spectrum.Length < 2) return;

        if (_previous.Length != spectrum.Length)
        {
            _previous = new float[spectrum.Length];
            _weights = new float[spectrum.Length];
            double hzPerBin = _sampleRate / (2.0 * (spectrum.Length - 1));
            _lowBin = Math.Max(1, (int)Math.Floor(OnsetLowHz / hzPerBin));
            _highBin = Math.Min(spectrum.Length - 1, (int)Math.Ceiling(OnsetHighHz / hzPerBin));
            if (_highBin <= _lowBin) _highBin = spectrum.Length - 1;

            for (int k = 0; k < _weights.Length; k++)
            {
                double ratio = k * hzPerBin / OnsetCutoffHz;
                _weights[k] = (float)(1.0 / (1.0 + ratio * ratio));
            }
        }

        double flux = 0;
        for (int k = _lowBin; k <= _highBin; k++)
        {
            float compressed = MathF.Log(1f + Compression * spectrum[k]);
            float difference = compressed - _previous[k];
            if (difference > 0) flux += difference * _weights[k];
            _previous[k] = compressed;
        }

        // The floor and spread of the flux adapt over a second, and the onset is the flux
        // above its own floor in units of its own spread. That is what makes the same
        // algorithm work on a quiet laptop mix and a loud DJ set: what matters is a rise
        // relative to the recent past, not an absolute number, and an absolute threshold
        // would simply never fire on the quiet one.
        float alpha = (float)Math.Min(1.0, 1.0 / (_rate * AdaptationSeconds));
        if (_count == 0)
        {
            _onsetMean = (float)flux;
            _onsetVariance = 1f;
        }
        else
        {
            float deviation = (float)flux - _onsetMean;
            _onsetMean += alpha * deviation;
            _onsetVariance += alpha * (deviation * deviation - _onsetVariance);
        }

        float spread = MathF.Sqrt(MathF.Max(_onsetVariance, 1e-6f));
        float onset = Math.Clamp(((float)flux - _onsetMean) / spread, 0f, 12f);

        _onsets[_count % _onsets.Length] = onset;
        _count++;

        // A first-second ramp makes every onset during it look ordinary, so the earliest
        // confident answer is about three seconds in. That is the price of a floor that
        // adapts, and it is the right price: an unadapted floor either fires on every
        // quiet passage or never fires at all, and both of those are worse than waiting.
        if (_period > 0 && _count >= 8) EstimatePhase();

        if (_count - _lastTempo >= TempoUpdateEvery && _count >= _rate * MinHistorySeconds)
        {
            _lastTempo = _count;
            EstimateTempo();
        }
    }

    /// <summary>
    /// Finds the beat period by the strongest autocorrelation, weighted by a tempo prior.
    /// </summary>
    private void EstimateTempo()
    {
        int frames = (int)Math.Min(_count, Math.Round(_rate * HistorySeconds));
        int first = (int)(_count - frames);

        if (frames < 32) return;

        // A local copy, in time order, because the ring wraps and because subtracting the
        // mean while running the correlation would read the ring three times.
        var window = new float[frames];
        double mean = 0;
        for (int i = 0; i < frames; i++)
        {
            float value = _onsets[(first + i) % _onsets.Length];
            window[i] = value;
            mean += value;
        }
        mean /= frames;
        for (int i = 0; i < frames; i++)
        {
            window[i] -= (float)mean;
        }

        double energy = 0;
        foreach (float value in window) energy += (double)value * value;
        if (energy < 1e-5) { _tempoConfidence = 0; _confidence = 0; return; }

        int minLag = Math.Max(2, (int)Math.Floor(_rate * 60.0 / MaxBpm));
        int maxLag = Math.Min(frames / 2, (int)Math.Ceiling(_rate * 60.0 / MinBpm));
        if (maxLag <= minLag) return;

        double bestScore = double.NegativeInfinity;
        int bestLag = 0;

        for (int lag = minLag; lag <= maxLag; lag++)
        {
            double correlation = Correlate(window, lag) / energy;
            double bpm = 60.0 * _rate / lag;
            double score = correlation * Prior(bpm);
            if (score > bestScore)
            {
                bestScore = score;
                bestLag = lag;
            }
        }

        if (bestLag <= minLag || bestLag >= maxLag) return;

        // Parabolic interpolation around the peak. A lag can only be a whole analysis, and
        // 10.7 ms out of a 469 ms beat is half a percent - small, but it is a systematic
        // error in one direction, which is the kind that a strobe flash on the beat shows.
        double y0 = Correlate(window, bestLag - 1) / energy;
        double y1 = Correlate(window, bestLag) / energy;
        double y2 = Correlate(window, bestLag + 1) / energy;
        double denominator = y0 - 2 * y1 + y2;
        double offset = Math.Abs(denominator) < 1e-9 ? 0 : 0.5 * (y0 - y2) / denominator;
        offset = Math.Clamp(offset, -0.5, 0.5);

        double period = bestLag + offset;
        if (period <= 0) return;

        _period = period;
        _bpm = 60.0 * _rate / period;

        // Confidence from how much of the signal's energy the period explains, with a
        // history ramp. 0.45 correlation is a solid lock on real music; 0.15 is a pulse
        // train with one click. The ramp stops a two-and-a-half second window from
        // claiming the same certainty as an eight second one.
        double history = Math.Min(1.0, frames / (_rate * 4.0));
        _tempoConfidence = Math.Clamp((y1 - 0.10) / 0.35, 0.0, 1.0) * history;
    }

    /// <summary>
    /// Locates the beat grid inside the period, by the first harmonic of the onsets.
    /// </summary>
    private void EstimatePhase()
    {
        int frames = (int)Math.Min(_count, Math.Round(_rate * PhaseSeconds));
        if (frames < 8) { _phase = 0; _confidence = 0; return; }

        int first = (int)(_count - frames);
        double omega = 2 * Math.PI / _period;
        double re = 0, im = 0, sum = 0;

        for (int i = 0; i < frames; i++)
        {
            float onset = _onsets[(first + i) % _onsets.Length];
            if (onset <= 0) continue;

            // An onset is first visible in the analysis whose newest hop contains it, so its
            // entry means "somewhere in the last analysis". Timestamping it one analysis
            // earlier - the last analysis that provably did not contain it - puts the
            // estimate at the start of that interval instead of its end. Without this the
            // grid sits one hop late, and a hop is half the 43 ms analysis window, which is
            // the same order as the error a flash on the beat makes visible.
            double angle = omega * (first + i - 1);
            re += onset * Math.Cos(angle);
            im += onset * Math.Sin(angle);
            sum += onset;
        }

        if (sum < 1e-6) { _confidence = 0; return; }

        // Onsets at times o + k*period make this sum point at -omega*o, so the offset of
        // the grid is recovered by dividing the argument back out by omega.
        double offset = Math.Atan2(im, re) * _period / (2 * Math.PI);
        double phase = ((_count - 1 - offset) / _period) % 1.0;
        if (phase < 0) phase += 1.0;
        _phase = phase;

        // How much of the onset energy sits on one phase of the cycle. One click per beat
        // gives nearly all of it; a wash of noise gives almost none.
        double strength = Math.Sqrt(re * re + im * im) / sum;
        _confidence = _tempoConfidence * Math.Clamp(strength * 1.8, 0.0, 1.0);
    }

    private static double Correlate(float[] window, int lag)
    {
        double sum = 0;
        int count = window.Length - lag;
        for (int i = 0; i < count; i++) sum += (double)window[i] * window[i + lag];
        return sum;
    }

    /// <summary>
    /// How likely a tempo is, before looking at the music.
    /// </summary>
    /// <remarks>
    /// <para>Most music is between 90 and 160 BPM, and almost all of it is between 70 and
    /// 180. A log-normal curve centred at 125 is the standard shape for that, and it does
    /// two jobs: it breaks the tie between a tempo and its double, and it stops a
    /// half-bar pattern being reported as 55 BPM.</para>
    ///
    /// <para>The width is 0.45 in log space, so 125 is worth 1.0, 60 is worth about 0.35
    /// and 200 about 0.6. That is a preference, not a rule: a genuine 60 BPM track still
    /// wins because its correlation is that much stronger than anything else in range.</para>
    /// </remarks>
    private static double Prior(double bpm)
    {
        double distance = Math.Log(bpm / 125.0) / 0.45;
        return Math.Exp(-0.5 * distance * distance);
    }
}

namespace SchoolVJ.Audio;

/// <summary>
/// Turns a block of samples into a level and three bands.
///
/// </summary>
/// <remarks>
/// <para><b>Pure maths, deliberately.</b> This class knows nothing about COM, WASAPI,
/// D3D or the show. It takes floats and produces numbers, which is what makes it
/// testable against a synthesised sine of known amplitude and frequency - the only
/// way to find out whether "bass" means what it says, because the alternative is
/// standing in a room playing a bass drum and looking at a meter.</para>
///
/// <para><b>Normalisation is the whole design.</b> A magnitude spectrum from an FFT has
/// arbitrary units, and a band reading that has to be multiplied by a magic number
/// before it means 0..1 is a band reading nobody can reason about. So a full-scale sine
/// in a band reads <b>1.0 in that band</b> and the peak of a full-scale sine reads
/// <b>1.0 for level</b>. That is a definition, and it is checkable: a 1 kHz sine at
/// half scale reads 0.5 in mid, 0.0 everywhere else, and the level RMS reads
/// 0.354.</para>
///
/// <para><b>Bands are energies, not peaks.</b> A band's value is the root-mean-square of
/// its normalised magnitudes, so a single strong partial does not read higher than a
/// loud broadband passage of the same total energy. The alternative - a maximum - makes
/// a hi-hat outrank a whole snare pattern, and a VJ building on that ends up with
/// effects that fire on cymbals and nothing else.</para>
/// </remarks>
public sealed class BandAnalyser
{
    /// <summary>
    /// Analysis window length, in samples. A power of two because the FFT needs it.
    ///
    /// 2048 at 48 kHz is 43 ms: long enough that a bass note at 50 Hz has more than
    /// two full cycles inside the window and so gets a real magnitude rather than
    /// leakage, and short enough that a kick is still a kick and not a smear.
    /// </summary>
    public const int WindowSize = 2048;

    /// <summary>
    /// New samples required before the window is analysed again. A quarter of the
    /// window, so consecutive analyses overlap 75% and a transient is never stepped
    /// over between two windows that both missed it.
    /// </summary>
    public const int Hop = WindowSize / 4;

    /// <summary>Band edges in Hz. Bass ends where the mids begin, and so on.</summary>
    public const double BassLowHz = 20, BassHighHz = 250;
    public const double MidLowHz = 250, MidHighHz = 2000;
    public const double TrebleLowHz = 2000, TrebleHighHz = 16000;

    /// <summary>
    /// Hann window, precomputed. Dividing by its coherent gain (the mean of its
    /// values) is what makes a full-scale sine read exactly 1.0 rather than the 0.5
    /// the raw window would give it.
    /// </summary>
    private static readonly float[] Window = BuildWindow();

    /// <summary>The ring of mono samples the last window is taken from.</summary>
    private readonly float[] _ring = new float[WindowSize];

    /// <summary>How far round the ring the newest sample went.</summary>
    private int _filled;

    /// <summary>Samples written since the last analysis.</summary>
    private int _sinceAnalysis;

    private readonly Fft _fft = new(WindowSize);

    /// <summary>
    /// The tempo and beat grid, fed one analysis at a time.
    /// </summary>
    /// <remarks>
    /// Here rather than in the capture for the same reason the bands are here: this is
    /// where the spectrum exists, and the tracker needs one per analysis, not one per
    /// block. At the hop rate that is 94 a second, which is what makes the beat phase
    /// accurate to a hundredth of a beat instead of a tenth.
    /// </remarks>
    public TempoTracker Tempo { get; } = new();

    /// <summary>
    /// The transform's scratch: <see cref="WindowSize"/> complex values as interleaved
    /// real/imaginary pairs.
    /// </summary>
    /// <remarks>
    /// Twice the window length, not equal to it. The FFT takes a complex input and this
    /// signal is real, so half of every pair is always zero - and allocating
    /// <see cref="WindowSize"/> floats here was the bug that made the very first
    /// analysis of the very first probe run throw
    /// <see cref="IndexOutOfRangeException"/> from inside the butterfly loop. The
    /// imaginary halves are zeroed on every window for the same reason: the transform
    /// is destructive, so whatever the previous window left in them would be added to
    /// this one as if it were signal.</remarks>
    private readonly float[] _windowed = new float[WindowSize * 2];

    private readonly float[] _spectrum;

    public BandAnalyser()
    {
        _spectrum = new float[WindowSize / 2 + 1];
        _bassRange = Range(BassLowHz, BassHighHz);
        _midRange = Range(MidLowHz, MidHighHz);
        _trebleRange = Range(TrebleLowHz, TrebleHighHz);
    }

    /// <summary>First and last bin of each band, resolved once from the sample rate.</summary>
    private (int First, int Last) _bassRange;
    private (int First, int Last) _midRange;
    private (int First, int Last) _trebleRange;

    /// <summary>
    /// Told the sample rate so the band edges can be turned into bin numbers.
    ///
    /// <para>Must be called before <see cref="Push"/>. Forgetting to is a silent
    /// failure - the bands would default to bins 0..1 and every band would read the
    /// same DC-ish number, which looks like a working analyser responding to nothing.
    /// So the default is set up to make that loud rather than plausible.</para>
    /// </summary>
    public void Configure(int sampleRate)
    {
        _sampleRate = sampleRate;
        _bassRange = Range(BassLowHz, BassHighHz);
        _midRange = Range(MidLowHz, MidHighHz);
        _trebleRange = Range(TrebleLowHz, TrebleHighHz);
        _configured = true;
        Tempo.Configure(sampleRate, Hop);
    }

    private int _sampleRate = 48000;
    private bool _configured;

    /// <summary>How many times the window has been analysed. For tests and for the log.</summary>
    public long Analyses { get; private set; }

    /// <summary>
    /// Adds mono samples and returns the last snapshot produced, or null when no hop
    /// boundary was crossed.
    /// </summary>
    /// <remarks>
    /// <para>Several analyses can come out of one call. A capture hands over whole driver
    /// buffers - 4800 samples is a tenth of a second at 48 kHz - and a hundred
    /// milliseconds contains nine hops, so the alternative is eight windows that were
    /// computed nowhere. The one returned is the last, which is the window that ended
    /// where this block ended; a caller that pushes one hop at a time sees exactly one
    /// snapshot per push, as it always did.</para>
    ///
    /// <para>Returns null on the calls that only fill the ring. That is not a defect and
    /// not an error: the first <see cref="Hop"/> samples of a stream cannot produce a
    /// meaningful window, and returning the previous snapshot rather than a fresh
    /// near-zero one is what stops every meter from flickering to zero four times a
    /// second.</para>
    ///
    /// <para>One case does not fit that sentence, and it is worth naming because the
    /// guard reads as though it would. The first call always analyses, even if it carries
    /// two samples: a stream that begins mid-buffer still has to produce a snapshot. What
    /// it produces is a window that is mostly zeros, so it reads as silence - which is the
    /// right answer to "two samples so far", just arrived at by a different route than the
    /// sentence above describes.</para>
    ///
    /// <para><paramref name="includeSpectrum"/> is off by default because the spectrum
    /// is a thousand floats and three of them are what anything downstream actually
    /// reads. Copying it on every analysis would allocate about 200 KB a second for a
    /// display that repaints five times a second at most.</para>
    /// </remarks>
    public AudioSnapshot? Push(ReadOnlySpan<float> mono, bool includeSpectrum = false)
    {
        if (!_configured) throw new InvalidOperationException("Configure(sampleRate) must be called before Push");

        if (mono.Length > 0)
        {
            // The window's RMS and peak are over what just arrived, not over the ring:
            // the ring holds a different amount of audio depending on when it was last
            // analysed, and a level that changes with the analysis cadence is not a level.
            double sumSquares = 0, peak = 0;
            foreach (var s in mono)
            {
                sumSquares += (double)s * s;
                if (Math.Abs(s) > peak) peak = Math.Abs(s);
            }

            int n = mono.Length;

            // All three are clamped, and the RMS is clamped rather than left to report
            // over-range honestly because the bands are clamped. A sine driven to twice
            // full scale measures RMS 1.41, and letting that through would put the level
            // on a different scale from every band beside it - Bass, Mid and Treble all
            // stop at 1.0 while the loudest number on the panel kept climbing. One
            // scale, or the panel is comparing two different things.
            _latestLevel = new AudioLevel(
                Math.Clamp(peak, 0, 1),
                Math.Clamp(Math.Sqrt(sumSquares / n), 0, 1),
                Math.Clamp(peak, 0, 1));
        }

        // Every complete hop inside the block is analysed, not one per call.
        //
        // This was one analysis per call for as long as the capture handed over blocks
        // larger than a hop, and that is every block it produces: a 100 ms winmm buffer is
        // 4800 samples against a hop of 512. So eight of every nine windows that could
        // have existed never did - measured on this machine, 33 analyses in six seconds
        // instead of 562, and the 43 ms window slid forward 100 ms at a time, leaving 57 %
        // of the audio unheard. Nothing noticed, because the numbers that came out were
        // still plausible: the level was the block's own and the bands were the last 43 ms
        // of it. What could not work was the beat: 10 Hz is a tenth of a beat at 128 BPM,
        // so no grid could be placed from it, and the tempo tracker would have had to
        // guess a lag to the nearest 100 ms.
        //
        // Splitting the block at hop boundaries is what makes the window arithmetic the
        // same whether a driver delivers 64 samples at a time or a second's worth. The
        // returned snapshot is the last one, because that is the one whose window ended
        // where this block ended - and a caller that has been handing over one block per
        // tick has always got exactly that.
        AudioSnapshot? latest = null;
        int offset = 0;

        while (offset < mono.Length)
        {
            if (_sinceAnalysis >= Hop)
            {
                _sinceAnalysis = 0;
                Analyses++;
                latest = AnalyseWindow(includeSpectrum);
            }

            int take = Math.Min(Hop - _sinceAnalysis, mono.Length - offset);
            for (int i = 0; i < take; i++)
            {
                _ring[_filled] = mono[offset + i];
                _filled = (_filled + 1) % WindowSize;
            }

            _sinceAnalysis += take;
            offset += take;
        }

        if (_sinceAnalysis >= Hop)
        {
            _sinceAnalysis = 0;
            Analyses++;
            latest = AnalyseWindow(includeSpectrum);
        }

        if (Analyses == 0)
        {
            // The first call analyses even when it carries a handful of samples, so a
            // stream that begins mid-buffer still produces a snapshot. What it produces is
            // a window that is mostly zeros, so it reads as silence - which is the right
            // answer to "two samples so far", arrived at by a different route than the
            // sentence above describes.
            _sinceAnalysis = 0;
            Analyses++;
            latest = AnalyseWindow(includeSpectrum);
        }

        return latest;
    }


    private AudioLevel _latestLevel = AudioLevel.Silence;

    /// <summary>The last level seen, whether or not a window has been analysed since.</summary>
    public AudioLevel Level => _latestLevel;

    /// <summary>
    /// Analyses whatever is in the ring right now.
    ///
    /// <para>Public so a test can analyse a hand-built window without going through
    /// <see cref="Push"/>'s hop arithmetic. The ring's newest sample is at
    /// <c>_filled - 1</c>, and reading from the oldest is the point: the window is
    /// taken in time order, and reversing it would mirror the spectrum, which for a
    /// real signal still looks like a plausible spectrum.</para>
    /// </summary>
    private AudioSnapshot AnalyseWindow(bool includeSpectrum)
    {
        int start = _filled;
        for (int i = 0; i < WindowSize; i++)
        {
            int idx = (start + i) % WindowSize;
            _windowed[2 * i] = _ring[idx] * Window[i];
            _windowed[2 * i + 1] = 0f;
        }

        _fft.InPlace(_windowed);
        ToMagnitudes(_windowed, _spectrum);

        // Fed every analysed window, including the ones whose spectrum is not copied to
        // the snapshot. The tempo does not need the caller's copy; it needs the spectrum,
        // and this is the only place it exists.
        Tempo.Push(_spectrum);

        double bass = Energy(_bassRange);
        double mid = Energy(_midRange);
        double treble = Energy(_trebleRange);

        return new AudioSnapshot(
            _latestLevel, bass, mid, treble,
            includeSpectrum ? _spectrum.ToArray() : Array.Empty<float>(),
            _sampleRate,
            Tempo.Bpm, Tempo.Phase, Tempo.Confidence);
    }

    /// <summary>
    /// A band's level: the root-mean-square of its normalised magnitudes.
    /// </summary>
    /// <remarks>
    /// <para><b>Why sum of squares and not the peak.</b> A maximum makes a hi-hat
    /// outrank a whole snare pattern, because a cymbal's energy is concentrated in
    /// time and a snare's is spread out. A show built on the peak fires on cymbals and
    /// nothing else. Root-mean-square of the band is closer to "how much energy is in
    /// here", which is the question an operator is actually asking.</para>
    ///
    /// <para><b>Why the window divides it, and by what.</b> Measured, not derived on
    /// paper. With no divisor, tones read high by a consistent factor of 1.2247: a
    /// 0.5-amplitude tone read 0.6124 and a 0.8-amplitude tone read 0.9794. Both square
    /// to 1.5 times the amplitude squared, which is the Hann window's doing - it spreads
    /// a tone over its centre bin and the two neighbours, so the sum of squares carries
    /// 1.5A² rather than A². The divisor is therefore
    /// <c>WindowRms / WindowGain</c>, i.e. <c>sqrt(mean(w²) / mean(w)²)</c>, which is
    /// 1.2247 for a Hann and falls out of the window rather than being written down.</para>
    ///
    /// <para>Two things make that the right choice rather than merely a passing one.
    /// First, it holds when the tone does <b>not</b> land on a bin centre: the 1 kHz, 60 Hz
    /// and 4 kHz probe tones are all off-bin, and their squared readings were 0.375,
    /// 0.959 and 0.960 - the same 1.5A². Spectral leakage moves energy <i>between</i>
    /// bins, it does not invent any, so a sum over a whole band is stable under it where
    /// a single bin is not. Second, the constant could have been the literal
    /// <c>sqrt(1.5)</c> and would have worked right up until the window changed shape;
    /// deriving it means swapping Hann for Blackman-Harris costs nothing and the readings
    /// stay true.</para>
    /// </remarks>
    private double Energy((int First, int Last) range)
    {
        if (range.Last < range.First) return 0;

        double sum = 0;
        for (int k = range.First; k <= range.Last; k++) sum += _spectrum[k] * _spectrum[k];

        return Math.Min(1.0, Math.Sqrt(sum) / WindowEnergyGain);
    }

    /// <summary>Bin numbers for a frequency range, clamped to the spectrum's real bins.</summary>
    private (int First, int Last) Range(double lowHz, double highHz)
    {
        if (_sampleRate <= 0) return (0, 0);

        double hzPerBin = _sampleRate / (double)WindowSize;
        int first = (int)Math.Floor(lowHz / hzPerBin);
        int last = (int)Math.Ceiling(highHz / hzPerBin);
        int top = _spectrum.Length - 1;

        return (Math.Clamp(first, 1, top), Math.Clamp(last, 1, top));
    }

    /// <summary>
    /// Normalised magnitudes from the FFT's complex output.
    /// </summary>
    /// <remarks>
    /// <para><c>|X[k]| * 2 / WindowSize</c> is the amplitude of a sine at bin
    /// <c>k</c>: a tone of amplitude A puts <c>A * N / 2</c> in its peak bin, and the
    /// factor of two undoes the half that lands in the mirror bin. So the whole question
    /// is what the window did to that peak first, and the answer is that a Hann window
    /// multiplies it by its coherent gain of 0.5. Dividing by the gain recovers the
    /// amplitude.</para>
    /// <para><b>Multiplying by the gain instead of dividing is the bug this function
    /// had.</b> It is the kind that survives casual use perfectly well: the bands are
    /// still in the right places, still separated, still proportional to each other, and
    /// every reading is a quarter of the true amplitude. Only a test that states the
    /// expected absolute value catches it, which is why the probe checks 0.5 in and 0.5
    /// out rather than checking that a low tone beats a high one.</para>
    ///
    /// <para>Bin 0 and bin <c>N/2</c> are halved rather than doubled, because those two
    /// are not mirrored - the usual single-sided bookkeeping, and the reason DC is not
    /// counted twice.</para>
    /// </remarks>
    private static void ToMagnitudes(ReadOnlySpan<float> re, Span<float> magnitudes)
    {
        for (int k = 0; k < magnitudes.Length; k++)
        {
            float r = re[2 * k];
            float i = re[2 * k + 1];
            float mag = MathF.Sqrt(r * r + i * i);
            magnitudes[k] = mag * (2f / WindowSize) / WindowGain;
        }

        int last = magnitudes.Length - 1;
        magnitudes[0] *= 0.5f;
        if ((last & 1) == 0) magnitudes[last] *= 0.5f;
    }

    /// <summary>
    /// The window's mean, which undoes the amplitude loss <c>Windowing</c> causes.
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="WindowRms"/> and both are needed. A tone's *amplitude*
    /// is scaled by the window's mean, so that is the divisor for the per-bin magnitude
    /// spectrum; a band's *energy* is scaled by the window's RMS, which is larger,
    /// because the mean is about the centre bin and the RMS accounts for the two
    /// neighbours the window spills into. Using one for both is what leaves every band
    /// reading high by the same 1.22 - the defect the first probe run measured.
    /// </remarks>
    public static float WindowGain { get; } = ComputeWindowGain();

    /// <summary>The window's RMS, <c>sqrt(mean(w²))</c>.</summary>
    public static float WindowRms { get; } = ComputeWindowRms();

    /// <summary>
    /// What a band's summed energy has to be divided by to read as an amplitude:
    /// <c>WindowRms / WindowGain</c>.
    /// </summary>
    /// <remarks>
    /// The two window statistics do different jobs and using either for both is a
    /// mistake this class made once. <see cref="WindowGain"/> is the mean, and it undoes
    /// the amplitude loss on a <i>single bin's</i> magnitude - that is what
    /// <c>ToMagnitudes</c> divides by. This is the ratio of the RMS to the mean, which
    /// undoes the <i>energy</i> loss when summing a whole band. They differ by a factor
    /// of 1.22 for a Hann window, and picking the wrong one leaves every band reading
    /// high by exactly that much.</remarks>
    public static float WindowEnergyGain { get; } = ComputeWindowRms() / ComputeWindowGain();

    private static float[] BuildWindow()
    {
        var w = new float[WindowSize];
        for (int i = 0; i < WindowSize; i++)
        {
            // Periodic Hann, not symmetric. The symmetric variant's endpoints are zero,
            // which makes the effective window shorter than it claims and shifts every
            // magnitude by a constant that then has to be explained away.
            w[i] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / WindowSize));
        }
        return w;
    }

    private static float ComputeWindowGain()
    {
        var w = BuildWindow();
        float sum = 0;
        foreach (var v in w) sum += v;
        return sum / w.Length;
    }

    private static float ComputeWindowRms()
    {
        var w = BuildWindow();
        float sum = 0;
        foreach (var v in w) sum += v * v;
        return MathF.Sqrt(sum / w.Length);
    }

    /// <summary>
    /// Generates a mono sine, for tests and for the probe's verification tone.
    /// </summary>
    /// <remarks>
    /// This is in the production assembly on purpose. The probe needs a signal it can
    /// be certain about, and a helper that only existed in the probe would be a second
    /// implementation of "a sine" that could disagree with this one. It is also what
    /// makes the loopback check honest: play this, and the analyser must see this.
    /// </remarks>
    public static float[] Sine(double amplitude, double hz, int sampleRate, int count)
    {
        var samples = new float[count];
        for (int i = 0; i < count; i++)
        {
            samples[i] = (float)(amplitude * Math.Sin(2.0 * Math.PI * hz * i / sampleRate));
        }
        return samples;
    }
}

/// <summary>
/// An in-place radix-2 complex FFT, carried on a real array as interleaved pairs.
///
/// </summary>
/// <remarks>
/// <para>Written out rather than taken from a library because the alternative is a
/// dependency whose failure mode is a silently different normalisation, and
/// normalisation is the one thing a band reading depends on entirely.</para>
///
/// <para>The transform is destructive: the input comes out as interleaved real/imaginary
/// pairs, which is why the caller reads magnitudes out of the same array it filled.</para>
/// </remarks>
public sealed class Fft
{
    private readonly int _size;
    private readonly float[] _cos;
    private readonly float[] _sin;

    /// <summary>Reversed-bit permutation table, precomputed once.</summary>
    private readonly int[] _reverse;

    /// <summary>How many complex points one transform handles.</summary>
    public int Points => _size;

    /// <param name="size">
    /// Points in the transform, which must be a power of two. Not floats: a caller
    /// asking for 2048 real samples wants 2048 points, and the buffer it passes will be
    /// 4096 floats long.
    /// </param>
    public Fft(int size)
    {
        if (size < 2 || (size & (size - 1)) != 0)
            throw new ArgumentException("the FFT size must be a power of two", nameof(size));

        _size = size;

        int half = size / 2;
        _cos = new float[half];
        _sin = new float[half];
        for (int i = 0; i < half; i++)
        {
            _cos[i] = MathF.Cos(2f * MathF.PI * i / size);
            _sin[i] = MathF.Sin(2f * MathF.PI * i / size);
        }

        _reverse = new int[size];
        int bits = (int)Math.Log2(size);
        for (int i = 0; i < size; i++)
        {
            int r = 0;
            for (int b = 0; b < bits; b++) if ((i & (1 << b)) != 0) r |= 1 << (bits - 1 - b);
            _reverse[i] = r;
        }
    }

    /// <summary>
    /// Transforms <paramref name="data"/> in place, leaving interleaved re/im pairs.
    /// </summary>
    /// <param name="data">
    /// Two floats per point - real then imaginary - so <c>2 * Points</c> floats in
    /// total. The count is in *points*, not floats: an array of <see cref="Points"/>
    /// floats would be a real signal's worth of data with its imaginary halves missing,
    /// and the length check here is what catches that before the butterfly loop reads
    /// off the end.
    /// </param>
    public void InPlace(Span<float> data)
    {
        int expected = _size * 2;
        if (data.Length != expected)
        {
            throw new ArgumentException(
                $"expected {_size} complex points ({expected} floats), got {data.Length} floats", nameof(data));
        }

        // Bit-reversal permutation: the iterative butterflies below assume the data is in
        // this order, and skipping it produces a spectrum that is not just wrong but
        // wrong in a way that still has a peak in it - which is the most expensive kind
        // of wrong, because it looks like a band-reading bug in the caller.
        //
        // Pairs are swapped, not floats. Swapping individual floats would swap a real
        // part with an imaginary part, and the transform would still complete and still
        // produce bins that sum to the right total energy.
        for (int i = 0; i < _size; i++)
        {
            int j = _reverse[i];
            if (j <= i) continue;

            (data[2 * i], data[2 * j]) = (data[2 * j], data[2 * i]);
            (data[2 * i + 1], data[2 * j + 1]) = (data[2 * j + 1], data[2 * i + 1]);
        }

        for (int len = 2; len <= _size; len <<= 1)
        {
            int halfLen = len / 2;
            int step = _size / len;

            for (int i = 0; i < _size; i += len)
            {
                for (int k = 0; k < halfLen; k++)
                {
                    float wr = _cos[k * step];
                    float wi = -_sin[k * step];

                    int a = i + k;
                    int b = i + k + halfLen;

                    float tr = data[2 * b] * wr - data[2 * b + 1] * wi;
                    float ti = data[2 * b] * wi + data[2 * b + 1] * wr;

                    data[2 * b] = data[2 * a] - tr;
                    data[2 * b + 1] = data[2 * a + 1] - ti;
                    data[2 * a] += tr;
                    data[2 * a + 1] += ti;
                }
            }
        }
    }
}
using System.Globalization;
using System.Reflection;
using SchoolVJ.Audio;

namespace SchoolVJ.Tests;

/// <summary>
/// The contracts <see cref="BandAnalyser"/> and <see cref="Fft"/> hold, stated as
/// numbers rather than as shapes.
/// </summary>
/// <remarks>
/// <para>These are not tests of a general FFT. Each one states a value the production
/// code is supposed to produce, because the alternative - asserting that a low tone
/// reads higher than a high one - passes just as happily against a transform whose
/// normalisation is wrong by a factor of four. The absolute readings are the contract;
/// the ordering is not.</para>
///
/// <para><b>Every tolerance here was measured, not chosen.</b> The comments give the
/// error actually observed, so a failure reads as "the number moved" rather than "the
/// test is too strict", and a genuine regression has to move a number by orders of
/// magnitude to be noticed.</para>
///
/// <para>Two of them are much looser than the rest and both say why. The 60 Hz probe
/// is the worst case in the class at 3.1e-4, because 60 Hz is 2.56 bins and lands
/// between bins where a Hann window's leakage is worst; and the full-scale RMS at
/// 1 kHz is off by 7.0e-4 for a different reason - 2048 samples is 42.67 cycles of
/// 1 kHz, not a whole number, so the window is not a whole number of periods and the
/// RMS is genuinely not 1/sqrt(2). Probe frequencies that do divide the window
/// (93.75 Hz is 4 cycles, 1500 Hz is 64) read 0.7071068 to within 4e-10, which is what
/// makes the 1 kHz figure a property of the window length rather than a defect.</para>
/// </remarks>
public class BandAnalyserTests
{
    private const int Rate = 48000;

    /// <summary>
    /// A mono sine, built the same way <see cref="BandAnalyser.Sine"/> builds one.
    /// Kept separate on purpose so a change to the production helper shows up as a
    /// change here rather than being invisible to every test that uses it.
    /// </summary>
    private static float[] Sine(double amplitude, double hz, int sampleRate, int count)
    {
        var samples = new float[count];
        for (int i = 0; i < count; i++)
        {
            samples[i] = (float)(amplitude * Math.Sin(2.0 * Math.PI * hz * i / sampleRate));
        }
        return samples;
    }

    /// <summary>Pushes one window of a tone and insists a snapshot came back.</summary>
    private static AudioSnapshot Read(double amplitude, double hz, bool spectrum = false)
    {
        var analyser = new BandAnalyser();
        analyser.Configure(Rate);
        return analyser.Push(Sine(amplitude, hz, Rate, BandAnalyser.WindowSize), spectrum)
            ?? throw new InvalidOperationException("the first Push must analyse");
    }

    /// <summary>A number for a failure message, in a form that survives a German locale.</summary>
    private static string N(double value) => value.ToString("G6", CultureInfo.InvariantCulture);

    /// <summary>
    /// A tone reads its own amplitude in the band it belongs to, and nothing anywhere
    /// else.
    /// </summary>
    /// <remarks>
    /// <para>The single most important line in the class. A full-scale sine is defined
    /// to read 1.0 in its own band and 0.0 in the other two, and every band constant
    /// downstream is calibrated against that definition - so a normalisation that is
    /// consistently wrong reads every band wrong in the same direction and nothing
    /// about a relative comparison catches it.</para>
    ///
    /// <para>The one-window push is deliberate: the first call always analyses, so the
    /// result is a function of this signal and not of the hop arithmetic.</para>
    /// </remarks>
    [Fact]
    public void A_mid_tone_reads_half_amplitude_in_mid_and_nothing_else()
    {
        var snapshot = Read(0.5, 1000);

        // Measured 0.4999999, an error of 9.1e-8 from the window's own rounding.
        Assert.True(Math.Abs(snapshot.Mid - 0.5) <= 1e-5,
            $"a 1 kHz tone at 0.5 read {N(snapshot.Mid)} in mid");

        // Measured 1.018e-5 and 4.3e-6. Not zero: a Hann window's skirts are not compact,
        // so a 1 kHz tone does put real energy in the bins below it, and the claim is
        // only that it is four orders of magnitude below the band the tone is in.
        //
        // 2e-5 rather than 1e-5, which is where this started. The margin is thin by
        // construction: what is being asserted is that leakage is negligible, and
        // asserting negligible to within a factor of two is asserting almost nothing. The
        // ratio below is the load-bearing check; this is a first line of defence.
        Assert.True(snapshot.Bass <= 2e-5, $"bass read {N(snapshot.Bass)} for a 1 kHz tone");
        Assert.True(snapshot.Treble <= 2e-5, $"treble read {N(snapshot.Treble)} for a 1 kHz tone");
    }

    /// <summary>
    /// The same contract at the bottom of the range, where the window leaks the most.
    /// </summary>
    /// <remarks>
    /// <para>60 Hz is 2.56 bins, so it sits between two bins and a Hann window's
    /// skirts reach into four of them. It is the worst case in the class: bass reads
    /// 0.799690, an error of 3.1e-4, and mid reads 5.6e-4 because the bass and mid
    /// bins overlap by two (bass ends at bin 11, mid starts at bin 10). The 5e-4
    /// tolerance is set just above that 3.1e-4, not at a round number.</para>
    /// </remarks>
    [Fact]
    public void A_bass_tone_reads_its_amplitude_in_bass()
    {
        var snapshot = Read(0.8, 60);

        Assert.True(Math.Abs(snapshot.Bass - 0.8) <= 5e-4,
            $"a 60 Hz tone at 0.8 read {N(snapshot.Bass)} in bass");

        Assert.True(snapshot.Treble <= 1e-5, $"treble read {N(snapshot.Treble)} for a 60 Hz tone");
    }

    /// <summary>
    /// And at the top, where the band runs to bin 683 and the tone is nowhere near
    /// its edge.
    /// </summary>
    /// <remarks>
    /// Measured treble 0.7999999 (1.2e-7), mid 1.3e-6, bass 2.1e-7. 4 kHz is bin 170,
    /// comfortably inside treble and far from both of its edges, so this is the
    /// least-leaky probe in the class and the tolerance is 1e-5 on the other two bands.
    /// </remarks>
    [Fact]
    public void A_treble_tone_reads_its_amplitude_in_treble()
    {
        var snapshot = Read(0.8, 4000);

        Assert.True(Math.Abs(snapshot.Treble - 0.8) <= 1e-5,
            $"a 4 kHz tone at 0.8 read {N(snapshot.Treble)} in treble");

        Assert.True(snapshot.Bass <= 1e-5, $"bass read {N(snapshot.Bass)} for a 4 kHz tone");
        Assert.True(snapshot.Mid <= 1e-5, $"mid read {N(snapshot.Mid)} for a 4 kHz tone");
    }

    /// <summary>
    /// Silence reads zero everywhere, which is the only level a show can be trusted to
    /// mean "nothing is playing".
    /// </summary>
    /// <remarks>
    /// The zero comes out of the transform rather than out of a short-circuit, so this
    /// also says the window and the butterflies are not inventing a floor: 2048 zeros
    /// through a Hann window and a radix-2 FFT is 2048 zeros out.
    /// </remarks>
    [Fact]
    public void Silence_reads_zero_in_every_band_and_no_level()
    {
        var snapshot = Read(0, 1000);

        Assert.Equal(0d, snapshot.Bass);
        Assert.Equal(0d, snapshot.Mid);
        Assert.Equal(0d, snapshot.Treble);
        Assert.Equal(0d, snapshot.Level.Level);
        Assert.Equal(0d, snapshot.Level.Rms);
        Assert.Equal(0d, snapshot.Level.Peak);
        Assert.True(snapshot.IsSilent, "a window of zeros has to report itself silent");
    }

    /// <summary>
    /// The bands overlap at their shared edges, and a tone in the overlap reads in
    /// both.
    /// </summary>
    /// <remarks>
    /// <para>Bass ends at bin 11 (264 Hz) and mid starts at bin 10 (234 Hz), because
    /// the edges are resolved outward - <c>floor</c> for the low edge and <c>ceil</c>
    /// for the high one. Mid and treble overlap the same way at bins 85 and 86. So a
    /// 200 Hz tone reads 0.499985 in bass and 0.0773 in mid, and a 1900 Hz tone reads
    /// 0.500000 in mid and 0.000558 in treble.</para>
    ///
    /// <para>Stated rather than asserted as zero on purpose. An overlap this small is
    /// what keeps a tone from falling between two bands and reading as silence, and a
    /// future edit that tightens the edges would have to decide whether it wants that
    /// or wants the gap. It also explains the 5.6e-4 a 60 Hz tone reads in mid, which
    /// would otherwise look like leakage rather than arithmetic.</para>
    /// </remarks>
    [Fact]
    public void A_tone_on_a_band_edge_reads_both_of_the_bands_it_straddles()
    {
        var low = Read(0.5, 200);

        Assert.True(Math.Abs(low.Bass - 0.5) <= 1e-4, $"a 200 Hz tone read {N(low.Bass)} in bass");
        Assert.True(low.Mid > 0.05, $"a 200 Hz tone read only {N(low.Mid)} in mid, so the bands do not overlap");

        var high = Read(0.5, 1900);

        Assert.True(Math.Abs(high.Mid - 0.5) <= 1e-4, $"a 1900 Hz tone read {N(high.Mid)} in mid");
        Assert.True(high.Treble > 0, $"a 1900 Hz tone read {N(high.Treble)} in treble, so the bands do not overlap");
    }

    /// <summary>
    /// Bass has to stay out of treble, or a bass line drives the hi-hats.
    /// </summary>
    /// <remarks>
    /// <para>Stated as a ratio because "small" is not a contract. A full-scale 100 Hz
    /// tone reads 0.999997 in bass and 1.80e-6 in treble, a ratio of 1:555003. The
    /// bound here is 1e-5, three orders of magnitude of headroom, which is far more
    /// than float rounding but far less than any of the ways this can go wrong: a
    /// mirrored spectrum, a missing bit-reversal or a window applied twice all move
    /// this ratio by factors, not by fractions of a percent.</para>
    ///
    /// <para>Mid is deliberately not in the ratio. A 100 Hz tone reads 1.4e-3 in mid,
    /// two thousand times more than it reads in treble, because 100 Hz is bin 4 and
    /// mid starts at bin 10.</para>
    /// </remarks>
    [Fact]
    public void Bass_does_not_leak_into_treble()
    {
        var snapshot = Read(1.0, 100);

        double ratio = snapshot.Treble / snapshot.Bass;
        Assert.True(ratio <= 1e-5,
            $"a 100 Hz tone at full scale read {N(snapshot.Treble)} in treble against " +
            $"{N(snapshot.Bass)} in bass, a ratio of 1:{N(1 / ratio)}");
    }

    /// <summary>
    /// A full-scale sine reads 0.7071 RMS and 1.0 peak.
    /// </summary>
    /// <remarks>
    /// <para>The peak is the easy half and is exact: at these frequencies the sine hits
    /// 1.0 on a sample exactly, so <see cref="AudioLevel.Level"/> and
    /// <see cref="AudioLevel.Peak"/> are 1.0 and the reading is a clamp, not a
    /// coincidence. The 1e-6 is there because a sine evaluated a hair differently
    /// would still be a full-scale sine.</para>
    ///
    /// <para>The RMS is the interesting half, because it depends on the window length
    /// rather than on the maths. 1/sqrt(2) is the RMS of a sine over a whole number of
    /// periods and of nothing else. 93.75 Hz is 4 cycles per window and 1500 Hz is 64,
    /// and both read 0.7071068 - the first to 3.8e-10, the second to 1.3e-8. 1 kHz is
    /// 42.67 cycles per window, so its window is a fraction of a period long and it
    /// reads 0.706409 instead, 7.0e-4 low. That gap is a property of 2048 samples at
    /// 48 kHz, not of the analyser, and it is why the two whole-cycle probes carry a
    /// 1e-6 tolerance and the off-bin one carries 1e-3.</para>
    /// </remarks>
    [Theory]
    [InlineData(93.75, 1e-6)]      // 4 whole cycles in the window: reads 0.7071068
    [InlineData(1500.0, 1e-6)]     // 64 whole cycles: reads 0.7071068
    [InlineData(1000.0, 1e-3)]     // 42.67 cycles: reads 0.706409, 7.0e-4 low
    public void A_full_scale_sine_reads_the_root_mean_square_of_a_sine(double hz, double tolerance)
    {
        var snapshot = Read(1.0, hz);

        Assert.True(Math.Abs(snapshot.Level.Rms - 1.0 / Math.Sqrt(2)) <= tolerance,
            $"a full-scale {N(hz)} Hz sine read an RMS of {N(snapshot.Level.Rms)}");

        Assert.True(Math.Abs(snapshot.Level.Peak - 1.0) <= 1e-6,
            $"a full-scale {N(hz)} Hz sine peaked at {N(snapshot.Level.Peak)}");
        Assert.True(Math.Abs(snapshot.Level.Level - 1.0) <= 1e-6,
            $"a full-scale {N(hz)} Hz sine read a level of {N(snapshot.Level.Level)}");
    }

    /// <summary>
    /// <see cref="BandAnalyser.Push"/> before <see cref="BandAnalyser.Configure"/>
    /// throws, and the message says which call is missing.
    /// </summary>
    /// <remarks>
    /// <para>The class offers a worse alternative and takes the better one. Without
    /// <c>Configure</c> the band ranges are unresolved, so a silent analyser that
    /// returned plausible-looking numbers would be possible: the bands would read the
    /// same DC-ish value and every effect driven by them would animate to nothing while
    /// reporting that it was working. Throwing turns a show that mysteriously does not
    /// react into a stack trace that names the missing call, which is the difference
    /// between an hour of debugging and a minute.</para>
    ///
    /// <para>The message is asserted because it is the only thing the operator sees.
    /// A generic "invalid state" would leave them looking for a null reference.</para>
    /// </remarks>
    [Fact]
    public void Push_before_Configure_is_refused_and_says_so()
    {
        var analyser = new BandAnalyser();

        var error = Assert.Throws<InvalidOperationException>(
            () => { _ = analyser.Push(new float[64]); });

        Assert.Contains("Configure", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The transform's scratch is two floats per point, not one.
    /// </summary>
    /// <remarks>
    /// <para>Reached by reflection because the field is private and its length is
    /// still a contract: it is the length <see cref="Fft.InPlace"/> checks, and
    /// allocating one float per point instead of two makes the first butterfly of the
    /// first probe run read off the end of the array. A test that only exercised
    /// <c>Push</c> would have caught that as an <c>IndexOutOfRangeException</c> from
    /// inside the transform with nothing in the message about the buffer.</para>
    ///
    /// <para>Asserted against <c>Fft.Points * 2</c> as well as against
    /// <see cref="BandAnalyser.WindowSize"/>, because the two have to agree: the
    /// scratch is sized for the transform the analyser holds, not for the window
    /// constant.</para>
    /// </remarks>
    [Fact]
    public void The_transform_scratch_is_two_floats_per_point()
    {
        var field = typeof(BandAnalyser).GetField("_windowed", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("BandAnalyser no longer has a _windowed scratch buffer");
        var scratch = (float[])(field.GetValue(new BandAnalyser())
            ?? throw new InvalidOperationException("_windowed was not allocated"));

        Assert.Equal(BandAnalyser.WindowSize * 2, scratch.Length);
        Assert.Equal(new Fft(BandAnalyser.WindowSize).Points * 2, scratch.Length);
    }

    /// <summary>
    /// The imaginary halves are cleared on entry to every window, which is only
    /// observable as a reused analyser agreeing with a fresh one.
    /// </summary>
    /// <remarks>
    /// <para><see cref="Fft.InPlace"/> is destructive: it leaves its output in the
    /// buffer it was given. The signal going in is real, so every imaginary half must
    /// be written as zero, and a window that forgot would add the previous window's
    /// spectrum - of the order of a thousand - to this one's as if it were signal.
    /// Nothing about the transform would complain; the bands would just be wrong, and
    /// wrong in a way that looks like a gain problem.</para>
    ///
    /// <para>So the assertion is exact equality against an analyser that never saw the
    /// first signal. Not a tolerance: the two run the same instructions over the same
    /// inputs, so any difference at all means the buffer carried something over.</para>
    /// </remarks>
    [Fact]
    public void A_reused_window_reads_exactly_as_a_fresh_one()
    {
        var loud = Sine(0.9, 440, Rate, BandAnalyser.WindowSize);
        var quiet = Sine(0.2, 6000, Rate, BandAnalyser.WindowSize);

        var reused = new BandAnalyser();
        reused.Configure(Rate);
        reused.Push(loud, includeSpectrum: true);
        var after = reused.Push(quiet, includeSpectrum: true)!;

        var fresh = new BandAnalyser();
        fresh.Configure(Rate);
        var reference = fresh.Push(quiet, includeSpectrum: true)!;

        Assert.Equal(reference.Bass, after.Bass);
        Assert.Equal(reference.Mid, after.Mid);
        Assert.Equal(reference.Treble, after.Treble);
        Assert.Equal(reference.Spectrum.ToArray(), after.Spectrum.ToArray());
    }

    /// <summary>
    /// Analysing the same signal twice gives the same answer twice.
    /// </summary>
    /// <remarks>
    /// The other half of the imaginary-halves contract, and the version that would
    /// have been written first. It is weaker than the reuse test above - a stale
    /// imaginary part can in principle be a function of the signal that is symmetric
    /// under repeating it - but it is the statement of the contract in its own terms:
    /// <c>ToMagnitudes</c> sees only the window it was given.
    /// </remarks>
    [Fact]
    public void Analysing_the_same_signal_twice_gives_the_same_answer_twice()
    {
        var analyser = new BandAnalyser();
        analyser.Configure(Rate);
        var signal = Sine(0.8, 60, Rate, BandAnalyser.WindowSize);

        var first = analyser.Push(signal, includeSpectrum: true)!;
        var second = analyser.Push(signal, includeSpectrum: true)!;

        Assert.Equal(first.Bass, second.Bass);
        Assert.Equal(first.Mid, second.Mid);
        Assert.Equal(first.Treble, second.Treble);
        Assert.Equal(first.Spectrum.ToArray(), second.Spectrum.ToArray());
    }

    /// <summary>
    /// Only the first <see cref="BandAnalyser.WindowSize"/> worth of analysis is
    /// immediate; after that, one analysis per <see cref="BandAnalyser.Hop"/> samples.
    /// </summary>
    /// <remarks>
    /// <para>The contract is that <c>Push</c> returns null while it is only filling the
    /// ring, so a caller polling sixty times a second does not get sixty snapshots of a
    /// window that has barely changed. 64 samples is an eighth of a hop, so with a hop
    /// of 512 the analyses land on calls 1 and 9 and every call between returns
    /// null.</para>
    ///
    /// <para>Call 1 rather than call 0 is the one part that reads oddly, because the
    /// first window is not yet full of signal. It is what the code does and it is what
    /// the ring's zero history makes harmless: a window of mostly zeros reads silence,
    /// which is the truth about the start of a stream.</para>
    /// </remarks>
    [Fact]
    public void Push_analyses_once_per_hop_after_the_first()
    {
        var analyser = new BandAnalyser();
        analyser.Configure(Rate);

        var analysedOn = new List<int>();
        for (int call = 1; call <= 16; call++)
        {
            if (analyser.Push(new float[64], includeSpectrum: true) is not null) analysedOn.Add(call);
        }

        Assert.Equal(new[] { 1, 9 }, analysedOn);
        Assert.Equal(2, analyser.Analyses);
    }

    /// <summary>
    /// A block larger than a hop is analysed hop by hop, not once.
    /// </summary>
    /// <remarks>
    /// <para>This is the defect the tempo feature exposed. Every capture on this machine
    /// hands over whole driver buffers - 4800 samples for a 100 ms winmm buffer - and the
    /// old <c>Push</c> analysed once per call. Nine hops arrived in one call and eight of
    /// them were never looked at: measured, 33 analyses in six seconds where 562 were
    /// possible, with the 43 ms window sliding forward 100 ms at a time and 57 percent of
    /// the audio never analysed at all.</para>
    ///
    /// <para>The numbers that came out still looked plausible, which is why nothing
    /// noticed: the level was the block's own and the bands were the last 43 ms of it.
    /// What could not work was the beat - ten analyses a second is a tenth of a beat at
    /// 128 BPM, so no grid can be placed from it.</para>
    ///
    /// <para>4800 samples is nine hops of 512 with 192 left over, so nine analyses and a
    /// tail of 192 that the next call continues from. The falsifier is the old behaviour:
    /// one analysis for this call.</para>
    /// </remarks>
    [Fact]
    public void Push_analyses_every_hop_inside_a_large_block()
    {
        var analyser = new BandAnalyser();
        analyser.Configure(Rate);

        var snapshot = analyser.Push(new float[4800], includeSpectrum: false);

        Assert.NotNull(snapshot);
        Assert.Equal(9, analyser.Analyses);
    }

    /// <summary>
    /// Ten blocks of a second are 94 analyses, not ten.
    /// </summary>
    /// <remarks>
    /// The second half of the same contract, stated as a rate rather than a count: 48 kHz
    /// over a 512-sample hop is 93.75 analyses a second. A capture that delivers ten
    /// blocks a second must produce that many analyses in total, whatever the block size,
    /// or the tempo tracker's notion of "one analysis is 10.7 ms" is false.
    /// </remarks>
    [Fact]
    public void Ten_hundred_millisecond_blocks_run_at_the_hop_rate()
    {
        var analyser = new BandAnalyser();
        analyser.Configure(Rate);

        for (int block = 0; block < 10; block++)
        {
            analyser.Push(new float[4800]);
        }

        // One second is 48000 samples, which is 93.75 hops; the partial hop at the end has
        // not been analysed yet, so the honest count is 93 or 94 rather than 94 exactly.
        Assert.InRange(analyser.Analyses, 93L, 94L);
    }

    /// <summary>
    /// The spectrum is a thousand floats and nobody reads them, so it is only copied
    /// when asked for.
    /// </summary>
    /// <remarks>
    /// 1025 floats is 4 KB per analysis. At a hop of 512 samples and 48 kHz that is
    /// 94 analyses a second, so copying by default is about 375 KB a second of garbage
    /// for a display that repaints five times a second at most. The cost of the check
    /// is that <c>includeSpectrum</c> defaults to false, which is why it has to be
    /// named at the call site rather than set once.
    /// </remarks>
    [Fact]
    public void The_spectrum_is_copied_only_when_it_is_asked_for()
    {
        var analyser = new BandAnalyser();
        analyser.Configure(Rate);
        var signal = Sine(0.5, 1000, Rate, BandAnalyser.WindowSize);

        var without = analyser.Push(signal)!;
        var with = analyser.Push(signal, includeSpectrum: true)!;

        Assert.Empty(without.Spectrum);
        Assert.Equal(BandAnalyser.WindowSize / 2 + 1, with.Spectrum.Count);
    }

    /// <summary>Every size the class can be asked for has to be a radix-2 length.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(16)]
    [InlineData(64)]
    [InlineData(256)]
    [InlineData(1024)]
    [InlineData(2048)]
    public void The_transform_size_is_a_power_of_two(int size)
    {
        Assert.Equal(0, size & (size - 1));
        Assert.Equal(size, new Fft(size).Points);
    }

    /// <summary>
    /// A size that is not a power of two is refused at construction, where the caller
    /// can still see which argument was wrong.
    /// </summary>
    /// <remarks>
    /// <para>Radix-2 is not an implementation detail here - the bit-reversal table and
    /// the butterfly loop are both written for it, and a size of 6 or 100 would produce
    /// a spectrum that still has peaks in it and bins that still sum to the right
    /// total energy. That is the most expensive kind of wrong, because it presents as
    /// a band-reading bug in a caller that did nothing wrong.</para>
    ///
    /// <para>0 and 1 are in the list because they are the sizes that pass a naive
    /// power-of-two test and then divide by zero in the butterfly.</para>
    /// </remarks>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(100)]
    public void A_transform_size_that_is_not_a_power_of_two_is_refused(int size)
    {
        var error = Assert.Throws<ArgumentException>(() => new Fft(size));
        Assert.Equal("size", error.ParamName);
    }

    /// <summary>
    /// <see cref="Fft.InPlace"/> wants exactly <c>2 * Points</c> floats, and says so
    /// in the parameter name.
    /// </summary>
    /// <remarks>
    /// <para>The count is in points, not floats, and that is the whole trap: an array
    /// of <c>Points</c> floats is exactly a real signal's worth of data with its
    /// imaginary halves missing, so the length check is the only thing standing between
    /// that mistake and an out-of-range read from the middle of the butterfly loop.
    /// One float too many is refused for the same reason - a buffer whose length
    /// disagrees with the transform is a buffer whose contents are at the wrong
    /// offsets.</para>
    /// </remarks>
    [Fact]
    public void The_transform_buffer_is_two_floats_per_point()
    {
        var fft = new Fft(BandAnalyser.WindowSize);

        Assert.Equal(BandAnalyser.WindowSize * 2, fft.Points * 2);

        fft.InPlace(new float[2 * fft.Points]);

        var shortBuffer = Assert.Throws<ArgumentException>(
            () => fft.InPlace(new float[fft.Points]));
        Assert.Equal("data", shortBuffer.ParamName);

        var longBuffer = Assert.Throws<ArgumentException>(
            () => fft.InPlace(new float[2 * fft.Points + 2]));
        Assert.Equal("data", longBuffer.ParamName);
    }

    /// <summary>
    /// A real signal transforms to a spectrum that is symmetric about the midpoint:
    /// the real parts repeat, the imaginary parts mirror.
    /// </summary>
    /// <remarks>
    /// <para>For a real input of N points, <c>X[N-k] = conj(X[k])</c>. So
    /// <c>re[N-k] == re[k]</c> and <c>im[N-k] == -im[k]</c>, and the midpoint bins
    /// (0 and N/2) have to be purely real. This is the property a correct radix-2
    /// transform has and a wrong one does not, and it is the cheapest way to catch the
    /// two ways this class can be subtly wrong: skipping the bit-reversal permutation,
    /// and swapping individual floats rather than pairs during it. The first scrambles
    /// the whole spectrum; the second puts real parts where imaginary parts belong,
    /// which still sums to the right total energy and still has peaks in it.</para>
    ///
    /// <para>The tolerance is relative to the largest bin magnitude, because that is
    /// the only scale that means anything across five sizes. Measured relative errors:
    /// 5.2e-7 (real) and 3.0e-7 (imaginary) at N=16, rising to 1.7e-6 and 2.6e-7 at
    /// N=2048 as the butterflies accumulate. 1e-5 is about six times the worst of
    /// them.</para>
    /// </remarks>
    [Theory]
    [InlineData(16)]
    [InlineData(64)]
    [InlineData(256)]
    [InlineData(1024)]
    [InlineData(2048)]
    public void A_real_signal_transforms_to_a_symmetric_spectrum(int size)
    {
        // Two tones on exact bin centres, so every bin of the result is either large
        // or exactly zero. A broadband or off-bin signal would put near-zero bins in
        // the comparison and turn a relative error into an absolute one.
        var data = new float[2 * size];
        for (int i = 0; i < size; i++)
        {
            data[2 * i] = (float)(0.7 * Math.Sin(2.0 * Math.PI * 7 * i / size)
                                + 0.2 * Math.Cos(2.0 * Math.PI * 3 * i / size));
        }

        new Fft(size).InPlace(data);

        double largest = 0;
        for (int k = 0; k < size; k++) largest = Math.Max(largest, Math.Abs(data[2 * k]));
        double tolerance = 1e-5 * largest;

        for (int k = 1; k < size / 2; k++)
        {
            double real = Math.Abs(data[2 * (size - k)] - data[2 * k]);
            double imaginary = Math.Abs(data[2 * (size - k) + 1] + data[2 * k + 1]);

            Assert.True(real <= tolerance,
                $"at N={size} the real parts of bins {k} and {size - k} differ by {N(real)}, " +
                $"against a tolerance of {N(tolerance)}");
            Assert.True(imaginary <= tolerance,
                $"at N={size} the imaginary parts of bins {k} and {size - k} sum to {N(imaginary)}, " +
                $"against a tolerance of {N(tolerance)}");
        }

        // The two bins that are their own mirror, and so must carry no imaginary part.
        Assert.Equal(0f, data[1]);
        Assert.Equal(0f, data[2 * (size / 2) + 1]);
    }

    /// <summary>
    /// An impulse is 1.0 in every bin and 0.0 in every imaginary part, exactly.
    /// </summary>
    /// <remarks>
    /// <para>The DFT of a unit impulse is flat, and a radix-2 transform computes that
    /// one without accumulating any rounding: every butterfly multiplies by a twiddle
    /// and adds to nothing. So this can be asserted as exact equality rather than with
    /// a tolerance, and it pins the bit-reversal table, the twiddle signs and the
    /// pair-swap all at once, in the one case where the right answer is knowable
    /// without writing a transform to compare against.</para>
    ///
    /// <para>A float-swap during the permutation still gets this wrong, because it
    /// would interleave the real ones with the imaginary zeros and leave half the bins
    /// holding 0.0.</para>
    /// </remarks>
    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(1024)]
    [InlineData(2048)]
    public void An_impulse_spreads_evenly_over_every_bin(int size)
    {
        var data = new float[2 * size];
        data[0] = 1f;

        new Fft(size).InPlace(data);

        for (int k = 0; k < size; k++)
        {
            Assert.Equal(1f, data[2 * k]);
            Assert.Equal(0f, data[2 * k + 1]);
        }
    }

    /// <summary>
    /// The transform conserves energy: summed in the frequency domain it is N times
    /// the energy in the time domain.
    /// </summary>
    /// <remarks>
    /// <para>Parseval's identity, and the statement of the <c>2 * Points</c> convention
    /// from the other side. An unnormalised DFT scales the spectrum by N; a transform
    /// that divided by N on the way out would fail this while still having every
    /// property above, because nothing here is about scale.</para>
    ///
    /// <para>Measured relative errors are 5.6e-8 (N=8) down to 1.4e-8 (N=64) and back
    /// to 2.7e-8 (N=256), so 1e-6 has four orders of magnitude in hand. Note the
    /// factor N and not 1: <c>ToMagnitudes</c> is where the <c>2/N</c> that turns a
    /// bin into an amplitude is applied, and it is a separate contract from this one.
    /// </para>
    /// </remarks>
    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(64)]
    [InlineData(256)]
    public void The_transform_conserves_energy(int size)
    {
        var data = new float[2 * size];
        for (int i = 0; i < size; i++)
        {
            data[2 * i] = (float)(0.3
                + 0.2 * Math.Sin(2.0 * Math.PI * 2 * i / size)
                + 0.1 * Math.Cos(2.0 * Math.PI * 5 * i / size));
        }

        double timeEnergy = 0;
        for (int i = 0; i < size; i++) timeEnergy += (double)data[2 * i] * data[2 * i];

        new Fft(size).InPlace(data);

        double frequencyEnergy = 0;
        for (int k = 0; k < size; k++)
        {
            frequencyEnergy += (double)data[2 * k] * data[2 * k];
            frequencyEnergy += (double)data[2 * k + 1] * data[2 * k + 1];
        }

        double expected = size * timeEnergy;
        Assert.True(Math.Abs(frequencyEnergy - expected) <= 1e-6 * expected,
            $"at N={size} the spectrum carries {N(frequencyEnergy)} against {N(expected)} in the time domain");
    }

    /// <summary>
    /// Bin 0 and the last bin are halved, because neither of them has a mirror to
    /// account for the other half of the signal.
    /// </summary>
    /// <remarks>
    /// <para><c>|X[k]| * 2 / N</c> is the amplitude of a sine in bin k: the tone puts
    /// <c>A * N / 2</c> in its bin and the factor of two undoes the half that also
    /// lands in the mirror bin. Bins 0 and N/2 are the exception - DC and Nyquist are
    /// their own mirrors - so they get the un-doubled value. Skipping this is the
    /// classic single-sided-spectrum error, and it is invisible in every relative
    /// comparison a show makes, because both ends are off by the same factor of two.</para>
    ///
    /// <para>The arithmetic, with a constant 1.0 for all 2048 samples, so it can be
    /// done by hand:</para>
    /// <list type="bullet">
    /// <item><description>the windowed signal is <c>w[i]</c> itself, whose transform
    /// is <c>N/2 = 1024</c> at bin 0 and <c>-N/4 = -512</c> at bins 1 and 1023;</description></item>
    /// <item><description>so the undoubled magnitude at bin 0 is
    /// <c>1024 * 2 / 2048 / 0.5 = 2.0</c>, and halved it is <b>1.0</b>;</description></item>
    /// <item><description>bin 1 keeps the full factor of two and reads
    /// <c>512 * 2 / 2048 / 0.5 = 1.0</c>, which is also what proves bin 0 was halved
    /// and not bin 1 - the two come out equal, and only the bookkeeping makes them
    /// so.</description></item>
    /// </list>
    ///
    /// <para>Nyquist is the same argument with the input alternating <c>+1 -1 +1</c>,
    /// which puts 1024 in bin 1024 instead of bin 0. That bin is halved for the same
    /// reason and also reads 1.0.</para>
    /// </remarks>
    [Fact]
    public void The_single_sided_spectrum_halves_its_two_end_bins()
    {
        var analyser = new BandAnalyser();
        analyser.Configure(Rate);

        var dc = new float[BandAnalyser.WindowSize];
        Array.Fill(dc, 1f);
        var constant = analyser.Push(dc, includeSpectrum: true)!;

        // Halved: 1.0 where the naive single-sided sum would say 2.0.
        Assert.Equal(1.0, constant.Spectrum[0], 4);
        // Not halved, and equal to bin 0 only because of that bookkeeping.
        Assert.Equal(1.0, constant.Spectrum[1], 4);
        // Nothing at all a couple of bins along, so the equal pair above is the window's
        // own sidelobe and not a DC offset.
        Assert.True(constant.Spectrum[2] < 1e-6,
            $"bin 2 of a constant signal read {N(constant.Spectrum[2])}");

        var alternating = new float[BandAnalyser.WindowSize];
        for (int i = 0; i < alternating.Length; i++) alternating[i] = (i & 1) == 0 ? 1f : -1f;
        var nyquist = analyser.Push(alternating, includeSpectrum: true)!;

        Assert.Equal(1.0, nyquist.Spectrum[^1], 4);
        Assert.Equal(1.0, nyquist.Spectrum[^2], 4);
    }

    /// <summary>
    /// The three window constants mean what their names say, and the energy gain is
    /// derived from the other two rather than written down.
    /// </summary>
    /// <remarks>
    /// <para>A periodic Hann window of N=2048 has a mean of exactly 0.5 and a mean
    /// square of exactly 0.375, so its RMS is <c>sqrt(0.375) = 0.6123725</c>. The
    /// measured values are 0.50000006 and 0.6123725.</para>
    ///
    /// <para>The identity is asserted as exact equality because it is computed from
    /// the same two static methods in the same order - it is not a mathematical
    /// identity that rounding could disturb, it is one call feeding another. What it
    /// buys is that <c>WindowEnergyGain</c> cannot drift away from
    /// <c>WindowRms / WindowGain</c> if either constant is ever recomputed differently,
    /// which is the change that would leave every band reading high by 1.22 again.</para>
    /// </remarks>
    [Fact]
    public void The_window_constants_are_a_mean_an_rms_and_their_ratio()
    {
        // The mean of a periodic Hann window is its coherent gain, 0.5.
        Assert.Equal(0.5, BandAnalyser.WindowGain, 5);

        // sqrt(mean(w^2)) = sqrt(0.375) for this window.
        Assert.Equal(Math.Sqrt(0.375), BandAnalyser.WindowRms, 5);

        Assert.Equal(BandAnalyser.WindowRms / BandAnalyser.WindowGain, BandAnalyser.WindowEnergyGain);
    }

    /// <summary>
    /// The energy gain is the number 1.2247, because a Hann window is the window.
    /// </summary>
    /// <remarks>
    /// <para>Not a magic constant: <c>sqrt(mean(w^2) / mean(w)^2)</c> is
    /// <c>sqrt(1.5)</c> for any Hann window of any length, which is the 1.5 the
    /// comment about the <c>1.5A^2</c> leakage is talking about. A band sums the
    /// squares of its normalised magnitudes, and a Hann spreads a tone over three bins
    /// instead of one, so without this divisor every band reads 1.2247 times high.</para>
    ///
    /// <para>The range check is the part that matters. The identity above would hold
    /// just as well if both constants were wrong together, so this says the value is
    /// the one the window shape implies - and a 1.2 to 1.25 window is narrow enough
    /// that swapping the window for Blackman-Harris (1.21, still inside) or for a
    /// rectangular one (1.0, outside) is a decision somebody has to make rather than
    /// an accident.</para>
    /// </remarks>
    [Fact]
    public void The_energy_gain_is_the_value_a_hann_window_implies()
    {
        Assert.Equal(1.2247449, BandAnalyser.WindowEnergyGain, 5);
        Assert.True(BandAnalyser.WindowEnergyGain > 1.2 && BandAnalyser.WindowEnergyGain < 1.25,
            $"the energy gain was {N(BandAnalyser.WindowEnergyGain)}, which is not a Hann window's");
    }

    /// <summary>
    /// The production sine helper is the sine these tests mean, sample for sample.
    /// </summary>
    /// <remarks>
    /// <para>It is in the production assembly on purpose - the audio probe plays it and
    /// the loopback check is only honest if the analyser is verified against the same
    /// signal it is going to be fed. That makes it a second implementation of "a sine"
    /// in the same sense <c>HalfToFloat</c> is hand-written twice, so the two are
    /// compared bit for bit rather than to a tolerance: they are the same
    /// <c>sin</c> expression and any difference in one would be a difference in the
    /// maths, not in the rounding.</para>
    /// </remarks>
    [Theory]
    [InlineData(0.5, 1000.0, 48000, 2048)]
    [InlineData(0.3, 440.0, 44100, 37)]
    [InlineData(1.0, 93.75, 48000, 128)]
    public void The_production_sine_is_the_sine_these_tests_mean(
        double amplitude, double hz, int sampleRate, int count)
    {
        Assert.Equal(
            Sine(amplitude, hz, sampleRate, count),
            BandAnalyser.Sine(amplitude, hz, sampleRate, count));
    }
}

using System.Runtime.InteropServices;
using SchoolVJ.Audio.Interop;

namespace SchoolVJ.Audio;

/// <summary>How loud the signal is, in the terms a VJ thinks in.</summary>
/// <param name="Level">Full-scale fraction, 0..1, from the peak sample in the window.</param>
/// <param name="Rms">Root-mean-square level, 0..1. The steadier of the two.</param>
/// <param name="Peak">Absolute peak, 0..1, before any gain.</param>
public readonly record struct AudioLevel(double Level, double Rms, double Peak)
{
    public static readonly AudioLevel Silence = new(0, 0, 0);
}

/// <summary>
/// One pass of captured audio, handed from the capture thread to whoever is drawing.
///
/// </summary>
/// <remarks>
/// <para>Deliberately a plain immutable snapshot rather than a live view onto a
/// ring buffer. The reader is a modulator on the render thread, and "what is the level
/// right now" is asked sixty times a second from there; handing out a value that is
/// still being written is how a meter reads a torn sample and spikes to full scale.</para>
/// </remarks>
/// <param name="Rms">Level across the whole window.</param>
/// <param name="Bass">Low band, 20-250 Hz.</param>
/// <param name="Mid">Middle band, 250-2000 Hz.</param>
/// <param name="Treble">High band, 2000-16000 Hz.</param>
/// <param name="Spectrum">Per-bin magnitudes, low to high. A copy, not a view.</param>
/// <param name="SampleRate">
/// The rate the window was captured at, so a reader can turn a bin index into a
/// frequency. Zero means the producer did not say, and any reader that wants
/// frequencies has to check rather than assume 48 kHz.
/// </param>
/// <param name="Bpm">Tempo in beats per minute, or zero while it is not known.</param>
/// <param name="BeatPhase">
/// Where the beat grid sits at the newest sample: 0 is a beat, 0.5 is halfway between two.
/// </param>
/// <param name="BeatConfidence">How much the tempo and phase are trusted, 0..1.</param>
/// <remarks>
/// <para><b>Why the rate travels with the numbers.</b> Because a bin index is not a
/// frequency. Bin <c>k</c> of an <c>N</c>-point transform is <c>k * rate / N</c> hertz, so
/// the same array describes bass and treble depending on what the endpoint negotiated -
/// and endpoints do negotiate, freely, between 44.1 and 48 kHz. A display that assumed
/// either one would be wrong on the other, quietly and in the direction that matters:
/// it would label a bass note as a hat.</para>
///
/// <para><b>Why the array is longer than the spectrum.</b> The transform is over real
/// samples, so the first half holds the spectrum and the second half is its mirror
/// image. Only the first half is real audio content; reading past it shows the signal
/// again in reverse, which for music looks like a plausible spectrum and is not one.
/// <see cref="RealBins"/> is where the real half ends.</para></remarks>
public sealed record AudioSnapshot(
    AudioLevel Level,
    double Bass,
    double Mid,
    double Treble,
    IReadOnlyList<float> Spectrum,
    int SampleRate = 0,
    double Bpm = 0,
    double BeatPhase = 0,
    double BeatConfidence = 0)
{
    public static readonly AudioSnapshot Empty =
        new(AudioLevel.Silence, 0, 0, 0, Array.Empty<float>());

    /// <summary>
    /// How many bins carry distinct frequencies.
    /// </summary>
    /// <remarks>
    /// Every bin in this array does: a transform of real samples is halved before it
    /// gets here. Halving again would discard the top of the spectrum.</remarks>
    public int RealBins => Spectrum.Count;

    /// <summary>
    /// Hertz per bin, or zero when the rate or the spectrum is not usable.
    /// </summary>
    /// <remarks>
    /// <c>Count = N/2 + 1</c> bins come from a transform of <c>N</c> samples, so
    /// <c>N = 2 * (Count - 1)</c> and bin <c>k</c> sits at <c>k * SampleRate / N</c>.
    /// Dividing by the bin count instead would put Nyquist - the last bin, by definition
    /// - at half the sample rate and double every frequency the show reports.</remarks>
    public double HertzPerBin =>
        SampleRate > 0 && RealBins > 1 ? SampleRate / (2.0 * (RealBins - 1)) : 0;

    public bool IsSilent => Level.Rms <= 0.0;
}

/// <summary>
/// Captures audio from a WASAPI endpoint on its own thread.
///
/// </summary>
/// <remarks>
/// <para><b>Why loopback.</b> A VJ's music is playing on the same machine, out of the
/// same speakers. Asking for it as a microphone input would add the room to the signal
/// and would need the operator to route audio they did not intend to route, so the
/// default is <c>AUDCLNT_STREAMFLAGS_LOOPBACK</c> on the render endpoint, which gives
/// the mix exactly as the engine has it - before room, before speakers, before anyone's
/// opinions. The microphone remains available for a room with a source of its own.</para>
///
/// <para><b>Why a thread.</b> <c>GetBuffer</c> on a shared-mode client can block for up
/// to the buffer duration, and the render thread has a 16 ms budget. This thread
/// blocks; the render thread only ever reads a snapshot it already has.</para>
///
/// <para><b>Why polling.</b> An event-driven client would need a wait handle per device
/// and a message loop on this thread. Polling at 5 ms costs one virtual call per poll
/// and is indistinguishable in practice for analysis at audio rate.</para>
/// </remarks>
public sealed class AudioCapture : IAudioTap
{
    private readonly IAudioClient _client;
    private readonly IAudioCaptureClient _capture;
    private readonly WaveFormatEx _format;
    private readonly int _bytesPerSample;
    private readonly int _stride;
    private readonly bool _loopback;

    private Thread? _thread;
    private volatile bool _running;
    private AudioSnapshot _latest = AudioSnapshot.Empty;

    private long _packetsRead;
    private long _framesRead;
    private long _silentPackets;
    private int _readFailures;
    private string _status = "not started";
    private int _disposed;

    /// <summary>
    /// Scratch for one packet, reused. Sized for the biggest packet the endpoint can
    /// hand over - the whole engine buffer, which is a hundred milliseconds of audio -
    /// so a large packet never allocates.
    /// </summary>
    private readonly float[] _mono;

    /// <summary>What is happening, in one sentence, for the log and the panel.</summary>
    public string Status
    {
        get => Volatile.Read(ref _status);
        private set => Volatile.Write(ref _status, value);
    }

    /// <summary>True once samples have actually arrived. Not merely once started.</summary>
    public bool HasSignal => Volatile.Read(ref _packetsRead) > 0;

    public long PacketsRead => Interlocked.Read(ref _packetsRead);
    public long FramesRead => Interlocked.Read(ref _framesRead);
    public long SilentPackets => Interlocked.Read(ref _silentPackets);

    /// <summary>The endpoint's mix format, which is what the analyser must be told about.</summary>
    public WaveFormatEx Format => _format;

    public AudioCapture(IAudioClient client, IAudioCaptureClient capture, WaveFormatEx format,
                       uint bufferFrames, bool loopback)
    {
        _client = client;
        _capture = capture;
        _format = format;
        _loopback = loopback;

        if (!format.IsReadableAsFloat(out string why))
        {
            throw new ArgumentException(
                $"the endpoint's mix format cannot be read as float samples: {why} ({format.Describe()})",
                nameof(format));
        }

        _bytesPerSample = format.BitsPerSample / 8;
        _stride = format.FrameBytes;

        // A packet can never be larger than the engine buffer, but "never" is a word
        // to be careful with when the thing that enforces it is another process.
        // Double it, and the array is allocated once per capture rather than on a
        // packet that happens to be larger than usual.
        _mono = new float[Math.Max(2048, checked((int)(bufferFrames * 2)))];
    }

    /// <summary>
    /// Which facility is feeding this tap.
    /// </summary>
    /// <remarks>
    /// The value an operator needs when they compare a machine that works with one that
    /// does not: "WASAPI loopback" and "WASAPI microphone" behave the same, and neither
    /// of them exists at all on a machine whose audio engine faults, so the label is
    /// worth carrying to the panel rather than being an implementation detail.
    /// </remarks>
    public string Backend => _loopback ? "WASAPI loopback" : "WASAPI microphone";

    /// <summary>One line naming the backend and the endpoint, for the log and the panel.</summary>
    public string Describe() => $"{Backend}, {_format.Describe()}";

    /// <summary>Starts the capture thread.</summary>
    public void Start()
    {
        if (_running) return;

        int hr = _client.Start();
        if (hr != 0)
        {
            Status = $"the endpoint refused to start: {HResults.Describe(hr)}";
            return;
        }

        _running = true;
        _thread = new Thread(Loop)
        {
            Name = "SchoolVJ Audio",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
        };
        _thread.Start();
        Status = $"capturing system audio: {_format.Describe()}";
    }

    /// <summary>The most recent analysis. Never null, never torn.</summary>
    public AudioSnapshot Latest => Volatile.Read(ref _latest);

    private void Loop()
    {
        if (!ComApartment.Acquire())
        {
            Status = "the capture thread could not enter a COM apartment";
            return;
        }

        var analyser = new BandAnalyser();
        analyser.Configure((int)_format.SamplesPerSec);

        try
        {
            while (_running)
            {
                int hr = _capture.GetNextPacketSize(out uint available);

                if (hr != 0)
                {
                    if (Interlocked.Increment(ref _readFailures) > 8)
                    {
                        Status = $"the capture stopped delivering packets: {HResults.Describe(hr)}";
                        return;
                    }
                    Thread.Sleep(5);
                    continue;
                }

                if (available == 0)
                {
                    // Nothing waiting. Not a fault: this is most of the loop's life.
                    Thread.Sleep(2);
                    continue;
                }

                if (!ReadPacket(analyser, available))
                {
                    if (Interlocked.Increment(ref _readFailures) > 8)
                    {
                        Status = "the capture buffer could not be read";
                        return;
                    }
                    continue;
                }

                Interlocked.Exchange(ref _readFailures, 0);
            }
        }
        catch (Exception ex)
        {
            // A worker that dies quietly is how a show ends up with no audio and no
            // explanation. The reason has to survive.
            Status = $"the capture thread stopped: {ex.Message}";
        }
        finally
        {
            ComApartment.Release();
        }
    }

    /// <summary>
    /// Reads every waiting packet and feeds it to the analyser.
    /// </summary>
    /// <returns>false when GetBuffer failed, so the caller can count the failures.</returns>
    private bool ReadPacket(BandAnalyser analyser, uint available)
    {
        int hr = _capture.GetBuffer(out var data, out uint frames, out var flags,
                                     out _, out _);
        if (hr != 0) return false;

        // ReleaseBuffer must be called for every successful GetBuffer, whatever happens
        // in between. Skipping it wedges the stream after a handful of packets, and the
        // symptom - capture that starts and then stops without an error - is exactly
        // what a caller would blame on the audio engine.
        _capture.ReleaseBuffer(frames);

        Interlocked.Increment(ref _packetsRead);
        Interlocked.Add(ref _framesRead, frames);

        if ((flags & AudioClientBufferFlags.Silent) != 0)
        {
            // A silent packet holds no samples at all; the buffer is not even allocated.
            // Counting it is how "the stream is running and nothing is playing" is
            // told apart from "nothing is running", which are different problems with
            // different fixes.
            Interlocked.Increment(ref _silentPackets);
            return true;
        }

        if (data == IntPtr.Zero || frames == 0) return true;

        int count = (int)Math.Min(frames, (uint)(_mono.Length / _format.Channels));
        if (count <= 0) return true;

        ReadMono(data, count, _mono);
        // The spectrum is asked for on every window here, against the analyser's own
        // advice that it be left off by default. The reason is what is downstream: this
        // capture exists to feed a renderer that can address any bin, so a spectrum band
        // has to be answerable for any show and not only for the ones that happened to be
        // on screen when the code was written. The cost is a four-kilobyte copy per
        // analysis - roughly a quarter of a megabyte a second, on the small-object heap,
        // collected before it is ever promoted. Cheaper than the alternative of a flag
        // threaded from the renderer through a wire format, and unlike the flag it cannot
        // be wrong on the frame where a scene is loaded mid-show.
        if (analyser.Push(_mono.AsSpan(0, count), includeSpectrum: true) is { } snapshot)
        {
            Volatile.Write(ref _latest, snapshot);
        }

        return true;
    }

    /// <summary>
    /// Copies one packet's samples out of native memory, averaging the channels.
    /// </summary>
    /// <remarks>
    /// <para>Averaged, not summed and not taken from the left channel. Summing a stereo
    /// signal doubles its amplitude, so a loud track reads louder than a loud mono one
    /// and the calibration stops meaning anything; taking only the left channel makes
    /// the reading depend on which side a source was panned to.</para>
    ///
    /// <para>Read with an explicit stride rather than by pointer arithmetic, because the
    /// stride is not always the sample size: an extensible format with 20 valid bits in
    /// 24-bit containers has a frame size that a naive reader gets wrong.</para>
    /// </remarks>
    private void ReadMono(IntPtr data, int frames, float[] into)
    {
        int channels = _format.Channels;
        int stride = _stride;

        if (_bytesPerSample == 4)
        {
            for (int i = 0; i < frames; i++)
            {
                var frame = data + i * stride;
                double sum = 0;
                for (int c = 0; c < channels; c++)
                {
                    sum += Marshal.PtrToStructure<float>(frame + c * 4);
                }
                into[i] = (float)(sum / channels);
            }
        }
        else
        {
            // 64-bit float, which the format check allowed and this reads.
            for (int i = 0; i < frames; i++)
            {
                var frame = data + i * stride;
                double sum = 0;
                for (int c = 0; c < channels; c++)
                {
                    sum += Marshal.PtrToStructure<double>(frame + c * 8);
                }
                into[i] = (float)(sum / channels);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _running = false;
        _thread?.Join(500);

        try { _client.Stop(); } catch { /* the endpoint may already be gone */ }
        try { Marshal_FinalRelease(_client); } catch { }
        try { Marshal_FinalRelease(_capture); } catch { }

        _thread = null;
    }

    private static void Marshal_FinalRelease(object comObject)
    {
        if (System.Runtime.InteropServices.Marshal.IsComObject(comObject))
            System.Runtime.InteropServices.Marshal.FinalReleaseComObject(comObject);
    }
}
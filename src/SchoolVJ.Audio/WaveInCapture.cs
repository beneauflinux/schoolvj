using System.Diagnostics;
using System.Runtime.InteropServices;
using SchoolVJ.Audio.Interop;

namespace SchoolVJ.Audio;

/// <summary>
/// Captures audio through the legacy winmm recording stack, on its own thread.
/// </summary>
/// <remarks>
/// <para><b>Why this exists at all.</b> Because <c>IAudioClient::Initialize</c> faults
/// with an access violation on some machines - measured, in <c>AUDIOSES.dll</c>, on all
/// 24 endpoints, in every mode and share mode and at every buffer period - and
/// <see cref="IAudioMeterInformation"/> is refused with <c>E_NOINTERFACE</c> on those
/// same machines, so there is no fallback inside WASAPI either. winmm is a different
/// stack with a different driver: measured on the same machine at the same moment, it
/// opens the microphone and delivers samples. So this is not a preference between two
/// equal paths, it is the path that works where the other one is fatal.</para>
///
/// <para><b>What winmm cannot do.</b> Loopback. It is a recording API and has no way to
/// be handed the playback mix. System audio therefore needs a recording endpoint that
/// Windows exposes as carrying the mix - "Stereo Mix" on a Realtek, "CABLE Output" on a
/// virtual cable - and that endpoint ships disabled in a fresh Windows install. When
/// there is none, <see cref="TryOpen"/> says so by name, because "there is no system
/// audio" and "your microphone is in use by another program" need different responses.</para>
///
/// <para><b>Why polling instead of a callback.</b> Same reasoning as the WASAPI path, and
/// the same cost: one virtual read of a flag per buffer per poll. A
/// <c>CALLBACK_EVENT</c> would need a wait handle and a message pump on this thread,
/// and winmm's callback thread is not the thread that owns the handle, so the objects
/// touched there would need the same locking anyway.</para>
///
/// <para><b>Why the buffers live in unmanaged memory.</b> Because the driver writes into
/// the header we gave it, and P/Invoke hands it a temporary copy of a marshalled struct.
/// A managed header therefore reports <c>dwBytesRecorded == 0</c> forever, which is a
/// capture that opens cleanly and delivers nothing - and looks, from the outside,
/// identical to a silent room. See <see cref="WaveIn"/>.</para>
/// </remarks>
public sealed class WaveInCapture : IAudioTap
{
    /// <summary>
    /// Buffers queued with the driver at once.
    /// </summary>
    /// <remarks>
    /// Four at roughly a tenth of a second each. Enough that a poll that wakes up late,
    /// or a scheduler that preempts this thread for a moment, finds a filled buffer
    /// waiting instead of an overrun: winmm's overrun behaviour is to drop the data and
    /// keep the stream running, which shows up as an occasional gap in the bands that no
    /// amount of averaging would explain.</remarks>
    /// </remarks>
    /// <summary>
    /// Which facility is feeding this tap, for the operator comparing machines.
    /// </summary>
    /// <remarks>
    /// Names the mechanism rather than just the device, because the two winmm routes are
    /// not equivalent and an operator needs to know which one they are relying on: a
    /// microphone is a thing in the room that can be muted, unplugged or turned down in
    /// Windows, and the playback mix captured through Stereo Mix cannot.
    /// </remarks>
    public string Backend => MixDeviceNames.IsMixDevice(_device.Name)
        ? "winmm recording (playback mix)"
        : "winmm recording (microphone)";

    private const int BufferCount = 4;

    /// <summary>Length of one buffer in seconds.</summary>
    private const double BufferSeconds = 0.1;

    private readonly IntPtr _handle;
    private readonly IntPtr _arena;
    private readonly IntPtr _headers;
    private readonly int _bufferBytes;
    private readonly WinMmWaveFormat _format;
    private readonly WaveInDevice _device;
    private readonly int _bytesPerSample;
    private readonly int _frameBytes;

    private readonly float[] _mono;
    private readonly short[] _raw;

    private Thread? _thread;
    private volatile bool _running;
    private AudioSnapshot _latest = AudioSnapshot.Empty;

    private long _packetsRead;
    private long _framesRead;
    private long _silentPackets;
    private int _readFailures;
    private int _disposed;
    private string _status = "not started";

    /// <summary>What is happening, in one sentence, for the log and the panel.</summary>
    public string Status
    {
        get => Volatile.Read(ref _status);
        private set => Volatile.Write(ref _status, value);
    }

    public bool HasSignal => Volatile.Read(ref _packetsRead) > 0;

    public long PacketsRead => Interlocked.Read(ref _packetsRead);
    public long FramesRead => Interlocked.Read(ref _framesRead);
    public long SilentPackets => Interlocked.Read(ref _silentPackets);

    public AudioSnapshot Latest => Volatile.Read(ref _latest);

    /// <summary>The device this tap is bound to, for the panel's line about what it hears.</summary>
    public WaveInDevice Device => _device;

    /// <summary>The format winmm actually agreed to, which is not the one that was asked for.</summary>
    public WinMmWaveFormat Format => _format;

    public string Describe() => $"{_device.Name} ({_format.Describe()})";

    private WaveInCapture(IntPtr handle, IntPtr arena, IntPtr headers, int bufferBytes,
                         WinMmWaveFormat format, WaveInDevice device)
    {
        _handle = handle;
        _arena = arena;
        _headers = headers;
        _bufferBytes = bufferBytes;
        _format = format;
        _device = device;

        _bytesPerSample = format.BitsPerSample / 8;
        _frameBytes = format.FrameBytes;

        int frames = bufferBytes / _frameBytes;
        _mono = new float[frames];
        _raw = new short[frames * format.Channels];
    }

    /// <summary>
    /// Opens a winmm capture for the given source, if this machine has one that fits.
    /// </summary>
    /// <returns>The running capture, or null with <paramref name="reason"/> in words.</returns>
    public static WaveInCapture? TryOpen(AudioSourceKind kind, out string reason) =>
        TryOpen(kind, null, out reason);

    /// <summary>
    /// Opens a winmm capture on the device the operator picked, rather than on one guessed.
    /// </summary>
    /// <remarks>
    /// <para>This overload exists because guessing stopped being good enough, and the machine
    /// that showed it is the one this was written for. winmm reported three recording
    /// devices there - the external microphone jack, the built-in microphone, and Stereo
    /// Mix - and the microphone kind matches the first two. So "the microphone" resolved to
    /// a choice between two real microphones on two different jacks, and which one was
    /// taken depended on the order the driver happened to enumerate them in.</para>
    ///
    /// <para>Matching a name can only ever answer "which one did I write down". It cannot
    /// answer "which one did they mean", and on this setup those were different devices.
    /// That is not a rounding error in a heuristic; it is the heuristic being unable to
    /// represent the question.</para>
    ///
    /// <para>With an id, the kind is not consulted at all - and could not be, since the kind
    /// says what to listen <i>for</i> while the id says what to listen <i>at</i>. An operator
    /// who picks Stereo Mix while the source reads "Microphone" means it: keeping the kind
    /// as a tie-breaker would overrule the explicit choice with the guesswork this overload
    /// was added to remove.</para>
    ///
    /// <para>An id that has gone is never quietly replaced by the guess. winmm hands out
    /// driver-local indices that move across restarts, so a number that meant a jack this
    /// morning can mean a mix next week. Falling back would produce audio from the wrong
    /// input and call it success, so the reason instead lists what is actually present.</para>
    /// </remarks>
    /// <param name="deviceId">
    /// The recording device to open, or null to let the name matching choose one. A value
    /// here overrides <paramref name="kind"/> entirely.</param>
    /// <param name="reason">Why it could not be opened, in a sentence. Empty on success.</param>
    public static WaveInCapture? TryOpen(AudioSourceKind kind, int? deviceId, out string reason)
    {
        reason = "";

        if (kind == AudioSourceKind.Off)
        {
            reason = "audio reactivity is off";
            return null;
        }

        var devices = WaveIn.Devices();
        if (devices.Count == 0)
        {
            reason = kind == AudioSourceKind.SystemAudio
                ? "winmm sees no recording device at all. Windows hides disabled ones, so this " +
                  "usually means Stereo Mix is switched off - it is what carries the playback mix " +
                  "into a recording device, and it ships disabled."
                : "winmm sees no recording device, which means the microphone is disabled or " +
                  "unplugged rather than merely unavailable.";
            return null;
        }

        // The device the operator named goes through PickNamed - the same function the tests
        // call - rather than being resolved inline here. The two helpers below could be
        // right while this wiring is wrong, and no test would say so: an operator picks a
        // device, a different one opens, and everything in this file still compiles.
        if (deviceId is { } chosen)
        {
            var picked = PickNamed(devices, chosen, out reason);
            if (picked is null) return null;

            // Deliberately no ambiguity note. The ambiguity warning exists to say "this was
            // a guess, and here is how to tell it was wrong" - which is not what happened
            // here, and warning a deliberate choice is noise that trains the operator to
            // ignore warnings.
            return Open(picked.Value, out reason);
        }

        var device = SelectFor(devices, kind, out var alsoMatching);

        if (device is null && kind == AudioSourceKind.SystemAudio)
        {
            // Names are the only thing winmm gives us to tell these apart, so say exactly
            // which setting to change instead of reporting a generic absence. An operator
            // who is told "no system audio" has nothing to do; an operator who is told
            // "Stereo Mix is off" has one right-click.
            reason =
                "no winmm recording device carries the playback mix. Windows calls that " +
                "\"Stereo Mix\" and ships it disabled: open Sound settings, Recording, " +
                "right-click it and choose Enable. The microphone route does not need this.";
            return null;
        }

        if (device is null)
        {
            // Any device will do for a microphone: a capture labelled "Line In" is still a
            // capture, and refusing it would leave an operator with no audio and no error.
            device = devices[0];
        }

        var opened = Open(device.Value, out reason);

        if (opened is not null && alsoMatching.Count > 0)
        {
            // Appended to the reason rather than replacing it: both facts matter, and the
            // reason is what the operator sees in the AUDIO panel and what the log records.
            reason += DescribeAmbiguity(device.Value, alsoMatching);
        }

        return opened;
    }

    /// <summary>
    /// Resolves an operator-named device number to a device, or to a sentence saying why not.
    /// </summary>
    /// <remarks>
    /// <para>The whole decision for a named device lives here rather than inline in
    /// <see cref="TryOpen"/>, and the reason is that the decision has to be testable without
    /// a sound card. Written inside <c>TryOpen</c>, the helpers could both be right while the
    /// wiring between them is wrong - a picked number opening a different device, a missing
    /// one falling back to a guess - and every test would still pass, because none of them
    /// would ever reach that code. Called here by both, a test and the app cannot disagree
    /// about what the choice means.</para>
    ///
    /// <para>An id that has gone is never quietly replaced by the guess. winmm hands out
    /// driver-local indices that move across restarts, so a number that meant a jack this
    /// morning can mean a mix next week. Falling back would produce audio from the wrong
    /// input and report it as working - which is the one failure this whole option exists to
    /// prevent, and doing it in the recovery path would be the worst possible place.</para>
    /// </remarks>
    /// <returns>The device to open, or null with <paramref name="reason"/> in words.</returns>
    internal static WaveInDevice? PickNamed(IReadOnlyList<WaveInDevice> devices, int id, out string reason)
    {
        var found = Find(devices, id);
        if (found is null)
        {
            reason = DescribeMissing(devices, id);
            return null;
        }

        reason = "";
        return found;
    }

    /// <summary>
    /// The device carrying this id, or null when the machine has no such device.
    /// </summary>
    /// <remarks>
    /// Pure, and for the same reason <see cref="SelectFor"/> is: a test has to be able to
    /// ask about a missing device, a renumbered device and a duplicated id without owning a
    /// sound card to ask on. The loop is explicit because <c>FirstOrDefault</c> on a struct
    /// returns a default that is indistinguishable from device 0 - see the remarks on
    /// <see cref="SelectFor"/> for what that costs when it is the wrong answer.
    /// </remarks>
    private static WaveInDevice? Find(IReadOnlyList<WaveInDevice> devices, int id)
    {
        foreach (var candidate in devices)
        {
            if (candidate.Id == id) return candidate;
        }

        return null;
    }

    /// <summary>
    /// The wording for "the device you picked is not here any more".
    /// </summary>
    /// <remarks>
    /// Names every device that <i>is</i> there, with its number. "Device 2 is gone" on its
    /// own is a dead end; "device 2 is gone, here are 0 and 1" is one click. The numbers are
    /// in the sentence because the operator is about to click one of them.
    /// </remarks>
    private static string DescribeMissing(IReadOnlyList<WaveInDevice> devices, int id)
    {
        string available;
        if (devices.Count == 0)
        {
            available = "there are none";
        }
        else
        {
            var names = new List<string>(devices.Count);
            foreach (var device in devices) names.Add($"\"{device.Name}\" [{device.Id}]");
            available = string.Join(", ", names);
        }

        return $"the chosen recording device [{id}] is not on this machine any more. " +
               $"Recording devices winmm can see: {available}. These numbers are given by " +
               "the driver and can change when a device is plugged in or Windows restarts, " +
               "so pick the device again in the AUDIO panel.";
    }

    /// <summary>
    /// Picks the device a request resolves to, and reports every other device that also fit.
    /// </summary>
    /// <remarks>
    /// <para>Selected by hand rather than with <c>FirstOrDefault</c>, and the reason is the
    /// kind of bug this keeps running into: <c>WaveInDevice</c> is a struct, so
    /// <c>FirstOrDefault</c> returns <c>default(WaveInDevice)</c> - Id 0, no name - and
    /// assigning that to a nullable makes it non-null. A "no matching device" test written
    /// that way never fires, so a request for the playback mix quietly opens the microphone
    /// and reports a mix capture that is listening to a room. An explicit loop cannot get
    /// that wrong.</para>
    ///
    /// <para>Every candidate is counted, not just the winner. Two adapters of the same brand
    /// - a laptop's own Realtek and a USB dongle plugged in for a show - each publish a
    /// Stereo Mix carrying the <i>identical</i> name, because the name comes from the driver
    /// and the driver does not know another device already owns that string. winmm offers
    /// nothing else to tell them apart: no adapter identity, no endpoint GUID. So the choice
    /// has to be made on name alone, and the only honest thing left is to make the guess
    /// visible.</para>
    ///
    /// <para>Silent silence is the worst outcome available here. An operator who hears
    /// nothing cannot tell "system audio is off" from "the wrong Stereo Mix", and those have
    /// opposite fixes - one right-click in Sound settings against unplugging the adapter.</para>
    ///
    /// <para>Pure on purpose: it takes a list and returns a list, so it can be tested with
    /// devices that do not exist. The alternative was a coin-flip that only misbehaves on a
    /// machine with two adapters, which is to say on the one machine nobody tests on.</para>
    /// </remarks>
    /// <param name="alsoMatching">
    /// The runners-up, as "name [id]" so the ids are visible to whoever is reading the
    /// message - two devices with the same name are otherwise impossible to talk about.
    /// </param>
    internal static WaveInDevice? SelectFor(
        IReadOnlyList<WaveInDevice> devices, AudioSourceKind kind, out List<string> alsoMatching)
    {
        WaveInDevice? first = null;
        alsoMatching = new List<string>();

        foreach (var candidate in devices)
        {
            bool wanted = kind == AudioSourceKind.SystemAudio
                ? MixDeviceNames.IsMixDevice(candidate.Name)
                : LooksLikeAMicrophone(candidate.Name);

            if (!wanted) continue;

            if (first is null) first = candidate;
            else alsoMatching.Add($"{candidate.Name} [{candidate.Id}]");
        }

        return first;
    }

    /// <summary>
    /// The wording for "this worked, but it was a guess, and here is how to tell".
    /// </summary>
    /// <remarks>
    /// Names the adapter that was taken, the ones that were not, and the symptom to look
    /// for. A message that only said "ambiguous" would leave the operator to work out which
    /// way round is wrong.
    /// </remarks>
    internal static string DescribeAmbiguity(WaveInDevice taken, List<string> alsoMatching) =>
        $" More than one device carries the playback mix and they have the same name, so the " +
        $"first was taken: {taken.Name} [{taken.Id}]. Also available: {string.Join(", ", alsoMatching)}. " +
        "If the level stays at zero while sound is playing, the other one is the adapter that is " +
        "actually in use - unplug the unused one, or enable Stereo Mix on the adapter the music " +
        "is playing through.";

    /// <summary>
    /// True for the names that mean "a thing pointed at a room".
    /// </summary>
    /// <remarks>
    /// Substring matching on the driver's own text, in the three languages this has been
    /// seen in. A miss costs a preference, never a capture: the caller falls back to the
    /// first device rather than refusing.
    /// </remarks>
    private static bool LooksLikeAMicrophone(string name) =>
        name.Contains("micro", StringComparison.OrdinalIgnoreCase)
        || name.Contains("mikro", StringComparison.OrdinalIgnoreCase)
        || name.Contains("mic", StringComparison.OrdinalIgnoreCase)
        || name.Contains("line in", StringComparison.OrdinalIgnoreCase)
        || name.Contains("eingang", StringComparison.OrdinalIgnoreCase)
        || name.Contains("aux", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Opens one device, negotiating a format the driver will accept.
    /// </summary>
    /// <remarks>
    /// <para>Formats are tried in order and the first the driver accepts wins, because
    /// there is no way to ask what a legacy recording device supports beyond its caps
    /// structure, and the caps structure reports the formats as a bitmask that no
    /// modern driver fills in honestly.</para>
    ///
    /// <para>Every failure is collected rather than reported immediately, because a
    /// device that refuses 48 kHz and 44.1 kHz is still a working device at 22.05 kHz,
    /// and an operator whose microphone works at half the bandwidth has audio, which is
    /// worth more than an error message naming the rate they did not get.</para>
    /// </remarks>
    private static WaveInCapture? Open(WaveInDevice device, out string reason)
    {
        var tried = new List<string>();

        // Rates first, then a stereo fallback: a mono request is a downmix the audio
        // engine does for us, and some drivers refuse mono outright.
        (uint Rate, ushort Channels)[] shapes =
        {
            (48000, 1),
            (44100, 1),
            (32000, 1),
            (22050, 1),
            (16000, 1),
            (48000, 2),
            (44100, 2),
        };

        foreach (var (rate, channels) in shapes)
        {
            var format = WinMmWaveFormat.Pcm(rate, channels, 16);
            IntPtr handle = WaveIn.Open(device.Id, ref format, out string why);
            if (handle == IntPtr.Zero)
            {
                tried.Add($"{rate / 1000.0:0.##} kHz {(channels == 1 ? "mono" : "stereo")}: {why}");
                continue;
            }

            var capture = TryQueue(handle, format, device, out reason);
            if (capture is not null) return capture;

            // The handle was opened, so it has to be closed here: a leaked recording
            // handle is exclusive on most drivers, and the next attempt - or another
            // program - would fail with "already in use" and blame the wrong thing.
            WaveIn.Close(handle);
            tried.Add($"{rate / 1000.0:0.##} kHz: {reason}");
        }

        reason = $"the recording device refused every format this build offers ({string.Join("; ", tried)})";
        return null;
    }

    /// <summary>
    /// Allocates the buffers and hands them to the driver.
    /// </summary>
    /// <returns>Null if the buffers could not be queued, with the reason in words.</returns>
    private static WaveInCapture? TryQueue(IntPtr handle, WinMmWaveFormat format,
                                           WaveInDevice device, out string reason)
    {
        reason = "";

        int frameBytes = format.FrameBytes;
        int bufferBytes = (int)(format.SamplesPerSec * BufferSeconds) * frameBytes;

        // Everything the driver touches is one unmanaged block: the sample buffers, then
        // the headers that describe them. Allocating separately would work too, and would
        // be easier to read; it would also be two frees to get wrong on the failure path
        // below, and this path fails often - every rate that is refused lands here.
        long bytes = (long)BufferCount * bufferBytes + (long)BufferCount * WaveIn.HeaderSize;
        IntPtr arena = IntPtr.Zero;

        try
        {
            arena = Marshal.AllocHGlobal(checked((int)bytes));
        }
        catch (OutOfMemoryException)
        {
            reason = $"not enough memory for {BufferCount} capture buffers of {format.SamplesPerSec} Hz";
            return null;
        }

        IntPtr headers = arena + BufferCount * bufferBytes;

        for (int i = 0; i < BufferCount; i++)
        {
            IntPtr header = headers + i * WaveIn.HeaderSize;
            Marshal.WriteIntPtr(header, WaveIn.DataOffset, arena + i * bufferBytes);
            Marshal.WriteInt32(header, WaveIn.BufferLengthOffset, bufferBytes);
            Marshal.WriteInt32(header, WaveIn.BytesRecordedOffset, 0);
            Marshal.WriteInt32(header, WaveIn.FlagsOffset, 0);

            int hr = WaveIn.Prepare(handle, header);
            if (hr != 0)
            {
                reason = $"a capture buffer could not be prepared: {WaveIn.Describe(hr)}";
                Marshal.FreeHGlobal(arena);
                return null;
            }
        }

        for (int i = 0; i < BufferCount; i++)
        {
            IntPtr header = headers + i * WaveIn.HeaderSize;
            int hr = WaveIn.AddBuffer(handle, header);
            if (hr != 0)
            {
                reason = $"a capture buffer could not be queued: {WaveIn.Describe(hr)}";
                for (int j = 0; j < i; j++) WaveIn.Unprepare(handle, headers + j * WaveIn.HeaderSize);
                Marshal.FreeHGlobal(arena);
                return null;
            }
        }

        int startHr = WaveIn.Start(handle);
        if (startHr != 0)
        {
            reason = $"the recording device refused to start: {WaveIn.Describe(startHr)}";
            for (int j = 0; j < BufferCount; j++) WaveIn.Unprepare(handle, headers + j * WaveIn.HeaderSize);
            Marshal.FreeHGlobal(arena);
            return null;
        }

        return new WaveInCapture(handle, arena, headers, bufferBytes, format, device);
    }

    /// <summary>Starts the capture thread.</summary>
    public void Start()
    {
        if (_running) return;

        _running = true;
        _thread = new Thread(Loop)
        {
            Name = "SchoolVJ Audio (winmm)",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
        };
        _thread.Start();
        Status = $"capturing {_device.Name}: {_format.Describe()}";
    }

    /// <summary>The most recent analysis. Never null, never torn.</summary>
    private void Loop()
    {
        var analyser = new BandAnalyser();
        analyser.Configure((int)_format.SamplesPerSec);
        var clock = Stopwatch.StartNew();
        double lastReport = 0;

        try
        {
            while (_running)
            {
                bool progressed = false;

                for (int i = 0; i < BufferCount; i++)
                {
                    IntPtr header = _headers + i * WaveIn.HeaderSize;
                    int flags = Marshal.ReadInt32(header, WaveIn.FlagsOffset);

                    // WHDR_DONE stays set until we clear it, so a buffer is collected once
                    // and once only. Reading BytesRecorded without checking the flag would
                    // hand the analyser the previous pass's samples again, which looks like
                    // a signal that repeats itself forever.
                    if ((flags & (int)WaveIn.WhdrDone) == 0) continue;

                    progressed = true;
                    ReadBuffer(header, analyser);

                    int hr = WaveIn.AddBuffer(_handle, header);
                    if (hr != 0)
                    {
                        if (Interlocked.Increment(ref _readFailures) > 8)
                        {
                            Status = $"the recording device stopped accepting buffers: {WaveIn.Describe(hr)}";
                            return;
                        }
                    }
                    else
                    {
                        Interlocked.Exchange(ref _readFailures, 0);
                    }
                }

                if (progressed) continue;

                Thread.Sleep(2);

                // A quiet status that is still true: an operator watching the panel needs
                // to be able to tell "connected and listening" from "hung", and silence
                // looks identical to a wedged device.
                double seconds = clock.Elapsed.TotalSeconds;
                if (seconds - lastReport >= 10)
                {
                    lastReport = seconds;
                    Status = Volatile.Read(ref _packetsRead) > 0
                        ? $"capturing {_device.Name}: {_format.Describe()}, {Volatile.Read(ref _framesRead)} frames"
                        : $"capturing {_device.Name}: no samples yet";
                }
            }
        }
        catch (Exception ex)
        {
            Status = $"the winmm capture thread stopped: {ex.Message}";
        }
    }

    /// <summary>
    /// Reads one finished buffer, hands it to the analyser, and queues it again.
    /// </summary>
    /// <remarks>
    /// WHDR_DONE is cleared before the buffer goes back, and every other flag left alone:
    /// WHDR_PREPARED is a property of the header, not of the buffer, and clearing it would
    /// make the next AddBuffer fail on a header the driver considers unprepared.
    /// </remarks>
    private void ReadBuffer(IntPtr header, BandAnalyser analyser)
    {
        int flags = Marshal.ReadInt32(header, WaveIn.FlagsOffset);
        Marshal.WriteInt32(header, WaveIn.FlagsOffset, flags & ~(int)WaveIn.WhdrDone);

        int recorded = Marshal.ReadInt32(header, WaveIn.BytesRecordedOffset);
        if (recorded <= 0 || recorded > _bufferBytes) return;

        // A frame that is not whole cannot be read, and reading it anyway would read past
        // the end of the driver's buffer. A partial frame here means a format the driver
        // does not honour exactly, which is rare enough to drop rather than guess at.
        int bytes = recorded - recorded % _frameBytes;
        if (bytes <= 0) return;

        IntPtr data = Marshal.ReadIntPtr(header, WaveIn.DataOffset);

        int frames = bytes / _frameBytes;
        int channels = _format.Channels;
        int max = Math.Min(frames, _mono.Length);

        // One marshalled copy per buffer rather than one per sample. At four buffers a
        // tenth of a second each that is forty copies a second; per sample it would be
        // 1.9 million, and the capture thread would be the most expensive thing in the
        // process for audio that is not even playing.
        Marshal.Copy(data, _raw, 0, max * channels);

        double scale = 1.0 / (1 << (_bytesPerSample - 1));
        float peak = 0;

        for (int i = 0; i < max; i++)
        {
            // Averaged across channels, for the same reason the WASAPI path averages:
            // summing doubles a stereo signal's amplitude, so a loud stereo track would
            // read louder than an equally loud mono one and the calibration would stop
            // meaning anything.
            double sum = 0;
            for (int c = 0; c < channels; c++)
            {
                sum += _raw[i * channels + c] * scale;
            }

            float value = (float)(sum / channels);
            _mono[i] = value;
            if (Math.Abs(value) > peak) peak = Math.Abs(value);
        }

        Interlocked.Increment(ref _packetsRead);
        Interlocked.Add(ref _framesRead, max);

        if (peak == 0)
        {
            // Counted rather than skipped. winmm has no silent flag - silence arrives as
            // ordinary zero samples - so this is how the panel can tell "the room is quiet"
            // from "nothing is running", which look identical from the outside and need
            // opposite responses.
            Interlocked.Increment(ref _silentPackets);
        }

        // Pushed whether or not the buffer was silent, and this is the important decision
        // in the whole class. A capture that publishes nothing while the room is quiet
        // makes the render thread's freshness window expire, and then a live microphone
        // reports itself inactive: audio-driven parameters fall to their base values and
        // the panel says the host stopped. Silence is data. A microphone hearing nothing
        // is exactly as much evidence that the microphone works as a microphone hearing
        // something is, and throwing it away throws away the evidence.
        //
        // The spectrum is asked for on every window, as in the WASAPI path, for the same
        // reason: a spectrum band has to be answerable for any show, not only for the ones
        // that happened to be on screen when the code was written.
        if (analyser.Push(_mono.AsSpan(0, max), includeSpectrum: true) is { } snapshot)
        {
            Volatile.Write(ref _latest, snapshot);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _running = false;
        _thread?.Join(500);

        // Stop, then Reset, then unprepare, in that order and only in that order.
        // UnprepareHeader on a buffer the driver still owns blocks until the buffer comes
        // back, which it never will once the thread has stopped re-queueing them; Reset
        // hands the queue over so unprepare returns instead of hanging the shutdown of a
        // process the renderer is about to kill anyway.
        try { WaveIn.Stop(_handle); } catch { /* the device may already be gone */ }
        try { WaveIn.Reset(_handle); } catch { }

        for (int i = 0; i < BufferCount; i++)
        {
            try { WaveIn.Unprepare(_handle, _headers + i * WaveIn.HeaderSize); } catch { }
        }

        try { WaveIn.Close(_handle); } catch { }
        if (_arena != IntPtr.Zero) Marshal.FreeHGlobal(_arena);

        _thread = null;
    }
}
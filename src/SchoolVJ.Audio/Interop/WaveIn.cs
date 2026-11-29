using System.Runtime.InteropServices;

namespace SchoolVJ.Audio.Interop;

// The legacy Windows recording stack, "winmm".
//
// Why it exists, with the measurement that forced it: on the machine this was written
// on, every WASAPI capture dies at IAudioClient::Initialize with an access violation
// (0xC0000005) inside AUDIOSES.dll - on all 24 endpoints, in shared and exclusive mode,
// with period 0, 10000 and 100000, with and without AUDCLNT_STREAMFLAGS_LOOPBACK, and
// with a null, a zeroed and a correct session configuration. IAudioMeterInformation is
// refused outright with E_NOINTERFACE, so there is no peak-meter fallback either.
//
// The winmm stack in the same process, same machine, same moment: waveInOpen succeeds on
// device 0 ("Microphone (Realtek(R) Audio)") and the driver fills our buffer with
// samples. It is a different stack with a different driver, so one being broken says
// nothing about the other - which is the entire argument for keeping both.
//
// What winmm cannot do is loopback. It is a recording API: it has no way to be handed
// the playback mix, because it predates the idea. The mix is reachable only through a
// recording endpoint that Windows exposes as such, and on this machine the one that
// carries it ("Stereo Mix") is disabled in the Sound dialog and invisible to winmm.
// That is a user setting, not a fault, and the failure message says so by name.

/// <summary>One recording device as the legacy stack reports it.</summary>
/// <param name="Id">
/// Device number for <c>waveInOpen</c>. Not stable across reboots and not unique across
/// stacks, which is why it is never persisted and never shown to an operator as a choice.
/// </param>
/// <param name="Name">The driver's own name for it, for the panel and the log.</param>
/// <param name="Channels">Maximum channels the driver advertises.</param>
/// <param name="SupportsAnyRate">
/// True when the driver advertises no fixed rate (<c>dwRate == 0</c>), which is the
/// common case and means Windows resamples for us rather than refusing the format.
/// </param>
public readonly record struct WaveInDevice(uint Id, string Name, ushort Channels, bool SupportsAnyRate);

/// <summary>
/// Names that identify a recording endpoint carrying the playback mix rather than a room.
///
/// </summary>
/// <remarks>
/// Not a filter on quality or level - on naming only, because that is what a driver
/// reliably tells us. Matched case-insensitively as substrings, so "Stereo Mix
/// (Realtek(R) Audio)" and "VB-Audio Virtual Cable Output" both land, and a device
/// named in German ("Wiedergabe-Mitschnitt") is simply not recognised, which costs the
/// operator system-audio capture and nothing else: microphone capture is unaffected.
/// </remarks>
public static class MixDeviceNames
{
    private static readonly string[] Markers =
    {
        "stereo mix",
        "wave out mix",
        "wav out",
        "loopback",
        "what you hear",
        "what u hear",
        "cable output",
        "vb-audio",
        "lyrec",
        "monitor",
    };

    public static bool IsMixDevice(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;

        foreach (var marker in Markers)
        {
            if (name.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }
}

/// <summary>
/// <c>WAVEFORMATEX</c> exactly as winmm declares it: eighteen bytes, no extensions.
///
/// </summary>
/// <remarks>
/// <para>This is deliberately not the WASAPI <c>WaveFormatEx</c> in <c>Wasapi.cs</c>.
/// That struct carries the extensible-format tail - the channel mask, the subtype GUID,
/// the valid-bits-per-sample - because WASAPI endpoints hand those back. winmm reads a
/// flat eighteen-byte header and nothing more, and a struct with extra bytes in the
/// middle of it hands the driver a <c>WAVEFORMATEXTENSIBLE</c> where it asked for plain
/// PCM. The driver then either rejects it or, worse, accepts it and interprets the
/// format tag differently, which shows up as noise rather than as an error.</para>
///
/// <para>So: separate struct, own layout, no sharing. <c>cbSize</c> is written as zero
/// because winmm requires it for PCM and a garbage value is read as a non-PCM tag.</para>
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
public struct WinMmWaveFormat
{
    public ushort FormatTag;
    public ushort Channels;
    public uint SamplesPerSec;
    public uint AvgBytesPerSec;
    public ushort BlockAlign;
    public ushort BitsPerSample;
    public ushort CbSize;

    public const ushort WaveFormatPcm = 1;

    /// <summary>Fills in the three fields a format is only valid once they are derived.</summary>
    /// <remarks>
    /// <c>nBlockAlign</c> and <c>nAvgBytesPerSec</c> are not optional bookkeeping in this
    /// API. The driver trusts both: it sizes its internal transfer from them and does not
    /// recompute from the rate and the bit depth. Leaving them zero is how a "successful"
    /// open turns into a device that delivers nothing at all.
    /// </remarks>
    public static WinMmWaveFormat Pcm(uint samplesPerSec, ushort channels, ushort bitsPerSample)
    {
        ushort blockAlign = (ushort)(channels * (bitsPerSample / 8));
        return new WinMmWaveFormat
        {
            FormatTag = WaveFormatPcm,
            Channels = channels,
            SamplesPerSec = samplesPerSec,
            BitsPerSample = bitsPerSample,
            BlockAlign = blockAlign,
            AvgBytesPerSec = samplesPerSec * blockAlign,
            CbSize = 0,
        };
    }

    /// <summary>Bytes one frame takes: all channels, not one sample.</summary>
    public int FrameBytes => Channels * (BitsPerSample / 8);

    /// <summary>One line for the log, naming the format and the backend.</summary>
    public string Describe() =>
        $"PCM {SamplesPerSec} Hz {(Channels == 1 ? "mono" : Channels == 2 ? "stereo" : Channels + "-channel")} {BitsPerSample}-bit (winmm)";
}

/// <summary>
/// <c>WAVEHDR</c>: the driver's own view of one buffer, as a field layout.
/// </summary>
/// <remarks>
/// <para>Declared so its offsets can be measured at run time and used to read and write
/// an unmanaged header block directly. It is never passed by <c>ref</c>, and that is the
/// whole point: a P/Invoke marshals a <c>ref</c> struct into a temporary unmanaged block
/// for the duration of the call and copies it back afterwards, so a driver handed a
/// marshalled header updates memory this process does not own. Polling that copy for
/// <c>WHDR_DONE</c> would read whatever the last call left behind - forever zero - and
/// capture would look like it opened correctly and delivered no audio, ever.</para>
///
/// <para>The offsets are platform-width dependent (48 bytes on x64, 32 on x86), so they
/// are computed from this declaration rather than written down. A header read at the
/// wrong offset is not an error; it is a plausible number meaning something else.</para>
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
public struct WinMmWaveHeader
{
    public IntPtr Data;
    public uint BufferLength;
    public uint BytesRecorded;
    public IntPtr User;
    public uint Flags;
    public uint Loops;
    public IntPtr Next;
    public IntPtr Reserved;
}

/// <summary>winmm recording entry points, and nothing else.</summary>
public static class WaveIn
{
    /// <summary>"Give me the default recording device" rather than a number.</summary>
    public const uint WaveMapper = 0xFFFFFFFF;

    /// <summary>No callback: this handle is polled, not pumped.</summary>
    public const uint CallbackNull = 0x00000000;

    /// <summary>The driver filled this buffer.</summary>
    public const uint WhdrDone = 0x00000001;

    /// <summary>The header is prepared and may be handed to the driver.</summary>
    public const uint WhdrPrepared = 0x00000002;

    /// <summary>The driver has the buffer and will fill it.</summary>
    public const uint WhdrInQueue = 0x00000004;

    // Offsets into an unmanaged WAVEHDR, measured from the declaration above.
    public static readonly int HeaderSize = System.Runtime.InteropServices.Marshal.SizeOf<WinMmWaveHeader>();
    public static readonly int DataOffset = OffsetOf<WinMmWaveHeader>(nameof(WinMmWaveHeader.Data));
    public static readonly int BufferLengthOffset = OffsetOf<WinMmWaveHeader>(nameof(WinMmWaveHeader.BufferLength));
    public static readonly int BytesRecordedOffset = OffsetOf<WinMmWaveHeader>(nameof(WinMmWaveHeader.BytesRecorded));
    public static readonly int FlagsOffset = OffsetOf<WinMmWaveHeader>(nameof(WinMmWaveHeader.Flags));

    /// <summary>Byte offset of a field in a sequential struct, per runtime layout rules.</summary>
    private static int OffsetOf<T>(string field)
    {
        int i = Marshal.OffsetOf<T>(field).ToInt32();
        if (i < 0)
        {
            throw new InvalidOperationException($"winmm header has no field named {field}");
        }

        return i;
    }

    /// <summary>How many recording devices the legacy stack can see.</summary>
    /// <remarks>
    /// <b>Zero is a real answer, not an error.</b> Windows hides disabled devices, and
    /// "Stereo Mix" ships disabled. A machine whose only recording device is a disabled
    /// one reports zero here and still has a perfectly good WASAPI microphone - which is
    /// exactly why the two backends coexist instead of one replacing the other.
    /// </remarks>
    public static uint DeviceCount() => waveInGetNumDevs();

    /// <summary>Reads one device's name and limits.</summary>
    public static WaveInDevice Device(uint id)
    {
        int hr = waveInGetDevCapsW(id, out var caps, (uint)Marshal.SizeOf<WaveInCaps>());
        return new WaveInDevice(
            id,
            hr == 0 ? caps.Name : $"recording device {id}",
            caps.Channels,
            caps.Rate == 0);
    }

    /// <summary>Every recording device winmm can see.</summary>
    public static IReadOnlyList<WaveInDevice> Devices()
    {
        uint count = waveInGetNumDevs();
        var list = new List<WaveInDevice>((int)count);

        for (uint i = 0; i < count; i++)
        {
            list.Add(Device(i));
        }

        return list;
    }

    /// <summary>
    /// Opens a recording device in the requested format.
    /// </summary>
    /// <returns>
    /// The driver handle, or zero with <paramref name="reason"/> set to what the driver
    /// said. Windows returns 4 (MMSYSERR_BADFORMAT) for "no", which is the expected
    /// answer on the first try of a rate the hardware does not do - so the caller is
    /// expected to try another, not to give up.
    /// </returns>
    public static IntPtr Open(uint deviceId, ref WinMmWaveFormat format, out string reason)
    {
        int hr = waveInOpen(out var handle, deviceId, ref format, IntPtr.Zero, IntPtr.Zero, CallbackNull);
        if (hr == 0 && handle != IntPtr.Zero)
        {
            reason = "";
            return handle;
        }

        handle = IntPtr.Zero;
        reason = $"the recording device refused {format.SamplesPerSec} Hz: {Describe(hr)}";
        return IntPtr.Zero;
    }

    /// <summary>
    /// Prepares a header. <paramref name="header"/> is an address, not a struct, and has
    /// to stay at that address for the life of the buffer: the driver writes its flags
    /// there, and a copy would never come back.
    /// </summary>
    public static int Prepare(IntPtr handle, IntPtr header) =>
        waveInPrepareHeader(handle, header, (uint)HeaderSize);

    /// <summary>Hands a prepared buffer to the driver.</summary>
    public static int AddBuffer(IntPtr handle, IntPtr header) =>
        waveInAddBuffer(handle, header, (uint)HeaderSize);

    public static int Start(IntPtr handle) => waveInStart(handle);
    public static int Stop(IntPtr handle) => waveInStop(handle);

    /// <summary>Drains the queue. Required before unprepare, or unprepare blocks forever.</summary>
    public static int Reset(IntPtr handle) => waveInReset(handle);

    public static int Unprepare(IntPtr handle, IntPtr header) =>
        waveInUnprepareHeader(handle, header, (uint)HeaderSize);

    public static int Close(IntPtr handle) => waveInClose(handle);

    /// <summary>
    /// A winmm return code in words.
    /// </summary>
    /// <remarks>
    /// The four that matter when opening are named individually. The rest collapse to
    /// the code, because a number in a log is worth more than an invented description of
    /// an MMSYSERR constant nobody has looked up.
    /// </remarks>
    public static string Describe(int code) => code switch
    {
        0 => "ok",
        4 => "the device does not support that format (MMSYSERR_BADFORMAT)",
        5 => "the device is already in use (MMSYSERR_ALLOCATED)",
        6 => "the device is still playing or recording (MMSYSERR_STILLPLAYING)",
        8 => "no recording device present (MMSYSERR_NODRIVER)",
        _ => $"winmm error {code}",
    };

    [DllImport("winmm.dll")]
    private static extern uint waveInGetNumDevs();

    [DllImport("winmm.dll", EntryPoint = "waveInGetDevCapsW", CharSet = CharSet.Unicode)]
    private static extern int waveInGetDevCapsW(uint deviceId, out WaveInCaps caps, uint size);

    [DllImport("winmm.dll", EntryPoint = "waveInOpen", CharSet = CharSet.Unicode)]
    private static extern int waveInOpen(
        out IntPtr handle, uint deviceId, ref WinMmWaveFormat format,
        IntPtr callback, IntPtr instance, uint flags);

    [DllImport("winmm.dll", EntryPoint = "waveInPrepareHeader")]
    private static extern int waveInPrepareHeader(IntPtr handle, IntPtr header, uint size);

    [DllImport("winmm.dll", EntryPoint = "waveInAddBuffer")]
    private static extern int waveInAddBuffer(IntPtr handle, IntPtr header, uint size);

    [DllImport("winmm.dll", EntryPoint = "waveInStart")]
    private static extern int waveInStart(IntPtr handle);

    [DllImport("winmm.dll", EntryPoint = "waveInStop")]
    private static extern int waveInStop(IntPtr handle);

    [DllImport("winmm.dll", EntryPoint = "waveInReset")]
    private static extern int waveInReset(IntPtr handle);

    [DllImport("winmm.dll", EntryPoint = "waveInUnprepareHeader")]
    private static extern int waveInUnprepareHeader(IntPtr handle, IntPtr header, uint size);

    [DllImport("winmm.dll", EntryPoint = "waveInClose")]
    private static extern int waveInClose(IntPtr handle);

    /// <summary>
    /// <c>WAVEINCAPS</c> as the driver fills it in. Wide characters, because the Unicode
    /// entry point is the only one that gets device names back as text.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WaveInCaps
    {
        public ushort Mid;
        public ushort Pid;
        public uint DriverVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Name;

        public uint Formats;
        public ushort Channels;
        public ushort Reserved;
        public uint Rate;
    }
}
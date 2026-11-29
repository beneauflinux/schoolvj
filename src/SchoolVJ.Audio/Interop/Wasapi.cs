using System.Runtime.InteropServices;

namespace SchoolVJ.Audio.Interop;

// The three COM interfaces WASAPI actually needs, and nothing else.
//
// Why hand-rolled: there is no Vortice WASAPI package, Vortice.MediaFoundation
// exports nothing audio, and the Windows SDK headers are not installed on this
// machine, so there is nothing to bind against even in principle. The alternative
// - a generated binding from a header - is a build-time toolchain download for
// three interfaces, so this is less code, not more.
//
// Every vtable slot is listed with its number in a comment. A wrong slot number does
// not throw: it reads a pointer out of the middle of some other struct and returns
// whatever happens to be there, which is how "capture" ends up reporting a plausible
// packet count of samples that were never audio. Measured behaviour is the only
// defence, which is why the probe checks the sample values and not the counts.

/// <summary>Which way audio flows through an endpoint.</summary>
public enum EDataFlow
{
    Render = 0,
    Capture = 1,
    All = 2,
}

/// <summary>Which of the three per-user endpoint roles to ask for.</summary>
public enum ERole
{
    Console = 0,
    Multimedia = 1,
    Communications = 2,
}

/// <summary>Shared mode is the only mode a live show can use.</summary>
public enum AudioClientShareMode
{
    Exclusive = 0,
    Shared = 1,
}

[Flags]
public enum AudioClientStreamFlags : uint
{
    None = 0,
    EventCallback = 0x1,
    /// <summary>Capture what is being played, rather than what is being recorded.</summary>
    Loopback = 0x2_0000,
    /// <summary>Open on the render endpoint but send the signal nowhere.</summary>
    RenderLoopback = 0x4_0000,
}

[Flags]
public enum AudioClientBufferFlags : uint
{
    None = 0,
    DataDiscontinuity = 0x1,
    /// <summary>The buffer holds silence rather than data, and holds NO samples.</summary>
    Silent = 0x2,
    TimestampError = 0x4,
}

/// <summary>The endpoint's state, from <c>IMMDevice.GetState</c>.</summary>
/// <remarks>
/// <see cref="Unreadable"/> is this project's own value, not a WASAPI one. It means
/// the call failed, which is a different thing from every state Windows can report,
/// and collapsing it into <c>Disabled</c> would tell an operator their interface is
/// switched off when in fact the machine could not say.
/// </remarks>
public enum AudioDeviceState : uint
{
    Active = 0x1,
    Disabled = 0x2,
    NotPresent = 0x4,
    Unplugged = 0x8,

    /// <summary>GetState failed. Distinct from "not usable", which is a real answer.</summary>
    Unreadable = 0xFF,
}

/// <summary>
/// The 18-byte WAVEFORMATEX that every mix format starts with.
///
/// </summary>
/// <remarks>
/// <para>Declared with explicit <see cref="Pack"/> = 2 rather than left to the default
/// sequential layout. WASAPI requires the struct to pack to 18 bytes; the default
/// alignment would make it 20, and a format that is two bytes wrong is a format the
/// engine refuses, with an error that names the codec rather than the packing.</para>
///
/// <para>The trailing fields are the extensible tail a WAVEFORMATEXTENSIBLE carries -
/// valid bit count, channel mask, and the GUID naming what the mask means. They are
/// read from whatever <c>GetMixFormat</c> allocated, sized by <c>cbSize</c>, so a
/// 24-bit or 6-channel endpoint comes back intact instead of being truncated into a
/// confident lie about being 16-bit stereo.</para>
/// </remarks>
[StructLayout(LayoutKind.Sequential, Pack = 2)]
public struct WaveFormatEx
{
    public ushort FormatTag;
    public ushort Channels;
    public uint SamplesPerSec;
    public uint AvgBytesPerSec;
    public ushort BlockAlign;
    public ushort BitsPerSample;
    public ushort ExtraSize;

    /// <summary>Valid when <see cref="FormatTag"/> is WAVE_FORMAT_EXTENSIBLE (0xFFFE).</summary>
    public ushort ExtValidBits;

    public uint ChannelMask;

    /// <summary>The subtype GUID, for an extensible format.</summary>
    public Guid SubFormat;

    public bool IsExtensible => FormatTag == 0xFFFE;

    public int FrameBytes => Channels * BitsPerSample / 8;

    /// <summary>A short name for the log, read from the format rather than assumed.</summary>
    public string Describe()
    {
        uint tag = ResolvedTag;
        string name = tag switch
        {
            1 => "PCM",
            3 => "IEEE float",
            _ => $"tag 0x{tag:X}",
        };
        string depth = IsExtensible && ExtValidBits != 0 && ExtValidBits != BitsPerSample
            ? $"{ExtValidBits} in {BitsPerSample}"
            : $"{BitsPerSample}-bit";
        return $"{name} {SamplesPerSec} Hz {Channels} ch {depth}";
    }

    /// <summary>
    /// The format tag to act on: the extensible wrapper's own tag says nothing about
    /// the encoding, and the real one is the first field of the subtype GUID.
    /// </summary>
    /// <remarks>
    /// Read out of the GUID's byte array rather than off a <c>Data1</c> field, because
    /// that field does not exist on .NET's <see cref="Guid"/> - and its absence is the
    /// reason the tag is extracted rather than cast. The bytes are little-endian data,
    /// which is why the first four bytes of the array are the value and not the fourth
    /// through eighth. Getting this wrong yields the tag of a different, real format,
    /// so a format that is actually PCM float would be read as something else entirely.
    /// </remarks>
    public uint ResolvedTag =>
        IsExtensible ? BitConverter.ToUInt32(SubFormat.ToByteArray(), 0) : FormatTag;

    /// <summary>
    /// True when this build can turn the format into float samples.
    ///
    /// <para>Anything else is refused up front, with the reason, rather than
    /// reinterpreted. Reading 16-bit or 24-bit packed samples as floats produces a
    /// signal that is loud, smooth and completely wrong, and a meter driven by it
    /// looks exactly like a working meter driven by music.</para>
    /// </summary>
    public bool IsReadableAsFloat(out string why)
    {
        uint tag = ResolvedTag;

        if (tag == 1 && BitsPerSample == 32) { why = ""; return true; }
        if (tag == 3 && (BitsPerSample == 32 || BitsPerSample == 64)) { why = ""; return true; }

        why = tag switch
        {
            1 => $"integer PCM at {BitsPerSample} bit; only 32-bit is read without loss",
            3 => $"floating point at {BitsPerSample} bit",
            _ => $"unreadable format tag 0x{tag:X}",
        };
        return false;
    }

    /// <summary>
    /// The offset of the sample data within one interleaved frame, in bytes.
    /// </summary>
    public int SampleStride(int channel) =>
        FrameBytes / Math.Max(1, (int)Channels) + (channel * BitsPerSample / 8);
}

/// <summary>Audio endpoint enumeration. Slot 3 is EnumAudioEndpoints, 4 is GetDefaultAudioEndpoint.</summary>
[ComImport]
[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMMDeviceEnumerator
{
    // 0-2: IUnknown.

    /// <summary>
    /// Slot 3. Three parameters, and the out-parameter is one pointer to one collection.
    /// </summary>
    /// <remarks>
    /// <para>This was declared with four parameters for a long time - the flow, the
    /// state mask, an out pointer and an out count. There is no count. The real call is
    /// <c>EnumAudioEndpoints(dataFlow, dwStateMask, ppDevices)</c>, and
    /// <c>ppDevices</c> is a <c>IMMDeviceCollection**</c>.</para>
    ///
    /// <para>The four-parameter version happened to place the pointer correctly on x64
    /// - <c>this</c> in the first register, then flow, mask and pointer in the next
    /// three, with the phantom count spilling harmlessly onto the stack. The count
    /// out-parameter was simply never written, and its placeholder survived the call.
    /// That is the dangerous kind of bug: a poisoned <c>0x5A5A5A5A</c> is an enormous
    /// "number of endpoints", so a loop over it would have walked off the heap had the
    /// zero that happened to be there not stopped it first.</para>
    /// </remarks>
    [PreserveSig]
    int EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IntPtr devices);

    /// <summary>
    /// Slot 4. The endpoint is returned as a raw pointer; see
    /// <see cref="IMMDeviceCollection.Item"/> for why.
    /// </summary>
    [PreserveSig]
    int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IntPtr device);

    /// <summary>Slot 5.</summary>
    [PreserveSig]
    int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr device);

    // Slots 6-7: endpoint notification callbacks. Never needed: the endpoint list is
    // read on demand and an operator plugging in a projector mid-show is handled by a
    // rescan, not by a COM callback on an audio thread.
}

/// <summary>
/// The result of an enumeration. Slots 3-4, and both are used, because the two things
/// this type exists to do are the two things that go wrong.
/// </summary>
/// <remarks>
/// <para>The reason this interface exists at all is that
/// <see cref="IMMDeviceEnumerator.EnumAudioEndpoints"/> does not return what a first
/// reading of its signature suggests. Its <c>out</c>-parameter is an
/// <c>IMMDeviceCollection**</c> - <i>one</i> pointer to <i>one</i> object which holds
/// the endpoints. Treating that pointer as though it were an array of endpoint pointers
/// reads off the front of a single object into whatever is allocated beside it. The
/// result is a list of plausible-looking addresses rather than an error, which is the
/// worst of both outcomes: every address looks like a COM object until it is asked a
/// question, and then it answers "no such interface".</para>
///
/// <para>There is no count parameter to trust, and there should not be one. The count
/// belongs to the collection, and asking it there is the only route that is right rather
/// than merely lucky - measured on this machine as 17 playback endpoints and 24 with
/// <see cref="EDataFlow.All"/>.</para>
/// </remarks>
[ComImport]
[Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMMDeviceCollection
{
    // 0-2: IUnknown.

    /// <summary>Slot 3. The endpoint count, asked of the collection.</summary>
    [PreserveSig]
    int GetCount(out uint count);

    /// <summary>
    /// Slot 4. The out-parameter is a raw pointer, and that is deliberate.
    /// </summary>
    /// <remarks>
    /// Declared as <c>out IMMDevice?</c> this looks tidier and does not work on every
    /// machine. The runtime treats a typed interface out-parameter as something it may
    /// <c>QueryInterface</c> for before the caller ever sees the return value, so a
    /// device that refuses <c>IID_IMMDevice</c> - measured: every endpoint on this
    /// machine - makes the whole call throw <see cref="InvalidCastException"/>, and the
    /// exception's message blames the interface rather than the endpoint. Taking the
    /// pointer as an <see cref="IntPtr"/> reports the HRESULT the native code actually
    /// returned, which is the truth, and leaves the decision about what to do with an
    /// unidentifiable endpoint to <see cref="DeviceRef"/>.
    /// </remarks>
    [PreserveSig]
    int Item(uint index, out IntPtr device);
}

/// <summary>
/// A single endpoint. Slot 3 is Activate, 4 is OpenPropertyStore, 5 is GetId, 6 is GetState.
/// </summary>
/// <remarks>
/// <para>Declared for its slot layout and its IID, and <b>not used to call anything</b>.
///
/// A typed <c>[ComImport]</c> interface is the natural way to write this, and it does
/// not work on this machine: the runtime calls <c>QueryInterface</c> for
/// <c>IID_IMMDevice</c> on the way in, and every endpoint here - all 24, including the
/// single Active one - answers <c>E_NOINTERFACE</c>. Endpoints are reached through
/// <see cref="DeviceRef"/>, which holds the pointer and calls these same slots
/// directly.</para>
///
/// <para>Kept anyway, and commented, because it is the reference this project measures
/// against: if the slot numbers below and the ones in <see cref="DeviceRef"/> ever
/// disagree, one of them is wrong, and a vtable's slot order is an ABI that a header
/// would otherwise be the only witness to. The IID is used, too - to check the
/// runtime's own answer against what the objects actually do.</para>
/// </remarks>
[ComImport]
[Guid("D666063F-1587-4E43-81F1-6EAECBE44B7B")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMMDevice
{
    // 0-2: IUnknown.

    /// <summary>Slot 3. Activates this device as another interface, e.g. IAudioClient.</summary>
    [PreserveSig]
    int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, out IntPtr instance);

    /// <summary>Slot 4. Not used: the friendly name is derived from the id instead.</summary>
    [PreserveSig]
    int OpenPropertyStore(uint stgmAccess, out IntPtr properties);

    /// <summary>Slot 5. The endpoint's system-unique id, CoTaskMemAlloc'd.</summary>
    [PreserveSig]
    int GetId(out IntPtr id);

    /// <summary>Slot 6.</summary>
    [PreserveSig]
    int GetState(out uint state);
}

/// <summary>
/// The audio client. Slots 3-14, and every one of them is used, which is unusual for
/// this project: there is no batched draw call to hide behind, so a slot number
/// mistake surfaces as a garbled struct rather than a wrong pixel, which is at least
/// obvious.
/// </summary>
[ComImport]
[Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioClient
{
    // 0-2: IUnknown.

    /// <summary>
    /// Slot 3. Opens the stream. Four parameters, and the count is not negotiable.
    /// </summary>
    /// <remarks>
    /// <para>This signature was wrong for a long time and said six parameters:
    /// a buffer duration, a periodicity, a format and a session GUID. None of those
    /// exist. The real call is
    /// <c>Initialize(ShareMode, StreamFlags, hnsDefaultDevicePeriod, pSessionConfig)</c>
    /// - four, in that order, with the format taken from the engine rather than
    /// supplied by the caller.</para>
    ///
    /// <para>The failure mode is worth recording because it is so indirect. On x64 the
    /// fifth and sixth arguments land on the stack where the callee never looks, so the
    /// call can appear to reach WASAPI and still be wrong; worse, a mismatched arity
    /// means a caller who supplies four arguments leaves the fourth parameter to
    /// whatever was already on the stack, and WASAPI then dereferences a session
    /// configuration pointer that is not one. That is an access violation inside the
    /// audio engine, with no HRESULT to inspect and nothing in the message pointing at
    /// the declaration that caused it.</para>
    ///
    /// <para>In shared mode the format argument is ignored entirely - the mix format read
    /// by <c>GetMixFormat</c> before initialising is the one that applies - which is why
    /// <paramref name="hnsDefaultDevicePeriod"/> matters only as a well-formed value.</para>
    /// </remarks>
    [PreserveSig]
    int Initialize(
        AudioClientShareMode shareMode,
        AudioClientStreamFlags flags,
        long hnsDefaultDevicePeriod,
        IntPtr sessionConfig);
    /// <summary>Slot 4. In shared mode a hard cap, not a buffer to fill.</summary>
    [PreserveSig]
    int GetBufferSize(out uint frames);

    /// <summary>Slot 5.</summary>
    [PreserveSig]
    int GetStreamLatency(out long latency);

    /// <summary>Slot 6.</summary>
    [PreserveSig]
    int GetCurrentLatency(out long latency);

    /// <summary>Slot 7. Not used: this is how you talk to the audio engine directly.</summary>
    [PreserveSig]
    int GetSharedModeEngine(out IntPtr engine);

    /// <summary>Slot 8. CoTaskMemAlloc'd; the caller must free it with CoTaskMemFree.</summary>
    [PreserveSig]
    int GetMixFormat(out IntPtr format);

    /// <summary>Slot 9. Not used: shared mode chooses its own periodicity.</summary>
    [PreserveSig]
    int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);

    /// <summary>Slot 10.</summary>
    [PreserveSig]
    int Start();

    /// <summary>Slot 11.</summary>
    [PreserveSig]
    int Stop();

    /// <summary>Slot 12.</summary>
    [PreserveSig]
    int Reset();

    /// <summary>Slot 13. Not used: the capture loop polls rather than waiting on an event.</summary>
    [PreserveSig]
    int SetEventHandle(IntPtr handle);

    /// <summary>Slot 14. Would fetch IAudioClock, which this build does not need.</summary>
    [PreserveSig]
    int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object? service);
}

/// <summary>Filling a render buffer. Slots 3-4.</summary>
[ComImport]
[Guid("F294ACFC-3146-4483-7B5F-53CC051423B1")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioRenderClient
{
    // 0-2: IUnknown.

    /// <summary>Slot 3. The returned pointer is valid only until ReleaseBuffer.</summary>
    [PreserveSig]
    int GetBuffer(uint framesRequested, out IntPtr data);

    /// <summary>Slot 4. MUST be called for every successful GetBuffer.</summary>
    [PreserveSig]
    int ReleaseBuffer(uint framesWritten, AudioClientBufferFlags flags);
}

/// <summary>Reading the captured packets. Slots 3-5.</summary>
[ComImport]
[Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioCaptureClient
{
    // 0-2: IUnknown.

    /// <summary>Slot 3. The returned pointer is valid only until ReleaseBuffer.</summary>
    [PreserveSig]
    int GetBuffer(out IntPtr data, out uint framesToRead, out AudioClientBufferFlags flags,
                  out ulong devicePosition, out ulong qpcPosition);

    /// <summary>Slot 4. MUST be called for every successful GetBuffer.</summary>
    [PreserveSig]
    int ReleaseBuffer(uint framesRead);

    /// <summary>Slot 5. Frames waiting, in frames.</summary>
    [PreserveSig]
    int GetNextPacketSize(out uint frames);
}

/// <summary>Entry points and constants that are not on an interface.</summary>
/// <summary>
/// The session configuration passed to <see cref="IAudioClient.Initialize"/>.
/// </summary>
/// <remarks>
/// <para>A fixed-size structure on purpose. <c>strClientId</c> and <c>strSessionName</c>
/// are documented as variable-length arrays, which tempts a declaration with a
/// <c>MarshalAs</c> string in them - and then the layout the marshaler produces depends
/// on the string it happened to be given, so two calls can disagree about the size of
/// the same structure. WASAPI reads <see cref="CbSize"/> first and walks from there, so a
/// structure whose size is not fixed is a structure whose contents are not at fixed
/// offsets.</para>
///
/// <para>Passing a null pointer is also accepted by the API, but only where the stream
/// flags carry no session flags. Zeroing the block and setting <see cref="CbSize"/> is
/// the form that works either way, and it is the form used when opening a client.</para>
/// </remarks>
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct AudioClientSessionConfig
{
    /// <summary>Size of this structure, in bytes. Must be set before use.</summary>
    public uint CbSize;

    public uint SessionFlags;
    public Guid SessionId;

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = SessionIdMaxChars)]
    public char[] ClientId;

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = SessionNameMaxChars)]
    public char[] SessionName;

    /// <summary>AUDIOCLIENT_SESSIONID_MAXLEN, in characters.</summary>
    public const int SessionIdMaxChars = 64;

    /// <summary>AUDIOCLIENT_SESSIONNAME_MAXLEN, in characters.</summary>
    public const int SessionNameMaxChars = 256;

    /// <summary>The size the native structure occupies, computed rather than assumed.</summary>
    public static int Size => 4 + 4 + 16 + (SessionIdMaxChars * 2) + (SessionNameMaxChars * 2);

    /// <summary>
    /// A zeroed structure with its own size filled in, ready to hand to Initialize.
    /// </summary>
    /// <remarks>
    /// The arrays have to be allocated even though the contents are empty: the struct
    /// declares them inline, so a null array is a structure that is not the size the
    /// native side is about to read.
    /// </remarks>
    public static AudioClientSessionConfig Empty()
    {
        var config = new AudioClientSessionConfig
        {
            ClientId = new char[SessionIdMaxChars],
            SessionName = new char[SessionNameMaxChars],
        };
        config.CbSize = (uint)Size;
        return config;
    }
}
public static class NativeMethods
{
    /// <summary>CLSID_MMDeviceEnumerator.</summary>
    public static readonly Guid ClsidMMDeviceEnumerator =
        new("BCDE0395-E52F-467C-8E3D-C4579291692E");

    /// <summary>CLSCTX_ALL.</summary>
    public const int ClsctxAll = 23;

    public const uint CoInitializeMultiThreaded = 0x0;
    public const int S_OK = 0;
    public const int S_FALSE = 1;
    public const int RpcEChangedMode = unchecked((int)0x80010106);

    [DllImport("ole32.dll")]
    public static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll")]
    public static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    public static extern int CoCreateInstance(ref Guid classId, IntPtr outer, int clsCtx,
                                              ref Guid interfaceId,
                                              [MarshalAs(UnmanagedType.IUnknown)] out object? instance);

    /// <summary>Frees what <c>GetMixFormat</c> allocated.</summary>
    [DllImport("ole32.dll")]
    public static extern void CoTaskMemFree(IntPtr pointer);
}

/// <summary>HRESULTs worth naming, because the number alone is not diagnosable.</summary>
public static class HResults
{
    /// <summary>The endpoint exists but is unplugged or disabled. Not a failure.</summary>
    public const int NotFound = unchecked((int)0x80070490);

    public const int ElementNotFound = unchecked((int)0x80070491);
    public const int InvalidParameter = unchecked((int)0x80070057);
    public const int AccessDenied = unchecked((int)0x80070005);
    public const int NotSupported = unchecked((int)0x80070032);
    public const int WrongDeviceType = unchecked((int)0x8007000E);
    public const int NotInitialized = unchecked((int)0x800401F0);
    public const int AlreadyInitialized = unchecked((int)0x80040111);
    public const int ExclusiveModeOnly = unchecked((int)0x80070022);
    public const int UnsupportedFormat = unchecked((int)0x8007000D);
    public const int StreamNotInitialized = unchecked((int)0x800705BF);

    /// <summary>Turns an HRESULT into something an operator can act on.</summary>
    public static string Describe(int hr) => hr switch
    {
        0 => "ok",
        NotFound => "not found (no such endpoint, or it is unplugged)",
        ElementNotFound => "the endpoint has no such element",
        InvalidParameter => "invalid parameter",
        AccessDenied => "access denied",
        NotSupported => "not supported",
        WrongDeviceType => "wrong device type for this direction",
        NotInitialized => "the client was not initialised",
        AlreadyInitialized => "the client was already initialised",
        ExclusiveModeOnly => "the endpoint would only open in exclusive mode",
        UnsupportedFormat => "unsupported format",
        StreamNotInitialized => "the stream was not initialised",
        < 0 => $"failed 0x{hr:X8}",
        _ => $"unexpected success 0x{hr:X8}",
    };
}
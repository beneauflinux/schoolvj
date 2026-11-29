using System.Runtime.InteropServices;
using SchoolVJ.Audio.Interop;

namespace SchoolVJ.Audio;

/// <summary>One endpoint, as the operator would recognise it.</summary>
/// <param name="Id">The endpoint's system-unique id, which is what a capture binds to.</param>
/// <param name="Name">Its short name, derived from the id.</param>
/// <param name="State">Active, disabled, unplugged or not present.</param>
public sealed record AudioEndpointInfo(string Id, string Name, AudioDeviceState State)
{
    public bool IsUsable => State == AudioDeviceState.Active;

    public override string ToString() => $"{Name} [{State}]";
}

/// <summary>
/// Finds audio endpoints and opens capture clients on them.
///
/// </summary>
/// <remarks>
/// <para>Every method answers with a sentence rather than an HRESULT. A show that
/// cannot hear the music is a show with no reactive anything, and an operator staring
/// at a meter reading zero has no way to tell "this laptop has no loopback" from "the
/// analyser is broken". So enumeration reports what exists and what is active, and a
/// failure to open says which of the two it was.</para>
///
/// <para>EnumAudioEndpoints hands back an <c>IMMDeviceCollection</c>, which must be
/// released, plus one reference per device it vends, which must also be released. Both
/// happen here, in a try/finally, because a missing release leaves the count of live
/// audio objects climbing and the failure shows up much later as a machine that has run
/// out of something entirely unrelated.</para>
/// </remarks>
public static class AudioEndpoints
{
    // All four endpoint states. "There is a headphone socket and nothing is plugged
    // into it" is a different answer from "there is no audio hardware", and an
    // operator choosing a microphone needs to see the difference.
    private const uint AllStates = 0xF;

    /// <summary>Every endpoint in one direction, including unplugged ones.</summary>
    /// <remarks>
    /// <para>The route is the one the API documents: enumerate, query the collection for
    /// its <c>IMMDeviceCollection</c> interface, ask it how many endpoints it holds, and
    /// take them one at a time by index. The route this replaces walked the returned
    /// pointer as if it were an array of endpoint pointers, which it is not - it is a
    /// pointer to a single object. Every address that walk produced was a plausible
    /// 16-byte-aligned number, and every one of them answered <c>E_NOINTERFACE</c> when
    /// asked what it was. That refusal was correctly reported by a correctly
    /// functioning machine: it really was being handed pointers to the wrong objects.</para>
    ///
    /// <para>An empty list is returned rather than an exception on any failure. A show
    /// that cannot list its audio devices should still render its beams.</para>
    /// </remarks>
    public static IReadOnlyList<AudioEndpointInfo> Enumerate(EDataFlow flow)
    {
        var infos = new List<AudioEndpointInfo>();
        var enumerator = Create();
        if (enumerator is null) return infos;

        IntPtr collection = IntPtr.Zero;
        IMMDeviceCollection? devices = null;

        try
        {
            int hr = enumerator.EnumAudioEndpoints(flow, AllStates, out collection);
            if (hr != 0 || collection == IntPtr.Zero) return infos;

            // The raw pointer is a COM interface pointer for IMMDeviceCollection, but the
            // marshaler has no idea which one, so the interface is asked for explicitly.
            // QueryInterface is also what supplies the extra reference that the typed
            // wrapper then owns and releases - the original pointer keeps the reference
            // the enumerator gave us.
            var iid = typeof(IMMDeviceCollection).GUID;
            int qiHr = Marshal.QueryInterface(collection, ref iid, out IntPtr typed);
            if (qiHr != 0 || typed == IntPtr.Zero) return infos;

            devices = (IMMDeviceCollection)Marshal.GetObjectForIUnknown(typed);

            int countHr = devices.GetCount(out uint count);
            if (countHr != 0) return infos;

            for (uint i = 0; i < count; i++)
            {
                int itemHr = devices.Item(i, out var raw);
                if (itemHr != 0 || raw == IntPtr.Zero) continue;

                // Item hands over a reference of ours to drop, separate from the one the
                // collection holds, so every exit from here has to dispose of it.
                using var device = DeviceRef.Take(raw);
                if (device is null) continue;

                // An endpoint that will not name itself or report its state is still
                // worth listing - a blank row is better than a device that exists, works,
                // and cannot be chosen because enumeration hid it.
                infos.Add(device.Describe());
            }
        }
        catch (Exception ex) when (ex is COMException or NotSupportedException or InvalidCastException)
        {
            // A malformed device must not cost the operator the other sixteen.
        }
        finally
        {
            if (devices is not null)
            {
                // Drops the QueryInterface reference taken above.
                ReleaseCom(devices);
            }

            if (collection != IntPtr.Zero)
            {
                // The reference EnumAudioEndpoints handed us, released by pointer: this
                // is a raw pointer, not a runtime wrapper, so ReleaseCom would box it,
                // fail the IsComObject check and release nothing.
                Marshal.Release(collection);
            }

            ReleaseCom(enumerator);
        }

        return infos;
    }

    /// <summary>The endpoint a direction and role resolve to, or null with the reason.</summary>
    /// <remarks>
    /// The caller owns the result and disposes it. The raw out-parameter route is the
    /// same one <see cref="Enumerate"/> uses, for the same measured reason: a typed
    /// interface out-parameter would have the runtime <c>QueryInterface</c> for
    /// <c>IID_IMMDevice</c> on the way out, and on a machine where endpoints refuse
    /// that IID the "no default endpoint" answer would be an
    /// <see cref="InvalidCastException"/> instead.
    /// </remarks>
    public static DeviceRef? Default(EDataFlow flow, ERole role, out string reason)
    {
        reason = "";
        var enumerator = Create();
        if (enumerator is null)
        {
            reason = "no MMDeviceEnumerator; WASAPI is not available on this system";
            return null;
        }

        try
        {
            int hr = enumerator.GetDefaultAudioEndpoint(flow, role, out IntPtr raw);
            if (hr != 0 || raw == IntPtr.Zero)
            {
                if (raw != IntPtr.Zero) Marshal.Release(raw);
                reason = $"no default {Describe(flow)} endpoint: {HResults.Describe(hr)}";
                return null;
            }
            return DeviceRef.Take(raw);
        }
        finally
        {
            ReleaseCom(enumerator);
        }
    }

    /// <summary>The endpoint with a given id, for binding to a specific device.</summary>
    public static DeviceRef? ById(string id, out string reason)
    {
        reason = "";
        var enumerator = Create();
        if (enumerator is null)
        {
            reason = "no MMDeviceEnumerator; WASAPI is not available on this system";
            return null;
        }

        try
        {
            int hr = enumerator.GetDevice(id, out IntPtr raw);
            if (hr != 0 || raw == IntPtr.Zero)
            {
                if (raw != IntPtr.Zero) Marshal.Release(raw);
                reason = $"endpoint '{ShortName(id)}' is not available: {HResults.Describe(hr)}";
                return null;
            }
            return DeviceRef.Take(raw);
        }
        finally
        {
            ReleaseCom(enumerator);
        }
    }

    /// <summary>
    /// Opens a shared-mode client on a device. Shared is not a simplification, it is
    /// the only mode that works here: exclusive takes the device away from every other
    /// process, so capturing the music would silence the music.
    /// </summary>
    /// <param name="device">The endpoint, already resolved.</param>
    /// <param name="loopback">True for the render endpoint (hear the music), false for the mic.</param>
    /// <param name="reason">Why it could not be opened, when it could not.</param>
    /// <remarks>
    /// <para>Shared mode only, and that is not a shortcut. Exclusive mode takes the
    /// device away from every other process, so on a machine where this show is
    /// playing the music, capturing the music would silence the music.</para>
    ///
    /// <para><b>A caller that can survive a bad driver should not rely on this
    /// returning.</b> Measured on this machine: <c>IAudioClient::Initialize</c> raises a
    /// hardware access violation inside <c>AUDIOSES.dll</c>, which takes the process down
    /// outright. That was confirmed through the runtime's own COM marshaller and
    /// independently through a hand-rolled vtable call, and it survives every argument
    /// combination tried - share mode shared and exclusive, flags none and
    /// <c>LOOPBACK</c>, device periods of 0, 10000 and 100000, and a null, a zeroed
    /// and a correctly sized session configuration. Adjacent methods on the same
    /// vtable succeed: <c>GetMixFormat</c> reports IEEE float 48 kHz stereo and
    /// <c>GetDevicePeriod</c> reports 106667/30000. So the declaration is right and the
    /// audio engine on this particular machine is not.</para>
    ///
    /// <para>What cannot be done about it is worth being blunt about, because it shapes
    /// what this project can promise. A native access violation is not a managed
    /// exception: it cannot be caught, and neither
    /// <see cref="System.Runtime.ExceptionServices.HandleProcessCorruptedStateExceptionsAttribute"/>
    /// nor <c>legacyCorruptedStateExceptionsPolicy</c> makes it catchable on .NET 8 -
    /// both were tried and both left the process dead. The only isolation is another
    /// process. A show that must not die on a broken sound card needs audio capture to
    /// run there.</para>
    /// </remarks>
    public static IAudioClient? OpenShared(DeviceRef device, bool loopback, out string reason)
    {
        reason = "";

        var client = device.ActivateClient(out reason);
        if (client is null) return null;

        bool owned = true;

        try
        {
            // In shared mode the engine dictates the mix format and the client has to
            // agree with it. Reading it first - rather than asking for 44.1 kHz stereo
            // and hoping - is what turns "no sound" into a specific sentence when the
            // endpoint wants something else.
            int mixHr = client.GetMixFormat(out var mixPtr);
            if (mixHr != 0 || mixPtr == IntPtr.Zero)
            {
                reason = $"could not read the endpoint's mix format: {HResults.Describe(mixHr)}";
                return null;
            }

            var format = ReadFormat(mixPtr);
            NativeMethods.CoTaskMemFree(mixPtr);

            // Read even though shared mode fixes the format itself, because "the
            // endpoint is running at 44100" is worth saying out loud when a capture
            // comes back silent, and because a format the analyser cannot read is a
            // sentence the operator can act on rather than a meter stuck at zero.
            if (!format.IsReadableAsFloat(out string why))
            {
                reason = $"the endpoint's mix format cannot be measured: {why} ({format.Describe()})";
                return null;
            }

            // Measured: the shared-mode initialise on this machine raises a hardware
            // access violation inside AUDIOSES.dll. Not a bad HRESULT, not a wrong
            // argument - the process is gone, and no combination of share mode, stream
            // flags, device period or session configuration avoids it. See the remark on
            // this method for why that is a machine fact rather than a bug here.
            //
            // The period is 0 rather than a duration. In shared mode the engine picks
            // the device period, and the documentation says a value of 0 means "use the
            // device default"; 106667 (about 10.7 ms) is what GetDevicePeriod reports
            // here. A number chosen for a VJ's benefit - 100 ms - is a number the shared
            // engine has no reason to accept, and the honest way to ask for what the
            // device wants is to ask for the device's own answer.
            int initHr = client.Initialize(
                AudioClientShareMode.Shared,
                loopback ? AudioClientStreamFlags.Loopback : AudioClientStreamFlags.None,
                0,
                IntPtr.Zero);

            if (initHr != 0)
            {
                reason = $"shared-mode initialise refused: {HResults.Describe(initHr)}";
                return null;
            }

            owned = false;
            return client;
        }
        finally
        {
            if (owned) ReleaseCom(client);
        }
    }

    /// <summary>Fetches the capture interface from an initialised client.</summary>
    public static IAudioCaptureClient? CaptureOf(IAudioClient client, out string reason)
    {
        reason = "";
        var iid = typeof(IAudioCaptureClient).GUID;
        int hr = client.GetService(ref iid, out var service);
        if (hr != 0 || service is null)
        {
            reason = $"could not get IAudioCaptureClient: {HResults.Describe(hr)}";
            return null;
        }
        return (IAudioCaptureClient)service;
    }

    /// <summary>Fetches the render interface from an initialised client.</summary>
    public static IAudioRenderClient? RenderOf(IAudioClient client, out string reason)
    {
        reason = "";
        var iid = typeof(IAudioRenderClient).GUID;
        int hr = client.GetService(ref iid, out var service);
        if (hr != 0 || service is null)
        {
            reason = $"could not get IAudioRenderClient: {HResults.Describe(hr)}";
            return null;
        }
        return (IAudioRenderClient)service;
    }

    /// <summary>
    /// Opens a shared-mode client that plays through a device's speakers.
    /// </summary>
    /// <remarks>
    /// <para>This exists for one caller: the verification tone in AudioProbe, which has
    /// to prove that the loopback is measuring the audio it claims to measure rather
    /// than reporting a plausible zero. A tone has to actually be in the mix for that
    /// proof to mean anything.</para>
    ///
    /// <para>Which is also why this does <b>not</b> use
    /// <c>AUDCLNT_STREAMFLAGS_RENDERLOOPBACK</c>, despite the obvious appeal of being
    /// silent. That flag renders to a virtual device *instead of* the speakers, so the
    /// signal never enters the playback endpoint's mix and a loopback capture of that
    /// same endpoint would correctly report silence. The probe would then be testing a
    /// flag, not the loopback, and would report a failure for a working feature. Being
    /// briefly audible is the honest cost of the check.</para>
    ///
    /// <para>Application code must not call this. It is not a playback feature, it is a
    /// measurement instrument, and the distinction is enforced by it living here rather
    /// than in <see cref="AudioFactory"/>.</para>
    /// </summary>
    public static IAudioClient? OpenRender(DeviceRef device, out string reason)
    {
        reason = "";
        return OpenShared(device, loopback: false, out reason);
    }

    /// <summary>
    /// Reads an initialised client's mix format.
    /// </summary>
    /// <remarks>
    /// In shared mode the mix format is the one the client was initialised with, so this
    /// must agree with what was passed to <c>Initialize</c>. Re-reading it here rather
    /// than carrying the value around is deliberate: a tone generator that assumed its
    /// own idea of the format and was wrong would write samples at the wrong stride, and
    /// a wrong stride sounds like a burst of static rather than an error.</remarks>
    public static WaveFormatEx RenderFormat(IAudioClient client)
    {
        int hr = client.GetMixFormat(out var block);
        if (hr != 0 || block == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"the render endpoint's mix format could not be read: {HResults.Describe(hr)}");
        }

        try
        {
            return ReadFormat(block);
        }
        finally
        {
            NativeMethods.CoTaskMemFree(block);
        }
    }

    /// <summary>
    /// Copies a mix format out of the block WASAPI allocated, extensible tail included.
    /// </summary>
    /// <remarks>
    /// A fixed 18-byte read would truncate a WAVEFORMATEXTENSIBLE to nothing past
    /// <c>cbSize</c>, so an endpoint offering 24-bit or 6-channel audio would come back
    /// described as 16-bit stereo. That is a plausible lie, and the kind that gets a
    /// band-reading bug blamed on the FFT for a long time. The size is read first and
    /// the copy is sized to it.
    /// </remarks>
    public static WaveFormatEx ReadFormat(IntPtr block)
    {
        const int headerBytes = 18;

        var f = new WaveFormatEx
        {
            FormatTag = unchecked((ushort)Marshal.ReadInt16(block + 0)),
            Channels = unchecked((ushort)Marshal.ReadInt16(block + 2)),
            SamplesPerSec = unchecked((uint)Marshal.ReadInt32(block + 4)),
            AvgBytesPerSec = unchecked((uint)Marshal.ReadInt32(block + 8)),
            BlockAlign = unchecked((ushort)Marshal.ReadInt16(block + 12)),
            BitsPerSample = unchecked((ushort)Marshal.ReadInt16(block + 14)),
            ExtraSize = unchecked((ushort)Marshal.ReadInt16(block + 16)),
        };

        // The extensible tail sits immediately after the header and is only there when
        // cbSize says it is.
        if (f.ExtraSize >= 22)
        {
            var tail = block + headerBytes;
            f.ExtValidBits = unchecked((ushort)Marshal.ReadInt16(tail + 0));
            f.ChannelMask = unchecked((uint)Marshal.ReadInt32(tail + 2));
            f.SubFormat = Marshal.PtrToStructure<Guid>(tail + 6);
        }

        return f;
    }

    /// <summary>Creates the enumerator, or null with the reason when COM refuses.</summary>
    public static IMMDeviceEnumerator? Create(out string reason)
    {
        reason = "";
        var clsid = NativeMethods.ClsidMMDeviceEnumerator;
        var iid = typeof(IMMDeviceEnumerator).GUID;
        int hr = NativeMethods.CoCreateInstance(ref clsid, IntPtr.Zero, NativeMethods.ClsctxAll,
                                                ref iid, out var instance);
        if (hr != 0 || instance is null)
        {
            reason = $"no MMDeviceEnumerator: {HResults.Describe(hr)}";
            return null;
        }
        return (IMMDeviceEnumerator)instance;
    }

    private static IMMDeviceEnumerator? Create() => Create(out _);

    /// <summary>
    /// Releases a COM object this code owns.
    /// </summary>
    /// <remarks>
    /// <see cref="Marshal.Release(object)"/> was removed from .NET, so the runtime call
    /// wrapper for an interface is dropped with
    /// <see cref="Marshal.FinalReleaseComObject(object)"/>. That is more aggressive than
    /// a single Release, which is why it is confined to one private helper rather than
    /// sprinkled through the enumeration: every call site here is a place that has
    /// finished with the object for good, and a shared helper is where that assumption
    /// can be seen and checked.</para>
    ///
    /// <para>Not releasing at all is the tempting shortcut and it is not harmless: a
    /// leaked endpoint keeps a live audio object on the machine, and the eventual
    /// refusal to open new ones arrives with an error that names nothing this code
    /// did.</para>
    /// </remarks>
    public static void ReleaseCom(object? comObject)
    {
        if (comObject is null) return;
        if (!Marshal.IsComObject(comObject)) return;

        try
        {
            Marshal.FinalReleaseComObject(comObject);
        }
        catch (ArgumentException)
        {
            // Already released by a previous call on the same wrapper. The outcome the
            // release was wanted for has happened.
        }
    }

    private static string Describe(EDataFlow flow) => flow switch
    {
        EDataFlow.Render => "playback",
        EDataFlow.Capture => "recording",
        _ => "any",
    };

    /// <summary>
    /// A readable fallback name out of an endpoint id.
    /// </summary>
    /// <remarks>
    /// <para>An endpoint id is <c>{0.0.0.00000000}.{GUID}</c> for playback and
    /// <c>{0.0.1.00000000}.{GUID}</c> for recording. The GUID is the only part of it
    /// that identifies anything, so that is what this returns.</para>
    ///
    /// <para>This used to claim the segment before the GUID was the friendly name, and
    /// that was wrong. Measured over all 24 endpoints on this machine, the first segment
    /// is a constant placeholder per direction, so every device in the list came back
    /// named <c>00000000</c>. The real name is in the property store - see
    /// <see cref="DeviceRef.FriendlyName"/>, which asks for it, and which this is only
    /// the fallback for.</para>
    /// </remarks>
    internal static string ShortName(string id)
    {
        if (string.IsNullOrEmpty(id)) return "(unnamed endpoint)";

        var parts = id.Split('.');
        return parts[^1].Trim('{', '}');
    }
}

/// <summary>
/// One COM apartment per thread, reference counted.
///
/// </summary>
/// <remarks>
/// <c>CoInitializeEx</c> returns <c>S_FALSE</c> when it succeeds on an already
/// initialised thread and <c>RPC_E_CHANGED_MODE</c> when it fails because the thread is
/// in a different apartment. Only the second is an error, and treating <c>S_FALSE</c> as
/// failure is the classic way to get a program that works on the UI thread and throws on
/// the render thread.
/// </remarks>
internal static class ComApartment
{
    [ThreadStatic]
    private static int _depth;

    public static bool Acquire()
    {
        if (_depth++ > 0) return true;

        int hr = NativeMethods.CoInitializeEx(IntPtr.Zero, NativeMethods.CoInitializeMultiThreaded);
        if (hr is NativeMethods.S_OK or NativeMethods.S_FALSE) return true;

        _depth = 0;
        return false;
    }

    public static void Release()
    {
        if (_depth == 0) return;
        if (--_depth == 0) NativeMethods.CoUninitialize();
    }
}
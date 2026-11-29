using SchoolVJ.Audio.Interop;

namespace SchoolVJ.Audio;

/// <summary>Which signal to listen to.</summary>
public enum AudioSourceKind
{
    /// <summary>Nothing. Audio reactivity is off and the panel says so.</summary>
    Off,

    /// <summary>
    /// Whatever the machine is playing, captured off the playback endpoint before it
    /// reaches the speakers. This is the default and the right one for a VJ: the
    /// operator's own music, with no room in the signal and nothing to route.
    /// </summary>
    SystemAudio,

    /// <summary>A microphone or line input, for a room with a source of its own.</summary>
    Microphone,
}

/// <summary>
/// Which of the two recording stacks to use, when trying both would be unwise.
/// </summary>
/// <remarks>
/// <para><b>Why a caller ever needs to choose.</b> The fallback in
/// <see cref="AudioFactory.Open"/> runs in the same process as the attempt it is falling
/// back from - and on the machines where the fallback matters, that attempt does not
/// return. An access violation in <c>IAudioClient::Initialize</c> ends the process, so a
/// process that tries WASAPI first is already dead before it can ask winmm anything.</para>
///
/// <para>So the choice has to be made from outside, by whoever is not about to die: the
/// renderer starts the audio host with <c>any</c>, watches the host die with a fault, and
/// restarts it with <c>legacy</c>. That is the whole reason this enum exists, and the
/// reason <see cref="LegacyOnly"/> is spelled out rather than being the automatic default:
/// a default that tried the fatal path first would be the wrong default.</para>
/// </remarks>
public enum AudioBackendPreference
{
    /// <summary>WASAPI if it works, then the legacy recording stack. The right answer normally.</summary>
    Any,

    /// <summary>WASAPI only, and report rather than fall back.</summary>
    WasapiOnly,

    /// <summary>
    /// The legacy recording stack only, without touching WASAPI at all.
    /// </summary>
    /// <remarks>
    /// The safe thing to call from a process that must survive a faulting audio engine,
    /// because nothing here reaches <c>IAudioClient</c>. System audio will usually refuse:
    /// see <c>WaveInCapture</c> for why, and for the setting that fixes it.
    /// </remarks>
    LegacyOnly,
}

/// <summary>Which endpoint to listen to, and what came of trying.</summary>
/// <param name="Capture">The running capture, or null when it could not be opened.</param>
/// <param name="Endpoint">The endpoint it is bound to.</param>
/// <param name="Reason">Why it could not be opened, in a sentence. Empty on success.</param>
public sealed record AudioCaptureStart(IAudioTap? Capture, AudioEndpointInfo? Endpoint, string Reason)
{
    public bool Ok => Capture is not null;
}

/// <summary>
/// Starts audio capture, and says what happened when it cannot.
///
/// </summary>
/// <remarks>
/// <para>The one thing this exists to guarantee is that a failure has a sentence. Every
/// other way of hearing the music is silent on the subject: a show with no audio
/// reactivity and an operator with no way to tell whether the laptop has no loopback,
/// the endpoint is muted in Windows, the analyser thread crashed, or the mix format is
/// one this build cannot read. Those need four different fixes, and they all look
/// identical from the outside unless something says which one it is.</para>
///
/// <para>Every COM object is released on the way out of a failure path too. An
/// undisposed <see cref="IAudioClient"/> is not a crash; it is a live audio object that
/// never goes away, and the machine starts refusing new ones much later for reasons
/// nobody will connect to this.</para>
/// </remarks>
public static class AudioFactory
{
    /// <summary>
    /// The backend actually attempted, once an operator-chosen device is taken into account.
    /// </summary>
    /// <remarks>
    /// <para>An explicit device number forces the legacy stack, and the reason is a
    /// namespace rather than a preference. A winmm device number is a driver-local index;
    /// a WASAPI endpoint id is an endpoint GUID. They number different objects, so
    /// honouring the operator's choice through WASAPI would mean matching an index against
    /// a list of GUIDs - and where two endpoints were even close, the guess would be back,
    /// except now it would also be invisible. The legacy stack is the one that can open the
    /// device that was named, so a named device goes to the stack that can serve it.</para>
    ///
    /// <para>On the machine this was measured on that is more than a tidiness win: the
    /// first WASAPI attempt faults the process outright, so a named device skips a crash
    /// before it happens rather than relying on the retry.</para>
    ///
    /// <para><c>WasapiOnly</c> is passed through rather than overridden. An explicit
    /// "only the modern stack" is a thing somebody asked for; answering it with the other
    /// stack would be the same error in the opposite direction - doing what was not asked.
    /// It fails, and it says why.</para>
    /// </remarks>
    internal static AudioBackendPreference EffectivePreference(
        AudioSourceKind kind, int? deviceId, AudioBackendPreference preference) =>
        deviceId is null
            || kind == AudioSourceKind.Off
            || preference == AudioBackendPreference.WasapiOnly
            ? preference
            : AudioBackendPreference.LegacyOnly;

    /// <summary>
    /// Opens a capture for the given source, trying every facility this build has.
    /// </summary>
    /// <remarks>
    /// <para><b>WASAPI first, winmm second, and the order is a measurement rather than a
    /// preference.</b> WASAPI is the better facility: loopback hands over the playback mix
    /// exactly as the engine has it, with no user setting to change. But on some machines
    /// <c>IAudioClient::Initialize</c> faults with an access violation inside the audio
    /// engine, and <c>IAudioMeterInformation</c> is refused with <c>E_NOINTERFACE</c>, so
    /// nothing inside WASAPI works at all. The legacy recording stack is a different driver
    /// and does work there - measured on the same machine, in the same process, opening the
    /// same microphone. So the second attempt is not a nicety; on affected hardware it is
    /// the only difference between a working microphone and no audio.</para>
    ///
    /// <para><b>Why the second attempt is safe to make.</b> The two stacks share no state
    /// whatsoever: no COM object, no endpoint, no device handle. A failed WASAPI open has
    /// released everything it allocated before this runs - see the release calls below and in
    /// <c>WaveInCapture.Open</c>, where a half-open recording handle is closed before the
    /// next format is tried.</para>
    ///
    /// <para><b>Loopback before microphone</b>, deliberately: if a machine has a microphone
    /// and no loopback - which some virtual and remote-audio setups do - the microphone is a
    /// better answer than nothing, and the operator is told which one they got.</para>
    /// </remarks>
    public static AudioCaptureStart Open(
        AudioSourceKind kind,
        ERole role = ERole.Multimedia,
        AudioBackendPreference preference = AudioBackendPreference.Any,
        int? deviceId = null)
    {
        if (kind == AudioSourceKind.Off)
        {
            return new AudioCaptureStart(null, null, "audio reactivity is off");
        }

        // A named device decides the stack, so this goes in before the attempt rather than
        // after the failure - see EffectivePreference for why the legacy stack is the only
        // one that can serve it.
        preference = EffectivePreference(kind, deviceId, preference);

        // The WASAPI attempt is skipped entirely under LegacyOnly, not merely ignored on
        // failure: on an affected machine it does not fail, it ends the process, and a
        // fallback inside a dead process is not a fallback.
        var wasapi = preference == AudioBackendPreference.LegacyOnly
            ? new AudioCaptureStart(null, null, "the legacy recording stack was asked for")
            : OpenWasapi(kind, role);

        if (wasapi.Ok)
        {
            return wasapi;
        }

        if (preference == AudioBackendPreference.WasapiOnly)
        {
            return wasapi;
        }

        var winmm = WaveInCapture.TryOpen(kind, deviceId, out string winmmReason);
        if (winmm is null)
        {
            // Both, then, and in that order: the WASAPI reason leads because that is the
            // facility that would have been used had it worked, so the sentence that follows
            // explains the machine rather than the second attempt.
            return new AudioCaptureStart(null, wasapi.Endpoint, $"{wasapi.Reason} {winmmReason}");
        }

        winmm.Start();

        // A winmm device has no endpoint identity - the number is a driver-local index that
        // changes across reboots - so it is namespaced to keep it from being confused with
        // a WASAPI endpoint in a log that mentions both.
        var device = new AudioEndpointInfo(
            $"winmm:{winmm.Device.Id}",
            winmm.Device.Name,
            AudioDeviceState.Active);

        return new AudioCaptureStart(winmm, device, "");
    }

    /// <summary>The WASAPI attempt on its own, so the fallback can report why it was needed.</summary>
    private static AudioCaptureStart OpenWasapi(AudioSourceKind kind, ERole role)
    {
        bool loopback = kind == AudioSourceKind.SystemAudio;
        var flow = loopback ? EDataFlow.Render : EDataFlow.Capture;

        string why;
        using var device = AudioEndpoints.Default(flow, role, out why);
        if (device is null)
        {
            // Say what was looked for, not just that it was missing. "No default
            // playback endpoint" and "no microphone" are answers to different questions.
            return new AudioCaptureStart(null, null,
                loopback
                    ? $"{why}. System audio needs a playback device to listen to; a machine with no " +
                      "speakers can still use a microphone instead."
                    : why);
        }

        var client = AudioEndpoints.OpenShared(device, loopback, out why);
        if (client is null)
        {
            return new AudioCaptureStart(null, null, why);
        }

        AudioEndpointInfo? info;
        try
        {
            // Read while the device is still in hand, for the caller's benefit: which
            // endpoint ended up being the one that answered is not something the
            // operator can work out from a failure message on its own.
            info = device.Describe();

            var capture = AudioEndpoints.CaptureOf(client, out why);
            if (capture is null)
            {
                Release(client);
                return new AudioCaptureStart(null, info, why);
            }

            client.GetBufferSize(out uint bufferFrames);

            AudioCapture instance;
            try
            {
                var format = ReadFormat(client);
                instance = new AudioCapture(client, capture, format, bufferFrames, loopback);
            }
            catch (ArgumentException ex)
            {
                // The endpoint opened and then turned out to be unreadable. Said in words
                // because "no bands" with no reason is the failure this whole type
                // exists to prevent.
                Release(capture);
                Release(client);
                return new AudioCaptureStart(null, info, ex.Message);
            }

            instance.Start();
            return new AudioCaptureStart(instance, info, "");
        }
        catch (Exception ex)
        {
            Release(client);
            return new AudioCaptureStart(null, null, $"starting audio capture failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Reads an endpoint's mix format and frees the block WASAPI allocated.
    /// </summary>
    /// <remarks>
    /// A try/finally rather than a straight copy, because the block is
    /// <c>CoTaskMemAlloc</c>'d and every path out of here has to give it back. Leaking
    /// it once per audio-source change is the kind of leak that only shows up after a
    /// long evening of scene changes, with nothing pointing at this line.
    /// </remarks>
    private static WaveFormatEx ReadFormat(IAudioClient client)
    {
        int hr = client.GetMixFormat(out var block);
        if (hr != 0 || block == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"the endpoint's mix format could not be read after initialise: {HResults.Describe(hr)}");
        }

        try
        {
            return AudioEndpoints.ReadFormat(block);
        }
        finally
        {
            NativeMethods.CoTaskMemFree(block);
        }
    }

    private static void Release(object? comObject)
    {
        if (comObject is null) return;
        if (System.Runtime.InteropServices.Marshal.IsComObject(comObject))
        {
            try
            {
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(comObject);
            }
            catch
            {
                // A COM object that refuses to be released is already gone, which is the
                // outcome Release was being called for.
            }
        }
    }

    /// <summary>
    /// One line for the log at startup: what endpoints exist at all, in both stacks.
    /// </summary>
    /// <remarks>
    /// <para>The winmm half is not decoration. When audio reactivity does nothing, the
    /// first question is what the machine can see, and on a machine whose WASAPI engine
    /// faults, the WASAPI list alone is misleading: it shows plenty of endpoints, all of
    /// which are dead ends, and the recording device that actually works is not in it.</para>
    ///
    /// <para>"none" for winmm is a real and useful answer. Windows hides disabled devices,
    /// so a machine with only a disabled "Stereo Mix" reports no winmm device at all - which
    /// is the single most common cause of a system-audio capture that refuses to open, and it
    /// is invisible everywhere else.</para>
    /// </remarks>
    public static string DescribeEndpoints()
    {
        var render = AudioEndpoints.Enumerate(EDataFlow.Render);
        var capture = AudioEndpoints.Enumerate(EDataFlow.Capture);

        string Side(string what, IReadOnlyList<AudioEndpointInfo> list) =>
            list.Count == 0
                ? $"{what}: none"
                : $"{what}: {string.Join(", ", list.Select(e => $"{e.Name} [{e.State}]"))}";

        var legacy = WaveIn.Devices();
        string Legacy = legacy.Count == 0
            ? "winmm recording: none (Windows hides disabled devices - check Stereo Mix)"
            : $"winmm recording: {string.Join(", ", legacy.Select(d => d.Name))}";

        return $"{Side("playback", render)}; {Side("recording", capture)}; {Legacy}";
    }
}
namespace SchoolVJ.Audio;

/// <summary>
/// A running source of analysed audio, whichever operating-system facility is feeding it.
///
/// </summary>
/// <remarks>
/// <para><b>Why there is an interface at all.</b> There are two backends, because
/// Windows ships two audio stacks and a machine can be broken in one of them and fine
/// in the other. On the machine this was written on, <c>IAudioClient::Initialize</c>
/// faults with an access violation inside <c>AUDIOSES.dll</c> on <i>every</i> endpoint -
/// loopback, microphone, shared mode, exclusive mode, every period tried - which takes
/// the WASAPI path out entirely. The legacy <c>winmm</c> recording stack on the same
/// machine, in the same process, opens the microphone and delivers samples. So a
/// backend is not a preference; on some hardware it is the only one that works, and
/// which one that is cannot be known without measuring.</para>
///
/// <para><b>What is deliberately not here.</b> Anything about how samples arrive: no
/// COM interfaces, no buffer handles, no vtable slots. Everything downstream of
/// "here is an analysed window of audio" is written against this, so the renderer, the
/// audio host process and the probe are all indifferent to which backend won.</para>
///
/// <para><b>What is here.</b> The three questions a caller has and cannot answer
/// otherwise: is this actually running (<see cref="HasSignal"/>), what is going on
/// (<see cref="Status"/>), and what did we end up listening to (<see cref="Describe"/>).
/// A tap that fails has to say so in words - see <c>AudioFactory</c>, which exists for
/// that reason.</para>
/// </remarks>
public interface IAudioTap : IDisposable
{
    /// <summary>What is happening, in one sentence, for the log and the panel.</summary>
    string Status { get; }

    /// <summary>
    /// True once samples have actually arrived. Not merely once started.
    /// </summary>
    /// <remarks>
    /// This is the difference between "audio is selected and something is wrong" and
    /// "audio is on and the room is quiet", which look identical from the outside and
    /// need opposite responses.
    /// </remarks>
    bool HasSignal { get; }

    /// <summary>Blocks of audio handed to the analyser. One backend's worth, not another's.</summary>
    long PacketsRead { get; }

    /// <summary>Sample frames per channel that have been analysed.</summary>
    long FramesRead { get; }

    /// <summary>
    /// Blocks that arrived containing nothing at all.
    /// </summary>
    /// <remarks>
    /// Counted by the backend's own definition of "nothing", which differs between them:
    /// WASAPI flags a buffer silent and does not allocate it, winmm hands over zeros.
    /// Either way the count separates a running capture with a silent room from a
    /// capture that is not running, which is a different problem with a different fix.
    /// </remarks>
    long SilentPackets { get; }

    /// <summary>The most recent analysis. Never null, never torn.</summary>
    AudioSnapshot Latest { get; }

    /// <summary>
    /// One line naming the backend and the format it settled on, for the log and for
    /// the operator who needs to know whether they are getting a spectrum or a level.
    /// </summary>
    string Describe();

    /// <summary>Starts the capture thread. Safe to call twice; the second call is ignored.</summary>
    void Start();
}
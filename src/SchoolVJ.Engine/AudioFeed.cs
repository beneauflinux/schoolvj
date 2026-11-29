using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using SchoolVJ.Audio;
using SchoolVJ.Core;

namespace SchoolVJ.Engine;

/// <summary>
/// Keeps an audio host process running and turns what it says into one frame's worth of
/// levels.
/// </summary>
/// <remarks>
/// <para><b>Why the capture is a process.</b> WASAPI is the only dependency in this program
/// that can end the show on its own. An access violation inside <c>AUDIOSES.dll</c> is not
/// an exception and cannot be made into one - <c>try</c>, a corrupted-state handler and a
/// runtime policy were each measured on a machine that faults there, and each left the
/// process dead. A render thread that owns the projectors cannot be allowed to have that
/// failure mode, so the capture runs somewhere expendable and this class's only job is to
/// notice when it stops.</para>
///
/// <para><b>Why a dead host is retried on the other stack.</b> Because the legacy
/// recording stack is a genuinely different driver, and it works on machines where WASAPI
/// does not - measured on the same machine, in the same second: <c>IAudioClient::Initialize</c>
/// faults with an access violation on every endpoint, while winmm opens the microphone and
/// delivers samples at the rate it negotiated. But that fallback cannot live inside the
/// host, because the host is dead by the time it would be needed: an access violation ends
/// the process, so a host that tries WASAPI first never reaches its own fallback. Hence
/// the flag below - the renderer sees the fault, restarts the host with
/// <c>--backend legacy</c>, and only then does the second stack get tried. One retry, never
/// a loop: a machine that faults on both stacks has said something, and retrying forever
/// would spawn processes in a show.</para>
///
/// <para><b>Why silence on a dead host is the right answer.</b> Holding the last bass value
/// forever would make the show look like it still had audio reactivity while reacting to a
/// signal that ended minutes ago. So a host that has gone quiet is treated as
/// <i>inactive</i>, not as <i>loud</i> or as <i>silent-but-authoritative</i>: audio-driven
/// parameters fall to their base values and the panel says the host stopped. The visuals
/// keep moving, which is the difference between a fault and an outage.</para>
///
/// <para><b>Why the smoothing is here and not in the modulator.</b> A modulator is
/// evaluated many times per frame - once per parameter that carries it - so any state it
/// kept would decay once per evaluation rather than once per frame. This is called exactly
/// once per frame by the render loop, which is the only place a one-per-frame filter is
/// safe.</para>
/// </remarks>
public sealed class AudioFeed : IDisposable
{
    /// <summary>
    /// How old a message may be before the host counts as gone.
    /// </summary>
    /// <remarks>
    /// A fifth of a second, which is four frames at 60. Long enough that a host on a busy
    /// machine is not mistaken for a dead one, short enough that a host that has actually
    /// stopped is not still driving the show half a minute later.</remarks>
    /// </remarks>
    public const int StaleMilliseconds = 250;

    /// <summary>How fast a band may rise. Short, so a kick still lands as a kick.</summary>
    public const float AttackSeconds = 0.006f;

    /// <summary>How fast a band may fall. Long, so a hi-hat does not strobe the beams.</summary>
    public const float ReleaseSeconds = 0.11f;

    private readonly Action<string>? _log;
    private readonly object _gate = new();

    private NamedPipeServerStream? _pipe;
    private Process? _child;
    private Thread? _reader;
    private volatile bool _running;

    /// <summary>Written only by the reader thread, read only by the render thread.</summary>
    private AudioSnapshot _latest = AudioSnapshot.Empty;
    private long _lastMessageTicks;
    private volatile bool _everHeard;
    private long _sequence;
    private string _status = "audio is off";
    private string _device = "";

    /// <summary>
    /// Set once the host has died of an access violation, so the retry asks for the legacy
    /// stack instead of walking into the same fault again.
    /// </summary>
    /// <remarks>
    /// Latched for the life of the feed and never cleared. Clearing it would mean asking
    /// WASAPI a second question on the same machine, and a machine that answers that
    /// question by ending a process answers it the same way every time.</remarks>
    /// </remarks>
    private volatile bool _wasapiFaulted;

    /// <summary>
    /// The last frame's answer, as one immutable object so the UI thread can read it
    /// without a lock and without tearing.
    /// </summary>
    /// <remarks>
    /// A struct this size - four floats, a list reference and three flags - is not one
    /// machine word, and a field of it cannot be read while it is being written without
    /// either tearing or locking. Publishing an immutable object costs one small
    /// allocation per frame and makes the read a single atomic reference load, which is
    /// the right trade at sixty a second.</remarks>
    private Frame? _lastFrame;
    // Not marked `volatile`, and that is deliberate rather than an omission.
    // Both accesses go through Volatile.Read and Volatile.Write, which carry the
    // acquire/release ordering; the keyword on the field is ignored when the field
    // is passed by reference, so it buys nothing and warns (CS0420) about exactly
    // the case where someone might assume it is doing the work.

    /// <summary>Per-frame filter state. Touched only by the render thread.</summary>
    private float _level;
    private float _rms;
    private float _bass;
    private float _mid;
    private float _treble;

    /// <summary>The beat grid, steered by the tempo the host measures.</summary>
    /// <remarks>
    /// Frame-rate state, so it is stepped here and nowhere else, like the smoothed bands
    /// beside it. Ten measurements a second cannot place a flash on a beat that lasts a
    /// twentieth of a second; a clock that runs at 60 Hz and is corrected ten times a
    /// second can.
    /// </remarks>
    private readonly BeatClock _beat = new();

    /// <summary>The beat clock, for the panel and for probes that measure timing.</summary>
    public BeatClock Beat => _beat;

    /// <param name="log">Where the host's own words go. The same log as everything else.</param>
    public AudioFeed(Action<string>? log) => _log = log;

    /// <summary>Which signal the running host was asked for.</summary>
    public AudioSourceKind Source { get; private set; } = AudioSourceKind.Off;

    /// <summary>The recording device the operator named, or null to let the name decide.</summary>
    public int? DeviceId { get; private set; }

    /// <summary>
    /// Whether a request is a change worth restarting the host for.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="Start"/> and pure, because the alternative could only be
    /// checked by starting a process and watching what came down a pipe - and the mistake
    /// this guards is invisible from the outside when it happens. Restarting too rarely is
    /// not a crash or a wrong level: the host keeps running perfectly, on the previous
    /// device, reporting success. It looks exactly like working.
    /// </remarks>
    internal static bool NeedsRestart(
        bool running,
        AudioSourceKind currentSource, int? currentDevice,
        AudioSourceKind wantedSource, int? wantedDevice) =>
        !running || currentSource != wantedSource || currentDevice != wantedDevice;

    /// <summary>What the host last said, in a sentence. For the panel and the log.</summary>
    public string Status => _status;

    /// <summary>The endpoint the host bound to, once it says which one.</summary>
    public string DeviceName => _device;

    /// <summary>True once analyses have actually arrived. Not merely once started.</summary>
    public bool HasSignal => _everHeard && IsFresh;

    /// <summary>
    /// What the render thread is using this instant. For the panel; safe to read from
    /// any thread, and deliberately not a way to feed a frame - call
    /// <see cref="Advance"/> for that.
    /// </summary>
    public AudioLevels Now => Volatile.Read(ref _lastFrame)?.Levels ?? AudioLevels.Silent;

    /// <summary>How many analyses have arrived. Flat while the host is stuck.</summary>
    public long Sequence => Interlocked.Read(ref _sequence);

    /// <summary>The smoothed overall level, 0..1. Written by the render thread.</summary>
    public float Level => _level;

    /// <summary>
    /// The smoothed RMS, 0..1. The loudness rather than the loudest sample, and the
    /// number the Volume band reads.
    /// </summary>
    /// <remarks>
    /// Exposed next to <see cref="Level"/> because a caller displaying one without the
    /// other is displaying the one that reads 1.00 for the whole of a normal show. The
    /// pair only makes sense together: a level of 1.00 against an RMS of 0.44 is a
    /// capture clipping at a healthy loudness, and either half on its own invites the
    /// wrong conclusion - that the analysis is stuck, or that the input is quiet.
    /// </remarks>
    public float Rms => _rms;

    private bool IsRunning => _child is { HasExited: false };

    private bool IsFresh =>
        _everHeard &&
        Environment.TickCount64 - Interlocked.Read(ref _lastMessageTicks) < StaleMilliseconds;

    /// <summary>Starts a host, or does nothing if the right one is already running.</summary>
    /// <remarks>
    /// <para>Switching source tears the old host down first rather than running both: two
    /// loopback clients on one endpoint is a thing Windows allows and a thing that doubles
    /// the audio thread's work for no reason, and an operator who switches from system
    /// audio to a microphone expects the old signal to stop being measured.</para>
    ///
    /// <para>The device number is part of the identity of a running host, not an extra.
    /// Same source and a different device is a different capture: an operator who moves
    /// from the built-in microphone to a jack expects the meter to follow, and a feed that
    /// compared only the source would keep measuring the microphone they just moved away
    /// from - reporting a level while the bars show something else entirely.</para>
    /// </remarks>
    public void Start(AudioSourceKind kind, int? deviceId = null)
    {
        if (kind == AudioSourceKind.Off)
        {
            Stop();
            _status = "audio reactivity is off";
            return;
        }

        lock (_gate)
        {
            if (!NeedsRestart(IsRunning, Source, DeviceId, kind, deviceId)) return;

            StopCore();
            Source = kind;
            DeviceId = deviceId;

            string exe = Path.Combine(AppContext.BaseDirectory, "SchoolVJ.AudioHost.exe");
            if (!File.Exists(exe))
            {
                _status = "the audio host is missing from the installation";
                _log?.Invoke($"audio: {_status} (looked for {exe})");
                return;
            }

            string pipeName = $"SchoolVJ-audio-{Environment.ProcessId}";

            try
            {
                // The server exists before the process does, so the host's connect call
                // lands on something. CurrentUserOnly because a pipe anybody on the
                // machine may connect to is a pipe that can be sent levels.
                //
                // In, not out: the host is the client and it writes, so this end reads.
                // The reverse is the natural-looking mistake - the side that creates
                // the pipe looks like the side that talks - and it fails at the first
                // Read with "Stream does not support reading", which is at least an
                // answer rather than silence.
                _pipe = new NamedPipeServerStream(
                    pipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                var info = new ProcessStartInfo(exe)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    StandardErrorEncoding = System.Text.Encoding.UTF8,
                };
                info.ArgumentList.Add("--pipe");
                info.ArgumentList.Add(pipeName);
                info.ArgumentList.Add("--source");
                info.ArgumentList.Add(kind == AudioSourceKind.Microphone ? "microphone" : "system");

                // The one thing this process knows about the machine that starting a host
                // cannot: whether the last host died inside the audio engine. That
                // knowledge lives here rather than in the host precisely because the host
                // is gone by the time there is any use for it.
                info.ArgumentList.Add("--backend");
                info.ArgumentList.Add(_wasapiFaulted ? "legacy" : "any");

                // Only when the operator named one. Absent, the host guesses from the
                // source, and passing a number it did not choose would make every capture
                // pin to whatever winmm happened to enumerate first.
                if (deviceId is { } device)
                {
                    info.ArgumentList.Add("--device");
                    info.ArgumentList.Add(device.ToString(CultureInfo.InvariantCulture));
                }

                _child = Process.Start(info);
                if (_child is null)
                {
                    _status = "the audio host could not be started";
                    _log?.Invoke($"audio: {_status}");
                    return;
                }

                // The host's stderr is where a driver fault and a refusal both show up,
                // and it arrives on the crash as nothing else does. It goes to the same log
                // as everything else, prefixed, so a show log reads in order.
                _child.OutputDataReceived += (_, e) =>
                {
                    if (e.Data is { Length: > 0 }) _log?.Invoke($"audio host: {e.Data}");
                };
                _child.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data is { Length: > 0 }) _log?.Invoke($"audio host: {e.Data}");
                };
                _child.BeginOutputReadLine();
                _child.BeginErrorReadLine();

                _running = true;
                _status = kind == AudioSourceKind.Microphone
                    ? "opening the microphone"
                    : "opening system audio";

                _reader = new Thread(ReadLoop)
                {
                    Name = "SchoolVJ Audio Feed",
                    IsBackground = true,
                };
                _reader.Start();
            }
            catch (Exception ex)
            {
                _status = $"the audio host could not be started: {ex.Message}";
                _log?.Invoke($"audio: {_status}");
                StopCore();
            }
        }
    }

    /// <summary>Stops the host, if one is running. Safe to call when none is.</summary>
    public void Stop()
    {
        lock (_gate) { StopCore(); }
        Source = AudioSourceKind.Off;
    }

    private void StopCore()
    {
        _running = false;

        // The pipe first: closing it is what makes the host's write fail and its loop end,
        // which is a polite way out. The kill is the backstop for a host that has already
        // stopped reading or is wedged inside a driver call.
        try { _pipe?.Dispose(); } catch (Exception ex) { _log?.Invoke($"audio: pipe close failed: {ex.Message}"); }
        _pipe = null;

        if (_child is { HasExited: false })
        {
            try
            {
                if (!_child.WaitForExit(500)) _child.Kill(entireProcessTree: true);
            }
            catch (Exception ex) { _log?.Invoke($"audio: stopping the host failed: {ex.Message}"); }
        }
        _child?.Dispose();
        _child = null;

        var reader = _reader;
        _reader = null;
        if (reader is { IsAlive: true })
        {
            try { reader.Join(1000); }
            catch (Exception ex) { _log?.Invoke($"audio: joining the reader failed: {ex.Message}"); }
        }

        _everHeard = false;
        _device = "";
        _status = "audio is off";

        // A new host may be a new song, or the same one from the top. Keeping the old grid
        // would flash in the old tempo until the first measurement arrived, which is the
        // one moment an operator looking at the panel would blame the new source.
        _beat.Reset();
    }

    private void ReadLoop()
    {
        var pipe = _pipe;
        if (pipe is null) return;

        try
        {
            // The pipe exists before the host is started, so the first thing to do is
            // wait for it. Reading an unconnected pipe throws immediately with "Pipe
            // hasn't been connected yet" - which, before this wait, was the feed's
            // entire behaviour on a machine slow enough to lose the race.
            //
            // It also ends this thread when the operator turns audio off: StopCore
            // disposes the pipe, and a thread waiting to be connected is released by
            // that, which is why the wait can be the blocking form.
            pipe.WaitForConnection();

            // Nothing here decides whether to keep listening; that is the host's job. This
            // thread's whole responsibility is to notice when the stream ends.
            while (AudioWire.TryRead(pipe, out var message))
            {
                switch (message.Kind)
                {
                    case AudioMessageKind.Status:
                        _status = message.Text;
                        // "listening to <device>" is the host's whole success sentence, so
                        // the device is taken from it rather than asked for a second time.
                        if (message.Text.StartsWith("listening to ", StringComparison.Ordinal))
                        {
                            _device = message.Text["listening to ".Length..].Trim();
                        }
                        _log?.Invoke($"audio: {message.Text}");
                        break;

                    case AudioMessageKind.Levels:
                        Volatile.Write(ref _latest, message.Snapshot);
                        Interlocked.Exchange(ref _sequence, message.Sequence);
                        Interlocked.Exchange(ref _lastMessageTicks, Environment.TickCount64);
                        _everHeard = true;
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _status = $"the audio host went away: {ex.Message}";
        }
        catch (Exception ex)
        {
            _status = $"the audio feed failed: {ex.Message}";
            _log?.Invoke($"audio: {_status}");
        }
        finally
        {
            if (_running) _status = DescribeTheExit(_status);
            _everHeard = false;
            RetryOnTheLegacyStack();
        }
    }

    /// <summary>
    /// Restarts the host on the legacy stack if the one that just ended died of an
    /// access violation, exactly once.
    /// </summary>
    /// <remarks>
    /// <para>Called from the reader thread, which is why the restart happens on a thread
    /// of its own: <see cref="Start"/> tears the old host down, and tearing down joins
    /// this reader. Joining the thread that is calling you is not a slow operation, it is
    /// a deadlock, and the delay before starting is there so the dying reader has left
    /// <c>_reader</c> behind rather than racing the replacement to set it.</para>
    ///
    /// <para>The exit code is the only evidence available. A process killed by an access
    /// violation writes nothing, logs nothing and raises nothing that survives; what it
    /// leaves is <c>0xC0000005</c>. Treating any other non-zero code as a fault would
    /// misfire on the host's own refusal code, which is exactly the case where the legacy
    /// stack would also be refused and a second process would only cost time.</para>
    ///
    /// <para>One retry, never a loop. A machine that faults on both stacks has told the
    /// operator everything a second attempt would tell them, and a show is the wrong place
    /// to spawn processes.</para>
    /// </remarks>
    private void RetryOnTheLegacyStack()
    {
        if (_wasapiFaulted) return;

        try
        {
            if (_child is not { HasExited: true }) return;
            if (!ShouldRetryOnLegacyStack(_child.ExitCode, _wasapiFaulted)) return;
        }
        catch (Exception)
        {
            // The exit code is unreadable, so the fault cannot be confirmed. Doing nothing
            // is the safe reading: a retry with no evidence would start a host that was
            // not going to fault and give up loopback on a healthy machine.
            return;
        }

        _wasapiFaulted = true;
        _log?.Invoke(
            "audio: the audio engine faulted on open; retrying on the legacy recording stack");

        var thread = new Thread(() =>
        {
            // Long enough for the reader thread that asked for this to return, and short
            // enough that an operator watching the panel does not read it as a hang.
            Thread.Sleep(150);

            try
            {
                Start(Source);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"audio: the legacy retry could not be started: {ex.Message}");
            }
        })
        {
            Name = "SchoolVJ Audio Retry",
            IsBackground = true,
        };

        thread.Start();
    }

    /// <summary>What Windows reports for a process killed by an access violation.</summary>
    private const int AccessViolation = unchecked((int)0xC0000005);

    /// <summary>
    /// Whether a host that ended with this code should be started again on the legacy
    /// stack.
    /// </summary>
    /// <param name="exitCode">What the host process left behind.</param>
    /// <param name="alreadyRetried">Whether this feed has already made the attempt.</param>
    /// <remarks>
    /// <para>A function rather than an inline condition, because the condition is the whole
    /// feature and it is the kind that looks right while being wrong in both directions.
    /// Retrying on any non-zero code would turn every ordinary refusal - no microphone, no
    /// playback device, a format nothing will take - into a second process that will be
    /// refused identically. Never retrying would leave the machines that need this exactly
    /// as they were.</para>
    ///
    /// <para>So: exactly one code, exactly once. The code is chosen because it is the only
    /// thing a process killed from native code leaves behind, and the count is bounded
    /// because a machine that faults on both stacks has already said everything a second
    /// attempt would say.</para>
    /// </remarks>
    internal static bool ShouldRetryOnLegacyStack(int exitCode, bool alreadyRetried) =>
        exitCode == AccessViolation && !alreadyRetried;

    /// <summary>
    /// Says how the host ended, in the operator's terms.
    /// </summary>
    /// <remarks>
    /// The exit code is the only report a process that died inside an operating-system
    /// component can leave behind, and an access violation in particular leaves nothing
    /// but a code. Naming the two cases that have real causes - a refusal to open, and a
    /// fault - turns "audio stopped" into something an operator can act on, and turns a
    /// bug report into a diagnosis.</remarks>
    private string DescribeTheExit(string currentStatus)
    {
        var child = _child;
        if (child is null) return currentStatus;

        try
        {
            // Not exited means the stream ended for another reason - the renderer closed
            // it - and whatever was said last is still the truest thing to show.
            if (!child.HasExited) return currentStatus;

            int code = child.ExitCode;
            return code switch
            {
                0 => "the audio host stopped",
                2 => "the audio host could not reach the renderer",
                AccessViolation =>
                    "the audio engine faulted when a capture was opened - this is a driver "
                    + "fault in Windows, not a setting. Falling back to the legacy recording "
                    + "stack, which is a different driver.",
                // Deliberately the host's own sentence: it wrote the reason down the
                // pipe before exiting, and it had the driver in front of it.
                3 => currentStatus,
                4 => "the audio host lost the connection to the renderer",
                _ => $"the audio host stopped with code {code}",
            };
        }
        catch (Exception)
        {
            // ExitCode throws if the handle is gone, which is not a reason to lose the
            // sentence the panel is about to show.
            return currentStatus;
        }
    }

    /// <summary>
    /// Turns the newest analysis into this frame's levels.
    /// </summary>
    /// <param name="dt">Seconds since the last call. The render loop's own delta.</param>
    /// <returns>The bands to publish on the frame context.</returns>
    /// <remarks>
    /// Called once per frame and nowhere else. Everything that survives between frames
    /// lives here for that reason; see the note on the class.</remarks>
    public AudioLevels Advance(double dt)
    {
        // A negative or absurd delta would make the exponential coefficient meaningless,
        // and the render loop's guard against a stalled frame is a clamp on its own dt,
        // not on this one.
        if (!(dt > 0) || dt > 1.0) dt = 1.0 / 60.0;

        var snap = Volatile.Read(ref _latest);
        bool fresh = IsFresh;

        // A feed that is not fresh reads as silence, all the way down, and not only in its
        // flag. The numbers left in _latest are the last real ones, and smoothing toward a
        // frozen target chases it forever: measured, a stopped feed sat at rms 0.492 and
        // reached 0.462 a full second later, still falling at 6 percent per second toward a
        // value that was never going to arrive. So the meter froze wherever it happened to
        // be when the audio was switched off, or when the host died - pinned, looking like
        // live input from a room that had gone quiet.
        //
        // The modulator already believed the flag and read 0, so the panel and the show
        // disagreed about whether there was sound: the AUDIO meter said yes and nothing
        // moved. One rule, both places: not fresh is silence. See TargetsFor.
        var target = TargetsFor(snap, fresh);

        _level = Follow(_level, target.Level, dt);
        _rms = Follow(_rms, target.Rms, dt);
        _bass = Follow(_bass, target.Bass, dt);
        _mid = Follow(_mid, target.Mid, dt);
        _treble = Follow(_treble, target.Treble, dt);

        // The grid is only steered by a measurement that is actually arriving. A stale
        // snapshot is the last analysis of a song that has stopped, and locking onto it
        // would flash in time with a beat that ended a minute ago.
        if (fresh)
        {
            _beat.Observe(
                Interlocked.Read(ref _sequence),
                snap.Bpm, snap.BeatPhase, snap.BeatConfidence);
        }

        _beat.Step((float)dt);

        var levels = new AudioLevels
        {
            Level = _level,
            Rms = _rms,
            Bass = _bass,
            Mid = _mid,
            Treble = _treble,

            Bpm = _beat.Bpm,
            BeatPhase = _beat.Phase,
            BeatConfidence = _beat.Confidence,
            Beat = _beat.Pulse,

            // Null rather than empty when stale, so a modulator reading a bin gets 0 from
            // AudioLevels.Band's own guard instead of indexing an array that is not there.
            Spectrum = fresh ? snap.Spectrum : null,
            SampleRate = snap.SampleRate,
            IsActive = fresh,
        };

        Volatile.Write(ref _lastFrame, new Frame(levels));
        return levels;
    }

    /// <summary>One published frame's worth of levels. Immutable, so reads never tear.</summary>
    private sealed record Frame(AudioLevels Levels);

    /// <summary>What the smoothing should move toward, for all five numbers at once.</summary>
    internal readonly record struct Targets(float Level, float Rms, float Bass, float Mid, float Treble)
    {
        public static readonly Targets Silence = new(0f, 0f, 0f, 0f, 0f);
    }

    /// <summary>
    /// The values <see cref="Advance"/> smooths toward: the snapshot's own numbers while
    /// something is arriving, silence when nothing is.
    /// </summary>
    /// <remarks>
    /// <para>Pure and separate because the rule it states is the whole fix, and the fix is
    /// easy to undo by accident. Not fresh is silence means the meter falls to zero when
    /// the audio is switched off and when the host dies, instead of holding the last value
    /// it was given - which is what smoothing toward a stale snapshot does, indefinitely,
    /// because the stale snapshot never changes and the filter never arrives.</para>
    ///
    /// <para>The flag alone is not enough, and that is the trap. <c>IsActive</c> already
    /// reported false in the same situation and the modulator already read zero because of
    /// it, so the show looked right while the panel showed a pinned level. Half a fix is
    /// what left this broken: the numbers had to follow the flag, not just beside it.</para>
    ///
    /// <para>Takes the snapshot whole rather than five doubles so that the freshness test
    /// cannot be applied to some of the numbers and forgotten on the rest.</para>
    /// </remarks>
    internal static Targets TargetsFor(AudioSnapshot snapshot, bool fresh) => fresh
        ? new Targets(
            (float)snapshot.Level.Level,
            (float)snapshot.Level.Rms,
            (float)snapshot.Bass,
            (float)snapshot.Mid,
            (float)snapshot.Treble)
        : Targets.Silence;

    /// <summary>
    /// One asymmetric one-pole step: quick to rise, slow to fall.
    /// </summary>
    /// <remarks>
    /// The coefficient is <c>1 - e^(-dt/tau)</c> rather than a fixed fraction, because a
    /// fixed fraction is a filter whose time constant depends on the frame rate. The same
    /// show would breathe differently on a machine running at 40 than on one running at
    /// 120, and the only way to find that out is to compare two machines.</remarks>
    internal static float Follow(float current, float target, double dt)
    {
        float tau = target > current ? AttackSeconds : ReleaseSeconds;
        float k = 1f - MathF.Exp(-(float)dt / tau);
        return current + (target - current) * k;
    }

    public void Dispose()
    {
        lock (_gate) { StopCore(); }
    }
}
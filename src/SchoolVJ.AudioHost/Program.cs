using System.Globalization;
using SchoolVJ.Audio;

// The audio host.
//
// A separate process, on purpose, and not for tidiness. WASAPI capture is the only part
// of this program that calls into an operating-system component that runs kernel-adjacent
// code on behalf of a sound card, and it is the only part that cannot be made to fail
// politely. An access violation inside AUDIOSES.dll is not an exception: it is the end of
// the process, and there is no flag, handler or policy that changes that - all three were
// measured on a machine whose endpoint stack faults in exactly that way.
//
// So the capture lives here, where the worst it can do is stop making noise. The renderer
// notices the closed pipe, says "audio stopped" in the panel, and carries on drawing
// beams, which is what a show needs to be able to do at the least convenient moment.
//
// Usage:
//   SchoolVJ.AudioHost --pipe <name> [--source system|microphone] [--backend any|wasapi|legacy]
//                       [--device <number>]
//
// The --device flag is the way out of a situation --backend and --source cannot resolve: a
// machine with more than one recording device that fits what was asked for. Name matching
// can only pick the one whose name looks right; an operator can pick the one they meant.
// It names a winmm recording device, so supplying it also settles the stack - see
// AudioFactory.EffectivePreference.
//
// The --backend flag exists because of the thing this process is here to contain. Where
// the audio engine faults, trying WASAPI does not fail, it kills this process - so the
// fallback to the legacy stack has to be started by the renderer, from outside, after it
// has seen this process die. "legacy" never reaches IAudioClient at all.
//
// Exit codes are a sentence in integer form, because the renderer can only read an exit
// code from a process that crashed inside a component it never called:
//   0  ran until asked to stop
//   2  could not connect to the renderer
//   3  no capture could be opened, or the endpoint refused (reason sent down the pipe)
//   4  the pipe broke while running
// Anything else, including the access-violation case, is whatever the fault chose.

internal static class Program
{
    /// <summary>Handed to the renderer as the reason for a non-zero exit.</summary>
    private const int ExitNoCapture = 3;

    private const int ExitNoPipe = 2;
    private const int ExitPipeBroke = 4;

    private static int Main(string[] args)
    {
        string? pipeName = null;
        var source = AudioSourceKind.SystemAudio;
        var backend = AudioBackendPreference.Any;
        int? deviceId = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pipe" when i + 1 < args.Length:
                    pipeName = args[++i];
                    break;
                case "--source" when i + 1 < args.Length:
                    source = ParseSource(args[++i]);
                    break;
                case "--backend" when i + 1 < args.Length:
                    backend = ParseBackend(args[++i]);
                    break;
                case "--device" when i + 1 < args.Length:
                {
                    // Strictly parsed, unlike the two flags above, and the difference
                    // matters: this is the one argument that selects a physical input by
                    // identity. A mistyped number that quietly fell back to "let the name
                    // decide" would open a different device than the operator chose and
                    // report success - the exact failure the flag exists to end. A number
                    // that no longer names anything is caught later, where the machine can
                    // be asked what it does have.
                    string text = args[++i];
                    if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed))
                    {
                        Console.Error.WriteLine($"--device wants a recording device number, not '{text}'");
                        return 64;
                    }

                    deviceId = parsed;
                    break;
                }
                case "--help" or "-h":
                    Console.WriteLine("SchoolVJ.AudioHost --pipe <name> [--source system|microphone] [--backend any|wasapi|legacy] [--device <number>]");
                    Console.WriteLine("SchoolVJ.AudioHost --describe");
                    return 0;
                case "--describe":
                    // Enumeration only: what this machine has, on standard output, and an
                    // exit. The renderer runs this once at startup purely so that the log
                    // can say what it was looking at, which is the first question anybody
                    // asks when audio reactivity does nothing.
                    Console.WriteLine(AudioFactory.DescribeEndpoints());
                    return 0;
                default:
                    // An argument this build does not understand is not worth guessing
                    // about: the renderer is right there and will report it.
                    Console.Error.WriteLine($"unrecognised argument '{args[i]}'");
                    return 64;
            }
        }

        if (string.IsNullOrWhiteSpace(pipeName))
        {
            Console.Error.WriteLine("--pipe <name> is required");
            return 64;
        }

        return Run(pipeName, source, backend, deviceId);
    }

    private static AudioSourceKind ParseSource(string text) => text.ToLowerInvariant() switch
    {
        "system" or "systemaudio" or "loopback" => AudioSourceKind.SystemAudio,
        "microphone" or "mic" or "capture" => AudioSourceKind.Microphone,
        "off" or "none" => AudioSourceKind.Off,
        _ => AudioSourceKind.SystemAudio,
    };

    /// <summary>
    /// Reads the backend flag.
    /// </summary>
    /// <remarks>
    /// An unrecognised word falls back to <see cref="AudioBackendPreference.Any"/> rather
    /// than to the legacy stack, and the reason is worth stating: this process may be the
    /// one that dies. Defaulting a typo to "legacy" would quietly cost an operator the
    /// loopback route that works, while defaulting it to "any" can only cost the process
    /// that was going to be replaced anyway.
    /// </remarks>
    private static AudioBackendPreference ParseBackend(string text) => text.ToLowerInvariant() switch
    {
        "legacy" or "winmm" => AudioBackendPreference.LegacyOnly,
        "wasapi" => AudioBackendPreference.WasapiOnly,
        _ => AudioBackendPreference.Any,
    };

    private static int Run(
        string pipeName, AudioSourceKind source, AudioBackendPreference backend, int? deviceId)
    {
        // Connected rather than listening: the renderer has to be up first, and a client
        // connect blocks until it is, which saves this process from having to poll for a
        // server that has not been created yet.
        using var pipe = new System.IO.Pipes.NamedPipeClientStream(
            ".", pipeName, System.IO.Pipes.PipeDirection.Out,
            System.IO.Pipes.PipeOptions.Asynchronous);

        try
        {
            pipe.Connect(5000);
        }
        catch (Exception ex) when (ex is System.IO.IOException or TimeoutException)
        {
            Console.Error.WriteLine($"could not reach the renderer: {ex.Message}");
            return ExitNoPipe;
        }

        // Opened before anything is said about it, so that "it worked" and "here is the
        // device" are the same sentence rather than two that could disagree.
        var start = AudioFactory.Open(
            source, SchoolVJ.Audio.Interop.ERole.Multimedia, backend, deviceId);

        if (!start.Ok)
        {
            AudioWire.WriteStatus(pipe, start.Reason);
            Console.Error.WriteLine(start.Reason);
            return ExitNoCapture;
        }

        using var capture = start.Capture!;
        string device = start.Endpoint?.Name ?? "an unnamed endpoint";

        // "listening to {device}" on its own would be a lie on a machine where the capture
        // is coming from a different stack than the endpoint list suggests: the operator
        // would be told they are on their playback device while the samples are actually
        // off a microphone. So the backend is named here and, through the status line, in
        // the panel.
        string facility = capture switch
        {
            AudioCapture wasapi => wasapi.Backend,
            WaveInCapture winmm => winmm.Backend,
            _ => "an unknown facility",
        };

        AudioWire.WriteStatus(pipe, $"listening to {device} ({facility})");
        Console.Error.WriteLine(
            $"listening to {device} via {facility} as {capture.Describe()}");

        // Nothing after this point is expected to throw in a way the renderer can hear
        // about, so every exit goes through here: a status the renderer can log, and an
        // exit code that says the same thing to anything watching the process itself.
        string? problem = null;
        var exit = 0;

        try
        {
            Publish(pipe, capture);
        }
        catch (Exception ex) when (ex is System.IO.IOException or ObjectDisposedException)
        {
            // The ordinary end of a session: the renderer closed the pipe because the
            // operator turned audio off, or it is shutting down. Not a fault.
            problem = null;
        }
        catch (Exception ex)
        {
            problem = ex.Message;
            exit = ExitPipeBroke;
        }
        finally
        {
            TryStatus(pipe, problem);
        }

        return exit;
    }

    /// <summary>
    /// Sends each analysis exactly once, as it happens.
    /// </summary>
    /// <remarks>
    /// The loop is driven by identity rather than by a timer: the capture publishes a new
    /// snapshot object per analysis and keeps the previous one otherwise, so comparing
    /// references tells the difference between "a new window was analysed" and "the same
    /// window again" without this process needing to know the analysis cadence. Timing it
    /// instead would either resend the same numbers sixty times a second or, on a slower
    /// clock, skip windows that had already been analysed and threw them away.
    /// </remarks>
    private static void Publish(System.IO.Pipes.NamedPipeClientStream pipe, IAudioTap capture)
    {
        long sequence = 0;
        var last = capture.Latest;

        while (true)
        {
            var now = capture.Latest;
            if (!ReferenceEquals(now, last))
            {
                last = now;
                AudioWire.WriteSnapshot(pipe, ++sequence, now);
            }

            // Two milliseconds: under the analyser's cadence, so no window is missed
            // between polls, and small enough that the renderer's own staleness window
            // never sees a gap on a machine that is merely busy.
            System.Threading.Thread.Sleep(2);

            // Checked before the poll rather than after, so that closing the pipe during a
            // sleep ends the loop at the next pass instead of one write later.
            if (!pipe.IsConnected) return;
        }
    }

    /// <summary>Best effort, because the pipe may be exactly what just failed.</summary>
    private static void TryStatus(System.IO.Pipes.NamedPipeClientStream pipe, string? text)
    {
        try
        {
            AudioWire.WriteStatus(pipe, text ?? "audio stopped");
        }
        catch (Exception ex) when (ex is System.IO.IOException or ObjectDisposedException)
        {
            // Expected whenever the renderer got there first. Nothing to add to it.
        }
    }

    /// <summary>
    /// Unused, but kept honest: this host's exit code is the only thing a renderer can
    /// read from a process that died inside a component, so it is formatted rather than
    /// interpolated into a message that a bug report would have to parse.
    /// </summary>
    internal static string DescribeExit(int exit) =>
        string.Create(CultureInfo.InvariantCulture, $"audio host exited with {exit}");
}
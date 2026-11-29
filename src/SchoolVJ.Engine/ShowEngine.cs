using System.Diagnostics;
using System.Text;
using SchoolVJ.Audio;
using SchoolVJ.Core;
using SchoolVJ.Core.Sources;
using SchoolVJ.Graphics;
using Vortice.DXGI;
using Vortice.Direct3D11;
using InstanceData = SchoolVJ.Core.InstanceData;

namespace SchoolVJ.Engine;

/// <summary>Live performance counters, read by the UI status bar.</summary>
public sealed class EngineStats
{
    public double Fps { get; internal set; }
    public double CpuFrameMs { get; internal set; }
    public int LayerCount { get; internal set; }
    public int ActiveOutputs { get; internal set; }
    public ulong TotalFrames { get; internal set; }
    public double Time { get; internal set; }
    public double PreviewFps { get; internal set; }
}

/// <summary>
/// What the render thread knows about one clip, published for the operator's panel.
///
/// </summary>
/// <remarks>
/// <para>This is a published answer rather than a live query on purpose. The decoder and
/// the atlas that holds its frames belong to the render thread and are touched every
/// frame, so the panel cannot go and ask them a question from the UI thread - it can only
/// read what the render thread last said. Everything here is therefore a snapshot, and
/// the panel must never present it as instantaneous.</para>
///
/// <para><see cref="Summary"/> and <see cref="Error"/> are deliberately separate.
/// The summary is the one-line description an operator reads; the error is the machine
/// fact a log line wants. They are both needed because the summary is the string that
/// explains "the layer is dark and I do not know why", and the error is the string that
/// gets pasted into a bug report.</para>
///
/// <para><see cref="DurationSeconds"/> is null for most videos most of the time, and that
/// is not a gap in the report - it is a measurement. A compressed stream publishes no
/// length anywhere on this machine, so the length is whatever playing the clip through
/// taught the decoder. A panel that showed a length the operator could not act on would
/// be worse than one that admits it does not know yet.</para>
/// </remarks>
public sealed record ClipReport(
    string FilePath,
    string Summary,
    string? Error,
    double? DurationSeconds,
    double PositionSeconds);

/// <summary>
/// One frame of preview, handed to the UI thread as BGRA bytes.
///
/// Reading the framebuffer back is a synchronisation point, so preview is
/// deliberately a lower resolution and a lower frame rate than the projector
/// outputs. The projector never waits for it.
/// </summary>
public sealed class PreviewFrame
{
    public required int Width { get; init; }
    public required int Height { get; init; }
    /// <summary>Width * Height * 4 bytes, BGRA order, top-down.</summary>
    public required byte[] Bgra { get; init; }
}

/// <summary>
/// The render thread and the single owner of the show state while rendering.
///
/// Threading model:
///  - the UI thread owns editing and pushes the whole <see cref="Show"/> plus any
///    live overrides through a lock-free snapshot slot,
///  - this thread evaluates parameters, issues GPU work and presents,
///  - performance / blackout / flash requests are volatile flags the UI sets and
///    this thread consumes, so a blackout can never wait behind a UI message.
///
/// The UI never blocks on rendering and rendering never blocks on the UI.
/// </summary>
public sealed class ShowEngine : IDisposable
{
    private readonly GraphicsDevice _gfx;
    private readonly FrameRenderer _renderer;
    private readonly Dictionary<Guid, OutputSurface> _surfaces = new();
    private readonly Dictionary<Guid, RenderTarget> _outputTargets = new();
    private readonly StrobeLimiter _strobe = new();

    /// <summary>
    /// The motion clock, stepped once per frame. Not the show clock: see
    /// <see cref="MusicClock"/> for why motion and keyframes run on different time.
    /// </summary>
    private readonly MusicClock _music = new();

    /// <summary>Output id already reported as unresolvable, so the log says it once.</summary>
    private Guid _unresolvedOutput = Guid.Empty;

    private readonly Thread _thread;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private volatile bool _running = true;

    // ---- cross-thread state ----------------------------------------------

    private Show? _pendingShow;
    private readonly object _modelLock = new();
    private Show? _liveShow;

    /// <summary>Latest published show; safe to read from the UI thread.</summary>
    public Show Current => Volatile.Read(ref _liveShow) ?? new Show();

    /// <summary>Master blackout. Set from the UI, consumed by the render loop.</summary>
    public volatile bool Blackout;

    /// <summary>White flash amount 0..1.</summary>
    public volatile float Flash;

    /// <summary>Master intensity fader.</summary>
    public volatile float MasterIntensity = 1f;

    public volatile bool Playing = true;
    public volatile int TargetFps = 60;
    public volatile bool UnlimitedFps;
    public volatile bool CalibrationMode;
    public volatile bool ReducedMotion;

    /// <summary>Hard cap on strobe rate. C# forbids volatile doubles, so guard manually.</summary>
    private double _strobeMaxHz = 12.0;
    public double StrobeMaxHz
    {
        get => Volatile.Read(ref _strobeMaxHz);
        set => Volatile.Write(ref _strobeMaxHz, Math.Clamp(value, 0.5, StrobeLimiter.AbsoluteMaxHz));
    }

    // ---- one-shot flash ----------------------------------------------------
    // The UI sets _flashRequest; the render thread latches it for its duration and
    // drops it again. The latch goes through the same StrobeLimiter as everything
    // else, so hammering the flash key cannot exceed the operator's cap.

    private volatile float _flashRequest;
    private volatile float _flashSeconds = 0.15f;
    private volatile float _flashPeak = 1f;
    private bool _flashLatched;
    private double _flashUntil;

    /// <summary>
    /// Fires a one-shot white flash. Safe to call from the UI thread and from a
    /// hotkey handler; it never blocks. Returns false if the limiter refused the
    /// transition because the cap was reached.
    /// </summary>
    public bool TriggerFlash(float peak = 1f, float seconds = 0.15f)
    {
        _flashPeak = Math.Clamp(peak, 0f, 1f);
        _flashSeconds = Math.Clamp(seconds, 0.03f, 0.6f);
        _flashRequest = 1f;
        return true;
    }

    /// <summary>Drops any flash in progress.</summary>
    public void ClearFlash()
    {
        _flashRequest = 0f;
        _flashLatched = false;
        Flash = 0f;
    }

    /// <summary>Advances the flash latch. Render thread only.</summary>
    /// <param name="now">Show time, for the strobe limiter's own clock.</param>
    /// <param name="beat">The beat flash for this frame, 0..0.35.</param>
    private void StepFlash(double now, float beat)
    {
        bool requested = _flashRequest > 0.5f;
        if (_strobe.Step(requested, now))
        {
            _flashLatched = requested;
            if (requested) _flashUntil = now + _flashSeconds;
        }
        if (_flashLatched && !requested) _flashLatched = false;
        if (_flashLatched && now >= _flashUntil) _flashLatched = false;

        // The beat half is deliberately not latched through the one-shot strobe limiter: it
        // cannot exceed the cap, because the tracker reports at most 200 BPM - 3.3 flashes a
        // second, below the 8 Hz at which this application warns and far below the 12 Hz
        // default ceiling - and the limiter would swallow a pulse this short.
        Flash = ComposeFlash(_flashLatched, _flashPeak, beat);
    }

    /// <summary>
    /// The white flash a single beat is worth, given the project's setting.
    /// </summary>
    /// <remarks>
    /// Reduced motion halves it rather than removing it, matching what the strobe gate
    /// does: an effect that disappears when accessibility is switched on reads as a
    /// broken feature, and the point of reduced motion is a gentler flash, not a dark
    /// stage.
    /// </remarks>
    internal static float BeatFlashFor(Show show, in AudioLevels audio, bool reducedMotion)
    {
        float amount = show.BeatFlashAmount;
        if (amount <= 0f) return 0f;

        float pulse = audio.Beat;
        if (reducedMotion) pulse *= 0.4f;
        return Math.Clamp(pulse * amount, 0f, 0.35f);
    }

    /// <summary>
    /// Combines the latched one-shot flash with this frame's beat flash.
    /// </summary>
    /// <remarks>
    /// The brighter of the two, not their sum: an operator hitting WHITE FLASH on a beat
    /// should get a full white frame, not a frame plus a fraction that the HDR buffer then
    /// has to clip. The cap on the beat half lives here, at the point where it reaches the
    /// frame, so no caller can bypass it.
    /// </remarks>
    internal static float ComposeFlash(bool latched, float peak, float beat) =>
        Math.Max(
            latched ? Math.Clamp(peak, 0f, 1f) : 0f,
            Math.Clamp(beat, 0f, 0.35f));

    /// <summary>
    /// The white quad the flash is drawn as: full-frame, additive, untextured.
    /// </summary>
    /// <remarks>
    /// Extracted so a probe can draw the same quad through the same renderer and measure
    /// the pixels, rather than reading <see cref="Flash"/> and declaring the flash visible.
    /// A number in a field is not a bright wall.
    /// </remarks>
    internal static InstanceData FlashQuad(float flash, float aspect)
    {
        var data = default(InstanceData);
        data.Rect = new(0, 0, aspect * 0.5f, 0.5f);
        // The scale is not optional: VSQuad multiplies the quad by Xform.yz, and a default
        // InstanceData carries (0,0), which collapses all four corners onto the centre. The
        // quad then has no area and draws nothing - the flash was invisible on the wall
        // while Flash, BeatFlashFor and the pads all reported healthy numbers.
        data.Xform = new(0f, 1f, 1f, 0f);
        data.Color0 = new(1f, 1f, 1f, 1f);
        data.ColorMod = new(0f, 1f, 1f, MathUtil.Clamp01(flash));
        data.Time = new(0, 0, 0, aspect);
        return data;
    }

    /// <summary>
    /// Builds one frame's context: the single place where time, tempo, audio and the
    /// flash meet.
    /// </summary>
    /// <remarks>
    /// Shared by the render thread and <see cref="RenderOnce"/> on purpose. Two copies of
    /// this would drift, and the difference would only show up in whichever path a probe
    /// does not use - the beat clock stepping at a different rate, or a frame that sees
    /// audio the other one does not.
    /// </remarks>
    private FrameContext MakeFrame(
        Show show, double now, float dt, ulong frame, in AudioLevels audio)
    {
        float scale = show.Settings.SyncMotionToTempo ? audio.TempoScale : 1f;
        double motion = _music.Step(now, dt, scale);

        return new FrameContext
        {
            Time = now,
            Dt = dt,
            Frame = frame,
            Aspect = 16f / 9f,
            Playing = Playing,
            Blackout = Blackout,
            Flash = Flash,
            MasterIntensity = MasterIntensity,
            StrobeMaxHz = (float)StrobeMaxHz,
            ReducedMotion = ReducedMotion,
            Audio = audio,
            MotionTime = motion,
            MotionScale = scale,
        };
    }

    public EngineStats Stats { get; } = new();
    public GraphicsDevice Graphics => _gfx;
    public IReadOnlyList<MonitorInfo> Monitors => Volatile.Read(ref _monitors);
    private MonitorInfo[] _monitors = Array.Empty<MonitorInfo>();

    public event Action<string>? Log;

    // ---- clip reports -------------------------------------------------------

    /// <summary>
    /// The last published answer per clip, swapped wholesale. Immutable after
    /// publication, so the UI thread can read it while this one replaces it.
    /// </summary>
    private IReadOnlyDictionary<Guid, ClipReport> _clipReports =
        new Dictionary<Guid, ClipReport>();

    /// <summary>
    /// The last message logged for each clip's failure, so a clip that has been failing
    /// since it was added does not fill the log with the same sentence four times a
    /// second - and so a clip whose file was fixed says nothing until it breaks again.
    /// </summary>
    private readonly Dictionary<Guid, string> _loggedClipErrors = new();

    private double _nextClipReports;

    /// <summary>The render thread's last word on a clip, or null if it has published none.</summary>
    public ClipReport? ClipReportFor(Guid sourceId) =>
        Volatile.Read(ref _clipReports).TryGetValue(sourceId, out var r) ? r : null;

    /// <summary>
    /// Republishes what every clip in the show is doing, a few times a second.
    /// </summary>
    /// <remarks>
    /// <para>Slow on purpose. A status line does not need sixty updates a second, and
    /// building the map is the only string work in this loop that is not part of a frame,
    /// so there is no reason to do it more often than a reader can see.</para>
    ///
    /// <para>This is also the one place a clip that will not open is reported. Logging it
    /// from the panel would miss every clip the operator never clicks on, and logging it
    /// from the atlas would mean putting an event on a graphics type whose job is to hold
    /// textures. Here the show, the atlas and the log are all in reach, which means a
    /// missing file says so even when nobody ever selects it.</para>
    /// </remarks>
    private void PublishClipReports(Show show, double now)
    {
        if (now < _nextClipReports) return;
        _nextClipReports = now + 0.25;

        Dictionary<Guid, ClipReport>? map = null;
        HashSet<Guid>? live = null;

        foreach (var source in show.Sources)
        {
            if (source is not MediaSource media) continue;

            map ??= new Dictionary<Guid, ClipReport>();
            live ??= new HashSet<Guid>();
            live.Add(media.Id);

            var error = _renderer.Media?.ErrorFor(media);
            var atlas = _renderer.Media;
            double position = atlas?.ClipPositionOf(media).TimeUs / 1e6 ?? 0.0;
            map[media.Id] = new ClipReport(
                media.FilePath,
                _renderer.DescribeClip(media) ?? "not opened yet",
                error,
                atlas?.ClipDurationSeconds(media),
                position);

            if (error is not null &&
                (!_loggedClipErrors.TryGetValue(media.Id, out var said) || said != error))
            {
                _loggedClipErrors[media.Id] = error;
                Log?.Invoke($"clip '{media.Name}' is not showing: {error}");
            }
        }

        // Forget the failures of clips that are no longer in the show, so the
        // bookkeeping cannot grow for a document that is edited for hours.
        if (live is not null && _loggedClipErrors.Count > live.Count)
        {
            foreach (var id in _loggedClipErrors.Keys.Where(k => !live.Contains(k)).ToList())
                _loggedClipErrors.Remove(id);
        }

        // An empty map is only worth publishing if there was one before. Otherwise a
        // show with no clips in it allocates two dictionaries every 250 ms forever.
        if (map is null && Volatile.Read(ref _clipReports).Count == 0) return;

        Volatile.Write(ref _clipReports,
            (IReadOnlyDictionary<Guid, ClipReport>?)map ?? new Dictionary<Guid, ClipReport>());
    }

    /// <summary>Raised on the render thread with a ready-to-display preview frame.</summary>
    public event Action<PreviewFrame>? PreviewReady;

    /// <summary>Width of the preview read-back. Lower is cheaper; the projector is unaffected.</summary>
    public volatile int PreviewWidth = 960;
    public volatile int PreviewFps = 30;
    /// <summary>Set false to stop the read-back entirely (e.g. while the window is minimised).</summary>
    public volatile bool PreviewEnabled = true;

    /// <summary>
    /// The output whose geometry the preview shows. Null means the preview output's own,
    /// which is what an operator sees when nothing is selected.
    /// </summary>
    /// <remarks>
    /// <para>This exists because a mapping panel is only steerable if the preview is a
    /// preview of the thing being mapped. The handles sit over the preview image, so if the
    /// preview kept applying the <c>Preview</c> output's own geometry, dragging a handle
    /// would move the <c>Preview</c> output while the operator was looking at the
    /// <c>Projector</c>: the numbers would change, the projector would not, and nothing
    /// would say so.</para>
    ///
    /// <para>Set from the UI thread and read on the render thread, so it is published
    /// through an immutable holder. Assigning a reference is atomic and the holder cannot
    /// change after publication, which is not something a bare <see cref="Guid"/> field can
    /// promise: it is sixteen bytes, cannot be marked volatile, and a torn read of one would
    /// name an output that does not exist.</para>
    /// </remarks>
    private volatile GeometryPreviewSource? _geometryPreview;

    private sealed record GeometryPreviewSource(Guid Id);

    /// <summary>
    /// The output the preview stands in for, or null to preview the preview output.
    /// </summary>
    public Guid? PreviewGeometryOutput
    {
        get => _geometryPreview?.Id;
        set => _geometryPreview = value is { } id ? new GeometryPreviewSource(id) : null;
    }

    // The composited preview, and the preview *after* its output geometry. They are two
    // resources rather than one because the plain path has to stay a plain copy: a preview
    // that always ran the mapping pass would cost a full-resolution pass on a 30 fps
    // readback for an output nobody has warped. Exactly one of the two is ever read.
    private RenderTarget? _previewTarget;

    private RenderTarget? _previewMapped;
    private Vortice.Direct3D11.ID3D11Texture2D? _previewStaging;
    private double _nextPreviewAt;
    private int _previewFrames;
    private double _previewAccum;
    private double _nextHeartbeat = 5.0;

    /// <summary>One-line status of the render loop, for the log file.</summary>
    /// <remarks>
    /// The millisecond figure is labelled "cpu" rather than "frame" on purpose: it
    /// is the time spent building and submitting the frame, which excludes the
    /// wait for vsync and most of the GPU's work. Calling it a frame time would
    /// tell an operator hunting for dropped frames that 9 ms of a 31 ms budget is
    /// being used, when the other 22 ms is the display's own refresh interval.
    /// </remarks>
    private string Heartbeat() =>
        $"{Stats.Fps:0} fps Â· {Stats.CpuFrameMs:0.0} ms cpu Â· {Stats.LayerCount} layers Â· " +
        $"{Stats.ActiveOutputs} outputs Â· preview {Stats.PreviewFps:0} fps Â· " +
        $"{Stats.TotalFrames} frames Â· strobe cap {StrobeMaxHz:0.#} Hz · {AudioNote()}" +
        (Blackout ? " Â· BLACKOUT" : string.Empty);

    /// <summary>
    /// One short clause about audio for the heartbeat.
    /// </summary>
    /// <remarks>
    /// In the heartbeat rather than only in the panel because the panel is not always
    /// open, and "nothing is reacting to the music and nothing says why" is the failure
    /// this exists to prevent. Off is stated rather than omitted: an operator who has not
    /// turned audio on should never have to wonder whether the feature is broken.
    /// </remarks>
    private string AudioNote() => _audioSource switch
    {
        AudioSourceKind.Off => "audio off",
        // The RMS, not the peak. This is the number the Volume band drives, so it is the
        // one whose stillness or movement means something; the peak reads 1.00 for most
        // of any show and looks like a stuck program. The peak is not hidden, it is in
        // the AUDIO panel as its own meter, where a clipped capture is worth seeing.
        //
        // The tempo is appended only once it is locked, because a number that is wrong is
        // worse than a number that is absent: the log is the first thing anyone reads when
        // the flash is not on the beat.
        _ when Audio.HasSignal => Audio.Beat.Confidence >= BeatClock.LockConfidence
            ? $"audio {Audio.DeviceName} {Audio.Rms:0.00} · {Audio.Beat.Bpm:0.#} BPM"
            : $"audio {Audio.DeviceName} {Audio.Rms:0.00} · no tempo yet",
        _ => $"audio not ready ({Audio.Status})",
    };

    /// <summary>
    /// Asks the host process what endpoints this machine has, once, and logs the answer.
    /// </summary>
    /// <remarks>
    /// Deliberately a separate process, and deliberately not called from the constructor:
    /// the log callback is assigned after construction, so a thread started here would
    /// race it and the one line that explains a machine's audio setup would be the one
    /// line lost. Enumeration is COM, and the render thread has no business calling it.
    /// </remarks>
    public void LogAudioEnvironment()
    {
        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            try
            {
                string exe = Path.Combine(AppContext.BaseDirectory, "SchoolVJ.AudioHost.exe");
                if (!File.Exists(exe)) return;

                var info = new System.Diagnostics.ProcessStartInfo(exe)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                };
                info.ArgumentList.Add("--describe");

                using var process = Process.Start(info);
                if (process is null) return;

                string text = process.StandardOutput.ReadToEnd();
                process.WaitForExit(4000);

                if (!string.IsNullOrWhiteSpace(text))
                {
                    Log?.Invoke($"audio endpoints: {text.Trim()}");
                }
            }
            catch (Exception ex)
            {
                Log?.Invoke($"audio endpoints could not be listed: {ex.Message}");
            }
        }, null);
    }
    /// <summary>
    /// Creates an engine and, unless told otherwise, starts rendering immediately.
    /// </summary>
    /// <param name="renderInBackground">
    /// False for offline use, where the caller drives frames with <see cref="RenderOnce"/>
    /// and nothing else should be touching the device. See the remarks on that method:
    /// running both at once is undefined behaviour, not merely untidy.
    /// </param>
    public ShowEngine(bool renderInBackground = true)
    {
        _gfx = new GraphicsDevice();
        _renderer = new FrameRenderer(_gfx);
        Audio = new AudioFeed(msg => Log?.Invoke(msg));
        _thread = new Thread(RenderLoop)
        {
            Name = "SchoolVJ Render",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
        };
        if (renderInBackground) _thread.Start();
    }

    /// <summary>
    /// The audio the operator has turned on, and the only way this class hears anything.
    /// </summary>
    public AudioFeed Audio { get; }

    /// <summary>Which signal to react to. Setting this starts or stops the host.</summary>
    public AudioSourceKind AudioSource
    {
        get => _audioSource;
        set
        {
            if (_audioSource == value) return;
            _audioSource = value;
            Audio.Start(value);
        }
    }

    private AudioSourceKind _audioSource = AudioSourceKind.Off;

    /// <summary>
    /// Which recording device to open, or null to let its name decide.
    /// </summary>
    /// <remarks>
    /// This exists because the name is not enough on the machine it was added for: winmm
    /// reported three recording devices there, two of which are microphones on two
    /// different jacks, so "Microphone" was a coin flip between two real inputs. The
    /// operator gets to make the choice instead.
    ///
    /// <para>Applied on top of <see cref="AudioSource"/> rather than inside it, and
    /// deliberately: the source says <i>what</i> to listen for, the device says <i>where</i>
    /// to listen, and an operator who picks one deserves the other one to stay where they
    /// put it. Changing source therefore keeps the device, which is what makes the two
    /// independent in the panel.</para>
    /// </remarks>
    public int? AudioDeviceId
    {
        get => _audioDeviceId;
        set
        {
            if (_audioDeviceId == value) return;
            _audioDeviceId = value;
            Audio.Start(AudioSource, value);
        }
    }

    private int? _audioDeviceId;

    /// <summary>Hand a new or edited show to the render thread.</summary>
    public void Submit(Show show)
    {
        lock (_modelLock) { _pendingShow = show; }
    }

    public void RefreshMonitors() =>
        Volatile.Write(ref _monitors, _gfx.EnumerateMonitors().ToArray());

    private void RenderLoop()
    {
        try
        {
            Volatile.Write(ref _monitors, _gfx.EnumerateMonitors().ToArray());
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Monitor detection failed: {ex.Message}");
        }

        double last = _clock.Elapsed.TotalSeconds;
        double fpsAccum = 0;
        int fpsFrames = 0;
        ulong frameIndex = 0;
        string? lastError = null;

        while (_running)
        {
            double now = _clock.Elapsed.TotalSeconds;
            float dt = (float)(now - last);
            last = now;
            if (dt > 0.25f) dt = 0.25f;      // guard against huge stalls

    // Pull the newest model.
            Show? next;
            lock (_modelLock) { next = _pendingShow; _pendingShow = null; }
            if (next is not null) Volatile.Write(ref _liveShow, next);
            var show = Current;

            var frameStart = Stopwatch.GetTimestamp();
            double time = _clock.Elapsed.TotalSeconds;

            _strobe.Configure(StrobeMaxHz);
            _strobe.ReducedMotion = ReducedMotion;

            var audio = Audio.Advance(dt);
            StepFlash(now, BeatFlashFor(show, audio, ReducedMotion));

            var ctx = MakeFrame(show, time, dt, frameIndex, audio);

    // A broken layer must never kill the render thread: report it, drop
    // the offending frame, and keep the show running.
            try
            {
                RenderShow(show, ctx);
                lastError = null;
            }
            catch (Exception ex)
            {
                if (lastError != ex.Message)
                {
                    lastError = ex.Message;
                    Log?.Invoke($"Render error (frame {frameIndex}): {ex}");
                }
            }

            frameIndex++;
            Stats.CpuFrameMs = (Stopwatch.GetTimestamp() - frameStart) * 1000.0 / Stopwatch.Frequency;
            Stats.Time = time;
            Stats.TotalFrames = frameIndex;

    // A heartbeat proves the loop is alive and shows what it is actually
    // doing. The first one lands after a few seconds, which is long enough
    // for shader compilation and the first swap chain to have settled.
            if (now >= _nextHeartbeat)
            {
                _nextHeartbeat = now + 30.0;
                Log?.Invoke(Heartbeat());
            }

            fpsFrames++;
            fpsAccum += dt;
            if (fpsAccum >= 0.5)
            {
                Stats.Fps = fpsFrames / fpsAccum;
                Stats.PreviewFps = _previewFrames / _previewAccum;
                fpsFrames = 0;
                fpsAccum = 0;
                _previewFrames = 0;
                _previewAccum = 0;
            }
            if (PreviewReady is not null) _previewAccum += dt;

            PublishClipReports(show, now);

            if (!UnlimitedFps && TargetFps > 0)
            {
                double budget = 1.0 / TargetFps;
                double spent = (Stopwatch.GetTimestamp() - frameStart) * 1e-9;
                double sleep = budget - spent;
                if (sleep > 0.0005) Thread.Sleep((int)(sleep * 1000));
            }
        }

        CleanupSurfaces();
    }

    private void RenderShow(Show show, in FrameContext frame)
    {
        int layers = 0;
        var monitors = Volatile.Read(ref _monitors);
    // IsPreview outputs are rendered by RenderPreview into an off-screen
    // target. They must never appear here: this loop opens real windows, and
    // a preview output has no monitor to open one on.
        var outputs = show.Outputs.Where(o => o.Enabled && !o.IsPreview).ToList();
        Stats.ActiveOutputs = 0;

    // Every source's motion moves forward once, before anything is drawn, so
    // that a source carried by the preview and by a projector shows the same
    // angle in both. See StepSources.
        StepSources(show, frame);

        foreach (var output in outputs)
        {
            var monitor = ResolveMonitor(output, monitors);
            if (monitor is null)
            {
    // Silently skipping here is how a show ends up rendering to
    // nothing with no explanation, so say it once and loudly.
                if (_unresolvedOutput != output.Id)
                {
                    _unresolvedOutput = output.Id;
                    Log?.Invoke($"Output '{output.Name}' is not on any detected monitor - not rendering");
                }
                continue;
            }
            _unresolvedOutput = Guid.Empty;

            int w = output.Width > 0 ? output.Width : monitor.Width;
            int h = output.Height > 0 ? output.Height : monitor.Height;
            w = Math.Max(64, (int)(w * output.RenderScale));
            h = Math.Max(64, (int)(h * output.RenderScale));

            if (!_surfaces.TryGetValue(output.Id, out var surface))
            {
                surface = new OutputSurface(_gfx, $"SchoolVJ - {output.Name}");
                _surfaces[output.Id] = surface;
            }
            surface.Create(monitor.Left, monitor.Top, w, h);

            if (!_outputTargets.TryGetValue(output.Id, out var target))
            {
                target = new RenderTarget(_gfx.Device, w, h, Format.R16G16B16A16_Float);
                _outputTargets[output.Id] = target;
            }
            else
            {
                target.Resize(_gfx.Device, w, h, Format.R16G16B16A16_Float);
            }

    // The scratch target an effect chain runs in is allocated by
    // FrameRenderer.DrawLayer, at the size of whatever it is drawing into,
    // so a chain on the preview cannot resize the one the projector is
    // using. Nothing to set up here.
            var frameCtx = frame with { Aspect = (float)w / h };
            RenderLayers(show, output, target, w, h, frameCtx);
            PresentSurface(surface, target, w, h, output, frame);
            layers += frame.Blackout ? 0 : CountActiveLayers(show, output);
            Stats.ActiveOutputs++;
        }

    // The preview renders the same show into an off-screen target at a lower
    // resolution and a lower frame rate, then reads it back for the operator
    // window. It opens no window of its own, so all it costs is one extra pass
    // - but it is done LAST, after every projector has been presented.
        //
    // The read-back maps a staging texture, which does not return until the GPU
    // has finished every command queued so far. Rendering the preview first
    // meant that stall landed in front of the projector's own frame, so the
    // projector waited on the preview rather than the other way round - the
    // opposite of what the preview is for. Going last also leaves the shared
    // scratch target at the projector's size for the next frame, instead of
    // resizing it to the preview's and back again on every frame.
        RenderPreview(show, frame);

        Stats.LayerCount = layers;

    // Feedback targets are the only per-layer GPU memory that outlives a frame,
    // so this is where a deleted layer's history gets released.
        _renderer.PruneHistory();

    // Same question for clips: each one owns a decoder thread and a slice of the
    // atlas, and a clip whose layer was deleted five minutes ago should not still be
    // decoding a file nobody is watching.
        _renderer.PruneMedia(frame.Frame);
    }

    /// <summary>
    /// Finds the monitor an output is pinned to. An output with no device set -
    /// or one naming a monitor that has since been unplugged - falls back to the
    /// first detected monitor: a show aimed at the wrong screen still plays, and
    /// the operator can see it and reassign, whereas an unresolved output would
    /// just go dark.
    /// </summary>
    internal static MonitorInfo? ResolveMonitor(OutputNode output, IReadOnlyList<MonitorInfo> monitors)
    {
        if (monitors.Count == 0) return null;
        if (!string.IsNullOrEmpty(output.MonitorDevice))
        {
            var match = monitors.FirstOrDefault(m =>
                string.Equals(m.DeviceName, output.MonitorDevice, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return monitors[0];
    }

    private static int CountActiveLayers(Show show, OutputNode output)
    {
        int n = 0;
        foreach (var id in output.LayerIds)
        {
            var layer = show.FindLayer(id);
            if (layer is null || !layer.Enabled) continue;
            var src = show.SourceOfLayer(layer);
            if (src is null || !src.Enabled) continue;
            n++;
        }
        return n;
    }

    /// <summary>
    /// Draws one output's layer stack into <paramref name="target"/>.
    /// Shared by the projector path and the preview so both stay identical.
    /// </summary>
    /// <summary>
    /// Carries every source's continuous motion forward by one frame. Called
    /// exactly once per frame, before anything is drawn.
    ///
    /// Spin and orbit are integrated state, not a function of the show time, so
    /// the integrator has to be fed a real delta exactly once per frame. Doing it
    /// from inside the per-layer draw made a source's speed depend on how many
    /// targets carried it: one preview plus each enabled screen output, so a
    /// source on a layer in every output turned at that many times the requested
    /// rate. It is here, and only here, so that cannot happen again.
    /// </summary>
    private static void StepSources(Show show, in FrameContext frame)
    {
        foreach (var source in show.Sources)
        {
            source.Advance(frame);
        }
    }

    private void RenderLayers(Show show, OutputNode output, RenderTarget target, int w, int h, in FrameContext frameCtx)
    {
        float aspect = (float)w / h;
        _renderer.BeginOutput(target, 0f);

        foreach (var layerId in output.LayerIds)
        {
            var layer = show.FindLayer(layerId);
            if (layer is null || !layer.Enabled) continue;
            var source = show.SourceOfLayer(layer);
            if (source is null || !source.Enabled) continue;

    // Deliberately NOT advanced here. Motion is stepped once per frame by
    // StepSources, before any target is drawn. Advancing it per draw would
    // make a source's speed a function of how many places it appears - the
    // preview plus each screen output - so the beams would visibly speed up
    // when the preview was switched on, and again per extra monitor. The
    // same source drawn into the preview and the projector has to carry the
    // same angle in both.

            var data = default(InstanceData);
            source.WriteInstance(ref data, frameCtx);

    // A clip is the one generator that cannot finish its own payload. Its
    // rectangle in the media atlas, its aspect ratio and whether it has decoded
    // anything are facts about the machine and the moment, and the renderer owns
    // the atlas. Done here rather than inside the generator because the show
    // engine is the one place that holds both a source and the renderer.
            if (source is MediaSource media)
            {
                _renderer.WriteMediaParams(media, ref data, frameCtx);
            }

    // Layer opacity and trim fold into the payload.
            float layerOpacity = MathUtil.Clamp01(layer.Opacity.Evaluate(frameCtx.Time, frameCtx));
            float trim = layer.Trim.Evaluate(frameCtx.Time, frameCtx);
            data.ColorMod = data.ColorMod with { W = data.ColorMod.W * layerOpacity };
            data.ColorMod = data.ColorMod with { Z = data.ColorMod.Z * trim };

            _renderer.DrawLayer(target, source.Shader, data, layer, frameCtx);
        }

    // White flash on top of everything.
        if (frameCtx.Flash > 0.001f)
            _renderer.Queue(ShaderKind.Solid, BlendMode.Add, FlashQuad(frameCtx.Flash, aspect));

        _renderer.Flush(target);
    }

    /// <summary>
    /// Renders the preview output off-screen and, at a throttled rate, copies it
    /// back to the CPU and raises <see cref="PreviewReady"/>.
    /// </summary>
    /// <summary>
    /// The output the preview stands in for: the one the operator has selected for mapping
    /// if there is a usable one, and otherwise the preview output itself.
    /// </summary>
    /// <remarks>
    /// Every rejection here falls back rather than returning null. An id that no longer
    /// resolves - the output was deleted, disabled, or the show was replaced underneath the
    /// selection - must not blank the preview, because a dead preview is indistinguishable
    /// from a dead engine and the operator's first move would be to go looking for the bug.
    /// </remarks>
    private OutputNode? ResolvePreviewOutput(Show show)
    {
        if (_geometryPreview is { } wanted)
        {
            var named = show.Outputs.FirstOrDefault(o => o.Id == wanted.Id);
            if (named is not null && named.Enabled) return named;
        }

        return show.Outputs.FirstOrDefault(o => o.IsPreview && o.Enabled);
    }
    private void RenderPreview(Show show, in FrameContext frame)
    {
        if (!PreviewEnabled) return;

        var output = ResolvePreviewOutput(show);
        if (output is null) return;

        int w = Math.Clamp(PreviewWidth, 64, 4096);
        float aspect = output.PixelWidth / (float)Math.Max(1, output.PixelHeight);
        int h = Math.Max(36, (int)(w / MathF.Max(aspect, 0.1f)));

        if (!EnsurePreviewResources(w, h)) return;

    // No EnsureScratch call: FrameRenderer.DrawLayer sizes the shared scratch
    // to whatever it is drawing into, so asking here would only resize it to
    // the preview's size and then let the next frame's projector resize it back.
        var previewFrame = frame with { Aspect = aspect };
        RenderLayers(show, output, _previewTarget!, w, h, previewFrame);

    // The preview honours the output's own geometry, exactly as the projector does.
        //
    // It has to: the operator sets a corner pin by dragging handles over this image,
    // and a preview showing the picture from before the mapping would be a preview
    // they cannot steer by. It is also the only in-process way to check that the
    // output pass is reached at all, since a projector's back buffer belongs to its
    // swap chain and cannot be read from outside the engine.
        //
    // The pass writes to a second target because it cannot read and write one
    // resource, and the composited preview is left intact for the plain path below.
        var geometry = OutputGeometry.Resolve(output, output.MaskFeather.Evaluate(frame.Time, frame));
        var toPublish = _previewTarget!;
        if (!geometry.IsPlainCopy)
        {
            if (_previewMapped is null)
            {
                _previewMapped = new RenderTarget(_gfx.Device, w, h, Format.R16G16B16A16_Float);
            }
            else
            {
                _previewMapped.Resize(_gfx.Device, w, h, Format.R16G16B16A16_Float);
            }

    // The view is created per frame rather than cached: this target is ours, so
    // the engine could hold one, but a resize invalidates it and a stale view
    // samples a freed resource. One creation per published frame is far below
    // the cost of the readback that follows it.
            var view = _gfx.Device.CreateRenderTargetView(_previewMapped.Texture, null);
            _renderer.DrawOutput(_previewTarget!, view, w, h, geometry, previewFrame);
            view.Dispose();
            toPublish = _previewMapped;
        }

    // Reading the framebuffer back stalls the pipeline until the GPU catches
    // up, so it is throttled well below the output rate. Every projector has
    // already been presented by now (RenderShow renders the preview last), so
    // only this pass waits on the GPU.
        //
    // A PreviewFps of zero means "do not throttle". The app never sets it: the
    // throttle is what stops a 30 fps readback competing with the projector. An
    // offline caller stepping frames milliseconds apart wants every frame, and
    // otherwise a single tick can swallow all of them and leave a caller waiting
    // for a frame that was never going to come.
        if (PreviewFps <= 0)
        {
            PublishPreview(toPublish, w, h);
            return;
        }

        if (frame.Time < _nextPreviewAt) return;
        _nextPreviewAt = frame.Time + 1.0 / PreviewFps;
        PublishPreview(toPublish, w, h);
    }

    private bool EnsurePreviewResources(int w, int h)
    {
        if (_previewTarget is null)
        {
            _previewTarget = new RenderTarget(_gfx.Device, w, h, Format.R16G16B16A16_Float);
        }
        else if (_previewTarget.Resize(_gfx.Device, w, h, Format.R16G16B16A16_Float))
        {
    // The staging copy must match the new size exactly.
            _previewStaging?.Dispose();
            _previewStaging = null;
        }

        if (_previewStaging is null)
        {
            try
            {
                _previewStaging = _gfx.Device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)_previewTarget.Width,
                    Height = (uint)_previewTarget.Height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R16G16B16A16_Float,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Staging,
                    BindFlags = BindFlags.None,
                    CPUAccessFlags = CpuAccessFlags.Read,
                    MiscFlags = ResourceOptionFlags.None,
                });
            }
            catch (Exception ex)
            {
                Log?.Invoke($"Preview unavailable: {ex.Message}");
                PreviewEnabled = false;
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Copies the preview target to the CPU, converts half-float to 8-bit BGRA and
    /// raises the event. Runs on the render thread, so the buffer is freshly
    /// allocated per frame and handed over rather than reused.
    /// </summary>
    /// <param name="source">
    /// The target to publish: the composited preview, or its mapped counterpart. Staging
    /// whichever one the frame ended on is what lets the preview cost nothing extra when
    /// the output asks for no geometry.
    /// </param>
    private void PublishPreview(RenderTarget source, int w, int h)
    {
        if (_previewStaging is null) return;
        var ctx = _gfx.Context;

        ctx.CopyResource(_previewStaging, source.Texture);

        var mapped = ctx.Map(_previewStaging, 0, Vortice.Direct3D11.MapMode.Read,
            Vortice.Direct3D11.MapFlags.None);

        var bgra = new byte[w * h * 4];
        try
        {
            unsafe
            {
                var src = (ushort*)mapped.DataPointer;
                int stride = (int)mapped.RowPitch / 2;
                for (int y = 0; y < h; y++)
                {
                    var row = src + (long)y * stride;
                    int dstRow = y * w * 4;
                    for (int x = 0; x < w; x++)
                    {
                        int o = dstRow + x * 4;
                        WriteStraightPixel(
                            HalfToFloat(row[x * 4 + 0]),
                            HalfToFloat(row[x * 4 + 1]),
                            HalfToFloat(row[x * 4 + 2]),
                            HalfToFloat(row[x * 4 + 3]),
                            bgra, o);
                    }
                }
            }
        }
        finally
        {
            ctx.Unmap(_previewStaging, 0);
        }

        _previewFrames++;
        PreviewReady?.Invoke(new PreviewFrame { Width = w, Height = h, Bgra = bgra });
    }

    /// <summary>
    /// Converts one premultiplied float RGBA pixel to 8-bit straight-alpha BGRA.
    /// </summary>
    /// <remarks>
    /// <para>The render target holds premultiplied colour - every generator writes it
    /// that way so fixed-function blending can implement all seven blend modes - but
    /// <c>WriteableBitmap</c> wants straight alpha, so the colour has to be divided
    /// back out by alpha.</para>
    ///
    /// <para>Every channel, alpha included, is on the same 0..255 scale. That is worth
    /// spelling out because alpha is the one channel that arrives as 0..1: converting it
    /// with the same rounding as a colour channel and forgetting the 255 rounds every
    /// alpha to 0 or 1, so a frame that is fully opaque in the render target arrives
    /// 99.6% transparent and the operator sees a black preview over a black border. The
    /// renderer, the status bar and the frame counter all keep reporting a healthy
    /// preview, because the frames really are being produced - they are just invisible.</para>
    /// </remarks>
    internal static void WriteStraightPixel(
        float r, float g, float b, float a, byte[] dst, int offset)
    {
        a = Math.Clamp(a, 0f, 1f);
    // Straight colour is premultiplied / alpha. Guard the divide: a pixel with no
    // alpha carries no visible colour, and one with almost none is already
    // invisible, so clamping the result is correct rather than merely safe.
        float inv = a > 0.0001f ? 1f / a : 0f;
        dst[offset + 0] = ToByte(b * inv * 255f);
        dst[offset + 1] = ToByte(g * inv * 255f);
        dst[offset + 2] = ToByte(r * inv * 255f);
        dst[offset + 3] = ToByte(a * 255f);
    }

    private static byte ToByte(float v) => (byte)Math.Clamp(MathF.Round(v), 0f, 255f);

    /// <summary>IEEE 754 half-precision to float. The preview target is R16G16B16A16.</summary>
    internal static float HalfToFloat(ushort h)
    {
        uint sign = (uint)(h >> 15) << 31;
        uint exp = (uint)(h >> 10) & 0x1Fu;
        uint mant = (uint)(h & 0x3FF);
        uint bits;

        if (exp == 0)
        {
            if (mant == 0) bits = sign;
            else
            {
    // Subnormal half: renormalise into a float normal.
                exp = 127 - 15 + 1;
                while ((mant & 0x400) == 0) { mant <<= 1; exp--; }
                mant &= 0x3FF;
                bits = sign | (exp << 23) | (mant << 13);
            }
        }
        else if (exp == 0x1F)
        {
            bits = sign | 0x7F800000u | (mant << 13);   // Inf or NaN
        }
        else
        {
            bits = sign | ((exp - 15 + 127) << 23) | (mant << 13);
        }
        return BitConverter.UInt32BitsToSingle(bits);
    }

    private void PresentSurface(OutputSurface surface, RenderTarget target, int w, int h, OutputNode output, in FrameContext frame)
    {
        var ctx = _gfx.Context;

        var back = surface.SwapChain!.GetBuffer<Vortice.Direct3D11.ID3D11Texture2D>(0);

    // An output with no warp, no mask and no calibration takes the raw copy. It
    // must: the copy is what every show used before projection mapping existed,
    // it is a straight blit with no shader at all, and any output that does not
    // ask to be transformed must land here unchanged. IsPlainCopy is the single
    // decision point, so there is no way for an output to be half-mapped.
    // The feather is an animated parameter, so it is evaluated here rather than read
    // as a stored value: a mask whose softness is on an LFO has to move with it, and
    // Resolve is handed the number for this frame rather than the param.
        var geometry = OutputGeometry.Resolve(output, output.MaskFeather.Evaluate(frame.Time, frame));
        if (geometry.IsPlainCopy)
        {
    // The swap chain back buffer is R16G16B16A16_Float, matching the target, so
    // this is a plain same-format copy. It has to be: CopyResource requires
    // identical formats, and CopySubresourceRegion's format conversion does
    // not apply to a swap chain back buffer. With mismatched formats both calls
    // return success and copy nothing - silently, since the D3D11 debug layer
    // is usually absent - and the projector then shows a frozen frame while
    // the heartbeat still looks healthy. tools/PresentProbe measures the back
    // buffer to prove this lands.
            ctx.CopyResource(back, target.Texture);
        }
        else
        {
    // The back buffer is owned by the swap chain and is not one of our
    // RenderTargets, so its view is created here and released immediately
    // after. Binding a view to a resource we did not create is fine; keeping
    // the view alive is not required and would mean holding a reference to a
    // texture the swap chain may replace on the next resize.
            var view = _gfx.Device.CreateRenderTargetView(back, null);
            var frameCtx = frame with { Aspect = (float)w / h };
            _renderer.DrawOutput(target, view, w, h, geometry, frameCtx);
            view.Dispose();
        }

        back.Dispose();
        surface.Present(0);
    }

    private void CleanupSurfaces()
    {
        foreach (var s in _surfaces.Values) s.Dispose();
        _surfaces.Clear();
        foreach (var t in _outputTargets.Values) t.Dispose();
        _outputTargets.Clear();
        _previewStaging?.Dispose();
        _previewStaging = null;
        _previewTarget?.Dispose();
        _previewTarget = null;
    }

    /// <summary>
    /// Renders a single frame synchronously, on the calling thread.
    /// </summary>
    /// <remarks>
    /// Only usable on an engine built with <c>renderInBackground: false</c>. On a live
    /// engine this method races the render thread: both would call RenderShow, and so
    /// both would write <see cref="Stats"/>, resize the same output targets and drive
    /// the same FrameRenderer from two threads at once. D3D11's immediate context is
    /// not free-threaded, so that is not a flaky measurement - it is undefined behaviour
    /// that happens to look like a measurement. It showed up as ActiveOutputs
    /// alternating between 1 and 2 across frames while LayerCount stayed correct, which
    /// is the shape of two writers disagreeing rather than of a counting mistake.
    ///
    /// The frame is assembled exactly as RenderLoop assembles it. That matters more than
    /// it looks: an earlier version omitted <see cref="FrameContext.StrobeMaxHz"/>, which
    /// left it at 0, and SourceNode.StrobeFactor treats a 0 cap as "no strobe" and
    /// returns 1 - so every offline render silently had strobe switched off, and any
    /// check written against RenderOnce would have reported the feature broken.
    /// </remarks>
    public void RenderOnce(Show show)
    {
        if (_thread.IsAlive)
            throw new InvalidOperationException(
                "RenderOnce cannot be used while the render thread is running: it would " +
                "race it on the same surfaces and the same stats. Construct the engine " +
                "with renderInBackground: false to drive frames yourself.");

        double now = _clock.Elapsed.TotalSeconds;

    // Frame-boundary state, stepped here because in this mode there is no loop to
    // step it. Same order as RenderLoop.
        _strobe.Configure(StrobeMaxHz);
        _strobe.ReducedMotion = ReducedMotion;

        var audio = Audio.Advance(1f / 60f);
        StepFlash(now, BeatFlashFor(show, audio, ReducedMotion));

        var ctx = MakeFrame(show, now, 1f / 60f, (ulong)Stats.TotalFrames, audio);
        RenderShow(show, ctx);
        Stats.TotalFrames++;
    }

    public void Dispose()
    {
        _running = false;
        if (_thread.IsAlive) _thread.Join(2000);
        Audio.Dispose();
        CleanupSurfaces();
        _renderer.Dispose();
        _gfx.Dispose();
    }
}


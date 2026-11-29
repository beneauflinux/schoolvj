using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SchoolVJ.Core;
using SchoolVJ.Engine;
using SchoolVJ.Graphics;
using SchoolVJ.Graphics.Media;

namespace SchoolVJ.App;

/// <summary>
/// Owns the engine, the current show, and the bridge between the render thread
/// and the UI thread.
///
/// The render thread never touches a WPF object. Preview frames arrive on that
/// thread as a byte array and go to the operator's screen through a
/// <see cref="PreviewPublisher"/>, which owns the hand-over in both directions.
/// </summary>
public sealed class ShowEngineHost : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly ShowEngine _engine;

    private readonly PreviewPublisher _preview;

    public ShowEngineHost(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _logPath = App.LogPath;
        TrimLog();

        _engine = new ShowEngine();
        Note($"adapter: {_engine.Graphics.AdapterName}");
        // Every display, not just the first. With two projectors attached, "which screen
        // is this output on" is the first question an operator has, and a log that
        // reported one display's name answered a different question than the one being
        // asked. The count alone also hid the case that matters most here: a second
        // display being present but inactive, which is why each entry carries its own
        // state rather than the summary count implying all of them are usable.
        Note($"monitors: {_engine.Monitors.Count}");
        foreach (var mon in _engine.Monitors)
        {
            Note($"  {mon.DeviceName} {mon.Width}x{mon.Height} at ({mon.Left},{mon.Top}) " +
                 $"{mon.RefreshHz:0}Hz primary={mon.IsPrimary} active={mon.IsActive} " +
                 $"({mon.FriendlyName})");
        }
        Note(SafetyNotice.NoLaserWarning);

        // What this machine can actually decode, asked of the driver. Media
        // Foundation picks its decoder per file and does not report the choice
        // back, so this is the only honest statement available about "hardware
        // video decode" - it says which profiles the GPU accepts, and nothing
        // more than that.
        try
        {
            Note($"video decode: {VideoDecoderSupport.Describe(_engine.Graphics.Device)}");
        }
        catch (Exception ex)
        {
            Note($"video decode capability could not be read: {ex.Message}");
        }

        _engine.Log += msg => { WriteLog(msg); Post(() => SetStatus(msg, warn: true)); };

        _preview = new PreviewPublisher(action => Post(action));
        _engine.PreviewReady += OnPreviewFrame;

        // After the log callback is wired, so the line cannot be lost to the race, and
        // in a separate process, so a fault enumerating sound devices cannot take the
        // render thread with it. One line at startup saying what this machine has is
        // the first thing anybody wants when audio reactivity does nothing.
        _engine.LogAudioEnvironment();

        Show = LoadInitialShow();
        PushShow();

        // State the loaded show on startup. A show that opens as zero layers or
        // zero outputs is the failure that actually reaches a user, so the log
        // has to say which file was loaded and whether anything can reach a screen.
        var enabledOutputs = Show.Outputs.Count(o => o.Enabled && !o.IsPreview);
        Note(
            $"show '{Show.Name}': {Show.Sources.Count} sources, {Show.Layers.Count} layers, " +
            $"{enabledOutputs} screen output(s)" +
            (enabledOutputs == 0 ? "  <-- nothing will reach a projector" : string.Empty));

        _engine.TargetFps = Show.Settings.TargetFps;
        _engine.PreviewWidth = Show.Settings.PreviewWidth;
        _engine.PreviewFps = Show.Settings.PreviewFps;
        _engine.StrobeMaxHz = Show.StrobeCapHz;
    }

    public ShowEngine Engine => _engine;
    public Show Show { get; private set; }

    public event Action<string, bool, bool>? StatusChanged;

    /// <summary>Raised for every log line, on the UI thread.</summary>
    public event Action<string>? Log;

    // ---- log file -----------------------------------------------------------
    // A live show has no room for a "something went wrong" dialog, but a fault
    // three seconds after the operator has walked off stage still has to be
    // diagnosable. Every line also goes to the log panel.

    private static string AppDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SchoolVJ");

    private readonly string _logPath;
    private readonly object _logLock = new();

    /// <summary>
    /// Lines raised before the operator window existed to receive them.
    /// </summary>
    private readonly List<string> _startupLines = new();
    private bool _logLive;

    /// <summary>Records a line in the log file and shows it in the log panel.</summary>
    /// <remarks>
    /// Startup is the awkward part. The engine, the decoder capability probe and the
    /// adapter readout all run inside this constructor, before the window that subscribes
    /// to <see cref="Log"/> has been built. Raising an event at nobody is how "this GPU
    /// cannot decode H.265" ends up written to a file nobody opens, so anything logged
    /// before <see cref="AttachLog"/> is queued and replayed the moment the window says
    /// it is listening.
    /// </remarks>
    public void Note(string message)
    {
        WriteLog(message);
        if (_logLive) Log?.Invoke(message);
        else _startupLines.Add(message);
    }

    /// <summary>
    /// Called by the window once it has subscribed to <see cref="Log"/>. Replays
    /// everything said during startup so the panel opens showing what already happened.
    /// </summary>
    public void AttachLog()
    {
        _logLive = true;
        foreach (var line in _startupLines) Log?.Invoke(line);
        _startupLines.Clear();
    }

    private void WriteLog(string message)
    {
        try
        {
            lock (_logLock)
                File.AppendAllText(_logPath, $"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}");
        }
        catch
        {
            // Diagnostics must never be the reason a show stops.
        }
    }

    private void TrimLog()
    {
        try
        {
            if (!File.Exists(_logPath)) return;
            var info = new FileInfo(_logPath);
            if (info.Length < 2 * 1024 * 1024) return;

            // Keep the tail: the interesting part is the run that just failed.
            string[] lines = File.ReadAllLines(_logPath);
            File.WriteAllLines(_logPath, lines.Skip(Math.Max(0, lines.Length - 2000)));
        }
        catch
        {
        }
    }

    public void SetStatus(string text, bool danger = false, bool warn = false) =>
        StatusChanged?.Invoke(text, danger, warn);
    private void Post(Action action)
    {
        if (_dispatcher.CheckAccess()) action();
        else _dispatcher.BeginInvoke(action, DispatcherPriority.Normal);
    }

    /// <summary>
    /// Hands the current show to the render thread. Cheap: the engine keeps the
    /// reference and reads it on its own thread, so an edit is visible on the
    /// next frame without a copy.
    /// </summary>
    public void PushShow() => _engine.Submit(Show);

    public void SetShow(Show show)
    {
        Show = show;
        PushShow();
    }

    /// <summary>
    /// Fires the one-shot white flash. Deliberately thin: the engine owns the latch
    /// and the rate limit, and the operator gets a reminder the first time because
    /// a projector pointed at an audience is a real safety surface.
    /// </summary>
    public void TriggerFlash(float peak = 1f, float seconds = 0.15f)
    {
        if (!_flashWarned)
        {
            _flashWarned = true;
            Note(SafetyNotice.StrobeWarning);
        }
        _engine.TriggerFlash(peak, seconds);
        SetStatus($"flash {peak:0.##} for {seconds * 1000:0} ms", warn: true);
    }
    private bool _flashWarned;

    public void LoadDemo()
    {
        var demo = DemoShowFactory.Create();
        AttachFirstMonitor(demo);
        SetShow(demo);
    }

    /// <summary>
    /// Makes every projector output resolvable against the displays actually attached.
    /// </summary>
    /// <remarks>
    /// An output is pinned to a DXGI device name, and a saved project therefore carries
    /// the name of the screen it was mapped on. That name is not portable: the same
    /// project opened on a different machine, or after a cable moved, names a display
    /// that is no longer there, and the engine's response is to log that it is not
    /// rendering and show nothing at all. For a projector that is the worst possible
    /// failure - the operator sees a black screen and a log line, and has to guess.
    ///
    /// So an unresolvable pin is moved to the first usable display and said out loud.
    /// Not silently: the mapping on that projector is then whatever the project last
    /// saved, not what the room needs, and an operator who assumes the corners are still
    /// aligned will aim a mapped image at the wrong surface.
    /// </remarks>
    public void AttachFirstMonitor(Show show)
    {
        var monitors = _engine.Monitors;
        if (monitors.Count == 0) return;

        // An inactive display enumerates but cannot be presented to, so falling back to
        // it would leave the projector just as dark while looking like a fix.
        var usable = monitors.Where(m => m.IsActive).ToList();
        if (usable.Count == 0) usable = monitors.ToList();

        foreach (var o in show.Outputs)
        {
            if (o.IsPreview) continue;

            if (string.IsNullOrEmpty(o.MonitorDevice))
            {
                o.MonitorDevice = usable[0].DeviceName;
                continue;
            }

            bool found = monitors.Any(m =>
                string.Equals(m.DeviceName, o.MonitorDevice, StringComparison.OrdinalIgnoreCase));
            if (found) continue;

            var was = o.MonitorDevice;
            o.MonitorDevice = usable[0].DeviceName;
            Note($"output '{o.Name}' was pinned to {was}, which is not attached; " +
                 $"using {usable[0].DeviceName} instead - check its mapping");
        }
    }

    private Show LoadInitialShow()
    {
        // A previously saved project, if there is one and it still parses.
        string? last = TryReadLastProject();
        if (last is not null)
        {
            try
            {
                var show = ProjectSerializer.Load(last);
                AttachFirstMonitor(show);
                Note($"opened project: {last}");
                return show;
            }
            catch (Exception ex)
            {
                SetStatus($"could not open {Path.GetFileName(last)}: {ex.Message}", warn: true);
            }
        }
        var demo = DemoShowFactory.Create();
        AttachFirstMonitor(demo);
        Note("no saved project found; loaded the demo show");
        return demo;
    }

    private string? TryReadLastProject()
    {
        try
        {
            string path = Path.Combine(AppDataDir, "last-project.txt");
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    public void RememberProject(string path)
    {
        try
        {
            Directory.CreateDirectory(AppDataDir);
            File.WriteAllText(Path.Combine(AppDataDir, "last-project.txt"), path);
        }
        catch
        {
            // Remembering the last file is a convenience, never a failure.
        }
    }

    // ---- preview ------------------------------------------------------------

    /// <summary>Runs on the render thread.</summary>
    private void OnPreviewFrame(PreviewFrame frame)
    {
        // A frame whose byte count disagrees with its own dimensions is not a
        // frame; dropping it is the only safe reading, and the count is checked
        // on this thread rather than on the UI thread so a corrupt array can
        // never reach WritePixels.
        if (frame.Width * 4 * frame.Height != frame.Bgra.Length) return;

        _preview.Offer(frame.Width, frame.Height, frame.Bgra);
    }

    /// <summary>Raised on the UI thread when the preview surface changes size.</summary>
    public event Action<int, int>? PreviewResized
    {
        add => _preview.Resized += value;
        remove => _preview.Resized -= value;
    }

    /// <summary>The live preview surface, or null before the first frame.</summary>
    public WriteableBitmap? PreviewBitmap => _preview.Bitmap;

    public void Dispose()
    {
        _engine.PreviewReady -= OnPreviewFrame;
        _engine.Dispose();
    }
}

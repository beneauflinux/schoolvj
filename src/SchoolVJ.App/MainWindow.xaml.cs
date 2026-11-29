using SchoolVJ.Core;
using SchoolVJ.Core.Sources;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SchoolVJ.App;

public partial class MainWindow : Window
{
    private readonly ShowEngineHost _host;
    private readonly PerformancePads _pads;
    private readonly EffectPanel _effects;
    private readonly DispatcherTimer _statusTimer;

    private readonly List<SourceItem> _sourceItems = new();
    private readonly List<LayerItem> _layerItems = new();
    private readonly List<OutputItem> _outputItems = new();
    private readonly List<SceneItem> _sceneItems = new();
    private readonly List<ParamRow> _paramRows = new();
    private readonly MediaPanel _media;
    private readonly AudioPanel _audio;
    private readonly MappingPanel _mapping;

    private SourceItem? _selectedSource;
    private OutputItem? _selectedOutput;
    private bool _suppressSelection;

    /// <summary>Guards the footer enabled checkbox while the code is setting it.</summary>
    private bool _syncingSourceCheck;

    /// <summary>Whether blackout was already engaged before the window was minimised.</summary>
    private bool _blackoutBeforeMinimize;

    /// <summary>
    /// False until the constructor has finished. WPF raises ValueChanged and
    /// SelectionChanged while XAML is still being loaded - before the engine
    /// exists - so every handler that touches the engine has to be able to say no.
    /// </summary>
    private bool _ready;
    private TimelinePanel? _timeline;

    public MainWindow()
    {
        InitializeComponent();

        _host = new ShowEngineHost(Dispatcher);
        _pads = new PerformancePads(_host);
        _effects = new EffectPanel(EffectChain, r => FindResource(r), () => _host.PushShow(), Post);
        _media = new MediaPanel(
            () => (_selectedSource?.Source as MediaSource),
            () => _selectedSource is { } s && s.Source is MediaSource m
                ? _host.Engine.ClipReportFor(m.Id)
                : null,
            () => _host.PushShow(),
            () => this,
            RebuildParams,
            r => FindResource(r));

        // Audio is global, so it gets its own panel rather than living inside the
        // parameter inspector: it is not a property of the selected source, and it has to
        // stay reachable whatever is selected. The engine owns the feed; this panel only
        // chooses a source and reads what the render thread last published.
        _audio = new AudioPanel(
            _host.Engine.Audio,
            () => _host.Engine.AudioSource,
            kind => _host.Engine.AudioSource = kind,
            () => _host.Engine.AudioDeviceId,
            id => _host.Engine.AudioDeviceId = id,
            r => FindResource(r));
        AudioHost.Content = _audio.View;
        // The mapping panel edits whichever output is selected in the OUTPUTS list, and
        // the engine is told to preview that output - so the corner handles over the
        // preview are handles for the projector the operator selected, not for the
        // off-screen preview surface the two would otherwise disagree about.
        _mapping = new MappingPanel(r => FindResource(r), OnMappingChanged);
        MappingHost.Content = _mapping.View;
        try
        {
            _timeline = new TimelinePanel(() => _host.Engine.Stats.Time, _ => { }, () => _host.PushShow(), r => FindResource(r));
            TimelineHost.Content = _timeline.View;
        }
        catch { }
        MappingOverlay.GeometryChanged += OnMappingChanged;
        PreviewHost.SizeChanged += (_, e) => LayoutMappingOverlay(e.NewSize.Width, e.NewSize.Height);
        _host.StatusChanged += (text, danger, warn) => Post(() => StatusText.Text = text);
        _host.PreviewResized += OnPreviewResized;
        _host.Log += msg => Post(() => AppendLog(msg));

        // The engine, the decoder probe and the show summary are all reported while the
        // host is being constructed, before there was anything to subscribe to. Replay
        // them now so the log panel opens already showing what happened at startup.
        _host.AttachLog();

        // The add bar is the one place that has to know the whole effect list, so
        // it is filled from the enum rather than from a hand-kept array: a new
        // EffectKind then becomes addable without anyone remembering a second list.
        EffectKindCombo.ItemsSource = Enum.GetValues<EffectKind>()
            .Select(k => new EffectKindItem(k))
            .ToList();
        EffectKindCombo.SelectedIndex = 0;

        // Same story for the generators: one picker filled from SchoolVJ.Core's
        // SourceCatalog instead of one button per generator. With thirteen of them
        // the buttons stopped fitting in the panel, and a generator added without a
        // matching button is a generator the operator cannot reach.
        GeneratorCombo.ItemsSource = SourceCatalog.All.Select(e => new GeneratorKindItem(e)).ToList();
        GeneratorCombo.SelectedIndex = SourceCatalog.All.ToList().FindIndex(e => e.Type == typeof(BeamSource));
        if (GeneratorCombo.SelectedIndex < 0) GeneratorCombo.SelectedIndex = 0;

        // The engine exists from here on, so event handlers are allowed to act.
        _ready = true;

        // Repainting the title bar needs a native handle, which does not exist until the
        // window has been shown, so it is hooked here and not called directly. Going
        // through the event rather than calling WindowCaption.Apply from the constructor
        // is not a stylistic choice: at constructor time WindowInteropHelper.Handle is
        // zero and the call would be a silent no-op - and a silent no-op here looks exactly
        // like success on screen for as long as nobody checks.
        SourceInitialized += (_, _) => App.Log(WindowCaption.Apply(this));

        // The saved project decides the cap, so the slider is set from the model
        // rather than being hard-coded in the XAML.
        _suppressSelection = true;
        StrobeSlider.Value = CurrentShow.StrobeCapHz;
        ReducedMotionCheck.IsChecked = _host.Engine.ReducedMotion;
        AutoBlackoutCheck.IsChecked = CurrentShow.Settings.AutoBlackoutOnMinimize;
        BeatFlashSlider.Value = CurrentShow.Settings.BeatFlash;
        TempoMotionCheck.IsChecked = CurrentShow.Settings.SyncMotionToTempo;
        _suppressSelection = false;
        StrobeLabel.Text = $"{CurrentShow.StrobeCapHz:0} Hz";
        BeatFlashLabel.Text = $"{CurrentShow.Settings.BeatFlash * 100:0} %";

        BuildSources();
        BuildOutputs();
        RebuildScenes();
        RebuildParams();
        RebuildLayers();
        ShowHotkeyHelp();

        _statusTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(200),
        };
        _statusTimer.Tick += (_, _) => UpdateStatus();
        _statusTimer.Start();

        Closed += (_, _) =>
        {
            _statusTimer.Stop();
            _host.Dispose();
        };

        // A projector that keeps playing while the operator is somewhere else is
        // the classic way a rehearsal becomes a room full of people watching a
        // show nobody is driving. The setting is persisted with the project, so
        // honour it here rather than hard-coding the behaviour.
        StateChanged += (_, _) =>
        {
            if (!_ready || !CurrentShow.Settings.AutoBlackoutOnMinimize) return;

            bool away = WindowState == WindowState.Minimized;
            if (away == _host.Engine.Blackout) return;   // already in that state

            if (away)
            {
                // Remember whether blackout was already on, so restoring the
                // window does not silently clear a blackout the operator set.
                _blackoutBeforeMinimize = _host.Engine.Blackout;
                _pads.Blackout();
            }
            else if (!_blackoutBeforeMinimize)
            {
                _pads.ClearBlackout();
            }
        };

        if (CurrentShow.StrobeCapHz > SafetyNotice.RiskyHz)
            _host.Note($"strobe cap is {CurrentShow.StrobeCapHz:0.#} Hz, above the " +
                       $"{SafetyNotice.RiskyHz:0} Hz at which flashing is considered risky");
    }

    /// <summary>The live document. Named to avoid colliding with <see cref="Window.Show()"/>.</summary>
    private Show CurrentShow => _host.Show;

    private void Post(Action a)
    {
        if (Dispatcher.CheckAccess()) a();
        else Dispatcher.BeginInvoke(a, DispatcherPriority.Background);
    }

    // ------------------------------------------------------------------ preview ---

    /// <summary>
    /// Binds the preview surface once it exists. The image is not reassigned per
    /// frame: the bitmap is written in place and WPF picks up the dirty region.
    /// </summary>
    private void OnPreviewResized(int width, int height)
    {
        if (_host.PreviewBitmap is { } bmp)
        {
            PreviewImage.Source = bmp;
            PreviewPlaceholder.Visibility = Visibility.Collapsed;
        }
        else
        {
            PreviewPlaceholder.Visibility = Visibility.Visible;
        }
        PreviewWidthLabel.Text = $"{width} x {height}";

        // The preview's own aspect has just changed, so the letterbox the handles are
        // fitted to has moved. Without this the handles would stay where they were and
        // the operator would drag them against edges that are no longer there.
        LayoutMappingOverlay(PreviewHost.ActualWidth, PreviewHost.ActualHeight);
    }

    // ------------------------------------------------------------------ sources ---

    private void BuildSources()
    {
        _sourceItems.Clear();
        foreach (var s in _host.Show.Sources)
            _sourceItems.Add(new SourceItem(s));

        SourceList.ItemsSource = null;
        SourceList.ItemsSource = _sourceItems;
        RebuildUsageCounts();

        if (_sourceItems.Count > 0)
            SourceList.SelectedIndex = 0;

        // SelectedIndex alone does not guarantee the selection handler ran, so
        // make sure the footer pad reflects the current selection either way.
        if (_selectedSource is null || !_sourceItems.Contains(_selectedSource))
            _selectedSource = _sourceItems.Count > 0 ? _sourceItems[0] : null;
        SyncSourceEnabledCheck();
    }

    private void RebuildUsageCounts()
    {
        foreach (var item in _sourceItems)
        {
            item.Layers.Clear();
            foreach (var l in _host.Show.Layers.Where(l => l.SourceId == item.Id))
                item.Layers.Add(l.Id);
            item.RefreshUsage();
        }
    }

    private void OnSourceSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        if (SourceList.SelectedItem is not SourceItem item) return;
        _selectedSource = item;
        SyncSourceEnabledCheck();
        RebuildParams();
        RebuildTimeline();
        AppendLog($"selected {item.Name} ({item.TypeName})");
    }

    /// <summary>
    /// The footer checkbox and the per-row checkboxes are two views of one flag.
    /// Whichever the operator touches, the other has to catch up - otherwise the
    /// pad shows the opposite of the truth and a second click silently undoes
    /// what the first one did.
    /// </summary>
    private void SyncSourceEnabledCheck()
    {
        // Setting IsChecked raises Click, which would write the value straight
        // back; _syncingSourceCheck makes the handler a no-op during the sync.
        _syncingSourceCheck = true;
        try
        {
            SourceEnabledCheck.IsChecked = _selectedSource?.Enabled ?? false;
            SourceEnabledCheck.IsEnabled = _selectedSource is not null;
            SourceEnabledCheck.Content = _selectedSource is null
                ? "Enabled"
                : (_selectedSource.Enabled ? "Enabled" : "Disabled");
        }
        finally
        {
            _syncingSourceCheck = false;
        }
    }

    private void OnSourceEnabledChanged(object sender, RoutedEventArgs e)
    {
        // The per-row checkbox already wrote the value through its two-way
        // binding. The footer checkbox is not bound, so it has to write it here.
        if (!_syncingSourceCheck && ReferenceEquals(sender, SourceEnabledCheck) && _selectedSource is not null)
            _selectedSource.Enabled = SourceEnabledCheck.IsChecked == true;

        SyncSourceEnabledCheck();
        _host.PushShow();
        BuildSources();
        RebuildLayers();
        RebuildTimeline();
    }

    private void OnDeleteSource(object sender, RoutedEventArgs e)
    {
        if (_selectedSource is null) return;
        _host.Show.RemoveSource(_selectedSource.Id);
        _selectedSource = null;
        _host.PushShow();
        BuildSources();
        RebuildLayers();
        RebuildTimeline();
        AppendLog("source removed");
    }

    // ------------------------------------------------------------------- params ---

    private void RebuildParams()
    {
        ParamPanel.Children.Clear();
        _paramRows.Clear();
        if (_selectedSource is null)
        {
            ParamPanel.Children.Add(new TextBlock
            {
                Text = "Select a source to edit its parameters.",
                Foreground = (Brush)FindResource("BrushFgDim"),
                Margin = new Thickness(0, 8, 0, 0),
            });
            return;
        }

        // The clip's transport and status go above the sliders: they are specific to
        // media and are not AnimatedParams, so the reflection panel never sees them.
        _media.Rebuild();
        ParamPanel.Children.Add(_media.View);

        _paramRows.AddRange(ParamInspector.ForSource(_selectedSource.Source));
        foreach (var row in _paramRows) ParamPanel.Children.Add(BuildParamRow(row));
        RefreshParamLive();
    }

    private void RebuildTimeline()
    {
        var list = new List<TimelineTrackVM>();
        if (_selectedSource is not null)
        {
            foreach (var pr in _paramRows)
                list.Add(new TimelineTrackVM(pr.Label, pr.Param.Param, () => _host.PushShow()));
            foreach (var pr in ParamInspector.ForSource(_selectedSource.Source))
            {
                // avoid duplicates
            }
        }

        if (_selectedOutput?.Output is { } o)
        {
            // Use existing animated params if present (OutputNode may vary by version)

        }

        _timeline?.SetTracks(list);
    }

    private UIElement BuildParamRow(ParamRow row)
    {
        var label = new TextBlock
        {
            Text = row.Label,
            Foreground = (Brush)FindResource("BrushFg"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var readout = new TextBlock
        {
            Text = row.Param.Readout,
            Foreground = (Brush)FindResource("BrushFgDim"),
            FontSize = 11,
            Width = 84,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Param.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ParamViewModel.Readout))
                Post(() => readout.Text = row.Param.Readout);
        };

        var slider = new Slider
        {
            Minimum = row.SliderMin,
            Maximum = row.SliderMax,
            Value = row.Value,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0),
            IsSnapToTickEnabled = false,
        };
        slider.ValueChanged += (_, e) =>
        {
            if (_suppressSelection) return;
            row.Value = (float)e.NewValue;
            _host.PushShow();
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        Grid.SetColumn(label, 0);
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(readout, 2);
        grid.Children.Add(label);
        grid.Children.Add(slider);
        grid.Children.Add(readout);

        var panel = new StackPanel { Margin = new Thickness(0, 2, 0, 2) };
        panel.Children.Add(grid);

        if (!string.IsNullOrEmpty(row.Hint))
        {
            panel.Children.Add(new TextBlock
            {
                Text = row.Hint,
                Foreground = (Brush)FindResource("BrushFgDim"),
                FontSize = 9,
                Margin = new Thickness(96, -1, 0, 0),
            });
        }

        return panel;
    }

    /// <summary>Pushes live (animated) values into the readouts at the status rate.</summary>
    private void RefreshParamLive()
    {
        double time = _host.Engine.Stats.Time;
        foreach (var row in _paramRows) row.Param.RefreshLive(time);
        _effects.RefreshLive(time);
        _media.Refresh();

        // Read-only, on purpose: the render thread owns Advance and the per-frame filter
        // that goes with it. The panel shows the numbers the beams are actually using this
        // frame, which is the only version of this meter that cannot lie about why the
        // projector looks the way it does.
        _audio.Refresh(_host.Engine.Audio.Now);
    }

    // ------------------------------------------------------------------- layers ---

    /// <summary>
    /// Rebuilds the layer list, keeping the same layer selected.
    ///
    /// Selection has to survive, because the selected layer is what the EFFECTS
    /// panel is pointed at: an operator halfway through an effect chain would
    /// otherwise have the sliders they are dragging replaced by a different
    /// layer's the moment a generator is added.
    /// </summary>
    private void RebuildLayers()
    {
        var keep = (LayerList.SelectedItem as LayerItem)?.Id;

        _layerItems.Clear();
        foreach (var l in _host.Show.Layers)
        {
            var item = new LayerItem(l, _host.Show.SourceOfLayer(l));
            item.SetUsedOn(_host.Show.Outputs.Where(o => o.LayerIds.Contains(l.Id)).Select(o => o.Name));
            _layerItems.Add(item);
        }
        LayerList.ItemsSource = null;
        LayerList.ItemsSource = _layerItems;
        RebuildUsageCounts();

        int at = keep is null ? -1 : _layerItems.FindIndex(i => i.Id == keep);
        if (at < 0) at = 0;
        if (at < 0) { RebuildEffects(); return; }
        LayerList.SelectedIndex = at;
    }

    private void OnLayerSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        RebuildEffects();
    }

    /// <summary>
    /// Points the EFFECTS panel at the selected layer. Called from every place
    /// that can change what a layer's chain contains - selection, an add, a pad, a
    /// scene load, a project open - so the panel cannot end up showing a chain
    /// that is no longer there.
    /// </summary>
    private void RebuildEffects() => _effects.Rebuild((LayerList.SelectedItem as LayerItem)?.Layer);

    private void OnAddEffect(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        if (EffectKindCombo.SelectedItem is not EffectKindItem pick) return;

        var layer = (LayerList.SelectedItem as LayerItem)?.Layer;
        if (layer is null)
        {
            _host.SetStatus("select a layer before adding an effect", warn: true);
            return;
        }

        _effects.Mutate(l => l.Effects.Add(LayerEffect.Create(pick.Kind)));
        _host.SetStatus($"{EffectLabels.Title(pick.Kind)} on {layer.Name}");
    }

    private void OnLayerBlendChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        _host.PushShow();
    }

    private void OnLayerEnabledChanged(object sender, RoutedEventArgs e)
    {
        _host.PushShow();
    }

    private void OnMoveLayerUp(object sender, RoutedEventArgs e)
    {
        if (LayerList.SelectedItem is not LayerItem item) return;
        _host.Show.MoveLayer(item.Id, +1);
        _host.PushShow();
        RebuildLayers();
        RebuildTimeline();
    }

    private void OnMoveLayerDown(object sender, RoutedEventArgs e)
    {
        if (LayerList.SelectedItem is not LayerItem item) return;
        _host.Show.MoveLayer(item.Id, -1);
        _host.PushShow();
        RebuildLayers();
        RebuildTimeline();
    }



    private void OnDeleteLayer(object sender, RoutedEventArgs e)
    {
        if (LayerList.SelectedItem is not LayerItem item) return;
        _host.Show.RemoveLayer(item.Id);
        _host.PushShow();
        RebuildLayers();
        RebuildTimeline();
    }

    // ------------------------------------------------------------------ outputs ---

    private void BuildOutputs()
    {
        _outputItems.Clear();
        foreach (var o in _host.Show.Outputs)
            _outputItems.Add(new OutputItem(o));

        OutputList.ItemsSource = null;
        OutputList.ItemsSource = _outputItems;

        MonitorCombo.ItemsSource = _host.Engine.Monitors.Select(m => m.FriendlyName + "  " + m.DeviceName).ToList();
        MonitorCombo.SelectedIndex = 0;
    }

    private void OnOutputSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        if (OutputList.SelectedItem is not OutputItem item) return;
        _selectedOutput = item;

        _suppressSelection = true;
        MonitorCombo.SelectedIndex = Math.Max(0, _host.Engine.Monitors
            .Select((m, i) => (m, i))
            .FirstOrDefault(x => string.Equals(x.m.DeviceName, item.Output.MonitorDevice, StringComparison.OrdinalIgnoreCase)).i);
        _suppressSelection = false;

        // Selecting an output selects it for mapping too. The two panels share one
        // selection, so the handles over the preview and the OUTPUTS row always name the
        // same projector - which is the only way an operator can tell which screen they
        // are about to aim at something.
        _mapping.Attach(_selectedOutput?.Output);
        LayoutMappingOverlay(PreviewHost.ActualWidth, PreviewHost.ActualHeight);
        _host.Engine.PreviewGeometryOutput = _selectedOutput?.Output.Id;
        RebuildTimeline();
    }

    private void OnOutputEnabledChanged(object sender, RoutedEventArgs e)
    {
        _host.PushShow();
        RebuildTimeline();
    }
    // ---- projection mapping ---------------------------------------------------

    /// <summary>
    /// Called whenever the mapping panel or a corner drag has changed the model.
    /// </summary>
    /// <remarks>
    /// All three things have to happen together, and in this order: push the show so the
    /// projector follows, tell the engine which output the preview stands in for so the
    /// handles are steering the picture on screen, and re-lay-out the overlay so the
    /// handles sit where the corners now are. Doing the push last would leave a frame or
    /// two where the panel and the wall disagree, which is long enough for an operator to
    /// see and long enough to distrust the tool.
    /// </remarks>
    private void OnMappingChanged()
    {
        if (!_ready) return;

        _host.Engine.PreviewGeometryOutput = _selectedOutput?.Output.Id;
        _host.PushShow();
        LayoutMappingOverlay(PreviewHost.ActualWidth, PreviewHost.ActualHeight);
        _mapping.UpdateReadout();
    }

    /// <summary>
    /// Points the overlay at the selected output and re-fits it to the preview host.
    /// </summary>
    /// <param name="hostWidth">Width of the element the overlay sits in.</param>
    /// <param name="hostHeight">Height of that element.</param>
    /// <remarks>
    /// The overlay's image size is taken from the published preview bitmap when there is
    /// one, and from the output's own resolution when there is not - which is the state on
    /// first start, before the first frame has been read back. Falling back to a fixed 16:9
    /// instead would letterbox against an aspect the preview does not have, so the handles
    /// would be a few pixels off the picture's edge exactly when the operator first looks
    /// at them.
    /// </remarks>
    private void LayoutMappingOverlay(double hostWidth, double hostHeight)
    {
        var output = _selectedOutput?.Output;
        MappingOverlay.Output = output;

        var bitmap = _host.PreviewBitmap;
        double imageW = bitmap?.PixelWidth ?? output?.PixelWidth ?? 16;
        double imageH = bitmap?.PixelHeight ?? output?.PixelHeight ?? 9;

        MappingOverlay.HostWidth = hostWidth;
        MappingOverlay.HostHeight = hostHeight;
        MappingOverlay.ImageWidth = imageW;
        MappingOverlay.ImageHeight = imageH;
        MappingOverlay.ShowHandles = output?.Warp is GeometryShape.Quad;
        MappingOverlay.MaskPoints = output?.MaskPoints;
        MappingOverlay.MaskPointCount = output is null
            ? -1
            : Math.Min(output.MaskPoints.Count, OutputGeometry.MaxMaskPoints);
        MappingOverlay.Relayout();
    }

    private void OnMonitorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        if (_selectedOutput is null || MonitorCombo.SelectedIndex < 0) return;
        var monitors = _host.Engine.Monitors;
        if (MonitorCombo.SelectedIndex < monitors.Count)
        {
            _selectedOutput.Output.MonitorDevice = monitors[MonitorCombo.SelectedIndex].DeviceName;
            // The row displays the monitor name, so it has to be told it changed.
            _selectedOutput.RefreshMonitor();
        }
        _host.PushShow();
        RebuildLayers();
    }

    private void OnRescanMonitors(object sender, RoutedEventArgs e)
    {
        _host.Engine.RefreshMonitors();
        BuildOutputs();
        AppendLog($"monitors detected: {_host.Engine.Monitors.Count}");
    }

    // ------------------------------------------------------------ add generator ---

    /// <summary>
    /// Adds a generator, wires it to the enabled outputs and selects it. Every add
    /// pushes immediately, so the new generator is on the projector before the
    /// operator can look away.
    /// </summary>
    private void AddGenerator(SourceNode source)
    {
        var show = _host.Show;
        var layer = show.AddSource(source, show.Outputs);
        _host.PushShow();

        BuildSources();
        RebuildLayers();

        _suppressSelection = true;
        var item = _sourceItems.FirstOrDefault(i => i.Id == source.Id);
        if (item is not null) SourceList.SelectedItem = item;
        _suppressSelection = false;
        _selectedSource = item;

        RebuildParams();
        RebuildTimeline();
        _host.SetStatus($"added {source.Name}");
    }

    /// <summary>
    /// Adds whatever generator the picker is showing. The instance comes from
    /// SourceCatalog so the picker, the coverage tests and the running engine all
    /// see the same defaults; only the display name is decided here, from the
    /// current show so a second Circle is called "Circle 2".
    /// </summary>
    private void OnAddGenerator(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        if (GeneratorCombo.SelectedItem is not GeneratorKindItem pick) return;

        var node = pick.Entry.Create();
        var type = node.GetType();
        int n = _host.Show.Sources.Count(s => s.GetType() == type) + 1;
        node.Name = $"{pick.Name} {n}";
        AddGenerator(node);
    }

    // -------------------------------------------------------------------- scenes ---

    private void RebuildScenes()
    {
        _sceneItems.Clear();
        int i = 1;
        foreach (var s in _host.Show.Scenes.Scenes)
        {
            var item = new SceneItem(s);
            // Hotkeys 1..9 fire the first nine scenes.
            if (i <= 9) item.Hotkey = i.ToString();
            i++;
            _sceneItems.Add(item);
        }

        ScenePanel.Children.Clear();
        foreach (var item in _sceneItems)
        {
            var btn = new Button { Margin = new Thickness(0, 0, 4, 4), Padding = new Thickness(10, 6, 10, 6) };
            btn.Content = item.Hotkey.Length > 0 ? $"{item.Name}   [{item.Hotkey}]" : item.Name;
            var captured = item;
            btn.Click += (_, _) => LoadScene(captured);
            ScenePanel.Children.Add(btn);
        }
        SceneCount.Text = $"{_sceneItems.Count} scene(s)";
    }

    private void LoadScene(SceneItem item)
    {
        if (!_host.Show.LoadScene(item.Id))
        {
            AppendLog($"scene '{item.Name}' not found");
            return;
        }
        // The pad's links belonged to the previous show. Forgetting them is what
        // makes the next EFFECTS press apply the look rather than try to take off
        // effects that are no longer there.
        _pads.ForgetPadEffects();
        _host.PushShow();
        BuildSources();
        BuildOutputs();
        RebuildScenes();
        RebuildLayers();
        _host.SetStatus($"scene: {item.Name}");
    }

    private void OnCaptureScene(object sender, RoutedEventArgs e)
    {
        var show = _host.Show;
        int n = show.Scenes.Scenes.Count + 1;
        var scene = show.CaptureScene($"Scene {n}");
        _host.PushShow();
        RebuildScenes();
        _host.SetStatus($"captured '{scene.Name}'");
    }

    // ------------------------------------------------------------------ project ---

    private void OnSaveProject(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save SchoolVJ project",
            Filter = "SchoolVJ project (*.schoolvj.json)|*.schoolvj.json|JSON (*.json)|*.json",
            DefaultExt = ".schoolvj.json",
            FileName = _host.Show.Name,
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            ProjectSerializer.Save(_host.Show, dialog.FileName);
            _host.RememberProject(dialog.FileName);
            Title = $"SchoolVJ - {System.IO.Path.GetFileName(dialog.FileName)}";
            _host.SetStatus($"saved {System.IO.Path.GetFileName(dialog.FileName)}");
        }
        catch (Exception ex)
        {
            AppendLog($"save failed: {ex.Message}");
        }
    }

    private void OnOpenProject(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Open SchoolVJ project",
            Filter = "SchoolVJ project (*.schoolvj.json)|*.schoolvj.json|JSON (*.json)|*.json|All files (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var show = ProjectSerializer.Load(dialog.FileName);
            _host.AttachFirstMonitor(show);
            _host.SetShow(show);
            _host.RememberProject(dialog.FileName);
            Title = $"SchoolVJ - {System.IO.Path.GetFileName(dialog.FileName)}";
            _pads.ForgetPadEffects();
            BuildSources();
            BuildOutputs();
            RebuildScenes();
            RebuildLayers();
            _host.SetStatus($"opened {System.IO.Path.GetFileName(dialog.FileName)}");
        }
        catch (Exception ex)
        {
            AppendLog($"open failed: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------- status ---

    private void UpdateStatus()
    {
        var stats = _host.Engine.Stats;

        FpsText.Text = $"{stats.Fps:0} fps";
        FrameMsText.Text = $"{stats.CpuFrameMs:0.0} ms";
        GpuText.Text = _host.Engine.Graphics.AdapterName;
        OutputCountText.Text = $"{stats.ActiveOutputs} out / {_host.Show.Outputs.Count(o => o.Enabled)} en";
        LayerCountText.Text = $"{stats.LayerCount} layers";
        ClockText.Text = $"{stats.Time % 3600:00}:{stats.Time % 60:00.0}";
        PreviewFpsText.Text = $"{stats.PreviewFps:0} fps";

        BlackoutIndicator.Visibility = _host.Engine.Blackout ? Visibility.Visible : Visibility.Collapsed;

        RefreshParamLive();
    }

    private void AppendLog(string message)
    {
        LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {message}");
        while (LogList.Items.Count > 200) LogList.Items.RemoveAt(LogList.Items.Count - 1);
    }

    // ------------------------------------------------------------------ hotkeys ---

    /// <summary>
    /// The default performance bindings. Kept as data rather than as XAML
    /// <c>InputBindings</c> because WPF's KeyGesture refuses modifier-free
    /// combinations for almost every key - a B or F binding is a runtime
    /// exception, not a binding that quietly fails. They are dispatched from
    /// <see cref="OnPreviewKeyDown"/> instead, which also means they fire no
    /// matter which control currently has focus.
    /// </summary>
    private static readonly Dictionary<Key, string> DefaultHotkeys = new()
    {
        [Key.B] = "blackout (hold behaviour: latch on, Escape releases)",
        [Key.Escape] = "clear / toggle blackout",
        [Key.Space] = "play / pause",
        [Key.F] = "white flash",
        [Key.Q] = "all beams",
        [Key.W] = "spin",
        [Key.R] = "strobe on / off",
        [Key.T] = "beams red / white",
        [Key.E] = "instant look (trails + halo) on / off the selected layer",
        [Key.D1] = "scene 1", [Key.D2] = "scene 2", [Key.D3] = "scene 3",
        [Key.D4] = "scene 4", [Key.D5] = "scene 5", [Key.D6] = "scene 6",
        [Key.D7] = "scene 7", [Key.D8] = "scene 8", [Key.D9] = "scene 9",
    };

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (_ready && HandleHotkey(e.Key))
        {
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    /// <summary>Returns true if the key is a performance key and was handled.</summary>
    private bool HandleHotkey(Key key)
    {
        // Digits always mean "scene N" when there is one, so the pad shortcuts on
        // the numeric row stay free.
        if (key >= Key.D1 && key <= Key.D9)
        {
            int index = key - Key.D1;
            if (index < _sceneItems.Count) LoadScene(_sceneItems[index]);
            return true;
        }

        switch (key)
        {
            case Key.B: _pads.ToggleBlackout(); return true;
            case Key.Escape: _pads.ClearBlackout(); return true;
            case Key.Space: _pads.TogglePlay(); return true;
            case Key.F: _pads.WhiteFlash(); return true;
            case Key.Q: _pads.AllBeams(); return true;
            case Key.W: _pads.Spin(); return true;
            case Key.R: _pads.Strobe(); return true;
            case Key.T: _pads.BeamsRedWhite(); return true;
            case Key.E: OnPadEffects(this, new RoutedEventArgs()); return true;
            default: return false;
        }
    }

    private void ShowHotkeyHelp()
    {
        foreach (var (key, what) in DefaultHotkeys.OrderBy(kv => kv.Key.ToString()))
            AppendLog($"{key,-7} {what}");
    }

    // ---------------------------------------------------------- performance pads ---

    private void OnPadBlackout(object sender, RoutedEventArgs e) => _pads.ToggleBlackout();
    private void OnPadFlash(object sender, RoutedEventArgs e) => _pads.WhiteFlash();
    private void OnPadAllBeams(object sender, RoutedEventArgs e)
    {
        _pads.AllBeams();
        BuildSources();
        SyncSourceEnabledCheck();
        RebuildTimeline();
    }
    private void OnPadRedWhite(object sender, RoutedEventArgs e)
    {
        _pads.BeamsRedWhite();
        BuildSources();
        SyncSourceEnabledCheck();
        RebuildTimeline();
    }
    private void OnPadStrobe(object sender, RoutedEventArgs e)
    {
        _pads.Strobe();
        BuildSources();
        SyncSourceEnabledCheck();
        RebuildTimeline();
    }

    /// <summary>
    /// The EFFECTS pad acts on the selected layer, or on the whole stack when
    /// nothing is selected - a pad reached for mid-performance should never refuse
    /// to do anything, and "the layer I am looking at" is the most likely target.
    /// </summary>
    private void OnPadEffects(object sender, RoutedEventArgs e)
    {
        var layer = (LayerList.SelectedItem as LayerItem)?.Layer;
        _pads.ToggleEffects(layer is null ? null : new[] { layer });
        RebuildEffects();
        RebuildTimeline();
    }

    private void OnPadReset(object sender, RoutedEventArgs e)
    {
        _pads.ForgetPadEffects();
        _pads.Reset();
        RebuildEffects();
        RebuildTimeline();
    }
    private void OnPadSpin(object sender, RoutedEventArgs e)
    {
        _pads.Spin();
        RebuildTimeline();
    }

    private void OnPadPlay(object sender, RoutedEventArgs e) => _pads.TogglePlay();

    private void OnStrobeSlider(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        double hz = Math.Round(StrobeSlider.Value);
        _host.Engine.StrobeMaxHz = hz;
        _host.Show.Settings.StrobeMaxHz = hz;
        StrobeLabel.Text = $"{hz:0} Hz";
        _host.SetStatus($"strobe cap {hz:0} Hz", warn: hz > SafetyNotice.RiskyHz);
    }

    private void OnReducedMotion(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _host.Engine.ReducedMotion = ReducedMotionCheck.IsChecked == true;
        _host.SetStatus(_host.Engine.ReducedMotion ? "reduced motion on" : "reduced motion off");
    }

    /// <summary>
    /// Sets how much white a beat adds.
    /// </summary>
    /// <remarks>
    /// Pushed immediately rather than on a timer: the operator is dragging the slider
    /// while music plays, and a setting that takes effect on the next project load is a
    /// setting they would test by dragging it - and find broken.
    /// </remarks>
    private void OnBeatFlashSlider(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;

        float amount = (float)Math.Round(BeatFlashSlider.Value, 2);
        _host.Show.Settings.BeatFlash = amount;
        _host.Show.Dirty = true;
        BeatFlashLabel.Text = $"{amount * 100:0} %";
        _host.PushShow();

        _host.SetStatus(amount <= 0.001f
            ? "beat flash off"
            : $"beat flash {amount * 100:0} %");
    }

    private void OnTempoMotion(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;

        bool on = TempoMotionCheck.IsChecked == true;
        _host.Show.Settings.SyncMotionToTempo = on;
        _host.Show.Dirty = true;
        _host.PushShow();

        _host.SetStatus(on
            ? "motion follows the tempo"
            : "motion runs at a fixed speed");
    }

    private void OnAutoBlackoutChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        bool on = AutoBlackoutCheck.IsChecked == true;
        _host.Show.Settings.AutoBlackoutOnMinimize = on;
        _host.Show.Dirty = true;
        _host.SetStatus(on ? "minimise will black out the projector" : "minimise will keep the show running");
    }
}
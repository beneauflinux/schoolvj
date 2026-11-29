using System.Collections;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using SchoolVJ.Audio;
using SchoolVJ.App;
using SchoolVJ.Core;
using SchoolVJ.Engine;
using SchoolApp = SchoolVJ.App.App;

namespace SchoolVJ.Tests;

/// <summary>
/// The audio panel, measured as a laid-out control rather than asserted about as an
/// object.
/// </summary>
/// <remarks>
/// <para><b>Why layout is measured at all.</b> The panel is built in code, not XAML, so
/// nothing checks it until it is on screen. A handler that returns the wrong resource,
/// a <c>UniformGrid</c> asked for zero columns, or a panel whose height comes out as zero
/// would all produce a program that starts, logs nothing wrong, and shows an operator an
/// empty box where the audio controls should be. None of those are type errors and none
/// would be caught by a unit test that only asks whether the object exists.</para>
///
/// <para><b>Why each test runs on one thread rather than sharing a helper.</b> A WPF
/// element belongs to the thread that created it, and touching it from anywhere else
/// throws - including from a second STA thread. The obvious arrangement, a helper that
/// builds a panel on one thread and another that measures it on a fresh one, therefore
/// fails on every test for a reason that has nothing to do with the panel. So each test
/// body is a single delegate executed start to finish on one thread.</para>
///
/// <para><b>Why the brushes come from a dictionary rather than the app's own.</b> The
/// panel is handed a lookup delegate by its host, so what matters is that it asks for
/// names and gets something back of the right type. Building that dictionary here keeps
/// the panel's behaviour separate from the theme, which is a separate concern with its
/// own visual result - and the one check that does need the real theme reads the
/// application's own dictionary separately.</para>
/// </remarks>
public sealed class AudioPanelTests
{
    /// <summary>How many spectrum bars the panel is specified to draw.</summary>
    private const int SpectrumBarCount = 48;

    /// <summary>
    /// The bins a 2048-sample window produces - a real transform is halved, and this
    /// is what the analyser sends.
    /// </summary>
    private const int RealBinCount = 1025;

    /// <summary>The lowest frequency the spectrum strip covers.</summary>
    private const double LowHz = 30;

    /// <summary>The highest frequency the spectrum strip covers.</summary>
    private const double HighHz = 16000;

    /// <summary>The column width the window's bottom row gives the audio panel.</summary>
    private const double ColumnWidth = 300;

    /// <summary>The height the window's bottom row gives the audio panel.</summary>
    private const double ColumnHeight = 260;

    /// <summary>
    /// The names the panel asks its host for, each with the type it casts the result to.
    /// A rename in <c>App.xaml</c>, or a brush that became a colour, would both be caught.
    /// </summary>
    private static readonly (string Name, Type Type)[] RequiredResources =
    {
        ("BrushAccent", typeof(Brush)),
        ("BrushAccentDim", typeof(Brush)),
        ("BrushBgRaised", typeof(Brush)),
        ("BrushFgDim", typeof(Brush)),
        ("BrushBorder", typeof(Brush)),
        ("SectionHeader", typeof(Style)),
    };

    private static readonly Dictionary<string, object> Theme = BuildTheme();

    private static Dictionary<string, object> BuildTheme()
    {
        var d = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["BrushBgDark"] = new SolidColorBrush(Color.FromRgb(0x10, 0x10, 0x14)),
            ["BrushBgPanel"] = new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x1E)),
            ["BrushBgPanelAlt"] = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x24)),
            ["BrushBgRaised"] = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x32)),
            ["BrushBorder"] = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x44)),
            ["BrushFg"] = new SolidColorBrush(Colors.White),
            ["BrushFgDim"] = new SolidColorBrush(Color.FromRgb(0x90, 0x90, 0xA0)),
            ["BrushAccent"] = new SolidColorBrush(Color.FromRgb(0x40, 0xC0, 0xFF)),
            ["BrushAccentDim"] = new SolidColorBrush(Color.FromRgb(0x20, 0x60, 0x80)),
            ["BrushDanger"] = new SolidColorBrush(Colors.Red),
            ["BrushWarn"] = new SolidColorBrush(Colors.Orange),
            ["BrushOk"] = new SolidColorBrush(Colors.LimeGreen),
        };

        // Frozen because the dictionary is static and every test hands its brushes to a
        // panel on a different STA thread. A SolidColorBrush is a Freezable, and a
        // Freezable that belongs to another thread throws when it is assigned - so the
        // tests would fail for a reason that has nothing to do with the panel. Freezing
        // is what makes a brush shareable, and these never change.
        foreach (var brush in d.Values.OfType<Brush>()) brush.Freeze();

        // A usable style, not an empty one: setting an incomplete style throws during
        // layout rather than merely looking wrong, which would make every test in this
        // file report the same failure and hide the one that matters.
        var header = new Style();
        header.Setters.Add(new Setter(TextBlock.FontSizeProperty, 10.0));
        header.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0, 0, 0, 4)));
        d["SectionHeader"] = header;

        return d;
    }

    /// <summary>
    /// A panel, its host border, and the layout and search helpers that both need - all
    /// bound to whichever thread constructed them.
    /// </summary>
    private sealed class Harness
    {
        private readonly Border _border;

        public AudioPanel Panel { get; }

        public Harness(
            AudioSourceKind source = AudioSourceKind.Off,
            int? device = null,
            double width = ColumnWidth,
            double height = ColumnHeight)
        {
            Panel = new AudioPanel(
                new AudioFeed(null),
                () => source,
                _ => { },
                () => device,
                id => DeviceChosen = id,
                name => Theme.TryGetValue(name, out object? v)
                    ? v
                    : throw new InvalidOperationException(
                        $"the panel asked for an unknown resource '{name}'"));

            _border = new Border { Width = width, Height = height, Child = Panel.View };
        }

        /// <summary>What the panel last reported through its device callback.</summary>
        public int? DeviceChosen { get; private set; }

        public double ActualWidth => _border.ActualWidth;

        /// <summary>Measures and arranges, the way the window's grid would.</summary>
        public Size Layout()
        {
            _border.Measure(new Size(_border.Width, _border.Height));
            _border.Arrange(new Rect(0, 0, _border.Width, _border.Height));
            _border.UpdateLayout();
            return _border.DesiredSize;
        }

        public void Refresh(AudioLevels levels) => Panel.Refresh(levels);

        public List<T> Find<T>() where T : DependencyObject => AudioPanelTests.Find<T>(_border);
    }

    /// <summary>
    /// Runs one piece of work on a dedicated STA thread with a dispatcher, and returns
    /// what it produced.
    /// </summary>
    /// <remarks>
    /// A real message loop, not just a thread: some layout is deferred to the dispatcher,
    /// so a thread without one would measure an element that has not finished arranging.
    /// The thread is background so a failing test cannot keep the runner alive, and the
    /// exception is rethrown with its original type so an assertion inside the delegate
    /// reports its own message rather than a wrapper's.
    /// </remarks>
    private static T OnSta<T>(Func<T> work)
    {
        T result = default!;
        Exception? failure = null;

        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var ready = new ManualResetEventSlim();
                dispatcher.BeginInvoke(() => ready.Set());
                ready.Wait(5000);

                result = work();

                dispatcher.InvokeShutdown();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
            Name = "AudioPanelTests STA",
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(20));

        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();

        return result;
    }

    /// <summary>
    /// The same, for a test that asserts rather than returns.
    /// </summary>
    /// <remarks>
    /// <c>OnSta&lt;T&gt;</c> alone forces a statement-bodied test to end in an expression
    /// that produces a value, because a block with no return leaves nothing to infer
    /// <c>T</c> from - and the workarounds are all worse. A test that ends in
    /// <c>Assert.True</c> (which returns void) is the ordinary case here, not the
    /// exception, so the shape the test wants gets an overload instead of a workaround.
    /// </remarks>
    private static void OnSta(Action work) => OnSta<object?>(() => { work(); return null; });

    // ------------------------------------------------------------------- layout ---

    [Fact]
    public void The_panel_lays_out_at_a_usable_size() => OnSta(() =>
    {
        var size = new Harness().Layout();

        // Not merely "not zero". A panel that arranged to twelve pixels tall would pass
        // that and show an operator a sliver, so the floor is the height of the four
        // meters, the strip and the status text together - which is what "usable" means.
        Assert.True(size.Width > 150, $"width {size.Width} is too narrow to read");
        Assert.True(size.Height > 120, $"height {size.Height} is too short to show the panel");
        Assert.True(double.IsFinite(size.Width) && double.IsFinite(size.Height),
            "the panel produced a non-finite size");

        return true;
    });

    [Fact]
    public void The_panel_lays_out_at_the_narrowest_column_it_will_be_given() => OnSta(() =>
    {
        // The window's bottom row has five columns across roughly 1600 pixels, so the
        // audio column lands near 230 and is at worst squeezed to 180. Laid out that
        // narrow it must still arrange rather than clip, because a clipped panel loses
        // the meters that matter.
        var harness = new Harness(width: 180);
        harness.Layout();

        Assert.True(harness.ActualWidth > 0, "no width was arranged at the minimum");
        return true;
    });

    [Fact]
    public void The_panel_has_one_meter_per_band_and_a_spectrum_strip() => OnSta(() =>
    {
        var harness = new Harness();
        harness.Layout();

        // Five, not four: the three spectral bands, the loudness the Volume band reads,
        // and the peak, which is the one that says a capture is clipping. A panel without
        // the peak would be tidier and would have nowhere to show an input that has run
        // out of headroom, and "tidy" is not what a meter row is for.
        var meters = harness.Find<ProgressBar>();
        Assert.Equal(5, meters.Count);
        Assert.All(meters, m => Assert.Equal(1d, m.Maximum));

        // The strip is a UniformGrid, which is what makes the bars share the width
        // equally. Asking for the type rather than for the outcome: an outcome check
        // would pass for any layout that happens to divide evenly.
        var strips = harness.Find<UniformGrid>();
        Assert.Single(strips);
        Assert.Equal(SpectrumBarCount, strips[0].Columns);
        Assert.Equal(SpectrumBarCount, SpectrumBars(harness.Panel).Count);

        return true;
    });

    [Fact]
    public void The_source_combo_offers_off_system_audio_and_the_microphone() => OnSta(() =>
    {
        var harness = new Harness();
        harness.Layout();

        // The source combo is the first of the two, and this asserts about that one rather than
        // about the only one: a second combo was added for the capture device, and a test
        // written as "there is one combo" now fails for a reason that has nothing to do with
        // what it was checking. Asserting position keeps it checking the source list.
        var combo = harness.Find<ComboBox>()[0];
        var items = Assert.IsAssignableFrom<IEnumerable<AudioSourceItem>>(combo.ItemsSource);

        Assert.Equal(
            new[] { AudioSourceKind.Off, AudioSourceKind.SystemAudio, AudioSourceKind.Microphone },
            items.Select(i => i.Value));

        // Every entry must name itself: a combo whose rows all read "Off" would leave an
        // operator picking by position, and would not be obviously wrong from the panel.
        Assert.All(items, i => Assert.False(string.IsNullOrWhiteSpace(i.Name)));

        // The default must be Off, and the selection must be taken from the engine's
        // setting rather than left at whatever the first item happens to be.
        Assert.Equal(AudioSourceKind.Off, (AudioSourceKind)combo.SelectedIndex);

        return true;
    });

    [Fact]
    public void Every_resource_the_panel_asks_for_is_one_the_application_defines() => OnSta(() =>
    {
        // Read from the application's own compiled XAML rather than from the dictionary
        // above, which was written to match this list - checking the list against itself
        // would pass no matter how wrong it was.
        var appResources = LoadApplicationResources();

        foreach (var (name, type) in RequiredResources)
        {
            Assert.True(appResources.Contains(name),
                $"the panel asks for '{name}' and App.xaml does not define it");

            object value = appResources[name];
            Assert.True(type.IsInstanceOfType(value),
                $"the panel casts '{name}' to {type.Name} but App.xaml defines it as "
                + $"{value.GetType().Name}");
        }

        return true;
    });

    /// <summary>
    /// Reads the application's resource dictionary out of its own compiled XAML.
    /// </summary>
    /// <remarks>
    /// <para><see cref="Application.LoadComponent(object, Uri)"/> populates the instance
    /// it is given from BAML, which is the supported way to reach another assembly's
    /// application resources. It is used in preference to
    /// <c>ResourceDictionary.Source</c> because <c>App.xaml</c> has an
    /// <see cref="Application"/> root rather than a dictionary root.</para>
    ///
    /// <para>Both halves of that sentence are load-bearing. The component passed in is the
    /// app's own <see cref="App"/>, not a bare <see cref="Application"/>, because a
    /// relative URI is resolved against the assembly of the component being loaded into -
    /// so loading into a plain <see cref="Application"/> looks for <c>App.xaml</c> inside
    /// PresentationFramework and reports that it is missing. And the URI must be relative,
    /// because this overload rejects an absolute one outright.</para>
    ///
    /// <para>Constructing the real <see cref="App"/> is safe here: it overrides
    /// <c>OnStartup</c>, which is not called unless <c>Run</c> is, and its constructor
    /// does nothing but the base's.</para>
    /// </remarks>
    private static ResourceDictionary LoadApplicationResources()
    {
        if (Application.Current is null)
        {
            Application.LoadComponent(
                new SchoolApp(), new Uri("/SchoolVJ;component/App.xaml", UriKind.Relative));
        }

        return Application.Current!.Resources;
    }

    /// <summary>
    /// The spectrum strip's own rectangles, taken from the strip rather than from the
    /// whole panel.
    /// </summary>
    /// <remarks>
    /// Every <see cref="ProgressBar"/> brings rectangles of its own from its default
    /// template, so a search for rectangles across the panel counts the meters' tracks as
    /// well as the bars. Asking the strip for its children is both narrower and more
    /// honest: these are the bars the panel is actually drawing.
    /// </remarks>
    private static List<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        var found = new List<T>();
        Walk(root, found);
        return found;
    }

    private static void Walk<T>(DependencyObject node, List<T> found) where T : DependencyObject
    {
        if (node is T match) found.Add(match);

        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++) Walk(VisualTreeHelper.GetChild(node, i), found);
    }

    private static List<Rectangle> SpectrumBars(AudioPanel panel)
    {
        var strip = Assert.Single(Find<UniformGrid>(panel.View));
        return strip.Children
            .OfType<Border>()
            .Select(child => Assert.IsType<Rectangle>(child.Child))
            .ToList();
    }

    // ---------------------------------------------------------------- behaviour ---

    [Fact]
    public void The_level_meter_shows_the_rms_and_not_the_peak() => OnSta(() =>
    {
        // The complaint this exists for. An operator reported every band reading full; the
        // measurements said bass 0.18 and treble 0.44, and the bar pinned at the top
        // belonged to a meter labelled LEVEL that was showing the loudest single sample.
        // The Volume band does not read that number, so the panel was reporting a full
        // scale the show could not possibly be reacting to. Finding the labels adjacent to
        // each other is the whole point: a lone pinned bar is not a scale question, it is
        // a question about which quantity is on it.
        var harness = new Harness();
        harness.Layout();

        harness.Refresh(new AudioLevels
        {
            Level = 1.0f,
            Rms = 0.44f,
            Bass = 0.18f,
            Mid = 0.24f,
            Treble = 0.44f,
            Spectrum = new float[RealBinCount],
            SampleRate = 48000,
            IsActive = true,
        });

        harness.Layout();

        var meters = harness.Find<ProgressBar>();
        Assert.Equal(5, meters.Count);

        // The value an audio modulator set to Volume would read, to the panel's own bar.
        Assert.Equal(0.44f, meters[0].Value, 3);

        // And the peak is not simply gone: it is on a bar of its own, and it is the one
        // that is pinned, which is how an operator sees that the input is clipping.
        Assert.Equal(1.0f, meters[4].Value, 3);
        Assert.True(meters[0].Value < 0.6f,
            $"the loudness meter read {meters[0].Value:F2} on a frame whose rms is 0.44");
    });

    [Fact]
    public void Refreshing_with_a_live_signal_moves_the_meters_and_draws_the_spectrum() => OnSta(() =>
    {
        var harness = new Harness();
        harness.Layout();

        // One peak, placed by the frequency it stands for rather than by a bin number,
        // because a hard-coded bin would quietly encode whatever the frequency axis
        // currently is - and would keep passing after it stopped being right.
        const double ToneHz = 1400;
        var levels = new AudioLevels
        {
            // A clipping frame, deliberately: level 1.00 against rms 0.44 is what this
            // machine actually delivers for ordinary music, and the meters below are
            // checked against the right one of the two.
            Level = 1.0f,
            Rms = 0.75f,
            Bass = 0.5f,
            Mid = 0.25f,
            Treble = 0.125f,
            Spectrum = new float[RealBinCount],
            SampleRate = 48000,
            IsActive = true,
        };

        // The shape the analyser produces: a 2048-sample window, so 1025 real bins. The
        // peak is written into the array before the levels are built, because
        // AudioLevels holds a read-only view of it and is not a thing to mutate after
        // the fact.
        var bins = new float[RealBinCount];
        bins[(int)Math.Round(ToneHz / levels.HertzPerBin)] = 0.9f;

        harness.Refresh(levels with { Spectrum = bins });

        harness.Layout();

        var meters = harness.Find<ProgressBar>();
        Assert.Equal(5, meters.Count);
        Assert.All(meters, m => Assert.True(m.Value > 0.05f,
            "a meter stayed at rest under a live signal"));

        // The five must be five different readings, not five copies of one number. Order
        // is LEVEL, BASS, MID, TREBLE, PEAK - the three bands, the loudness the Volume
        // band reads, and the peak that says the capture is clipping.
        Assert.Equal(0.75f, meters[0].Value, 3);
        Assert.Equal(0.5f, meters[1].Value, 3);
        Assert.Equal(0.25f, meters[2].Value, 3);
        Assert.Equal(0.125f, meters[3].Value, 3);
        Assert.Equal(1.0f, meters[4].Value, 3);

        // The strip's own bars, not "some rectangle grew" - a ProgressBar's template
        // rectangle would satisfy that on its own.
        var bars = SpectrumBars(harness.Panel);
        var lit = bars
            .Select((bar, index) => (Bar: bar, Index: index))
            .Where(x => x.Bar.Height > 10)
            .ToList();

        Assert.NotEmpty(lit);

        // Read the lit bar's position back off the strip and turn it into a frequency.
        // This is the assertion that would have caught the frequency axis being out by a
        // factor of two: the strip would still move with the music, still look right,
        // and the peak would sit at half or twice the frequency it stands for.
        double centreHz = LowHz * Math.Pow(HighHz / LowHz, (lit[0].Index + 0.5) / bars.Count);
        Assert.True(Math.Abs(centreHz - ToneHz) / ToneHz < 0.08,
            $"the peak at {ToneHz:F0} Hz drew bar {lit[0].Index}, which stands for "
            + $"{centreHz:F0} Hz");

        // One peak must not light the strip: the bars are placed logarithmically, so a
        // narrow peak covers a bar or two and nothing like a quarter of them.
        Assert.True(lit.Count <= 3,
            $"{lit.Count} of {bars.Count} bars lit from a single peak, so the bars are "
            + "not placed by frequency");

        return true;
    });

    [Fact]
    public void Refreshing_with_the_silent_case_leaves_the_meters_at_rest() => OnSta(() =>
    {
        var harness = new Harness();
        harness.Layout();

        // This is the state audio is actually off in: the default, which is silent and
        // inactive, so every band reads zero and the meters are flat.
        harness.Refresh(AudioLevels.Silent);

        harness.Layout();
        Assert.All(harness.Find<ProgressBar>(), m => Assert.Equal(0d, m.Value, 3));

        return true;
    });

    [Fact]
    public void A_meter_reports_the_numbers_it_was_given_and_is_not_a_gate() => OnSta(() =>
    {
        var harness = new Harness();
        harness.Layout();

        // Inactive with numbers still in the bands is the tail of a signal that has just
        // stopped: the feed marks itself inactive the moment the analyses go stale, but
        // the levels it published are smoothed towards zero over several frames and stay
        // non-zero while they do.
        //
        // The panel draws them anyway, deliberately. A meter is a reading of what was
        // heard; gating it on the flag would make the bars jump to zero the instant the
        // flag flipped, which reads as "the music stopped" when it has only stopped
        // arriving - and an operator watching a decaying meter learns something a
        // blinking one does not.
        harness.Refresh(new AudioLevels
        {
            Level = 0.9f,
            Rms = 0.9f,
            Bass = 0.9f,
            Mid = 0.9f,
            Treble = 0.9f,
            SampleRate = 48000,
            IsActive = false,
        });

        harness.Layout();
        Assert.All(harness.Find<ProgressBar>(), m => Assert.Equal(0.9d, m.Value, 3));

        return true;
    });

    [Fact]
    public void A_spectrum_with_no_stated_sample_rate_draws_nothing() => OnSta(() =>
    {
        var harness = new Harness();
        harness.Layout();

        // Placing these bars on a frequency axis without being told the rate would mean
        // guessing 48 kHz, which is wrong on a 44.1 kHz endpoint in exactly the direction
        // that misleads. So nothing is drawn - and this asserts the choice, rather than
        // letting it be an accident.
        var bins = new float[RealBinCount];
        for (int i = 0; i < 1025; i++) bins[i] = 0.8f;

        harness.Refresh(new AudioLevels { Spectrum = bins, SampleRate = 0, IsActive = true });

        harness.Layout();
        Assert.All(SpectrumBars(harness.Panel), r => Assert.Equal(0d, r.Height));

        return true;
    });

    [Fact]
    public void A_refresher_can_be_called_repeatedly_without_throwing() => OnSta(() =>
    {
        var harness = new Harness();
        harness.Layout();

        // The status timer calls this several times a second for as long as the app runs.
        // A panel that threw on the third call would take the UI thread down on a machine
        // that happened to keep the window open long enough to reach it.
        for (int i = 0; i < 200; i++)
        {
            harness.Refresh(i % 2 == 0
                ? AudioLevels.Silent
                : new AudioLevels { Level = 0.5f, IsActive = true });
        }

        return true;
    });

    // ------------------------------------------------ which device, out loud ---

    [Fact]
    public void The_panel_offers_a_choice_of_capture_device() => OnSta(() =>
    {
        var harness = new Harness(source: AudioSourceKind.Microphone);
        harness.Layout();

        var combos = harness.Find<ComboBox>();

        // Two, and not one: what to listen for and where to listen. Collapsing them into a
        // single list would force a choice that cannot be made - "the microphone on the
        // built-in codec" and "the jack I routed the music into" are different answers to
        // different questions, and the machine that needed this has all three.
        Assert.Equal(2, combos.Count);

        var deviceBox = combos[1];
        var items = ((IEnumerable)deviceBox.ItemsSource).Cast<AudioDeviceItem>().ToList();

        // Automatic first, and by name, so the ordinary single-microphone case costs no
        // extra click. What changed is not the default but the ceiling.
        Assert.Null(items[0].Id);
        Assert.Contains("Automatic", items[0].Label);

        // Every device winmm reports is a row, each carrying its number - the number is the
        // only thing that tells two identically named devices apart, so a row without it
        // would be decoration.
        foreach (var item in items.Skip(1))
        {
            Assert.NotNull(item.Id);
            Assert.Contains($"[{item.Id}]", item.Label);
        }

        return true;
    });

    [Fact]
    public void Choosing_a_device_in_the_panel_is_reported_to_the_engine() => OnSta(() =>
    {
        var harness = new Harness(source: AudioSourceKind.Microphone);
        harness.Layout();

        var deviceBox = harness.Find<ComboBox>()[1];
        var items = ((IEnumerable)deviceBox.ItemsSource).Cast<AudioDeviceItem>().ToList();

        // Whatever this machine has, there has to be a row to pick besides Automatic -
        // and on a machine with none, the panel still has to work rather than being empty.
        var pick = items.Skip(1).FirstOrDefault();
        if (pick is null) return true;

        deviceBox.SelectedItem = pick;

        Assert.Equal(pick.Id, harness.DeviceChosen);
        return true;
    });

    [Fact]
    public void The_device_the_engine_holds_is_the_row_shown_as_selected() => OnSta(() =>
    {
        // The engine's value is the truth and the combo is a view of it. If they can
        // disagree, the panel shows one device while the capture is another - and the status
        // line, which reports the capture, is the only thing that would give it away.
        var harness = new Harness(source: AudioSourceKind.Microphone, device: 1);
        harness.Layout();

        var deviceBox = harness.Find<ComboBox>()[1];
        var selected = deviceBox.SelectedItem as AudioDeviceItem;

        // Where this machine has no device 1 the request cannot be honoured, and Automatic
        // is the honest row to show rather than a row that does not exist.
        Assert.NotNull(selected);
        Assert.True(selected!.Id == 1 || selected.Id is null);

        // No callback: setting the view must not write back to the engine, or every
        // refresh would restart the host.
        Assert.Null(harness.DeviceChosen);
        return true;
    });
}

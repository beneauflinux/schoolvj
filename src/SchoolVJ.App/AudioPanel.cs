using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using SchoolVJ.Audio;
using SchoolVJ.Audio.Interop;
using SchoolVJ.Core;
using SchoolVJ.Engine;

namespace SchoolVJ.App;

/// <summary>
/// The operator's audio block: what is being listened to, whether it is working, and how
/// loud it is right now.
/// </summary>
/// <remarks>
/// <para><b>Why this is a panel and not four sliders.</b> The source is one setting, so it
/// is a combo. Everything else here is a measurement, and a measurement that looks like a
/// slider invites an operator to drag it - which would do nothing at all. Meters and a
/// status sentence can only be read, so that is all they offer.</para>
///
/// <para><b>Why the status sentence is the important control.</b> Audio reactivity fails in
/// four different ways that look identical from the projector: no audio host running, no
/// endpoint, an endpoint that refuses to open, and a host that opens and then hears
/// nothing. A dark beam and a silent meter are the same picture in all four. So the panel
/// names which one it is, in the words the host used, and the log gets the same line.</para>
///
/// <para><b>Why the meters are shown even when nothing is listening.</b> An operator
/// turning audio on for the first time needs to see that it is doing something before
/// they start building a show on top of it. A flat panel tells them nothing about whether
/// the fault is the setting or the show.</para>
/// </remarks>
public sealed class AudioPanel
{
    /// <summary>How many bars the spectrum strip is drawn with.</summary>
    private const int SpectrumBars = 48;

    /// <summary>The strip covers roughly this range of the audible spectrum.</summary>
    private const double LowHz = 30;
    private const double HighHz = 16000;

    private readonly AudioFeed _feed;
    private readonly Func<AudioSourceKind> _currentSource;
    private readonly Action<AudioSourceKind> _setSource;
    private readonly Func<int?> _currentDevice;
    private readonly Action<int?> _setDevice;
    private readonly Func<string, object> _resource;

    private readonly Border _root;
    private readonly ComboBox _sourceBox;
    private readonly ComboBox _deviceBox;
    private readonly TextBlock _statusText;
    private readonly TextBlock _tempoText;
    private readonly Dictionary<string, (ProgressBar Bar, TextBlock Readout)> _meters;
    private readonly Rectangle[] _bars;
    private readonly Brush _barBrush;
    private readonly Brush _barHotBrush;

    private bool _syncing;

    public AudioPanel(
        AudioFeed feed,
        Func<AudioSourceKind> currentSource,
        Action<AudioSourceKind> setSource,
        Func<int?> currentDevice,
        Action<int?> setDevice,
        Func<string, object> resource)
    {
        _feed = feed;
        _currentSource = currentSource;
        _setSource = setSource;
        _currentDevice = currentDevice;
        _setDevice = setDevice;
        _resource = resource;

        _barBrush = (Brush)resource("BrushAccentDim");
        _barHotBrush = (Brush)resource("BrushAccent");

        var host = new StackPanel();

        host.Children.Add(new TextBlock
        {
            Style = (Style)resource("SectionHeader"),
            Text = "AUDIO  (music)",
        });

        host.Children.Add(new Border
        {
            Height = 1,
            Background = (Brush)resource("BrushBorder"),
            Margin = new Thickness(0, 2, 0, 6),
        });

        _sourceBox = new ComboBox
        {
            FontSize = 11,
            MinHeight = 24,
            Margin = new Thickness(0, 0, 0, 6),
            ToolTip = "What the beams react to. System audio is what this machine is playing.",
            ItemsSource = new[]
            {
                new AudioSourceItem(AudioSourceKind.Off),
                new AudioSourceItem(AudioSourceKind.SystemAudio),
                new AudioSourceItem(AudioSourceKind.Microphone),
            },
        };
        _syncing = true;
        _sourceBox.SelectedIndex = (int)_currentSource();
        _syncing = false;
        _sourceBox.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            if (_sourceBox.SelectedItem is AudioSourceItem item) _setSource(item.Value);
        };
        host.Children.Add(_sourceBox);

        // The device list, and the reason for it. Name matching picks the device whose name
        // looks right; on the machine that forced this it picked between two microphones on
        // two different jacks, because both were microphones and one happened to be
        // enumerated first. There is no rule that distinguishes "the mic in the lid" from
        // "the jack on the front" - the name does not say which, and the number is the only
        // thing that does. So the choice is offered rather than inferred.
        //
        // Automatic stays first and stays the default: for the ordinary case - one
        // microphone, one Stereo Mix - the guess is right and the extra click is noise.
        // What changed is not the default but the ceiling: what used to be a dead end is
        // now something the operator can get out of.
        _deviceBox = new ComboBox
        {
            FontSize = 11,
            MinHeight = 24,
            Margin = new Thickness(0, 0, 0, 6),
            ToolTip =
                "Which recording device to open. Automatic picks one by name. Choose a name " +
                "here when there is more than one input, or when Windows routes playback " +
                "somewhere Stereo Mix does not follow.",
            ItemsSource = BuildDeviceList(),
        };
        _syncing = true;
        SelectCurrentDevice();
        _syncing = false;
        _deviceBox.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            if (_deviceBox.SelectedItem is AudioDeviceItem item) _setDevice(item.Id);
        };

        // Rebuilt when the list is opened rather than on a timer. A device appearing is the
        // thing most likely to need it - plugging in a USB interface, plugging in a cable
        // that changes which jack the codec offers - and that is always something the
        // operator just did and is looking at. Polling for it would mean asking the driver
        // five times a second about something that changes twice a show.
        _deviceBox.DropDownOpened += (_, _) =>
        {
            _syncing = true;
            _deviceBox.ItemsSource = BuildDeviceList();
            SelectCurrentDevice();
            _syncing = false;
        };
        host.Children.Add(_deviceBox);

        _meters = new();

        // LEVEL is the RMS, and that is not a renaming. It is the number the Volume band
        // reads, so a meter showing anything else makes the panel lie about its own
        // effect: measured through Stereo Mix the peak sat at a median of 0.938 with half
        // of all frames at the ceiling, while the RMS was 0.442. An operator looking at a
        // bar pinned at the top next to BASS at 0.18 concludes the analysis is stuck open
        // and turns the gain down, which makes the bands worse and the bar no better.
        //
        // PEAK is kept as its own row rather than dropped, because a value that reads 1.00
        // for the whole show is a real and useful thing to see: the capture is clipping,
        // and a clipped signal has its energy smeared across every band, which flattens
        // the very differences the bands exist to show. A clipping warning nobody can see
        // is a warning that does not exist.
        foreach (string name in new[] { "LEVEL", "BASS", "MID", "TREBLE", "PEAK" })
        {
            host.Children.Add(Meter(name, out var bar, out var readout));
            _meters[name] = (bar, readout);
        }

        // The spectrum strip, drawn as rectangles rather than an image: it repaints five
        // times a second, and writing forty-eight rectangle heights is nothing next to
        // building a bitmap for every frame of a meter that is read, not watched.
        // A UniformGrid, not a Grid of forty-eight children: equal widths come for free
        // and stay equal, whereas a plain Grid would give every column the width of its
        // content - which is nothing, because the bars are empty when audio is off.
        var strip = new UniformGrid
        {
            Columns = SpectrumBars,
            Height = 30,
            Margin = new Thickness(0, 6, 0, 0),
        };
        _bars = new Rectangle[SpectrumBars];
        for (int i = 0; i < SpectrumBars; i++)
        {
            var frame = new Border
            {
                Height = 28,
                Margin = new Thickness(1, 0, 1, 0),
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = (Brush)resource("BrushBgRaised"),
                Child = new Rectangle
                {
                    Height = 0,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Fill = _barBrush,
                },
            };
            _bars[i] = (Rectangle)frame.Child;
            strip.Children.Add(frame);
        }
        host.Children.Add(strip);

        // The tempo, in one line. Worth its own row rather than being folded into the
        // status sentence: an operator tuning a show to a song watches the BPM lock the
        // way they watch a level, and a number that appears and disappears inside a
        // sentence is a number they have to hunt for. The bracket around the confidence
        // says how much to trust it, because a BPM that is still settling and one that is
        // locked look identical without it.
        _tempoText = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 6, 0, 0),
            Foreground = (Brush)resource("BrushAccent"),
            Text = "tempo:  —",
        };
        host.Children.Add(_tempoText);

        _statusText = new TextBlock
        {
            FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
            Foreground = (Brush)resource("BrushFgDim"),
        };
        host.Children.Add(_statusText);

        host.Children.Add(new TextBlock
        {
            FontSize = 9,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
            Foreground = (Brush)resource("BrushFgDim"),
            Text =
                "To react to the music, add a modulator to any parameter and set it to " +
                "Audio. Bands: volume, bass, mid, treble, beat, or one point along the spectrum.",
        });

        _root = new Border { Padding = new Thickness(8), Child = host };
    }

    /// <summary>The panel body, for the window's grid to host.</summary>
    public UIElement View => _root;

    private FrameworkElement Meter(string name, out ProgressBar bar, out TextBlock readout)
    {
        var grid = new Grid { Margin = new Thickness(0, 1, 0, 1) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });

        var label = new TextBlock
        {
            Text = name,
            FontSize = 9,
            Foreground = (Brush)_resource("BrushFgDim"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(label, 0);

        bar = new ProgressBar
        {
            Height = 8,
            Minimum = 0,
            Maximum = 1,
            Value = 0,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)_resource("BrushAccent"),
            Background = (Brush)_resource("BrushBgRaised"),
            BorderThickness = new Thickness(0),
        };
        Grid.SetColumn(bar, 1);

        readout = new TextBlock
        {
            Text = "0.00",
            FontSize = 9,
            Foreground = (Brush)_resource("BrushFgDim"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
        };
        Grid.SetColumn(readout, 2);

        grid.Children.Add(label);
        grid.Children.Add(bar);
        grid.Children.Add(readout);

        return grid;
    }

    /// <summary>
    /// Repaints the meters from the last frame's levels. Called at the status rate.
    /// </summary>
    /// <remarks>
    /// Reads the render thread's published levels rather than calling the feed for a new
    /// analysis: what is drawn here is exactly the number the beams are using this frame,
    /// and a meter that showed its own freshly-analysed value would disagree with the
    /// projector by up to a frame.</remarks>
    public void Refresh(AudioLevels levels)
    {
        // LEVEL is the RMS, because that is what AudioModulator's Volume band reads, and a
        // meter has to show the thing it is standing in for. PEAK carries the loudest
        // single sample, which is how a capture that is clipping announces itself.
        Set("LEVEL", levels.Rms);
        Set("BASS", levels.Bass);
        Set("MID", levels.Mid);
        Set("TREBLE", levels.Treble);
        Set("PEAK", levels.Level);

        DrawSpectrum(levels.Spectrum, levels.HertzPerBin, levels.RealBins);

        _tempoText.Text = levels.BeatConfidence >= BeatClock.LockConfidence
            ? $"tempo:  {levels.Bpm:0.0} BPM   lock {levels.BeatConfidence:0.00}"
            : levels.Bpm > 0
                ? $"tempo:  {levels.Bpm:0.0} BPM   still settling"
                : "tempo:  —";

        // The combo is the one control that can drift: the engine turns audio off in more
        // than one place, and a combo still showing "System audio" while the host has been
        // stopped is a lie the operator would act on.
        int index = (int)_currentSource();
        if (_sourceBox.SelectedIndex != index)
        {
            _syncing = true;
            _sourceBox.SelectedIndex = index;
            _syncing = false;
        }

        _statusText.Text = _currentSource() switch
        {
            AudioSourceKind.Off =>
                "Off. Pick system audio or microphone to react to music/room.",

            // While audio is arriving, the feed's own sentence is the whole answer: it already names
            // the device and the stack it came from, so wrapping it again would print the
            // device twice. The device is named separately because it is parsed out of
            // that sentence and is therefore the one part that cannot be stale.
            _ when levels.IsActive =>
                string.IsNullOrWhiteSpace(_feed.DeviceName)
                    ? _feed.Status
                    : $"listening to {_feed.DeviceName}",

            AudioSourceKind.Microphone =>
                $"microphone: {_feed.Status}",

            AudioSourceKind.SystemAudio =>
                $"system audio: {_feed.Status}",

            _ => _feed.Status,
        };
    }

    private static IReadOnlyList<AudioDeviceItem> BuildDeviceList()
    {
        var items = new List<AudioDeviceItem> { new(null, "Automatic  (pick by name)") };

        // waveInGetNumDevs answers with a number, not a status, and on a machine with no
        // recording device at all it says zero. That is a real machine - a laptop with the
        // microphone disabled - so it is rendered as an honest empty list rather than as an
        // exception in a constructor, which would take the whole panel down over a list
        // nobody needs while audio is off.
        foreach (var device in WaveIn.Devices())
        {
            items.Add(new AudioDeviceItem((int)device.Id, DescribeDevice(device)));
        }

        return items;
    }

    /// <summary>Names the device and says which job it would be picked for.</summary>
    /// <remarks>
    /// The parenthetical is not decoration. With three devices on a machine and two of them
    /// microphones, "Externes Mikrofon (Realtek)" tells the operator which jack it is and
    /// "Lautsprecher (Realtek)" tells them the other kind is not on the list at all. Without
    /// the guess it makes, they have to work out from the name which of several similar ones
    /// carries their music - which is the guess this list was added to replace, moved to a
    /// place where it can at least be seen.
    /// </remarks>
    private static string DescribeDevice(WaveInDevice device)
    {
        string guess = MixDeviceNames.IsMixDevice(device.Name)
            ? "what this PC is playing"
            : "a microphone or line input";

        string channels = device.Channels == 0 ? "" : $", {device.Channels} ch";
        return $"{device.Name} [{device.Id}]  -  {guess}{channels}";
    }

    private void SelectCurrentDevice()
    {
        int? wanted = _currentDevice();
        var items = _deviceBox.ItemsSource as IEnumerable<AudioDeviceItem>;

        // The list always begins with the automatic entry, so the fallback is index 0 and
        // exists to keep the combo showing something when the device the engine holds is
        // not in the list that was just built - which happens when a capture device is
        // unplugged while the app is open. Falling back to Automatic here does not switch
        // the feed on; the device combo and the source combo are separate, and the engine's
        // value only changes when somebody chooses here.
        AudioDeviceItem? match = null;
        if (items is not null)
        {
            foreach (var item in items)
            {
                if (item.Id == wanted) { match = item; break; }
            }

            match ??= items.FirstOrDefault();
        }

        _deviceBox.SelectedItem = match;
    }

    private void Set(string name, float value)
    {
        if (!_meters.TryGetValue(name, out var m)) return;
        float v = Math.Clamp(value, 0f, 1f);
        m.Bar.Value = v;
        m.Readout.Text = v.ToString("0.00");
    }

    /// <summary>
    /// Draws the spectrum, grouped logarithmically.
    /// </summary>
    /// <remarks>
    /// <para>Logarithmic, and not because it looks better. The bins are evenly spaced in
    /// <i>frequency</i>, so on a linear grouping almost every bar is empty and all the
    /// information is jammed into the first three - which is a picture of nothing. Spacing
    /// the bars the way the ear does puts a bar per octave-ish, and a bar that lights up
    /// then means something an operator can act on.</para>
    ///
    /// <para>Peak within each bar rather than mean. A bar showing the loudest bin in its
    /// range is what a peak meter does and what a spectrum analyser shows; an average
    /// would make a bass note's tail light the whole low end.</para></remarks>
    private void DrawSpectrum(IReadOnlyList<float>? spectrum, double hertzPerBin, int realBins)
    {
        // Without a stated rate there is no honest way to place these bars on a frequency
        // axis, and guessing 48 kHz would be wrong on a 44.1 kHz endpoint in exactly the
        // direction that misleads: a bass note drawn where a hi-hat belongs. Nothing is
        // drawn instead, and the status line says why.
        bool have = spectrum is { Count: > 1 } && hertzPerBin > 0 && realBins > 1;

        for (int i = 0; i < _bars.Length; i++)
        {
            float height = 0f;

            if (have)
            {
                double lo = LowHz * Math.Pow(HighHz / LowHz, i / (double)_bars.Length);
                double hi = LowHz * Math.Pow(HighHz / LowHz, (i + 1) / (double)_bars.Length);

                // Clamped into the real half. The mirrored bins past it are the same
                // signal again, so including them would light every bar that a real one
                // already lit and make the display twice as tall as the music.
                int from = Math.Clamp((int)(lo / hertzPerBin), 0, realBins - 1);
                int to = Math.Clamp((int)(hi / hertzPerBin), from, realBins - 1);

                float peak = 0f;
                for (int b = from; b <= to && b < spectrum!.Count; b++)
                {
                    if (spectrum[b] > peak) peak = spectrum[b];
                }
                height = Math.Clamp(peak, 0f, 1f);
            }

            // A minimum of one pixel when there is something to show, because a bar of
            // exactly zero height is indistinguishable from a bar that was never drawn.
            _bars[i].Height = have ? Math.Max(1.0, height * 28.0) : 0.0;
            _bars[i].Fill = height > 0.55f ? _barHotBrush : _barBrush;
        }
    }
}

/// <summary>One entry in the source combo.</summary>
public sealed record AudioSourceItem(AudioSourceKind Value)
{
    public string Name => Value switch
    {
        AudioSourceKind.Off => "Off",
        AudioSourceKind.SystemAudio => "System audio  (what this PC is playing)",
        AudioSourceKind.Microphone => "Microphone  (room, live band)",
        _ => Value.ToString(),
    };

    public override string ToString() => Name;
}

/// <summary>
/// One entry in the device combo: a recording device, or the absence of a choice.
/// </summary>
/// <remarks>
/// The id is nullable on purpose, and null means "let the name matching decide" rather than
/// "device number zero". Those are different requests and one of them is the default, so a
/// sentinel was needed rather than reusing zero - which is a real device, the first one
/// winmm reports on most machines.
/// </remarks>
public sealed record AudioDeviceItem(int? Id, string Label)
{
    public override string ToString() => Label;
}

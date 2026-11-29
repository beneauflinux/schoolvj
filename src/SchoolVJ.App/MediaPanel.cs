using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using SchoolVJ.Core.Sources;
using SchoolVJ.Engine;

namespace SchoolVJ.App;

/// <summary>
/// The transport and status block shown above a clip's parameter sliders.
///
/// </summary>
/// <remarks>
/// <para>Two things about a clip cannot be sliders. Choosing the file needs a file dialog,
/// because the whole point is that the operator does not have to know where on disk their
/// footage lives; and the state of the decoder - is it open, how big is it, how long is
/// it, how many frames has it produced, why is it not showing - is an answer, not a
/// setting. Both sit here rather than in the reflection-driven parameter list because
/// both are specific to media, and a generic "expose every property" inspector would turn
/// the file path into a text box nobody can type a valid path into.</para>
///
/// <para><see cref="Speed"/> and <see cref="Offset"/> are deliberately *not* repeated
/// here. They are <c>AnimatedParam</c>s like any other, so the parameter panel already
/// gives them sliders with modulators attached, and putting a second plain slider on the
/// same value would give the operator two controls with different lifetimes and no way
/// to tell which one a modulator is following.</para>
///
/// <para>The status line is the important part. A clip that fails to open draws nothing,
/// and a layer that draws nothing looks exactly like a layer that was never switched on.
/// The only thing standing between that and a dark projector with no explanation is a
/// sentence on the panel saying why, so this block reads the engine's published report
/// rather than guessing from the model, which knows nothing about decoders.</para>
/// </remarks>
public sealed class MediaPanel
{
    private readonly Func<MediaSource?> _current;
    private readonly Func<ClipReport?> _report;
    private readonly Action _pushShow;
    private readonly Func<Window?> _owner;
    private readonly Action _rescan;

    private readonly StackPanel _host;
    private readonly Border _root;

    private TextBlock? _fileText;
    private TextBlock? _statusText;
    private TextBlock? _hintText;
    private ComboBox? _fitBox;
    private CheckBox? _loopBox;
    private CheckBox? _pauseBox;

    /// <summary>True while the code is setting a control, so its handler does not echo back.</summary>
    private bool _syncing;

    private readonly Func<string, object> _resource;

    public MediaPanel(
        Func<MediaSource?> current,
        Func<ClipReport?> report,
        Action pushShow,
        Func<Window?> owner,
        Action rescan,
        Func<string, object> resource)
    {
        _current = current;
        _report = report;
        _pushShow = pushShow;
        _owner = owner;
        _rescan = rescan;
        _resource = resource;

        _host = new StackPanel();
        _root = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Margin = new Thickness(0, 0, 0, 8),
            Padding = new Thickness(0, 0, 0, 8),
            Child = _host,
            Visibility = Visibility.Collapsed,
        };
    }

    /// <summary>The block to insert at the top of the parameters panel.</summary>
    public UIElement View => _root;

    /// <summary>
    /// Rebuilds the block for the selected source. Called whenever the source selection
    /// changes, which is also when the parameters are rebuilt.
    /// </summary>
    public void Rebuild()
    {
        _syncing = true;
        _host.Children.Clear();
        _fileText = null;
        _statusText = null;
        _hintText = null;
        _fitBox = null;
        _loopBox = null;
        _pauseBox = null;

        if (_current() is not { } media)
        {
            _root.Visibility = Visibility.Collapsed;
            _syncing = false;
            return;
        }

        _root.BorderBrush = (Brush)_resource("BrushBorder");
        _root.Visibility = Visibility.Visible;

        // ---- the file ----
        var fileRow = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        fileRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        fileRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        fileRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _fileText = new TextBlock
        {
            Text = Display(media.FilePath),
            FontSize = 11,
            Foreground = (Brush)_resource("BrushFg"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = media.FilePath,
        };
        Grid.SetColumn(_fileText, 0);

        var browse = new Button { Content = "Open file...", Padding = new Thickness(8, 2, 8, 2), MinHeight = 24 };
        browse.Click += (_, _) => ChooseFile(media);
        Grid.SetColumn(browse, 1);

        var clear = new Button { Content = "Clear", Padding = new Thickness(8, 2, 8, 2), MinHeight = 24, Margin = new Thickness(4, 0, 0, 0) };
        clear.Click += (_, _) =>
        {
            media.FilePath = "";
            _pushShow();
            _rescan();
        };
        Grid.SetColumn(clear, 2);

        fileRow.Children.Add(_fileText);
        fileRow.Children.Add(browse);
        fileRow.Children.Add(clear);
        _host.Children.Add(fileRow);

        // ---- fit, loop, pause ----
        _fitBox = new ComboBox { FontSize = 11, Margin = new Thickness(0, 0, 0, 6) };
        _fitBox.ItemsSource = Enum.GetValues<MediaFit>().Select(f => new MediaFitItem(f)).ToList();
        _fitBox.SelectedIndex = (int)media.Fit;
        _fitBox.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            if (_fitBox.SelectedItem is MediaFitItem item) media.Fit = item.Value;
            _pushShow();
            _rescan();
        };
        _host.Children.Add(_fitBox);

        var flags = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };

        _loopBox = new CheckBox { Content = "Loop", IsChecked = media.Loop, FontSize = 11, Margin = new Thickness(0, 0, 12, 0) };
        _loopBox.Checked += (_, _) => Flag(media, loop: true);
        _loopBox.Unchecked += (_, _) => Flag(media, loop: true);
        flags.Children.Add(_loopBox);

        _pauseBox = new CheckBox { Content = "Pause clip", IsChecked = media.Paused, FontSize = 11 };
        _pauseBox.Checked += (_, _) => Flag(media, loop: false);
        _pauseBox.Unchecked += (_, _) => Flag(media, loop: false);
        flags.Children.Add(_pauseBox);

        _host.Children.Add(flags);

        // ---- status ----
        _statusText = new TextBlock { FontSize = 10, TextWrapping = TextWrapping.Wrap, Opacity = 0.9,
            Foreground = (Brush)_resource("BrushFgDim"),
        };
        _host.Children.Add(_statusText);

        _hintText = new TextBlock
        {
            FontSize = 9,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0),
            Foreground = (Brush)_resource("BrushFgDim"),
        };
        _host.Children.Add(_hintText);

        _syncing = false;
        Refresh();
    }

    /// <summary>
    /// Writes a checkbox straight into the model. The clip's transport has to work on the
    /// very next frame, so this does not go through the parameter view models - there is
    /// no animated value here to evaluate, and going round them would mean the transport
    /// takes effect at the next modulator tick.
    /// </summary>
    private void Flag(MediaSource media, bool loop)
    {
        if (_syncing) return;
        if (loop) media.Loop = _loopBox?.IsChecked == true;
        else media.Paused = _pauseBox?.IsChecked == true;
        _pushShow();
    }

    private static string Display(string path) =>
        string.IsNullOrWhiteSpace(path) ? "(no file chosen)" : Path.GetFileName(path);

    private void ChooseFile(MediaSource media)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose a clip",
            Filter =
                "Video and images|*.mp4;*.mov;*.webm;*.avi;*.wmv;*.mkv;*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.ico|" +
                "Video|*.mp4;*.mov;*.webm;*.avi;*.wmv;*.mkv|" +
                "Images|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.ico|" +
                "All files|*.*",
            CheckFileExists = true,
        };

        // Start where the current clip is, so re-picking a sibling file is one click
        // rather than a navigation through a large folder tree.
        if (!string.IsNullOrWhiteSpace(media.FilePath))
        {
            var dir = Path.GetDirectoryName(media.FilePath);
            if (dir is not null && Directory.Exists(dir)) dialog.InitialDirectory = dir;
        }

        if (dialog.ShowDialog(_owner()) != true) return;

        media.FilePath = dialog.FileName;

        // A file with no offset starts at its beginning; carrying a 900 s offset over
        // from the previous clip is the kind of thing that looks like a broken decoder.
        media.Offset.Base = 0f;

        if (_fileText is not null)
        {
            _fileText.Text = Display(media.FilePath);
            _fileText.ToolTip = media.FilePath;
        }
        _pushShow();
        _rescan();
    }

    /// <summary>
    /// Repaints the status line from the engine's last published report. Called at the
    /// status-timer rate, which is as often as the report itself changes.
    /// </summary>
    public void Refresh()
    {
        if (_statusText is null || _current() is not { } media) return;

        var report = _report();

        if (report is null)
        {
            // No report yet means the render thread has not published one for this clip.
            // Say that rather than showing the model, which would read as "everything is
            // fine" for a clip that has not been looked at.
            _statusText.Text = "waiting for the renderer...";
            if (_hintText is not null) _hintText.Text = string.Empty;
            return;
        }

        _statusText.Text = report.Summary;

        var hint = _hintText!;
        hint.Text = report.Error switch
        {
            // The reason comes first and on its own line: it is the only thing on this
            // panel that changes what the operator should do next.
            not null => report.Error,

            // Then the position. The summary cannot carry it, and without it there is no
            // way to tell a clip parked on its first frame from one that has looped ten
            // times over.
            _ when report.DurationSeconds is { } length && length > 0 =>
                $"at {Math.Clamp(report.PositionSeconds, 0, length):0.00} s of {length:0.00} s",

            // A clip whose length is unknown gets nothing here rather than a guess. A
            // video's length is measured by playing it through, so until then there is
            // genuinely no number to show, and a fake one would be worse than none.
            _ => string.Empty,
        };
    }
}

/// <summary>One entry in the fit combo, so the combo is filled from the enum.</summary>
public sealed record MediaFitItem(MediaFit Value)
{
    public string Name => Value switch
    {
        MediaFit.Stretch => "Stretch  (fill the quad, squash the clip)",
        MediaFit.Fit => "Fit  (whole clip, black bars)",
        MediaFit.Cover => "Cover  (fill the quad, crop the clip)",
        MediaFit.FitTransparent => "Fit + transparent bars  (show the layer beneath)",
        _ => Value.ToString(),
    };

    public override string ToString() => Name;
}
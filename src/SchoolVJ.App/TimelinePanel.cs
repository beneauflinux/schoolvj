using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using SchoolVJ.Core;

namespace SchoolVJ.App;

public sealed class TimelinePanel
{
    private readonly Func<double> _getTime;
    private readonly Action<double> _setTime;
    private readonly Action _pushShow;
    private readonly Func<string, object?> _resource;

    private readonly Border _root;
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly Canvas _rulerCanvas = new() { Height = 24, Background = Brushes.Transparent };
    private readonly Canvas _trackCanvas = new() { Height = 120, Background = new SolidColorBrush(Color.FromRgb(20, 20, 20)) };
    private readonly ListBox _trackList = new() { SelectionMode = SelectionMode.Single };
    private readonly ToggleButton _playBtn = new() { Content = "Play", MinWidth = 48, Margin = new Thickness(0, 0, 4, 0) };
    private readonly ToggleButton _loopBtn = new() { Content = "Loop", MinWidth = 48, Margin = new Thickness(0, 0, 4, 0) };
    private readonly TextBlock _timeLabel = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0) };
    private readonly Slider _zoom = new() { Minimum = 10, Maximum = 400, Value = 100, Width = 120 };
    private readonly TextBox _durationBox = new() { Width = 40 };

    private readonly ObservableCollection<TimelineTrackVM> _tracks = new();
    private TimelineTrackVM? _selected;
    private double _duration = 30.0;
    private double _time = 0.0;
    private bool _playing;
    private bool _loop;
    private bool _isInitialized;

    private bool _draggingPlayhead;
    private bool _draggingKey;
    private TimelineKeyframeVM? _dragKey;
    private Point _dragStart;

    public TimelinePanel(Func<double> getTime, Action<double> setTime, Action pushShow, Func<string, object?> resource)
    {
        _getTime = getTime;
        _setTime = setTime;
        _pushShow = pushShow;
        _resource = resource;

        _root = new Border
        {
            Child = _scroll,
            Margin = new Thickness(0)
        };

        // Try to apply Panel style if available
        if (_resource("Panel") is Style panelStyle)
            _root.Style = panelStyle;

        _root.Padding = new Thickness(6);

        BuildLayout();
        WireEvents();
        CompositionTarget.Rendering += OnRendering;
    }

    public UIElement View => _root;

    public bool Playing
    {
        get => _playing;
        set
        {
            _playing = value;
            _playBtn.IsChecked = value;
        }
    }

    public bool Loop
    {
        get => _loop;
        set
        {
            _loop = value;
            _loopBtn.IsChecked = value;
        }
    }

    public double Duration
    {
        get => _duration;
        set
        {
            _duration = Math.Max(1.0, value);
            if (_durationBox.Text != _duration.ToString("0", CultureInfo.InvariantCulture))
                _durationBox.Text = _duration.ToString("0", CultureInfo.InvariantCulture);
            Redraw();
        }
    }

    public double Time
    {
        get => _time;
        set
        {
            _time = Math.Clamp(value, 0.0, _duration);
            _setTime(_time);
            RedrawPlayhead();
            UpdateTimeLabel();
        }
    }

    public void SetTracks(IEnumerable<TimelineTrackVM> tracks)
    {
        _tracks.Clear();
        foreach (var t in tracks)
            _tracks.Add(t);

        if (_tracks.Count > 0 && _selected is null)
            _trackList.SelectedIndex = 0;

        Redraw();
    }

    private void BuildLayout()
    {
        var topPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        topPanel.Children.Add(_playBtn);
        topPanel.Children.Add(_loopBtn);

        topPanel.Children.Add(new TextBlock { Text = "Duration", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 4, 0) });
        _durationBox.Text = _duration.ToString("0", CultureInfo.InvariantCulture);
        topPanel.Children.Add(_durationBox);

        topPanel.Children.Add(_timeLabel);
        UpdateTimeLabel();

        topPanel.Children.Add(new TextBlock { Text = "Zoom %", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 4, 0) });
        topPanel.Children.Add(_zoom);

        var addBtn = new Button { Content = "Add Key", Margin = new Thickness(8, 0, 0, 0), MinWidth = 60 };
        addBtn.Click += (_, _) =>
        {
            if (_selected is not null)
            {
                _selected.AddAt(_time);
                Redraw();
                _pushShow();
            }
        };
        topPanel.Children.Add(addBtn);

        var delBtn = new Button { Content = "Del Key", Margin = new Thickness(4, 0, 0, 0), MinWidth = 60 };
        delBtn.Click += (_, _) =>
        {
            if (_selected is not null && _dragKey is not null)
            {
                _selected.Remove(_dragKey);
                _dragKey = null;
                Redraw();
                _pushShow();
            }
        };
        topPanel.Children.Add(delBtn);

        var content = new StackPanel();
        content.Children.Add(topPanel);

        var rulerHost = new Border { BorderBrush = Brushes.DimGray, BorderThickness = new Thickness(0, 0, 0, 1), Child = _rulerCanvas };
        content.Children.Add(rulerHost);
        content.Children.Add(_trackCanvas);

        var hint = new TextBlock { Text = "Timeline: editor + optional playback (Live-first).", FontSize = 9, Opacity = 0.6, Margin = new Thickness(2, 2, 0, 0) };
        content.Children.Add(hint);

        _trackList.Height = 80;
        content.Children.Insert(3, _trackList);

        _scroll.Content = content;
        _isInitialized = true;
    }

    private void WireEvents()
    {
        _trackList.ItemsSource = _tracks;
        _trackList.SelectionChanged += (_, _) =>
        {
            _selected = _trackList.SelectedItem as TimelineTrackVM;
            Redraw();
        };

        _playBtn.Checked += (_, _) => _playing = true;
        _playBtn.Unchecked += (_, _) => _playing = false;
        _loopBtn.Checked += (_, _) => _loop = true;
        _loopBtn.Unchecked += (_, _) => _loop = false;

        _zoom.ValueChanged += (_, _) => Redraw();

        _durationBox.TextChanged += (_, _) =>
        {
            if (double.TryParse(_durationBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ||
                double.TryParse(_durationBox.Text, NumberStyles.Any, CultureInfo.CurrentCulture, out d))
            {
                _duration = Math.Max(1.0, d);
                Redraw();
            }
        };

        _trackCanvas.MouseLeftButtonDown += (s, e) =>
        {
            var p = e.GetPosition(_trackCanvas);
            if (_selected is null)
            {
                _draggingPlayhead = true;
                SetTimeFromX(p.X);
                _trackCanvas.CaptureMouse();
                return;
            }

            _dragKey = HitKey(p);
            if (_dragKey is not null)
            {
                _draggingKey = true;
                _dragStart = p;
                _trackCanvas.CaptureMouse();
                return;
            }

            _draggingPlayhead = true;
            SetTimeFromX(p.X);
            _trackCanvas.CaptureMouse();
        };

        _trackCanvas.MouseMove += (s, e) =>
        {
            var p = e.GetPosition(_trackCanvas);
            if (_draggingPlayhead)
            {
                SetTimeFromX(p.X);
                return;
            }

            if (_draggingKey && _dragKey is not null && _selected is not null)
            {
                double dt = (p.X - _dragStart.X) / PixelsPerSecond();
                double nt = _dragKey.Time + dt;
                if (nt < 0) nt = 0;
                if (nt > _duration) nt = _duration;
                _dragKey.Time = nt;

                double dy = _dragStart.Y - p.Y;
                double range = Math.Max(1e-3, _selected.Max - _selected.Min);
                double height = Math.Max(1.0, _trackCanvas.ActualHeight);
                float nv = _dragKey.Value + (float)(dy / height * range);
                if (float.IsFinite(_selected.Min) && float.IsFinite(_selected.Max))
                    nv = Math.Clamp(nv, _selected.Min, _selected.Max);
                _dragKey.Value = nv;

                _dragStart = p;
                Redraw();
                return;
            }
        };

        _trackCanvas.MouseLeftButtonUp += (_, _) =>
        {
            if (_trackCanvas.IsMouseCaptured)
                _trackCanvas.ReleaseMouseCapture();
            _draggingPlayhead = false;
            _draggingKey = false;
            if (_dragKey is not null)
            {
                _dragKey = null;
                _pushShow();
            }
        };

        _trackCanvas.MouseRightButtonDown += (s, e) =>
        {
            var p = e.GetPosition(_trackCanvas);
            if (_selected is null) return;
            var k = HitKey(p);
            if (k is not null)
            {
                _selected.Remove(k);
                Redraw();
                _pushShow();
                return;
            }
            _selected.AddAt(TimeFromX(p.X));
            Redraw();
            _pushShow();
        };
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (!_isInitialized) return;

        if (_playing)
        {
            _time += 1.0 / 60.0;
            if (_time > _duration)
            {
                if (_loop)
                {
                    _time = 0.0;
                }
                else
                {
                    _time = _duration;
                    _playing = false;
                    Dispatcher.CurrentDispatcher.Invoke(() => _playBtn.IsChecked = false);
                }
            }
            _setTime(_time);
        }
        else
        {
            _time = _getTime();
            if (_time > _duration) _time = _duration;
        }

        UpdateTimeLabel();
        RedrawPlayhead();
    }

    private double PixelsPerSecond() => _zoom.Value * 0.8;
    private double TimeFromX(double x) => Math.Clamp((x - 20.0) / Math.Max(1.0, PixelsPerSecond()), 0.0, _duration);
    private void SetTimeFromX(double x) => Time = TimeFromX(x);

    private TimelineKeyframeVM? HitKey(Point p)
    {
        if (_selected is null) return null;
        double pxs = PixelsPerSecond();
        foreach (var k in _selected.Keyframes)
        {
            double xk = k.Time * pxs + 20.0;
            double yk = ValueToY(k.Value);
            if (Math.Abs(p.X - xk) < 8 && Math.Abs(p.Y - yk) < 8)
                return k;
        }
        return null;
    }

    private double ValueToY(float v)
    {
        if (_selected is null) return _trackCanvas.ActualHeight > 0 ? _trackCanvas.ActualHeight / 2.0 : 60.0;
        double h = Math.Max(1.0, _trackCanvas.ActualHeight);
        double r = Math.Max(1e-3, _selected.Max - _selected.Min);
        double t = (v - _selected.Min) / r;
        return h * (1.0 - t);
    }

    private void UpdateTimeLabel() => _timeLabel.Text = $"{_time:0.00}s / {_duration:0.00}s";

    private void Redraw()
    {
        _rulerCanvas.Children.Clear();
        _trackCanvas.Children.Clear();

        double pxs = PixelsPerSecond();
        double w = Math.Max(400.0, _duration * pxs + 40.0);
        _rulerCanvas.Width = w;
        _trackCanvas.Width = w;

        // Ruler ticks
        double tick = _duration / 40.0;
        if (tick < 0.25) tick = 0.25;
        if (tick > 2.0) tick = 2.0;
        for (double t = 0; t <= _duration + 1e-6; t += tick)
        {
            double x = t * pxs + 20.0;
            bool major = Math.Abs(t - Math.Round(t)) < 1e-4;
            var ln = new Line
            {
                X1 = x,
                X2 = x,
                Y1 = 0,
                Y2 = major ? 16 : 8,
                Stroke = Brushes.Gray,
                StrokeThickness = 1
            };
            _rulerCanvas.Children.Add(ln);
            if (major)
            {
                var tb = new TextBlock { Text = Math.Round(t).ToString("0"), Foreground = Brushes.Gray, FontSize = 9 };
                Canvas.SetLeft(tb, x + 2);
                Canvas.SetTop(tb, 6);
                _rulerCanvas.Children.Add(tb);
            }
        }

        if (_selected is not null)
        {
            var bg = new Rectangle { Width = w, Height = _trackCanvas.ActualHeight > 0 ? _trackCanvas.ActualHeight : 120, Fill = new SolidColorBrush(Color.FromRgb(24, 24, 24)) };
            _trackCanvas.Children.Add(bg);

            double range = Math.Max(1e-3, _selected.Max - _selected.Min);
            for (double v = _selected.Min; v <= _selected.Max + 1e-6; v += range / 4.0)
            {
                double yv = ValueToY((float)v);
                var gl = new Line { X1 = 20, X2 = w, Y1 = yv, Y2 = yv, Stroke = new SolidColorBrush(Color.FromRgb(40, 40, 40)), StrokeThickness = 1 };
                _trackCanvas.Children.Add(gl);
            }

            var track = _selected.Param.Track;
            if (track is not null && track.Keys.Count >= 2)
            {
                var pl = new Polyline { Stroke = Brushes.Cyan, StrokeThickness = 1.5, Points = new PointCollection() };
                double step = _duration / 400.0;
                if (step < 0.01) step = 0.01;
                for (double tt = 0; tt <= _duration + 1e-6; tt += step)
                {
                    float vv = _selected.Param.Evaluate(tt);
                    pl.Points.Add(new Point(tt * pxs + 20.0, ValueToY(vv)));
                }
                _trackCanvas.Children.Add(pl);
            }

            foreach (var k in _selected.Keyframes)
            {
                double xk = k.Time * pxs + 20.0;
                double yk = ValueToY(k.Value);
                var el = new Ellipse
                {
                    Width = 10,
                    Height = 10,
                    Fill = (k == _dragKey) ? Brushes.Orange : Brushes.Cyan,
                    Stroke = Brushes.White,
                    StrokeThickness = 0.5
                };
                Canvas.SetLeft(el, xk - 5);
                Canvas.SetTop(el, yk - 5);
                _trackCanvas.Children.Add(el);
            }
        }

        RedrawPlayhead();
    }

    private void RedrawPlayhead()
    {
        double xp = _time * PixelsPerSecond() + 20.0;
        var ph = new Line
        {
            X1 = xp,
            X2 = xp,
            Y1 = 0,
            Y2 = _trackCanvas.ActualHeight > 0 ? _trackCanvas.ActualHeight : 120,
            Stroke = Brushes.OrangeRed,
            StrokeThickness = 2,
            IsHitTestVisible = false
        };
        _trackCanvas.Children.Add(ph);
    }
}

using System.Globalization;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SchoolVJ.Core;

namespace SchoolVJ.App;

/// <summary>
/// The operator's projection-mapping controls for the selected output: the warp shape,
/// the corner readout, the calibration grid, and the mask.
/// </summary>
/// <remarks>
/// <para><b>Why these are not in the generic parameter inspector.</b> A corner pin is a
/// four-way relationship between a projector and a surface, and a list of sliders cannot
/// express it. Each corner needs an X and a Y that mean nothing apart, and they are
/// adjusted by dragging on the preview rather than by typing numbers - an operator aiming
/// a projector is looking at the wall, not at a number. The numbers are still shown, because
/// a mapping has to be writable down, but they are a readout and not an input.</para>
///
/// <para><b>Why the warp offers rectangle and quad only.</b> Those are the two shapes whose
/// meaning the renderer implements in full: a rectangle is a straight copy and a quad is a
/// bilinear corner pin. <see cref="GeometryShape.Triangle"/> and
/// <see cref="GeometryShape.Polygon"/> exist in the model and a project file may carry
/// them, but they resolve to the <i>bounding box</i> of their points - the shape itself is
/// never clipped, because clipping is the mask's job and happens in the shader keyed on
/// <see cref="MaskShape"/>. Offering them here would be a control that changes the model
/// and nothing on the wall. A triangle is one click away anyway, as a three-point polygon
/// mask, which is where it actually takes effect.</para>
///
/// <para><b>Why the readout prints resolved corners rather than stored points.</b> They
/// agree for any mapping that passed validation. When they do not, the stored points are
/// what the operator just dragged and the resolved corners are what the wall will show -
/// and the difference is precisely the "I moved it and nothing happened" case. Printing
/// the resolved values, and saying so when they were refused, makes that visible in the one
/// place the operator is already looking.</para>
/// </remarks>
public sealed class MappingPanel
{
    /// <summary>The warp shapes offered, in the order they appear in the combo.</summary>
    private static readonly GeometryShape[] WarpShapes =
    {
        GeometryShape.Rectangle, GeometryShape.Quad,
    };

    /// <summary>The mask shapes offered, in enum order so the combo index is the shape.</summary>
    private static readonly string[] MaskNames = { "None", "Rectangle", "Ellipse", "Polygon" };

    private readonly Func<string, object> _resource;
    private readonly Action _pushShow;

    private readonly StackPanel _host = new();
    private readonly ComboBox _warpBox = new();
    private readonly ComboBox _maskBox = new();
    private readonly ComboBox _pointBox = new();
    private readonly Slider _feather = new();
    private readonly CheckBox _calibration = new();
    private readonly TextBlock _featherLabel = new();
    private readonly TextBlock _readout = new();

    private OutputNode? _output;
    private bool _syncing;

    public MappingPanel(Func<string, object> resource, Action pushShow)
    {
        _resource = resource;
        _pushShow = pushShow;

        Build();

        _root = new Border
        {
            Style = resource("Panel") as Style,
            Padding = new Thickness(8),
            Child = _host,
        };

        Attach(null);
    }

    private readonly Border _root;

    /// <summary>The block to insert into the window.</summary>
    public UIElement View => _root;

    /// <summary>The warp selector, so a test drives the combo the operator drives.</summary>
    public ComboBox WarpSelector => _warpBox;

    /// <summary>The mask shape selector.</summary>
    public ComboBox MaskSelector => _maskBox;

    /// <summary>How many points a polygon mask has. Two for a box-shaped mask.</summary>
    public ComboBox PointSelector => _pointBox;

    /// <summary>Mask edge softness, in normalised output units.</summary>
    public Slider FeatherSlider => _feather;

    public CheckBox CalibrationToggle => _calibration;

    /// <summary>The four corners as text.</summary>
    public TextBlock Readout => _readout;

    /// <summary>The output currently being edited, or null.</summary>
    public OutputNode? Output => _output;

    /// <summary>How many pushes the panel has made. Lets a test prove a control is wired.</summary>
    public int PushCount { get; private set; }

    // ---- construction -----------------------------------------------------------

    private void Build()
    {
        _host.Children.Add(Header("MAPPING  (selected output)", 0));

        _host.Children.Add(Header("WARP", 8));
        _host.Children.Add(Row(
            Labelled("Shape", _warpBox),
            Toggle("Calibration grid", _calibration)));

        _warpBox.ItemsSource = new[] { "Rectangle", "Quad (corner pin)" };
        _warpBox.SelectionChanged += (_, _) => OnWarpChanged();
        _calibration.Click += (_, _) => Push();

        _readout.SetResourceReference(TextBlock.FontFamilyProperty, "FontMono");
        _readout.FontSize = 10;
        _readout.SetResourceReference(TextBlock.ForegroundProperty, "BrushFgDim");
        _readout.Margin = new Thickness(0, 2, 0, 6);
        _host.Children.Add(_readout);

        _host.Children.Add(Button("Reset corners", () =>
        {
            if (_output is not { } o) return;
            ResetCorners(o);
            Reload();
            Push();
        }));

        _host.Children.Add(Header("MASK", 10));
        _host.Children.Add(Row(
            Labelled("Shape", _maskBox),
            Labelled("Points", _pointBox)));

        _maskBox.ItemsSource = MaskNames;
        _maskBox.SelectionChanged += (_, _) => OnMaskChanged();
        _pointBox.ItemsSource = Enumerable
            .Range(0, OutputGeometry.MaxMaskPoints + 1)
            .Select(i => i.ToString(CultureInfo.InvariantCulture)).ToList();
        _pointBox.SelectionChanged += (_, _) => OnMaskChanged();

        _feather.Minimum = 0;
        _feather.Maximum = 0.5;
        _feather.Value = 0.02;
        _feather.Width = 96;
        _feather.TickFrequency = 5;
        _feather.ValueChanged += (_, _) => OnFeatherChanged();

        _featherLabel.Width = 44;
        _featherLabel.VerticalAlignment = VerticalAlignment.Center;
        _featherLabel.FontSize = 11;
        _featherLabel.SetResourceReference(TextBlock.ForegroundProperty, "BrushFg");

        _host.Children.Add(Row(
            Labelled("Feather", _feather),
            _featherLabel));

        _host.Children.Add(Button("Reset mask", () =>
        {
            if (_output is not { } o) return;
            ResetMask(o);
            Reload();
            Push();
        }));

        _host.Children.Add(Hint(
            "Drag the four handles over the preview to set the corners. " +
            "A rectangle, ellipse or polygon mask clips the picture to a shape."));
    }

    /// <summary>
    /// Shows a different output, or none. Every control is re-read from the model rather
    /// than remembered, so a project opened from disk, an output picked in the OUTPUTS list
    /// and a reset all arrive at the same place.
    /// </summary>
    public void Attach(OutputNode? output)
    {
        _output = output;
        Reload();
    }

    /// <summary>
    /// Re-reads every control from the model without writing anything back.
    /// </summary>
    /// <remarks>
    /// Guarded by <c>_syncing</c> because assigning a combo's SelectedIndex raises
    /// SelectionChanged, and without the guard attaching to an output would immediately
    /// overwrite the very fields it just read - which is how a panel ends up showing
    /// rectangle warp for an output that is corner-pinned.
    /// </remarks>
    private void Reload()
    {
        _syncing = true;
        try
        {
            bool any = _output is not null;
            _warpBox.IsEnabled = any;
            _maskBox.IsEnabled = any;
            _pointBox.IsEnabled = any;
            _feather.IsEnabled = any;
            _calibration.IsEnabled = any;

            if (_output is not { } o)
            {
                _warpBox.SelectedIndex = 0;
                _maskBox.SelectedIndex = 0;
                _pointBox.SelectedIndex = 0;
                _feather.Value = 0.02;
                _calibration.IsChecked = false;
                return;
            }

            _warpBox.SelectedIndex = Math.Max(0, Array.IndexOf(WarpShapes, o.Warp));
            _maskBox.SelectedIndex = (int)o.Mask;
            _pointBox.SelectedIndex = Math.Clamp(MaskPointCount(o), 1, OutputGeometry.MaxMaskPoints) - 1;
            _feather.Value = ClampFeather(o.MaskFeather.Base);
            _calibration.IsChecked = o.CalibrationOverlay;
        }
        finally
        {
            _syncing = false;
        }

        UpdateReadout();
    }

    // ---- model helpers ----------------------------------------------------------

    /// <summary>
    /// How many mask points the output has, or 2 when it is a box-shaped mask.
    /// </summary>
    /// <remarks>
    /// A rectangle and an ellipse are defined by two opposite corners, not by a count.
    /// Showing 4 for them would invite an operator to change a number that
    /// <see cref="OutputGeometry.Resolve"/> ignores for those shapes - it expands the two
    /// corners into a four-point box itself.
    /// </remarks>
    public static int MaskPointCount(OutputNode output)
    {
        if (output.Mask is MaskShape.Rectangle or MaskShape.Ellipse) return 2;
        return Math.Clamp(output.MaskPoints.Count, 1, OutputGeometry.MaxMaskPoints);
    }

    /// <summary>Puts the corners back on the frame, keeping the warp shape.</summary>
    public static void ResetCorners(OutputNode output) => CornerPin.Reset(output);

    /// <summary>Re-seeds the mask at the default size for its current shape and count.</summary>
    public static void ResetMask(OutputNode output)
    {
        var shape = output.Mask;
        int n = shape is MaskShape.Rectangle or MaskShape.Ellipse
            ? 2
            : Math.Clamp(output.MaskPoints.Count, 3, OutputGeometry.MaxMaskPoints);
        output.MaskPoints.Clear();
        SeedMask(output, shape, n);
    }

    /// <summary>Numbers a polygon mask's default points onto an ellipse inside the frame.</summary>
    /// <remarks>
    /// The radius is 0.45 and not 0.5, so a freshly seeded mask has a visible dark margin.
    /// A mask that exactly touches the frame edge looks identical to no mask at all, which
    /// is the one result an operator cannot check by looking.
    /// </remarks>
    private static Vec2 OnInscribedEllipse(int i, int n)
    {
        const double radius = 0.45;
        double angle = -Math.PI / 2 + 2 * Math.PI * i / Math.Max(1, n);
        return new Vec2(
            (float)(0.5 + radius * Math.Cos(angle)),
            (float)(0.5 + radius * Math.Sin(angle)));
    }

    /// <summary>Fills in the points a newly chosen warp needs, and only ever grows.</summary>
    /// <remarks>
    /// Never shrinks or overwrites: a click on an already-selected combo item raises
    /// SelectionChanged again, so re-picking "Quad" must not discard three corners the
    /// operator has already placed.
    /// </remarks>
    private static void SeedWarp(OutputNode output)
    {
        if (output.Warp is GeometryShape.Quad) CornerPin.Grow(output);
    }

    /// <summary>Grows or resets the mask points to suit the chosen shape and count.</summary>
    private static void SeedMask(OutputNode output, MaskShape shape, int want)
    {
        if (shape is MaskShape.None)
        {
            output.MaskPoints.Clear();
            return;
        }

        if (shape is MaskShape.Rectangle or MaskShape.Ellipse)
        {
            // Kept as two opposite corners: Resolve expands them into a box in whichever
            // order they were entered, so the direction of the drag cannot change the shape.
            if (output.MaskPoints.Count >= 2) return;
            output.MaskPoints.Clear();
            output.MaskPoints.Add(new Vec2(0.15f, 0.15f));
            output.MaskPoints.Add(new Vec2(0.85f, 0.85f));
            return;
        }

        if (output.MaskPoints.Count == want) return;

        // Existing points keep their place, so raising the count from four to five adds a
        // point instead of redrawing a shape the operator had already placed.
        var existing = output.MaskPoints.ToList();
        output.MaskPoints.Clear();

        int n = Math.Clamp(want, 3, OutputGeometry.MaxMaskPoints);
        for (int i = 0; i < n; i++)
        {
            output.MaskPoints.Add(i < existing.Count ? existing[i] : OnInscribedEllipse(i, n));
        }
    }

    // ---- control handlers -------------------------------------------------------

    private void OnWarpChanged()
    {
        if (_syncing || _output is not { } o) return;

        o.Warp = WarpShapes[Math.Clamp(_warpBox.SelectedIndex, 0, WarpShapes.Length - 1)];
        SeedWarp(o);
        Push();
    }

    private void OnMaskChanged()
    {
        if (_syncing || _output is not { } o) return;

        var shape = (MaskShape)Math.Clamp(_maskBox.SelectedIndex, 0, (int)MaskShape.Polygon);
        int want = shape is MaskShape.Rectangle or MaskShape.Ellipse
            ? 2
            : Math.Clamp(_pointBox.SelectedIndex + 1, 3, OutputGeometry.MaxMaskPoints);

        o.Mask = shape;
        SeedMask(o, shape, want);
        Push();
    }

    private void OnFeatherChanged()
    {
        if (_syncing || _output is not { } o) return;

        o.MaskFeather.Base = ClampFeather(_feather.Value);
        Push();
    }

    private void Push()
    {
        PushCount++;
        UpdateReadout();
        _pushShow();
    }

    /// <summary>
    /// Rewrites the corner readout from the resolved geometry.
    /// </summary>
    /// <remarks>
    /// Two lines of it are diagnostics rather than settings, and both describe something
    /// that cannot be seen from the preview: whether the mapping pass is running at all
    /// (an unwarped, unmasked output takes a straight copy and never runs it, which is
    /// worth knowing when judging cost), and whether the corners were refused (which is the
    /// one failure with no visual symptom at all).
    /// </remarks>
    public void UpdateReadout()
    {
        if (_output is not { } o)
        {
            _readout.Text = "no output selected";
            return;
        }

        var g = OutputGeometry.Resolve(o, o.MaskFeather.Base);

        var lines = new string[MappingPlane.CornerCount + 2];
        Vector2[] corners = { g.P0, g.P1, g.P2, g.P3 };
        for (int i = 0; i < MappingPlane.CornerCount; i++)
        {
            lines[i] = $"{MappingPlane.CornerNames[i]}  {corners[i].X,6:0.000} {corners[i].Y,6:0.000}";
        }

        bool refused = CornerPin.IsRefused(o);
        lines[4] = refused
            ? "corners refused - full frame"
            : $"{g.Warp}  mask {g.Mask} ({g.MaskCount}pt)";
        lines[5] = g.IsPlainCopy ? "straight copy - pass skipped" : "mapping pass active";

        _readout.Text = string.Join('\n', lines);
        _featherLabel.Text = o.MaskFeather.Base.ToString("0.000", CultureInfo.InvariantCulture);
    }

    private static float ClampFeather(double v) => (float)Math.Clamp(v, 0.0, 0.5);

    // ---- builders ---------------------------------------------------------------

    private TextBlock Header(string text, double topMargin) => new()
    {
        Text = text,
        FontSize = 11,
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, topMargin, 0, 4),
    };

    private static TextBlock Hint(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontSize = 10,
        Opacity = 0.65,
        Margin = new Thickness(0, 8, 0, 0),
    };

    private static StackPanel Row(params UIElement[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        foreach (var c in children) panel.Children.Add(c);
        return panel;
    }

    private static StackPanel Labelled(string label, UIElement control)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 10, 0) };
        panel.Children.Add(new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
            FontSize = 11,
        });
        panel.Children.Add(control);
        return panel;
    }

    private static CheckBox Toggle(string label, CheckBox box)
    {
        box.Content = label;
        box.VerticalAlignment = VerticalAlignment.Center;
        box.FontSize = 11;
        box.Margin = new Thickness(0, 0, 8, 0);
        return box;
    }

    private static Button Button(string label, Action onClick)
    {
        var b = new Button { Content = label, MinHeight = 22, Margin = new Thickness(0, 0, 6, 0) };
        b.Click += (_, _) => onClick();
        return b;
    }

    
}
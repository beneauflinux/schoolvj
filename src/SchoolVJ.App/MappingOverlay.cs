using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using SchoolVJ.Core;

namespace SchoolVJ.App;

/// <summary>
/// The corner handles drawn over the operator's preview, and the drag that moves them.
/// </summary>
/// <remarks>
/// <para><b>What it draws, and why it is not a picture of the mapping.</b> The preview image
/// beneath it is already the mapped picture: the engine runs the output pass on the preview
/// before reading it back. So the overlay does not draw a second, approximate version of the
/// warp - it draws handles at the corners the engine is <i>actually</i> using, read back out
/// of <see cref="OutputGeometry.Resolve"/>. The alternative, computing the corners a second
/// time for display, is how an overlay ends up disagreeing with the wall: the moment the two
/// implementations differ - a fallback the overlay does not know about, a mask that runs out
/// of points - the operator is dragging handles that are not the ones being rendered.</para>
///
/// <para><b>Which corners the handles sit on.</b> The resolved corners, not the frame
/// corners. Before anything is warped those are the frame corners anyway, so there is nothing
/// to explain in the common case; once a corner is dragged, its handle moves with it and the
/// operator can see and adjust the quad they built rather than four handles parked at the
/// edges of the window.</para>
///
/// <para><b>Why the drag is a public method and not only a mouse handler.</b>
/// <see cref="BeginDrag"/>, <see cref="DragTo"/> and <see cref="EndDrag"/> are what the mouse
/// handlers call, and they are the only place a pointer position becomes a corner value. A
/// test that synthesises a drag therefore exercises the same code an operator's hand does,
/// rather than a copy of it that can agree with itself while both are wrong.</para>
///
/// <para><b>Why Y is only ever flipped inside <see cref="MappingPlane"/>.</b> There are three
/// coordinate systems in play - screen rows downward, normalised output space upward, and
/// WPF's own arrangement - and a flip applied twice is invisible in a screenshot. Every
/// conversion goes through <see cref="MappingPlane"/>, which owns the flip.</para>
/// </remarks>
public sealed class MappingOverlay : Canvas
{
    /// <summary>How far from a corner, as a fraction of the preview, still counts as a grab.</summary>
    /// <remarks>
    /// Normalised rather than in pixels, so the handles are as easy to hit on a preview
    /// filling 1200 px as on one filling 200. Twelve per cent is about half a corner handle
    /// drawn at a comfortable size with room around it, and small enough that dragging one
    /// corner across the frame does not make the opposite corner grabbable.
    /// </remarks>
    public const double HandleRadius = 0.12;

    /// <summary>The output being mapped. Null disables the overlay and hides every handle.</summary>
    public OutputNode? Output { get; set; }

    /// <summary>Size of the element the overlay sits in, in device-independent units.</summary>
    public double HostWidth { get; set; }

    /// <summary>Height of the element the overlay sits in.</summary>
    public double HostHeight { get; set; }

    /// <summary>Width of the preview image itself, which sets the letterboxed aspect.</summary>
    public double ImageWidth { get; set; } = 16;

    /// <summary>Height of the preview image itself.</summary>
    public double ImageHeight { get; set; } = 9;

    /// <summary>
    /// Whether the four corner handles are grabbable. False for an output with no warp:
    /// showing four handles that do nothing is worse than showing none, and a rectangle
    /// warp has nothing to drag.
    /// </summary>
    public bool ShowHandles { get; set; } = true;

    /// <summary>How many mask points to draw, 0..8. -1 hides the mask outline.</summary>
    public int MaskPointCount { get; set; } = -1;

    /// <summary>Mask points in normalised output space, drawn in order and closed.</summary>
    public IReadOnlyList<Vec2>? MaskPoints { get; set; }

    /// <summary>
    /// Raised whenever a drag changed the output's geometry, so the host can push the show
    /// and refresh its readouts. Not raised by <see cref="Relayout"/>: a window resize moves
    /// handles on screen without moving a corner in the model, and pushing a show for that
    /// would be a lie about what changed.
    /// </summary>
    public event Action? GeometryChanged;

    private readonly Path _outline = new();
    private readonly Path _maskOutline = new();
    private readonly Ellipse[] _handles = new Ellipse[MappingPlane.CornerCount];

    private readonly SolidColorBrush _outlineBrush;
    private readonly SolidColorBrush _handleBrush;
    private readonly SolidColorBrush _handleEdge;
    private readonly SolidColorBrush _maskBrush;

    private int _dragging = -1;
    private Vec2[] _corners = MappingPlane.FrameCorners();
    private MappingPlane _plane = MappingPlane.Degenerate;

    public MappingOverlay()
    {
        // IsHitTestVisible stays true - the overlay has to receive the mouse - but the
        // background is null so the preview beneath still shows through, and only the
        // handles are opaque. Background = null is what makes that true; a Canvas would
        // otherwise be hit-tested across its whole rectangle and swallow every click on
        // the preview underneath.
        _outlineBrush = Frozen(Colors.White, 0.85);
        _handleBrush = Frozen(Colors.Black, 0.55);
        _handleEdge = Frozen(Colors.White, 1.0);
        _maskBrush = Frozen(Colors.Cyan, 0.9);

        _outline.Stroke = _outlineBrush;
        _outline.StrokeThickness = 1.5;
        _outline.Fill = null;
        _outline.IsHitTestVisible = false;
        Children.Add(_outline);

        _maskOutline.Stroke = _maskBrush;
        _maskOutline.StrokeThickness = 1.25;
        _maskOutline.Fill = null;
        _maskOutline.StrokeDashArray = new DoubleCollection { 3, 3 };
        _maskOutline.IsHitTestVisible = false;
        Children.Add(_maskOutline);

        for (int i = 0; i < _handles.Length; i++)
        {
            var e = new Ellipse
            {
                Width = HandleDiameter,
                Height = HandleDiameter,
                Fill = _handleBrush,
                Stroke = _handleEdge,
                StrokeThickness = 1.5,
                Tag = i,
                Cursor = Cursors.Cross,
            };
            e.MouseLeftButtonDown += OnHandleMouseDown;
            _handles[i] = e;
            Children.Add(e);
        }

        IsEnabled = false;
        Visibility = Visibility.Collapsed;
    }

    /// <summary>Corner handle diameter in device-independent units.</summary>
    private const double HandleDiameter = 11;

    /// <summary>The resolved corners the handles currently sit on, in BL, BR, TR, TL order.</summary>
    public IReadOnlyList<Vec2> Corners => _corners;

    /// <summary>The plane the last <see cref="Relayout"/> fitted, exposed so a test can
    /// assert on the layout rather than on the handles that came out of it.</summary>
    public MappingPlane Plane => _plane;

    /// <summary>The index of the corner currently being dragged, or -1.</summary>
    public int Dragging => _dragging;

    /// <summary>The handle for one corner, named so a test can find it in the visual tree.</summary>
    public Ellipse Handle(int corner) =>
        corner >= 0 && corner < _handles.Length
            ? _handles[corner]
            : throw new ArgumentOutOfRangeException(nameof(corner));

    /// <summary>
    /// Recomputes the plane, re-reads the output's geometry and moves the handles.
    /// </summary>
    /// <remarks>
    /// Safe to call when there is nothing to draw. A degenerate plane, a null output or an
    /// output whose corner data failed validation all collapse to the same answer - the
    /// handles sit on the frame and the overlay is hidden - because in every one of those
    /// cases the renderer is showing the full frame, and the overlay claiming otherwise
    /// would be the one thing on screen that does not match the wall.
    /// </remarks>
    public void Relayout()
    {
        _plane = MappingPlane.Fit(HostWidth, HostHeight, ImageWidth, ImageHeight);

        if (Output is not { } output || !_plane.IsUsable)
        {
            Visibility = Visibility.Collapsed;
            return;
        }

        // Read through CornerPin, which resolves through OutputGeometry - the same call
        // the renderer makes. The handles are therefore the corners being drawn, not a
        // second opinion about them.
        _corners = CornerPin.Read(output);

        Visibility = Visibility.Visible;

        var figure = new PathFigure { StartPoint = Point(_plane, _corners[0]), IsClosed = true };
        var poly = new PolyLineSegment();
        for (int i = 1; i < _corners.Length; i++)
        {
            poly.Points.Add(Point(_plane, _corners[i]));
        }
        figure.Segments.Add(poly);
        _outline.Data = new PathGeometry { Figures = new PathFigureCollection { figure } };

        LayoutMask();

        for (int i = 0; i < _handles.Length; i++)
        {
            _handles[i].Visibility = ShowHandles ? Visibility.Visible : Visibility.Collapsed;
            Point p = Point(_plane, _corners[i]);
            Canvas.SetLeft(_handles[i], p.X - HandleDiameter * 0.5);
            Canvas.SetTop(_handles[i], p.Y - HandleDiameter * 0.5);
        }
    }

    private void LayoutMask()
    {
        var pts = MaskPoints;
        if (pts is null || MaskPointCount <= 1 || pts.Count < 2)
        {
            _maskOutline.Data = null;
            return;
        }

        int n = Math.Min(MaskPointCount, Math.Min(pts.Count, OutputGeometry.MaxMaskPoints));
        var figure = new PathFigure { StartPoint = Point(_plane, pts[0]), IsClosed = true };
        var poly = new PolyLineSegment();
        for (int i = 1; i < n; i++) poly.Points.Add(Point(_plane, pts[i]));
        figure.Segments.Add(poly);
        _maskOutline.Data = new PathGeometry { Figures = new PathFigureCollection { figure } };
    }

    private static Point Point(MappingPlane plane, Vec2 normalized)
    {
        Vec2 s = plane.ToScreen(normalized);
        return new Point(s.X, s.Y);
    }

    /// <summary>
    /// Starts a drag of one corner. Positions are within the overlay element, which is
    /// what a mouse event gives relative to the element the handler is on.
    /// </summary>
    public void BeginDrag(int corner, double screenX, double screenY)
    {
        if (Output is null) return;
        if (corner < 0 || corner >= MappingPlane.CornerCount) return;

        _dragging = corner;
        // Corner data can be shorter than four points, or absent, because an operator may
        // have selected Triangle and never dragged. The drag starts from what is on
        // screen - the resolved corners - so the first move is relative to the handle the
        // operator actually grabbed rather than jumping to a point they did not touch.
        WriteCorner(corner, _plane.ToNormalized(screenX, screenY));
        GeometryChanged?.Invoke();
    }

    /// <summary>Moves the corner being dragged. Does nothing when no drag is in progress.</summary>
    public void DragTo(double screenX, double screenY)
    {
        if (_dragging < 0 || Output is null) return;
        WriteCorner(_dragging, _plane.ToNormalized(screenX, screenY));
        GeometryChanged?.Invoke();
    }

    /// <summary>Ends the drag. The pointer capture is dropped by the mouse handler.</summary>
    public void EndDrag()
    {
        _dragging = -1;
    }

    /// <summary>
    /// Writes one corner through <see cref="CornerPin"/>, which owns the grow-to-four and
    /// never-overwrite rules. They live in Core rather than here so that the headless
    /// callers - a project loader, a probe - cannot get them subtly different.
    /// </summary>
    private void WriteCorner(int corner, Vec2 normalized)
    {
        if (Output is { } output) CornerPin.Write(output, corner, normalized);
    }

    private void OnHandleMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Output is null) return;
        if (sender is not Ellipse { Tag: int corner }) return;

        BeginDrag(corner, e.GetPosition(this).X, e.GetPosition(this).Y);
        CaptureMouse();
        e.Handled = true;
    }

    /// <summary>
    /// The whole overlay is draggable, not just the handles. After a handle has been
    /// grabbed and the pointer has left it - which is the normal case within a few pixels,
    /// because the handle is eleven units across - a handler on the handle alone would stop
    /// receiving the move.
    /// </summary>
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging < 0 || e.LeftButton != MouseButtonState.Pressed) return;
        DragTo(e.GetPosition(this).X, e.GetPosition(this).Y);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragging < 0) return;
        EndDrag();
        ReleaseMouseCapture();
        e.Handled = true;
    }

    /// <summary>Which corner a pointer is over, or -1. Used by the mouse path and by tests.</summary>
    public int CornerAt(double screenX, double screenY) =>
        _plane.HitTest(screenX, screenY, _corners, HandleRadius);

    /// <summary>
    /// A frozen brush, so the four handles can share one without the render thread ever
    /// touching a brush. A frozen Freezable is what lets a single instance be given to
    /// several elements on the UI thread, and it is why these are static.
    /// </summary>
    private static SolidColorBrush Frozen(Color color, double opacity)
    {
        var b = new SolidColorBrush(color) { Opacity = opacity };
        b.Freeze();
        return b;
    }
}
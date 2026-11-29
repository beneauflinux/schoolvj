namespace SchoolVJ.Core;

/// <summary>
/// The plane a corner pin is dragged on: a rectangle on the operator's screen, and the
/// conversions between a point in that rectangle and a point in normalised output space.
/// </summary>
/// <remarks>
/// <para><b>Why this is in Core and not in the operator UI.</b> The arithmetic is small but
/// it is the whole of what a mapping panel is, and it is the part that goes wrong quietly.
/// A flip on one axis puts the operator's "top left" handle at the bottom of the screen
/// while the projector, which uses the same normalised coordinates, does something
/// completely different - and both halves look plausible. Keeping the conversions in one
/// testable place with no WPF in scope means the preview overlay, the drag handlers and the
/// tests all agree by construction rather than by three people reading the same comment.</para>
///
/// <para><b>Which way is up.</b> Normalised output space has Y up, origin at the bottom
/// left, matching <see cref="OutputGeometry"/> and the vertex shader. Screen space has Y
/// down: it is rows in a bitmap and lines in a WPF element. Every conversion between the
/// two therefore flips Y exactly once, and that flip lives in
/// <see cref="ToNormalized"/> and <see cref="ToScreen"/> alone. It is not an accident of
/// the implementation that it happens there; it is the only place it is allowed to happen.</para>
///
/// <para><b>Why the plane is the letterboxed rectangle and not the host.</b> The preview
/// image is displayed with <c>Stretch="Uniform"</c>, so it does not fill the element it
/// sits in - it is scaled to fit and centred, leaving black bars. A handle placed using the
/// element's own corners would be offset from the picture by the width of the bars, and
/// the error grows exactly when the operator resizes the window. <see cref="Fit"/> computes
/// the rectangle the image actually occupies, so the two can never disagree.</para>
///
/// <para>A plane with no area is <see cref="Degenerate"/> rather than a source of NaN. It
/// happens before the first layout, and on a collapsed panel, and dividing by its width
/// would put NaN into <c>WarpPoints</c> - from which <see cref="OutputGeometry"/> would
/// then have to defend itself forever, in a shader, on every pixel.</para>
/// </remarks>
public readonly struct MappingPlane
{
    /// <summary>How many corners a corner pin has.</summary>
    public const int CornerCount = 4;

    /// <summary>
    /// Corner names in the canonical order used everywhere: bottom left, bottom right,
    /// top right, top left. It is the order <see cref="OutputGeometry"/> matches points
    /// to and the order a bilinear map is defined by, and the panel shows it so an
    /// operator reading a corner readout knows which handle the numbers belong to.
    /// </summary>
    public static readonly string[] CornerNames = { "BL", "BR", "TR", "TL" };

    /// <summary>Left edge of the image within its host element.</summary>
    public double X { get; init; }

    /// <summary>Top edge of the image within its host element. Y grows downward here.</summary>
    public double Y { get; init; }

    public double Width { get; init; }
    public double Height { get; init; }

    /// <summary>True when the plane has area and conversions through it mean something.</summary>
    public bool IsUsable => Width > 0 && Height > 0;

    public double Right => X + Width;
    public double Bottom => Y + Height;

    /// <summary>A plane with no area. Converts to the origin instead of to NaN.</summary>
    public static MappingPlane Degenerate => new();

    /// <summary>A plane covering a rectangle given by its left, top, width and height.</summary>
    public static MappingPlane FromRect(double x, double y, double width, double height) =>
        new() { X = x, Y = y, Width = width, Height = height };

    /// <summary>
    /// The largest rectangle of the image's own aspect that fits the host, centred - which
    /// is what <c>Stretch="Uniform"</c> draws.
    /// </summary>
    /// <remarks>
    /// Both sizes are validated rather than assumed. The preview bitmap is absent before
    /// the first frame arrives and an output can be configured with a zero height, and in
    /// either case the honest answer is "no plane" instead of a rectangle computed by
    /// dividing by nothing.
    /// </remarks>
    public static MappingPlane Fit(double hostWidth, double hostHeight, double imageWidth, double imageHeight)
    {
        if (hostWidth <= 0 || hostHeight <= 0 || imageWidth <= 0 || imageHeight <= 0)
        {
            return Degenerate;
        }

        double scale = Math.Min(hostWidth / imageWidth, hostHeight / imageHeight);
        double w = imageWidth * scale;
        double h = imageHeight * scale;
        return new MappingPlane
        {
            X = (hostWidth - w) * 0.5,
            Y = (hostHeight - h) * 0.5,
            Width = w,
            Height = h,
        };
    }

    /// <summary>
    /// A screen position as a point in normalised output space, clamped to 0..1 on both
    /// axes. Y is flipped here and nowhere else.
    /// </summary>
    /// <remarks>
    /// <para>Clamping is the reason a handle cannot be lost. Without it a drag that leaves
    /// the preview - which is easy, because the operator's hand goes past the edge of the
    /// window - would write a corner at, say, -0.4, and <see cref="OutputGeometry"/> would
    /// dutifully pin the picture partly off the projector with no way back except Reset.
    /// A corner is allowed to sit exactly on the edge; it is not allowed to leave.</para>
    /// </remarks>
    public Vec2 ToNormalized(double screenX, double screenY)
    {
        if (!IsUsable) return Vec2.Zero;

        double u = (screenX - X) / Width;
        double v = 1.0 - (screenY - Y) / Height;
        return new Vec2(Clamp01(u), Clamp01(v));
    }

    /// <summary>A point in normalised output space as a screen position. Y is flipped here.</summary>
    public Vec2 ToScreen(Vec2 normalized)
    {
        if (!IsUsable) return Vec2.Zero;
        return new Vec2((float)(X + normalized.X * Width), (float)(Y + (1.0 - normalized.Y) * Height));
    }

    /// <summary>
    /// The four frame corners in normalised output space, in <see cref="CornerNames"/>
    /// order. This is the quad an output with no warp configured resolves to, and where
    /// the handles sit before anything has been dragged.
    /// </summary>
    public static Vec2[] FrameCorners() => new[]
    {
        new Vec2(0f, 0f), new Vec2(1f, 0f), new Vec2(1f, 1f), new Vec2(0f, 1f),
    };

    /// <summary>
    /// Which corner a screen position belongs to, or -1 when it belongs to none.
    /// </summary>
    /// <param name="screenX">Pointer position within the host element.</param>
    /// <param name="screenY">Pointer position within the host element.</param>
    /// <param name="corners">Corners in normalised output space, one per handle.</param>
    /// <param name="radius">How far from a corner still counts as that corner.</param>
    /// <remarks>
    /// Nearest-wins rather than first-hit, and the nearest is found exhaustively. There are
    /// four candidates, so the cost is irrelevant, and doing it this way means two handles
    /// that are close together - which happens the moment an operator drags one corner most
    /// of the way across the frame - are still resolved to the one under the pointer instead
    /// of whichever the list happened to be scanned in. Ties go to the lower index, which
    /// keeps the choice deterministic frame to frame.
    /// </remarks>
    public int HitTest(double screenX, double screenY, Vec2[] corners, double radius)
    {
        ArgumentNullException.ThrowIfNull(corners);
        if (!IsUsable || corners.Length == 0) return -1;

        // Clamped before measuring: a pointer that has left the preview still resolves to
        // the nearest edge corner rather than to nothing at all, which is what lets a drag
        // continue outside the image without the handle being dropped.
        double px = Math.Clamp((screenX - X) / Width, 0.0, 1.0);
        double py = Math.Clamp(1.0 - (screenY - Y) / Height, 0.0, 1.0);

        int best = -1;
        double bestDistance = radius * radius;
        for (int i = 0; i < corners.Length && i < CornerCount; i++)
        {
            // Compared in normalised space rather than screen space, so the hit radius is
            // the same fraction of the picture regardless of how big the preview is drawn.
            // A radius measured in pixels would make the handles unreachable on a large
            // preview and impossible to miss on a small one.
            float dx = corners[i].X - (float)px;
            float dy = corners[i].Y - (float)py;
            double d = dx * dx + dy * dy;
            if (d < bestDistance)
            {
                bestDistance = d;
                best = i;
            }
        }
        return best;
    }

    private static float Clamp01(double v) => v <= 0 ? 0f : v >= 1 ? 1f : (float)v;

    public override string ToString() =>
        IsUsable ? $"plane {Width:0.#}x{Height:0.#} at ({X:0.#},{Y:0.#})" : "plane degenerate";
}
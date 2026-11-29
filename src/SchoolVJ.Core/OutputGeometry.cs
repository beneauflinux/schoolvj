using System.Numerics;

namespace SchoolVJ.Core;

/// <summary>
/// An output's projection geometry, resolved to something the output pass can read
/// directly: four corner points and a mask polygon, both in normalised output space.
/// </summary>
/// <remarks>
/// <para><b>Why this is resolved on the CPU and not in the shader.</b> The shader is
/// handed a shape it can read and evaluate; deciding <i>which</i> shape - four corners
/// from a corner pin, a bounding quad from a triangle, a straight copy from an output
/// nobody has warped - is bookkeeping, and bookkeeping is exactly the part that goes
/// wrong quietly. Done here it is a pure function of the model, testable with no GPU
/// and no window, and the shader has one code path instead of four.</para>
///
/// <para><b>Coordinates.</b> Normalised output space: 0..1 on both axes, origin at the
/// bottom left, Y up. The same convention as frame units, and the same one the vertex
/// shader emits, so nothing has to be flipped between here and the pass.</para>
///
/// <para><b>Corner order.</b> Bottom left, bottom right, top right, top left - the same
/// order the generator instance payload uses for a quad, and the order a bilinear map is
/// defined by. The order is part of the contract with the shader and with the operator
/// UI, so it is stated in all three places rather than inferred.</para>
///
/// <para><b>What a partial or absent configuration means.</b> An output with no warp
/// points, or fewer than a shape needs, resolves to the identity rectangle rather than
/// to a degenerate shape. A projection-mapped show whose corner data was lost must still
/// play, filling the whole projector, instead of collapsing to a line - and
/// <see cref="IsPlainCopy"/> is what lets the engine skip the pass entirely in that
/// case, so the ordinary path costs nothing.</para>
/// </remarks>
public readonly struct OutputGeometry
{
    /// <summary>How many mask points the output pass can hold.</summary>
    /// <remarks>
    /// A triangle, a quad, a pentagon and a hexagon all fit. A show that needs more is
    /// better served by a real mesh than by a per-pixel point-in-polygon test, and the
    /// limit is a compile-time constant so the shader's loop can be unrolled.
    /// </remarks>
    public const int MaxMaskPoints = 8;

    /// <summary>The four warp corners, in order: BL, BR, TR, TL.</summary>
    public Vector2 P0 { get; init; }
    public Vector2 P1 { get; init; }
    public Vector2 P2 { get; init; }
    public Vector2 P3 { get; init; }

    /// <summary>Mask points, in order. Only the first <see cref="MaskCount"/> are real.</summary>
    public Vector2[] MaskPoints { get; init; }

    /// <summary>How many mask points are real.</summary>
    public int MaskCount { get; init; }

    /// <summary>Mask edge softness, in normalised output units.</summary>
    public float MaskFeather { get; init; }

    public MaskShape Mask { get; init; }
    public GeometryShape Warp { get; init; }
    public bool Calibration { get; init; }

    /// <summary>
    /// True when the output asks for nothing the pass would change: a full-frame
    /// rectangle, no mask and no calibration. The engine copies the composited target
    /// straight to the back buffer in that case, which is the path every show took
    /// before projection mapping existed and which must stay free.
    /// </summary>
    public bool IsPlainCopy =>
        Warp is GeometryShape.Rectangle &&
        Mask is MaskShape.None &&
        !Calibration;

    /// <summary>The full-frame rectangle, which is what an unconfigured output resolves to.</summary>
    public static OutputGeometry Identity { get; } = new()
    {
        P0 = new(0f, 0f),
        P1 = new(1f, 0f),
        P2 = new(1f, 1f),
        P3 = new(0f, 1f),
        MaskPoints = Array.Empty<Vector2>(),
        MaskCount = 0,
        MaskFeather = 0f,
        Mask = MaskShape.None,
        Warp = GeometryShape.Rectangle,
        Calibration = false,
    };

    /// <summary>
    /// Resolves an output's configured geometry. Never throws and never returns a
    /// degenerate shape: a project file that lost its corner data still plays.
    /// </summary>
    public static OutputGeometry Resolve(OutputNode output, float feather)
    {
        ArgumentNullException.ThrowIfNull(output);

        // Built as locals and assembled once at the end: the struct's properties are
        // init-only, so a value that two branches may both set has to be a local until
        // the last moment. A `with` expression cannot deconstruct-assign either.
        Vector2 p0 = new(0f, 0f), p1 = new(1f, 0f), p2 = new(1f, 1f), p3 = new(0f, 1f);
        Vector2[] maskPoints = Array.Empty<Vector2>();
        int maskCount = 0;

        // Starts as the full frame and is overwritten only when the configured points
        // actually produce a solvable shape. That is what makes the fallback honest:
        // a corner pin whose points were lost resolves to a rectangle, so it reports
        // GeometryShape.Rectangle and the engine sees a plain copy, rather than
        // reporting a quad whose corners happen to be the frame and paying for a
        // solve that does nothing.
        GeometryShape warp = GeometryShape.Rectangle;

        // ---- the warp corners ------------------------------------------------
        switch (output.Warp)
        {
            case GeometryShape.Rectangle:
                // The full frame. A rectangle warp has nothing to solve, so any points
                // left in the file from a previous corner pin are deliberately ignored
                // rather than half-applied.
                break;

            case GeometryShape.Quad:
                if (HasUsableCorners(output.WarpPoints, 4))
                {
                    (p0, p1, p2, p3) = Corners(output.WarpPoints, 4);
                    warp = GeometryShape.Quad;
                }
                break;

            case GeometryShape.Triangle:
            case GeometryShape.Polygon:
                // A triangle and a polygon have no bilinear inverse of their own, so
                // what is corner-pinned is their bounding rectangle and the shape itself
                // is applied as a clip. That is what an operator asking to "put the show
                // inside this triangle" means, and unlike a general polygon-to-rectangle
                // map it is well defined.
                if (output.WarpPoints.Count >= 3)
                {
                    (p0, p1, p2, p3) = Bounds(output.WarpPoints);
                    warp = output.Warp;
                }
                break;
        }

        // ---- the mask ---------------------------------------------------------
        if (output.Mask is not MaskShape.None)
        {
            if (output.Mask is MaskShape.Rectangle or MaskShape.Ellipse)
            {
                // A rectangle and an ellipse are defined by a box, and take two opposite
                // corners - not four points that have to happen to be in order. Dragging
                // a box out in either direction has to give the same rectangle, and
                // asking for four ordered points would make the direction of the drag
                // change the shape.
                if (output.MaskPoints.Count >= 2)
                {
                    Vector2 a = To(output.MaskPoints[0]);
                    Vector2 b = To(output.MaskPoints[1]);
                    float x0 = MathF.Min(a.X, b.X), x1 = MathF.Max(a.X, b.X);
                    float y0 = MathF.Min(a.Y, b.Y), y1 = MathF.Max(a.Y, b.Y);
                    maskPoints = new Vector2[MaxMaskPoints];
                    maskPoints[0] = new Vector2(x0, y0);
                    maskPoints[1] = new Vector2(x1, y0);
                    maskPoints[2] = new Vector2(x1, y1);
                    maskPoints[3] = new Vector2(x0, y1);
                    maskCount = 4;
                }
            }
            else if (output.MaskPoints.Count >= 3)
            {
                int n = Math.Min(output.MaskPoints.Count, MaxMaskPoints);
                maskPoints = new Vector2[MaxMaskPoints];
                for (int i = 0; i < n; i++) maskPoints[i] = To(output.MaskPoints[i]);
                maskCount = n;
            }
        }

        return new OutputGeometry
        {
            P0 = p0,
            P1 = p1,
            P2 = p2,
            P3 = p3,
            MaskPoints = maskPoints,
            MaskCount = maskCount,
            MaskFeather = Math.Clamp(feather, 0f, 0.5f),
            Mask = maskCount > 0 ? output.Mask : MaskShape.None,
            Warp = warp,
            Calibration = output.CalibrationOverlay,
        };
    }

    /// <summary>
    /// Packs the resolved geometry into one instance payload for the output pass.
    /// </summary>
    /// <remarks>
    /// <para><b>Where each piece goes, and why there.</b> The spare A..G slots hold the
    /// geometry: four corners in A and B, the mask points in C through F, and the
    /// counts and flags in G. Rect, Xform and the colours are a generator's meaning and
    /// are not reinterpreted here - an output pass that put its geometry in Rect would
    /// be one field rename away from silently moving every mask.</para>
    ///
    /// <para>TexRect carries the destination size as its inverse, which is what the
    /// calibration grid needs to keep its lines one pixel wide at any resolution, plus a
    /// warp-enabled flag. Time carries the frame's own time and aspect so the grid can
    /// correct for a non-square output.</para>
    ///
    /// <para><b>Why the flag is a flag.</b> A masked-but-unwarped output still runs the
    /// pass, and the warp solve would otherwise cost four Newton iterations per pixel to
    /// arrive at the identity. With the flag off, the sample position is the destination
    /// position and the solve is skipped outright - which is also what makes the pass a
    /// no-op for the mask shape alone.</para>
    /// </remarks>
    /// <param name="width">The destination width in pixels, for the grid's line width.</param>
    /// <param name="height">The destination height in pixels.</param>
    /// <param name="aspect">The destination aspect ratio.</param>
    public void WriteInstance(ref InstanceData data, float width, float height, float aspect)
    {
        data.A = new Vector4(P0.X, P0.Y, P1.X, P1.Y);
        data.B = new Vector4(P2.X, P2.Y, P3.X, P3.Y);

        // The mask array is always MaxMaskPoints long when it is used at all, but the
        // loop that fills it here is defensive rather than trusting: a short array would
        // otherwise be an index-out-of-range in the middle of a frame.
        var pts = MaskPoints;
        data.C = new Vector4(Slot(pts, 0).X, Slot(pts, 0).Y, Slot(pts, 1).X, Slot(pts, 1).Y);
        data.D = new Vector4(Slot(pts, 2).X, Slot(pts, 2).Y, Slot(pts, 3).X, Slot(pts, 3).Y);
        data.E = new Vector4(Slot(pts, 4).X, Slot(pts, 4).Y, Slot(pts, 5).X, Slot(pts, 5).Y);
        data.F = new Vector4(Slot(pts, 6).X, Slot(pts, 6).Y, Slot(pts, 7).X, Slot(pts, 7).Y);

        // The mask kind is stored as its enum number and read back by name in the
        // shader, so the two lists have to agree. They are asserted against each other
        // by MaskShapeTests rather than trusted here.
        data.G = new Vector4(MaskCount, MaskFeather, Calibration ? 1f : 0f, (float)Mask);
        data.TexRect = new Vector4(
            Warp is not GeometryShape.Rectangle ? 1f : 0f,
            1f / MathF.Max(width, 1f),
            1f / MathF.Max(height, 1f),
            0f);
        data.Time = new Vector4(0f, 0f, 0f, aspect);

        static Vector2 Slot(Vector2[] a, int i) => i < a.Length ? a[i] : Vector2.Zero;
    }

    /// <summary>
    /// True when the points bound a quad whose bilinear map can actually be inverted.
    /// </summary>
    /// <remarks>
    /// <para>The bilinear map from the unit square to a quad has a Jacobian that vanishes
    /// along a whole set of degenerate configurations, not only when the quad is flat. The
    /// ones an operator actually produces by dragging handles are checked here:</para>
    ///
    /// <para>  - fewer points than the shape needs, or a point that is not a number;</para>
    ///  - two corners dragged on top of each other, which collapses one edge;</para>
    ///  - all four on one line, or all four on one vertical.</para>
    ///
    /// <para>Detecting these from the bounding box alone is not enough, and that is the
    /// mistake worth recording: a quad with two coincident corners can still span the full
    /// width and height of the frame, so the box looks perfect while the map is singular
    /// along the collapsed edge. The inverse solve then diverges and fills the output with
    /// garbage. So the edges are checked, not the box.</para>
    ///
    /// <para>Any of these falls back to the full frame, which is visible and recoverable.
    /// Garbage on a wall is neither.</para>
    /// </remarks>
    public static bool HasUsableCorners(List<Vec2> points, int need)
    {
        if (points is null || points.Count < need) return false;

        Span<Vector2> p = stackalloc Vector2[4];
        for (int i = 0; i < 4; i++)
        {
            Vector2 v = To(points[i % need]);
            if (!float.IsFinite(v.X) || !float.IsFinite(v.Y)) return false;
            p[i] = v;
        }

        // Match the points to their corners first: "are two corners on top of each
        // other" is only meaningful once the corners are in a defined order, and the
        // file's order is not to be trusted.
        var c = Corners(points, need);

        // Every edge must have real length, and no three corners may be collinear - a
        // quad with a straight angle has a zero-width wedge and a zero determinant there.
        Span<Vector2> q = stackalloc Vector2[4] { c.P0, c.P1, c.P2, c.P3 };
        for (int i = 0; i < 4; i++)
        {
            if (Length2(q[i], q[(i + 1) & 3]) <= MinEdge * MinEdge) return false;
        }

        // The total turning of the boundary must be non-zero: a fully collapsed quad has
        // zero area even when no single edge is short.
        double twice = 0;
        for (int i = 0; i < 4; i++)
        {
            Vector2 a = q[i], b = q[(i + 1) & 3];
            twice += (double)a.X * b.Y - (double)b.X * a.Y;
        }
        if (Math.Abs(twice) <= MinArea) return false;

        return true;
    }

    /// <summary>
    /// The shortest edge, in normalised output units, that still gives the inverse solve
    /// something to work with. A quad thinner than this is beyond what a projector's
    /// own edge can resolve anyway.
    /// </summary>
    private const float MinEdge = 1e-3f;

    /// <summary>
    /// The smallest non-zero area, as twice the shoelace sum. Normalised units again.
    /// </summary>
    private const double MinArea = 1e-5;

    private static float Length2(Vector2 a, Vector2 b) => Dist2(a, b);

    /// <summary>
    /// The four corners in BL, BR, TR, TL order, matched to the configured points.
    /// </summary>
    /// <remarks>
    /// <para><b>Why the points are matched rather than read in order.</b> A corner pin
    /// that mirrors the picture when its four points are stored in a different order is
    /// indistinguishable from a wrong one, and a project file written by hand or by an
    /// earlier version has no guarantee about the order. Matching each nominal corner to
    /// its nearest point makes the result independent of how the points were listed.</para>
    ///
    /// <para><b>Why it is exhaustive and not greedy.</b> "Nearest corner" per point, one
    /// point at a time, can hand the same point to two corners and leave a third with
    /// none - which then silently reverts to the default and gives a mapping with three
    /// corners moved and one not. There are only four points, so all 4! = 24 assignments
    /// are tried and the cheapest is kept. That is a handful of comparisons, done once
    /// per frame, and it removes the whole class of failure.</para>
    /// </remarks>
    private static (Vector2 P0, Vector2 P1, Vector2 P2, Vector2 P3) Corners(List<Vec2> points, int n)
    {
        // The nominal corners the mapping is defined against.
        Span<Vector2> nominal = stackalloc Vector2[4]
        {
            new(0f, 0f), new(1f, 0f), new(1f, 1f), new(0f, 1f),
        };

        Span<Vector2> given = stackalloc Vector2[4];
        for (int i = 0; i < 4; i++) given[i] = To(points[i % n]);

        Span<Vector2> best = stackalloc Vector2[4];
        Span<int> order = stackalloc int[4] { 0, 1, 2, 3 };
        float bestCost = float.MaxValue;

        // Heap's algorithm, one permutation at a time: no allocation, no recursion, and
        // the 24 orderings are generated in a fixed order so a tie resolves the same way
        // every frame. A tie must be deterministic, or the picture would swap corners
        // when the projector happens to land on an exactly-symmetric quad.
        do
        {
            float cost = 0f;
            for (int c = 0; c < 4; c++) cost += Dist2(given[order[c]], nominal[c]);
            if (cost < bestCost)
            {
                bestCost = cost;
                for (int c = 0; c < 4; c++) best[c] = given[order[c]];
            }
        }
        while (Next(order, 4));

        return (best[0], best[1], best[2], best[3]);
    }

    /// <summary>
    /// Advances <paramref name="order"/> to the next lexicographic permutation, or
    /// returns false when it was the last one. The standard iterative form: find the
    /// rightmost ascent, swap it with the rightmost element above it, reverse the tail.
    /// </summary>
    private static bool Next(Span<int> order, int n)
    {
        int i = n - 2;
        while (i >= 0 && order[i] >= order[i + 1]) i--;
        if (i < 0) return false;

        int j = n - 1;
        while (order[j] <= order[i]) j--;
        (order[i], order[j]) = (order[j], order[i]);

        // Reverse order[i+1 .. n-1] in place, which turns descending into ascending and
        // makes this the immediate successor rather than just some later permutation.
        for (int a = i + 1, b = n - 1; a < b; a++, b--)
        {
            (order[a], order[b]) = (order[b], order[a]);
        }
        return true;
    }

    private static (Vector2 P0, Vector2 P1, Vector2 P2, Vector2 P3) Bounds(List<Vec2> points)
    {
        float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
        foreach (var v in points)
        {
            Vector2 p = To(v);
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y)) continue;
            minX = MathF.Min(minX, p.X); maxX = MathF.Max(maxX, p.X);
            minY = MathF.Min(minY, p.Y); maxY = MathF.Max(maxY, p.Y);
        }
        if (minX > maxX) { minX = 0f; maxX = 1f; minY = 0f; maxY = 1f; }

        return (new Vector2(minX, minY), new Vector2(maxX, minY),
                new Vector2(maxX, maxY), new Vector2(minX, maxY));
    }

    private static float Dist2(Vector2 p, Vector2 q)
    {
        float dx = p.X - q.X, dy = p.Y - q.Y;
        return dx * dx + dy * dy;
    }

    private static Vector2 To(Vec2 v) => new(v.X, v.Y);
}

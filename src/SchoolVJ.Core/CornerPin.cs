namespace SchoolVJ.Core;

/// <summary>
/// Reading and writing an output's corner pin.
/// </summary>
/// <remarks>
/// <para><b>Why this is not just a property assignment.</b> A corner drag has two rules
/// that are easy to get wrong and impossible to see: a corner pin needs four points even if
/// the file only has two, and it must never shrink or overwrite points that are already
/// there. Both were implemented in the operator's drag handler, which left two other
/// callers with no way to do the same thing correctly - a headless tool that wanted to set
/// a corner had to re-derive the rules, and a project loaded from disk with three points
/// needed a fourth from somewhere.</para>
///
/// <para><b>Why reads go through <see cref="OutputGeometry.Resolve"/> and not through
/// <c>WarpPoints</c> directly.</b> The stored points are in whatever order the file had
/// them and may be fewer than four, or unusable, or absent. The resolved corners are what
/// the renderer uses. Anything on screen that claims to show where a corner is has to show
/// the resolved value, or it will show the operator four handles that are not the ones
/// being drawn.</para>
/// </remarks>
public static class CornerPin
{
    /// <summary>How many corners a corner pin has.</summary>
    public const int Count = MappingPlane.CornerCount;

    /// <summary>
    /// The corners an output is actually mapped to, in BL, BR, TR, TL order.
    /// </summary>
    /// <remarks>
    /// For an output with no warp this is the full frame, which is what the renderer shows
    /// and therefore what a handle on screen has to be sitting on.
    /// </remarks>
    public static Vec2[] Read(OutputNode output)
    {
        ArgumentNullException.ThrowIfNull(output);

        var g = OutputGeometry.Resolve(output, output.MaskFeather.Base);
        return
        [
            new Vec2(g.P0.X, g.P0.Y),
            new Vec2(g.P1.X, g.P1.Y),
            new Vec2(g.P2.X, g.P2.Y),
            new Vec2(g.P3.X, g.P3.Y),
        ];
    }

    /// <summary>
    /// Moves one corner to a normalised position, growing the point list to four first if
    /// it is short. Existing points are never overwritten or removed.
    /// </summary>
    /// <remarks>
    /// <para>The growth matters more than it looks. An operator selects a warp shape and
    /// drags a handle before the list has four points, and without the growth there is
    /// nowhere to put the value - the drag would either be dropped or would write to an
    /// index that does not exist. The new points start at the frame corners, which is the
    /// quad an unwarpped output resolves to, so the first drag is relative to where the
    /// handles already appear instead of jumping.</para>
    ///
    /// <para>An index outside 0..3 is ignored rather than throwing. The drag handler is fed
    /// a pointer position and a hit test, and a caller that got the index wrong should end
    /// up with an unchanged mapping - visible and recoverable - not an exception thrown
    /// from a mouse handler on the UI thread.</para>
    /// </remarks>
    public static void Write(OutputNode output, int corner, Vec2 normalized)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (corner < 0 || corner >= Count) return;

        Grow(output);

        // Stored in corner order rather than in file order. OutputGeometry matches the
        // stored points to the nominal corners exhaustively on every resolve, so writing
        // them in order costs nothing and means the file reads the way the panel does.
        output.WarpPoints[corner] = normalized;
    }

    /// <summary>Ensures the point list has four entries, filled from the frame.</summary>
    public static void Grow(OutputNode output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (output.WarpPoints.Count >= Count) return;

        var frame = MappingPlane.FrameCorners();
        while (output.WarpPoints.Count < Count)
        {
            output.WarpPoints.Add(frame[output.WarpPoints.Count]);
        }
    }

    /// <summary>
    /// Puts every corner back on the frame, keeping the warp shape the output asked for.
    /// </summary>
    /// <remarks>
    /// The shape is kept deliberately. Resetting a corner-pinned output to a rectangle
    /// would also switch off the mapping pass, which is a bigger change than the operator
    /// asked for and is the kind of thing that has to be undone with the calibration they
    /// just spent ten minutes setting up.
    /// </remarks>
    public static void Reset(OutputNode output)
    {
        ArgumentNullException.ThrowIfNull(output);

        output.WarpPoints.Clear();
        if (output.Warp is GeometryShape.Quad) Grow(output);
    }

    /// <summary>
    /// True when the configured corners were refused and the renderer will draw the full
    /// frame instead.
    /// </summary>
    /// <remarks>
    /// Worth having as a question rather than a lookup, because it is the one failure in
    /// this area with no visual symptom: the operator drags a corner, the number in the
    /// readout changes, and the wall does not move. The answer is what a panel can print to
    /// explain it.
    /// </remarks>
    public static bool IsRefused(OutputNode output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (output.Warp is GeometryShape.Rectangle) return false;
        return OutputGeometry.Resolve(output, output.MaskFeather.Base).Warp is GeometryShape.Rectangle;
    }
}
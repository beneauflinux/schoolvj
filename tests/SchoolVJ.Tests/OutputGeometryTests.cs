using System.Numerics;
using SchoolVJ.Core;

namespace SchoolVJ.Tests;

/// <summary>
/// How an output's configured geometry becomes four corners and a mask polygon.
/// </summary>
/// <remarks>
/// <para><b>Why this is tested exhaustively and on the CPU.</b> Projection mapping is
/// the one place in the renderer where a mistake is invisible in a still and obvious on
/// a wall: a corner swapped puts the picture upside down on a wall and no log line
/// anywhere mentions corners. The resolution is pure arithmetic on the model, so it is
/// checked here with no GPU, no window and no tolerance games.</para>
///
/// <para><b>Why the fallback cases are tested at all.</b> Every interesting failure of a
/// projection-mapped show is a show whose corner data is incomplete - a hand-edited
/// file, an older version, a mesh that never got filled in. The contract is that it
/// still plays, filling the frame, rather than collapsing to a line or tearing.</para>
///
/// <para><b>Why point order is not trusted.</b> The four corner points are matched to
/// their nominal corners exhaustively rather than read in list order, so a project file
/// whose points happen to be stored in another order produces the same mapping. The
/// tests below pin that as a property, because getting it wrong mirrors the picture -
/// which an operator sees as "the projector is broken" rather than "the file was
/// unusual".</para>
/// </remarks>
public sealed class OutputGeometryTests
{
    /// <summary>An output with nothing configured, which is what every show starts as.</summary>
    private static OutputNode Bare() => new() { IsPreview = false };

    // ------------------------------------------------------------- the default ---

    [Fact]
    public void An_unconfigured_output_fills_the_frame_and_costs_nothing()
    {
        var g = OutputGeometry.Resolve(Bare(), 0.02f);

        Assert.True(g.IsPlainCopy, "an untouched output must take the plain-copy path");
        Assert.Equal(new Vector2(0f, 0f), g.P0);
        Assert.Equal(new Vector2(1f, 0f), g.P1);
        Assert.Equal(new Vector2(1f, 1f), g.P2);
        Assert.Equal(new Vector2(0f, 1f), g.P3);
        Assert.Equal(MaskShape.None, g.Mask);
        Assert.Equal(0, g.MaskCount);
    }

    [Fact]
    public void The_identity_resolution_matches_a_resolution_that_resolves_nothing()
    {
        var bare = OutputGeometry.Resolve(Bare(), 0f);
        var identity = OutputGeometry.Identity;

        Assert.Equal(identity.P0, bare.P0);
        Assert.Equal(identity.P1, bare.P1);
        Assert.Equal(identity.P2, bare.P2);
        Assert.Equal(identity.P3, bare.P3);
        Assert.True(bare.IsPlainCopy);
        Assert.True(identity.IsPlainCopy);
    }

    [Fact]
    public void Stale_corner_points_are_ignored_by_a_rectangle_warp()
    {
        // Switching back to a full-frame warp must actually switch back. Half-applying
        // leftover points from a previous corner pin is the bug this pins: the operator
        // turns the mapping off and the picture stays skewed with nothing on screen to
        // explain why.
        var o = Bare();
        o.Warp = GeometryShape.Rectangle;
        o.WarpPoints.AddRange(Quad(0.1f, 0.2f, 0.9f, 0.8f));

        var g = OutputGeometry.Resolve(o, 0f);

        Assert.True(g.IsPlainCopy);
        Assert.Equal(new Vector2(0f, 0f), g.P0);
        Assert.Equal(new Vector2(1f, 1f), g.P2);
    }

    // ------------------------------------------------------------ the corner pin ---

    [Fact]
    public void Four_points_in_order_resolve_to_those_corners()
    {
        var o = Bare();
        o.Warp = GeometryShape.Quad;
        // A keystone: narrower at the bottom, shifted right.
        o.WarpPoints.AddRange(Quad(0.2f, 0.1f, 0.6f, 0.1f, 0.9f, 0.9f, 0.0f, 0.9f));

        var g = OutputGeometry.Resolve(o, 0f);

        Assert.Equal(GeometryShape.Quad, g.Warp);
        Assert.Equal(0.2f, g.P0.X, 4); Assert.Equal(0.1f, g.P0.Y, 4);
        Assert.Equal(0.6f, g.P1.X, 4); Assert.Equal(0.1f, g.P1.Y, 4);
        Assert.Equal(0.9f, g.P2.X, 4); Assert.Equal(0.9f, g.P2.Y, 4);
        Assert.Equal(0.0f, g.P3.X, 4); Assert.Equal(0.9f, g.P3.Y, 4);
    }

    [Fact]
    public void Corner_order_in_the_file_does_not_change_the_mapping()
    {
        // The same four physical corners, stored in a different order. What must stay the
        // same is which nominal corner each physical point ends up serving - the picture
        // has to land in the same place on the wall.
        var ordered = Bare();
        ordered.Warp = GeometryShape.Quad;
        ordered.WarpPoints.AddRange(Quad(0.2f, 0.1f, 0.6f, 0.1f, 0.9f, 0.9f, 0.0f, 0.9f));

        var shuffled = Bare();
        shuffled.Warp = GeometryShape.Quad;
        shuffled.WarpPoints.Add(new Vec2(0.9f, 0.9f)); // TR
        shuffled.WarpPoints.Add(new Vec2(0.0f, 0.9f)); // TL
        shuffled.WarpPoints.Add(new Vec2(0.2f, 0.1f)); // BL
        shuffled.WarpPoints.Add(new Vec2(0.6f, 0.1f)); // BR

        var a = OutputGeometry.Resolve(ordered, 0f);
        var b = OutputGeometry.Resolve(shuffled, 0f);

        Assert.Equal(a.P0, b.P0);
        Assert.Equal(a.P1, b.P1);
        Assert.Equal(a.P2, b.P2);
        Assert.Equal(a.P3, b.P3);
    }

    [Fact]
    public void Every_corner_is_assigned_exactly_one_point()
    {
        // The failure a greedy "nearest corner" match produces: two points claimed by the
        // same nominal corner, leaving another corner on its default. Three corners move
        // and the fourth does not, which looks like a bad keystone rather than a bug.
        // Pushing two points towards the bottom right is what triggers it.
        var o = Bare();
        o.Warp = GeometryShape.Quad;
        o.WarpPoints.Add(new Vec2(0.30f, 0.05f)); // near BL
        o.WarpPoints.Add(new Vec2(0.62f, 0.02f)); // also nearer BL than BR
        o.WarpPoints.Add(new Vec2(0.95f, 0.95f)); // TR
        o.WarpPoints.Add(new Vec2(0.05f, 0.98f)); // TL

        var g = OutputGeometry.Resolve(o, 0f);

        // Each configured point must appear exactly once among the corners. "At least
        // once" would pass a mapping that duplicated one point and dropped another,
        // which is the failure being pinned.
        var chosen = new[] { g.P0, g.P1, g.P2, g.P3 };
        foreach (var p in new[] { new Vector2(0.30f, 0.05f), new Vector2(0.62f, 0.02f),
                                  new Vector2(0.95f, 0.95f), new Vector2(0.05f, 0.98f) })
        {
            Assert.Equal(1, chosen.Count(c => c == p));
        }

        // And the four corners are four distinct points.
        Assert.Equal(4, chosen.Distinct().Count());
    }

    [Fact]
    public void A_corner_pin_that_is_just_the_full_frame_is_still_not_a_plain_copy()
    {
        // Four corners at the frame edges is a no-op transform, but it is still an
        // explicitly configured warp. Reporting it as plain-copy would let the engine
        // skip the pass - and the mask and calibration that ride alongside it would be
        // dropped with it.
        var o = Bare();
        o.Warp = GeometryShape.Quad;
        o.WarpPoints.AddRange(Quad(0f, 0f, 1f, 0f, 1f, 1f, 0f, 1f));

        var g = OutputGeometry.Resolve(o, 0f);

        Assert.False(g.IsPlainCopy);
    }

    // ------------------------------------------------------- unusable corner data ---

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Too_few_corner_points_fall_back_to_the_full_frame(int count)
    {
        var o = Bare();
        o.Warp = GeometryShape.Quad;
        for (int i = 0; i < count; i++) o.WarpPoints.Add(new Vec2(0.2f, 0.2f + i * 0.1f));

        var g = OutputGeometry.Resolve(o, 0f);

        Assert.True(g.IsPlainCopy,
            $"a quad pin with {count} points cannot be solved and must play full-frame");
        Assert.Equal(new Vector2(0f, 0f), g.P0);
        Assert.Equal(new Vector2(1f, 1f), g.P2);
    }

    [Fact]
    public void Corners_collapsed_onto_a_line_fall_back_rather_than_produce_a_singular_map()
    {
        // All four corners on one horizontal line. The map is singular along the whole
        // quad, so the inverse solve in the shader diverges to somewhere arbitrary and the
        // output fills with garbage. Falling back to the frame is visible and recoverable;
        // garbage on a wall is neither.
        var o = Bare();
        o.Warp = GeometryShape.Quad;
        o.WarpPoints.AddRange(Quad(0.0f, 0.5f, 0.3f, 0.5f, 0.7f, 0.5f, 1.0f, 0.5f));

        Assert.False(OutputGeometry.HasUsableCorners(o.WarpPoints, 4));
        Assert.True(OutputGeometry.Resolve(o, 0f).IsPlainCopy);
    }

    [Fact]
    public void Two_corners_dragged_on_top_of_each_other_are_refused()
    {
        // The case a bounding-box check misses. This quad spans the full width AND the
        // full height of the frame - the box looks perfect - but the bottom edge has
        // zero length, so the Jacobian vanishes along it. Detecting this needs the edges
        // checked, not the box.
        var o = Bare();
        o.Warp = GeometryShape.Quad;
        o.WarpPoints.AddRange(Quad(0.5f, 0.0f, 0.5f, 0.0f, 1.0f, 1.0f, 0.0f, 1.0f));

        Assert.False(OutputGeometry.HasUsableCorners(o.WarpPoints, 4),
            "two coincident corners make the bottom edge degenerate even though the quad spans the frame");
        Assert.True(OutputGeometry.Resolve(o, 0f).IsPlainCopy);
    }

    [Fact]
    public void Three_corners_on_one_line_are_accepted_because_the_map_still_inverts()
    {
        // Worth pinning because it looks like the case above and is not. Here the "quad"
        // is a triangle with a straight bottom edge: the shoelace area is 0.5, every edge
        // has length, and the Jacobian at (0,0) is det[(0.5,0), (0.5,1)] = 0.5. So the
        // inverse solve converges and the map is usable - it draws the show into a
        // triangle. Refusing it would turn a legitimate mapping off for no reason.
        //
        // The distinction from the two failures above is the area, not the collinearity:
        // what breaks the solve is the Jacobian vanishing, and a straight edge with real
        // length does not make it vanish.
        var o = Bare();
        o.Warp = GeometryShape.Quad;
        o.WarpPoints.AddRange(Quad(0.0f, 0.0f, 0.5f, 0.0f, 1.0f, 0.0f, 0.5f, 1.0f));

        Assert.True(OutputGeometry.HasUsableCorners(o.WarpPoints, 4));
        Assert.False(OutputGeometry.Resolve(o, 0f).IsPlainCopy);
        Assert.Equal(GeometryShape.Quad, OutputGeometry.Resolve(o, 0f).Warp);
    }

    [Fact]
    public void A_quad_with_no_area_at_all_is_refused()
    {
        // The genuinely degenerate case the area check exists for: four corners that
        // enclose nothing, so the map collapses and the shader's solve has no answer.
        var o = Bare();
        o.Warp = GeometryShape.Quad;
        o.WarpPoints.AddRange(Quad(0.2f, 0.2f, 0.8f, 0.2f, 0.2f, 0.8f, 0.8f, 0.2f));

        Assert.False(OutputGeometry.HasUsableCorners(o.WarpPoints, 4));
        Assert.True(OutputGeometry.Resolve(o, 0f).IsPlainCopy);
    }

    [Fact]
    public void Corners_collapsed_onto_a_vertical_line_are_refused_too()
    {
        // Only the X extent is degenerate here; a check that only looked at one axis
        // would pass this and tear the output.
        var o = Bare();
        o.Warp = GeometryShape.Quad;
        o.WarpPoints.AddRange(Quad(0.5f, 0f, 0.5f, 1f, 0.5f, 1f, 0.5f, 0f));

        Assert.True(OutputGeometry.Resolve(o, 0f).IsPlainCopy);
    }

    [Fact]
    public void A_point_that_is_not_a_number_is_refused()
    {
        // NaN survives arithmetic silently and then poisons the shader's solve, which
        // produces a frame of garbage rather than an error. Checked at the boundary.
        var o = Bare();
        o.Warp = GeometryShape.Quad;
        o.WarpPoints.Add(new Vec2(float.NaN, 0f));
        o.WarpPoints.Add(new Vec2(1f, 0f));
        o.WarpPoints.Add(new Vec2(1f, 1f));
        o.WarpPoints.Add(new Vec2(0f, 1f));

        Assert.True(OutputGeometry.Resolve(o, 0f).IsPlainCopy);
    }

    [Fact]
    public void A_thin_but_real_quad_is_accepted()
    {
        // Deliberately inside the degeneracy threshold. A narrow sliver of a projector is
        // a real thing an operator does, and refusing it would silently drop the mapping
        // rather than showing a distorted picture they can see and fix.
        var o = Bare();
        o.Warp = GeometryShape.Quad;
        o.WarpPoints.AddRange(Quad(0.49f, 0f, 0.51f, 0f, 0.51f, 1f, 0.49f, 1f));

        Assert.False(OutputGeometry.Resolve(o, 0f).IsPlainCopy);
    }

    // ---------------------------------------------------- triangle and polygon ---

    [Fact]
    public void A_triangle_warp_pins_to_its_bounding_box()
    {
        var o = Bare();
        o.Warp = GeometryShape.Triangle;
        o.WarpPoints.Add(new Vec2(0.5f, 1.0f));   // apex
        o.WarpPoints.Add(new Vec2(1.0f, 0.0f));   // right
        o.WarpPoints.Add(new Vec2(0.0f, 0.0f));   // left

        var g = OutputGeometry.Resolve(o, 0f);

        // The bounding rectangle of those three points is the full frame, so the warp is
        // an identity - and the shape is what actually does the work, as a clip.
        Assert.Equal(new Vector2(0f, 0f), g.P0);
        Assert.Equal(new Vector2(1f, 0f), g.P1);
        Assert.Equal(new Vector2(1f, 1f), g.P2);
        Assert.Equal(new Vector2(0f, 1f), g.P3);
        Assert.Equal(GeometryShape.Triangle, g.Warp);
    }

    [Fact]
    public void An_offset_triangle_warps_onto_its_own_bounding_box()
    {
        // A triangle in the left half of the wall: the content has to be pulled into that
        // half, which is the bounding box, not the full frame.
        var o = Bare();
        o.Warp = GeometryShape.Triangle;
        o.WarpPoints.Add(new Vec2(0.25f, 0.8f));
        o.WarpPoints.Add(new Vec2(0.50f, 0.1f));
        o.WarpPoints.Add(new Vec2(0.00f, 0.1f));

        var g = OutputGeometry.Resolve(o, 0f);

        Assert.Equal(new Vector2(0.0f, 0.1f), g.P0);
        Assert.Equal(new Vector2(0.5f, 0.1f), g.P1);
        Assert.Equal(new Vector2(0.5f, 0.8f), g.P2);
        Assert.Equal(new Vector2(0.0f, 0.8f), g.P3);
    }

    [Fact]
    public void A_polygon_with_fewer_than_three_points_falls_back()
    {
        var o = Bare();
        o.Warp = GeometryShape.Polygon;
        o.WarpPoints.Add(new Vec2(0.2f, 0.2f));
        o.WarpPoints.Add(new Vec2(0.8f, 0.8f));

        Assert.True(OutputGeometry.Resolve(o, 0f).IsPlainCopy);
    }

    // -------------------------------------------------------------------- masks ---

    [Fact]
    public void A_rectangle_mask_takes_two_opposite_corners_and_is_direction_free()
    {
        // Dragging the box in either direction must give the same rectangle. Reading four
        // ordered points would make the drag direction change the shape, which for a mask
        // means dragging up-and-left masks out a different region than dragging
        // down-and-right over the same two corners.
        var forward = Bare();
        forward.Mask = MaskShape.Rectangle;
        forward.MaskPoints.Add(new Vec2(0.2f, 0.3f));
        forward.MaskPoints.Add(new Vec2(0.7f, 0.8f));

        var backward = Bare();
        backward.Mask = MaskShape.Rectangle;
        backward.MaskPoints.Add(new Vec2(0.7f, 0.8f));
        backward.MaskPoints.Add(new Vec2(0.2f, 0.3f));

        var a = OutputGeometry.Resolve(forward, 0f);
        var b = OutputGeometry.Resolve(backward, 0f);

        Assert.Equal(4, a.MaskCount);
        Assert.Equal(a.MaskPoints[0], b.MaskPoints[0]);
        Assert.Equal(a.MaskPoints[1], b.MaskPoints[1]);
        Assert.Equal(a.MaskPoints[2], b.MaskPoints[2]);
        Assert.Equal(a.MaskPoints[3], b.MaskPoints[3]);

        // And the box is the corners in BL, BR, TR, TL order, as the shader expects.
        Assert.Equal(new Vector2(0.2f, 0.3f), a.MaskPoints[0]);
        Assert.Equal(new Vector2(0.7f, 0.3f), a.MaskPoints[1]);
        Assert.Equal(new Vector2(0.7f, 0.8f), a.MaskPoints[2]);
        Assert.Equal(new Vector2(0.2f, 0.8f), a.MaskPoints[3]);
    }

    [Fact]
    public void An_ellipse_mask_uses_the_same_two_corner_box()
    {
        var o = Bare();
        o.Mask = MaskShape.Ellipse;
        o.MaskPoints.Add(new Vec2(0.25f, 0.25f));
        o.MaskPoints.Add(new Vec2(0.75f, 0.75f));

        var g = OutputGeometry.Resolve(o, 0f);

        Assert.Equal(MaskShape.Ellipse, g.Mask);
        Assert.Equal(4, g.MaskCount);
        Assert.Equal(new Vector2(0.25f, 0.25f), g.MaskPoints[0]);
        Assert.Equal(new Vector2(0.75f, 0.75f), g.MaskPoints[2]);
    }

    [Fact]
    public void A_polygon_mask_keeps_its_points_in_order()
    {
        // A polygon's point order is its winding: reversing it would still pass a
        // point-in-polygon test but flips which side is inside for a non-convex shape.
        var o = Bare();
        o.Mask = MaskShape.Polygon;
        o.MaskPoints.Add(new Vec2(0.5f, 1f));
        o.MaskPoints.Add(new Vec2(1f, 0f));
        o.MaskPoints.Add(new Vec2(0f, 0f));

        var g = OutputGeometry.Resolve(o, 0f);

        Assert.Equal(3, g.MaskCount);
        Assert.Equal(new Vector2(0.5f, 1f), g.MaskPoints[0]);
        Assert.Equal(new Vector2(1f, 0f), g.MaskPoints[1]);
        Assert.Equal(new Vector2(0f, 0f), g.MaskPoints[2]);
    }

    [Fact]
    public void A_polygon_mask_longer_than_the_shader_holds_is_capped_not_dropped()
    {
        // Truncating a 12-point mask to 8 gives a shape that is wrong but plausible.
        // Capping is the documented limit; what matters is that it is reported rather
        // than silently mangled, and that the first points are the ones kept.
        var o = Bare();
        o.Mask = MaskShape.Polygon;
        for (int i = 0; i < 12; i++)
        {
            float t = i / 12f * MathF.Tau;
            o.MaskPoints.Add(new Vec2(0.5f + 0.4f * MathF.Cos(t), 0.5f + 0.4f * MathF.Sin(t)));
        }

        var g = OutputGeometry.Resolve(o, 0f);

        // Capped, not refused and not silently mis-shaped, and the points that are kept
        // are the leading ones rather than a resampling of the whole ring.
        Assert.Equal(OutputGeometry.MaxMaskPoints, g.MaskCount);
        Assert.Equal(OutputGeometry.MaxMaskPoints, g.MaskPoints.Length);
        Assert.Equal(new Vector2(0.9f, 0.5f), g.MaskPoints[0]);
    }

    [Fact]
    public void The_mask_point_cap_is_the_number_the_shader_was_written_for()
    {
        // The cap is a contract between this model and a compile-time loop bound in the
        // output shader. If it moves here it has to move there, and the probe's mask
        // checks assume this value - so it is stated rather than implied.
        Assert.Equal(8, OutputGeometry.MaxMaskPoints);
    }

    [Fact]
    public void A_mask_with_too_few_points_leaves_the_output_unmasked()
    {
        // Better a mask the operator can see did not take, than a mask whose shape is
        // guessed from one point.
        var o = Bare();
        o.Mask = MaskShape.Polygon;
        o.MaskPoints.Add(new Vec2(0.5f, 0.5f));

        var g = OutputGeometry.Resolve(o, 0f);

        Assert.Equal(0, g.MaskCount);
    }

    [Fact]
    public void A_mask_alone_is_enough_to_stop_the_plain_copy()
    {
        var o = Bare();
        o.Mask = MaskShape.Ellipse;
        o.MaskPoints.Add(new Vec2(0f, 0f));
        o.MaskPoints.Add(new Vec2(1f, 1f));

        Assert.False(OutputGeometry.Resolve(o, 0f).IsPlainCopy);
    }

    [Fact]
    public void Calibration_alone_is_enough_to_stop_the_plain_copy()
    {
        var o = Bare();
        o.CalibrationOverlay = true;

        Assert.False(OutputGeometry.Resolve(o, 0f).IsPlainCopy);
        Assert.True(OutputGeometry.Resolve(o, 0f).Calibration);
    }

    // ------------------------------------------------------------------ feather ---

    [Theory]
    [InlineData(-1f)]
    [InlineData(0f)]
    [InlineData(0.02f)]
    [InlineData(0.5f)]
    [InlineData(5f)]
    public void Feather_is_clamped_to_a_range_a_distance_field_can_use(float given)
    {
        var g = OutputGeometry.Resolve(Bare(), given);

        Assert.InRange(g.MaskFeather, 0f, 0.5f);
    }

    // ------------------------------------------------------------------ helpers ---

    /// <summary>Builds the corner list in BL, BR, TR, TL order from an xy sequence.</summary>
    private static IEnumerable<Vec2> Quad(params float[] xy)
    {
        for (int i = 0; i + 1 < xy.Length; i += 2) yield return new Vec2(xy[i], xy[i + 1]);
    }
}
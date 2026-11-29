using System.Numerics;
using SchoolVJ.Core;

namespace SchoolVJ.Tests;

/// <summary>
/// The coordinate arithmetic a mapping panel is made of, and the corner-pin rules it
/// writes with.
/// </summary>
public sealed class MappingPlaneTests
{
    /// <summary>A letterboxed 16:9 plane inside a taller, narrower host, as the real one is.</summary>
    private static MappingPlane Sample() => MappingPlane.Fit(1000, 1000, 1600, 900);

    // ------------------------------------------------------------------- fitting ---

    [Fact]
    public void Fit_letterboxes_the_image_centred_and_keeps_its_aspect()
    {
        var p = Sample();

        // 1000x1000 host, 16:9 image: width-limited, so 1000 wide and 562.5 tall with
        // equal bars above and below.
        Assert.Equal(1000, p.Width, 3);
        Assert.Equal(562.5, p.Height, 3);
        Assert.Equal(0, p.X, 3);
        Assert.Equal(218.75, p.Y, 3);
        Assert.True(Math.Abs(p.Width / p.Height - 16.0 / 9.0) < 1e-9, "aspect was not preserved");
    }

    [Fact]
    public void Fit_pillarboxes_when_the_host_is_taller_than_the_image()
    {
        // The other direction matters as much: a portrait preview area, or an output whose
        // aspect is taller than the window.
        var p = MappingPlane.Fit(600, 1000, 9, 16);

        Assert.Equal(1000 * (9.0 / 16.0), p.Width, 3);
        Assert.Equal(1000, p.Height, 3);
        Assert.True(p.X > 0, "a pillarboxed plane must be inset horizontally");
        Assert.Equal(0, p.Y, 3);
        Assert.Equal(p.X, p.Right - p.Width, 6);
    }

    [Theory]
    [InlineData(0, 0, 16, 9)]
    [InlineData(-10, 100, 16, 9)]
    [InlineData(100, 100, 0, 9)]
    [InlineData(100, 100, 16, -1)]
    [InlineData(100, 100, 0, 0)]
    public void Fit_refuses_sizes_it_cannot_divide_by(
        double hw, double hh, double iw, double ih)
    {
        // The preview bitmap is absent before the first frame, and an output can be saved
        // with a zero height. Dividing by either would put NaN into WarpPoints, which the
        // shader would then have to defend against on every pixel.
        var p = MappingPlane.Fit(hw, hh, iw, ih);

        Assert.False(p.IsUsable);
        Assert.Equal(0, p.Width);
        Assert.Equal(0, p.Height);
    }

    [Fact]
    public void A_degenerate_plane_converts_to_the_origin_and_never_to_NaN()
    {
        var p = MappingPlane.Degenerate;

        var n = p.ToNormalized(500, -400);
        var s = p.ToScreen(new Vec2(0.75f, 0.25f));

        Assert.Equal(Vec2.Zero, n);
        Assert.Equal(Vec2.Zero, s);
        Assert.True(float.IsFinite(n.X) && float.IsFinite(n.Y));
        Assert.True(float.IsFinite(s.X) && float.IsFinite(s.Y));
    }

    // --------------------------------------------------------------------- flips ---

    [Fact]
    public void The_screen_top_left_is_the_output_top_left()
    {
        var p = Sample();

        // The top-left of the picture on screen is the TOP-left of the output: normalised
        // (0,1). Reading it as (0,0) would put every mapping upside down on the wall, and
        // a symmetric test image would not reveal it.
        var n = p.ToNormalized(p.X, p.Y);

        Assert.Equal(0f, n.X, 5);
        Assert.Equal(1f, n.Y, 5);
    }

    [Fact]
    public void The_screen_bottom_right_is_the_output_bottom_right()
    {
        var p = Sample();

        var n = p.ToNormalized(p.Right, p.Bottom);

        Assert.Equal(1f, n.X, 5);
        Assert.Equal(0f, n.Y, 5);
    }

    [Fact]
    public void Every_frame_corner_survives_a_round_trip()
    {
        var p = Sample();
        var corners = MappingPlane.FrameCorners();

        for (int i = 0; i < corners.Length; i++)
        {
            Vec2 screen = p.ToScreen(corners[i]);
            Vec2 back = p.ToNormalized(screen.X, screen.Y);

            Assert.Equal(corners[i].X, back.X, 4);
            Assert.Equal(corners[i].Y, back.Y, 4);
        }
    }

    [Fact]
    public void A_round_trip_holds_for_points_that_are_not_corners()
    {
        // Corners are the easy case; the flip cancels itself there. An interior point is
        // where a sign error shows up as a real offset.
        var p = Sample();
        var probe = new Vec2(0.3f, 0.7f);

        Vec2 screen = p.ToScreen(probe);
        Vec2 back = p.ToNormalized(screen.X, screen.Y);

        Assert.Equal(probe.X, back.X, 4);
        Assert.Equal(probe.Y, back.Y, 4);
    }

    [Fact]
    public void Dragging_up_the_screen_increases_normalised_y()
    {
        // The claim an operator makes when they pull a handle towards the ceiling.
        var p = Sample();
        double x = p.X + p.Width * 0.5;

        float low = p.ToNormalized(x, p.Bottom).Y;
        float high = p.ToNormalized(x, p.Y + 1).Y;

        Assert.True(high > low, $"{high} should be above {low}");
    }

    // ------------------------------------------------------------------ clamping ---

    [Fact]
    public void A_position_outside_the_plane_clamps_instead_of_leaving()
    {
        // Without this a drag that ran past the edge of the window would write a corner at
        // -0.4 and pin the picture partly off the projector with no way back but Reset.
        var p = Sample();

        var left = p.ToNormalized(p.X - 500, p.Bottom + 500);
        var right = p.ToNormalized(p.Right + 500, p.Y - 500);

        Assert.Equal(0f, left.X, 5);
        Assert.Equal(0f, left.Y, 5);
        Assert.Equal(1f, right.X, 5);
        Assert.Equal(1f, right.Y, 5);
    }

    [Fact]
    public void A_corner_may_sit_exactly_on_the_frame_edge()
    {
        var p = Sample();
        var n = p.ToNormalized(p.Right, p.Bottom);

        Assert.Equal(1f, n.X, 5);
        Assert.Equal(0f, n.Y, 5);
    }

    // ------------------------------------------------------------------ hit test ---

    [Fact]
    public void HitTest_finds_the_corner_under_the_pointer()
    {
        var p = Sample();
        var corners = MappingPlane.FrameCorners();

        for (int i = 0; i < corners.Length; i++)
        {
            Vec2 s = p.ToScreen(corners[i]);
            Assert.Equal(i, p.HitTest(s.X, s.Y, corners, MappingOverlayRadius));
        }
    }

    /// <summary>The radius the overlay uses. Duplicated as a literal so the test pins the
    /// number rather than restating whatever the control happens to hold today.</summary>
    private const double MappingOverlayRadius = 0.12;

    [Fact]
    public void HitTest_returns_nothing_where_there_is_no_corner()
    {
        var p = Sample();
        var corners = MappingPlane.FrameCorners();

        Assert.Equal(-1, p.HitTest(p.X + p.Width * 0.5, p.Y + p.Height * 0.5,
            corners, MappingOverlayRadius));
    }

    [Fact]
    public void HitTest_resolves_to_the_nearest_corner_when_two_are_close_together()
    {
        // The case that decides nearest-wins rather than first-hit: an operator drags one
        // corner most of the way across the frame, and both handles end up under the
        // pointer. Scanning in list order would then always pick the same one, and half
        // the drags would move the wrong corner.
        var p = Sample();
        var corners = new[]
        {
            new Vec2(0.05f, 0.05f), new Vec2(0.07f, 0.05f),
            new Vec2(1f, 1f), new Vec2(0f, 1f),
        };

        Vec2 nearSecond = p.ToScreen(new Vec2(0.065f, 0.05f));
        Assert.Equal(1, p.HitTest(nearSecond.X, nearSecond.Y, corners, MappingOverlayRadius));

        Vec2 nearFirst = p.ToScreen(new Vec2(0.02f, 0.05f));
        Assert.Equal(0, p.HitTest(nearFirst.X, nearFirst.Y, corners, MappingOverlayRadius));
    }

    [Fact]
    public void HitTest_still_finds_the_nearest_corner_when_the_pointer_leaves_the_picture()
    {
        var p = Sample();
        var corners = MappingPlane.FrameCorners();

        // Dragging past the edge of the preview must not drop the handle: the pointer has
        // left the image, but the drag it started has not ended.
        Assert.Equal(0, p.HitTest(p.X - 80, p.Bottom + 80, corners, MappingOverlayRadius));
    }

    [Fact]
    public void HitTest_on_a_degenerate_plane_finds_nothing()
    {
        Assert.Equal(-1, MappingPlane.Degenerate.HitTest(
            10, 10, MappingPlane.FrameCorners(), MappingOverlayRadius));
    }

    [Fact]
    public void HitTest_refuses_an_empty_corner_list()
    {
        Assert.Equal(-1, Sample().HitTest(0, 0, Array.Empty<Vec2>(), 0.5));
    }

    [Fact]
    public void Corner_names_are_in_the_order_the_geometry_resolver_uses()
    {
        // BL, BR, TR, TL is the order a bilinear map is defined by and the order
        // OutputGeometry matches points to. A different order here would label the wrong
        // corner in the readout and move the wrong handle.
        Assert.Equal(new[] { "BL", "BR", "TR", "TL" }, MappingPlane.CornerNames);
        Assert.Equal(4, MappingPlane.CornerCount);
    }
}

/// <summary>
/// The corner-pin rules: grow to four, never overwrite, report a refusal.
/// </summary>
public sealed class CornerPinTests
{
    [Fact]
    public void Read_returns_the_frame_for_an_unmapped_output()
    {
        // What a handle has to sit on before anything has been dragged.
        var o = new OutputNode();
        var c = CornerPin.Read(o);

        Assert.Equal(new Vec2(0f, 0f), c[0]);
        Assert.Equal(new Vec2(1f, 0f), c[1]);
        Assert.Equal(new Vec2(1f, 1f), c[2]);
        Assert.Equal(new Vec2(0f, 1f), c[3]);
    }

    [Fact]
    public void Write_moves_exactly_one_corner()
    {
        var o = new OutputNode { Warp = GeometryShape.Quad };
        CornerPin.Grow(o);

        CornerPin.Write(o, 2, new Vec2(0.75f, 0.9f));
        var c = CornerPin.Read(o);

        Assert.Equal(new Vec2(0.75f, 0.9f), c[2]);
        Assert.Equal(new Vec2(0f, 0f), c[0]);
        Assert.Equal(new Vec2(1f, 0f), c[1]);
        Assert.Equal(new Vec2(0f, 1f), c[3]);
    }

    [Fact]
    public void Write_grows_a_short_point_list_from_the_frame()
    {
        // The case an operator hits by selecting a shape and dragging straight away: there
        // is nowhere to put the value unless the list is filled first.
        var o = new OutputNode { Warp = GeometryShape.Quad };
        o.WarpPoints.Add(new Vec2(0.1f, 0.1f));
        o.WarpPoints.Add(new Vec2(0.9f, 0.1f));

        CornerPin.Write(o, 3, new Vec2(0.5f, 0.8f));

        Assert.Equal(CornerPin.Count, o.WarpPoints.Count);
        var c = CornerPin.Read(o);
        Assert.Equal(new Vec2(0.5f, 0.8f), c[3]);

        // The two that were already there survived, and the two that were invented are the
        // frame corners rather than copies of the drag.
        Assert.Equal(new Vec2(0.1f, 0.1f), c[0]);
        Assert.Equal(new Vec2(0.9f, 0.1f), c[1]);
    }

    [Fact]
    public void Write_ignores_an_index_outside_the_quad()
    {
        // Fed from a hit test on a mouse handler; a bad index should leave the mapping
        // unchanged and recoverable rather than throw on the UI thread.
        var o = new OutputNode { Warp = GeometryShape.Quad };
        CornerPin.Grow(o);

        CornerPin.Write(o, -1, new Vec2(0.1f, 0.1f));
        CornerPin.Write(o, 4, new Vec2(0.1f, 0.1f));

        Assert.Equal(new Vec2(0f, 0f), CornerPin.Read(o)[0]);
    }

    [Fact]
    public void Write_never_drops_points_that_are_already_there()
    {
        // Re-picking "Quad" in the combo raises SelectionChanged again, and that must not
        // discard three corners the operator has placed.
        var o = new OutputNode { Warp = GeometryShape.Quad };
        CornerPin.Write(o, 1, new Vec2(0.8f, 0.05f));

        for (int i = 0; i < 3; i++) CornerPin.Grow(o);

        Assert.Equal(new Vec2(0.8f, 0.05f), CornerPin.Read(o)[1]);
    }

    [Fact]
    public void Reset_puts_the_corners_back_on_the_frame_and_keeps_the_warp_shape()
    {
        var o = new OutputNode { Warp = GeometryShape.Quad };
        CornerPin.Write(o, 0, new Vec2(0.2f, 0.2f));
        CornerPin.Write(o, 1, new Vec2(0.8f, 0.25f));

        CornerPin.Reset(o);

        var frame = MappingPlane.FrameCorners();
        Assert.Equal(GeometryShape.Quad, o.Warp);
        for (int i = 0; i < CornerPin.Count; i++)
        {
            Assert.Equal(frame[i], CornerPin.Read(o)[i]);
        }
    }

    [Fact]
    public void Reset_on_a_rectangle_output_leaves_no_points_behind()
    {
        // A rectangle warp resolves to the frame whatever the points say, so keeping stale
        // points would be a shape that half-applies if the operator switched back to quad.
        var o = new OutputNode { Warp = GeometryShape.Rectangle };
        CornerPin.Write(o, 0, new Vec2(0.2f, 0.2f));

        CornerPin.Reset(o);

        Assert.Empty(o.WarpPoints);
        Assert.False(CornerPin.IsRefused(o));
    }

    [Fact]
    public void A_quad_with_two_corners_on_top_of_each_other_is_reported_as_refused()
    {
        // The failure with no visual symptom: the readout's numbers change, the wall does
        // not. The resolver falls back to the full frame, and this is how a panel finds out.
        var o = new OutputNode { Warp = GeometryShape.Quad };
        CornerPin.Write(o, 1, new Vec2(0f, 0f));

        Assert.True(CornerPin.IsRefused(o));
    }

    [Fact]
    public void An_unwarpped_output_is_never_reported_as_refused()
    {
        Assert.False(CornerPin.IsRefused(new OutputNode()));
    }

    [Fact]
    public void Read_matches_what_the_renderer_resolves()
    {
        // The overlay draws CornerPin.Read and the renderer draws OutputGeometry.Resolve.
        // If they ever disagree the handles stop being the corners being projected, and
        // that is precisely the case with no visual symptom until the operator complains.
        var o = new OutputNode
        {
            Warp = GeometryShape.Quad,
            WarpPoints =
            {
                new Vec2(0.10f, 0.05f), new Vec2(0.90f, 0.12f),
                new Vec2(0.82f, 0.95f), new Vec2(0.18f, 0.88f),
            },
        };

        var g = OutputGeometry.Resolve(o, 0.02f);
        var c = CornerPin.Read(o);

        Assert.Equal(new Vector2(g.P0.X, g.P0.Y), new Vector2(c[0].X, c[0].Y));
        Assert.Equal(new Vector2(g.P1.X, g.P1.Y), new Vector2(c[1].X, c[1].Y));
        Assert.Equal(new Vector2(g.P2.X, g.P2.Y), new Vector2(c[2].X, c[2].Y));
        Assert.Equal(new Vector2(g.P3.X, g.P3.Y), new Vector2(c[3].X, c[3].Y));
    }

    [Fact]
    public void Read_resolves_points_stored_in_the_wrong_order()
    {
        // A project file written by hand, or by an earlier version, has no promise about
        // the order. Read must give the operator the handles that match the wall anyway.
        var o = new OutputNode
        {
            Warp = GeometryShape.Quad,
            WarpPoints =
            {
                new Vec2(1f, 1f), new Vec2(0f, 1f), new Vec2(0f, 0f), new Vec2(1f, 0f),
            },
        };

        var c = CornerPin.Read(o);

        Assert.Equal(new Vec2(0f, 0f), c[0]);
        Assert.Equal(new Vec2(1f, 0f), c[1]);
        Assert.Equal(new Vec2(1f, 1f), c[2]);
        Assert.Equal(new Vec2(0f, 1f), c[3]);
    }
}
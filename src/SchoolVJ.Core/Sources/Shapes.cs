using System.Numerics;
using System.Text.Json.Serialization;

namespace SchoolVJ.Core.Sources;

/// <summary>
/// Regular polygon from 3 sides upwards, inscribed in its own bounding radius.
///
/// This is the shape a geometric laser rig actually projects - hexagons, octagons -
/// and it is a half-plane intersection rather than a distance to a curve, so the
/// edge is exact at every side count. A triangle is <see cref="Sides"/> = 3 and a
/// square is 4, which is also the value that makes the shape identical to
/// <see cref="RectangleSource"/> with <c>Roundness = 0</c>; the two are checked
/// against each other in the render probe.
/// </summary>
public sealed class PolygonSource : SourceNode
{
    /// <summary>Number of sides. 3 = triangle, 4 = square, 6 = hexagon.</summary>
    public AnimatedParam Sides { get; set; } = new(6f, 3f, 64f);

    /// <summary>Bounding radius (circumradius) in frame units.</summary>
    public AnimatedParam Radius { get; set; } = new(0.25f, 0f, 4f);

    /// <summary>Edge softness in frame units; 0 gives a hard edge.</summary>
    public AnimatedParam SoftEdge { get; set; } = new(0.002f, 0f, 0.5f);

    /// <summary>Outline thickness as a fraction of the apothem; 0 = filled.</summary>
    public AnimatedParam Border { get; set; } = new(0f, 0f, 1f);

    /// <summary>Rotation of the first side in degrees, on top of the transform.</summary>
    public AnimatedParam PhaseDeg { get; set; } = new(0f, -360f, 360f);

    public override ShaderKind Shader => ShaderKind.Polygon;

    [JsonIgnore]
    public override Vector2 LocalHalfSize => new(Radius.Base, Radius.Base);

    protected override float LocalPadding => SoftEdge.Base * 0.5f + 0.005f;

    protected override void WriteShapeParams(ref InstanceData d, in FrameContext f, Vector2 half)
    {
        d.SetShaderA(
            Sides.Evaluate(f.Time, f),
            SoftEdge.Evaluate(f.Time, f),
            Border.Evaluate(f.Time, f),
            MathUtil.DegToRad(PhaseDeg.Evaluate(f.Time, f)));
    }
}

/// <summary>
/// A hard-edged bar - a laser line, a truss, a scanned line in a grid rig.
///
/// Not a beam: a beam has a core, a halo and a lengthwise falloff because it is
/// light in air, while this is a shape with a width. The distinction matters because
/// a scanned line in a real rig is a hard line and softening it is what makes
/// cheap output look cheap.
/// </summary>
public sealed class LineSource : SourceNode
{
    /// <summary>Half length from end to end, in frame units.</summary>
    public AnimatedParam Length { get; set; } = new(0.4f, 0.001f, 8f);

    /// <summary>Half thickness, in frame units.</summary>
    public AnimatedParam Thickness { get; set; } = new(0.008f, 0.0005f, 2f);

    /// <summary>Rounded ends as a fraction of the thickness; 0 = square-cut.</summary>
    public AnimatedParam Caps { get; set; } = new(1f, 0f, 1f);

    /// <summary>Edge softness in frame units; 0 gives a hard edge.</summary>
    public AnimatedParam SoftEdge { get; set; } = new(0.001f, 0f, 0.5f);

    public override ShaderKind Shader => ShaderKind.Line;

    /// <summary>The bar runs along local +Y, so the two half sizes are not the same.</summary>
    [JsonIgnore]
    public override Vector2 LocalHalfSize =>
        new(Thickness.Base, Length.Base + Thickness.Base * Caps.Base);

    protected override float LocalPadding => SoftEdge.Base * 0.5f + 0.005f;

    protected override void WriteShapeParams(ref InstanceData d, in FrameContext f, Vector2 half)
    {
        // A.x = half width, A.y = half length, A.z = softness, A.w = cap rounding.
        d.SetShaderA(
            half.X,
            half.Y,
            SoftEdge.Evaluate(f.Time, f),
            Caps.Evaluate(f.Time, f));
    }
}

/// <summary>
/// A rectangular lattice of cells: filled tiles, grid lines, or both.
///
/// The single most recognisable laser-tunnel look, and the cheapest one - it is
/// entirely analytic, so a 64x64 grid costs the same as a 2x2 one.
/// </summary>
public sealed class GridSource : SourceNode
{
    /// <summary>Grid width in frame units.</summary>
    public AnimatedParam Width { get; set; } = new(0.6f, 0f, 8f);
    /// <summary>Grid height in frame units.</summary>
    public AnimatedParam Height { get; set; } = new(0.6f, 0f, 8f);

    /// <summary>Cells across.</summary>
    public AnimatedParam Columns { get; set; } = new(8f, 1f, 64f);
    /// <summary>Cells down.</summary>
    public AnimatedParam Rows { get; set; } = new(8f, 1f, 64f);

    /// <summary>Line thickness as a fraction of a cell; 0 = no lines.</summary>
    public AnimatedParam LineWidth { get; set; } = new(0.06f, 0f, 0.5f);
    /// <summary>Tile fill as a fraction of a cell; 0 = no fill.</summary>
    public AnimatedParam Fill { get; set; } = new(0f, 0f, 1f);
    /// <summary>How strongly the tiles alternate; 0 = uniform, 1 = full checker.</summary>
    public AnimatedParam Checker { get; set; } = new(0f, 0f, 1f);
    /// <summary>Edge softness as a fraction of a cell.</summary>
    public AnimatedParam Softness { get; set; } = new(0.02f, 0f, 0.5f);

    public override ShaderKind Shader => ShaderKind.Grid;

    [JsonIgnore]
    public override Vector2 LocalHalfSize => new(Width.Base * 0.5f, Height.Base * 0.5f);

    protected override float LocalPadding =>
        Softness.Base * 0.5f * MathF.Min(1f, MathF.Min(Columns.Base, Rows.Base)) + 0.005f;

    protected override void WriteShapeParams(ref InstanceData d, in FrameContext f, Vector2 half)
    {
        // A.x = columns, A.y = rows, A.z = line width, A.w = fill
        d.SetShaderA(
            Columns.Evaluate(f.Time, f),
            Rows.Evaluate(f.Time, f),
            LineWidth.Evaluate(f.Time, f),
            Fill.Evaluate(f.Time, f));
        // B.x = checker, B.y = softness
        d.SetShaderB(Checker.Evaluate(f.Time, f), Softness.Evaluate(f.Time, f), 0f, 0f);
    }
}
using System.Numerics;
using System.Text.Json.Serialization;

namespace SchoolVJ.Core.Sources;

/// <summary>Flat colour block - background wash or light pool.</summary>
public sealed class SolidSource : SourceNode
{
    public override ShaderKind Shader => ShaderKind.Solid;
    [JsonIgnore] public override Vector2 LocalHalfSize => new(0.6f, 0.6f);
}

/// <summary>Two-colour gradient, linear or radial, with adjustable angle.</summary>
public sealed class GradientSource : SourceNode
{
    /// <summary>Gradient direction in degrees (0 = left to right).</summary>
    public AnimatedParam AngleDeg { get; set; } = new(90f, -360f, 360f);
    /// <summary>0 = linear, 1 = radial from the centre.</summary>
    public AnimatedParam Radial { get; set; } = new(0f, 0f, 1f);
    /// <summary>Number of repeats across the gradient (for rainbow sweeps).</summary>
    public AnimatedParam Repeats { get; set; } = new(1f, 1f, 16f);
    /// <summary>0 = none, 1 = full rainbow across the gradient.</summary>
    public AnimatedParam Rainbow { get; set; } = new(0f, 0f, 1f);
    /// <summary>Animated hue rotation of the second stop.</summary>
    public AnimatedParam SecondHueShift { get; set; } = new(0f, -360f, 360f);

    public GradientSource()
    {
        Color.SetRgb(0.05f, 0.35f, 1f);
        Color.SetRgb(0.05f, 0.35f, 1f);
    }

    public override ShaderKind Shader => ShaderKind.Gradient;
    [JsonIgnore] public override Vector2 LocalHalfSize => new(0.6f, 0.6f);

    protected override void WriteShapeParams(ref InstanceData d, in FrameContext f, Vector2 half)
    {
        d.SetShaderA(AngleDeg.Evaluate(f.Time, f), Radial.Evaluate(f.Time, f), Repeats.Evaluate(f.Time, f), Rainbow.Evaluate(f.Time, f));
        float shift = SecondHueShift.Evaluate(f.Time, f);
        d.Color1 = new Vector4(Color.R, Color.G, Color.B, 1f);
        d.SetShaderB(shift, 0f, 0f, 0f);
    }
}

/// <summary>Rectangle with adjustable fill, border and corner radius.</summary>
public sealed class RectangleSource : SourceNode
{
    /// <summary>Width in frame units (height is 1.0 when scale is 1).</summary>
    public AnimatedParam Width { get; set; } = new(0.3f, 0f, 8f);
    /// <summary>Height in frame units.</summary>
    public AnimatedParam Height { get; set; } = new(0.3f, 0f, 8f);
    /// <summary>Corner radius as a fraction of half the shortest side (0..1).</summary>
    public AnimatedParam Roundness { get; set; } = new(0f, 0f, 1f);
    /// <summary>Edge softness in frame units; 0 gives a hard edge.</summary>
    public AnimatedParam SoftEdge { get; set; } = new(0.002f, 0f, 0.5f);
    /// <summary>Border thickness as a fraction of the half size (0 = filled).</summary>
    public AnimatedParam Border { get; set; } = new(0f, 0f, 1f);

    public override ShaderKind Shader => ShaderKind.Rectangle;
    [JsonIgnore]
    public override Vector2 LocalHalfSize => new(Width.Base * 0.5f, Height.Base * 0.5f);

    protected override float LocalPadding => SoftEdge.Base * 0.5f;

    protected override void WriteShapeParams(ref InstanceData d, in FrameContext f, Vector2 half)
    {
        d.SetShaderA(Roundness.Evaluate(f.Time, f), SoftEdge.Evaluate(f.Time, f), Border.Evaluate(f.Time, f), 0f);
    }
}

/// <summary>Disc, ring or annulus - the workhorse shape for beams and outlines.</summary>
public sealed class CircleSource : SourceNode
{
    /// <summary>Radius in frame units.</summary>
    public AnimatedParam Radius { get; set; } = new(0.2f, 0f, 4f);
    /// <summary>Ring thickness as a fraction of the radius. 1 = filled disc.</summary>
    public AnimatedParam Thickness { get; set; } = new(1f, 0.01f, 1f);
    /// <summary>Edge softness in frame units.</summary>
    public AnimatedParam SoftEdge { get; set; } = new(0.004f, 0f, 0.5f);
    /// <summary>Number of radial spokes. 0 = continuous. Used for fan / star shapes.</summary>
    public AnimatedParam Spokes { get; set; } = new(0f, 0f, 64f);
    /// <summary>How much of the ring each spoke occupies (1 = solid ring).</summary>
    public AnimatedParam SpokeWidth { get; set; } = new(0.5f, 0.01f, 1f);
    /// <summary>Angular offset of the spoke pattern in degrees.</summary>
    public AnimatedParam SpokePhase { get; set; } = new(0f, -360f, 360f);

    public override ShaderKind Shader => ShaderKind.Circle;
    [JsonIgnore]
    public override Vector2 LocalHalfSize => new(Radius.Base, Radius.Base);

    protected override float LocalPadding => (SoftEdge.Base + Radius.Base * (1f - MathF.Min(Thickness.Base, 1f))) + 0.01f;

    protected override void WriteShapeParams(ref InstanceData d, in FrameContext f, Vector2 half)
    {
        d.SetShaderA(
            Thickness.Evaluate(f.Time, f),
            SoftEdge.Evaluate(f.Time, f),
            Spokes.Evaluate(f.Time, f),
            SpokeWidth.Evaluate(f.Time, f));
        d.SetShaderB(MathUtil.DegToRad(SpokePhase.Evaluate(f.Time, f)), 0f, 0f, 0f);
    }
}

/// <summary>
/// The core of the project: an artificial light beam rendered from geometry only.
/// A real beam is a bright core inside a softer halo, fading along its length and
/// widening towards the tip. All of that is produced analytically in the fragment
/// shader from a signed distance to the beam axis, so it scales to any projector
/// resolution and never looks like a blurred rectangle.
/// </summary>
public sealed class BeamSource : SourceNode
{
    public BeamSource()
    {
        Name = "Beam";
        Color.SetRgb(1f, 1f, 1f);
        Intensity = new AnimatedParam(1f, 0f, 8f);
        PulseSpeed = new AnimatedParam(0f, 0f, 16f);
    }

    // ---- geometry ----------------------------------------------------------

    /// <summary>Distance from the pivot to the beam tip, in frame units.</summary>
    public AnimatedParam Length { get; set; } = new(0.45f, 0.001f, 8f);
    /// <summary>Beam width at the pivot, in frame units.</summary>
    public AnimatedParam Width { get; set; } = new(0.02f, 0.0005f, 2f);
    /// <summary>How much the beam widens towards the tip (0 = parallel, 1 = strong cone).</summary>
    public AnimatedParam Spread { get; set; } = new(0.35f, 0f, 4f);
    /// <summary>Extra length beyond the tip where the halo dies out, in frame units.</summary>
    public AnimatedParam TailLength { get; set; } = new(0.05f, 0f, 2f);

    // ---- light characteristics --------------------------------------------

    /// <summary>Brightness of the hard inner core relative to the beam.</summary>
    public AnimatedParam CoreIntensity { get; set; } = new(1f, 0f, 4f);
    /// <summary>Width of the core as a fraction of the beam width (0 = no core).</summary>
    public AnimatedParam CoreWidth { get; set; } = new(0.28f, 0.01f, 1f);
    /// <summary>Softness of the halo edge (0 = hard, 1 = very diffuse).</summary>
    public AnimatedParam Softness { get; set; } = new(0.5f, 0.01f, 1f);
    /// <summary>Brightness of the surrounding halo / glow.</summary>
    public AnimatedParam Glow { get; set; } = new(0.6f, 0f, 4f);
    /// <summary>How wide the glow reaches, as a multiple of the beam width.</summary>
    public AnimatedParam GlowRadius { get; set; } = new(3f, 0.1f, 24f);
    /// <summary>Falloff along the beam: 0 = constant, higher = fades towards the tip.</summary>
    public AnimatedParam Falloff { get; set; } = new(1.2f, 0f, 6f);
    /// <summary>Brightness right at the pivot (the lamp itself). 0 disables the hot spot.</summary>
    public AnimatedParam Hotspot { get; set; } = new(0.35f, 0f, 4f);
    /// <summary>Turbulence in the beam (haze / smoke in the air). 0 = perfectly clean.</summary>
    public AnimatedParam Haze { get; set; } = new(0.08f, 0f, 1f);
    /// <summary>Scale of the haze pattern (higher = finer).</summary>
    public AnimatedParam HazeScale { get; set; } = new(6f, 0.2f, 60f);
    /// <summary>Speed of the haze scroll, in cycles per second.</summary>
    public AnimatedParam HazeSpeed { get; set; } = new(0.4f, -10f, 10f);

    public override ShaderKind Shader => ShaderKind.Beam;

    /// <summary>
    /// Local space: +Y points along the beam, the lamp sits at the bottom edge.
    /// The quad is widened by the glow radius so the halo is never cut off.
    /// </summary>
    [JsonIgnore]
    public override Vector2 LocalHalfSize
    {
        get
        {
            float total = Length.Base + TailLength.Base;
            float halfWidth = Width.Base * (1f + Spread.Base) * 0.5f * MathF.Max(GlowRadius.Base, 1f) + 0.005f;
            return new Vector2(halfWidth, total * 0.5f);
        }
    }

    protected override float LocalPadding => MathF.Max(GlowRadius.Base, 1f) * Width.Base * 0.5f + 0.005f;

    [JsonIgnore]
    protected override Vector2 QuadOffset => new(0f, (Length.Base + TailLength.Base) * 0.5f);

    protected override void WriteShapeParams(ref InstanceData d, in FrameContext f, Vector2 half)
    {
        float len = Length.Evaluate(f.Time, f);
        float tail = TailLength.Evaluate(f.Time, f);
        float width = MathF.Max(Width.Evaluate(f.Time, f), 1e-4f);
        float spread = Spread.Evaluate(f.Time, f);
        float coreWidth = CoreWidth.Evaluate(f.Time, f);
        float softness = Softness.Evaluate(f.Time, f);
        float glowRadius = MathF.Max(GlowRadius.Evaluate(f.Time, f), 1f);
        float total = len + tail;

        // A = length, width, spread, total length (incl. tail)
        d.SetShaderA(len, width, spread, total);
        // B = core intensity, core width, softness, falloff
        d.SetShaderB(CoreIntensity.Evaluate(f.Time, f), coreWidth, softness, Falloff.Evaluate(f.Time, f));
        // C = glow, glow radius, hotspot, tail length
        d.SetShaderC(Glow.Evaluate(f.Time, f), glowRadius, Hotspot.Evaluate(f.Time, f), tail);
        // D = haze, haze scale, haze speed, phase
        d.SetShaderD(Haze.Evaluate(f.Time, f), HazeScale.Evaluate(f.Time, f), HazeSpeed.Evaluate(f.Time, f),
                     MathUtil.DegToRad(PhaseOffset.Evaluate(f.Time, f)));

        // The quad must be big enough for the glow, and the pivot stays at the base.
        d.Rect = new Vector4(d.Rect.X, d.Rect.Y,
                             width * (1f + spread) * 0.5f * glowRadius + 0.005f,
                             total * 0.5f);
    }
}

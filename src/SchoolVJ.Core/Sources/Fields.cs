using System.Numerics;
using System.Text.Json.Serialization;

namespace SchoolVJ.Core.Sources;

/// <summary>
/// Archimedean spiral - one arm sweeping out from the centre.
///
/// The arm is a single continuous curve evaluated in polar coordinates rather than a
/// stack of segments, so the cost does not grow with the number of turns and the edge
/// stays smooth at any radius. Thickness is measured across the arm, which is what
/// makes a steep spiral look like a laser sweep rather than a widening wedge.
///
/// Turns is capped at 4. Each turn adds one radius jump, so at a large turn count the
/// arm's own band overlaps its neighbours and the shape stops reading as a spiral -
/// it becomes a disc. The cap keeps the parameter inside the range where it does
/// something an operator can predict; Spiral and Grid cover the dense case.
/// </summary>
public sealed class SpiralSource : SourceNode
{
    /// <summary>Radius where the spiral starts, in frame units. 0 = at the centre.</summary>
    public AnimatedParam InnerRadius { get; set; } = new(0f, 0f, 4f);

    /// <summary>Radius where the spiral ends, in frame units.</summary>
    public AnimatedParam Radius { get; set; } = new(0.3f, 0.001f, 4f);

    /// <summary>Full revolutions from inner to outer radius, 0.25 to 4.</summary>
    public AnimatedParam Turns { get; set; } = new(1.5f, 0.25f, 4f);

    /// <summary>Stroke width as a fraction of the gap between arms.</summary>
    public AnimatedParam Thickness { get; set; } = new(0.45f, 0.01f, 1f);

    /// <summary>Edge softness in frame units.</summary>
    public AnimatedParam SoftEdge { get; set; } = new(0.003f, 0f, 0.5f);

    public override ShaderKind Shader => ShaderKind.Spiral;

    [JsonIgnore]
    public override Vector2 LocalHalfSize => new(Radius.Base, Radius.Base);

    /// <summary>
    /// Half the stroke width, which is the radius the arm needs beyond
    /// <see cref="Radius"/> at its outermost point. The arm sweeps out to
    /// InnerRadius..Radius, and every point on it is drawn out to a half-width on
    /// either side, so the end of the arm overhangs the quad by exactly that much.
    /// Leaving it out does not shrink the arm - it shaves the outer quarter off it,
    /// so a spiral whose parameters look right comes out with a blunt cut across the
    /// rim and no tip at the hub.
    /// </summary>
    protected override float LocalPadding
    {
        get
        {
            float r1 = Radius.Base;
            float r0 = MathF.Min(InnerRadius.Base, r1);
            float turns = MathF.Max(Turns.Base, 0.25f);
            float dR = (r1 - r0) / (2f * MathF.PI * turns);
            float band = Thickness.Base * (r1 - r0) / turns * 0.5f
                       * MathF.Sqrt(1f + dR * dR);
            return band + SoftEdge.Base * 0.5f + 0.005f;
        }
    }

    protected override void WriteShapeParams(ref InstanceData d, in FrameContext f, Vector2 half)
    {
        // A = inner radius, outer radius, turns, thickness
        d.SetShaderA(
            MathF.Min(InnerRadius.Evaluate(f.Time, f), Radius.Evaluate(f.Time, f)),
            Radius.Evaluate(f.Time, f),
            Turns.Evaluate(f.Time, f),
            Thickness.Evaluate(f.Time, f));
        d.SetShaderB(SoftEdge.Evaluate(f.Time, f), 0f, 0f, 0f);
    }
}

/// <summary>
/// Concentric rings receding towards a vanishing point: the classic tunnel.
///
/// "Depth" fakes perspective by shrinking the ring field towards the rim and
/// twisting it more the deeper it goes. It is a deliberate cheat - a real tunnel
/// would need a projection matrix per ring - but it is what makes the pattern read
/// as depth on a flat wall, and it costs one length() and one sincos() per pixel.
/// </summary>
public sealed class TunnelSource : SourceNode
{
    /// <summary>Radius of the tunnel mouth, in frame units.</summary>
    public AnimatedParam Radius { get; set; } = new(0.4f, 0.001f, 4f);

    /// <summary>Number of rings.</summary>
    public AnimatedParam Rings { get; set; } = new(14f, 1f, 64f);

    /// <summary>Ring thickness as a fraction of the ring spacing.</summary>
    public AnimatedParam LineWidth { get; set; } = new(0.35f, 0.01f, 1f);

    /// <summary>0 = flat rings on the wall, 1 = strongly receding.</summary>
    public AnimatedParam Depth { get; set; } = new(0.6f, 0f, 1f);

    /// <summary>Twist in degrees, applied from the rim (none) to the centre (all).</summary>
    public AnimatedParam Twist { get; set; } = new(35f, -720f, 720f);

    /// <summary>Rings per second along the depth axis.</summary>
    public AnimatedParam Speed { get; set; } = new(0.6f, -20f, 20f);

    /// <summary>Edge softness as a fraction of the ring spacing.</summary>
    public AnimatedParam Softness { get; set; } = new(0.08f, 0f, 0.5f);

    public override ShaderKind Shader => ShaderKind.Tunnel;

    [JsonIgnore]
    public override Vector2 LocalHalfSize => new(Radius.Base, Radius.Base);

    protected override float LocalPadding => 0.01f;

    protected override void WriteShapeParams(ref InstanceData d, in FrameContext f, Vector2 half)
    {
        // A = rings, line width, speed, twist (radians)
        d.SetShaderA(
            Rings.Evaluate(f.Time, f),
            LineWidth.Evaluate(f.Time, f),
            Speed.Evaluate(f.Time, f),
            MathUtil.DegToRad(Twist.Evaluate(f.Time, f)));
        // B = depth, softness
        d.SetShaderB(Depth.Evaluate(f.Time, f), Softness.Evaluate(f.Time, f), 0f, 0f);
        // PhaseOffset offsets the ring pattern, so two tunnels in the same show can
        // be locked together or deliberately interleaved instead of moving as one.
        d.SetShaderD(PhaseOffset.Evaluate(f.Time, f) / 360f, 0f, 0f, 0f);
    }
}

/// <summary>
/// Stacked sine waves - a horizontal band field that can be pushed around by audio.
///
/// Amplitude is measured in band spacings, and is capped below 1.5 rather than at 1:
/// a wave whose amplitude exceeds one band spacing folds the bands over each other, at
/// which point the shape is no longer a wave and the parameter has stopped being
/// predictable. The interesting range - a visible wobble that still reads as bands -
/// all sits under 1.5.
///
/// This is the generator the audio reactivity is designed against: it has an
/// amplitude that visibly tracks a band level, so an analyser feeding it produces a
/// legible result instead of a brightness shift nobody can see.
/// </summary>
public sealed class WaveSource : SourceNode
{
    /// <summary>Number of bands stacked across the quad.</summary>
    public AnimatedParam Bands { get; set; } = new(5f, 0.25f, 64f);

    /// <summary>Displacement, in band spacings.</summary>
    public AnimatedParam Amplitude { get; set; } = new(0.45f, 0f, 1.5f);

    /// <summary>Cycles across the quad.</summary>
    public AnimatedParam Frequency { get; set; } = new(1.5f, 0f, 32f);

    /// <summary>Stroke width as a fraction of the band spacing.</summary>
    public AnimatedParam Thickness { get; set; } = new(0.22f, 0.01f, 1f);

    /// <summary>Scroll speed in cycles per second.</summary>
    public AnimatedParam Speed { get; set; } = new(0.3f, -8f, 8f);

    /// <summary>Edge softness as a fraction of the band spacing.</summary>
    public AnimatedParam SoftEdge { get; set; } = new(0.04f, 0f, 0.5f);

    public override ShaderKind Shader => ShaderKind.Wave;

    [JsonIgnore]
    public override Vector2 LocalHalfSize => new(0.6f, 0.6f);

    protected override float LocalPadding => 0.02f;

    protected override void WriteShapeParams(ref InstanceData d, in FrameContext f, Vector2 half)
    {
        // A = bands, amplitude, frequency, thickness
        d.SetShaderA(
            Bands.Evaluate(f.Time, f),
            Amplitude.Evaluate(f.Time, f),
            Frequency.Evaluate(f.Time, f),
            Thickness.Evaluate(f.Time, f));
        // B = speed, softness
        d.SetShaderB(Speed.Evaluate(f.Time, f), SoftEdge.Evaluate(f.Time, f), 0f, 0f);
    }
}

/// <summary>
/// Fractal value noise - the haze / smoke field.
///
/// Unlike the beam's haze term this is the generator, so it covers the whole quad
/// and can be thresholded into cloud banks, used as a raw texture for the effect
/// chain, or left soft as an atmospheric wash behind a beam rig.
/// </summary>
public sealed class NoiseSource : SourceNode
{
    /// <summary>Noise cells across the quad.</summary>
    public AnimatedParam Scale { get; set; } = new(4f, 0.25f, 64f);

    /// <summary>Fractal octaves, 1 to 6.</summary>
    public AnimatedParam Levels { get; set; } = new(4f, 1f, 6f);

    /// <summary>Size step between octaves.</summary>
    public AnimatedParam Lacunarity { get; set; } = new(2.03f, 1.2f, 4f);

    /// <summary>Brightness step between octaves (0.5 = classic fbm).</summary>
    public AnimatedParam Gain { get; set; } = new(0.5f, 0.1f, 0.95f);

    /// <summary>Drift in cycles per second.</summary>
    public AnimatedParam Speed { get; set; } = new(0.12f, -4f, 4f);

    /// <summary>Noise level at the middle of the soft edge.</summary>
    public AnimatedParam Threshold { get; set; } = new(0.42f, 0f, 1f);

    /// <summary>Contrast about the threshold; 1 = untouched, higher = harder banks.</summary>
    public AnimatedParam Contrast { get; set; } = new(2.2f, 0.05f, 12f);

    /// <summary>Edge softness in noise levels.</summary>
    public AnimatedParam Softness { get; set; } = new(0.12f, 0.001f, 0.5f);

    /// <summary>Shifts the lattice so two copies do not move in lockstep.</summary>
    public AnimatedParam Seed { get; set; } = new(0f, 0f, 64f);

    public override ShaderKind Shader => ShaderKind.Noise;

    [JsonIgnore]
    public override Vector2 LocalHalfSize => new(0.6f, 0.6f);

    protected override float LocalPadding => 0.005f;

    protected override void WriteShapeParams(ref InstanceData d, in FrameContext f, Vector2 half)
    {
        // A = scale, levels, lacunarity, gain
        d.SetShaderA(
            Scale.Evaluate(f.Time, f),
            Levels.Evaluate(f.Time, f),
            Lacunarity.Evaluate(f.Time, f),
            Gain.Evaluate(f.Time, f));
        // B = speed, threshold, contrast, softness
        float speed = Speed.Evaluate(f.Time, f);
        d.SetShaderB(
            speed,
            Threshold.Evaluate(f.Time, f),
            Contrast.Evaluate(f.Time, f),
            Softness.Evaluate(f.Time, f));
        d.SetShaderC(Seed.Evaluate(f.Time, f), 0f, 0f, 0f);
    }
}

/// <summary>
/// Sum-of-sines plasma: the cheapest moving colour field there is.
///
/// Four sines whose sum is a smooth, non-repeating-looking field. It exists
/// because it is the most reliable way to prove that time and colour modulation
/// reach the pixel - if a modulated plasma param shows up on the output, the
/// modulation chain is live.
/// </summary>
public sealed class PlasmaSource : SourceNode
{
    /// <summary>Field cells across the quad.</summary>
    public AnimatedParam Scale { get; set; } = new(3f, 0.25f, 32f);

    /// <summary>Angular speed in radians per second.</summary>
    public AnimatedParam Speed { get; set; } = new(0.9f, -8f, 8f);

    /// <summary>Contrast; 1 = untouched.</summary>
    public AnimatedParam Contrast { get; set; } = new(1.8f, 0.05f, 12f);

    /// <summary>Field level at the middle of the soft edge.</summary>
    public AnimatedParam Threshold { get; set; } = new(0f, -1f, 1f);

    /// <summary>Edge softness in field levels.</summary>
    public AnimatedParam Softness { get; set; } = new(0.3f, 0.001f, 1f);

    /// <summary>Shifts the field so two copies do not move in lockstep.</summary>
    public AnimatedParam Seed { get; set; } = new(0f, 0f, 64f);

    public override ShaderKind Shader => ShaderKind.Plasma;

    [JsonIgnore]
    public override Vector2 LocalHalfSize => new(0.6f, 0.6f);

    protected override float LocalPadding => 0.005f;

    protected override void WriteShapeParams(ref InstanceData d, in FrameContext f, Vector2 half)
    {
        // A = scale, speed, contrast, threshold
        d.SetShaderA(
            Scale.Evaluate(f.Time, f),
            Speed.Evaluate(f.Time, f),
            Contrast.Evaluate(f.Time, f),
            Threshold.Evaluate(f.Time, f));
        // B = softness, seed
        d.SetShaderB(Softness.Evaluate(f.Time, f), Seed.Evaluate(f.Time, f), 0f, 0f);
    }
}
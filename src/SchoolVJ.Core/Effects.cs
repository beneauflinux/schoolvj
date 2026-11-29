using System.Numerics;
using System.Text.Json.Serialization;

namespace SchoolVJ.Core;

/// <summary>
/// A GPU post-process applied to one layer after its generator has been drawn.
///
/// Effects are per-layer rather than global because a mix stack is where they are
/// useful: blurring only the beams, or pixelating only the background, is the whole
/// point of having layers. A layer with no enabled effects keeps the fast path - it
/// is drawn straight into the output with its blend state, one instanced draw, no
/// offscreen target at all - so an effect chain costs nothing until one is used.
/// </summary>
public sealed class LayerEffect
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public EffectKind Kind { get; set; } = EffectKind.Blur;

    /// <summary>Bypassed when false, without removing the effect from the chain.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 0 = the layer passes through untouched, 1 = fully effected. Per effect, so
    /// one link in a chain can be dialled back without disturbing the others.
    /// </summary>
    public AnimatedParam Mix { get; set; } = new(1f, 0f, 1f);

    /// <summary>Primary knob. What it means is declared by <see cref="AmountRange"/>.</summary>
    public AnimatedParam Amount { get; set; } = new(1f, 0f, 8f);

    /// <summary>Second knob; meaning and range depend on <see cref="Kind"/>.</summary>
    public AnimatedParam Amount2 { get; set; } = new(1f, 0f, 8f);

    /// <summary>Third knob; meaning and range depend on <see cref="Kind"/>.</summary>
    public AnimatedParam Amount3 { get; set; } = new(1f, 0f, 8f);

    /// <summary>Tint applied by <see cref="EffectKind.Colorize"/>.</summary>
    public Color3 Tint { get; set; } = new(1f, 0.2f, 0.6f);

    /// <summary>
    /// Luminance below which <see cref="EffectKind.Bloom"/> and
    /// <see cref="EffectKind.Glow"/> contribute nothing. Without it a bloom is just
    /// a wide blur, because it would halo the dim parts of the beam too.
    /// </summary>
    public AnimatedParam Threshold { get; set; } = new(0.5f, 0f, 2f);

    /// <summary>inclusive (min, max, default) for <see cref="Amount"/>.</summary>
    public (float Min, float Max, float Default) AmountRange => Kind switch
    {
        EffectKind.Blur => (0f, 48f, 12f),           // radius, pixels
        EffectKind.Glow => (0f, 24f, 8f),            // radius, pixels
        EffectKind.Bloom => (0f, 4f, 1.2f),         // strength
        EffectKind.RgbShift => (0f, 24f, 4f),        // channel split, pixels
        EffectKind.Colorize => (0f, 2f, 1f),         // strength
        EffectKind.Hue => (-360f, 360f, 60f),       // degrees
        EffectKind.Tone => (0f, 4f, 1f),            // brightness gain
        EffectKind.Mirror => (0f, 1f, 0f),           // axis
        EffectKind.Kaleidoscope => (2f, 24f, 6f),   // segments
        EffectKind.Noise => (0f, 1f, 0.25f),        // strength
        EffectKind.Distortion => (0f, 0.2f, 0.03f),  // displacement, frame units
        EffectKind.Pixelate => (2f, 256f, 24f),      // cells across
        EffectKind.Wave => (0f, 0.2f, 0.03f),       // amplitude, frame units
        EffectKind.Feedback => (0f, 0.98f, 0.6f),   // decay per frame
        _ => (0f, 1f, 1f),
    };

    /// <summary>inclusive (min, max, default) for <see cref="Amount2"/>.</summary>
    public (float Min, float Max, float Default) Amount2Range => Kind switch
    {
        EffectKind.Blur => (1f, 16f, 5f),            // taps per axis
        EffectKind.Glow => (1f, 16f, 4f),            // taps per axis
        EffectKind.Bloom => (1f, 48f, 10f),          // radius, pixels
        EffectKind.Tone => (0f, 4f, 1.2f),           // contrast
        EffectKind.Mirror => (0f, 1f, 0.5f),         // split point
        EffectKind.Kaleidoscope => (0f, 360f, 0f),   // rotation, degrees
        EffectKind.Noise => (1f, 64f, 2f),           // grain size, pixels
        EffectKind.Distortion => (1f, 32f, 8f),      // noise scale
        EffectKind.Pixelate => (2f, 256f, 24f),      // cells down
        EffectKind.Wave => (0.1f, 40f, 8f),          // frequency
        EffectKind.Feedback => (0.98f, 1.02f, 1.0f), // zoom per frame
        _ => (0f, 1f, 1f),
    };

    /// <summary>inclusive (min, max, default) for <see cref="Amount3"/>.</summary>
    public (float Min, float Max, float Default) Amount3Range => Kind switch
    {
        EffectKind.Glow => (0f, 4f, 1f),             // strength
        EffectKind.Bloom => (0f, 1f, 0.4f),         // threshold softness
        EffectKind.Tone => (0f, 4f, 1f),            // saturation
        EffectKind.Wave => (0f, 40f, 6f),           // speed
        EffectKind.Feedback => (0f, 10f, 0f),       // rotation, degrees per frame
        _ => (0f, 1f, 1f),
    };

    /// <summary>inclusive (min, max, default) for <see cref="Threshold"/>.</summary>
    public (float Min, float Max, float Default) ThresholdRange => Kind switch
    {
        EffectKind.Bloom => (0f, 2f, 0.6f),
        EffectKind.Glow => (0f, 2f, 0.2f),
        _ => (0f, 2f, 0.5f),
    };

    /// <summary>
    /// True when this effect reads the previous frame of the layer rather than only
    /// the frame being drawn. Feedback is the only one; it is the entire reason the
    /// renderer has to keep persistent per-layer targets rather than reusing one.
    /// </summary>
    public bool NeedsHistory => Kind == EffectKind.Feedback;

    /// <summary>
    /// Writes this effect's parameters into the standard GPU payload slots.
    ///
    /// The slots are shared with the generator shaders, deliberately: an effect is a
    /// full-screen quad with one instance, so it needs no plumbing of its own. The
    /// shader reads what it needs and ignores the rest.
    ///
    ///   A.x = amount   A.y = amount2  A.z = amount3  A.w = mix
    ///   B.x = kind     Color0.rgb = tint
    ///   Time = (t, dt, frame, aspect)
    /// </summary>
    public void WriteInstance(ref InstanceData d, in FrameContext f)
    {
        d.SetShaderA(
            Amount.Evaluate(f.Time, f),
            Amount2.Evaluate(f.Time, f),
            Amount3.Evaluate(f.Time, f),
            MathUtil.Clamp01(Mix.Evaluate(f.Time, f)));

        d.SetShaderB((float)Kind, Threshold.Evaluate(f.Time, f), 0f, 0f);
        d.Color0 = new Vector4(Tint.R, Tint.G, Tint.B, 1f);
        d.Time = new Vector4((float)f.Time, f.Dt, f.Frame, f.Aspect);
    }

    /// <summary>A fresh instance of this effect with its kind's default settings.</summary>
    public static LayerEffect Create(EffectKind kind)
    {
        var e = new LayerEffect { Kind = kind };
        var (a, b, c) = e.AmountRange;
        e.Amount = new AnimatedParam(MathUtil.Clamp(c, a, b), a, b);
        var (a2, b2, c2) = e.Amount2Range;
        e.Amount2 = new AnimatedParam(MathUtil.Clamp(c2, a2, b2), a2, b2);
        var (a3, b3, c3) = e.Amount3Range;
        e.Amount3 = new AnimatedParam(MathUtil.Clamp(c3, a3, b3), a3, b3);
        var (t0, t1, t2) = e.ThresholdRange;
        e.Threshold = new AnimatedParam(MathUtil.Clamp(t2, t0, t1), t0, t1);
        return e;
    }

    public LayerEffect Clone() => new()
    {
        Id = Id,
        Kind = Kind,
        Enabled = Enabled,
        Mix = Mix.Clone(),
        Amount = Amount.Clone(),
        Amount2 = Amount2.Clone(),
        Amount3 = Amount3.Clone(),
        Tint = Tint,
        Threshold = Threshold.Clone(),
    };
}

/// <summary>The GPU post-processes available to a layer.</summary>
public enum EffectKind
{
    /// <summary>Separable box blur. Amount is the radius in pixels, Amount2 the taps per axis.</summary>
    Blur,
    /// <summary>Adds a soft halo around what is already bright, without blurring the source.</summary>
    Glow,
    /// <summary>Wide soft halo on the brightest areas only. Threshold keeps it off the dim parts.</summary>
    Bloom,
    /// <summary>Offsets red, green and blue apart. Amount is the split in pixels.</summary>
    RgbShift,
    /// <summary>Flattens the layer to a tint, keeping its luminance structure.</summary>
    Colorize,
    /// <summary>Rotates hue by Amount degrees, preserving saturation.</summary>
    Hue,
    /// <summary>Brightness (Amount), contrast (Amount2), saturation (Amount3).</summary>
    Tone,
    /// <summary>Mirrors the layer. Amount selects the axis, Amount2 the split point.</summary>
    Mirror,
    /// <summary>Folds the layer into Amount mirror segments around the centre.</summary>
    Kaleidoscope,
    /// <summary>Adds animated grain. Amount is strength, Amount2 the grain size in pixels.</summary>
    Noise,
    /// <summary>Warps the layer with value noise. Amount is displacement in frame units.</summary>
    Distortion,
    /// <summary>Snaps the layer to a grid of Amount x Amount2 cells.</summary>
    Pixelate,
    /// <summary>Sine displacement along x. Amount is amplitude, Amount2 frequency, Amount3 speed.</summary>
    Wave,
    /// <summary>Smears the previous frame of this layer back into it. Amount is the decay.</summary>
    Feedback,
}

/// <summary>Plain 0..1 RGB triple. Not a <see cref="Color"/> so it never carries an alpha.</summary>
public readonly struct Color3 : IEquatable<Color3>
{
    /// <remarks>
    /// <see cref="JsonConstructorAttribute"/> is load-bearing, not decoration.
    /// System.Text.Json will use a parameterised constructor on its own only when
    /// the type has no public parameterless one - and every struct has an implicit
    /// parameterless constructor, so this one was chosen, the get-only properties
    /// were left with nothing to write into, and every tint deserialised as
    /// (0, 0, 0). A colourised layer therefore reopened as a black rectangle, with
    /// no error anywhere: the file was valid, the model was valid, the image was
    /// simply wrong. The attribute names the constructor explicitly and ends it.
    /// </remarks>
    [JsonConstructor]
    public Color3(float r, float g, float b) { R = r; G = g; B = b; }

    public float R { get; }
    public float G { get; }
    public float B { get; }

    public bool Equals(Color3 other) => R.Equals(other.R) && G.Equals(other.G) && B.Equals(other.B);
    public override bool Equals(object? obj) => obj is Color3 c && Equals(c);
    public override int GetHashCode() => HashCode.Combine(R, G, B);
    public override string ToString() => $"({R:F2}, {G:F2}, {B:F2})";
}

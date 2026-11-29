using SchoolVJ.Core;

namespace SchoolVJ.App;

/// <summary>
/// Operator-facing names for the effect knobs.
///
/// The renderer packs every effect into the same four instance slots, so what a
/// slot <i>means</i> is declared per kind: Core owns the ranges and this owns the
/// wording. Bloom's Amount is its strength while Blur's is a radius in pixels, and
/// a panel that called both of them "Amount" would be quietly lying about the one
/// control the operator is reaching for.
///
/// The lists here are also the check on the shader. A knob that is not listed is
/// not offered, so the panel cannot grow a control that PSEffect ignores - which
/// is the failure mode of a generic "expose every float" inspector, where most of
/// the sliders quietly do nothing.
/// </summary>
public static class EffectLabels
{
    /// <summary>Title shown on a chain link and in the add bar.</summary>
    public static string Title(EffectKind k) => k switch
    {
        EffectKind.Blur => "Blur",
        EffectKind.Glow => "Glow",
        EffectKind.Bloom => "Bloom",
        EffectKind.RgbShift => "RGB shift",
        EffectKind.Colorize => "Colourise",
        EffectKind.Hue => "Hue rotate",
        EffectKind.Tone => "Brightness / contrast",
        EffectKind.Mirror => "Mirror",
        EffectKind.Kaleidoscope => "Kaleidoscope",
        EffectKind.Noise => "Grain",
        EffectKind.Distortion => "Distort",
        EffectKind.Pixelate => "Pixelate",
        EffectKind.Wave => "Wave",
        EffectKind.Feedback => "Feedback trails",
        _ => k.ToString(),
    };

    /// <summary>
    /// The knobs this effect actually reads, in the order they should appear.
    /// Every link gets Mix; the rest are the slots PSEffect branches on for this
    /// kind. Units are in the labels, because "Amount 2" tells an operator nothing
    /// and a slider that does not say whether it is pixels, degrees or a factor is
    /// a slider they cannot use.
    /// </summary>
    public static IEnumerable<(string Label, string Property)> Knobs(EffectKind k)
    {
        yield return ("Mix", nameof(LayerEffect.Mix));
        switch (k)
        {
            case EffectKind.Blur:
                yield return ("Radius px", nameof(LayerEffect.Amount));
                yield return ("Taps", nameof(LayerEffect.Amount2));
                break;
            case EffectKind.Glow:
                yield return ("Radius px", nameof(LayerEffect.Amount));
                yield return ("Taps", nameof(LayerEffect.Amount2));
                yield return ("Halo", nameof(LayerEffect.Amount3));
                yield return ("Threshold", nameof(LayerEffect.Threshold));
                break;
            case EffectKind.Bloom:
                // Strength and radius are the other way round from Blur and Glow:
                // a bloom is a wide weak halo, not a tight strong one.
                yield return ("Strength", nameof(LayerEffect.Amount));
                yield return ("Radius px", nameof(LayerEffect.Amount2));
                yield return ("Softness", nameof(LayerEffect.Amount3));
                yield return ("Threshold", nameof(LayerEffect.Threshold));
                break;
            case EffectKind.RgbShift:
                yield return ("Split px", nameof(LayerEffect.Amount));
                break;
            case EffectKind.Colorize:
                yield return ("Strength", nameof(LayerEffect.Amount));
                break;
            case EffectKind.Hue:
                yield return ("Rotate deg", nameof(LayerEffect.Amount));
                break;
            case EffectKind.Tone:
                yield return ("Brightness", nameof(LayerEffect.Amount));
                yield return ("Contrast", nameof(LayerEffect.Amount2));
                yield return ("Saturation", nameof(LayerEffect.Amount3));
                break;
            case EffectKind.Mirror:
                yield return ("Axis", nameof(LayerEffect.Amount));
                yield return ("Split", nameof(LayerEffect.Amount2));
                break;
            case EffectKind.Kaleidoscope:
                yield return ("Segments", nameof(LayerEffect.Amount));
                yield return ("Rotate deg", nameof(LayerEffect.Amount2));
                break;
            case EffectKind.Noise:
                yield return ("Strength", nameof(LayerEffect.Amount));
                yield return ("Grain px", nameof(LayerEffect.Amount2));
                break;
            case EffectKind.Distortion:
                yield return ("Amount", nameof(LayerEffect.Amount));
                yield return ("Scale", nameof(LayerEffect.Amount2));
                break;
            case EffectKind.Pixelate:
                yield return ("Cells across", nameof(LayerEffect.Amount));
                yield return ("Cells down", nameof(LayerEffect.Amount2));
                break;
            case EffectKind.Wave:
                yield return ("Amplitude", nameof(LayerEffect.Amount));
                yield return ("Frequency", nameof(LayerEffect.Amount2));
                yield return ("Speed", nameof(LayerEffect.Amount3));
                break;
            case EffectKind.Feedback:
                yield return ("Decay", nameof(LayerEffect.Amount));
                yield return ("Zoom", nameof(LayerEffect.Amount2));
                yield return ("Spin deg", nameof(LayerEffect.Amount3));
                break;
        }
    }

    /// <summary>True when the effect paints through <see cref="LayerEffect.Tint"/>.</summary>
    public static bool UsesTint(EffectKind k) => k == EffectKind.Colorize;

    /// <summary>
    /// True when the effect's first knob is a choice between two axes rather than
    /// a magnitude, so a 0..1 slider would be the wrong control.
    /// </summary>
    public static bool UsesAxisSelector(EffectKind k) => k == EffectKind.Mirror;
}

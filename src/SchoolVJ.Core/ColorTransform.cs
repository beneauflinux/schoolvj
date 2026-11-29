using System.Text.Json.Serialization;

namespace SchoolVJ.Core;

/// <summary>
/// Colour of a source. Stored as an RGB base plus animated hue / saturation /
/// brightness / alpha. The RGB->HSV->RGB round trip lives in the shader, so the
/// operator can hue-shift a whole group without touching the underlying colour.
/// </summary>
public sealed class ColorParam
{
    /// <summary>Base colour, components 0..1.</summary>
    public float[] Rgb { get; set; } = { 1f, 1f, 1f };
    /// <summary>Hue rotation in degrees, applied on top of <see cref="Rgb"/>.</summary>
    public AnimatedParam Hue { get; set; } = new(0f, -180f, 180f);
    public AnimatedParam Saturation { get; set; } = new(1f, 0f, 2f);
    public AnimatedParam Brightness { get; set; } = new(1f, 0f, 4f);
    public AnimatedParam Alpha { get; set; } = new(1f, 0f, 1f);

    public void SetRgb(float r, float g, float b) { Rgb = new[] { r, g, b }; }

    [JsonIgnore]
    public float R => Rgb.Length > 0 ? Rgb[0] : 1f;
    [JsonIgnore]
    public float G => Rgb.Length > 1 ? Rgb[1] : 1f;
    [JsonIgnore]
    public float B => Rgb.Length > 2 ? Rgb[2] : 1f;

    public ColorParam Clone() => new()
    {
        Rgb = (float[])Rgb.Clone(),
        Hue = Hue.Clone(),
        Saturation = Saturation.Clone(),
        Brightness = Brightness.Clone(),
        Alpha = Alpha.Clone(),
    };

    public static ColorParam Rgb255(int r, int g, int b) => new()
    {
        Rgb = new[] { r / 255f, g / 255f, b / 255f },
    };
}

/// <summary>
/// Position / rotation / scale of a layer, all animatable.
/// X and Y are in frame-height units, so a value of 0.5 moves half a screen height.
/// </summary>
/// <remarks>
/// There is deliberately no skew here. A skew needs its own term in the
/// generators' vertex maths; a field that no shader reads is a control that
/// looks real and does nothing, so skew waits until it can be implemented
/// end to end - vertex maths, panel slider and all - rather than shipping as a
/// field that only ever writes itself into the project file.
/// </remarks>
public sealed class Transform2D
{
    public AnimatedParam X { get; set; } = new(0f, -4f, 4f);
    public AnimatedParam Y { get; set; } = new(0f, -4f, 4f);
    public AnimatedParam RotationDeg { get; set; } = new(0f, -100000f, 100000f);
    public AnimatedParam ScaleX { get; set; } = new(1f, -20f, 20f);
    public AnimatedParam ScaleY { get; set; } = new(1f, -20f, 20f);

    public Transform2D Clone() => new()
    {
        X = X.Clone(),
        Y = Y.Clone(),
        RotationDeg = RotationDeg.Clone(),
        ScaleX = ScaleX.Clone(),
        ScaleY = ScaleY.Clone(),
    };
}

using SchoolVJ.Engine;

namespace SchoolVJ.Tests;

/// <summary>
/// The float RGBA to 8-bit BGRA conversion the preview read-back is built on.
/// </summary>
/// <remarks>
/// <para><b>Why this is a test and not a code review point.</b> The conversion is four
/// lines, and every one of them is correct on its own: divide the colour out by alpha,
/// then scale to 0..255. Alpha arrives on a 0..1 scale, so it is the one channel that
/// also needs the 255 - and omitting it produces no error anywhere. Rounding a 0..1
/// value with a 0..255 clamp gives 0 or 1, so a frame that is fully opaque in the render
/// target arrives with alpha byte 1 and the operator looks at a black rectangle.</para>
///
/// <para><b>Why the failure is so well hidden.</b> Every other part of the preview still
/// works, so nothing complains: the engine renders the preview, counts the frames, logs
/// a preview frame rate, hands the buffer over, the UI writes it into its bitmap and
/// marks it dirty. The picture is produced, published and blitted. It is simply 99.6%
/// transparent, on a black border, which looks exactly like a preview that is not
/// being drawn at all.</para>
///
/// <para><b>Why the assertions are on exact bytes.</b> These conversions are where a
/// scale error hides, and a tolerance would hide it. An opaque pixel has to be alpha
/// 255; anything less is a bug with a small symptom that a human reads as "it is a bit
/// dim" rather than "it is wrong".</para>
/// </remarks>
public sealed class PreviewPixelTests
{
    /// <summary>An opaque mid-grey, the pixel a working preview is mostly made of.</summary>
    private const float Grey = 0.5f;

    [Fact]
    public void A_pixel_written_opaque_is_fully_opaque_in_the_byte()
    {
        // The bug: alpha 1.0 rounded as if it were already 0..255 gives 1, and the
        // preview is then 1/255 opaque everywhere the show is at full brightness.
        var px = Convert(0.2f, 0.2f, 0.2f, 1.0f);

        Assert.Equal(255, px[3]);
    }

    [Fact]
    public void Every_alpha_on_the_unit_scale_reaches_the_full_byte_range()
    {
        // A transparent frame must not come out opaque, and a half-opaque one must not
        // come out invisible. Both ends are checked because the same single mistake
        // breaks both in opposite directions.
        Assert.Equal(0, Convert(0, 0, 0, 0.0f)[3]);
        Assert.Equal(128, Convert(0, 0, 0, 0.5f)[3]);
        Assert.Equal(255, Convert(0, 0, 0, 1.0f)[3]);
    }

    [Fact]
    public void A_transparent_pixel_writes_no_colour()
    {
        // Premultiplied colour is already zero where alpha is zero, but a non-zero
        // value must not be divided into a saturated colour by the guard.
        var px = Convert(Grey, Grey, Grey, 0.0f);

        Assert.Equal(0, px[3]);
        Assert.Equal(0, px[0]);
        Assert.Equal(0, px[1]);
        Assert.Equal(0, px[2]);
    }

    [Fact]
    public void Premultiplied_colour_comes_back_out_as_straight_colour()
    {
        // A beam core is premultiplied: red at half strength over half-transparent
        // background is stored as (0.5, 0, 0) with alpha 0.5. Straight alpha is what
        // WPF composites with, so the red must come back as 1.0 - the full-strength
        // red the generator asked for - at half opacity, not as a dark red.
        var px = Convert(0.5f, 0f, 0f, 0.5f);

        Assert.Equal(0, px[0]);   // blue
        Assert.Equal(0, px[1]);   // green
        Assert.Equal(255, px[2]); // red, recovered from the premultiply
        Assert.Equal(128, px[3]);
    }

    [Fact]
    public void A_fully_opaque_pixel_passes_its_colour_through_unchanged()
    {
        // Nothing to undo at alpha 1, so the colour is the generator's own. Written
        // BGRA: the 0.75 blue is first and the 0.25 red is third.
        var px = Convert(0.25f, 0.5f, 0.75f, 1.0f);

        Assert.Equal(191, px[0]); // 0.75 blue  * 255
        Assert.Equal(128, px[1]); // 0.50 green * 255
        Assert.Equal(64, px[2]);  // 0.25 red   * 255
        Assert.Equal(255, px[3]);
    }

    [Fact]
    public void Colour_is_written_in_bgra_order()
    {
        // The array is handed to WriteableBitmap as Bgra32, so a transposed pair would
        // be a show that came out with its channels swapped - which for a coloured
        // light show is silent, and for a status-coloured preview is a red/green swap
        // nobody would think to look for.
        var px = Convert(1.0f, 0.0f, 0.0f, 1.0f);

        Assert.Equal(0, px[0]);   // blue first
        Assert.Equal(0, px[1]);   // green second
        Assert.Equal(255, px[2]); // red third
    }

    [Fact]
    public void Out_of_range_alpha_is_clamped_rather_than_producing_a_wrapped_byte()
    {
        // A half-float target can hold values outside 0..1, and a cast of a negative
        // float to byte wraps rather than saturates.
        Assert.Equal(255, Convert(1f, 1f, 1f, 4.0f)[3]);
        Assert.Equal(0, Convert(0, 0, 0, -2.0f)[3]);
    }

    [Fact]
    public void A_pixel_written_at_an_offset_leaves_its_neighbours_alone()
    {
        // The conversion writes four bytes in place, straight into the mapped frame.
        // An off-by-one here would smear the last pixel of every row into the first
        // pixel of the next, and would leave the row's final pixel unwritten.
        var bgra = new byte[12];
        ShowEngine.WriteStraightPixel(1f, 0f, 0f, 1f, bgra, 4);

        // Bytes 0..3 are the pixel before, untouched.
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, bgra[..4]);
        // Bytes 4..7 are opaque red.
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, bgra[4..8]);
        // Bytes 8..11 are the pixel after, untouched.
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, bgra[8..12]);
    }

    /// <summary>Runs the production conversion and returns the four bytes it wrote.</summary>
    private static byte[] Convert(float r, float g, float b, float a)
    {
        var bgra = new byte[4];
        ShowEngine.WriteStraightPixel(r, g, b, a, bgra, 0);
        return bgra;
    }
}

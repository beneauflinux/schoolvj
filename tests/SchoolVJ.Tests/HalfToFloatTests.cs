using SchoolVJ.Engine;

namespace SchoolVJ.Tests;

/// <summary>
/// <c>HalfToFloat</c> converts the R16G16B16A16 preview target back to 8-bit for
/// WPF. It handles subnormals, infinities and NaN by hand, so it gets tested
/// against every value the standard library can express rather than a happy path.
/// </summary>
public class HalfToFloatTests
{
    /// <summary>Encodes a float to IEEE 754 half precision exactly as the GPU would.</summary>
    private static ushort ToHalf(float value)
    {
        uint bits = BitConverter.SingleToUInt32Bits(value);
        uint sign = (bits >> 16) & 0x8000u;
        int exponent = (int)((bits >> 23) & 0xFF) - 127 + 15;
        uint mantissa = bits & 0x007FFFFFu;

        if (exponent >= 0x1F)                                   // inf or NaN
            return (ushort)(sign | 0x7C00u | (mantissa != 0 ? 0x0200u : 0u));
        if (exponent <= 0)                                      // subnormal or zero
        {
            if (exponent < -10) return (ushort)sign;            // underflow to zero
            mantissa |= 0x00800000u;
            int shift = 14 - exponent;
            return (ushort)(sign | (mantissa >> shift));
        }
        return (ushort)(sign | ((uint)exponent << 10) | (mantissa >> 13));
    }

    [Fact]
    public void Zero_and_negative_zero()
    {
        Assert.Equal(0f, ShowEngine.HalfToFloat(0x0000));
        Assert.Equal(0f, ShowEngine.HalfToFloat(0x8000));
        Assert.True(float.IsNegative(ShowEngine.HalfToFloat(0x8000)));
    }

    [Fact]
    public void One()
    {
        Assert.Equal(1f, ShowEngine.HalfToFloat(0x3C00), 6);
    }

    [Theory]
    [InlineData(0.5f)]
    [InlineData(2f)]
    [InlineData(0.1f)]
    [InlineData(255f)]
    [InlineData(1024f)]
    [InlineData(-3.5f)]
    public void Normals_round_trip(float value)
    {
        Assert.Equal(value, ShowEngine.HalfToFloat(ToHalf(value)), MathF.Abs(value) * 0.001f + 1e-5f);
    }

    [Fact]
    public void Infinities()
    {
        Assert.True(float.IsPositiveInfinity(ShowEngine.HalfToFloat(0x7C00)));
        Assert.True(float.IsNegativeInfinity(ShowEngine.HalfToFloat(0xFC00)));
    }

    [Fact]
    public void NaNs()
    {
        Assert.True(float.IsNaN(ShowEngine.HalfToFloat(0x7E00)));
        Assert.True(float.IsNaN(ShowEngine.HalfToFloat(0xFE00)));
    }

    [Fact]
    public void Subnormals_are_renormalised_not_lost()
    {
        // The smallest positive half is 2^-24; a naive shift-based conversion
        // returns 0 for these, which would show up as a black preview edge.
        float smallest = ShowEngine.HalfToFloat(0x0001);
        Assert.True(smallest > 0f, "smallest subnormal must not collapse to zero");
        Assert.Equal(MathF.Pow(2, -24), smallest, 8);

        // 0x03FF is the largest subnormal: just below the smallest normal.
        float largest = ShowEngine.HalfToFloat(0x03FF);
        Assert.Equal(MathF.Pow(2, -14) * (1f - MathF.Pow(2, -10)), largest, 8);
    }

    [Fact]
    public void The_normal_boundary_is_continuous()
    {
        // 0x03FF (largest subnormal) and 0x0400 (smallest normal) must be adjacent
        // in value, otherwise the preview shows a seam at very low brightness.
        float below = ShowEngine.HalfToFloat(0x03FF);
        float above = ShowEngine.HalfToFloat(0x0400);
        Assert.Equal(MathF.Pow(2, -14), above, 8);
        Assert.True(above > below);
        Assert.True((above - below) / above < 0.001f);
    }

    [Fact]
    public void Every_bit_pattern_produces_a_finite_float_except_the_named_ones()
    {
        // The preview loop runs this over every pixel of every frame, so a crash or
        // a NaN leaking into the bitmap is a real failure. Sweep the whole space.
        for (int bits = 0; bits <= 0xFFFF; bits++)
        {
            float v = ShowEngine.HalfToFloat((ushort)bits);
            bool expectNan = (bits & 0x7C00) == 0x7C00 && (bits & 0x03FF) != 0;
            bool expectInf = (bits & 0x7C00) == 0x7C00 && (bits & 0x03FF) == 0;

            if (expectNan) Assert.True(float.IsNaN(v), $"0x{bits:X4} should be NaN");
            else if (expectInf) Assert.True(float.IsInfinity(v), $"0x{bits:X4} should be infinite");
            else Assert.True(float.IsFinite(v), $"0x{bits:X4} produced {v}");
        }
    }

    [Fact]
    public void Sign_is_preserved_across_the_range()
    {
        for (int bits = 0; bits <= 0x7FFF; bits++)
        {
            float positive = ShowEngine.HalfToFloat((ushort)bits);
            float negative = ShowEngine.HalfToFloat((ushort)(bits | 0x8000));
            Assert.Equal(MathF.Abs(positive), MathF.Abs(negative), 6);
            if (positive > 0f) Assert.True(negative < 0f, $"0x{bits:X4} lost its sign");
        }
    }

    [Fact]
    public void Monotonic_across_the_positive_range()
    {
        float previous = -1f;
        for (int bits = 0; bits <= 0x7BFF; bits++)   // stop before the inf/NaN block
        {
            float v = ShowEngine.HalfToFloat((ushort)bits);
            Assert.True(v >= previous, $"0x{bits:X4} = {v} went backwards from {previous}");
            previous = v;
        }
    }
}

using System.IO.Compression;

/// <summary>
/// Writes the known-pattern images the media checks are measured against.
/// </summary>
/// <remarks>
/// <para>
/// Written out by hand rather than using <c>System.Drawing</c> or WPF's encoders because
/// the point of these images is that their contents are known to the pixel and known
/// without running any other program. An encoder that was itself misconfigured would
/// produce a self-consistent but wrong picture, and the check would then confirm the
/// bug. PNG is small enough to emit directly: the only two things needed are a CRC32 for
/// the chunk headers and a deflate stream, and .NET has both.
/// </para>
/// <para>
/// The images are deliberately not photographs. A clip has to be checked for the four
/// things that can go wrong between a file on disk and a pixel on a wall: it can decode
/// with its channels swapped, its rows sheared, its aspect ratio wrong, or its rectangle
/// in the atlas off by one. Each of those has a distinctive, checkable signature, and a
/// smooth photographic gradient hides all four.
/// </para>
/// </remarks>
internal static class TestImage
{
    /// <summary>
    /// A 2x2 grid of primaries in a wide frame: top-left red, top-right green,
    /// bottom-left blue, bottom-right white, with black 4-px bars down the middle.
    ///
    /// <para>
    /// Wide (2:1) on purpose, so it does not match the 16:9 test frame and the three fit
    /// modes have to disagree: fitting letterboxes top and bottom, covering crops the
    /// sides, stretching distorts. A square image would make two of the three no-ops.
    /// </para>
    ///
    /// <para>
    /// The black cross is a feature, not decoration. It gives a hard edge in every
    /// direction at a known place, which is what sharpen is measured on, and it makes an
    /// off-by-one in the atlas rectangle visible as a colour from the wrong quadrant
    /// rather than as a slightly wrong brightness.
    /// </para>
    /// </summary>
    public static void WriteQuadrants(string path, int width, int height)
    {
        int midX = width / 2, midY = height / 2, bar = 4;
        var rgb = new byte[width * height * 3];

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                (byte r, byte g, byte b) =
                    Math.Abs(x - midX) <= bar / 2 || Math.Abs(y - midY) <= bar / 2 ? ((byte)0, (byte)0, (byte)0)
                    : x < midX && y < midY ? ((byte)255, (byte)0, (byte)0)
                    : x >= midX && y < midY ? ((byte)0, (byte)255, (byte)0)
                    : x < midX ? ((byte)0, (byte)0, (byte)255)
                    : ((byte)255, (byte)255, (byte)255);

                int i = (y * width + x) * 3;
                rgb[i] = r;
                rgb[i + 1] = g;
                rgb[i + 2] = b;
            }
        }

        WriteRgbPng(path, width, height, rgb);
    }

    /// <summary>
    /// Vertical bars of alternating black and white, square, 8 px wide.
    ///
    /// <para>
    /// Used for the sharpen measurement and for the two-clips-at-once check. A bar
    /// pattern has more edge per pixel than anything else short of noise, so a Sobel
    /// kernel has something to find; and because it is 1:1 it behaves differently from
    /// the quadrant image under every fit mode, so a rectangle mapping error in one shows
    /// up as a difference between the two.
    /// </para>
    /// </summary>
    public static void WriteBars(string path, int size, int barWidth = 8)
    {
        var rgb = new byte[size * size * 3];

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                byte v = (x / barWidth) % 2 == 0 ? (byte)255 : (byte)0;
                int i = (y * size + x) * 3;
                rgb[i] = v;
                rgb[i + 1] = v;
                rgb[i + 2] = v;
            }
        }

        WriteRgbPng(path, size, size, rgb);
    }

    /// <summary>A file that is definitely not a media file, for the failure path.</summary>
    public static void WriteNotMedia(string path) =>
        File.WriteAllText(path, "This is a text file. If any part of the renderer claims it is a clip,\r\n"
                               + "then something is decoding a header it should have rejected.\r\n");

    // ---------------------------------------------------------------- PNG ----

    private static void WriteRgbPng(string path, int width, int height, byte[] rgb)
    {
        // Raw scanlines: one filter byte (0 = none) then the row. Filtering is not used
        // because these images compress to almost nothing either way and a fixed
        // layout means the encoder has no state that could be wrong.
        var raw = new byte[height * (1 + width * 3)];
        for (int y = 0; y < height; y++)
        {
            int dst = y * (1 + width * 3);
            raw[dst] = 0;
            Array.Copy(rgb, y * width * 3, raw, dst + 1, width * 3);
        }

        // ZLibStream writes the two-byte zlib header and the trailing Adler-32 itself,
        // so the output is a complete zlib stream and not bare deflate.
        byte[] idat;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                z.Write(raw, 0, raw.Length);
            }

            idat = ms.ToArray();
        }

        using var file = new FileStream(path, FileMode.Create, FileAccess.Write);
        file.Write(PngSignature, 0, PngSignature.Length);

        // IHDR: 8 bits per channel, truecolour (type 2), no interlacing.
        var ihdr = new byte[13];
        WriteBe(ihdr, 0, width);
        WriteBe(ihdr, 4, height);
        ihdr[8] = 8;
        ihdr[9] = 2;
        WriteChunk(file, "IHDR", ihdr);
        WriteChunk(file, "IDAT", idat);
        WriteChunk(file, "IEND", Array.Empty<byte>());
    }

    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        WriteBe(len, 0, data.Length);
        s.Write(len);

        var body = new byte[4 + data.Length];
        for (int i = 0; i < 4; i++) body[i] = (byte)type[i];
        Array.Copy(data, 0, body, 4, data.Length);
        s.Write(body, 0, body.Length);

        Span<byte> crc = stackalloc byte[4];
        WriteBe(crc, 0, unchecked((int)Crc32(body)));
        s.Write(crc);
    }

    private static void WriteBe(Span<byte> dst, int at, int value)
    {
        dst[at] = (byte)(value >> 24);
        dst[at + 1] = (byte)(value >> 16);
        dst[at + 2] = (byte)(value >> 8);
        dst[at + 3] = (byte)value;
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }

        return table;
    }

    private static uint Crc32(byte[] data)
    {
        uint c = 0xFFFFFFFFu;
        foreach (byte b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }
}

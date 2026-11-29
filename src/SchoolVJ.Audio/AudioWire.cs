using System.Text;

namespace SchoolVJ.Audio;

/// <summary>What a message off the wire turned out to be.</summary>
public enum AudioMessageKind
{
    /// <summary>A sentence about what the host managed to do. Sent first, once.</summary>
    Status,

    /// <summary>One analysis, with the bands and the spectrum.</summary>
    Levels,
}

/// <summary>One message, whichever kind it was.</summary>
/// <param name="Kind">Which of the two shapes <c>Payload</c> holds.</param>
/// <param name="Text">The sentence, for <see cref="AudioMessageKind.Status"/>.</param>
/// <param name="Sequence">Counts up from 1, for <see cref="AudioMessageKind.Levels"/>.</param>
/// <param name="Snapshot">The analysis, for <see cref="AudioMessageKind.Levels"/>.</param>
public readonly record struct AudioMessage(
    AudioMessageKind Kind,
    string Text,
    long Sequence,
    AudioSnapshot Snapshot)
{
    public static AudioMessage Status(string text) =>
        new(AudioMessageKind.Status, text, 0, AudioSnapshot.Empty);
}

/// <summary>
/// The format the audio host and the renderer use to talk to each other.
/// </summary>
/// <remarks>
/// <para><b>Why there is a wire at all.</b> WASAPI capture runs in its own process, and
/// that is not a precaution - it is the only arrangement that survives a driver fault.
/// An access violation inside <c>AUDIOSES.dll</c> cannot be caught, cannot be handled,
/// cannot be survived: on a machine with a broken endpoint stack it takes the whole
/// process with it, and a process that is the render thread is the show. Put the capture
/// somewhere expendable and the worst it can do is stop making noise, which is a line in
/// a log and a panel that says so.</para>
///
/// <para><b>Why length-prefixed messages and not a fixed frame size.</b> The two kinds
/// have nothing the same size - one is a sentence, the other is a thousand floats - and a
/// reader that had to guess where a message ended would eventually guess wrong on a
/// partially-received one. Every message carries its own length, so a reader that reads
/// one message never has to think about the next.</para>
///
/// <para><b>Why little-endian and fixed-width.</b> <see cref="BinaryWriter"/> is not used
/// for the numbers, because its string encoding is length-prefixed in a way that would put
/// a seventh bit into the middle of this format. The layout is written out by hand and
/// read back by hand, and <see cref="Version"/> exists so that a host and a renderer built
/// from different commits refuse each other with a sentence instead of reading garbage as
/// levels.</para>
/// </remarks>
public static class AudioWire
{
    /// <summary>Bumped whenever the layout below changes incompatibly.</summary>
    /// <remarks>
    /// 2 added the three tempo numbers. They ride in the fixed part of a levels message,
    /// so a version 1 reader would read the bin count where the tempo starts and refuse
    /// the message - which is exactly what the version check is for, and why the bump is
    /// not optional.
    /// </remarks>
    public const int Version = 2;

    private const byte KindStatus = 1;
    private const byte KindLevels = 2;

    /// <summary>Header plus the largest spectrum a 48 kHz window produces, rounded up.</summary>
    private const int MaxPayload = 8192;

    /// <summary>
    /// One writer thread per process, so one scratch buffer per thread is enough and no
    /// message ever allocates.
    /// </summary>
    [ThreadStatic]
    private static byte[]? _scratch;

    /// <summary>Tells the renderer what the host managed to do, in one sentence.</summary>
    /// <param name="stream">The pipe, already open.</param>
    /// <param name="text">What happened. Short enough for the log and the panel alike.</param>
    public static void WriteStatus(Stream stream, string text)
    {
        var payload = _scratch ??= new byte[MaxPayload];
        payload[0] = KindStatus;

        // Truncated by bytes, not by characters, and only on a boundary that does not
        // split a UTF-8 sequence. Cutting at a character count would overflow a byte for
        // anything over 255 characters, and cutting at a byte count without checking would
        // leave half a character at the end - which the reader decodes as a replacement
        // character, so a device name in the log comes out mangled. The tail of a sentence
        // is the part nobody reads; the start of a mangled one is.
        const int Room = 1024;
        var bytes = Encoding.UTF8.GetBytes(text);
        int length = Math.Min(bytes.Length, Room);
        // The length check matters: when nothing was cut there is no bytes[length] to look
        // at, and walking off the end of an array to ask that is the whole bug.
        while (length > 0 && length < bytes.Length && (bytes[length] & 0xC0) == 0x80) length--;

        BitConverter.TryWriteBytes(payload.AsSpan(1, 2), (ushort)length);
        Buffer.BlockCopy(bytes, 0, payload, 3, length);

        WriteMessage(stream, payload, 3 + length);
    }

    /// <summary>Sends one analysis to the renderer.</summary>
    /// <param name="stream">The pipe, already open.</param>
    /// <param name="sequence">Counts up from 1, so a gap is detectable.</param>
    /// <param name="snapshot">The analysis to send.</param>
    public static void WriteSnapshot(Stream stream, long sequence, AudioSnapshot snapshot)
    {
        var payload = _scratch ??= new byte[MaxPayload];
        int p = 0;

        payload[p++] = KindLevels;
        BitConverter.TryWriteBytes(payload.AsSpan(p, 4), Version); p += 4;
        BitConverter.TryWriteBytes(payload.AsSpan(p, 8), sequence); p += 8;
        BitConverter.TryWriteBytes(payload.AsSpan(p, 4), snapshot.SampleRate); p += 4;

        Write(payload, ref p, (float)snapshot.Level.Level);
        Write(payload, ref p, (float)snapshot.Level.Rms);
        Write(payload, ref p, (float)snapshot.Level.Peak);
        Write(payload, ref p, (float)snapshot.Bass);
        Write(payload, ref p, (float)snapshot.Mid);
        Write(payload, ref p, (float)snapshot.Treble);

        // The tempo travels with the levels rather than on a message of its own. It is
        // three floats, it is meaningless without the analysis it came from, and a second
        // message kind would be a second cadence to reason about for no gain.
        Write(payload, ref p, (float)snapshot.Bpm);
        Write(payload, ref p, (float)snapshot.BeatPhase);
        Write(payload, ref p, (float)snapshot.BeatConfidence);

        var spectrum = snapshot.Spectrum;
        int count = Math.Min(spectrum.Count, (MaxPayload - p - 4) / 4);
        BitConverter.TryWriteBytes(payload.AsSpan(p, 4), count); p += 4;
        for (int i = 0; i < count; i++)
        {
            BitConverter.TryWriteBytes(payload.AsSpan(p, 4), spectrum[i]); p += 4;
        }

        WriteMessage(stream, payload, p);
    }

    /// <summary>
    /// Reads one message, blocking until it arrives or the stream ends.
    /// </summary>
    /// <remarks>
    /// Returns false on a clean end of stream, which is how a host that has exited looks
    /// from this end. A protocol violation also returns false rather than throwing,
    /// because the only sane response to one is the same: stop listening and say the host
    /// stopped, which is a state the caller already has to handle.</remarks>
    public static bool TryRead(Stream stream, out AudioMessage message)
    {
        message = default;

        Span<byte> header = stackalloc byte[4];
        if (!ReadExactly(stream, header)) return false;

        int length = BitConverter.ToInt32(header);
        if (length < 1 || length > MaxPayload) return false;

        var payload = new byte[length];
        if (!ReadExactly(stream, payload)) return false;

        byte kind = payload[0];
        if (kind == KindStatus)
        {
            if (length < 3) return false;
            int textLength = BitConverter.ToUInt16(payload, 1);
            if (3 + textLength > length) return false;
            message = AudioMessage.Status(Encoding.UTF8.GetString(payload, 3, textLength));
            return true;
        }

        if (kind != KindLevels) return false;

        // 1 kind + 4 version + 8 sequence + 4 rate + 9 floats + 4 count = 57, then the bins.
        const int Fixed = 1 + 4 + 8 + 4 + 9 * 4 + 4;
        if (length < Fixed) return false;
        if (BitConverter.ToInt32(payload, 1) != Version) return false;

        int p = 1 + 4;
        long sequence = BitConverter.ToInt64(payload, p); p += 8;
        int sampleRate = BitConverter.ToInt32(payload, p); p += 4;

        float level = BitConverter.ToSingle(payload, p); p += 4;
        float rms = BitConverter.ToSingle(payload, p); p += 4;
        float peak = BitConverter.ToSingle(payload, p); p += 4;
        float bass = BitConverter.ToSingle(payload, p); p += 4;
        float mid = BitConverter.ToSingle(payload, p); p += 4;
        float treble = BitConverter.ToSingle(payload, p); p += 4;
        float bpm = BitConverter.ToSingle(payload, p); p += 4;
        float beatPhase = BitConverter.ToSingle(payload, p); p += 4;
        float beatConfidence = BitConverter.ToSingle(payload, p); p += 4;

        int count = BitConverter.ToInt32(payload, p); p += 4;
        if (count < 0 || p + count * 4 != length) return false;

        var spectrum = new float[count];
        for (int i = 0; i < count; i++)
        {
            spectrum[i] = BitConverter.ToSingle(payload, p);
            p += 4;
        }

        message = new AudioMessage(
            AudioMessageKind.Levels,
            "",
            sequence,
            new AudioSnapshot(
                new AudioLevel(level, rms, peak), bass, mid, treble, spectrum, sampleRate,
                bpm, beatPhase, beatConfidence));
        return true;
    }

    private static void Write(byte[] payload, ref int p, float value)
    {
        BitConverter.TryWriteBytes(payload.AsSpan(p, 4), value);
        p += 4;
    }

    private static void WriteMessage(Stream stream, byte[] payload, int length)
    {
        Span<byte> header = stackalloc byte[4];
        BitConverter.TryWriteBytes(header, length);
        stream.Write(header);
        stream.Write(payload, 0, length);
        stream.Flush();
    }

    /// <summary>
    /// Reads exactly <paramref name="count"/> bytes or reports that there are not that many.
    /// </summary>
    /// <remarks>
    /// A single <see cref="Stream.Read(byte[],int,int)"/> is not enough on a pipe. A
    /// 4 KB write arrives as whatever the kernel felt like delivering, so a reader that
    /// trusted one call would read a message that was two-thirds there and call it a
    /// short read, then stop listening to a stream that was working perfectly. Looping
    /// until the count is met or the stream genuinely ends is the whole difference.</remarks>
    private static bool ReadExactly(Stream stream, Span<byte> buffer)
    {
        int done = 0;
        while (done < buffer.Length)
        {
            int n = stream.Read(buffer[done..]);
            if (n <= 0) return false;
            done += n;
        }
        return true;
    }
}
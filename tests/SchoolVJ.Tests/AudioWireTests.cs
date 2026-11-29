using SchoolVJ.Audio;

namespace SchoolVJ.Tests;

/// <summary>
/// The wire format's own tests.
///
/// </summary>
/// <remarks>
/// <para><b>Why the protocol needs this kind of test more than most code.</b> Its two
/// halves are separate processes that ship separately, and the only thing keeping them
/// honest is this layout. A field that moves is not a compile error on either side - it is
/// a renderer that reads a level of <c>0.0007</c> and reports a fault nobody can see. So
/// every field is round-tripped, and the malformed cases are tested too, because the
/// reader's behaviour on a short or corrupt message is the difference between "audio
/// stopped" and a hang.</para>
///
/// <para><b>Why a <see cref="MemoryStream"/> is enough here.</b> The one thing a pipe does
/// that a memory stream does not is deliver a write in pieces, and that case is tested
/// directly against a stream that returns one byte per <c>Read</c> - which is a far harsher
/// reader than a real pipe ever is.</para>
/// </remarks>
public sealed class AudioWireTests
{
    private static AudioSnapshot Sample(int bins = 1025, int rate = 48000) =>
        new(
            new AudioLevel(0.8125, 0.5, 0.9375),
            Bass: 0.75, Mid: 0.25, Treble: 0.0625,
            Spectrum: Enumerable.Range(0, bins).Select(i => (float)i / bins).ToArray(),
            SampleRate: rate,
            Bpm: 127.5,
            BeatPhase: 0.625,
            BeatConfidence: 0.875);

    private static (MemoryStream, MemoryStream) Pipe()
    {
        // One buffer, two cursors. A MemoryStream leaves its position at the end of what
        // was written, so every read below goes through ReadBack to rewind first - which
        // is the one thing a real pipe does for free and a memory stream does not.
        var buffer = new MemoryStream();
        return (buffer, buffer);
    }

    private static bool ReadBack(MemoryStream stream, out AudioMessage message)
    {
        stream.Position = 0;
        return AudioWire.TryRead(stream, out message);
    }

    [Fact]
    public void Snapshot_survives_the_round_trip()
    {
        var (write, read) = Pipe();
        AudioWire.WriteSnapshot(write, 42, Sample());

        Assert.True(ReadBack(read, out var message));
        Assert.Equal(AudioMessageKind.Levels, message.Kind);
        Assert.Equal(42, message.Sequence);

        var got = message.Snapshot;
        Assert.Equal(0.8125f, got.Level.Level, 5);
        Assert.Equal(0.5f, got.Level.Rms, 5);
        Assert.Equal(0.9375f, got.Level.Peak, 5);
        Assert.Equal(0.75f, got.Bass, 5);
        Assert.Equal(0.25f, got.Mid, 5);
        Assert.Equal(0.0625f, got.Treble, 5);
        Assert.Equal(48000, got.SampleRate);
        Assert.Equal(1025, got.Spectrum.Count);

        // The tempo rides with the levels, and a version 2 reader that ignored these
        // would show the meters moving to a beat that never arrives: the flash would be
        // missing while everything else looked alive.
        Assert.Equal(127.5f, (float)got.Bpm, 4);
        Assert.Equal(0.625f, (float)got.BeatPhase, 5);
        Assert.Equal(0.875f, (float)got.BeatConfidence, 5);

        // Every bin, not just the count: a shuffle that preserved the length would pass
        // a count check and put a bass note on a hi-hat bar.
        for (int i = 0; i < 1025; i++)
        {
            Assert.Equal((float)i / 1025f, got.Spectrum[i], 6);
        }
    }

    [Fact]
    public void Status_survives_the_round_trip()
    {
        var (write, read) = Pipe();
        AudioWire.WriteStatus(write, "listening to Lautsprecher (Realtek(R) Audio)");

        Assert.True(ReadBack(read, out var message));
        Assert.Equal(AudioMessageKind.Status, message.Kind);
        Assert.Equal("listening to Lautsprecher (Realtek(R) Audio)", message.Text);
    }

    [Fact]
    public void Messages_arrive_in_the_order_they_were_written()
    {
        // The host's contract is "one status, then levels forever". If the reader could
        // reorder or drop one, a level would silently belong to the wrong moment.
        var (write, read) = Pipe();
        AudioWire.WriteStatus(write, "listening to test");
        for (int i = 1; i <= 20; i++) AudioWire.WriteSnapshot(write, i, Sample());

        Assert.True(ReadBack(read, out var first));
        Assert.Equal(AudioMessageKind.Status, first.Kind);

        // From here the reader keeps its own position, which is the property that matters:
        // a reader that rewound between messages would show the same message forever and
        // the renderer's sequence counter would never move.
        for (int i = 1; i <= 20; i++)
        {
            Assert.True(AudioWire.TryRead(read, out var m));
            Assert.Equal(i, m.Sequence);
        }
    }

    [Fact]
    public void A_status_longer_than_the_cap_is_truncated_rather_than_overflowing()
    {
        // The scratch buffer is one fixed size. A long reason - a driver error string, a
        // device name somebody typed - must not be able to write past it.
        var (write, read) = Pipe();
        var reason = new string('x', 5000);
        AudioWire.WriteStatus(write, reason);

        Assert.True(ReadBack(read, out var message));
        Assert.Equal(1024, message.Text.Length);
    }

    [Fact]
    public void Non_ascii_in_a_status_is_not_mangled()
    {
        var (write, read) = Pipe();
        AudioWire.WriteStatus(write, "Kopfhörer (JBL Xtreme) [NotPresent]");

        Assert.True(ReadBack(read, out var message));
        Assert.Equal("Kopfhörer (JBL Xtreme) [NotPresent]", message.Text);
    }

    [Fact]
    public void An_empty_stream_reads_as_the_end_rather_than_as_a_message()
    {
        // This is how a host that exited looks from the renderer's side, and it has to be
        // distinguishable from a malformed message only in the log, not by hanging.
        var (write, read) = Pipe();
        Assert.False(AudioWire.TryRead(read, out _));
    }

    [Fact]
    public void A_message_cut_off_mid_stream_reads_as_the_end()
    {
        var (write, read) = Pipe();
        AudioWire.WriteSnapshot(write, 1, Sample());

        var bytes = ((MemoryStream)write).ToArray();
        var truncated = new MemoryStream(bytes, 0, bytes.Length - 100);
        Assert.False(AudioWire.TryRead(truncated, out _));
    }

    [Fact]
    public void A_length_that_cannot_be_a_message_is_refused()
    {
        // Zero, negative, and larger than the format can produce. Any of these read as
        // corruption, and the reader's job is to stop rather than allocate.
        foreach (int bad in new[] { 0, -1, int.MinValue, 1 << 30 })
        {
            var stream = new MemoryStream();
            stream.Write(new byte[] { 1, 2, 3, 4 });
            stream.Position = 0;
            BitConverter.TryWriteBytes(stream.GetBuffer().AsSpan(0, 4), bad);

            Assert.False(AudioWire.TryRead(stream, out _));
        }
    }

    [Fact]
    public void A_message_from_a_different_protocol_version_is_refused()
    {
        // A host and a renderer built from different commits must refuse each other with a
        // sentence, not read each other's fields as levels.
        var (write, read) = Pipe();
        AudioWire.WriteSnapshot(write, 1, Sample());

        var bytes = ((MemoryStream)write).ToArray();
        BitConverter.TryWriteBytes(bytes.AsSpan(4 + 1, 4), AudioWire.Version + 1);

        Assert.False(AudioWire.TryRead(new MemoryStream(bytes), out _));
    }

    [Fact]
    public void A_snapshot_with_a_spectrum_that_does_not_fit_is_refused()
    {
        // The count is written by the writer and checked against the bytes that arrived,
        // so a corrupted count cannot make the reader walk off the end of the array.
        var (write, read) = Pipe();
        AudioWire.WriteSnapshot(write, 1, Sample(bins: 16));

        var bytes = ((MemoryStream)write).ToArray();
        var offset = 4 + 1 + 4 + 8 + 4 + 9 * 4;      // to the bin count
        BitConverter.TryWriteBytes(bytes.AsSpan(offset, 4), 9999);

        Assert.False(AudioWire.TryRead(new MemoryStream(bytes), out _));
    }

    [Fact]
    public void An_unknown_message_kind_is_refused()
    {
        var (write, read) = Pipe();
        AudioWire.WriteStatus(write, "hello");

        var bytes = ((MemoryStream)write).ToArray();
        bytes[4] = 99;

        Assert.False(AudioWire.TryRead(new MemoryStream(bytes), out _));
    }

    [Fact]
    public void A_reader_that_gets_one_byte_at_a_time_still_reads_the_whole_message()
    {
        // A pipe delivers whatever the kernel felt like. A reader that trusted a single
        // Read would call this a short message, stop listening to a stream that was
        // working perfectly, and report audio as dead while the host was fine.
        var (write, _) = Pipe();
        AudioWire.WriteSnapshot(write, 7, Sample(bins: 512));

        var bytes = ((MemoryStream)write).ToArray();
        using var trickle = new TrickleStream(bytes);

        Assert.True(AudioWire.TryRead(trickle, out var message));
        Assert.Equal(7, message.Sequence);
        Assert.Equal(512, message.Snapshot.Spectrum.Count);
    }

    [Fact]
    public void An_empty_spectrum_survives_the_round_trip()
    {
        // A snapshot with no bins is a legal one, and the reader must not confuse it with
        // a corrupt message.
        var (write, read) = Pipe();
        AudioWire.WriteSnapshot(write, 3, AudioSnapshot.Empty);

        Assert.True(ReadBack(read, out var message));
        Assert.Empty(message.Snapshot.Spectrum);
        Assert.Equal(3, message.Sequence);
    }

    /// <summary>A stream that never returns more than one byte per read.</summary>
    private sealed class TrickleStream : Stream
    {
        private readonly byte[] _data;
        private int _position;

        public TrickleStream(byte[] data) => _data = data;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _position; set => _position = (int)value; }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_position >= _data.Length) return 0;
            buffer[0] = _data[_position++];
            return 1;
        }

        public override long Seek(long offset, SeekOrigin origin) => _position = (int)offset;
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
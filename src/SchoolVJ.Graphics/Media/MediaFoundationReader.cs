using System.Runtime.InteropServices;
using Vortice.MediaFoundation;

namespace SchoolVJ.Graphics.Media;

/// <summary>
/// One published frame: BGRA, top row first, tightly packed.
///
/// </summary>
/// <remarks>
/// Immutable once published. The decoder hands over a new one and never touches the
/// old one, so the render thread can be reading a frame while the decoder is already
/// building the next - no copy, and no lock held across the copy.
/// </remarks>
public sealed class MediaFrame
{
    public MediaFrame(byte[] bgra, int width, int height, long timeUs, int frameNumber)
    {
        Bgra = bgra;
        Width = width;
        Height = height;
        TimeUs = timeUs;
        FrameNumber = frameNumber;
    }

    /// <summary>Tightly packed BGRA, top row first. <c>Width * Height * 4</c> bytes.</summary>
    public byte[] Bgra { get; }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Position within the clip, in 100 ns units, as Media Foundation reports it.</summary>
    public long TimeUs { get; }

    /// <summary>Monotonic decode count, so a caller can tell a new frame from the same one.</summary>
    public int FrameNumber { get; }
}

/// <summary>How far a reader has got, for the log and for the operator's status line.</summary>
public readonly record struct MediaReaderStatus(
    bool Opened,
    int Width,
    int Height,
    double DurationSeconds,
    double FrameRate,
    long FramesDecoded,
    string? Error);

/// <summary>
/// A Media Foundation source reader plus the one worker thread that drives it.
///
/// </summary>
/// <remarks>
/// <para><b>Why Media Foundation.</b> It is in the operating system, so MP4, MOV, PNG,
/// JPG and animated GIF all decode with nothing bundled next to the binary - which
/// matters for a tool that is meant to be dropped onto a school machine and run. It
/// also means the decoder Windows picked is a decoder the machine actually has, the
/// hardware one included where one exists.</para>
///
/// <para><b>Why a worker thread.</b> A synchronous <c>ReadSample</c> blocks until the
/// demuxer has a frame. Calling it on the render thread would put a video decode in
/// the middle of the projector output, and the symptom would be a show that stutters
/// every time it reaches a shot cut. The worker decodes ahead and publishes the
/// newest finished frame; the render thread takes whatever is there and never waits
/// for a frame that is not ready.</para>
///
/// <para><b>Position.</b> The worker does not run on a clock of its own. It is told
/// which timestamp the show wants showing and it produces that frame - decoding
/// forward when the target is just ahead, seeking when it is not. Loop, scrub and
/// reversed playback are then the same mechanism, and the picture on the wall is
/// always the frame for the show clock even if a decode ran slow.</para>
///
/// <para><b>Hardware decode is counted, not asserted.</b> <see cref="VideoDecoderSupport"/>
/// reads the D3D11 video decoder profile list off this GPU, which is a fact the driver
/// answers: it is the list of profiles the hardware decoder can actually take. It does
/// not claim to know which MFT decoded a given sample - Media Foundation does not
/// report that, and a renderer that guesses is worse than one that says what it
/// measured.</para>
/// </remarks>
internal sealed class MediaFoundationSource : IMediaBackend
{
    /// <summary>10 000 000 100 ns units per second, the unit Media Foundation uses.</summary>
    public const long TicksPerSecond = 10_000_000;

    /// <summary>
    /// How far off the requested timestamp decoding may get before seeking is cheaper
    /// than reading forward. A frame at 30 fps is 333 ms, so 400 ms is just past it:
    /// ordinary playback never seeks and a scrub always does.
    /// </summary>
    private const long ForwardWindowUs = 400_000;

    /// <summary>
    /// How far the first frame after a seek may land from the target before the seek is
    /// taken to have done nothing.
    /// </summary>
    /// <remarks>
    /// A fifth of a second. A seek that lands on the keyframe just before the target is
    /// working; one that lands at the start of the file is not, and the difference
    /// matters because the two are indistinguishable by return value or flag. Judged too
    /// tightly, a working seek to just after a keyframe looks broken and every scrub
    /// starts costing a reader open; judged too loosely, a dead seek looks alive and a
    /// scrub to an hour into a clip decodes an hour of video.
    /// </remarks>
    private const long SeekToleranceUs = 200_000;

    /// <summary>
    /// How many samples one position request may read through before giving up.
    /// </summary>
    /// <remarks>
    /// Reading forward is the only positioning that works on this machine, so this is the
    /// bound on how far one request can drag. 4096 samples is over two minutes at 30 fps
    /// and well past the length of any clip a school projector is asked to loop, which is
    /// enough to reach any sensible cue point and short enough that a wrong target
    /// cannot wedge the decoder thread.
    /// </remarks>
    private const int MaxReadsAhead = 4096;

    /// <summary>
    /// <c>MF_MT_DURATION</c>, in 100 ns units. Not among the attribute keys this
    /// binding exposes, so it is written out - it is a fixed Microsoft-published GUID
    /// and the value that matters is only for a status line, never for playback: the
    /// worker discovers the end of a clip by reaching it, not by being told.
    /// </summary>
    private static readonly Guid MtDuration = new("2af2ab60-5385-4083-9921-6cec60d649c6");

    private readonly object _gate = new();
    private readonly Thread _thread;
    private volatile bool _stop;

    private MediaFrame? _frame;
    private int _frameNumber;

    // Written by the worker, read by the render thread. A struct field cannot be
    // volatile and an unsynchronised struct field can be torn, so the value lives in
    // an immutable box that is replaced whole. Reference assignment is atomic, so
    // the render thread sees either a complete status or the previous one.
    private sealed class StatusBox
    {
        public StatusBox(MediaReaderStatus value) => Value = value;

        public readonly MediaReaderStatus Value;
    }

    private volatile StatusBox _statusBox = new(new(false, 0, 0, 0, 0, 0, null));

    /// <summary>Timestamp the worker is trying to produce, in 100 ns units.</summary>
    private long _targetUs;

    /// <summary>Set by the render thread; makes the worker idle instead of decoding.</summary>
    private volatile bool _hold;

    private volatile bool _loop = true;

    /// <summary>
    /// The descriptor index the video stream was found at.
    ///
    /// Written by the worker during <c>Open</c> and read by the same worker afterwards,
    /// so there is no cross-thread concern - it exists as a field only because
    /// <c>Open</c> is a separate method from the read loop and returning it would have
    /// meant an out parameter that reads like part of the public contract.
    /// </summary>
    private int _videoStream = 1;

    public string Path { get; }

    public MediaFoundationSource(string path)
    {
        Path = path;
        _thread = new Thread(Worker)
        {
            IsBackground = true,
            Name = "SchoolVJ video: " + System.IO.Path.GetFileName(path),

            // A decoder thread is not the render thread, and a show must not depend
            // on how many cores the classroom laptop has.
            Priority = ThreadPriority.BelowNormal,
        };
    }

    /// <summary>Starts the worker. Returns at once; the file opens on the worker.</summary>
    public void Start() => _thread.Start();

    public MediaReaderStatus Status => _statusBox.Value;

    private void SetStatus(MediaReaderStatus value) => _statusBox = new StatusBox(value);

    /// <summary>True once at least one frame has been decoded.</summary>
    public bool HasFrame => _frame is not null;

    /// <summary>The newest finished frame, or null while nothing has decoded yet.</summary>
    public MediaFrame? LatestFrame => _frame;

    /// <summary>Whether the end of the clip wraps round. Read by the worker every loop.</summary>
    public bool Loop
    {
        get => _loop;
        set => _loop = value;
    }

    /// <summary>
    /// Asks for the frame at <paramref name="timeUs"/>. Cheap, non-blocking, and
    /// called once per clip per rendered frame from the render thread.
    /// </summary>
    public void RequestPosition(long timeUs)
    {
        // Written inside the lock, because the worker reads the target while holding the
        // same lock - written outside, "the position moved" becomes a guess and the
        // symptom is a clip that intermittently refuses to advance.
        lock (_gate)
        {
            _targetUs = timeUs;
            _hold = false;
            Monitor.Pulse(_gate);
        }
    }

    /// <summary>
    /// Holds the current frame. The worker stops decoding until asked again.
    /// </summary>
    /// <remarks>
    /// "Stops decoding" means it stops *advancing*. A reader holding before it has ever
    /// produced a frame still decodes one, because a decoder with nothing to show is a
    /// blank layer and not a paused one.
    /// </remarks>
    public void Hold() => _hold = true;

    // -----------------------------------------------------------------------
    // Worker
    // -----------------------------------------------------------------------

    private void Worker()
    {
        MediaFoundationRuntime.EnsureStarted();

        IMFSourceReader? reader;
        int width, height;
        var frameRate = 0.0;
        var pixels = Array.Empty<byte>();

        // Whether SetCurrentPosition actually moves this reader. Measured rather than
        // assumed, and on this machine it does not: for every configuration tried - with
        // and without video processing, with and without keeping the media source alive,
        // seeking before and after negotiating the media type - an MP4 source reader
        // answers a seek for 1.5 s with the frame at 0.2 s. It reports no error and sets
        // no flag; it simply starts from the beginning.
        //
        // So the seek is still attempted, because it does work for some containers and
        // on some machines, and the first read after it is compared with the target to
        // find out whether it was honoured. Once it is known not to be, a forward jump
        // reopens the reader instead, which costs an open rather than decoding
        // everything in between.
        var seekHonoured = true;

        // Whether the last thing the worker did was issue a seek, so the first read after
        // it can be used to judge `seekHonoured`.
        var jumped = false;

        try
        {
            reader = Open(out width, out height, out frameRate, out double duration);
            SetStatus(new MediaReaderStatus(true, width, height, duration, frameRate, 0, null));
        }
        catch (Exception ex)
        {
            SetStatus(new MediaReaderStatus(false, 0, 0, 0, 0, 0, Describe(ex)));
            return;
        }

        long positionUs = 0;
        long parkedUs = -1;
        var first = true;

        // Where the last frame we actually read started, and -1 until there has been
        // one. This is not `positionUs`, which becomes the *requested* position the
        // moment a seek happens and can therefore be far beyond the end of the clip.
        // Learning a clip's length from a position that was only ever asked for is how a
        // 2 s clip ends up reported as 30 minutes long, and then loops to a wall.
        long lastSampleUs = -1;

        // How long that last sample stayed on screen, for the same reason. Learned from
        // the frame we published rather than from the one where the read failed, because
        // end of stream is always noticed on a read that returned nothing - so a length
        // measured from that read is short by exactly one frame, and one frame is the
        // difference between a clip that loops seamlessly and one that drops a frame at
        // the seam and then a frame at every loop after it.
        long lastSampleLengthUs = 0;

        // What we believe the clip's length to be. Seeded from the container if it said,
        // and otherwise measured: see Learn. Not Status.DurationSeconds, because that is
        // a published snapshot and the worker needs the current answer.
        var durationSeconds = Status.DurationSeconds;

        try
        {
            while (!_stop)
            {
                // A hold stops the position *moving*, not the picture *appearing*. The
                // frame test is what makes that true: without it a clip that was on
                // stage before it had ever played, or one the operator paused the
                // moment they added it, sat in the wait below forever and the layer
                // stayed black - which, from the far side of a dark room, is
                // indistinguishable from a broken projector.
                if (_hold && _frame is not null)
                {
                    lock (_gate)
                    {
                        while (_hold && !_stop) Monitor.Wait(_gate, 50);
                    }

                    if (_stop) break;

                    // The show clock moved while we were held, so the folded target has
                    // to be recomputed from scratch.
                    first = true;
                    parkedUs = -1;
                    continue;
                }

                // What the show asked for, which is not the same as where the reader currently is,
                // and using one in place of the other is a bug that looks like it works.
                //
                // This used to fold `positionUs` - the reader's own position - which
                // makes the target a function of where the clip already got to. The
                // worker then seeks to its own position, reads the next frame, folds
                // that, and does it again: a clip asked to hold at 1.5 s plays forward
                // through the whole file at a thousand frames a second, burns a core
                // doing it, and can never go backwards because every target it computes
                // is at or ahead of the last. A probe waiting up to ten seconds for the
                // frame at 1.5 s therefore succeeded, which is exactly why this went
                // unnoticed: the clip reached the right place eventually.
                long asked;
                lock (_gate)
                {
                    asked = _targetUs;
                }

                var target = Fold(asked, frameRate, durationSeconds);

                // Nothing to do: we are parked on the frame already showing and the
                // target has not moved. Sleeping here rather than re-reading is what
                // stops a still image from being decoded sixty times a second.
                if (!first && target == parkedUs && _frame is not null)
                {
                    lock (_gate)
                    {
                        if (!_stop) Monitor.Wait(_gate, 16);
                    }

                    if (_stop) break;
                    continue;
                }

                var endOfStream = false;
                long sampleDurationUs = 0;

                try
                {
                    var jump = target < positionUs - ForwardWindowUs ||
                               target > positionUs + ForwardWindowUs;

                    // There is no rewind. A reader positioned at 1.5 s cannot be told to
                    // show 0.5 s, and on this build the seek that would do it is silently
                    // ignored, so going backwards means starting again. That is cheap next
                    // to decoding the distance being skipped, and it is the only way a
                    // backwards scrub is honoured at all.
                    var backwards = target < positionUs - ForwardWindowUs;

                    if (backwards || (jump && !seekHonoured))
                    {
                        reader.Dispose();
                        reader = Open(out width, out height, out frameRate, out double remeasured);
                        durationSeconds = remeasured > 0 ? remeasured : durationSeconds;
                        positionUs = 0;
                        first = true;
                        jumped = false;
                    }
                    else if (first || jump)
                    {
                        // Attempted, not trusted. A position past the end is refused
                        // outright rather than quietly ignored, and refusing it is how the
                        // end of the clip gets reached at all.
                        try
                        {
                            reader.SetCurrentPosition(target);
                        }
                        catch
                        {
                            // Reading forward instead reaches the same place.
                        }

                        positionUs = target;
                        first = false;
                        jumped = true;
                    }

                    IMFSample? sample = null;
                    long sampleUs = 0;

                    // The last sample that did exist, kept so that reaching the end of the
                    // clip has something to show. Without it, end of stream means no frame
                    // at all - and since a position clamped to the last frame can still sit
                    // a frame or two past it when the reported frame rate is not the real
                    // one, the worker would reach the end, publish nothing, and then sit
                    // there re-reading a finished stream forever. The layer would keep
                    // showing whatever was on stage before, which looks exactly like a
                    // clip that froze a second early.
                    IMFSample? lastRead = null;
                    long lastReadUs = 0;

                    // Read forward until the wanted frame is in hand. Bounded: a target
                    // past the end of a short clip must not spin here, and reaching the end
                    // is a normal outcome, not a failure.
                    //
                    // This is the only positioning that works. The seek above is an
                    // optimisation this machine declines; this loop is the mechanism, and
                    // it is what makes a request for 1.5 s arrive even though the seek for
                    // it does nothing.
                    for (var guard = 0; guard < MaxReadsAhead; guard++)
                    {
                        sample = reader.ReadSample(
                            (SourceReaderIndex)_videoStream,
                            SourceReaderControlFlag.None,
                            out _,
                            out var flags,
                            out sampleUs);

                        if (flags.HasFlag(SourceReaderFlag.EndOfStream) || sample is null)
                        {
                            endOfStream = true;
                            sample = null;
                            break;
                        }

                        // The first read after a seek says whether the seek did anything:
                        // a reader that ignored it comes back from the beginning, so a
                        // frame nowhere near the target means the seek was a no-op, and
                        // forward jumps must reopen instead of crawling there.
                        if (seekHonoured && jumped && sampleUs < target - SeekToleranceUs)
                            seekHonoured = false;

                        jumped = false;
                        positionUs = sampleUs;

                        // Where the stream actually got to, from the read rather than from
                        // the publish below. This matters at the end of the clip and
                        // nowhere else: reading to the end stops on end-of-stream, so no
                        // frame is published, and a length learned from the last *published*
                        // frame is the length of wherever the clip happened to be a moment
                        // before - which is how a 2.2 s clip came to be reported as 1.2 s,
                        // measured at the moment it was playing and remembered as if it
                        // were the end.
                        lastSampleUs = sampleUs;
                        lastSampleLengthUs = sample.SampleDuration;
                        lastRead = sample;
                        lastReadUs = sampleUs;

                        if (sampleUs >= target) break;
                    }

                    if (sample is null && endOfStream && lastRead is not null)
                    {
                        // The stream ran out before it reached the target, so the target
                        // was past the last frame there is. The last frame is still the
                        // right answer for a clip that has been told to stop, and dropping
                        // it would leave the layer showing a frame from before.
                        sample = lastRead;
                        sampleUs = lastReadUs;
                    }

                    if (sample is not null)
                    {
                        sampleDurationUs = sample.SampleDuration;
                        Publish(sample, width, height, sampleUs, ref pixels);
                    }
                }
                catch (Exception ex)
                {
                    // A read that fails in the ordinary way is the end of the stream.
                    // Anything else stops the clip, and the reason is recorded - a show
                    // with a silently dead clip looks exactly like a layer that was
                    // never switched on.
                    if (!IsRecoverable(ex))
                    {
                        var soFar = Status;
                        SetStatus(new MediaReaderStatus(
                            true, width, height, soFar.DurationSeconds, frameRate, soFar.FramesDecoded,
                            Describe(ex)));
                        break;
                    }

                    // A recoverable read failure is the end of the stream in all but name,
                    // and the position we stopped at is still the length of the clip.
                    Learn(lastSampleUs, lastSampleLengthUs, frameRate);
                    endOfStream = true;
                }

                parkedUs = target;

                if (endOfStream)
                {
                    // The last sample read is the last sample there is, which is the one
                    // thing about a compressed stream that always gives its length away.
                    // Measuring it here rather than trusting a container attribute is what
                    // makes looping and end-clamping work at all on a plain MP4.
                    Learn(lastSampleUs, lastSampleLengthUs, frameRate);

                    // Park on the last frame until the target moves. A looping clip
                    // gets a new target on the next pass through Fold; a clip that
                    // holds at its end simply stays put.
                    lock (_gate)
                    {
                        if (!_stop) Monitor.Wait(_gate, 16);
                    }

                    if (_stop) break;
                }
            }
        }
        finally
        {
            reader?.Dispose();
            MediaFoundationRuntime.Release();
        }

        // -------------------------------------------------------------------
        // Folding the show clock onto the clip
        // -------------------------------------------------------------------

        /// <summary>
        /// Records the clip's length, the first time the stream tells us where it ends.
        /// </summary>
        /// <remarks>
        /// A compressed video stream on this machine publishes no duration: not on its
        /// media type, not in the reader's presentation attributes, and not through any
        /// entry point Vortice exposes for the presentation descriptor. So the length is
        /// measured - the timestamp of the last sample that existed, plus how long that
        /// sample was on screen - which is exact rather than estimated, because reaching
        /// the end is what revealed it.
        ///
        /// Until this has happened the worker does not know the clip is finite. That is
        /// why <see cref="Fold"/> passes an unknown-length clip's position through
        /// unclamped instead of folding it to zero.
        /// </remarks>
        void Learn(long lastSampleUs, long lastSampleDurationUs, double fps)
        {
            // Nothing has been read yet, so there is no last sample and therefore no
            // evidence about the length. Seeking past the end of a clip lands here, and
            // the position asked for says nothing about where the clip ends.
            if (lastSampleUs < 0) return;

            var measured = (lastSampleUs + Math.Max(lastSampleDurationUs, 0)) / (double)TicksPerSecond;

            if (measured <= 0) return;

            // A frame rate the container did not state - or stated so strangely that the
            // reader threw it away - is implied by the sample lengths we have just
            // seen, which is better than nothing when the clip is being scrubbed. The
            // duration is published either way: a frame rate we could not work out is
            // not a reason to withhold the length we just measured.
            if ((fps < MinPlausibleFps || fps > MaxPlausibleFps) && lastSampleDurationUs > 0)
            {
                double implied = TicksPerSecond / (double)lastSampleDurationUs;
                if (implied >= MinPlausibleFps && implied <= MaxPlausibleFps) frameRate = implied;
            }

            // Only ever grows: a first pass that ends early must not shorten a clip whose
            // real length another pass has already established.
            if (measured <= durationSeconds) return;

            durationSeconds = measured;
            var soFar = Status;
            SetStatus(new MediaReaderStatus(
                true, soFar.Width, soFar.Height, measured, frameRate, soFar.FramesDecoded, null));
        }

        /// <summary>
        /// Turns an unbounded show time into a position inside the clip.
        ///
        /// While the length is still unknown the position is passed through as it stands.
        /// It used to be folded to zero instead, on the reading that "a clip with no
        /// duration is a still image with one frame" - and since compressed video reports
        /// no duration, every video clip ever opened did exactly that: sought to zero,
        /// read one frame, and sat on it for the rest of the show. The frame it showed was
        /// a good one, decoded at the right size, which is why nothing about it looked
        /// broken.
        ///
        /// Once the length is known the position wraps when looping and clamps one frame
        /// short of the end when not - clamping rather than asking past the end, because
        /// seeking to a frame that does not exist is how a source reader ends up spinning
        /// at end of stream for ever.
        /// </summary>
        long Fold(long nowUs, double fps, double knownSeconds)
        {
            var durationUs = (long)(knownSeconds * TicksPerSecond);

            // Unknown length: ask for what was asked for. Media Foundation clamps a
            // position past the end to the last frame by itself, which is the correct
            // answer anyway, so clamping here would only ever throw information away.
            if (durationUs <= 0) return Math.Max(0, nowUs);

            // Stop on the last frame that exists rather than one frame past it.
            var frameUs = fps > 0.5 ? (long)(TicksPerSecond / fps) : TicksPerSecond / 30;
            var limit = durationUs - frameUs;
            if (limit < 0) limit = 0;

            if (Loop)
            {
                var wrapped = nowUs % durationUs;
                return wrapped < 0 ? wrapped + durationUs : wrapped;
            }

            // Clamp, and clamp *before* any wrapping. This used to take the position
            // modulo the length first and only then clamp, so a clip that is not looping
            // and is asked for 5.2 s of a 2.2 s clip wrapped to 0.8 s and showed the
            // opening of the film again - a non-looping clip restarting, at a position
            // chosen by the arithmetic rather than by the timeline. The two rules are
            // opposites, and applying both is neither: wrapping belongs to a clip that
            // loops, clamping to one that does not.
            return Math.Clamp(nowUs, 0, limit);
        }
    }

    /// <summary>Copies one sample into a published frame, reusing the buffer when it fits.</summary>
    /// <param name="atUs">
    /// Where the sample itself says it came from. This must be the sample's own timestamp
    /// and not the position that was asked for.
    /// </param>
    /// <remarks>
    /// It used to be stamped with the requested position, which is a small lie with large
    /// consequences. Media Foundation answers a request for 4.2 s in a 2.1 s clip with the
    /// last frame there is, and stamping that frame "4.2 s" meant a clip asked past its end
    /// reported a position past its end - so a caller asking where the clip had got to was
    /// told it was playing frames that do not exist, and a probe checking that a loop
    /// wrapped round measured the request instead of the answer.
    ///
    /// The distinction only shows up at the end of a clip, which is exactly where the
    /// information matters.
    /// </remarks>
    private void Publish(IMFSample sample, int width, int height, long atUs, ref byte[] pixels)
    {
        if (sample.BufferCount == 0) return;

        using var mediaBuffer = sample.GetBufferByIndex(0);
        var needed = width * height * 4;
        if (pixels.Length < needed) pixels = new byte[needed];

        using var twoD = mediaBuffer.QueryInterfaceOrNull<IMF2DBuffer>();
        if (twoD is not null)
        {
            twoD.Lock2D(out var scanline0, out var rowPitch);
            try
            {
                // Row by row. The pitch is the distance between scanlines and is
                // routinely wider than width * 4; treating the buffer as tightly
                // packed is the classic way to get a clip that looks right at the top
                // and sheared a few rows down.
                var copy = Math.Min(width * 4, rowPitch);
                for (var y = 0; y < height; y++)
                    Marshal.Copy(scanline0 + (nint)y * rowPitch, pixels, y * width * 4, copy);
            }
            finally
            {
                twoD.Unlock2D();
            }
        }
        else
        {
            mediaBuffer.Lock(out var data, out _, out var current);
            try
            {
                Marshal.Copy(data, pixels, 0, Math.Min(current, needed));
            }
            finally
            {
                mediaBuffer.Unlock();
            }
        }

        var next = ++_frameNumber;
        _frame = new MediaFrame(pixels, width, height, atUs, next);
        SetStatus(Status with { FramesDecoded = next });
    }

    // -----------------------------------------------------------------------
    // Opening
    // -----------------------------------------------------------------------

    private IMFSourceReader Open(
        out int width, out int height, out double frameRate, out double durationSeconds)
    {
        width = height = 0;
        frameRate = 0;
        durationSeconds = 0;

        using var attributes = MediaFactory.MFCreateAttributes(1);

        // Keep the media source alive when the reader shuts down, so the reader can be
        // seeked and re-read rather than being single-use.
        attributes.Set(SourceReaderAttributeKeys.DisconnectMediasourceOnShutdown, 0u);

        // Lets the reader insert a colour converter, which is the only way to get BGRA
        // out of a compressed stream. Without it the reader will only hand back the
        // format the file stores, which is not a format the renderer can upload.
        attributes.Set(SourceReaderAttributeKeys.EnableVideoProcessing, 1u);

        var reader = MediaFactory.MFCreateSourceReaderFromURL(Path, attributes);

        // Find the video stream rather than assuming where it is.
        //
        // SourceReaderIndex.FirstVideoStream is the *constant*
        // MF_SOURCE_READER_FIRST_VIDEO_STREAM (1), which only names the first video stream
        // when nothing else comes before it. A file whose video is descriptor 0 - a clip
        // with no audio and a single stream, which is most clips - answers
        // MF_E_INVALID_POSITION there, which reads exactly like "this file has no video"
        // and is the wrong conclusion.
        //
        // So the descriptors are walked and the first one whose major type is video is
        // taken. Ten descriptors is far above any real file: the largest number of streams
        // Media Foundation reports for a container is well under that.
        //
        // What the walk finds is also used below to switch the *other* streams off, which
        // is why the list is kept rather than the index. Naming a stream that does not
        // exist is not ignored by Media Foundation: SetStreamSelection answers
        // MF_E_INVALIDSTREAMNUMBER, and the file is then reported as unplayable when the
        // only thing wrong was that this code asked about a stream one past the end.
        const int MaxDescriptors = 10;

        var found = new List<(int Index, bool Video)>();

        for (int i = 0; i < MaxDescriptors; i++)
        {
            IMFMediaType? descriptor = null;
            try
            {
                descriptor = reader.GetNativeMediaType(i, 0);
            }
            catch
            {
                // Past the last descriptor: the file has fewer than i + 1 streams.
                break;
            }

            if (descriptor is null) break;

            using (descriptor)
            {
                found.Add((i, IsVideo(descriptor)));
            }
        }

        int videoStream = found.FirstOrDefault(s => s.Video).Index;
        if (found.Count == 0 || videoStream < 0)
        {
            reader.Dispose();
            throw new InvalidOperationException(
                $"'{System.IO.Path.GetFileName(Path)}' has no video stream - it may be an " +
                "audio file, or a container this version of Windows cannot demux");
        }

        // Video only, and every other stream this file actually has. Leaving audio
        // selected makes the demuxer queue audio nobody reads, which on a long clip is
        // unbounded growth.
        foreach (var (index, isVideo) in found)
        {
            try
            {
                reader.SetStreamSelection((SourceReaderIndex)index, isVideo);
            }
            catch (Exception ex)
            {
                reader.Dispose();
                throw new InvalidOperationException(
                    $"Media Foundation would not select or deselect stream {index} of " +
                    $"'{System.IO.Path.GetFileName(Path)}' (video is stream {videoStream}): {ex.Message}",
                    ex);
            }
        }

        using var native = CurrentType(reader, videoStream);
        if (native is null)
        {
            throw new InvalidOperationException(
                $"'{System.IO.Path.GetFileName(Path)}' has no readable video stream. " +
                "Media Foundation opens MP4, MOV, WMV, AVI and WebM on Windows; VP8 and " +
                "VP9 need the WebM extension, which is optional and not always installed. " +
                "Bare images are decoded by the Windows Imaging Component instead.");
        }

        ReadDimensions(native, Path, out width, out height);
        ReadFrameRate(native, out frameRate);
        ReadDuration(native, out durationSeconds);

        // Ask the source reader for BGRA. This is what puts a colour converter between
        // the decoder and us, so the render thread gets something it can upload
        // without knowing what YUV 4:2:0 subsampling is.
        //
        // Two ways to ask, tried in order, because the two are not interchangeable and
        // which one a given file accepts is not knowable in advance.
        //
        // The full type names the frame size, the sample size, the independence flag and
        // the pixel aspect. A reader that is going to decode this itself wants all of
        // that, and will answer MF_E_INVALIDMEDIATYPE if any of it is missing or
        // inconsistent.
        //
        // The bare hint names only the subtype. With video processing enabled the reader
        // *merges* such a type with the native one instead of validating it, which is
        // what makes it the more forgiving of the two - and also the less informative,
        // because whatever comes out may not be the size that was asked for. So the
        // negotiated type is read back and checked rather than assumed.
        //
        // Both failures are reported with what was actually returned, because
        // "this clip will not play" with no reason is the one answer an operator cannot
        // act on.
        var attempts = new List<string>();
        IMFMediaType? negotiated = null;

        try
        {
            using var full = MediaFactory.MFCreateVideoMediaTypeFromSubtype(VideoFormatGuids.Rgb32);
            full.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            full.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.Rgb32);
            full.SetBlob(MediaTypeAttributeKeys.FrameSize, FrameSizeBlob(width, height));
            full.Set(MediaTypeAttributeKeys.FixedSizeSamples, 1u);
            full.Set(MediaTypeAttributeKeys.AllSamplesIndependent, 1u);
            full.Set(MediaTypeAttributeKeys.SampleSize, (uint)(width * height * 4));

            // Pixel aspect 1:1 as a RATIONAL: two UINT32s, numerator then denominator.
            // Square pixels are assumed throughout the renderer.
            full.SetBlob(MediaTypeAttributeKeys.PixelAspectRatio, new byte[] { 1, 0, 0, 0, 1, 0, 0, 0 });

            reader.SetCurrentMediaType((SourceReaderIndex)videoStream, full);
            attempts.Add($"full BGRA {width}x{height} accepted");
        }
        catch (Exception ex)
        {
            attempts.Add($"full BGRA {width}x{height} refused: {Describe(ex)}");
        }

        if (attempts.Count > 0 && attempts[^1].Contains("accepted", StringComparison.Ordinal))
        {
            negotiated = CurrentType(reader, videoStream);
        }
        else
        {
            try
            {
                using var hint = MediaFactory.MFCreateVideoMediaTypeFromSubtype(VideoFormatGuids.Rgb32);
                hint.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
                hint.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.Rgb32);

                reader.SetCurrentMediaType((SourceReaderIndex)videoStream, hint);
                attempts.Add("BGRA subtype hint accepted");
                negotiated = CurrentType(reader, videoStream);
            }
            catch (Exception ex)
            {
                attempts.Add($"BGRA subtype hint refused: {Describe(ex)}");
            }
        }

        // What was actually agreed, not what was asked for. If the reader kept the
        // file's own compressed format then there is no colour converter in the graph
        // and every pixel downstream would be meaningless - far better to say so here
        // than to upload YUV as though it were BGRA.
        using var agreed = negotiated ?? throw new InvalidOperationException(
            $"Media Foundation opened '{System.IO.Path.GetFileName(Path)}' but would not say " +
            $"what format to deliver it in. Tried: {string.Join("; ", attempts)}.");

        if (!IsBgra(agreed))
        {
            throw new InvalidOperationException(
                $"Media Foundation will only deliver '{System.IO.Path.GetFileName(Path)}' as " +
                $"{DescribeSubtype(agreed)}, not BGRA. Tried: {string.Join("; ", attempts)}.");
        }

        // The frame size that came back, which is the one the samples will be.
        try
        {
            ulong packed = agreed.GetUInt64(MediaTypeAttributeKeys.FrameSize);
            width = (int)(packed >> 32);
            height = (int)(packed & 0xFFFFFFFF);
        }
        catch
        {
            // No size on the agreed type: the native size we already have is the best
            // answer, and Publish verifies against the real buffer anyway.
        }

        // RGB32 is tightly packed, so the scanline pitch is exactly the row - but Publish
        // still honours whatever the buffer reports, because a colour converter is free to
        // hand back a padded buffer instead.
        _videoStream = videoStream;
        return reader;
    }

    /// <summary>Whether a stream descriptor is a video stream.</summary>
    private static bool IsVideo(IMFMediaType descriptor)
    {
        try
        {
            descriptor.GetGUID(MediaTypeAttributeKeys.MajorType, out var major);
            return major == MediaTypeGuids.Video;
        }
        catch
        {
            // A descriptor with no readable major type is not something to decode.
            return false;
        }
    }

    /// <summary>
    /// The media type at a descriptor index, or null when there is nothing there.
    ///
    /// MF reports a missing stream by failing the call on some paths and by returning
    /// nothing on others, so both are treated the same way - neither is a distinction
    /// worth making at this level.
    /// </summary>
    private static IMFMediaType? CurrentType(IMFSourceReader reader, int stream)
    {
        try
        {
            return reader.GetCurrentMediaType((SourceReaderIndex)stream);
        }
        catch
        {
            return null;
        }
    }
    private static byte[] FrameSizeBlob(int width, int height)
    {
        var blob = new byte[8];
        BitConverter.GetBytes((uint)width).CopyTo(blob, 0);
        BitConverter.GetBytes((uint)height).CopyTo(blob, 4);
        return blob;
    }

    /// <summary>
    /// Whether a negotiated type is BGRA, which is the only layout the atlas uploads.
    /// </summary>
    /// <remarks>
    /// Checked rather than assumed. A source reader asked for BGRA is free to answer with
    /// whatever it actually has - and when it does, the samples are a compressed or YUV
    /// payload being read four bytes at a time as if they were colour. That is not a
    /// crash and not even wrong-looking: it is coloured noise, moving at the right
    /// speed, which is exactly the kind of failure an operator cannot diagnose from the
    /// screen.
    /// </remarks>
    private static bool IsBgra(IMFMediaType type)
    {
        try
        {
            return type.GetGUID(MediaTypeAttributeKeys.Subtype) == VideoFormatGuids.Rgb32;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// A named form of a media type's subtype, for an error message.
    /// </summary>
    private static string DescribeSubtype(IMFMediaType type)
    {
        try
        {
            Guid subtype = type.GetGUID(MediaTypeAttributeKeys.Subtype);
            return subtype == VideoFormatGuids.Rgb32 ? "BGRA" : subtype.ToString();
        }
        catch
        {
            return "an unnamed format";
        }
    }

    private static void ReadDimensions(IMFMediaType type, string file, out int width, out int height)
    {
        width = height = 0;
        var found = new List<string>();

        // MF_MT_FRAME_SIZE is two UINT32s, width then height, and it can reach an
        // IMFMediaType through more than one door depending on which demuxer wrote it:
        // as a derived attribute read by representation, as a UINT64 with the width in
        // the low half, or as a plain eight-byte blob. Only the first of those was
        // tried, the failure was swallowed, and a perfectly good clip was reported as
        // having no frame size at all.
        //
        // Each door is tried and each answer recorded, so that a file none of them can
        // read produces a sentence naming what was actually there - which is the
        // difference between a bug report and a shrug.
        var rep = IntPtr.Zero;
        try
        {
            rep = type.GetRepresentation(MediaTypeAttributeKeys.FrameSize);
            if (rep != IntPtr.Zero)
            {
                width = Marshal.ReadInt32(rep, 0);
                height = Marshal.ReadInt32(rep, 4);
                found.Add($"representation {width}x{height}");
            }
            else
            {
                found.Add("representation empty");
            }
        }
        catch (Exception ex)
        {
            found.Add("representation " + ex.Message);
        }
        finally
        {
            Free(type, MediaTypeAttributeKeys.FrameSize, ref rep);
        }

        if (width <= 0 || height <= 0)
        {
            try
            {
                ulong packed = type.GetUInt64(MediaTypeAttributeKeys.FrameSize);

                // Width in the *high* half. This is MFGetAttributeSize's own convention -
                // `HIWORD` for cx, `LOWORD` for cy - and reading it the other way round
                // does not fail, does not look wrong, and turns a 320x180 clip into
                // 180x320. A 16:9 file then asks the reader for a 9:16 output, which is
                // rejected as an inconsistent media type, and the clip is reported as
                // unplayable with no hint as to why.
                width = (int)(packed >> 32);
                height = (int)(packed & 0xFFFFFFFF);
                found.Add($"uint64 {width}x{height}");
            }
            catch (Exception ex)
            {
                found.Add("uint64 " + ex.Message);
            }
        }

        if (width <= 0 || height <= 0)
        {
            try
            {
                byte[]? blob = type.GetBlob(MediaTypeAttributeKeys.FrameSize);

                if (blob is { Length: >= 8 })
                {
                    width = BitConverter.ToInt32(blob, 0);
                    height = BitConverter.ToInt32(blob, 4);
                    found.Add($"blob {blob.Length} bytes {width}x{height}");
                }
                else
                {
                    found.Add($"blob {(blob is null ? "absent" : blob.Length + " bytes, too short")}");
                }
            }
            catch (Exception ex)
            {
                found.Add("blob " + ex.Message);
            }
        }

        if (width <= 0 || height <= 0)
        {
            throw new InvalidOperationException(
                $"'{System.IO.Path.GetFileName(file)}' has no usable frame size - Media " +
                $"Foundation described the stream as: {string.Join("; ", found)}.");
        }
    }

    /// <summary>
    /// The smallest and largest frame rate treated as a real number of frames per second.
    /// </summary>
    /// <remarks>
    /// Anything outside this is a misread rather than an unusual clip. A frame rate is
    /// stored as a RATIONAL - two UINT32s - and reading the pair the wrong way round
    /// turns 10 fps into 1/10 or into 10000000/1, neither of which is a frame rate and
    /// neither of which fails. A measured 1e-7 fps is a decode mistake that has been
    /// formatted into a panel reading of "0 fps", which is worse than saying nothing.
    /// </remarks>
    private const double MinPlausibleFps = 0.2;
    private const double MaxPlausibleFps = 1000.0;

    private static void ReadFrameRate(IMFMediaType type, out double fps)
    {
        fps = 0;
        var rep = IntPtr.Zero;

        try
        {
            rep = type.GetRepresentation(MediaTypeAttributeKeys.FrameRate);
            if (rep != IntPtr.Zero)
            {
                // MFVideoFormatRational: numerator, denominator, both UINT32.
                var num = Marshal.ReadInt32(rep, 0);
                var den = Marshal.ReadInt32(rep, 4);
                if (den != 0)
                {
                    double candidate = num / (double)den;
                    if (candidate >= MinPlausibleFps && candidate <= MaxPlausibleFps)
                        fps = candidate;
                }
            }
        }
        catch (Exception)
        {
            // Frame rate is optional; play at whatever arrives.
        }
        finally
        {
            Free(type, MediaTypeAttributeKeys.FrameRate, ref rep);
        }
    }

    /// <summary>
    /// A duration hint from the native media type, or zero when it has none.
    /// </summary>
    /// <remarks>
    /// <para>Zero does not mean "a still image". It means the container did not say.</para>
    ///
    /// <para>This was read as if zero meant a still, and folded into the worker's
    /// position maths as "a clip with no duration has exactly one frame". Both were
    /// wrong for a plain MP4: an H.264 video stream's native type carries no duration
    /// attribute at all - measured, on a 20-frame MP4, the reader hands out samples from
    /// 0.2 s to 2.0 s with nothing anywhere on the media type or the reader's
    /// presentation attributes saying so - so every video clip folded to position zero
    /// and sat on frame 0 for ever. It looked like a frozen decoder, and the panel even
    /// called it a still image.</para>
    ///
    /// <para>The duration is therefore measured, not declared: see the worker, which
    /// learns it from the end of the stream on the first play through. This hint is kept
    /// because a few containers do publish it and it saves a clip whose operator seeks
    /// to the end before ever playing it.</para>
    /// </remarks>
    private static void ReadDuration(IMFMediaType type, out double seconds)
    {
        seconds = 0;
        try
        {
            var ticks = type.GetUInt64(MtDuration);
            if (ticks > 0) seconds = ticks / (double)TicksPerSecond;
        }
        catch (Exception)
        {
            // No duration on the type, which is the normal case for compressed video.
        }
    }

    private static void Free(IMFMediaType type, Guid key, ref IntPtr rep)
    {
        if (rep == IntPtr.Zero) return;

        try
        {
            type.FreeRepresentation(key, rep);
        }
        catch (Exception)
        {
            // The type is going away regardless.
        }
        finally
        {
            rep = IntPtr.Zero;
        }
    }

    // -----------------------------------------------------------------------
    // Failure classification
    // -----------------------------------------------------------------------

    /// <summary>
    /// Whether an exception means "no more samples" or "this file is broken".
    ///
    /// Media Foundation signals the ordinary end of a stream with a failed HRESULT on
    /// some paths, so those are not failures. Anything else stops the clip - but the
    /// reason is recorded either way, because a show with a silently dead clip is
    /// indistinguishable from a show with the layer switched off.
    /// </summary>
    private static bool IsRecoverable(Exception ex) => ex switch
    {
        COMException c => c.HResult is NotAccepting or EndOfStream or InvalidRequest,
        _ => false,
    };

    private const int NotAccepting = unchecked((int)0x8007000E);
    private const int EndOfStream = unchecked((int)0x800C0007);
    private const int InvalidRequest = unchecked((int)0x80004001);

    /// <summary>
    /// A message an operator can act on. A bare HRESULT is not that.
    /// </summary>
    private static string Describe(Exception ex)
    {
        if (ex is COMException c)
        {
            return c.HResult switch
            {
                AccessDenied => "access denied - the file is locked or not readable by this account",
                FileNotFound => "the file no longer exists",
                PathNotFound => "the path does not exist",
                NotSupported => "this format has no decoder registered on this machine",
                NotValidName => "the path is not a usable file name",
                _ => $"{c.Message} (HRESULT 0x{c.HResult:X8})",
            };
        }

        return ex.Message;
    }

    private const int AccessDenied = unchecked((int)0x80070005);
    private const int FileNotFound = unchecked((int)0x80070002);
    private const int PathNotFound = unchecked((int)0x80070003);
    private const int NotSupported = unchecked((int)0x80070032);
    private const int NotValidName = unchecked((int)0x8007007B);

    public void Dispose()
    {
        _stop = true;

        lock (_gate)
        {
            _hold = false;
            Monitor.PulseAll(_gate);
        }

        // Joined with a bound, not indefinitely: a decoder blocked in ReadSample does
        // not notice the flag until its next sample, and the app must not hang on the
        // way out waiting for a file that may be on a network share.
        if (_thread.IsAlive) _thread.Join(500);
    }
}

/// <summary>
/// Process-wide Media Foundation lifetime.
///
/// </summary>
/// <remarks>
/// MFStartup and MFShutdown are a strict pair and the library counts them, so this is
/// once per reader's lifetime but paired under a lock - a second MFShutdown would
/// tear the library down under every other reader still running.
/// </remarks>
internal static class MediaFoundationRuntime
{
    private static readonly object Gate = new();

    private static int _refCount;

    /// <summary>
    /// <c>MFStartup(MF_VERSION, MFSTARTUP_FULL)</c>. The binding takes the trace
    /// flag only and supplies MF_VERSION itself, so there is no version handshake for
    /// a caller to get wrong.
    /// </summary>
    internal static void EnsureStarted()
    {
        lock (Gate)
        {
            if (_refCount++ == 0) MediaFactory.MFStartup(false);
        }
    }

    internal static void Release()
    {
        lock (Gate)
        {
            if (--_refCount <= 0)
            {
                _refCount = 0;
                MediaFactory.MFShutdown();
            }
        }
    }
}




using System.Drawing;
using System.Drawing.Imaging;

namespace SchoolVJ.Graphics.Media;

/// <summary>
/// Plays PNG, JPEG, BMP, GIF, TIFF and ICO through GDI+, the still-image part of Windows.
/// </summary>
/// <remarks>
/// <para><b>Why this and not Media Foundation.</b> Media Foundation is the video path and
/// is excellent at it - it opens MP4 and WebM on a machine with no codecs installed,
/// because Windows supplies them. It is not the still-image path: no byte-stream handler
/// is registered for <c>.png</c> on Windows, and <c>MFCreateSourceReaderFromURL</c>
/// answers <c>MF_E_UNSUPPORTED_BYTESTREAM_TYPE</c>. The component that does read a PNG is
/// the Windows Imaging Component, which has no managed binding; the interop was written
/// by hand and abandoned because the interface method order could not be checked against
/// an SDK header on this machine, and a wrong slot in a COM vtable reads the wrong pixels
/// rather than failing. GDI+ is the same operating system's image decoder, reached
/// through an API that either works or throws.</para>
///
/// <para><b>The same shape as the video decoder on purpose.</b> Both own a worker thread,
/// publish the newest finished frame and take a show-clock position they are expected to
/// produce. Keeping them identical in shape means the clip layer above has one thing to
/// reason about, and a defect that only shows up on stills can be found by reading one
/// file next to the other.</para>
///
/// <para><b>Time is a frame number here.</b> GDI+ has no notion of a timestamp or a
/// duration - a GIF is "frame 0, frame 1, ..." and a PNG is "frame 0" - so a show-clock
/// position becomes an index. A still always answers 0. An animation runs at
/// <see cref="AnimationFps"/>, which is the rate most GIFs are authored at, and wraps or
/// stops on the last frame according to the same <c>Loop</c> the video path uses.</para>
///
/// <para><b>Why it decodes on its own thread for a still image.</b> A PNG is a single
/// inflate and could comfortably be done on the render thread - but a 4000-pixel TIFF is
/// a hundred milliseconds of work, and a logo plate that happens to be a TIFF would then
/// be exactly the frame the projector stutters on. One code path for every still keeps
/// that class of surprise out of the renderer.</para>
/// </remarks>
internal sealed class StillImageSource : IMediaBackend
{
    /// <summary>
    /// Playback rate for a multi-frame image.
    ///
    /// Ten frames a second is what an animated GIF is nearly always authored for, so
    /// playing it at its own rate makes it look the way its author saw it. Reading a GIF's
    /// real per-frame delays means parsing its graphic-control blocks, which is not worth
    /// the surface for a backdrop.
    /// </summary>
    public const double AnimationFps = 10.0;

    private readonly object _gate = new();
    private readonly Thread _thread;
    private volatile bool _stop;

    private MediaFrame? _frame;
    private int _frameNumber;

    private long _targetUs;
    private volatile bool _hold;
    private volatile bool _loop = true;

    /// <summary>Immutable, because a struct cannot be read atomically.</summary>
    private sealed class StatusBox
    {
        public StatusBox(MediaReaderStatus value) => Value = value;
        public readonly MediaReaderStatus Value;
    }

    private volatile StatusBox _statusBox = new(new(false, 0, 0, 0, 0, 0, null));

    public string Path { get; }

    private StillImageSource(string path)
    {
        Path = path;
        _thread = new Thread(Worker)
        {
            IsBackground = true,
            Name = "SchoolVJ still: " + System.IO.Path.GetFileName(path),
            Priority = ThreadPriority.BelowNormal,
        };
    }

    /// <summary>
    /// Opens an image file, or returns null when GDI+ will not read it.
    ///
    /// <para>The decision between this and Media Foundation is made here, at open, rather
    /// than per frame: a file's format does not change while a show is running, and
    /// deciding once means a file that is neither - a text file with an .mp4 name - is
    /// reported as unreadable straight away instead of failing to produce frames
    /// forever.</para>
    /// </summary>
    public static StillImageSource? TryOpen(string path, out string? reason)
    {
        reason = null;

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;

        try
        {
            // Opened and closed here, on the calling thread, purely to answer "is this an
            // image?". The worker opens its own copy to decode from: a GDI+ Image holds a
            // file handle for its whole life, and two threads walking one handle is a
            // race with a picture as the symptom.
            using var probe = new Bitmap(path);

            if (probe.Width < 1 || probe.Height < 1) return null;
        }
        catch (Exception ex)
        {
            reason = Explain(path, ex);
            return null;
        }

        return new StillImageSource(path);
    }

    /// <summary>Opens an image file, or returns null, discarding the reason.</summary>
    public static StillImageSource? TryOpen(string path) => TryOpen(path, out _);

    public void Start() => _thread.Start();

    public MediaReaderStatus Status => _statusBox.Value;

    public MediaFrame? LatestFrame => _frame;

    public bool Loop
    {
        get => _loop;
        set => _loop = value;
    }

    public void RequestPosition(long timeUs)
    {
        // Written inside the lock, because the worker's wait condition reads it while
        // holding the same lock - writing it outside would make "the position moved" a
        // guess rather than a fact, and the symptom would be a clip that sometimes
        // refuses to advance until something else happens to it.
        //
        // The pulse is unconditional. It wakes a worker that is holding, and it also
        // wakes one waiting for a still image to be asked about again; a still has no
        // position to move to, so the wait is otherwise only ever broken by the timeout.
        lock (_gate)
        {
            _targetUs = timeUs;
            _hold = false;
            Monitor.Pulse(_gate);
        }
    }

    /// <summary>
    /// Stops the position moving. Does not withdraw a frame already produced.
    /// </summary>
    public void Hold()
    {
        lock (_gate) _hold = true;
    }

    private void Worker()
    {
        Bitmap? bitmap = null;

        try
        {
            bitmap = new Bitmap(Path);

            int frames = CountFrames(bitmap);
            var size = new Size(bitmap.Width, bitmap.Height);
            var dimension = FrameDimensionFor(bitmap, frames);

            string kind = frames <= 1
                ? "still image"
                : $"{frames} frames at {AnimationFps:0.#} fps";

            SetStatus(new MediaReaderStatus(true, size.Width, size.Height, 0, AnimationFps, 0,
                $"{FormatName(bitmap)}, {kind}"));

            var published = -1;
            long lastTarget = long.MinValue;

            while (!_stop)
            {
                // A hold stops the position *moving*, not the picture *appearing*. The
                // frame test is what makes that true: without it, a clip paused the moment
                // it was added sat in the wait below forever and the layer stayed black,
                // which from the far side of a dark room is indistinguishable from a
                // broken projector. It costs one decode to be sure that is never so.
                if (_hold && _frame is not null)
                {
                    lock (_gate)
                    {
                        while (_hold && !_stop) Monitor.Wait(_gate, 50);
                    }

                    if (_stop) break;
                }

                int index = FrameIndexFor(_targetUs, frames);
                if (index != published)
                {
                    byte[] pixels = Decode(bitmap, size, dimension, index);
                    var next = ++_frameNumber;
                    _frame = new MediaFrame(pixels, size.Width, size.Height, _targetUs, next);
                    SetStatus(Status with { FramesDecoded = next });
                    published = index;
                }

                // Nothing else can change the picture, so wait to be told rather than
                // decode again. Re-inflating the same PNG sixty times a second to throw
                // all but one away is exactly the kind of work this thread must not
                // compete with the render thread for - and for a still the wait is
                // unconditional, because a still has no position to move to.
                lock (_gate)
                {
                    while (!_stop && (_hold || (_targetUs == lastTarget && frames <= 1)))
                    {
                        Monitor.Wait(_gate, 50);
                    }
                }

                lastTarget = _targetUs;
            }
        }
        catch (Exception ex)
        {
            SetStatus(Status with { Error = Explain(Path, ex) });
        }
        finally
        {
            bitmap?.Dispose();
        }
    }

    // ------------------------------------------------------------- decoding ---

    /// <summary>
    /// Reads one frame as tightly packed, non-premultiplied BGRA.
    /// </summary>
    /// <remarks>
    /// The byte order and the alpha convention are the two things that are easy to get
    /// wrong and hard to see. Blue first because that is what the atlas, the swap chain
    /// and the Media Foundation path all use, so a still and a video frame reach the GPU
    /// without either being repacked. Alpha <i>not</i> premultiplied, because every
    /// generator and every blend mode in this renderer is premultiplied: uploading
    /// premultiplied pixels as if they were straight turns a logo's soft edge into a dark
    /// halo, which is invisible against black and glaring over anything else.
    /// </remarks>
    private static byte[] Decode(Bitmap bitmap, Size size, FrameDimension? dimension, int index)
    {
        if (dimension is { } frames)
        {
            bitmap.SelectActiveFrame(frames, Math.Min(index, bitmap.GetFrameCount(frames) - 1));
        }

        var pixels = new byte[size.Width * size.Height * 4];

        var data = bitmap.LockBits(new Rectangle(Point.Empty, size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < size.Height; y++)
            {
                // GDI+ can hand back a row pitch wider than the image, so each row is
                // copied from its own address rather than by walking the buffer.
                IntPtr row = IntPtr.Add(data.Scan0, y * data.Stride);
                System.Runtime.InteropServices.Marshal.Copy(row, pixels, y * size.Width * 4, size.Width * 4);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        return pixels;
    }

    /// <summary>How many frames the file holds, or 1 when it is not an animation.</summary>
    private static int CountFrames(Bitmap bitmap)
    {
        try
        {
            foreach (var dimension in Dimensions(bitmap))
            {
                int n = bitmap.GetFrameCount(dimension);
                if (n > 1) return n;
            }
        }
        catch
        {
            // A format that will not report its frame list is a still, as far as anything
            // on screen can tell.
        }

        return 1;
    }

    /// <summary>The dimension to select frames within, or null for a still.</summary>
    private static FrameDimension? FrameDimensionFor(Bitmap bitmap, int frames)
    {
        if (frames <= 1) return null;

        foreach (var dimension in Dimensions(bitmap))
        {
            if (bitmap.GetFrameCount(dimension) == frames) return dimension;
        }

        return null;
    }

    /// <summary>
    /// The file's frame dimensions.
    ///
    /// <para><c>FrameDimensionsList</c> hands back bare <c>Guid</c>s - the GUID is the
    /// dimension, and <c>FrameDimension</c> is only a wrapper for it. Reading that as
    /// "the list is empty" is a very quiet way to decide every file is a single frame, and
    /// an animated GIF played as its first frame looks like a working still image.</para>
    /// </summary>
    private static FrameDimension[] Dimensions(Bitmap bitmap)
    {
        var guids = bitmap.FrameDimensionsList;
        if (guids is null || guids.Length == 0) return Array.Empty<FrameDimension>();

        var dimensions = new FrameDimension[guids.Length];
        for (int i = 0; i < guids.Length; i++) dimensions[i] = new FrameDimension(guids[i]);
        return dimensions;
    }

    /// <summary>A name for the format, for the operator's status line.</summary>
    private static string FormatName(Bitmap bitmap)
    {
        try
        {
            return bitmap.RawFormat.ToString();
        }
        catch
        {
            return "image";
        }
    }

    /// <summary>
    /// Turns a show position into a frame index.
    ///
    /// A single-frame file always answers 0, so a still is a still whatever the clock
    /// says. An animation wraps when looping and stops on its last frame when not, which
    /// is the same choice the video path makes for the same reason: asking past the end is
    /// how a decoder ends up spinning.
    /// </summary>
    private int FrameIndexFor(long nowUs, int frameCount)
    {
        if (frameCount <= 1) return 0;

        var frame = (long)(nowUs * AnimationFps / MediaClip.TicksPerSecond);
        if (frame < 0) frame = 0;

        if (Loop) return (int)(frame % frameCount);

        return (int)Math.Min(frame, frameCount - 1L);
    }

    /// <summary>
    /// A reason with a cause in it. GDI+ throws <c>OutOfMemoryException</c> for a file it
    /// simply does not recognise, and "out of memory" is the least useful sentence a
    /// projector can produce, so the two are told apart here.
    /// </summary>
    private static string Explain(string path, Exception ex)
    {
        string name = System.IO.Path.GetFileName(path);

        return ex switch
        {
            OutOfMemoryException =>
                $"'{name}' is not an image Windows can read - the extension says {System.IO.Path.GetExtension(name)} " +
                "but the contents are not that, or they are damaged",

            FileNotFoundException => $"'{name}' is no longer on disk",
            DirectoryNotFoundException => $"the folder holding '{name}' is no longer there",
            UnauthorizedAccessException => $"'{name}' cannot be opened - it may be locked by another program",

            _ => $"'{name}' could not be read: {ex.Message}",
        };
    }

    private void SetStatus(MediaReaderStatus value) => _statusBox = new StatusBox(value);

    public void Dispose()
    {
        _stop = true;

        lock (_gate)
        {
            _hold = false;
            Monitor.PulseAll(_gate);
        }

        if (_thread.IsAlive) _thread.Join(500);
    }
}

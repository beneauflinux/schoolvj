namespace SchoolVJ.Graphics.Media;

/// <summary>
/// One decoder, however it is implemented.
///
/// </summary>
/// <remarks>
/// Two very different pieces of Windows sit behind this: Media Foundation for anything in
/// a container (MP4, MOV, WebM, WMV, AVI) and GDI+ for bare still images (PNG, JPEG, BMP,
/// GIF, TIFF, ICO). They disagree about almost everything - one works in
/// 100-nanosecond timestamps and the other in frame indices, one has a duration
/// attribute and the other only a frame count - but an operator does not care which one is
/// running, so the differences stay behind this interface.
///
/// Both implementations own a worker thread, because both can block for a long time: MF
/// in <c>ReadSample</c>, WIC in a PNG's inflate. Neither is ever called from the render
/// thread except through <see cref="RequestPosition"/>, which does not block.
/// </remarks>
internal interface IMediaBackend : IDisposable
{
    /// <summary>The file this decoder is bound to. It never changes.</summary>
    string Path { get; }

    /// <summary>Starts the worker. Returns at once; the file opens on the worker.</summary>
    void Start();

    /// <summary>How far it has got, for the log and the operator's status line.</summary>
    MediaReaderStatus Status { get; }

    /// <summary>The newest finished frame, or null while nothing has decoded yet.</summary>
    MediaFrame? LatestFrame { get; }

    /// <summary>
    /// Whether the end of the clip wraps round. Read by the worker every pass, so a
    /// show can change its mind about looping without reopening the file.
    /// </summary>
    bool Loop { get; set; }

    /// <summary>
    /// Asks for the frame at this position, in 100 ns units from the start of the clip.
    /// Cheap, non-blocking, and called once per clip per rendered frame.
    /// </summary>
    void RequestPosition(long timeUs);

    /// <summary>Stops decoding and shows the frame already in hand.</summary>
    void Hold();
}

/// <summary>
/// A clip the show can put on a layer: picks the right Windows decoder, runs it, and hands
/// finished frames to the renderer.
/// </summary>
/// <remarks>
/// <para><b>Which decoder.</b> GDI+ is tried first, because it is the component Windows
/// uses to open a photograph and a logo, and because it is the only one of the two that
/// reads an animated GIF as a sequence of frames. It rejects a video container, so nothing
/// is lost by asking it first. Media Foundation then gets the file.</para>
///
/// <para><b>Reported failures.</b> Every way this can go wrong produces a sentence with a
/// cause in it, not an HRESULT. A clip layer that silently draws nothing is
/// indistinguishable from a layer that was never switched on, and an operator has no way
/// to tell those apart from the other side of a dark projector.</para>
/// </remarks>
public sealed class MediaClip : IDisposable
{
    private readonly IMediaBackend _backend;

    private MediaClip(IMediaBackend backend, string path, string decoder)
    {
        _backend = backend;
        Path = path;
        Decoder = decoder;
    }

    /// <summary>The file this clip plays. Fixed for its lifetime.</summary>
    public string Path { get; }

    /// <summary>Which Windows component is actually decoding it: "still image" or "video".</summary>
    public string Decoder { get; }

    /// <summary>
    /// Opens a file, choosing a decoder. Returns null when there is no file to open, and
    /// says why in <paramref name="reason"/>.
    /// </summary>
    /// <remarks>
    /// <para>A file that exists is always returned with a decoder, even when neither
    /// decoder can read it. The decoder is what finds out: Media Foundation does its own
    /// open on its worker and reports a specific reason through
    /// <see cref="Status"/>, which reaches the operator's panel. Deciding here would mean
    /// opening every file twice to reach the same answer, and would turn "this machine
    /// cannot play it" into "there is no such file" - two very different things to be
    /// looking at when a layer stays dark.</para>
    /// </remarks>
    public static MediaClip? Open(string path, out string? reason)
    {
        reason = null;

        if (string.IsNullOrWhiteSpace(path))
        {
            reason = "no file chosen";
            return null;
        }

        if (!File.Exists(path))
        {
            reason = $"'{System.IO.Path.GetFileName(path)}' is not there";
            return null;
        }

        // A still image first. A video container is rejected by this path, so asking costs
        // nothing when the answer is no, and it is the only path that reads a bare PNG -
        // Media Foundation has no byte-stream handler registered for .png.
        var still = StillImageSource.TryOpen(path);
        if (still is not null) return new MediaClip(still, path, "still image");

        return new MediaClip(new MediaFoundationSource(path), path, "video");
    }

    /// <summary>Starts the worker thread. The file itself opens on that thread.</summary>
    public void Start() => _backend.Start();

    public MediaReaderStatus Status => _backend.Status;

    public MediaFrame? LatestFrame => _backend.LatestFrame;

    public bool Loop
    {
        get => _backend.Loop;
        set => _backend.Loop = value;
    }

    public void RequestPosition(long timeUs) => _backend.RequestPosition(timeUs);

    public void Hold() => _backend.Hold();

    /// <summary>100 ns units per second, the unit a clip position is expressed in.</summary>
    public const long TicksPerSecond = 10_000_000;

    public void Dispose() => _backend.Dispose();
}

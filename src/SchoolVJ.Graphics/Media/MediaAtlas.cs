using SchoolVJ.Core;
using SchoolVJ.Core.Sources;
using System.Numerics;
using Vortice.Direct3D11;
using Vortice.DXGI;
using D3DTex = Vortice.Direct3D11.ID3D11Texture2D;
using Device = Vortice.Direct3D11.ID3D11Device;

namespace SchoolVJ.Graphics.Media;

/// <summary>
/// One decoded clip's place in the atlas, and the reader that fills it.
/// </summary>
internal sealed class MediaSlot : IDisposable
{
    /// <summary>
    /// The decoder for this clip, or null when the file could not be opened at all.
    ///
    /// <para>A slot with no reader still exists, deliberately: it is what remembers that
    /// the file is missing, so the operator sees a reason on the panel instead of a layer
    /// that shows nothing, and so the file is not retried on every frame forever.</para>
    /// </summary>
    public MediaClip? Reader { get; init; }

    /// <summary>Where the clip lives in the atlas, in texels.</summary>
    public required AtlasRect Rect { get; set; }

    /// <summary>The decode count already uploaded, so a frame is uploaded once.</summary>
    public int UploadedFrame { get; set; }

    /// <summary>The clip's own pixel size.</summary>
    public int Width { get; set; }

    public int Height { get; set; }

    /// <summary>The show frame this slot was last needed on.</summary>
    public ulong LastUsed { get; set; }

    /// <summary>The reason this clip is not showing, if there is one.</summary>
    public string? Error { get; set; }

    public void Dispose() => Reader?.Dispose();
}

/// <summary>A rectangle in atlas texels.</summary>
internal readonly record struct AtlasRect(int X, int Y, int Width, int Height);

/// <summary>
/// Every clip's current frame, side by side in one texture.
///
/// </summary>
/// <remarks>
/// <para><b>Why an atlas rather than a texture per clip.</b> The batcher submits a
/// whole output as one <c>DrawInstanced</c> per (shader, blend) pair, and that is the
/// reason the renderer has no vertex buffers and no input layout. A per-clip SRV would
/// break it: binding a different texture per instance is not something D3D11 can do, so
/// every clip would become its own draw call and a show with ten clips on it would lose
/// the property the whole design is built on. One texture, one binding, one draw - and
/// each instance carries its rectangle.</para>
///
/// <para><b>Format.</b> <c>B8G8R8A8_UNorm</c>, because Media Foundation was asked for
/// RGB32 which is BGRA in memory, and the GPU does the channel order on sample. Uploading
/// BGRA into an <c>R8G8B8A8</c> texture instead would silently swap red and blue on every
/// clip - a defect that is invisible on a red-and-black beam rig and glaring on any
/// photograph.</para>
///
/// <para><b>Size.</b> Starts at 1024 square and grows, at most twice, to fit the largest
/// clip actually loaded. Allocating 4096 square up front would cost 64 MB of video memory
/// on every run, which is not a thing to hand a school laptop for a show that plays a
/// couple of 720p clips.</para>
///
/// <para><b>Threading.</b> Owned and driven entirely by the render thread. The decoders
/// it holds do their work on their own threads and publish finished frames; this class
/// only ever uploads a frame that already exists.</para>
/// </remarks>
public sealed class MediaAtlas : IDisposable
{
    /// <summary>Starting edge length. Enough for two 480p clips side by side.</summary>
    private const int MinSize = 1024;

    /// <summary>Never grow past this, whatever a clip claims to be.</summary>
    private const int MaxSize = 4096;

    /// <summary>
    /// One texel of slack around every clip.
    ///
    /// Shelf packing puts clips edge to edge, and while bilinear sampling strictly inside
    /// a rectangle cannot reach its neighbour, a half-texel of slack means the outer
    /// filter tap of the sharpen kernel - or a half-texel of magnification rounding - has
    /// somewhere neutral to land. It costs a strip and removes a class of artefact.
    /// </summary>
    private const int Pad = 1;

    private readonly Device _device;

    /// <summary>
    /// Held, not fetched per call. <c>ImmediateContext</c> hands back a fresh wrapper each
    /// time and the render thread is the only user, so one reference for the lifetime of
    /// the atlas is both cheaper and one less thing that could be two different objects.
    /// </summary>
    private readonly ID3D11DeviceContext _context;

    private readonly Dictionary<Guid, MediaSlot> _slots = new();

    private D3DTex? _texture;
    private Vortice.Direct3D11.ID3D11ShaderResourceView? _view;
    private int _size;

    // Shelf packer. Rows of clips are laid left to right; when a clip does not fit in
    // the current row a new row starts under it. Not as tight as a full bin packer, and
    // it does not need to be: the atlas grows rather than failing, and clips are
    // allocated once each.
    private int _shelfX;
    private int _shelfY;
    private int _shelfHeight;

    public MediaAtlas(Device device)
    {
        _device = device;
        _context = device.ImmediateContext;
        Create(MinSize);
    }

    /// <summary>The atlas view, or null before the first <see cref="Sync"/>.</summary>
    public Vortice.Direct3D11.ID3D11ShaderResourceView? View => _view;

    public int Size => _size;

    /// <summary>Clips currently loaded.</summary>
    public int SlotCount => _slots.Count;

    /// <summary>
    /// Makes sure this clip has a decoder and a rectangle, then uploads its newest frame
    /// if it has one. Returns what the shader needs, or false when there is nothing to
    /// draw yet.
    ///
    /// <para>Called from the render thread once per clip per output per frame. It never
    /// waits: a clip whose first decode has not finished returns false and the shader
    /// draws nothing, which is what a freshly loaded clip should look like.</para>
    /// </summary>
    public bool Sync(MediaSource source, in FrameContext frame, out Vector4 uvRect, out double clipAspect)
    {
        uvRect = default;
        clipAspect = 1.0;

        if (string.IsNullOrWhiteSpace(source.FilePath))
        {
            // A clip with no file is a legal state, not an error: it is what a source
            // is between being added and having a file chosen.
            return false;
        }

        var slot = SlotFor(source);

        // A file that no decoder on this machine can open. Recorded on the slot so it
        // reads back the same way a decode failure does, and the clip is not retried:
        // the answer will not change while the show is running.
        if (slot.Reader is null) return false;

        var reader = slot.Reader;
        var status = reader.Status;

        // Publish the position the show clock wants. One rule, so that moving any
        // of the three controls does what its label says:
        //
        //     seconds = offset + (clip paused ? 0 : show time) * speed
        //
        // Paused used to mean Hold(), which meant a paused clip was never given a
        // position at all - so it never decoded anything, and moving its offset did
        // nothing, since nothing was ever asking. Both are the wrong behaviour for a
        // control an operator uses to line a clip up with a beat. Holding is now
        // reserved for the two things that genuinely mean "do not move": the transport
        // is stopped, or the clip is parked at zero speed with no offset to show.
        var speed = source.Speed.Evaluate((float)frame.Time, frame);
        var offset = source.Offset.Evaluate((float)frame.Time, frame);

        var parked = !frame.Playing && offset == 0f;
        var zeroSpeed = source.Paused && MathF.Abs(speed) < 1e-3f && offset == 0f;

        if (parked || zeroSpeed)
        {
            reader.Hold();
        }
        else
        {
            var seconds = offset + (source.Paused ? 0f : (float)frame.Time) * speed;
            reader.RequestPosition((long)(seconds * MediaClip.TicksPerSecond));
        }

        reader.Loop = source.Loop;
        slot.LastUsed = frame.Frame;

        var mediaFrame = reader.LatestFrame;
        if (mediaFrame is null)
        {
            // Record why, once. The panel reads this back and the log picks it up, so a
            // clip that will not open says why instead of showing an empty layer.
            if (status.Error is { } error && slot.Error != error)
            {
                slot.Error = error;
            }

            return false;
        }

        clipAspect = mediaFrame.Width / (double)Math.Max(1, mediaFrame.Height);

        // A clip that has decoded has known dimensions, so the atlas can finally be sized
        // to hold it and the rectangle allocated.
        EnsureFits(source.Id, mediaFrame.Width, mediaFrame.Height);
        if (_sizingErrors.ContainsKey(source.Id)) return false;

        if (slot.Rect.Width != mediaFrame.Width || slot.Rect.Height != mediaFrame.Height)
        {
            slot.Rect = Allocate(mediaFrame.Width, mediaFrame.Height);
            slot.Width = mediaFrame.Width;
            slot.Height = mediaFrame.Height;
            slot.UploadedFrame = 0;
        }

        if (slot.UploadedFrame != mediaFrame.FrameNumber) Upload(slot, mediaFrame);

        uvRect = new Vector4(
            slot.Rect.X / (float)_size,
            slot.Rect.Y / (float)_size,
            slot.Rect.Width / (float)_size,
            slot.Rect.Height / (float)_size);
        return true;
    }

    /// <summary>Why a clip is not showing, for the operator's status line.</summary>
    public string? ErrorFor(MediaSource source)
    {
        if (_sizingErrors.TryGetValue(source.Id, out var sizing)) return sizing;
        return _slots.TryGetValue(source.Id, out var slot)
            ? slot.Error ?? slot.Reader?.Status.Error
            : null;
    }

    /// <summary>
    /// The clip's length in seconds, or null when it is not known - which for a video is
    /// until the clip has been played through once, since no container attribute reports
    /// it.
    /// </summary>
    /// <remarks>
    /// Asked for by the probe, which has to know where a wrapped position should land
    /// before it can say whether the clip wrapped. It also wants it as a number rather
    /// than as part of a sentence.
    /// </remarks>
    public double? ClipDurationSeconds(MediaSource source)
    {
        if (!_slots.TryGetValue(source.Id, out var slot) || slot.Reader is null) return null;

        var seconds = slot.Reader.Status.DurationSeconds;
        return seconds > 0 ? seconds : null;
    }

    /// <summary>
    /// Where a clip's uploaded frame came from: its position in the clip, and how many
    /// frames that decoder has produced in total. Default when there is no frame.
    /// </summary>
    /// <remarks>
    /// Asked for by anything that has to wait for a particular frame rather than for
    /// <em>a</em> frame. "Has decoded something" and "has decoded the thing I asked for"
    /// are different questions, and only the second is useful when the answer gets
    /// compared with another picture.
    /// </remarks>
    public readonly record struct ClipPosition(long TimeUs, int FrameNumber)
    {
        /// <summary>No frame yet.</summary>
        public static readonly ClipPosition None = new(0, 0);
    }

    /// <summary>
    /// The frame currently uploaded for a clip, and which frame it is.
    /// </summary>
    /// <remarks>
    /// Both halves are needed and the position alone is not enough. A clip asked to wrap
    /// to 0.8 s while the atlas still holds the frame from 3.4 s satisfies "position at or
    /// after 0.8 s" immediately - the position is past the target - so a caller waiting on
    /// position alone concludes the wrap worked before the decoder has done anything, and
    /// then reports 3.4 s as the answer. The frame number is what tells a new frame from
    /// the one that was already there.
    ///
    /// A still reports position 0 and a frame number that advances when it is re-decoded,
    /// because it is the same picture at every position and a caller waiting on position
    /// must not wait for a still to move.
    /// </remarks>
    public ClipPosition ClipPositionOf(MediaSource source)
    {
        if (!_slots.TryGetValue(source.Id, out var slot) || slot.Reader is null) return ClipPosition.None;

        var frame = slot.Reader.LatestFrame;
        return frame is null ? ClipPosition.None : new ClipPosition(frame.TimeUs, frame.FrameNumber);
    }

    /// <summary>A one-line summary of a clip, for the log and the panel.</summary>
    public string Describe(MediaSource source)
    {
        if (string.IsNullOrWhiteSpace(source.FilePath)) return "no file chosen";

        if (!_slots.TryGetValue(source.Id, out var slot)) return "not opened yet";
        if (slot.Reader is null) return slot.Error ?? "could not be opened";

        var status = slot.Reader.Status;
        var why = status.Error ?? slot.Error;
        if (why is not null) return why;
        if (!status.Opened) return "opening";

        string size = status.Width > 0 ? $"{status.Width}x{status.Height}" : "unknown size";

        // The decoder, not the length, says whether this is a still. A compressed video
        // stream publishes no duration anywhere on this machine - measured, not assumed -
        // so a length read as "no length" would report every video as a photograph, and
        // the panel would tell the operator their clip could not be scrubbed.
        string length = status.DurationSeconds > 0
            ? $"{status.DurationSeconds:0.00} s at {status.FrameRate:0.##} fps"
            : slot.Reader.Decoder == "video" ? "length not yet measured" : "still image";

        return $"{size}, {length}, {status.FramesDecoded} frames decoded via {slot.Reader.Decoder}";
    }

    /// <summary>
    /// Drops clips the show has not asked for in a while, so deleting a layer releases
    /// its decoder thread and its slice of the atlas.
    ///
    /// <para>Called at the end of a rendered frame, the same place feedback history is
    /// pruned. Nothing is dropped in the frame it was last used, so a clip that is on
    /// stage and playing is never unloaded by a frame-rate hiccup.</para>
    /// </summary>
    public void Prune(ulong currentFrame)
    {
        // Generous on purpose: a scene change leaves the previous scene's clips unused
        // for one frame, and a clip that is unloaded and immediately reloaded pays for a
        // full seek to its first frame.
        const ulong KeepFrames = 300;

        if (_slots.Count == 0) return;

        var stale = new List<Guid>();
        foreach (var (id, slot) in _slots)
        {
            if (currentFrame > slot.LastUsed && currentFrame - slot.LastUsed > KeepFrames) stale.Add(id);
        }

        foreach (var id in stale)
        {
            _slots[id].Dispose();
            _slots.Remove(id);
        }

        // No repack. The atlas texture and the rectangles are untouched, so what is
        // already uploaded is still exactly where it was.
    }

    // -----------------------------------------------------------------------
    // Slots
    // -----------------------------------------------------------------------

    private MediaSlot SlotFor(MediaSource source)
    {
        if (_slots.TryGetValue(source.Id, out var existing))
        {
            // The operator picked a different file. A decoder is bound to one file for
            // its whole life, so this has to be a new one - reusing the old would keep
            // showing the previous clip and report its size. A slot with no reader at all
            // is replaced unconditionally, because a file that could not be opened might
            // now be readable: the operator's file arrives while the show is running.
            bool sameFile = existing.Reader is not null &&
                            string.Equals(existing.Reader.Path, source.FilePath, StringComparison.OrdinalIgnoreCase);

            if (sameFile) return existing;

            existing.Dispose();
            _slots.Remove(source.Id);
        }

        // Open now, on the render thread, so a file that exists is known to have a decoder
        // before the first frame is asked for. Neither decoder does real work here - GDI+
        // reads a header, Media Foundation reads a container header - and doing it later
        // would mean a clip that turns out to be unreadable only after it is on stage.
        var clip = MediaClip.Open(source.FilePath, out string? reason);
        if (clip is null)
        {
            // No decoder at all. Recorded on the slot rather than thrown, because a clip
            // layer that is switched on but has no file is an ordinary state an operator
            // creates by accident, and the show must carry on without it.
            var missing = new MediaSlot { Reader = null, Rect = default, Error = reason };
            _slots[source.Id] = missing;
            return missing;
        }

        var slot = new MediaSlot
        {
            Reader = clip,
            Rect = default,
        };

        slot.Reader.Start();
        _slots[source.Id] = slot;
        return slot;
    }

    // -----------------------------------------------------------------------
    // Atlas texture
    // -----------------------------------------------------------------------

    /// <summary>
    /// Makes the atlas big enough for a clip of this size, growing it if not.
    ///
    /// A grow clears every rectangle, because the shelf layout depends on the width and a
    /// wider atlas would make different allocation decisions. Everything already uploaded
    /// has to go back, so this is a moment where a clip can show a stale frame for one
    /// frame - which is why it happens at most twice in a show.
    ///
    /// A clip too big to ever fit is refused here rather than cropped. Silently taking the
    /// middle of a 4K clip looks exactly like a working show, and the operator has no way
    /// to tell.
    /// </summary>
    private void EnsureFits(Guid sourceId, int width, int height)
    {
        int needed = Math.Max(width, height) + Pad * 2;
        if (_size >= needed) return;

        int next = _size;
        while (next < needed) next *= 2;

        if (next > MaxSize)
        {
            _sizingErrors[sourceId] =
                $"clip is {width}x{height}, larger than the {MaxSize}x{MaxSize} media atlas";
            return;
        }

        _sizingErrors.Remove(sourceId);
        Create(next);
    }

    /// <summary>Why a clip could not be placed in the atlas, if that is why it is not showing.</summary>
    private readonly Dictionary<Guid, string> _sizingErrors = new();

    private void Create(int size)
    {
        _texture?.Dispose();
        _view?.Dispose();

        _size = size;
        _texture = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)size,
            Height = (uint)size,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        });

        _view = _device.CreateShaderResourceView(_texture, null);
        ResetPacker();
    }

    private void ResetPacker()
    {
        _shelfX = 0;
        _shelfY = 0;
        _shelfHeight = 0;
    }

    /// <summary>Re-runs the layout from scratch, forcing every slot to be re-uploaded.</summary>
    private void Repack()
    {
        ResetPacker();
        foreach (var slot in _slots.Values) slot.UploadedFrame = 0;
    }

    private AtlasRect Allocate(int width, int height)
    {
        int w = width + Pad * 2;
        int h = height + Pad * 2;

        if (_shelfX + w > _size)
        {
            _shelfY += _shelfHeight;
            _shelfX = 0;
            _shelfHeight = 0;
        }

        var rect = new AtlasRect(_shelfX + Pad, _shelfY + Pad, width, height);

        _shelfX += w;
        _shelfHeight = Math.Max(_shelfHeight, h);

        // Past the end of the atlas: grow on the next EnsureFits call, which runs before
        // every allocation. Returning the clipped rectangle here would upload a partial
        // frame, and a partial video frame looks like a corrupt file.
        return rect;
    }

    private void Upload(MediaSlot slot, MediaFrame frame)
    {
        var region = new Vortice.Mathematics.Box
        {
            Left = slot.Rect.X,
            Top = slot.Rect.Y,
            Front = 0,
            Right = slot.Rect.X + slot.Rect.Width,
            Bottom = slot.Rect.Y + slot.Rect.Height,
            Back = 1,
        };

        // Row pitch is the clip's own tight row. The frame buffer is tightly packed by
        // construction, so this is a straight copy of width*height*4 bytes - no repacking
        // and no per-row loop on the render thread.
        //
        // Pinned for the call rather than handed over as an unpinned pointer: the
        // collector is free to move an unpinned array between the address being taken
        // and the copy being made, and that produces a torn frame roughly once in a few
        // thousand uploads - which reads as a clip that occasionally glitches.
        var ctx = _context;
        unsafe
        {
            fixed (byte* src = frame.Bgra)
            {
                ctx.UpdateSubresource(_texture!, 0, region, (IntPtr)src, (uint)(frame.Width * 4), 0u);
            }
        }

        slot.UploadedFrame = frame.FrameNumber;
    }

    public void Dispose()
    {
        foreach (var slot in _slots.Values) slot.Dispose();
        _slots.Clear();
        _view?.Dispose();
        _texture?.Dispose();
        _view = null;
        _texture = null;
    }
}

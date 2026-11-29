using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SchoolVJ.App;

/// <summary>
/// Carries preview frames from the render thread to the operator's screen.
///
/// The render thread produces a frame as a plain BGRA byte array and must not
/// touch a WPF object, so the two are joined here: <see cref="Offer"/> takes the
/// array on the render thread, and <see cref="Drain"/> writes it into the
/// <see cref="WriteableBitmap"/> on the UI thread.
///
/// Two properties are load-bearing, and both were got wrong at some point:
///
///   - A frame must be WRITTEN every time it arrives, even when its byte count
///     is the same as the last. <see cref="WriteableBitmap.WritePixels"/> is
///     also what marks the surface dirty and makes the view repaint, so treating
///     an unchanged size as "nothing to publish" freezes the operator's window
///     on the very first frame while the engine happily keeps rendering. The
///     size only ever changes when the preview is resized, so that check was
///     true for every frame after the first.
///
///   - A frame in flight is owned by exactly one thread at a time. The slot
///     under the lock holds it until the UI thread takes it; from that moment it
///     is the UI thread's, so the render thread cannot write into a buffer WPF
///     is still reading. Only one frame is ever held, and a new arrival replaces
///     it rather than queueing behind it: a live preview wants the newest frame,
///     and letting a backlog build would make the operator watch the show in the
///     past while the queue grew without bound.
/// </summary>
public sealed class PreviewPublisher
{
    private readonly object _lock = new();
    private byte[]? _pending;
    private int _pendingW;
    private int _pendingH;
    private bool _drainArmed;

    private readonly Action<Action>? _post;
    private WriteableBitmap? _bitmap;
    private int _published;

    /// <param name="post">
    /// Hands a UI-thread action to the dispatcher. Null when there is no
    /// dispatcher to hand it to, which is what the tests do - they call
    /// <see cref="Drain"/> themselves, which is the same code path minus the
    /// queueing.
    /// </param>
    public PreviewPublisher(Action<Action>? post = null) => _post = post;

    /// <summary>The live preview surface, or null before the first frame.</summary>
    public WriteableBitmap? Bitmap => _bitmap;

    /// <summary>How many frames have been written. One per arrival, always.</summary>
    public int Published => _published;

    /// <summary>Raised on the UI thread when the surface changes size.</summary>
    public event Action<int, int>? Resized;

    /// <summary>Runs on the render thread. Accepts one frame, replacing any not yet taken.</summary>
    public void Offer(int width, int height, byte[] bgra)
    {
        int stride = width * 4;
        if (stride * height != bgra.Length)
        {
            throw new ArgumentException(
                $"a {width}x{height} BGRA frame is {stride * height} bytes, got {bgra.Length}",
                nameof(bgra));
        }

        bool arm;
        lock (_lock)
        {
            _pending = bgra;
            _pendingW = width;
            _pendingH = height;
            arm = !_drainArmed;
            _drainArmed = true;
        }
        if (arm) _post?.Invoke(Drain);
    }

    /// <summary>Runs on the UI thread. Writes every frame waiting, then stands down.</summary>
    public void Drain()
    {
        while (true)
        {
            byte[]? bgra;
            int w, h;
            lock (_lock)
            {
                bgra = _pending;
                w = _pendingW;
                h = _pendingH;
                _pending = null;
                if (bgra is null)
                {
                    _drainArmed = false;
                    return;
                }
            }
            // The buffer is now exclusively this thread's: the slot that held it
            // was emptied under the lock, so no other thread can write into it
            // while WPF is reading.
            Blit(w, h, bgra);
        }
    }

    private void Blit(int width, int height, byte[] bgra)
    {
        if (_bitmap is null ||
            _bitmap.PixelWidth != width || _bitmap.PixelHeight != height)
        {
            _bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
            // Hand the new surface to the view exactly once. Reassigning
            // Image.Source every frame would rebuild the visual each time.
            Resized?.Invoke(width, height);
        }

        // WritePixels locks, copies, unlocks and marks the dirty region in one
        // call on the UI thread, so the render thread never sees a half-written
        // frame. The bitmap is deliberately never frozen: a frozen
        // WriteableBitmap is immutable and the next frame could not be written
        // into it.
        _bitmap.WritePixels(new Int32Rect(0, 0, width, height), bgra, width * 4, 0);
        _published++;
    }
}

using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SchoolVJ.App;

namespace SchoolVJ.Tests;

/// <summary>
/// The preview hand-over, measured on the pixels that actually reach the surface.
/// </summary>
/// <remarks>
/// <para><b>Why this is tested at all.</b> The preview is the operator's only view of
/// the show, and a frozen preview is indistinguishable from a broken renderer: the
/// engine keeps reporting frames, the status bar keeps counting them, the projector
/// keeps working, and nothing anywhere says "the operator has been looking at the
/// first frame for an hour". The bug this exists to pin was a size check that
/// treated an unchanged frame as one with nothing to publish - true for every frame
/// after the first, because the size only changes when the preview is resized.</para>
///
/// <para><b>Why the pixels are read back rather than a counter trusted.</b>
/// <c>Published</c> counts calls to <c>WritePixels</c>, which is the call that was
/// being skipped - so a test that asserted only the counter could be satisfied by a
/// method that writes nothing. <see cref="ReadBack"/> copies the buffer WPF is
/// actually presenting, so the assertion is about what an operator would see.</para>
///
/// <para><b>Why each test runs on one thread.</b> A WPF object belongs to the thread
/// that created it, and <see cref="WriteableBitmap"/> is no exception, so the
/// publisher and the assertions share a single STA thread. There is no dispatcher
/// here: the publisher is given no post delegate and the test drains it directly,
/// which exercises the same lock and the same write.</para>
/// </remarks>
public sealed class PreviewPublisherTests
{
    /// <summary>Frames the tests publish. Enough that a per-frame skip is visible.</summary>
    private const int Frames = 5;

    // ------------------------------------------------------------------ writing ---

    [Fact]
    public void Every_arrival_is_written_even_when_the_size_never_changes() => OnSta(() =>
    {
        var pub = new PreviewPublisher();
        var first = Solid(8, 8, 10, 20, 30);

        pub.Offer(8, 8, first);
        pub.Drain();
        Assert.Equal(new byte[] { 10, 20, 30, 255 }, ReadBack(pub.Bitmap!, 0, 0));

        // Same dimensions, same byte count - the case that used to be skipped.
        for (int i = 1; i < Frames; i++)
        {
            var frame = Solid(8, 8, (byte)(40 + i), 50, 60);
            pub.Offer(8, 8, frame);
            pub.Drain();
        }

        Assert.Equal(Frames, pub.Published);

        // The last frame must be the one on the surface, not the first: a publisher
        // that wrote the same array five times would also report five writes.
        Assert.Equal(new byte[] { 40 + Frames - 1, 50, 60, 255 }, ReadBack(pub.Bitmap!, 0, 0));
    });

    [Fact]
    public void A_smaller_frame_entirely_replaces_the_one_waiting() => OnSta(() =>
    {
        var pub = new PreviewPublisher();

        // Two arrivals before a drain. A live preview wants the newest; queueing
        // would let the operator fall behind and grow the mailbox.
        pub.Offer(8, 8, Solid(8, 8, 1, 1, 1));
        pub.Offer(8, 8, Solid(8, 8, 9, 9, 9));
        pub.Drain();

        Assert.Equal(1, pub.Published);
        Assert.Equal(new byte[] { 9, 9, 9, 255 }, ReadBack(pub.Bitmap!, 0, 0));

        // Standing down must not consume anything: the slot is empty and stays empty.
        pub.Drain();
        Assert.Equal(1, pub.Published);
    });

    [Fact]
    public void Draining_after_each_arrival_publishes_every_frame() => OnSta(() =>
    {
        var pub = new PreviewPublisher();
        for (int i = 0; i < Frames; i++)
        {
            pub.Offer(8, 8, Solid(8, 8, (byte)(i + 1), 0, 0));
            pub.Drain();
            Assert.Equal(new byte[] { (byte)(i + 1), 0, 0, 255 }, ReadBack(pub.Bitmap!, 0, 0));
        }
        Assert.Equal(Frames, pub.Published);
    });

    // ------------------------------------------------------------------- surface ---

    [Fact]
    public void The_surface_is_created_once_and_reported_on_resize() => OnSta(() =>
    {
        var pub = new PreviewPublisher();
        var sizes = new List<(int W, int H)>();
        pub.Resized += (w, h) => sizes.Add((w, h));

        for (int i = 0; i < Frames; i++)
        {
            pub.Offer(8, 8, Solid(8, 8, 1, 2, 3));
            pub.Drain();
        }
        Assert.Equal(new[] { (8, 8) }, sizes);
        var first = pub.Bitmap;

        // A genuine resize rebuilds the surface and says so exactly once, because
        // the view is handed the new Image.Source once and not per frame.
        pub.Offer(16, 4, Solid(16, 4, 4, 5, 6));
        pub.Drain();
        pub.Offer(16, 4, Solid(16, 4, 4, 5, 7));
        pub.Drain();

        Assert.Equal(new[] { (8, 8), (16, 4) }, sizes);
        Assert.NotSame(first, pub.Bitmap);
        Assert.Equal(16, pub.Bitmap!.PixelWidth);
        Assert.Equal(4, pub.Bitmap.PixelHeight);
        Assert.Equal(new byte[] { 4, 5, 7, 255 }, ReadBack(pub.Bitmap, 0, 0));
    });

    [Fact]
    public void A_frame_whose_size_disagrees_with_its_bytes_is_refused() => OnSta(() =>
    {
        var pub = new PreviewPublisher();

        // Caught here rather than at WritePixels, where it would be a much less
        // obvious failure: the write would read past the end of the array.
        var tooShort = Assert.Throws<ArgumentException>(() => pub.Offer(8, 8, new byte[8 * 8 * 4 - 1]));
        Assert.Contains("8x8", tooShort.Message);

        Assert.Equal(0, pub.Published);
        Assert.Null(pub.Bitmap);
    });

    [Fact]
    public void Nothing_is_published_before_the_first_frame() => OnSta(() =>
    {
        var pub = new PreviewPublisher();
        Assert.Null(pub.Bitmap);
        Assert.Equal(0, pub.Published);
        pub.Drain();
        Assert.Equal(0, pub.Published);
    });

    // ------------------------------------------------------------------- helpers ---

    /// <summary>A BGRA frame filled with one colour.</summary>
    private static byte[] Solid(int w, int h, byte b, byte g, byte r)
    {
        var px = new byte[w * h * 4];
        for (int i = 0; i < px.Length; i += 4)
        {
            px[i] = b;
            px[i + 1] = g;
            px[i + 2] = r;
            px[i + 3] = 255;
        }
        return px;
    }

    /// <summary>
    /// Reads the surface back through WPF and returns one pixel as B, G, R, A. Copying
    /// out of the <see cref="WriteableBitmap"/> is the only way to see what was
    /// written without trusting the write's own return path.
    /// </summary>
    private static byte[] ReadBack(WriteableBitmap bmp, int x, int y)
    {
        var one = new byte[4];
        bmp.CopyPixels(new Int32Rect(x, y, 1, 1), one, 4, 0);
        return one;
    }

    private static void OnSta(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var ready = new ManualResetEventSlim();
                dispatcher.BeginInvoke(() => ready.Set());
                ready.Wait(5000);

                body();

                dispatcher.InvokeShutdown();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
            Name = "PreviewPublisherTests STA",
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(20));

        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}

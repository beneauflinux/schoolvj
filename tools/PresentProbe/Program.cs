using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using SchoolVJ.Core;
using SchoolVJ.Core.Sources;
using SchoolVJ.Engine;
using SchoolVJ.Graphics;
using Vortice.Direct3D11;
using Vortice.DXGI;

// Present-path probe.
//
// The engine composites the layer stack into a float render target, then copies
// that target into a swap chain back buffer. If the two are not a legal copy
// pair, D3D11 drops the copy - and because the D3D11 debug layer is normally not
// installed, it drops it SILENTLY. The call returns success, the render loop
// reports no error, the heartbeat looks healthy, and the projector shows a
// frozen or black frame.
//
// So this probe drives a real show and measures the swap chain's pixels rather
// than trusting any call's return value. It is the check that proves the
// projector is genuinely being fed.

Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.WriteLine("SchoolVJ present probe");
Console.WriteLine(new string('=', 72));

using var gfx = new GraphicsDevice();
var monitors = gfx.EnumerateMonitors();
if (monitors.Count == 0) { Console.Error.WriteLine("no monitors"); return 1; }

const int W = 320, H = 180;
var m = monitors[0];
var ctx = gfx.Context;

bool ok = true;
void Check(string label, bool pass, string detail)
{
    Console.WriteLine($"[{(pass ? "PASS" : "FAIL")}] {label}: {detail}");
    ok &= pass;
}

var surface = new OutputSurface(gfx, "SchoolVJ present probe");
surface.Create(m.Left, m.Top, W, H);

var back = surface.SwapChain!.GetBuffer<Vortice.Direct3D11.ID3D11Texture2D>(0);
Console.WriteLine($"back buffer format  : {back.Description.Format}");
Console.WriteLine($"swap chain          : {W}x{H} at ({m.Left},{m.Top}) on {m.DeviceName}");

// ---------------------------------------------------- measurement self-test ---
// Before believing any readback, prove it can see a known value. Clear the back
// buffer directly to a known colour and read it back.
ctx.ClearRenderTargetView(surface.BackBufferView!, new Vortice.Mathematics.Color4(0.25f, 0.5f, 0.75f, 1f));
var sanity = ReadCentre(gfx, back, W, H);
if (sanity is null)
{
    Console.WriteLine("back buffer format cannot be read back; probe cannot measure this path");
    back.Dispose();
    surface.Dispose();
    return 1;
}
Check("readback works", Math.Abs(sanity.Value.R - 0.25f) < 0.02f,
      $"direct clear read back as {sanity.Value.R:F3}");

// ------------------------------------------ a real show onto a real surface ---
// Same code path as ShowEngine.RenderLayers: queue every layer of the demo show
// into a float target at the output's size, then copy that into the swap chain.
var show = DemoShowFactory.Create();
var renderOutput = show.Outputs.First(o => o.Enabled && !o.IsPreview);

using var renderer = new FrameRenderer(gfx);
using var target = new RenderTarget(gfx.Device, W, H, Format.R16G16B16A16_Float);

float RenderFrameAt(float time)
{
    var frame = new FrameContext
    {
        Time = time,
        Dt = 1f / 60f,
        Frame = (ulong)(time * 60),
        Aspect = W / (float)H,
        Playing = true,
        MasterIntensity = 1f,
    };

    renderer.BeginOutput(target, 0f);
    foreach (var layerId in renderOutput.LayerIds)
    {
        var layer = show.FindLayer(layerId);
        if (layer is null || !layer.Enabled) continue;
        var source = show.SourceOfLayer(layer);
        if (source is null || !source.Enabled) continue;

        source.Advance(frame.Time, frame.Dt);
        var data = default(InstanceData);
        source.WriteInstance(ref data, frame);
        float opacity = MathUtil.Clamp01(layer.Opacity.Evaluate(frame.Time, frame));
        data.ColorMod = data.ColorMod with { W = data.ColorMod.W * opacity };
        renderer.Queue(source.Shader, layer.Blend, data);
    }
    renderer.Flush(target);
    return time;
}

RenderFrameAt(0f);
ctx.CopyResource(back, target.Texture);
var lit = CountLit(gfx, back, W, H, out float peak);
Check(
    "demo show reaches the swap chain",
    lit > 0,
    $"{lit * 100.0 / (W * H):F1}% of the back buffer carries light, peak {peak:F3}");

// Animation must reach the swap chain too, not just a first frame.
RenderFrameAt(2.5f);
ctx.CopyResource(back, target.Texture);
var litLater = CountLit(gfx, back, W, H, out _);
Check(
    "animation reaches the swap chain",
    litLater > 0,
    $"after t=2.5s: {litLater * 100.0 / (W * H):F1}% lit");

// ------------------------------------------------------------- present runs ---
try
{
    surface.Present(0);
    Check("present completes", true, "swap chain presented without throwing");
}
catch (Exception ex)
{
    Check("present completes", false, $"{ex.GetType().Name}: {ex.Message}");
}

back.Dispose();
surface.Dispose();

// -------------------------------------------------- motion rate vs targets ---
// A source's spin and orbit are INTEGRATED state: SourceNode.Advance adds
// SpinSpeed * dt to an accumulator, rather than reading the angle off the show
// time. That choice is what makes the integrator's call site load-bearing - step
// it once per draw target instead of once per frame and every source on a layer
// carried by the preview as well as a projector turns at twice its requested
// rate, once per extra output.
//
// This cannot be caught in a still, and it is not visible in the frame rate, so
// it is measured directly: the demo show carries one preview output and one
// screen output, and RenderOnce drives both through the production RenderShow.
// The integrator is fed a fixed 1/60 s per call, so 60 calls is one second and
// the angle it must arrive at is exactly SpinSpeed.
Console.WriteLine();
Console.WriteLine("motion rate");

var spinSource = show.Sources.FirstOrDefault(s => s is BeamSource)
                 ?? show.Sources.FirstOrDefault();
if (spinSource is null)
{
    Check("demo show has a source to spin", false, "no sources in the demo show");
}
else
{
    // 100 deg/s: not a multiple of 360, so a 2x or 3x step lands somewhere
    // unmistakable, and not 360, which would wrap to zero and be
    // indistinguishable from never having advanced at all.
    const float Spin = 100f;
    spinSource.SpinSpeed = new AnimatedParam(Spin, -1440f, 1440f);
    spinSource.ResetMotion();

    // renderInBackground: false, because this probe drives the frames itself. On a live
    // engine RenderOnce races the render thread, and the two of them disagreed in a way
    // that looked exactly like a counting bug - see the multi-output section.
    using var engine = new ShowEngine(renderInBackground: false);
    engine.PreviewEnabled = true;
    // Without this the screen output resolves no monitor and renders nothing, so the
    // claim in the comment above - that both draw targets are driven - is false. The
    // check below still holds without it, because it measures the source's angle and
    // that is integrated in StepSources before the output loop runs either way. It is
    // called here so the premise is true as well as the measurement.
    engine.RefreshMonitors();
    for (int i = 0; i < 60; i++) engine.RenderOnce(show);
    float angle = spinSource.MotionAngle;

    // One second of wall time at 1/60 per frame must turn exactly 100 degrees.
    Check(
        "one frame of motion per RenderOnce, not one per output",
        Math.Abs(angle - Spin) < 1f,
        $"60 frames moved the spin to {angle:F2} deg, expected {Spin:F2} " +
        $"(a per-output step would report about {Spin * 2f:F0})");
}

// ------------------------------------------------- output geometry reaches the engine ---
// ShowEngine decides per output whether to take the raw CopyResource or run the
// projection-mapping pass. RenderProbe measures that pass against an off-screen target;
// this measures the DECISION, driven through the production RenderShow, because the
// failure it exists to catch is the engine quietly taking the copy path for an output
// that asked to be mapped. That failure is silent in every other respect: a projector
// shows the whole frame while the operator has masked a quarter of it, the log is clean,
// the heartbeat is healthy and the frame rate is unchanged.
//
// The measurement is taken from PreviewReady rather than from a projector's back
// buffer, and the reason is precision rather than impossibility. A back buffer belongs
// to its swap chain and the engine exposes no way to read one, so the only route to it
// is a screenshot of the monitor, which arrives quantised to 8 bits in display space -
// fine for "is this screen red or blue", hopeless for "is this mask within two pixels
// of the quarter line". The preview runs the same output pass, because an operator
// drags corner handles over it, so measuring it measures the same code at full float
// precision.
//
// An earlier version of this comment claimed a screenshot could not be used at all,
// because on this machine it measures the desktop, which stays lit at exactly the same
// pixel count whether the mask is on or off. That was a misdiagnosis, and the cause is
// worth recording because it is the more useful half of this comment: ShowEngine
// enumerates monitors when its render loop starts, RenderOnce never starts one, and
// without RefreshMonitors() no monitor resolves, no window is opened, and the capture
// measures the desktop. A missing method call looked exactly like an unreadable
// back buffer. See the multi-output section below, which calls RefreshMonitors() and
// gets the projector's own pixels.
//
// The preview is a legitimate thing to measure precisely because the engine now runs the
// output pass on it: an operator drags corner handles over the preview, so the preview
// has to show the mapping or it cannot be steered.
//
// The claim is absolute rather than comparative, which is what makes it worth anything:
// with a mask over the middle half, NO pixel well outside that half may be lit. That
// holds whatever the content happens to be, and it fails outright if the pass is skipped.
Console.WriteLine();
Console.WriteLine("output geometry through the engine");

var mapShow = DemoShowFactory.Create();
var mapPreview = mapShow.Outputs.FirstOrDefault(o => o.IsPreview && o.Enabled);
if (mapPreview is null)
{
    Check("the demo show has a preview output to map", false, "no enabled preview output");
}
else
{
    PreviewFrame? last = null;
    using var mapEngine = new ShowEngine(renderInBackground: false)
    {
        PreviewEnabled = true,
        PreviewWidth = 320,
        // Infinite, so the preview's own throttle cannot swallow a frame. It exists to
        // stop a 30 fps readback competing with the projector, which is a real concern
        // in the app and irrelevant here: these frames are milliseconds apart, so a
        // single throttle tick can leave nothing to measure and the check throws instead
        // of failing with a number.
        PreviewFps = 0,
    };
    mapEngine.PreviewReady += f => last = f;

    // Lit pixels of the published preview, split by where they sit relative to a box the
    // caller names. The box is a parameter rather than a constant for a reason worth
    // recording: a checker with the box hardcoded to the middle half reports correctly
    // lit pixels as escapes the moment the mask is given a larger one. An earlier version
    // did exactly that and blamed the renderer for 908 pixels that were inside the mask.
    //
    // The band straddling the box's own edge counts as neither. A mask landing exactly on
    // a quarter of the frame has a lit pixel along each of its four sides, and counting
    // them as escapes measures the check's own tolerance rather than the render. Only the
    // far outside is evidence of anything.
    // Two pixels of slack on each edge of the box, so the mask's own boundary is not
    // counted as an escape. Two, not one: the quarter marks do not land on a pixel centre
    // at every size, so a single pixel of slack is a coin toss.
    const int TOL = 2;
    (int Inside, int FarOutside, int Total) Measure(PreviewFrame p, float lo, float hi)
    {
        int w = p.Width, h = p.Height;
        int l = (int)(lo * w), r = (int)(hi * w);
        int t = (int)(lo * h), b = (int)(hi * h);
        int inside = 0, far = 0, total = 0;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                int luma = (p.Bgra[o + 2] * 54 + p.Bgra[o + 1] * 183 + p.Bgra[o] * 18) >> 8;
                if (luma < 12) continue;
                total++;
                if (x > l + TOL && x < r - TOL && y > t + TOL && y < b - TOL) inside++;
                else if (x < l - TOL || x >= r + TOL || y < t - TOL || y >= b + TOL) far++;
            }
        }
        return (inside, far, total);
    }

    PreviewFrame Render()
    {
        last = null;
        for (int i = 0; i < 4; i++) mapEngine.RenderOnce(mapShow);
        return last ?? throw new InvalidOperationException("the engine published no preview frame");
    }

    // Baseline: no mask. Its job is to prove the preview carries a picture at all and
    // lights pixels outside the box - without that, "nothing outside the box" would be
    // true of a black preview and the next check would pass for the wrong reason.
    mapPreview.Mask = MaskShape.None;
    mapPreview.MaskPoints.Clear();
    var baseline = Measure(Render(), 0.25f, 0.75f);

    Check(
        "the engine publishes a preview with light outside the mask box",
        baseline.Total > 0 && baseline.FarOutside > 0,
        $"{baseline.Total} lit pixels, {baseline.FarOutside} of them well outside the middle half " +
        $"(a black preview would make every check below pass for free)");

    // Now the mask. Same show, same frames; only the output's mask differs.
    mapPreview.Mask = MaskShape.Rectangle;
    mapPreview.MaskPoints.Clear();
    mapPreview.MaskPoints.Add(new Vec2(0.25f, 0.25f));
    mapPreview.MaskPoints.Add(new Vec2(0.75f, 0.75f));
    mapPreview.MaskFeather = new AnimatedParam(0f, 0f, 0.5f);
    var masked = Measure(Render(), 0.25f, 0.75f);

    Check(
        "a mask on an output is applied on the way out",
        masked.FarOutside == 0 && masked.Inside > 0,
        $"{masked.Inside} lit pixels inside the middle half, {masked.FarOutside} well outside it; " +
        $"an engine that ignored the mask would show the {baseline.FarOutside} it had before");

    // And the mask has to be the size it was asked for, not merely present: a mask that
    // Confinement alone does not prove the mask is the right SIZE. A mask that had
    // collapsed onto one edge, or a pass that drew a fixed quarter no matter what it was
    // asked for, would also light nothing outside the box.
    //
    // The claim has to be made against a second, different box rather than against a
    // computed percentage of the lit pixels, and the reason is arithmetic: once nothing
    // escapes, the lit pixels are *all* inside the box, so any ratio of lit pixels to
    // lit pixels is 100% and carries no information at all. An earlier version of this
    // check reported exactly that, and passed for the wrong reason.
    //
    // So: ask for a box of a quarter of the frame, then for one of 56%, and require the
    // lit count to grow with it. Content that is not uniform across the frame makes the
    // ratio less than the area ratio, so the threshold is loose on purpose - what it
    // excludes is a mask of the wrong size, not a show with a hot corner.
    mapPreview.MaskPoints.Clear();
    mapPreview.MaskPoints.Add(new Vec2(0.125f, 0.125f));
    mapPreview.MaskPoints.Add(new Vec2(0.875f, 0.875f));
    var bigger = Measure(Render(), 0.125f, 0.875f);

    Check(
        "a larger mask admits more of the frame, through the engine",
        bigger.FarOutside == 0 && bigger.Inside > masked.Inside * 1.5,
        $"{masked.Inside} lit pixels in the middle half against {bigger.Inside} in the " +
        $"three-quarters box ({bigger.FarOutside} well outside it)");

    // A mapping pass that could not be switched off would be a worse bug than one that
    // could not be switched on, so the plain path is checked for still being plain.
    mapPreview.Mask = MaskShape.None;
    mapPreview.MaskPoints.Clear();
    var restored = Measure(Render(), 0.25f, 0.75f);

    Check(
        "an unmapped output is a whole frame again",
        restored.FarOutside > 0,
        $"{restored.FarOutside} lit pixels well outside the middle half once the mask is off, " +
        $"against {masked.FarOutside} with it on");
}
Console.WriteLine();

// ------------------------------------------------- two projectors, two monitors ---
// Everything above drives one surface, and a single output cannot express most of what
// multi-output gets wrong:
//
//   - both outputs sized from the same monitor, so one projector is letterboxed;
//   - both outputs drawing every layer, so both screens show the same show;
//   - one output's mask landing on the other's projector, which is the most likely way
//     the projection-mapping code goes wrong, because a single output cannot express it.
//
// None of those can be stated with one display, so this section runs only when a second
// one is attached, and says so when it is not.
//
// The measurement is a screenshot. A back buffer belongs to its swap chain and the engine
// hands out no way to read one, so CopyFromScreen is the only route to what actually
// reached a screen - and it works, provided the engine has been told which monitors exist
// (RefreshMonitors, below). The screenshots arrive quantised to 8 bits in display space,
// which is fine for everything asked here: each claim is about which screen carries which
// colour and where a mask edge lands, not about a value to two decimals.
Console.WriteLine();
Console.WriteLine("multi-output");

Console.WriteLine($"  displays: {monitors.Count}");
foreach (var mon in monitors)
{
    Console.WriteLine($"    {mon.DeviceName} {mon.Width}x{mon.Height} at ({mon.Left},{mon.Top}) " +
                      $"{mon.RefreshHz:0}Hz primary={mon.IsPrimary} active={mon.IsActive}");
}

if (monitors.Count < 2)
{
    Console.WriteLine("  one display is attached, so the two-projector checks did not run.");
    Console.WriteLine("  They need a second: every failure they catch is impossible to state");
    Console.WriteLine("  with a single output, which is why they were written last.");
}
else
{
    var monA = monitors[0];
    var monB = monitors[1];

    // These two happen to differ in resolution and refresh rate, which is luck rather
    // than design and worth exploiting: a bug that sizes both outputs from one monitor
    // cannot hide behind two identical monitors, because the wrong width is then visible
    // as a gap at the right-hand edge instead of being invisible.
    bool overlaps = monA.Left < monB.Left + monB.Width && monB.Left < monA.Left + monA.Width &&
                    monA.Top < monB.Top + monB.Height && monB.Top < monA.Top + monA.Height;
    bool sameSize = monA.Width == monB.Width && monA.Height == monB.Height;

    Check(
        "two displays are enumerated, sized and placed independently",
        monA.Width > 0 && monA.Height > 0 && monB.Width > 0 && monB.Height > 0 &&
        !overlaps && !sameSize,
        $"{monA.DeviceName} {monA.Width}x{monA.Height} at ({monA.Left},{monA.Top}), " +
        $"{monB.DeviceName} {monB.Width}x{monB.Height} at ({monB.Left},{monB.Top}); " +
        $"overlap={overlaps}, same size={sameSize}");

    // One solid colour per projector. Red and blue rather than two greys, because two
    // greys are indistinguishable from each other and a layer leaking onto the wrong
    // screen would then go unnoticed - whereas a leak turns one screen the colour of the
    // other, which cannot be argued with.
    var multiShow = new Show { Name = "two projector rig" };
    var outA = new OutputNode { Name = "PROJ-A", Enabled = true, MonitorDevice = monA.DeviceName };
    var outB = new OutputNode { Name = "PROJ-B", Enabled = true, MonitorDevice = monB.DeviceName };
    multiShow.Outputs.Add(outA);
    multiShow.Outputs.Add(outB);

    var srcRed = new SolidSource();
    srcRed.Color.SetRgb(1f, 0f, 0f);
    multiShow.AddSource(srcRed, new[] { outA });

    var srcBlue = new SolidSource();
    srcBlue.Color.SetRgb(0f, 0f, 1f);
    multiShow.AddSource(srcBlue, new[] { outB });

    using var multiEngine = new ShowEngine(renderInBackground: false) { PreviewEnabled = false };
    // The render loop is what enumerates monitors, and an offline engine has none, so
    // nobody else will do it. Without this call no output resolves, no window is opened,
    // and the screenshots below return the desktop - which is why an earlier attempt at
    // this section concluded that projector output simply could not be measured.
    multiEngine.RefreshMonitors();
    multiEngine.Log += msg => Console.WriteLine($"    engine: {msg}");
    for (int i = 0; i < 4; i++) multiEngine.RenderOnce(multiShow);

    Check(
        "the engine reports both outputs active",
        multiEngine.Stats.ActiveOutputs == 2 && multiEngine.Stats.LayerCount == 2,
        $"{multiEngine.Stats.ActiveOutputs} outputs and {multiEngine.Stats.LayerCount} layers " +
        $"after 4 frames, against 2 and 2 expected");

    // A screenshot is taken from the screen compositor, which runs behind RenderOnce
    // returning, so give DWM a moment before reading. The probe's own console window is
    // also a top-level window on one of these displays; the output windows are raised
    // best-effort first, and if that fails the numbers below say so rather than passing
    // quietly.
    var owned = Win.OwnWindows();
    foreach (var win in owned) Win.BringToFront(win.Handle);

    static void Settle() => Thread.Sleep(300);

    Settle();
    var shotA = Shot.Grab(monA);
    var shotB = Shot.Grab(monB);
    var mA = shotA.Measure();
    var mB = shotB.Measure();

    // One window per output, each covering the monitor it was pinned to. Compared
    // against the monitor's own rectangle rather than merely "a window exists", because
    // two windows both landing on the first monitor is the exact bug this catches and it
    // is otherwise invisible: both are fullscreen, both are the right size for something.
    var winA = owned.FirstOrDefault(t => t.Title.Contains("PROJ-A", StringComparison.Ordinal));
    var winB = owned.FirstOrDefault(t => t.Title.Contains("PROJ-B", StringComparison.Ordinal));

    static bool Covers(Win32Window? win, MonitorInfo mon) =>
        win is not null &&
        win.Left == mon.Left && win.Top == mon.Top &&
        win.Width == mon.Width && win.Height == mon.Height;

    Check(
        "each output opens a fullscreen window over its own monitor",
        Covers(winA, monA) && Covers(winB, monB),
        $"A \"{winA?.Title}\" at ({winA?.Left},{winA?.Top}) {winA?.Width}x{winA?.Height} " +
        $"against {monA.Width}x{monA.Height} at ({monA.Left},{monA.Top}); " +
        $"B \"{winB?.Title}\" at ({winB?.Left},{winB?.Top}) {winB?.Width}x{winB?.Height} " +
        $"against {monB.Width}x{monB.Height} at ({monB.Left},{monB.Top})");

    // Per-output layer assignment. Red must be on A and only red; blue on B and only
    // blue. A leak shows up twice over: if both outputs drew both layers each screen
    // would be magenta, and if the outputs drew the same layer each screen would be the
    // same colour. Neither is a threshold judgement.
    Check(
        "each projector shows only the layers assigned to it",
        mA.Count > 0 && mA.MeanR > 200 && mA.MeanG < 12 && mA.MeanB < 12 &&
        mB.Count > 0 && mB.MeanB > 200 && mB.MeanR < 12 && mB.MeanG < 12,
        $"A mean rgb ({mA.MeanR:F0},{mA.MeanG:F0},{mA.MeanB:F0}) over {mA.Count} lit samples; " +
        $"B ({mB.MeanR:F0},{mB.MeanG:F0},{mB.MeanB:F0}) over {mB.Count}");

    // Each output reaches the edges of the monitor it was given, at that monitor's own
    // resolution. This is where a shared render size shows: sized from the wrong
    // monitor, B's picture stops 640 pixels short of its right-hand edge instead of
    // filling it, and nothing else in this section would have noticed.
    const int TOLPX = 10;
    static bool Fills(MonitorSample s, MonitorInfo mon) =>
        s.Count > 0 &&
        s.X0 <= TOLPX && s.Y0 <= TOLPX &&
        s.X1 >= mon.Width - TOLPX && s.Y1 >= mon.Height - TOLPX;

    Check(
        "an unmasked output fills its own monitor at that monitor's resolution",
        Fills(mA, monA) && Fills(mB, monB),
        $"A lit bounds ({mA.X0},{mA.Y0})-({mA.X1},{mA.Y1}) in {monA.Width}x{monA.Height}; " +
        $"B ({mB.X0},{mB.Y0})-({mB.X1},{mB.Y1}) in {monB.Width}x{monB.Height}");

    // Finally the masks, which differ from each other in axis, size and position, and are
    // predicted in each output's OWN monitor pixels. One check, three properties: that a
    // mask belongs to its output rather than leaking to the other projector, that it is
    // the size it was asked for, and that the normalised geometry lands on the right
    // screen at the right scale. Sharing one mask between the outputs puts both
    // projectors in the same place; sizing one from the other puts the picture in the
    // wrong place on the wrong screen, which the bounds below give away immediately.
    outA.Mask = MaskShape.Rectangle;
    outA.MaskPoints.Clear();
    outA.MaskPoints.Add(new Vec2(0f, 0f));
    outA.MaskPoints.Add(new Vec2(0.4f, 1f));
    outA.MaskFeather = new AnimatedParam(0f, 0f, 0.5f);

    outB.Mask = MaskShape.Rectangle;
    outB.MaskPoints.Clear();
    outB.MaskPoints.Add(new Vec2(0f, 0f));
    outB.MaskPoints.Add(new Vec2(1f, 0.3f));
    outB.MaskFeather = new AnimatedParam(0f, 0f, 0.5f);

    for (int i = 0; i < 4; i++) multiEngine.RenderOnce(multiShow);
    Settle();
    var kA = Shot.Grab(monA).Measure();
    var kB = Shot.Grab(monB).Measure();

    // Mask space is Y up and a screenshot's rows run top down, so a mask over the bottom
    // 30% of the frame is the bottom 30% of the rows. Getting this backwards would make
    // the check fail for a correct renderer, which is worse than not having it, so the
    // asymmetry is stated rather than left to be inferred.
    int wantColA = (int)(monA.Width * 0.4f);
    int wantBandB = (int)(monB.Height * 0.3f);

    bool columnA = kA.Count > 0 &&
                   kA.X0 <= TOLPX && Math.Abs(kA.X1 - wantColA) <= TOLPX &&
                   kA.Y0 <= TOLPX && kA.Y1 >= monA.Height - TOLPX;
    bool bandB = kB.Count > 0 &&
                 kB.X0 <= TOLPX && kB.X1 >= monB.Width - TOLPX &&
                 kB.Y1 >= monB.Height - TOLPX && Math.Abs(kB.Y0 - (monB.Height - wantBandB)) <= TOLPX;

    Check(
        "each projector's mask lands on its own projector, at its own size",
        columnA && bandB,
        $"A lit bounds ({kA.X0},{kA.Y0})-({kA.X1},{kA.Y1}) against a left {wantColA}px column " +
        $"of {monA.Width}; B ({kB.X0},{kB.Y0})-({kB.X1},{kB.Y1}) against a bottom " +
        $"{wantBandB}px band of {monB.Height} (bottom edge {monB.Height})");

    // --------------------------------------------------- reassigning a projector ---
    // The OUTPUTS panel's MONITOR combo does exactly one thing: it rewrites the selected
    // output's MonitorDevice and pushes the show. That is only worth having if the engine
    // honours the new pin while running, so this measures the reassignment rather than
    // trusting that it was stored.
    //
    // The failure it catches is specific and quiet. A surface is cached per output id and
    // its window is positioned when it is created; if either were keyed off the assignment
    // that was in force at creation, the show would carry the new device name, the OUTPUTS
    // row would display it, and the projector would still be on the old screen. Nothing
    // about the model or the log would be wrong. Only the wall would.
    //
    // Both displays are captured before and after, so the claim is that the picture MOVED
    // and not merely that it is somewhere afterwards: a check that only looked at the final
    // state would pass without the move ever happening.
    //
    // What is asserted about PROJ-B is its window rectangle, not its pixels. Both outputs
    // now point at the same display and both are fullscreen there, so one is stacked over
    // the other and the lower one cannot be seen at all - a pixel claim about B would be
    // unsatisfiable by any correct renderer. Its rectangle is unambiguous, and it is the
    // thing that a "both outputs got resized together" bug would actually break.
    var beforeA = Shot.Grab(monA).Measure();
    var beforeB = Shot.Grab(monB).Measure();

    Win32Window? RectOf(string tag) => Win.OwnWindows()
        .FirstOrDefault(w => w.Title.Contains(tag, StringComparison.Ordinal));

    var bWinBefore = RectOf("PROJ-B");

    // Point PROJ-A at the other display, exactly as the combo box does.
    outA.MonitorDevice = monB.DeviceName;
    for (int i = 0; i < 4; i++) multiEngine.RenderOnce(multiShow);
    Settle();

    // The output windows have to be raised again: the reassignment is the sort of change
    // that can leave one behind whatever else is on top of it.
    foreach (var win in Win.OwnWindows()) Win.BringToFront(win.Handle);
    Settle();

    var afterA = Shot.Grab(monA).Measure();
    var afterB = Shot.Grab(monB).Measure();

    var aWinAfter = RectOf("PROJ-A");
    var bWinAfter = RectOf("PROJ-B");

    // "Red" is defined once and reused, and the screen PROJ-A leaves is only required to
    // stop being red rather than to become black. Once the window moves away the desktop
    // is exposed, and this machine's wallpaper is a dark grey with a blue channel around
    // 46 - so an assertion of the form "the vacated display is dark" fails against a
    // correct renderer for reasons that have nothing to do with the renderer.
    static bool IsRed(MonitorSample s) => s.MeanR > 200 && s.MeanB < 12;

    bool redWasOnA = IsRed(beforeA);
    bool redLeftA = !IsRed(afterA);
    bool redArrivedOnB = IsRed(afterB);
    bool aMovedToB = Covers(aWinAfter, monB);
    bool bUndisturbed = Covers(bWinAfter, monB) && Covers(bWinBefore, monB);

    Check(
        "reassigning an output moves that projector to the other display, live",
        redWasOnA && redLeftA && redArrivedOnB && aMovedToB && bUndisturbed,
        $"PROJ-A moved {monA.DeviceName} -> {monB.DeviceName}: " +
        $"{monA.DeviceName} was rgb ({beforeA.MeanR:F0},{beforeA.MeanG:F0},{beforeA.MeanB:F0}) " +
        $"and is now ({afterA.MeanR:F0},{afterA.MeanG:F0},{afterA.MeanB:F0}); " +
        $"{monB.DeviceName} is now ({afterB.MeanR:F0},{afterB.MeanG:F0},{afterB.MeanB:F0}). " +
        $"PROJ-A window now \"{aWinAfter}\" (want {monB.Width}x{monB.Height} at " +
        $"({monB.Left},{monB.Top})); PROJ-B is occluded by it and is checked by rectangle: " +
        $"\"{bWinAfter}\"");
}


Console.WriteLine();
Console.WriteLine(ok ? "RESULT: OK" : "RESULT: FAILURES");
return ok ? 0 : 1;

// ------------------------------------------------------------------ helpers ---

/// <summary>Counts back-buffer pixels carrying light, and reports the peak channel.</summary>
static int CountLit(GraphicsDevice gfx, Vortice.Direct3D11.ID3D11Texture2D tex, int w, int h, out float peak)
{
    var ctx = gfx.Context;
    var d = tex.Description;
    var sd = new Texture2DDescription
    {
        Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1,
        Format = d.Format,
        SampleDescription = new SampleDescription(1, 0),
        Usage = Vortice.Direct3D11.ResourceUsage.Staging,
        BindFlags = BindFlags.None,
        CPUAccessFlags = Vortice.Direct3D11.CpuAccessFlags.Read,
    };
    using var staging = gfx.Device.CreateTexture2D(sd);
    ctx.CopyResource(staging, tex);
    var m = ctx.Map(staging, 0, Vortice.Direct3D11.MapMode.Read, Vortice.Direct3D11.MapFlags.None);

    var b = m.DataPointer;
    int stride = (int)m.RowPitch;
    bool isFloat = d.Format == Format.R16G16B16A16_Float;

    int lit = 0;
    peak = 0f;
    for (int y = 0; y < h; y += 2)
    {
        int rowOff = y * stride;
        for (int x = 0; x < w; x += 2)
        {
            float r, g, bl;
            if (isFloat)
            {
                int o = rowOff + x * 8;
                r = HalfToFloat((ushort)Marshal.ReadInt16(b, o));
                g = HalfToFloat((ushort)Marshal.ReadInt16(b, o + 2));
                bl = HalfToFloat((ushort)Marshal.ReadInt16(b, o + 4));
            }
            else
            {
                int o = rowOff + x * 4;
                r = Marshal.ReadByte(b, o) / 255f;
                g = Marshal.ReadByte(b, o + 1) / 255f;
                bl = Marshal.ReadByte(b, o + 2) / 255f;
            }
            float lum = 0.2126f * r + 0.7152f * g + 0.0722f * bl;
            if (lum > 0.02f) lit++;
            if (lum > peak) peak = lum;
        }
    }
    ctx.Unmap(staging, 0);
    return lit;
}

/// <summary>Reads the centre pixel of the swap chain back buffer, as floats.</summary>
static (float R, float G, float B)? ReadCentre(GraphicsDevice gfx, Vortice.Direct3D11.ID3D11Texture2D tex, int w, int h)
{
    var ctx = gfx.Context;
    var d = tex.Description;
    var sd = new Texture2DDescription
    {
        Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1,
        Format = d.Format,
        SampleDescription = new SampleDescription(1, 0),
        Usage = Vortice.Direct3D11.ResourceUsage.Staging,
        BindFlags = BindFlags.None,
        CPUAccessFlags = Vortice.Direct3D11.CpuAccessFlags.Read,
    };
    using var staging = gfx.Device.CreateTexture2D(sd);
    ctx.CopyResource(staging, tex);
    var m = ctx.Map(staging, 0, Vortice.Direct3D11.MapMode.Read, Vortice.Direct3D11.MapFlags.None);
    var b = m.DataPointer;
    int stride = (int)m.RowPitch;

    (float, float, float) result;
    if (d.Format == Format.R16G16B16A16_Float)
    {
        int off = (h / 2) * stride + (w / 2) * 8;
        result = (
            HalfToFloat((ushort)Marshal.ReadInt16(b, off)),
            HalfToFloat((ushort)Marshal.ReadInt16(b, off + 2)),
            HalfToFloat((ushort)Marshal.ReadInt16(b, off + 4)));
    }
    else if (d.Format == Format.R8G8B8A8_UNorm || d.Format == Format.B8G8R8A8_UNorm)
    {
        int off = (h / 2) * stride + (w / 2) * 4;
        result = (
            Marshal.ReadByte(b, off) / 255f,
            Marshal.ReadByte(b, off + 1) / 255f,
            Marshal.ReadByte(b, off + 2) / 255f);
    }
    else
    {
        ctx.Unmap(staging, 0);
        return null;
    }

    ctx.Unmap(staging, 0);
    return result;
}

/// <summary>IEEE 754 binary16 -> binary32, branch-free.</summary>
static float HalfToFloat(ushort bits)
{
    uint sign = (uint)(bits >> 15) << 31;
    uint exp = ((uint)bits >> 10) & 0x1F;
    uint mant = (uint)(bits & 0x3FF);

    uint f;
    if (exp == 0)
    {
        if (mant == 0) f = sign;
        else
        {
            exp = 127 - 15 + 1;
            while ((mant & 0x400) == 0) { mant <<= 1; exp--; }
            mant &= 0x3FF;
            f = sign | (exp << 23) | (mant << 13);
        }
    }
    else if (exp == 0x1F)
    {
        f = sign | 0x7F800000u | (mant << 13);
    }
    else
    {
        f = sign | ((exp + (127 - 15)) << 23) | (mant << 13);
    }
    return BitConverter.UInt32BitsToSingle(f);
}


/// <summary>One top-level window belonging to this process.</summary>
sealed class Win32Window
{
    public IntPtr Handle { get; init; }
    public string Title { get; init; } = "";
    public int Left { get; init; }
    public int Top { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }

    public override string ToString() =>
        $"\"{Title}\" at ({Left},{Top}) {Width}x{Height}";
}

static class Win
{
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    public delegate bool EnumWindowsProc(IntPtr h, IntPtr p);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr p);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr h, out RECT r);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr h);

    [DllImport("user32.dll")]
    public static extern bool BringWindowToTop(IntPtr h);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

    public static readonly IntPtr HWND_TOPMOST = new(-1);

    const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010;

    /// <summary>Every visible top-level window owned by this process, with its rectangle.</summary>
    public static List<Win32Window> OwnWindows()
    {
        int me = System.Diagnostics.Process.GetCurrentProcess().Id;
        var found = new List<Win32Window>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out int pid);
            if (pid != me || !IsWindowVisible(h)) return true;
            if (!GetWindowRect(h, out var r)) return true;
            var sb = new StringBuilder(256);
            GetWindowTextW(h, sb, 256);
            found.Add(new Win32Window
            {
                Handle = h,
                Title = sb.ToString(),
                Left = r.Left,
                Top = r.Top,
                Width = r.Right - r.Left,
                Height = r.Bottom - r.Top,
            });
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>
    /// Raises a window above everything else, including other processes' windows.
    /// </summary>
    /// <remarks>
    /// BringWindowToTop alone is not enough here, and the reason is worth recording
    /// because the failure looks like a renderer bug rather than a capture bug. It only
    /// orders a window within its own process's z-order band; the operator's editor and
    /// file browser stay on top of the output, the capture returns those instead, and the
    /// numbers come back as a plausible-looking wrong colour. HWND_TOPMOST is the only
    /// way for one process to put a window above another process's, and this is a probe
    /// talking to windows it created moments ago, so it is the right tool.
    /// </remarks>
    public static void BringToFront(IntPtr h)
    {
        if (h == IntPtr.Zero) return;
        BringWindowToTop(h);
        SetWindowPos(h, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE);
    }
}

/// <summary>What a screenshot of one monitor says: where its light is, and what colour.</summary>
readonly struct MonitorSample
{
    /// <summary>Leftmost lit column, in pixels from the monitor's left edge.</summary>
    public int X0 { get; init; }
    public int Y0 { get; init; }
    /// <summary>One past the rightmost lit column, and of the lowest lit row.</summary>
    public int X1 { get; init; }
    public int Y1 { get; init; }
    /// <summary>Lit samples counted, not lit pixels: the sampler steps by four.</summary>
    public int Count { get; init; }
    public double MeanR { get; init; }
    public double MeanG { get; init; }
    public double MeanB { get; init; }
}

/// <summary>
/// A screenshot of a monitor, which is the only way to see what a projector received.
/// </summary>
/// <remarks>
/// The threshold is 12 of 255, in DISPLAY units. A screenshot arrives quantised and
/// gamma-encoded, so it is not the float buffer's 0.02 and the two are not comparable;
/// 12/255 sRGB is roughly 0.0035 linear, which is dark enough to exclude a black
/// projector's own background without excluding a dim edge.
/// </remarks>
sealed class Shot
{
    const int Step = 4;
    const int LitThreshold = 12;

    int _w, _h, _stride;
    byte[] _px = Array.Empty<byte>();

    public static Shot Grab(MonitorInfo mon) => Grab(mon.Left, mon.Top, mon.Width, mon.Height);

    public static Shot Grab(int x, int y, int w, int h)
    {
        var shot = new Shot();
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
            g.CopyFromScreen(x, y, 0, 0, new Size(w, h));
        var data = bmp.LockBits(new Rectangle(0, 0, w, h),
                                ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            shot._stride = Math.Abs(data.Stride);
            shot._px = new byte[shot._stride * h];
            Marshal.Copy(data.Scan0, shot._px, 0, shot._px.Length);
            shot._w = w;
            shot._h = h;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return shot;
    }

    /// <summary>
    /// Bounding box of the lit pixels, plus the mean colour of the lit ones.
    /// </summary>
    /// <remarks>
    /// Sampling every fourth pixel keeps a 2560x1440 monitor to about 230k samples, which
    /// is well inside the capture cost, and it widens the measured edge by at most three
    /// pixels - which is why the callers' tolerance is ten rather than two.
    /// </remarks>
    public MonitorSample Measure()
    {
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
        int n = 0;
        double sr = 0, sg = 0, sb = 0;

        for (int y = 0; y < _h; y += Step)
        {
            int row = y * _stride;
            for (int x = 0; x < _w; x += Step)
            {
                int o = row + x * 4;
                int b = _px[o], g = _px[o + 1], r = _px[o + 2];
                if ((r * 54 + g * 183 + b * 18) >> 8 < LitThreshold) continue;
                n++;
                sr += r; sg += g; sb += b;
                if (x < x0) x0 = x;
                if (y < y0) y0 = y;
                if (x > x1) x1 = x;
                if (y > y1) y1 = y;
            }
        }

        return n == 0
            ? default
            : new MonitorSample
            {
                X0 = x0, Y0 = y0, X1 = x1 + 1, Y1 = y1 + 1, Count = n,
                MeanR = sr / n, MeanG = sg / n, MeanB = sb / n,
            };
    }
}

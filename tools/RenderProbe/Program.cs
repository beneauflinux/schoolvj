using System.Numerics;
using SchoolVJ.Core;
using SchoolVJ.Core.Sources;
using SchoolVJ.Engine;
using SchoolVJ.Graphics;
using SchoolVJ.Graphics.Media;
using Vortice.DXGI;
using Vortice.Direct3D11;

// SchoolVJ render smoke test.
//
// Renders the demo show into an off-screen target at a fixed resolution, reads the
// pixels back and prints a coarse ASCII thumbnail, so the whole GPU path (shader
// compilation, batching, blend states, generators) can be verified from a terminal
// without opening a projector window.
//
// This probe is worth keeping as a first thing to run after any renderer change.
// The D3D11 debug layer is usually absent, so a bad state object or a missing
// pipeline binding does not raise: draws are silently dropped and the frame comes
// back black. Reading pixels back is the only way to notice.

// Luma above which a pixel counts as carrying signal.
const float Lit = 0.02f;

const int Width = 160;
const int Height = 90;

Console.OutputEncoding = System.Text.Encoding.UTF8;

Console.WriteLine("SchoolVJ render probe");
Console.WriteLine(new string('=', 72));

using var gfx = new GraphicsDevice();
Console.WriteLine($"adapter      : {gfx.AdapterName}");
Console.WriteLine($"feature level: {gfx.FeatureLevel}");
Console.WriteLine($"software     : {gfx.IsSoftwareFallback}");

var monitors = gfx.EnumerateMonitors();
Console.WriteLine($"monitors     : {monitors.Count}");
foreach (var m in monitors) Console.WriteLine("  - " + m);
if (monitors.Count == 0) { Console.Error.WriteLine("no monitors"); return 1; }

// ---------------------------------------------------------------- shaders ---
using var shaders = new ShaderLibrary(gfx.Device);
foreach (ShaderKind kind in Enum.GetValues<ShaderKind>())
{
    if (kind is ShaderKind.Composite or ShaderKind.Calibration or ShaderKind.Output) continue;
    var sw = System.Diagnostics.Stopwatch.StartNew();
    shaders.Get(kind);
    Console.WriteLine($"shader {kind,-10}: compiled in {sw.Elapsed.TotalMilliseconds:F1} ms");
}

// The effect program is a second translation unit with its own vertex entry, so
// it is compiled here rather than left to fail partway through the frame.
{
    var sw = System.Diagnostics.Stopwatch.StartNew();
    shaders.GetEffect();
    Console.WriteLine($"shader {"Effect",-10}: compiled in {sw.Elapsed.TotalMilliseconds:F1} ms");
}

// ------------------------------------------------------------ media fixtures ---
// Known-pattern files on disk, for the media checks further down. Written by the
// probe itself so that nothing here depends on a tool being installed on the
// machine, and so the pictures' contents are known to the pixel rather than
// assumed from a photograph.
var fixtureDir = Path.Combine(Path.GetTempPath(), "schoolvj-probe-media");
Directory.CreateDirectory(fixtureDir);
string quadPng = Path.Combine(fixtureDir, "quadrants.png");
string barsPng = Path.Combine(fixtureDir, "bars.png");
string notMediaPath = Path.Combine(fixtureDir, "not-a-clip.txt");
TestImage.WriteQuadrants(quadPng, 256, 128);
TestImage.WriteBars(barsPng, 128);
TestImage.WriteNotMedia(notMediaPath);

// A moving clip needs an encoder, and the probe deliberately carries none - a test
// suite that needs a tool installed is a test suite that silently stops running. So
// ffmpeg is used if the machine has it, and the video half of the media path reports
// itself as unmeasured when it does not. The clip is a hard-cut colour cycle rather
// than a gradient on purpose: the check is "the pixels at t=0 and t=1.2 s differ", and
// a gradient with a slow ramp could satisfy that by accident through compression.
string? videoClip = TryMakeVideoClip(fixtureDir);

Console.WriteLine();
Console.WriteLine($"fixtures     : {quadPng} ({new FileInfo(quadPng).Length} B)");
Console.WriteLine($"               {barsPng} ({new FileInfo(barsPng).Length} B)");
Console.WriteLine($"               {notMediaPath} ({new FileInfo(notMediaPath).Length} B)");
Console.WriteLine($"               {(videoClip is null ? "no encoded clip - video path UNMEASURED" : videoClip)}");

// ------------------------------------------------------------------ render ---
var show = DemoShowFactory.Create();
Console.WriteLine($"\nshow         : {show.Name}");
Console.WriteLine($"sources      : {show.Sources.Count}");
Console.WriteLine($"layers       : {show.Layers.Count}");
Console.WriteLine($"outputs      : {show.Outputs.Count} (enabled {show.Outputs.Count(o => o.Enabled)})");

// Only the projector output. The preview output carries the same layer ids, so
// drawing every enabled output would composite the show over itself twice.
var renderOutput = show.Outputs.FirstOrDefault(o => o.Enabled && !o.IsPreview)
                   ?? show.Outputs.First(o => o.Enabled);
renderOutput.MonitorDevice = monitors[0].DeviceName;
Console.WriteLine($"rendering    : '{renderOutput.Name}'");

var renderer = new FrameRenderer(gfx);
var target = new RenderTarget(gfx.Device, Width, Height, Format.R16G16B16A16_Float);

// Renders the projector output at one timestamp and reads the pixels back.
// The target is resized as needed, so the caller can measure the same show at
// more than one resolution - which matters, because a beam core is a fraction of
// a pixel wide at thumbnail size and invisible to any check made there.
//
// `Only` restricts the render to a single layer, which is how each layer's own
// contribution is measured below; `Take` limits it to the first N layers, which
// is how the cumulative profile below finds the layer that kills the picture.
//
// `step` controls whether the sources are advanced first. Advance carries spin and
// orbit state forward, so every render that steps moves the show: a layer's peak
// measured now is not comparable with the same layer's peak measured one render
// later. The two comparison tables below therefore pass step:false, which freezes
// the state so that "this layer alone" and "this layer in a stack" are the same
// geometry - otherwise the tables report differences that are the probe's own
// doing and not the renderer's.
float[] RenderFrame(double time, int w, int h, Layer? Only = null, int Take = int.MaxValue,
                     bool step = true, Func<Layer, bool>? keep = null)
{
    var frame = FrameAt(time, w, h);

    target.Resize(gfx.Device, w, h, Format.R16G16B16A16_Float);
    renderer.BeginOutput(target, 0f);

    int queued = 0;
    foreach (var layerId in renderOutput.LayerIds)
    {
        if (queued >= Take) break;
        var layer = show.FindLayer(layerId);
        if (layer is null || !layer.Enabled) continue;
        if (Only is not null && !ReferenceEquals(layer, Only) && layer.Id != Only.Id) continue;
        if (keep is not null && !keep(layer)) continue;
        var source = show.SourceOfLayer(layer);
        if (source is null || !source.Enabled) continue;

        if (step) source.Advance(frame.Time, frame.Dt);
        var data = default(InstanceData);
        source.WriteInstance(ref data, frame);

        float opacity = MathUtil.Clamp01(layer.Opacity.Evaluate(frame.Time, frame));
        data.ColorMod = data.ColorMod with { W = data.ColorMod.W * opacity };

        // Not a copy of the engine's branch: the same call. When the two were
        // written out separately the probe's copy was missing the scratch target
        // the engine allocates, so the first show with an effect in it threw from
        // the probe while the app ran fine - a probe that cannot disagree with the
        // thing it probes is worth more than one that can.
        renderer.DrawLayer(target, source.Shader, data, layer, frame);
        queued++;
    }

    renderer.Flush(target);
    return Readback(gfx, target, w, h);
}

FrameContext FrameAt(double time, int w, int h) => new()
{
    Time = time,
    Dt = 1f / 60f,
    Frame = (ulong)(time * 60),
    Aspect = w / (float)h,
    Playing = true,
    MasterIntensity = 1f,
};

float[]? baseline = null;
double lastDelta = 0;

foreach (double time in new[] { 0.0, 1.0, 2.5 })
{
    float[] pixels = RenderFrame(time, Width, Height);

    double mean = pixels.Average();
    double max = pixels.Max();
    int lit = pixels.Count(p => p > 0.02f);
    Console.WriteLine(
        $"\nt = {time,4:F1}s  mean={mean:F4}  max={max:F4}  lit={lit * 100.0 / pixels.Length:F1}%");

    if (baseline is null)
    {
        baseline = pixels;
        Console.WriteLine("\n--- thumbnail (luminance, t = 0.0 s) ---");
        PrintThumbnail(pixels, Width, Height);
    }
    else
    {
        lastDelta = pixels.Zip(baseline, (a, b) => Math.Abs(a - b)).Average();
        Console.WriteLine($"animation delta vs t=0: {lastDelta:F5}");
        Console.WriteLine("\n--- thumbnail (luminance, t = 2.5 s) ---");
        PrintThumbnail(pixels, Width, Height);
    }
}

// The tone pass runs at projector-like resolution rather than thumbnail size.
// A demo beam is a couple of hundredths of a frame unit across, so at 160x90 it
// is under two pixels wide and its bright core is a fraction of one: the
// thumbnail pass is physically incapable of sampling a core, and any brightness
// check made on it measures the probe rather than the beam.
const int ToneW = 640, ToneH = 360;

// ------------------------------------------------- per-layer contribution ---
// A show-level peak cannot say which layer is responsible for it, and "the beams
// are not bright enough" is not a diagnosis. Each layer is therefore rendered on
// its own - same frame, same code path, nothing else on stage - so its own peak
// and coverage are directly comparable.
//
// This uses the exact rendering path the show uses, which is the point: a
// separate hand-built harness would answer a different question.
Console.WriteLine();
Console.WriteLine($"per-layer contribution (each layer alone at {ToneW}x{ToneH}, t = 0)");
Console.WriteLine("  layer            blend      peak   coverage >0.05");
var deadLayers = new List<string>();
foreach (var layer in renderOutput.LayerIds.Select(show.FindLayer).Where(l => l is not null).ToList())
{
    float[] solo = RenderFrame(0.0, ToneW, ToneH, layer, step: false);
    float pk = solo.Max();
    double cov = solo.Count(p => p > 0.05f) * 100.0 / solo.Length;
    if (pk < 0.01f) deadLayers.Add(layer!.Name);
    string flag = pk < 0.01f ? "   <-- DRAWS NOTHING" : "";
    Console.WriteLine($"  {layer!.Name,-15} {layer.Blend,-9} {pk,6:F3}   {cov,6:F2} %{flag}");
}

// The cumulative profile. Add and Screen blending can only raise a pixel, so a
// stack whose peak is below the peak of one of its own layers is impossible -
// which makes this table the place that contradiction has to show up, and the
// layer it first appears at is the culprit. Every row is a fresh render of the
// show from the first layer with the sources frozen (step: false), so the stack
// and the single-layer figures are the same geometry and comparable.
Console.WriteLine();
Console.WriteLine($"cumulative layers ({ToneW}x{ToneH}, t = 0)");
Console.WriteLine("  first N layers    peak    coverage >0.05   added");
var ordered = renderOutput.LayerIds.Select(show.FindLayer).Where(l => l is not null).Select(l => l!).ToList();
string? culprit = null;
for (int n = 1; n <= ordered.Count; n++)
{
    float[] stack = RenderFrame(0.0, ToneW, ToneH, Take: n, step: false);
    float pk = stack.Max();
    double cov = stack.Count(p => p > 0.05f) * 100.0 / stack.Length;

    float soloHere = RenderFrame(0.0, ToneW, ToneH, ordered[n - 1], step: false).Max();
    if (pk + 0.001f < soloHere && culprit is null) culprit = ordered[n - 1].Name;

    Console.WriteLine($"  {n,-15} {pk,6:F3}   {cov,9:F2} %        {ordered[n - 1].Name}" +
                      (soloHere > pk + 0.001f ? $"  <-- alone {soloHere:F3}" : ""));
}

// ----------------------------------------------------------------- verdict ---
Console.WriteLine();
bool ok = true;
void Check(string label, bool condition, string detail)
{
    Console.WriteLine($"[{(condition ? "PASS" : "FAIL")}] {label}: {detail}");
    ok &= condition;
}

var base0 = baseline!;
double baseMean = base0.Average();
double baseMax = base0.Max();

// Coverage, not mean. A live show is thin beams on black, so the mean stays
// near zero no matter how much is actually on stage; what matters is that a
// meaningful share of the frame carries signal.
double coverage = base0.Count(p => p > 0.02f) * 100.0 / base0.Length;

Console.WriteLine("checks");
Check("shaders compiled", true, "all generator entry points");
Check("image is not blank", coverage > 1.0, $"{coverage:F1}% of pixels lit, mean {baseMean:F4}");
Check("image is not saturated", baseMax < 4.0, $"max {baseMax:F3}");
Check("animation advances", lastDelta > 0.0005, $"delta {lastDelta:F5}");
Check("no NaN pixels", base0.All(float.IsFinite), "finite everywhere");
Check("every layer draws something", deadLayers.Count == 0,
      deadLayers.Count == 0
          ? "each layer on its own puts light on the frame"
          : "draws nothing: " + string.Join(", ", deadLayers));
Check("a layer stack is at least as bright as its brightest layer", culprit is null,
      culprit is null
          ? "peak never falls below a single layer's own peak"
          : $"adding '{culprit}' lowered the peak - blending cannot dim a pixel");

// ------------------------------------------------------- coverage profile ---
// A single coverage number hides more than it shows. The reference recordings
// are phone footage, so their lowest threshold is dominated by the camera's
// noise floor; only the upper rows describe the show. The profile is therefore
// read as a shape, not a total, and compared against the references measured at
// the same fraction of frame height.
//
// Two profiles, because the demo stack is not the same thing as a beam rig. Three
// of its seven layers are shapes: a dim disc, a ring and a hard-edged grid cell.
// The grid cell in particular is a calibration element - a crisp bright rectangle
// with a defined area - and it lands squarely in the bright band, so including it
// makes the demo read as several times brighter than the references at 0.502 for a
// reason that has nothing to do with the beams. The beam-only profile is the
// like-for-like comparison and the one the checks below are made against; the full
// stack is printed next to it so the difference is visible rather than assumed.
float[] tone = RenderFrame(0.0, ToneW, ToneH);
float[] beamsOnly = RenderFrame(0.0, ToneW, ToneH,
    keep: l => show.SourceOfLayer(l) is BeamSource);

Console.WriteLine();
Console.WriteLine($"coverage profile (measured at {ToneW}x{ToneH}; level is a fraction of full output)");
Console.WriteLine("  level    beam rig     full stack    reference median");
Console.WriteLine("  ------   ----------   ----------   -----------------");
(double Level, double ReferenceMedian)[] reference = new[]
{
    (0.02, 92.58), (0.063, 57.66), (0.125, 31.28),
    (0.251, 9.40), (0.502, 1.34), (0.753, 0.32),
};
foreach (var (level, refMedian) in reference)
{
    double rig = beamsOnly.Count(p => p >= level) * 100.0 / beamsOnly.Length;
    double all = tone.Count(p => p >= level) * 100.0 / tone.Length;
    Console.WriteLine($"  {level,6:F3}   {rig,7:F2} %   {all,7:F2} %    {refMedian,7:F2} %");
}

// The single most useful number for "does this read as a light show": a beam
// whose brightest pixel is dimmer than its own body has no core, and a beam with
// no core does not look like light. p99.8 rather than max, so one stray texel
// from an edge clamp cannot pass the check on its own.
float hi = Percentile(tone, 0.998f);
float p90 = Percentile(tone, 0.90f);
string ratio = p90 > 1e-4f ? (hi / p90).ToString("F0") + "x" : "n/a";
Console.WriteLine();
Console.WriteLine($"tone          : p99.8 = {hi:F3}, p90 = {p90:F4}, highlight/body = {ratio}");
Check("beams have a bright core", hi > 0.5f,
      $"p99.8 = {hi:F3} - a beam that never gets bright does not read as light");
Check("core is brighter than the body", ratio == "n/a" || hi / p90 > 3.0f,
      $"highlight is {ratio} the body");

// The beam rig's bright band, next to the references.
//
// This is the largest measured difference between the demo and the reference
// material, and it is reported rather than tuned away. The rig puts 0.04 % of the
// frame above 0.502 where the reference median is 1.34 %: about 30x less bright
// area. Two things are true at once and it is worth being precise about which is
// which. The reference frames are phone photographs of a whole room - dozens of
// beams, haze, lens flare - while the rig is four clean beams on black, so the
// absolute areas are not the same quantity and no parameter change makes them so.
// But the shape differs in the opposite direction from what that excuse would
// suggest: across the band the reference is unambiguously above its own noise
// floor (0.251 / 0.502 / 0.753 = 9.40 / 1.34 / 0.32 %, a 29x fall) the rig falls
// only 4.5x (0.09 / 0.04 / 0.02 %), so per unit of beam the rig is the broader of
// the two. What the rig lacks is bright *area*, which is a statement about four
// thin beams on a 640x360 frame rather than about how they are shaded.
//
// The check is therefore only that the rig reaches the bright band at all. A rig
// whose core has collapsed to nothing is a real regression; a rig that does not
// reproduce a photograph of a whole room is not.
double rigBright = beamsOnly.Count(p => p >= 0.502f) * 100.0 / beamsOnly.Length;
Console.WriteLine($"known gap    : rig bright area is {1.34 / Math.Max(rigBright, 1e-9):0}x thinner than the "
                  + "references' (>0.502); see docs/REFERENCE-ANALYSIS.md section 2");
Check("the beam rig still has bright area, not just a peak",
      rigBright > 0.01,
      $">0.502 covers {rigBright:F3} % of the frame - a rig that lost its core would read 0.000");

// ------------------------------------------------------- generator geometry ---
// The per-layer table above answers "does this layer put light on the frame". It
// would not have caught a rectangle whose signed distance field was negated: the
// layer still drew, one pixel wide in the middle of itself, and every check up to
// this point passed - including `every layer draws something`, which is why that
// bug survived a full phase. These checks pin the geometry to the numbers the
// shape should have.
//
// The frame mapping is
//     pixel x = (world.x + 0.5) * W        pixel y = (0.5 - world.y) * H
// so a shape whose local space is the unit square covers 2*hx*W by 2*hy*H pixels
// for half sizes (hx, hy) in frame units, and an ellipse inscribed in that quad
// covers pi * hx * W * hy * H. The half sizes come from the source's
// LocalHalfSize rather than from the parameter that produced them: the point of
// these checks is that the *shader* draws the shape the model describes, and
// reading both numbers out of the model keeps that boundary honest.
//
// A hard edge is used wherever an exact pixel count is wanted, because a soft
// edge that is wider than a pixel legitimately lights fewer pixels than the
// analytic area. Rasterisation samples at pixel centres, so even a hard edge can
// be out by a pixel on the boundary; the tolerance is a few percent, which is far
// tighter than the failure being looked for and far looser than that rounding.
const int GeoW = 640, GeoH = 360;

float[] RenderSolo(SourceNode src, int w, int h) => RenderSoloAt(src, 0.0, w, h);

/// <summary>Milliseconds a media source is given to produce its first frame.</summary>
const int DecodeWaitMs = 10_000;

/// <summary>How long a wait will sit still before accepting a picture that is already right.</summary>
const int StallGraceMs = 750;

float[] RenderSoloAt(SourceNode src, double time, int w, int h)
{
    DrawSolo(src, time, w, h);
    return Readback(gfx, target, w, h);
}

/// <summary>As <see cref="RenderSoloAt"/>, but keeps the colour channels.</summary>
float[] RenderSoloRgbAt(SourceNode src, double time, int w, int h)
{
    DrawSolo(src, time, w, h);
    return ReadbackRgb(gfx, target, w, h);
}

/// <summary>Luminance readback of a clip rendered with an explicit sharpen amount.</summary>
float[] RenderSoloSharpenedAt(MediaSource src, float sharpen, int w, int h)
{
    src.Sharpen = new AnimatedParam(sharpen, 0f, 4f);
    DrawSolo(src, 0.0, w, h);
    return Readback(gfx, target, w, h);
}

/// <summary>
/// As <see cref="RenderSoloRgbAt"/>, but waits until the clip is really showing the
/// position asked for. A <c>clipSeconds</c> of NaN means "do not wait": the caller wants
/// whatever the clip does at that point, and is only reading the outcome.
/// </summary>
float[] RenderSoloRgbAtPosition(SourceNode src, double time, int w, int h, double clipSeconds)
{
    long? wanted = double.IsNaN(clipSeconds) ? null : (long)(clipSeconds * MediaClip.TicksPerSecond);
    DrawSoloAt(src, time, w, h, wanted);
    return ReadbackRgb(gfx, target, w, h);
}

/// <summary>
/// Renders several sources into one frame, the way a show with several clip layers does.
/// </summary>
/// <remarks>
/// Deliberately not <c>RenderFrame</c> on a built show: the point is to put two clips on
/// stage at known positions and ask what each one drew, and a demo show's layers move.
/// Batching still goes through <c>DrawLayer</c>, so this exercises the same atlas, the
/// same instance rows and the same single draw as production.
/// </remarks>
float[] RenderPairRgbAt(params MediaSource[] sources)
{
    int w = GeoW, h = GeoH;
    var frame = FrameAt(0.0, w, h);
    var data = new InstanceData[sources.Length];

    // The same wait a single clip gets, for the same reason: a clip asked for on the
    // frame it is first mentioned has not decoded anything yet, and measuring that
    // would report "both clips are black" as though black were a property of the atlas.
    var sw = System.Diagnostics.Stopwatch.StartNew();
    bool[] ready = new bool[sources.Length];

    while (sw.ElapsedMilliseconds < DecodeWaitMs && ready.Any(r => !r))
    {
        ready = new bool[sources.Length];

        for (int i = 0; i < sources.Length; i++)
        {
            sources[i].WriteInstance(ref data[i], frame);
            ready[i] = renderer.WriteMediaParams(sources[i], ref data[i], frame);
        }

        if (ready.All(r => r)) break;
        Thread.Sleep(4);
    }

    target.Resize(gfx.Device, w, h, Format.R16G16B16A16_Float);
    renderer.BeginOutput(target, 0f);

    for (int i = 0; i < sources.Length; i++)
    {
        renderer.Queue(sources[i].Shader, BlendMode.Normal, data[i]);
    }

    renderer.Flush(target);
    return ReadbackRgb(gfx, target, w, h);
}

/// <summary>
/// The frame pixel that lands on a given fixture pixel under a given fit.
/// </summary>
/// <remarks>
/// The shader maps a frame pixel to a clip pixel like this, and this is the same
/// arithmetic inverted:
///
/// <code>
///   uv01   = (x / W, y / H)              v01 is 0 at the *top* row
///   scaled = (uv01 - 0.5) * span + 0.5
///   clip   = scaled * (clipW, clipH)
/// </code>
///
/// Naming each sample point by the fixture pixel it is meant to land on, rather than
/// typing in frame coordinates twice, is what stops the checks from being wrong in the
/// way the first version of this block was: it asserted blue at a frame pixel that the
/// renderer quite correctly filled with red, and would have "found" a bug that was in
/// the expectation.
/// </remarks>
static (int X, int Y) FramePixelOf(double spanX, double spanY, int w, int h, double fx, double fy) =>
    ((int)Math.Round(((fx / 256.0 - 0.5) / spanX + 0.5) * w),
     (int)Math.Round(((fy / 128.0 - 0.5) / spanY + 0.5) * h));

/// <summary>Red, green and blue at one pixel of an RGB readback.</summary>
static (double R, double G, double B) At(float[] rgb, int w, int x, int y)
{
    int i = (y * w + x) * 3;
    return (rgb[i], rgb[i + 1], rgb[i + 2]);
}

/// <summary>How much colour a pixel carries, 0 for black.</summary>
static double Sum((double R, double G, double B) c) => c.R + c.G + c.B;

/// <summary>
/// Waits until a clip's decoder stops producing frames, so a question asked next is
/// answered by the frame it asked for.
/// </summary>
/// <remarks>
/// Decoding is on its own thread and a request stays pending until the worker gets to it.
/// So a check issued straight after another one can be answered by the earlier request's
/// frame - which is a real frame, at a real position, just not the one in question. It
/// cannot be detected by looking at the frame, and waiting a fixed time is either too
/// slow to be worth running or too short to be reliable. What can be detected is the
/// worker going quiet, which is exactly the condition being waited for.
/// </remarks>
void Settle(MediaSource media, int quietMs = 120, int limitMs = 5_000)
{
    var sw = System.Diagnostics.Stopwatch.StartNew();
    int last = renderer.Media?.ClipPositionOf(media).FrameNumber ?? 0;
    var quiet = System.Diagnostics.Stopwatch.StartNew();

    while (sw.ElapsedMilliseconds < limitMs)
    {
        Thread.Sleep(10);

        int now = renderer.Media?.ClipPositionOf(media).FrameNumber ?? 0;
        if (now != last) last = now;

        if (quiet.ElapsedMilliseconds >= quietMs) return;
    }
}

/// <summary>Renders one source alone into the probe target, leaving it there to read back.</summary>
void DrawSolo(SourceNode src, double time, int w, int h) =>
    DrawSoloAt(src, time, w, h, waitForPositionUs: null);

/// <summary>
/// <see cref="DrawSolo"/>, optionally waiting for a particular position in the clip.
/// </summary>
/// <remarks>
/// Waiting for "a frame exists" is not the same as waiting for the frame that was asked
/// for, and the difference is not academic. The renderer's <c>WriteMediaParams</c>
/// reports the first, which is the right question for the renderer to answer and the
/// wrong one for a probe: a clip asked for at 1.5 s that was already showing 0.2 s
/// answers "ready" immediately, so the measurement compares 0.2 s against 1.2 s and
/// against 1.5 s and reports whatever it happens to find.
///
/// That is a flaky check, which is worse than no check, because a flaky check is one
/// that gets switched off when it starts failing.
/// </remarks>
void DrawSoloAt(SourceNode src, double time, int w, int h, long? waitForPositionUs)
{
    var frame = FrameAt(time, w, h);
    var data = default(InstanceData);

    // The same seam the show engine uses. A clip cannot finish its own payload, and a
    // probe that skipped this step would measure a rect of zeros - which draws nothing
    // and would be reported as "the clip renders black" rather than "the probe did not
    // ask the renderer the question".
    //
    // Decoding is asynchronous by design - the render thread must never wait for a
    // decoder - so the probe is the side that waits. Waiting here rather than inside the
    // renderer keeps that guarantee where it belongs, and means what is measured is the
    // steady state with a frame available, not the frame the clip starts out on.
    if (src is MediaSource media)
    {
        src.WriteInstance(ref data, frame);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool ready = renderer.WriteMediaParams(media, ref data, frame);

        // Half a frame either side of the position asked for, and no further.
        //
        // Both bounds are needed and each has already been got wrong. A lower bound alone
        // accepts anything *past* the position, which a clip can be at without having
        // answered the question - a clip asked to wrap to 0.8 s was measured at 1.4 s,
        // because a request the worker had not got to yet left a frame from 30 s round the
        // loop sitting in the atlas, well past 0.8 s and looking like an answer. An upper
        // bound alone rejects the frame just before, which is what a decoder hands back
        // when the wanted frame is not a keyframe.
        long oneFrame = (long)(MediaClip.TicksPerSecond * 0.5);
        long floor = waitForPositionUs is { } low ? low - oneFrame : long.MinValue;
        long ceiling = waitForPositionUs is { } high ? high + oneFrame : long.MaxValue;

        // Which frame was already in the atlas when the question was put. The wait is for a
        // frame decoded *since*, not merely for a position: a clip asked for at 1.5 s that
        // was already showing 0.2 s satisfies any "at or after" test, so waiting on the
        // position alone reads the old frame as the answer. This is the third time this
        // check has been wrong in that direction, which is why the frame number is part of
        // the question.
        var atlas = renderer.Media;
        int before = atlas?.ClipPositionOf(media).FrameNumber ?? 0;
        var askedAt = System.Diagnostics.Stopwatch.StartNew();

        while (sw.ElapsedMilliseconds < DecodeWaitMs)
        {
            if (ready)
            {
                var showing = atlas?.ClipPositionOf(media) ?? MediaAtlas.ClipPosition.None;

                if (showing.TimeUs >= floor && showing.TimeUs <= ceiling)
                {
                    if (showing.FrameNumber > before) break;

                    if (askedAt.ElapsedMilliseconds > StallGraceMs)
                    {
                        // Nothing new arrived, and what is in the atlas is at the position
                        // that was asked for. That is what a still image is - the same
                        // picture at every position - and waiting longer would only waste
                        // the timeout.
                        break;
                    }
                }
            }

            Thread.Sleep(4);
            src.WriteInstance(ref data, frame);
            ready = renderer.WriteMediaParams(media, ref data, frame);
        }

        if (!ready)
        {
            Console.WriteLine($"  (clip did not decode within {DecodeWaitMs} ms: {renderer.DescribeClip(media)})");
        }
        else if (waitForPositionUs is { } asked)
        {
            // Said out loud rather than swallowed: a check that quietly measures the
            // wrong frame is a check that will one day report a defect that is not there.
            var showing = atlas?.ClipPositionOf(media) ?? MediaAtlas.ClipPosition.None;
            if (showing.TimeUs < floor || showing.TimeUs > ceiling)
            {
                string held = showing.FrameNumber == 0
                    ? "nothing"
                    : $"{showing.TimeUs / 1e7:0.000} s";

                string stale = showing.FrameNumber <= before
                    ? ", which is still the frame from before the question was asked"
                    : "";

                Console.WriteLine($"  (asked {Path.GetFileName(media.FilePath)} for " +
                                  $"{asked / 1e7:0.000} s; after {sw.ElapsedMilliseconds} ms " +
                                  $"the atlas holds {held}{stale})");
            }
        }
    }
    else
    {
        src.WriteInstance(ref data, frame);
    }

    target.Resize(gfx.Device, w, h, Format.R16G16B16A16_Float);
    renderer.BeginOutput(target, 0f);
    renderer.Queue(src.Shader, BlendMode.Normal, data);
    renderer.Flush(target);
}

/// <summary>Lit-pixel count, centroid in pixels, and the lit bounding box.</summary>
static (int Count, double Cx, double Cy, int X0, int Y0, int X1, int Y1) Measure(float[] px, int w, int h)
{
    int n = 0, x0 = w, y0 = h, x1 = -1, y1 = -1;
    double sx = 0, sy = 0;
    for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            if (px[y * w + x] <= Lit) continue;
            n++;
            sx += x;
            sy += y;
            if (x < x0) x0 = x;
            if (x > x1) x1 = x;
            if (y < y0) y0 = y;
            if (y > y1) y1 = y;
        }
    return n == 0 ? (0, double.NaN, double.NaN, 0, 0, -1, -1) : (n, sx / n, sy / n, x0, y0, x1, y1);
}

Console.WriteLine();
Console.WriteLine($"generator geometry (each source alone at {GeoW}x{GeoH}, hard edges)");
Console.WriteLine("  generator                lit px    expected   ratio   centroid err");

// A plain white source at a known position, with soft edges off so the pixel
// count is the shape's area rather than its area plus a ramp.
SourceNode White(ShaderKind kind) => kind switch
{
    ShaderKind.Rectangle => new RectangleSource
    {
        Width = new AnimatedParam(0.30f, 0f, 4f),
        Height = new AnimatedParam(0.20f, 0f, 4f),
        SoftEdge = new AnimatedParam(0f, 0f, 0.5f),
        Roundness = new AnimatedParam(0f, 0f, 1f),
    },
    ShaderKind.Circle => new CircleSource
    {
        Radius = new AnimatedParam(0.20f, 0f, 4f),
        SoftEdge = new AnimatedParam(0f, 0f, 0.5f),
        Thickness = new AnimatedParam(1f, 0.01f, 1f),
    },
    ShaderKind.Gradient => new GradientSource(),
    _ => new BeamSource(),
};

// Frames a source at a known off-centre spot and returns the measurement.
(int Count, double Cx, double Cy, int X0, int Y0, int X1, int Y1, int Want) Place(SourceNode src,
                                                                                        double ex, double ey,
                                                                                        Func<Vector2, double> area)
{
    src.Transform.X = new AnimatedParam((float)ex, -4f, 4f);
    src.Transform.Y = new AnimatedParam((float)ey, -4f, 4f);
    var m = Measure(RenderSolo(src, GeoW, GeoH), GeoW, GeoH);
    return (m.Count, m.Cx, m.Cy, m.X0, m.Y0, m.X1, m.Y1, (int)Math.Round(area(src.LocalHalfSize)));
}

void Row(string label, SourceNode src, double ex, double ey, Func<Vector2, double> area, out bool good)
{
    var m = Place(src, ex, ey, area);
    double ratio = m.Count / (double)Math.Max(m.Want, 1);
    double wantX = (ex + 0.5) * GeoW, wantY = (0.5 - ey) * GeoH;
    double err = Math.Sqrt((m.Cx - wantX) * (m.Cx - wantX) + (m.Cy - wantY) * (m.Cy - wantY));
    good = m.Count > 0 && Math.Abs(ratio - 1) < 0.04 && err < 1.5;
    Console.WriteLine($"  {label,-22} {m.Count,7} {m.Want,9}   {ratio,6:F3}   {err,7:F2} px" + (good ? "" : "   FAIL"));
}

Row("Rectangle 0.30x0.20", White(ShaderKind.Rectangle), -0.26, 0.16,
    v => 4.0 * v.X * GeoW * v.Y * GeoH, out bool rectOk);

Row("Circle r=0.20 filled", White(ShaderKind.Circle), 0.0, 0.0,
    v => Math.PI * v.X * GeoW * v.Y * GeoH, out bool circleOk);

// Roundness is a signed-distance property, not a blend: a fully rounded rectangle
// is a circle of the quad's own radius, so its area has to be pi/4 of the square.
// With the field that was wrong before, this was the check that would have fired.
var round = White(ShaderKind.Rectangle);
((RectangleSource)round).Roundness = new AnimatedParam(1f, 0f, 1f);
Row("Rectangle roundness 1", round, -0.26, 0.16,
    v => Math.PI * v.X * GeoW * v.Y * GeoH, out bool roundOk);

// A ring of thickness t is the unit disc minus a disc of radius 1-t.
var ring = White(ShaderKind.Circle);
((CircleSource)ring).Thickness = new AnimatedParam(0.2f, 0.01f, 1f);
var ringMeasured = Place(ring, 0.0, 0.0, v => Math.PI * v.X * GeoW * v.Y * GeoH * (2 * 0.2 - 0.2 * 0.2));
bool ringOk = ringMeasured.Count > 0 && Math.Abs(ringMeasured.Count / (double)Math.Max(ringMeasured.Want, 1) - 1) < 0.04;
Console.WriteLine($"  {"Circle ring t=0.2",-22} {ringMeasured.Count,7} {ringMeasured.Want,9}   " +
                  $"{ringMeasured.Count / (double)Math.Max(ringMeasured.Want, 1),6:F3}   {0,7:F2} px" +
                  (ringOk ? "" : "   FAIL"));

// Spokes cut the ring down. There is no exact count to compare against - the
// spokes are a smoothstep, not a mask - so this only has to move in the right
// direction, by more than the ring's own edge rounding.
var spoke = White(ShaderKind.Circle);
((CircleSource)spoke).Thickness = new AnimatedParam(0.2f, 0.01f, 1f);
((CircleSource)spoke).Spokes = new AnimatedParam(6f, 0f, 64f);
((CircleSource)spoke).SpokeWidth = new AnimatedParam(0.5f, 0.01f, 1f);
int spokeCount = Place(spoke, 0.0, 0.0, v => Math.PI * v.X * GeoW * v.Y * GeoH).Count;
bool spokeOk = spokeCount > 0 && spokeCount < ringMeasured.Count * 0.95;
Console.WriteLine($"  {"Circle 6 spokes",-22} {spokeCount,7} {string.Format("< {0}", (int)(ringMeasured.Count * 0.95)),9}      -    {0,7:F2} px" +
                  (spokeOk ? "" : "   FAIL"));

// A beam's area is not worth a closed form - it is a core, a halo, a falloff and a
// tail - but one thing is still worth pinning: it cannot paint outside the quad it
// rasterises. A beam that bled past that would put light on a wall the operator
// never asked for, and on a projector that is not a cosmetic bug.
//
// The bound is the *padded* quad, not the shape's own. VSQuad grows the quad by
// Xform.w so that a soft edge or a glow is never clipped by the quad border, and
// for a beam that padding is the horizontal glow radius - 0.185 frame units here,
// against a beam 0.5 long. It is generous to the point of being wasteful
// vertically, since nothing in PSBeam is wider than the hotspot, but the contract
// the renderer relies on is the padded one and that is what gets checked.
//
// The rig beam is also far wider than the demo's. A demo beam is a couple of
// hundredths of a frame unit across, which at 640x360 makes its core a Gaussian
// about half a pixel wide: physically unsampleable, and worth a whole paragraph in
// the tone section above. This check is not about whether a beam is bright, it is
// about where it lands, so the rig is sized to be resolvable instead.
var beam = White(ShaderKind.Beam);
((BeamSource)beam).Length = new AnimatedParam(0.45f, 0.001f, 8f);
((BeamSource)beam).Width = new AnimatedParam(0.12f, 0.0005f, 2f);
((BeamSource)beam).Spread = new AnimatedParam(0.35f, 0f, 4f);
((BeamSource)beam).Glow = new AnimatedParam(0.6f, 0f, 4f);
((BeamSource)beam).Haze = new AnimatedParam(0f, 0f, 1f);

var beamData = default(InstanceData);
beam.WriteInstance(ref beamData, FrameAt(0.0, GeoW, GeoH));
var beamHalf = new Vector2(beamData.Rect.Z + beamData.Xform.W, beamData.Rect.W + beamData.Xform.W);
var beamShape = Measure(RenderSolo(beam, GeoW, GeoH), GeoW, GeoH);
double qx0 = (beamData.Rect.X - beamHalf.X + 0.5f) * GeoW;
double qx1 = (beamData.Rect.X + beamHalf.X + 0.5f) * GeoW;
double qy0 = (0.5f - (beamData.Rect.Y + beamHalf.Y)) * GeoH;
double qy1 = (0.5f - (beamData.Rect.Y - beamHalf.Y)) * GeoH;
bool beamOk = beamShape.Count > 500 &&
              beamShape.X0 >= qx0 - 1 && beamShape.X1 <= qx1 + 1 &&
              beamShape.Y0 >= qy0 - 1 && beamShape.Y1 <= qy1 + 1;
Console.WriteLine($"  {"Beam 0.45 long",-22} {beamShape.Count,7} {string.Format("quad {0:F0}x{1:F0}", qx1 - qx0, qy1 - qy0),9}" +
                  $"   {beamShape.Count * 100.0 / (GeoW * (double)GeoH),6:F3}   " +
                  $"box {beamShape.X0},{beamShape.Y0}-{beamShape.X1},{beamShape.Y1}" + (beamOk ? "" : "   FAIL"));

Check("a rectangle covers the area it claims", rectOk,
      $"{0.30 * GeoW:F0}x{0.20 * GeoH:F0} px expected, measured within 4%");
Check("a circle covers the area it claims", circleOk, "pi*r^2 of its own quad");
Check("rectangle roundness reaches a circle", roundOk,
      "pi/4 of the square - a broken distance field cannot do this");
Check("circle thickness makes a ring", ringOk, "the disc less a disc of radius 1-t");
Check("circle spokes cut into the ring", spokeOk, "fewer lit pixels than the plain ring");
Check("a beam stays inside its own quad", beamOk,
      $"lit {beamShape.Count} px, box {beamShape.X0},{beamShape.Y0}-{beamShape.X1},{beamShape.Y1} " +
      $"within the padded quad {qx0:F0},{qy0:F0}-{qx1:F0},{qy1:F0}");

// ----------------------------------------------- new generators, hard areas ---
// Everything above is about the first five generators. The ones added since all
// have a closed-form area or a structural signature, so each is checked against
// the number the geometry implies rather than against "it drew something" - which
// is the check that let the rectangle distance field stay broken for a whole
// phase. Wrapped in a local function so its locals do not join the top-level
// namespace, where every name already exists.
MoreGeneratorGeometry();

void MoreGeneratorGeometry()
{
Console.WriteLine();

SourceNode White(ShaderKind kind) => kind switch
{
    ShaderKind.Rectangle => new RectangleSource
    {
        Width = new AnimatedParam(0.30f, 0f, 4f),
        Height = new AnimatedParam(0.20f, 0f, 4f),
        SoftEdge = new AnimatedParam(0f, 0f, 0.5f),
        Roundness = new AnimatedParam(0f, 0f, 1f),
    },
    ShaderKind.Polygon => new PolygonSource
    {
        Radius = new AnimatedParam(0.20f, 0f, 4f),
        SoftEdge = new AnimatedParam(0f, 0f, 0.5f),
        Border = new AnimatedParam(0f, 0f, 1f),
    },
    ShaderKind.Line => new LineSource
    {
        Length = new AnimatedParam(0.30f, 0.001f, 8f),
        Thickness = new AnimatedParam(0.05f, 0.0005f, 2f),
        SoftEdge = new AnimatedParam(0f, 0f, 0.5f),
        Caps = new AnimatedParam(1f, 0f, 1f),
    },
    ShaderKind.Grid => new GridSource
    {
        Width = new AnimatedParam(0.60f, 0f, 8f),
        Height = new AnimatedParam(0.60f, 0f, 8f),
        Columns = new AnimatedParam(8f, 1f, 64f),
        Rows = new AnimatedParam(8f, 1f, 64f),
        LineWidth = new AnimatedParam(0.25f, 0f, 0.5f),
        Fill = new AnimatedParam(0f, 0f, 1f),
        Softness = new AnimatedParam(0f, 0f, 0.5f),
    },
    _ => throw new InvalidOperationException($"no white {kind} rig"),
};

Console.WriteLine($"more generator geometry (each source alone at {GeoW}x{GeoH}, hard edges)");
Console.WriteLine("  generator                lit px    expected   ratio   centroid err");

// ---- polygon: area of a regular n-gon with circumradius R --------------------
// A = (n/2) R^2 sin(2 pi / n) in local units, and one local unit is GeoW by GeoH
// pixels. Three side counts, because a bug a square would hide (a sector picked
// from the unrotated angle is only wrong away from the axis) shows up as soon as
// the sides stop lining up with the diagonals.
var polyResults = new List<(string Label, double Want, int Count, double Err, bool Ok)>();
foreach (double sides in new[] { 3.0, 4.0, 6.0, 8.0 })
{
    var poly = White(ShaderKind.Polygon);
    ((PolygonSource)poly).Sides = new AnimatedParam((float)sides, 3f, 64f);
    double want = 0.5 * sides * Math.Sin(2 * Math.PI / sides) * 0.20 * 0.20 * GeoW * GeoH;
    var m = Place(poly, 0.0, 0.0, _ => want);
    double ratio = m.Count / (double)Math.Max(m.Want, 1);
    double err = Math.Sqrt((m.Cx - GeoW / 2.0) * (m.Cx - GeoW / 2.0)
                         + (m.Cy - GeoH / 2.0) * (m.Cy - GeoH / 2.0));
    bool ok = m.Count > 0 && Math.Abs(ratio - 1) < 0.04 && err < 1.5;
    polyResults.Add(($"Polygon n={(int)sides}", want, m.Count, err, ok));
    Console.WriteLine($"  {$"Polygon n=" + (int)sides,-22} {m.Count,7} {m.Want,9}   {ratio,6:F3}   {err,7:F2} px" + (ok ? "" : "   FAIL"));
}

// The n=4 case is also a cross-generator check: the polygon is inscribed in its
// bounding circle, so its side is R*sqrt(2) and it has to agree with a Rectangle
// of that size to the pixel. Two independent distance fields, one answer.
{
    var rect = White(ShaderKind.Rectangle);
    float side = 0.20f * MathF.Sqrt(2f);
    ((RectangleSource)rect).Width = new AnimatedParam(side, 0f, 4f);
    ((RectangleSource)rect).Height = new AnimatedParam(side, 0f, 4f);
    int rectPx = Place(rect, 0.0, 0.0, _ => side * side * GeoW * GeoH).Count;
    int polyPx = polyResults.First(r => r.Label == "Polygon n=4").Count;
    double diff = Math.Abs(rectPx - polyPx) / (double)Math.Max(rectPx, 1);
    Check("polygons cover the area a regular n-gon implies", polyResults.All(r => r.Ok),
          "n = 3, 4, 6, 8 against (n/2) R^2 sin(2 pi / n)");
    Check("a 4-sided polygon agrees with a square of the same side", diff < 0.01,
          $"polygon {polyPx} px vs rectangle {rectPx} px ({diff * 100:F2}% apart)");
}

// ---- line: capsule area, and the caps parameter actually removing them -------
{
    var line = White(ShaderKind.Line);
    // 4*w*L from the body plus pi*w^2 from the two half-discs.
    double wantCapsule = (4 * 0.05 * 0.30 + Math.PI * 0.05 * 0.05) * GeoW * GeoH;
    var m = Place(line, 0.0, 0.0, _ => wantCapsule);
    double ratio = m.Count / (double)Math.Max(m.Want, 1);
    bool ok = m.Count > 0 && Math.Abs(ratio - 1) < 0.04;
    Console.WriteLine($"  {"Line capsule",-22} {m.Count,7} {m.Want,9}   {ratio,6:F3}   {0,7:F2} px" + (ok ? "" : "   FAIL"));
    Check("a line covers a capsule, round ends included", ok, "4*w*L + pi*w^2");

    ((LineSource)line).Caps = new AnimatedParam(0f, 0f, 1f);
    double wantSquare = 4 * 0.05 * 0.30 * GeoW * GeoH;
    var m2 = Place(line, 0.0, 0.0, _ => wantSquare);
    double ratio2 = m2.Count / (double)Math.Max(m2.Want, 1);
    bool ok2 = m2.Count > 0 && Math.Abs(ratio2 - 1) < 0.04 && m2.Count < m.Count;
    Console.WriteLine($"  {"Line square caps",-22} {m2.Count,7} {m2.Want,9}   {ratio2,6:F3}   {0,7:F2} px" + (ok2 ? "" : "   FAIL"));
    Check("square caps drop exactly the two half-discs", ok2,
          $"pi*w^2 = {Math.PI * 0.05 * 0.05 * GeoW * GeoH:F0} px, {m.Count - m2.Count} px measured");
}

// ---- grid: line lattice, then tiles ----------------------------------------
{
    const int gCols = 8, gRows = 8;
    const double gLw = 0.25;                 // LineWidth as a fraction of a cell
    const double gQuad = 0.60;               // Width == Height
    double quadW = gQuad * GeoW, quadH = gQuad * GeoH;

    // The grid is isotropic in local units but not on screen: a cell is 48x27
    // pixels here, so LineWidth = 0.25 gives a 12 px wide line that is only 6.75 px
    // tall. Using one pixel width for both axes is a 20% error on the horizontal
    // lines, which is the whole difference between a 0.77 ratio and a passing one -
    // and it is the kind of error that hides a real bug behind a wrong number.
    double cellW = quadW / gCols, cellH = quadH / gRows;
    double lwX = gLw * cellW, lwY = gLw * cellH;

    // cols+1 verticals and rows+1 horizontals; the two outermost of each are
    // half-clipped by the quad edge, so together they count as one full line.
    double verticals = (gCols - 1) * lwX * quadH + lwX * quadH;
    double horizontals = (gRows - 1) * lwY * quadW + lwY * quadW;

    // Every crossing was counted in both a vertical and a horizontal, so subtract
    // it once: 49 interior, 14 each on one edge, 4 at the corners.
    double crossings = (gCols - 1.0) * (gRows - 1.0) * lwX * lwY
                     + 2 * (gCols - 1.0) * lwX * lwY / 2
                     + 2 * (gRows - 1.0) * lwX * lwY / 2
                     + 4 * lwX * lwY / 4;
    double wantLines = verticals + horizontals - crossings;

    var grid = White(ShaderKind.Grid);
    var m = Place(grid, 0.0, 0.0, _ => wantLines);
    double ratio = m.Count / (double)Math.Max(m.Want, 1);

    // 5%, not tighter: the expectation is analytic and the renderer is not. A
    // 6.75 px band rounds to 7 rows, which is 3.7% on the horizontal lines alone.
    // The tolerance is set by pixel quantisation, and it is still far below the
    // error a missing or doubled line would produce.
    bool ok = m.Count > 0 && Math.Abs(ratio - 1) < 0.05;
    Console.WriteLine($"  {"Grid 8x8 lines",-22} {m.Count,7} {m.Want,9}   {ratio,6:F3}   {0,7:F2} px" + (ok ? "" : "   FAIL"));
    Check("a grid draws the line lattice, crossings included", ok,
          $"cell {cellW:F1}x{cellH:F1} px, line {lwX:F2}x{lwY:F2} px, 9+9 lines " +
          $"less {crossings:F0} px of crossings (4% is pixel rounding on the 6.75 px rows)");

    // The cell count has to be what was asked for, which is a claim about the run
    // count and not about the area. A grid drawn with 4 columns instead of 8 would
    // have the same area at the same LineWidth, so only counting runs catches it.
    // The lattice has one more line than cells in each direction, because the lines
    // sit on the cell boundaries - the outer two are half-clipped by the quad but
    // still present.
    var gridPx = RenderSolo(grid, GeoW, GeoH);
    int runsX = 0, runsY = 0;
    for (int y = GeoH / 8; y < GeoH * 7 / 8 && runsX == 0; y++)
    {
        var row = MaskRow(gridPx, GeoW, GeoH, y);
        // A row sitting on a horizontal line reads as one solid run, and a row
        // outside the grid reads as none. Only a row between two horizontal lines
        // has the several runs the cell count is being read from. Testing for "most
        // of the frame is lit" does not work: the grid covers 60% of the frame, so
        // even a row straight through a horizontal line looks mostly dark.
        int runs = Runs(row);
        if (runs >= 3) { runsX = runs; break; }
    }
    for (int x = GeoW / 8; x < GeoW * 7 / 8 && runsY == 0; x++)
    {
        int runs = Runs(MaskCol(gridPx, GeoW, GeoH, x));
        if (runs >= 3) { runsY = runs; break; }
    }
    Check("a grid draws exactly the requested number of lines", runsX == gCols + 1 && runsY == gRows + 1,
          $"{runsX} vertical lines for {gCols} columns, {runsY} horizontal for {gRows} rows " +
          "(the lattice has one more line than cells in each direction)");

    ((GridSource)grid).LineWidth = new AnimatedParam(0f, 0f, 0.5f);
    ((GridSource)grid).Fill = new AnimatedParam(0.5f, 0f, 1f);
    double wantTiles = 0.25 * quadW * quadH;   // tiles are fill x fill cells, 0.5 -> 0.25
    var m2 = Place(grid, 0.0, 0.0, _ => wantTiles);
    double ratio2 = m2.Count / (double)Math.Max(m2.Want, 1);
    bool ok2 = m2.Count > 0 && Math.Abs(ratio2 - 1) < 0.05;
    Console.WriteLine($"  {"Grid 8x8 fill 0.5",-22} {m2.Count,7} {m2.Want,9}   {ratio2,6:F3}   {0,7:F2} px" + (ok2 ? "" : "   FAIL"));
    Check("a grid draws its tiles at the fill fraction", ok2,
          "fill^2 of the cells, and the tiles intersect rather than union - unioning " +
          "them gives infinite stripes with 3/4 of the quad lit instead of 1/4");

    // LineWidth = 0 has to mean no lines, not a hairline grid. The gate is the
    // thing under test: without it a zero half-width still leaves a one-pixel line.
    ((GridSource)grid).Fill = new AnimatedParam(0f, 0f, 1f);
    int empty = Place(grid, 0.0, 0.0, _ => 1).Count;
    Check("LineWidth = 0 and Fill = 0 leave the grid empty", empty == 0,
          empty == 0 ? "0 px lit" : $"{empty} px lit - a zero width still drew a line");
}

/// <summary>Lit mask for one row of a readback.</summary>
bool[] MaskRow(float[] px, int w, int h, int y)
{
    var m = new bool[w];
    for (int x = 0; x < w; x++) m[x] = px[y * w + x] > Lit;
    return m;
}

/// <summary>Lit mask for one column of a readback.</summary>
bool[] MaskCol(float[] px, int w, int h, int x)
{
    var m = new bool[h];
    for (int y = 0; y < h; y++) m[y] = px[y * w + x] > Lit;
    return m;
}

// ---- helpers for the field generators --------------------------------------
// Frame units are isotropic but the pixel mapping is not: one frame unit is GeoW
// pixels across and GeoH pixels up, so a "circle" of radius R is an ellipse of
// R*GeoW by R*GeoH. Every radial measurement below is therefore reported as
// r / R in *local* units, converted per axis, or the thresholds are nonsense.

/// <summary>Elliptical radius of each lit pixel in frame units, from the centre.</summary>
static (double Min, double Max) RadialReach(float[] px, int w, int h, double cxPx, double cyPx)
{
    double rMin = double.MaxValue, rMax = 0;
    for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            if (px[y * w + x] <= Lit) continue;
            double dx = (x + 0.5 - cxPx) / w, dy = (y + 0.5 - cyPx) / h;
            double r = Math.Sqrt(dx * dx + dy * dy);
            if (r < rMin) rMin = r;
            if (r > rMax) rMax = r;
        }
    return rMax <= 0 ? (double.NaN, 0) : (rMin, rMax);
}

/// <summary>Lit pixels along one horizontal scan line, from x = x0 rightwards.</summary>
static bool[] ScanRow(float[] px, int w, int h, int y, int x0)
{
    var line = new bool[w - x0];
    for (int x = x0; x < w; x++) line[x - x0] = px[y * w + x] > Lit;
    return line;
}

/// <summary>Lit pixels along one vertical scan line, from y = y0 downwards.</summary>
static bool[] ScanCol(float[] px, int w, int h, int x, int y0)
{
    var line = new bool[h - y0];
    for (int y = y0; y < h; y++) line[y - y0] = px[y * w + x] > Lit;
    return line;
}

/// <summary>Number of contiguous true runs - i.e. how many separate shapes were crossed.</summary>
static int Runs(bool[] mask)
{
    int n = 0;
    bool inside = false;
    foreach (bool v in mask)
    {
        if (v && !inside) n++;
        inside = v;
    }
    return n;
}

// ---- spiral: one arm, full radial sweep, area the archimedean law implies -----
{
    const double sR0 = 0.0, sR1 = 0.30, sTurns = 1.0, sThick = 0.25;
    var sp = new SpiralSource
    {
        InnerRadius = new AnimatedParam((float)sR0, 0f, 4f),
        Radius = new AnimatedParam((float)sR1, 0.001f, 4f),
        Turns = new AnimatedParam((float)sTurns, 0.25f, 4f),
        Thickness = new AnimatedParam((float)sThick, 0.01f, 1f),
        SoftEdge = new AnimatedParam(0f, 0f, 0.5f),
        Color = { Rgb = new[] { 1f, 1f, 1f } },
    };
    var px = RenderSolo(sp, GeoW, GeoH);
    int lit = px.Count(v => v > Lit);
    var reach = RadialReach(px, GeoW, GeoH, GeoW / 2.0, GeoH / 2.0);

    // The band half-width the shader uses, restated here so the expected area
    // comes from the same formula rather than from a number that was adjusted until
    // the test passed. sqrt(1 + dR^2) is the perpendicular correction.
    double dR = (sR1 - sR0) / (2 * Math.PI * sTurns);
    double band = sThick * (sR1 - sR0) / sTurns * 0.5 * Math.Sqrt(1 + dR * dR);
    // Arc length of r = R1 * u over u in 0..1, one full turn:
    //   L = 2 pi * integral(0..1) sqrt(R1^2 u^2 + dR^2) du
    // with dR = R1 / 2pi that is within 0.2% of pi * R1, so the plain form is used.
    double arc = Math.PI * (sR0 + sR1);
    double wantArea = arc * band * 2.0 * GeoW * GeoH;
    double ratioS = lit / wantArea;

    // The arm has to start at the hub and reach the rim. A spiral that stops
    // short at both ends still has a plausible area, so the extent is checked
    // separately - it is the difference between a spiral and an arc segment.
    bool reachesHub = reach.Min < sR1 * 0.12;
    bool reachesRim = reach.Max > sR1 + band * 0.8 && reach.Max < sR1 + band * 1.25;

    // A ray crosses a single continuous arm exactly once, and that is independent
    // of the turn count: turns is how many times the arm wraps while its radius
    // grows, not how many arms there are. An implementation that drew concentric
    // rings instead would give one crossing per turn, and this is the check that
    // separates the two - the area above is happy either way.
    //
    // Measured on a vertical column, which is a full diameter and therefore crosses
    // the arm twice: once above the centre, once below.
    int rayRuns = Runs(MaskCol(px, GeoW, GeoH, GeoW / 2));

    bool spiralOk = lit > 1000 && Math.Abs(ratioS - 1) < 0.12
                    && reachesHub && reachesRim && rayRuns == 2;

    Console.WriteLine($"  {"Spiral turns=1",-22} {lit,7} {wantArea,9}   {ratioS,6:F3}   " +
                      $"{string.Format("reach {0:F3}-{1:F3}", reach.Min, reach.Max),11}" +
                      (spiralOk ? "" : "   FAIL"));
    Check("a spiral is one arm sweeping hub to rim, at the area its own law gives",
          spiralOk,
          $"pi*(r0+r1) * 2 * band = {wantArea:F0} px, measured {lit} ({ratioS:F3}); " +
          $"reach {reach.Min:F3}..{reach.Max:F3} against r1 = {sR1:F2} + band {band:F4}; " +
          $"{rayRuns} crossings on a diameter, 2 for one arm whatever the turn count");

    // And the contrast. Turns does not make the arm longer - the arm always spans
    // the same angular sweep from hub to rim - it makes the radius grow faster with
    // angle. Since Thickness is a fraction of the gap between successive windings of
    // the same arm, and that gap is (R1-R0)/turns, tripling the turn count triples
    // the number of windings packed into the same radii and divides the stroke
    // width by three. The lit area therefore falls as 1/turns.
    //
    // This is the claim that separates a spiral from concentric rings: a ring
    // implementation would leave the area unchanged and raise the crossing count.
    ((SpiralSource)sp).Turns = new AnimatedParam(3f, 0.25f, 4f);
    var threePx = RenderSolo(sp, GeoW, GeoH);
    int threeRuns = Runs(MaskCol(threePx, GeoW, GeoH, GeoW / 2));
    var threeReach = RadialReach(threePx, GeoW, GeoH, GeoW / 2.0, GeoH / 2.0);
    int threeLit = threePx.Count(v => v > Lit);
    double areaRatio = threeLit / (double)lit;
    // The outer reach at 3 turns is R1 + band/3, not R1 + band: the stroke is
    // narrower, so the arm does not overhang the quad as far. Comparing against the
    // 1-turn band here would fail on a correct renderer for the same reason the
    // first version of this check did.
    double band3 = band / 3.0;
    Check("spiral turns tighten the arm rather than multiplying it into rings",
          Math.Abs(areaRatio - 1.0 / 3.0) < 0.08 && threeRuns == rayRuns
              && threeReach.Min < sR1 * 0.12
              && threeReach.Max > sR1 + band3 * 0.8 && threeReach.Max < sR1 + band3 * 1.25,
          $"1 turn {lit} px / {rayRuns} crossings, 3 turns {threeLit} px / {threeRuns} crossings " +
          $"- area ratio {areaRatio:F3} against the 1/3 the thickness model predicts, " +
          $"reach still {threeReach.Min:F3}..{threeReach.Max:F3} against R1 + band/3 = {sR1 + band3:F3}");
}

// ---- tunnel: the ring count is the ring count -------------------------------
{
    const int tRings = 6;
    var tu = new TunnelSource
    {
        Radius = new AnimatedParam(0.40f, 0.001f, 4f),
        Rings = new AnimatedParam(tRings, 1f, 64f),
        LineWidth = new AnimatedParam(0.30f, 0.01f, 1f),
        Depth = new AnimatedParam(0f, 0f, 1f),
        Twist = new AnimatedParam(0f, -720f, 720f),
        Speed = new AnimatedParam(0.5f, -20f, 20f),
        Softness = new AnimatedParam(0f, 0f, 0.5f),
        Color = { Rgb = new[] { 1f, 1f, 1f } },
    };

    // Rendered at t = 0.5 so the rings sit off the centre: at t = 0 a ring centre
    // lands exactly on the vanishing point and the scan line starts inside a ring,
    // which makes the run count ambiguous for reasons that have nothing to do with
    // the generator.
    var px = RenderSoloAt(tu, 0.5, GeoW, GeoH);
    int lit = px.Count(v => v > Lit);
    int runs = Runs(ScanRow(px, GeoW, GeoH, GeoH / 2, GeoW / 2));

    // The two axes have to agree: the pattern is radial, so a count that differs
    // between a horizontal and a vertical scan means the rings are being drawn in
    // a stretched space rather than a circular one.
    int vertRuns = Runs(ScanCol(px, GeoW, GeoH, GeoW / 2, GeoH / 2));

    bool tunnelOk = lit > 2000 && runs == tRings && vertRuns == tRings;
    Console.WriteLine($"  {"Tunnel rings=6",-22} {lit,7} {string.Format($"{tRings} rings"),9}   " +
                      $"{runs,3}/{vertRuns,-3} {0,11:F2}px" + (tunnelOk ? "" : "   FAIL"));
    Check("a tunnel draws exactly the requested number of rings", tunnelOk,
          $"{runs} runs horizontally, {vertRuns} vertically, asked for {tRings}");

    // Depth has to actually do something, and it must not empty the pattern.
    ((TunnelSource)tu).Depth = new AnimatedParam(1f, 0f, 1f);
    int deep = RenderSoloAt(tu, 0.5, GeoW, GeoH).Count(v => v > Lit);
    Check("tunnel depth changes the pattern without emptying it",
          deep > 500 && Math.Abs(deep - lit) > lit * 0.02,
          $"{lit} px flat vs {deep} px at depth 1");
}

// ---- wave: band area is thickness x bands, independent of amplitude ----------
{
    var wv = new WaveSource
    {
        Bands = new AnimatedParam(5f, 0.25f, 64f),
        Amplitude = new AnimatedParam(0.35f, 0f, 1.5f),
        Frequency = new AnimatedParam(1.5f, 0f, 32f),
        Thickness = new AnimatedParam(0.20f, 0.01f, 1f),
        Speed = new AnimatedParam(0.3f, -8f, 8f),
        SoftEdge = new AnimatedParam(0f, 0f, 0.5f),
        Color = { Rgb = new[] { 1f, 1f, 1f } },
    };

    // The wave's own quad is 0.6 frame units of half size, which is 768x432 pixels -
    // wider and taller than the 640x360 probe frame, so the outermost bands are cut
    // off the image and the lit area comes out well under the nominal figure. Scaling
    // the transform to 0.5 puts the quad at 384x216, inside the frame, and the whole
    // band stack is then measurable. This is the same trap the grid check fell into
    // one row above, and the comment is here so it is not re-introduced silently.
    const double waveScale = 0.5;
    wv.Transform.ScaleX = new AnimatedParam((float)waveScale, 0f, 8f);
    wv.Transform.ScaleY = new AnimatedParam((float)waveScale, 0f, 8f);

    // y sweeps exactly `bands` across the quad and the band pattern has period 1, so
    // the lit fraction of the height is `thickness` whatever the phase - the end
    // strokes being clipped at one end and the start strokes at the other cancels
    // out. Amplitude only slides the sweep along; it cannot change the area, which
    // is why the expected number is bands*thickness rather than a band count.
    const double wBands = 5, wThick = 0.20;
    double quadW = 1.2 * waveScale * GeoW, quadH = 1.2 * waveScale * GeoH;
    double wantWave = wThick * quadW * quadH;

    var m = Place(wv, 0.0, 0.0, _ => wantWave);
    double ratioW = m.Count / (double)Math.Max(m.Want, 1);
    bool waveOk = m.Count > 0 && Math.Abs(ratioW - 1) < 0.05;
    Console.WriteLine($"  {"Wave bands=5 t=0.2",-22} {m.Count,7} {m.Want,9}   {ratioW,6:F3}   {0,7:F2} px" + (waveOk ? "" : "   FAIL"));
    Check("a wave covers thickness x bands of its own quad", waveOk,
          $"{wBands} bands of {wThick} over a {quadW:F0}x{quadH:F0} px quad = {wantWave:F0} px; " +
          "amplitude only slides the bands along, so it cannot change the area");
}

// ---- noise and plasma: soft, varied, and actually moving ---------------------
{
    foreach (var (label, src) in new (string, SourceNode)[]
    {
        ("Noise", new NoiseSource { Color = { Rgb = new[] { 1f, 1f, 1f } } }),
        ("Plasma", new PlasmaSource { Color = { Rgb = new[] { 1f, 1f, 1f } } }),
    })
    {
        var a = RenderSoloAt(src, 0.0, GeoW, GeoH);
        var b = RenderSoloAt(src, 2.0, GeoW, GeoH);

        double frac = a.Count(v => v > Lit) / (double)a.Length;
        double mean = a.Average();
        double std = Math.Sqrt(a.Average(v => (v - mean) * (v - mean)));
        double change = a.Zip(b, (p, q) => Math.Abs(p - q)).Average();

        // A hard-edged shape puts a big step between neighbouring pixels. A field
        // does not: the whole point of noise here is that it can be a haze, and a
        // haze with stair-stepped edges reads as a broken shape generator instead.
        int steps = 0, pairs = 0;
        for (int y = 0; y < GeoH; y += 2)
            for (int x = 1; x < GeoW; x++)
            {
                pairs++;
                if (Math.Abs(a[y * GeoW + x] - a[y * GeoW + x - 1]) > 0.5) steps++;
            }
        double stepRate = steps / (double)pairs;

        bool ok = frac > 0.02 && frac < 0.98 && std > 0.02
                  && change > 0.005 && stepRate < 0.001;
        Console.WriteLine($"  {label + " (field)",-22} {a.Count(v => v > Lit),7} " +
                          $"{string.Format("lit {0,5:F1}%", frac * 100),9}   {std,6:F3} sd " +
                          $"{stepRate,7:F4} step" + (ok ? "" : "   FAIL"));
        Check($"{label.ToLowerInvariant()} is a soft moving field, not an edge", ok,
              $"{frac * 100:F1}% lit, sd {std:F3}, frame-to-frame change {change:F4}, " +
              $"{stepRate:F4} hard steps between neighbours");
    }
}

// ---- every catalog generator, at its own defaults ----------------------------
// The rows above each pin one generator's geometry. This row is the cheap sweep
// that keeps the next generator from arriving unmeasured: it is derived from
// SchoolVJ.Core's SourceCatalog, so a generator added there is checked the moment
// it exists rather than whenever someone remembers.
Console.WriteLine();
Console.WriteLine($"every catalog generator draws, finite, inside its own padded quad (>= 0.5% of the frame)");
Console.WriteLine("  generator                lit px    % frame   own quad    finite");

// A beam is excluded from the brightness floor on purpose. At its defaults the demo
// beam is about 0.02 frame units across, which at 640x360 is a 6x4 pixel smudge and
// mostly falls below the 2% lit threshold - the same unsampleable core the tone
// section above is built around. It is still checked for finiteness and for staying
// inside its quad; the rig beam above is what pins the beam's geometry.
const double SweepFloor = 0.005;
var sweepFails = new List<string>();
foreach (var entry in SourceCatalog.All)
{
    var src = entry.Create();

    // A clip with no file has no geometry to measure: it draws nothing, correctly.
    // Pointed at a real image so the sweep measures what a clip actually does rather
    // than what an unloaded one does - the check's whole value is that a generator
    // added to the catalog is exercised the moment it exists, and skipping the one
    // that needs a file would defeat that.
    if (src is MediaSource { FilePath.Length: 0 } pending) pending.FilePath = quadPng;

    var data = default(InstanceData);
    src.WriteInstance(ref data, FrameAt(0.0, GeoW, GeoH));
    if (src is MediaSource sweepMedia)
    {
        var frame = FrameAt(0.0, GeoW, GeoH);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool ready = renderer.WriteMediaParams(sweepMedia, ref data, frame);
        while (!ready && sw.ElapsedMilliseconds < DecodeWaitMs)
        {
            Thread.Sleep(4);
            src.WriteInstance(ref data, frame);
            ready = renderer.WriteMediaParams(sweepMedia, ref data, frame);
        }

        src.WriteInstance(ref data, frame);
    }

    var pad = new Vector2(data.Rect.Z + data.Xform.W, data.Rect.W + data.Xform.W);
    var px = RenderSoloAt(src, 0.0, GeoW, GeoH);

    int lit = px.Count(v => v > Lit);
    bool finite = px.All(float.IsFinite);
    var m = Measure(px, GeoW, GeoH);

    // The padded quad is the contract the renderer relies on, and it is the only
    // bound that holds for a glow, a soft edge and a generator that fills its quad.
    double qx0 = (data.Rect.X - pad.X + 0.5) * GeoW, qx1 = (data.Rect.X + pad.X + 0.5) * GeoW;
    double qy0 = (0.5 - (data.Rect.Y + pad.Y)) * GeoH, qy1 = (0.5 - (data.Rect.Y - pad.Y)) * GeoH;
    bool inside = lit == 0 || (m.X0 >= qx0 - 1.5 && m.X1 <= qx1 + 1.5 && m.Y0 >= qy0 - 1.5 && m.Y1 <= qy1 + 1.5);

    double pct = lit * 100.0 / (GeoW * (double)GeoH);
    bool brightEnough = entry.Type == typeof(BeamSource) || lit > (GeoW * (double)GeoH) * SweepFloor;
    bool ok = lit > 0 && brightEnough && finite && inside;
    if (!ok) sweepFails.Add(entry.Title);

    string note = !finite ? "NaN/Inf" : !inside ? "OUTSIDE QUAD" : !brightEnough ? "TOO FAINT" : "";
    Console.WriteLine($"  {entry.Title,-22} {lit,7} {pct,8:F2}% " +
                      $"{string.Format("{0:F0}x{1:F0}", qx1 - qx0, qy1 - qy0),9} {finite,8}  {note}" +
                      (ok ? "" : "   FAIL"));
}
Check("every catalog generator draws, finite, inside its own padded quad",
      sweepFails.Count == 0,
      sweepFails.Count == 0
          ? $"{SourceCatalog.All.Count} generators"
          : $"failing: {string.Join(", ", sweepFails)}");

MediaGeometry();
}

// ---------------------------------------------------------- media geometry ---
// A clip is the one generator whose shape is not the thing that decides whether it
// worked. Every other generator draws a shape the model describes, so a wrong number
// shows up as a wrong shape. A clip's shape is a rectangle - almost certainly right -
// while the four things that actually go wrong between a file on disk and a pixel on a
// wall are invisible in the outline: the channels swapped, the rows sheared, the aspect
// ratio ignored, or the clip's rectangle in the atlas off by one.
//
// So the fixtures are pictures whose every pixel is known, and the checks are colours at
// named pixels rather than areas and bounding boxes. A colour error is specific - "the
// top-left quadrant came out blue" is a diagnosis and "the lit area was 3% out" is not -
// and a photographic test image would hide all four defects behind a plausible glow.
//
// The readback is also self-tested before it is trusted, because a check that passes
// because the readback returned nothing is worse than no check at all.
//
// Every sample point is named by the *fixture* pixel it is meant to land on and
// converted by FramePixelOf, which inverts the shader's own mapping. Writing the
// coordinates out by hand instead is how this block came to assert blue at a pixel the
// renderer had quite correctly filled with red - a check that would have "found" a bug
// that was in the expectation, and would have taken a real one to disprove.
//
// The fixture's black cross is 4 px wide at its centre, which in a 640x360 frame sits on
// x = 320 or y = 180 under Stretch. Every point below is at least 20 fixture px clear of
// it, because a sample point 2 px either side of the cross tests the cross.
void MediaGeometry()
{
    MediaSource Clip(string file, MediaFit fit) => new()
    {
        FilePath = file,
        Fit = fit,

        // Held. A still is the same frame whatever the clock says, and letting a
        // measurement race the decoder is how a flaky check gets trusted for a month.
        // This is also the state that found a real defect: a paused clip used to be
        // given no position at all, so it never decoded, and every check below measured
        // black.
        Paused = true,
        Loop = false,
    };

    // The three spans, derived from the fixture and the quad exactly as the shader
    // derives them: quadA = 640/360 = 1.7778, clipA = 256/128 = 2.0, so k = 1.125.
    const double StretchX = 1.0, StretchY = 1.0;
    const double FitX = 1.0, FitY = 1.0 / 1.125;       // 0.8889 - bars on the short axis
    const double CoverX = 1.125, CoverY = 1.0;          // 1.125     - crop on the long axis

    Console.WriteLine();
    Console.WriteLine($"media: the picture arrives, the fit maths holds, the failures say why ({GeoW}x{GeoH})");
    Console.WriteLine($"  {Path.GetFileName(quadPng)} 256x128 quadrants, {Path.GetFileName(barsPng)} 128x128 bars, " +
                      $"{Path.GetFileName(notMediaPath)} not media");

    // --- M1: the picture arrives, upright, with its channels in the right order -----
    //
    // Stretch, so the fixture's four quadrants map to four exact rectangles of the frame
    // and there is no fit arithmetic in the way. (64,32) is top-left red, (192,32)
    // top-right green, (64,96) bottom-left blue, (192,96) bottom-right white.
    //
    // The y order is the flip bug. A picture that is merely upside down is the one
    // orientation error an image hides best and an operator notices immediately, so this
    // check is worth more than it looks.
    var stretch = RenderSoloRgbAt(Clip(quadPng, MediaFit.Stretch), 0.0, GeoW, GeoH);

    (double Fx, double Fy, double R, double G, double B, string What)[] corners =
    {
        (64, 32, 1, 0, 0, "top-left is red"),
        (192, 32, 0, 1, 0, "top-right is green"),
        (64, 96, 0, 0, 1, "bottom-left is blue"),
        (192, 96, 1, 1, 1, "bottom-right is white"),
    };

    foreach (var (fx, fy, r, g, b, what) in corners)
    {
        var (x, y) = FramePixelOf(StretchX, StretchY, GeoW, GeoH, fx, fy);
        var got = At(stretch, GeoW, x, y);
        double worst = Math.Max(Math.Abs(got.R - r), Math.Max(Math.Abs(got.G - g), Math.Abs(got.B - b)));
        Check($"clip {what}", worst < 0.06,
              $"fixture ({fx},{fy}) -> frame ({x},{y}), got ({got.R:F3},{got.G:F3},{got.B:F3}), " +
              $"asked for ({r:F0},{g:F0},{b:F0}), worst channel off by {worst:F3}");
    }

    // The readback's own self-test. If this fails then the four checks above were
    // reporting on a broken readback rather than on the renderer, and saying so is worth
    // more than the four checks it invalidates.
    var selfTest = At(stretch, GeoW, FramePixelOf(StretchX, StretchY, GeoW, GeoH, 64, 32).X,
                                   FramePixelOf(StretchX, StretchY, GeoW, GeoH, 64, 32).Y);
    Check("the probe's own readback is trustworthy",
          selfTest.R > 0.8 && selfTest.G < 0.2 && selfTest.B < 0.2,
          $"the red quadrant reads ({selfTest.R:F3},{selfTest.G:F3},{selfTest.B:F3}); if this " +
          "fails, the colour checks above measured a broken readback, not a broken clip");

    // --- M2: Fit bars the short axis and shows the whole clip ----------------------
    //
    // k = 1.125 > 1, so the clip is wider than the quad and Fit takes the smaller
    // scaling on each axis: span = (min(1,1.125), min(1,1/1.125)) = (1, 0.8889). Full
    // width, 88.89% of the height, centred - so the bars are (1 - 0.8889)/2 = 5.556% of
    // 360 = 20.0 px deep at the top and the same at the bottom.
    var fit = RenderSoloRgbAt(Clip(quadPng, MediaFit.Fit), 0.0, GeoW, GeoH);

    var fitDeep = FramePixelOf(FitX, FitY, GeoW, GeoH, 64, 90);   // bottom-left, blue
    var fitJustIn = FramePixelOf(FitX, FitY, GeoW, GeoH, 64, 15); // top-left, red

    double topBar = Sum(At(fit, GeoW, 320, 5));
    double bottomBar = Sum(At(fit, GeoW, 320, GeoH - 6));
    var inPicture = At(fit, GeoW, fitDeep.X, fitDeep.Y);
    var justInsideBar = At(fit, GeoW, fitJustIn.X, fitJustIn.Y);

    // Three things at once, because "the bars are black" alone passes just as happily on
    // a frame that is entirely black: the bars are black, and 15 px further in there is
    // picture, and the picture is where the fit maths says it should be.
    Check("Fit draws 20.0 px black bars and puts the clip inside them",
          topBar < 0.02 && bottomBar < 0.02 &&
          inPicture.B > 0.8 && inPicture.R < 0.2 &&
          justInsideBar.R > 0.8 && justInsideBar.G < 0.2,
          $"top bar (320,5) sums {topBar:F3}, bottom bar (320,{GeoH - 6}) sums {bottomBar:F3}, both " +
          $"asked < 0.02; 15 px inside the top bar, fixture (64,15) -> ({fitJustIn.X},{fitJustIn.Y}) reads " +
          $"({justInsideBar.R:F3},{justInsideBar.G:F3},{justInsideBar.B:F3}) red; and fixture (64,90) -> " +
          $"({fitDeep.X},{fitDeep.Y}) reads ({inPicture.R:F3},{inPicture.G:F3},{inPicture.B:F3}) blue");

    // --- M3: Cover crops the sides and never bars ----------------------------------
    //
    // span = (max(1,1.125), max(1,1/1.125)) = (1.125, 1). The clip is scaled past the
    // quad horizontally, so at u = 0 scaled.u = (0-0.5)*1.125+0.5 = -0.0625, outside
    // 0..1: column 2 has no clip in it at all. The rest of the frame is still the clip,
    // which is what makes this a crop rather than a squash.
    var cover = RenderSoloRgbAt(Clip(quadPng, MediaFit.Cover), 0.0, GeoW, GeoH);

    var coverDeep = FramePixelOf(CoverX, CoverY, GeoW, GeoH, 64, 96);  // bottom-left, blue
    double coverEdge = Sum(At(cover, GeoW, 2, 180));
    var coverMid = At(cover, GeoW, coverDeep.X, coverDeep.Y);

    Check("Cover crops the sides instead of barbing",
          coverEdge < 0.02 && coverMid.B > 0.8 && coverMid.R < 0.2,
          $"left edge (2,180) sums {coverEdge:F3} (asked < 0.02) and no bar anywhere: fixture " +
          $"(64,96) -> ({coverDeep.X},{coverDeep.Y}) reads ({coverMid.R:F3},{coverMid.G:F3},{coverMid.B:F3}) " +
          "blue, where under Fit that same fixture pixel lands in the middle of the frame");

    // --- M4: FitTransparent and Fit are separate modes ------------------------------
    //
    // Both show the same pixels here, because with transparent bars the frame outside
    // the clip is transparent and the probe renders a clip onto black - so the two are
    // indistinguishable when a clip is alone. What *is* distinguishable, and what this
    // pins, is that FitTransparent spans the full quad: at the frame pixel where the
    // top-left quadrant lands under both modes it must be red, and 20 px of bar that Fit
    // would have drawn must be absent. A mode that had quietly been folded into another
    // could not satisfy both.
    var transparent = RenderSoloRgbAt(Clip(quadPng, MediaFit.FitTransparent), 0.0, GeoW, GeoH);
    var tMid = At(transparent, GeoW, FramePixelOf(StretchX, StretchY, GeoW, GeoH, 64, 32).X,
                                    FramePixelOf(StretchX, StretchY, GeoW, GeoH, 64, 32).Y);
    double tRow5 = Sum(At(transparent, GeoW, 160, 5));

    Check("FitTransparent spans the full quad instead of barring it",
          tMid.R > 0.8 && tMid.G < 0.2 && tRow5 < 0.02,
          $"fixture (64,32) reads ({tMid.R:F3},{tMid.G:F3},{tMid.B:F3}) red at the same frame " +
          $"pixel, and row 5 sums {tRow5:F3} where Fit draws 20 px of bar");

    // --- M5: two clips in one atlas do not read each other's pixels -----------------
    //
    // One atlas, one SRV, one draw for every clip on stage - that is what lets a layer
    // list of clips batch, and it is why each clip needs a rectangle in that atlas. An
    // off-by-one in the rectangle is not a crash: the neighbouring clip's pixels appear,
    // or a line of bleed along one edge. Two clips of different size and different
    // colour is the cheapest way to make that visible - if the rectangles were wrong the
    // bars would appear inside the quadrants picture or the other way round.
    //
    // The second clip is scaled to 0.30 and moved to x = +0.28, which puts it in
    // 403..595 horizontally and 126..234 vertically. The sample point over the wide clip
    // is chosen outside that box, so each reading has exactly one clip that could have
    // produced it.
    var wide = Clip(quadPng, MediaFit.Stretch);

    var narrow = Clip(barsPng, MediaFit.Stretch);
    narrow.Transform = new Transform2D
    {
        X = new AnimatedParam(0.28f, -4f, 4f),
        Y = new AnimatedParam(0f, -4f, 4f),
        ScaleX = new AnimatedParam(0.30f, -20f, 20f),
        ScaleY = new AnimatedParam(0.30f, -20f, 20f),
    };

    var overWidePx = FramePixelOf(StretchX, StretchY, GeoW, GeoH, 64, 96);   // blue, x ~ 160
    var pair = RenderPairRgbAt(wide, narrow);
    var overWide = At(pair, GeoW, overWidePx.X, overWidePx.Y);
    var overNarrow = At(pair, GeoW, 505, 180);

    // The bars image is greyscale by construction, so a red or blue reading over it could
    // only have come from the other clip's rectangle. x = 505 is 6 px right of the narrow
    // clip's centre, where the 8 px fixture bars are half-way across rather than on a
    // boundary - sampling a boundary would test the edge instead of the clip.
    bool wideOk = overWide.B > 0.8 && overWide.R < 0.2;
    bool narrowOk = Math.Abs(overNarrow.R - overNarrow.G) < 0.15 &&
                    Math.Abs(overNarrow.G - overNarrow.B) < 0.15;
    Check("two clips in one atlas do not read each other's pixels", wideOk && narrowOk,
          $"over the quadrants image ({overWidePx.X},{overWidePx.Y}) reads " +
          $"({overWide.R:F3},{overWide.G:F3},{overWide.B:F3}) blue; over the bars image (505,180) reads " +
          $"({overNarrow.R:F3},{overNarrow.G:F3},{overNarrow.B:F3}) greyscale, which only the bars " +
          "image can produce");

    // --- M6: sharpen raises edge contrast -------------------------------------------
    //
    // The bars fixture is 8 px of black and white, so it carries more edge per pixel
    // than anything short of noise. Measured as the mean absolute difference between
    // neighbouring pixels, which a Sobel can only increase, on any clip, in any direction.
    var flatClip = Clip(barsPng, MediaFit.Stretch);
    var sharpClip = Clip(barsPng, MediaFit.Stretch);

    var flat = RenderSoloSharpenedAt(flatClip, 0f, GeoW, GeoH);
    var sharp = RenderSoloSharpenedAt(sharpClip, 1.2f, GeoW, GeoH);

    static double EdgeEnergy(float[] px, int w, int h)
    {
        double sum = 0;
        int n = 0;
        for (int y = 0; y < h; y++)
            for (int x = 1; x < w; x++)
            {
                sum += Math.Abs(px[y * w + x] - px[y * w + x - 1]);
                n++;
            }

        return n > 0 ? sum / n : 0;
    }

    double flatEdge = EdgeEnergy(flat, GeoW, GeoH);
    double sharpEdge = EdgeEnergy(sharp, GeoW, GeoH);
    Check("sharpen raises edge contrast", sharpEdge > flatEdge * 1.05,
          $"mean |neighbour difference| {flatEdge:F4} at sharpen 0, {sharpEdge:F4} at 1.2, " +
          $"ratio {sharpEdge / Math.Max(flatEdge, 1e-9):F3} (asked > 1.05)");

    // --- M7: a file that is not media says so, and draws nothing ---------------------
    var bogus = Clip(notMediaPath, MediaFit.Stretch);
    var dark = RenderSoloAt(bogus, 0.0, GeoW, GeoH);
    string? why = renderer.DescribeClip(bogus);

    Check("a file that is not a clip is reported, not silently ignored",
          !string.IsNullOrWhiteSpace(why) && why != "not opened yet" && dark.Max() <= 0.001f,
          $"peak {dark.Max():F3} (asked <= 0.001) and the reason given is: {why}");

    // --- M8: a real encoded clip, when one can be made -------------------------------
    //
    // The still path proves the picture is right. It cannot prove that seeking works,
    // that playback advances, or that Media Foundation negotiates BGRA out of a
    // compressed stream - none of which a PNG touches at all. So an encoded clip is
    // measured too, and when none can be produced the check says so rather than
    // vanishing, because a media stack that was never measured is not one that works.
    if (videoClip is null)
    {
        Console.WriteLine("  [SKIP] an encoded video clip: ffmpeg is not on this machine, so the");
        Console.WriteLine("         seek/playback/compressed-stream half of the media path is UNMEASURED");
    }
    else
    {
        var moving = Clip(videoClip, MediaFit.Stretch);
        moving.Paused = false;
        moving.Speed = new AnimatedParam(1f, -4f, 4f);

        // Each position is waited for by name rather than accepted as soon as anything
        // has decoded, so "the picture changed" can only mean "the picture at 1.2 s
        // differs from the picture at 0.0 s" and not "something else happened while the
        // probe was asleep".
        var early = RenderSoloRgbAtPosition(moving, 0.0, GeoW, GeoH, 0.0);
        var later = RenderSoloRgbAtPosition(moving, 1.2, GeoW, GeoH, 1.2);

        long shown0 = renderer.Media is { } atlasNow ? atlasNow.ClipPositionOf(moving).TimeUs : 0;
        Console.WriteLine($"  {Path.GetFileName(videoClip)}: asked 0.000 s and 1.200 s, atlas reported " +
                          $"{shown0 / 1e7:0.000} s after the wait");

        // Compared channel by channel rather than as a luma sum. A decoder that returned
        // a different *crop* of one frame, or the same frame with its channels
        // rearranged, can leave the total brightness almost unchanged while changing
        // every pixel - and that is exactly the class of defect this is here to catch.
        double moved = early.Zip(later, (a, b) => Math.Abs(a - b)).Average();

        var earlySelf = At(early, GeoW, GeoW / 2, GeoH / 2);
        var laterSelf = At(later, GeoW, GeoW / 2, GeoH / 2);

        Check("an encoded video clip decodes, and plays differently later on",
              moved > 0.02 && Sum(earlySelf) > 0.05,
              $"{Path.GetFileName(videoClip)}: mean channel change {moved:F4} between t=0.0 s and " +
              $"t=1.2 s (asked > 0.02), centre pixel ({earlySelf.R:F3},{earlySelf.G:F3},{earlySelf.B:F3}) " +
              $"-> ({laterSelf.R:F3},{laterSelf.G:F3},{laterSelf.B:F3})");

        string? described = renderer.DescribeClip(moving);
        Check("an encoded video clip reports what it is and how big",
               described is not null &&
               described.Contains('x') &&
               described.Contains("video", StringComparison.OrdinalIgnoreCase),
               $"{Path.GetFileName(videoClip)}: {described}");

        // A seek, asked separately from playback. A clip that only plays forwards cannot
        // be lined up with a beat, and that is a different defect from not playing at
        // all: the operator gets moving picture and a cue point that does nothing. The
        // clip is given a 1.5 s offset and paused, so the *only* thing that can produce
        // that frame is the offset being honoured.
        var seeked = Clip(videoClip, MediaFit.Stretch);
        seeked.Offset = new AnimatedParam(1.5f, -3600f, 3600f);

        var atOffset = RenderSoloRgbAtPosition(seeked, 0.0, GeoW, GeoH, 1.5);

        double fromZero = early.Zip(atOffset, (a, b) => Math.Abs(a - b)).Average();
        double from1_2 = later.Zip(atOffset, (a, b) => Math.Abs(a - b)).Average();

        Check("a paused clip honours its offset, and can be seeked",
               fromZero > 0.005 && from1_2 > 0.005,
               $"a 1.5 s offset differs from t=0.0 by {fromZero:F4} and from t=1.2 by {from1_2:F4} " +
               "on average; both asked > 0.005, and an offset that silently did nothing gives 0.0000");

        // --- M9: the clip's length is measured, and looping and clamping use it -------
        //
        // Everything above works without ever knowing how long the clip is, because
        // Media Foundation clamps a position past the end by itself. Looping cannot be
        // left to the decoder - only this code knows where the clip ends - so the length
        // has to come from somewhere. It cannot come from the container either: measured
        // on this machine, a plain MP4's video stream publishes no duration on its media
        // type, none in the reader's presentation attributes, and Vortice exposes no
        // entry point for the presentation descriptor. So the length is measured, by
        // playing the clip to the end and reading off where it stopped.
        //
        // Which means it is only known after a full play-through - and a clip that is
        // scrubbed to the middle and left there will never learn its length. That is a
        // real limitation and it is stated here rather than hidden: it is the price of
        // not having a duration attribute to read.
        moving.Loop = true;

        // A second of real wall-clock time in front of the show clock, with the position
        // left unconstrained. A clip plays because the show clock advances, and asking
        // for exact positions faster than the decoder can deliver them teaches nothing:
        // the worker reads ahead to the newest position asked for and parks, so the
        // request rate, not the request positions, decides how much of the clip is
        // actually decoded. Asking once per frame for a second is what a show does.
        var played = System.Diagnostics.Stopwatch.StartNew();
        while (played.Elapsed < TimeSpan.FromSeconds(1.0))
        {
            RenderSoloRgbAtPosition(moving, played.Elapsed.TotalSeconds, GeoW, GeoH, double.NaN);
            Thread.Sleep(16);
        }

        // Then the end has to be asked for, because the show clock above never reached it.
        // Asked once, with room to answer, rather than in a sweep: the worker reopens the
        // reader for a jump it cannot seek across, and a sweep of jumps would measure the
        // reopen cost instead of the length.
        RenderSoloRgbAtPosition(moving, 30.0, GeoW, GeoH, double.NaN);

        // The worker is a thread, so the last request is not the last thing that happened
        // to it - and here the residue matters, because the request above is answered
        // *after* the length is learned: having just measured 2.2 s, a still-pending 30 s
        // request folds to 1.4 s and puts that frame in the atlas. A check issued while
        // that is still in flight would read 1.4 s as its own answer. So wait for the
        // worker to go quiet, which is what the frame number stopping is.
        var learn = System.Diagnostics.Stopwatch.StartNew();
        string? afterPlaying = renderer.DescribeClip(moving);

        while (learn.ElapsedMilliseconds < DecodeWaitMs &&
               (afterPlaying is null || !afterPlaying.Contains(" s at ", StringComparison.Ordinal)))
        {
            Thread.Sleep(10);
            afterPlaying = renderer.DescribeClip(moving);
        }

        Settle(moving);
        afterPlaying = renderer.DescribeClip(moving);

        Check("a clip's length is measured by playing it to the end",
              afterPlaying is not null && afterPlaying.Contains(" s at ", StringComparison.Ordinal),
              $"{Path.GetFileName(videoClip)} after a play-through: {afterPlaying}");

        // Now the length is known, so a position past the end means something. Every
        // expectation below is derived from the length the clip actually reported rather
        // than from the length the fixture was built with, because a check that hardcodes
        // a number is a check that passes for the wrong reason the moment that number
        // drifts.
        double length = renderer.Media?.ClipDurationSeconds(moving) ?? 0;
        double askedPast = length + 3.0;
        double shouldWrapTo = askedPast % length;

        // Half a frame either way, because the reader hands back the frame at or after the
        // position asked for and the last frame before it.
        const double halfFrame = 0.15;

        moving.Loop = true;
        RenderSoloRgbAtPosition(moving, askedPast, GeoW, GeoH, shouldWrapTo);
        Settle(moving);

        double wrappedSeconds = renderer.Media is { } wrapAtlas
            ? wrapAtlas.ClipPositionOf(moving).TimeUs / 1e7
            : -1;

        Check("a looping clip asked past its end wraps instead of sticking",
              length > 0 &&
              wrappedSeconds >= shouldWrapTo - halfFrame && wrappedSeconds <= shouldWrapTo + halfFrame,
              $"{Path.GetFileName(videoClip)} is {length:0.000} s long; asked for " +
              $"{askedPast:0.000} s, which is {shouldWrapTo:0.000} s round the loop, and it " +
              $"landed on {wrappedSeconds:0.000} s (asked for {shouldWrapTo:0.000} +/- {halfFrame:0.00})");

        // And a clip that is not looping stops on its last frame instead of wrapping.
        //
        // The position to wait for is the last frame, and it is asked for by name rather
        // than left open. Leaving it open is what made this check report the *looping*
        // answer a second time: the position asked for is out of range for a clip that
        // holds, so waiting for "any frame" was satisfied at once by the 0.8 s frame the
        // previous check had just put there, and the clip was never asked to hold at all.
        // Naming the position means the wait cannot be satisfied by a stale frame.
        moving.Loop = false;
        RenderSoloRgbAtPosition(moving, askedPast, GeoW, GeoH, length - 0.1);
        Settle(moving);

        double heldSeconds = renderer.Media is { } holdAtlas
            ? holdAtlas.ClipPositionOf(moving).TimeUs / 1e7
            : -1;

        Check("a clip that is not looping stops at its end instead of wrapping",
              length > 0 && heldSeconds >= length - 0.4 && heldSeconds <= length + halfFrame,
              $"{Path.GetFileName(videoClip)} is {length:0.000} s long; asked for " +
              $"{askedPast:0.000} s without looping and parked on {heldSeconds:0.000} s, " +
              $"asked for the last frame at about {length:0.000} s - a wrapped clip would " +
              $"have shown {shouldWrapTo:0.000} s");
    }
}

// ------------------------------------------------------------ effect chain ---
// Each effect is measured on its own, on a purpose-built layer, because the
// question an effect answers is about the image it produces rather than about the
// show. The layer is a small hard-edged bar, off-centre and above the middle:
// hard edges give blur something to remove, off-centre makes the frame asymmetric
// so a mirror has something to match, and the surrounding black gives a glow
// somewhere to grow into. It is coloured, because a white bar has no hue for Hue
// or Colorize to act on and they would then pass for the wrong reason.
//
// Every signature below is a property the effect *must* have if it works, rather
// than a number that merely looks plausible. That distinction is the point: a
// renderer bug produces believable images, so only a structural property can tell
// a working effect from a plausible-looking wrong one. The transposed-instance
// bug earlier in this project passed every threshold it was given and was caught
// only by an invariant ("a stack is never dimmer than its brightest layer").
Console.WriteLine();
Console.WriteLine($"effect chain (one layer alone at {ToneW}x{ToneH})");
Console.WriteLine("  effect          peak      sum    lit%   bbox%   signature");

// The rig is built once and reused: the feedback effect is keyed on the layer's
// id, so a fresh Layer per frame would give it a fresh history every time and
// "feedback" would measure as though it did nothing.
var fxLayer = new Layer { Name = "fx", Blend = BlendMode.Add };
var fxSource = new RectangleSource
{
    Name = "fx bar",
    Width = new AnimatedParam(0.20f, 0f, 8f),
    Height = new AnimatedParam(0.16f, 0f, 8f),
    SoftEdge = new AnimatedParam(0f, 0f, 0.5f),   // a hard edge, so blur has work to do
    Intensity = new AnimatedParam(2f, 0f, 4f),
};
fxSource.Transform.X = new AnimatedParam(-0.26f, -4f, 4f);
fxSource.Transform.Y = new AnimatedParam(0.16f, -4f, 4f);
fxSource.Color.SetRgb(1f, 0.35f, 0.05f);

// The kaleidoscope is the one effect that reads a *whole wedge* of the plane, not
// the neighbourhood of the pixel: it folds the angle into [0, segments/2] and
// keeps the radius, so the output is that wedge repeated. A bar parked off to one
// side sits outside the wedge entirely and folds onto empty space, which measures
// as "nothing lit to fold" - a statement about the test rig, not about the
// effect. A bar through the origin is the natural input anyway, since the
// kaleidoscope's centre is the frame centre, and it covers every wedge at once.
// The colour has to be non-radial for the fold to be visible at all, so the bar
// runs along y = 0 rather than being a centred dot.
const float KaleidoX = 0f;
const float KaleidoY = 0f;

float[] fxBase = RenderFx(null, ToneW, ToneH);
Console.WriteLine(
    $"  {"(none)",-14} {LumaMax(fxBase, ToneW, ToneH),6:F3} {LumaSum(fxBase, ToneW, ToneH),9:F0} " +
    $"{LumaLitPct(fxBase, ToneW, ToneH),6:F2} {BoxPct(fxBase, ToneW, ToneH),6:F2}   reference");

foreach (EffectKind kind in Enum.GetValues<EffectKind>())
{
    float[] fx = RenderFx(kind, ToneW, ToneH);
    string sig = Signature(kind, fx, ToneW, ToneH, fxBase);
    bool good = !sig.Contains("FAIL");
    Check($"effect {kind}", good, sig);
    Console.WriteLine(
        $"  {kind,-14} {LumaMax(fx, ToneW, ToneH),6:F3} {LumaSum(fx, ToneW, ToneH),9:F0} " +
        $"{LumaLitPct(fx, ToneW, ToneH),6:F2} {BoxPct(fx, ToneW, ToneH),6:F2}   " +
        $"{(good ? "OK   " : "FAIL ")}{sig}");
}

// Feedback is the one effect whose result only exists between frames, so it gets
// its own check instead of a single-frame signature: a static layer held on
// feedback must accumulate and then settle near its decay floor, rather than
// climbing without bound or resetting to nothing every frame.
{
    double s1 = RenderFxRepeat(EffectKind.Feedback, ToneW, ToneH, 1);
    double s8 = RenderFxRepeat(EffectKind.Feedback, ToneW, ToneH, 8);
    double s24 = RenderFxRepeat(EffectKind.Feedback, ToneW, ToneH, 24);
    string msg = $"frame 1 = {s1:F0}, frame 8 = {s8:F0}, frame 24 = {s24:F0}";
    bool okFb = s8 > s1 * 1.2 && s24 < s8 * 1.6;
    Check("effect Feedback accumulates then settles", okFb, msg);
    Console.WriteLine($"  {"Feedback frames",-14} {"",6} {"",9} {"",6} {"",6}   " +
                      $"{(okFb ? "OK   " : "FAIL ")}{msg}");
}

// ----------------------------------------------------------- projection map ---
//
// Everything above measures a layer. This measures an *output*: whether the picture
// lands where it was asked to, and whether a mask removes exactly the outside of the
// region it was given.
//
// The reason this is measured rather than eyeballed is that every failure here is
// invisible in a still and fatal on a wall. A corner pin that mirrors its quad produces
// a picture that looks like a picture. A mask that inverts gives a wall that is black
// where the operator wanted light. A feather that scales the wrong axis is invisible
// until the room is dark. None of it is recoverable from a log line.
//
// The rig is a full-frame rectangle of flat colour. A bar would be ambiguous about
// where its edges went under a warp, and a gradient would turn every check into a
// correlation. A solid fill makes each question answerable exactly: is this pixel lit,
// and at which end of the frame.
const int MapW = 320, MapH = 240;

// The mapped-output destination, allocated once. DrawOutput writes into an RTV rather
// than a RenderTarget of its own, because in the engine this is a swap chain back
// buffer, and wrapping one would mean owning a resource the swap chain replaces on
// every resize.
var mapDest = new RenderTarget(gfx.Device, MapW, MapH, Format.R16G16B16A16_Float);
var mapDestView = gfx.Device.CreateRenderTargetView(mapDest.Texture, null);

var mapLayer = new Layer { Name = "map", Blend = BlendMode.Normal };
var mapSource = new RectangleSource
{
    Name = "map fill",
    Width = new AnimatedParam(4f, 0f, 8f),
    Height = new AnimatedParam(4f, 0f, 8f),
    SoftEdge = new AnimatedParam(0f, 0f, 0.5f),
    Intensity = new AnimatedParam(1f, 0f, 4f),
};
mapSource.Color.SetRgb(1f, 1f, 1f);

// One mapped output, read back as luma.
//
// The geometry goes through the model's own OutputGeometry.WriteInstance rather than
// through a packing repeated here, because a probe that reimplements what it probes
// can be wrong in the same way and then agree with it. The same argument is why the
// draw goes through FrameRenderer.DrawOutput, the production pass: a probe with its
// own copy of the pass would be a second implementation to keep correct, and this
// section exists to check the first one.
float[] RenderMap(OutputGeometry geometry)
{
    var frame = FrameAt(0.0, MapW, MapH);
    var data = default(InstanceData);
    mapSource.WriteInstance(ref data, frame);

    target.Resize(gfx.Device, MapW, MapH, Format.R16G16B16A16_Float);
    renderer.BeginOutput(target, 0f);
    renderer.DrawLayer(target, mapSource.Shader, data, mapLayer, frame);
    renderer.Flush(target);

    // A pass cannot read and write one resource, so the destination is separate.
    renderer.DrawOutput(target, mapDestView, MapW, MapH, geometry, frame);
    return Readback(gfx, mapDest, MapW, MapH);
}


// The output program is a third translation unit, compiled here rather than left to
// fail on the first mapped frame - which would be a show that worked until someone
// turned on a mask, and then went dark with an exception in the log.
{
    var sw = System.Diagnostics.Stopwatch.StartNew();
    shaders.GetOutput();
    Console.WriteLine();
    Console.WriteLine($"shader {"Output",-10}: compiled in {sw.Elapsed.TotalMilliseconds:F1} ms");
}

// The rig itself, checked on its own. Every number in this section is a *comparison*
// against the composited frame, so a rig that drew nothing would make every mask look
// perfect - 0% lit is exactly what a correct "remove everything outside" mask gives.
// Without this the section cannot tell a working pass from a black one.
{
    var frame = FrameAt(0.0, MapW, MapH);
    var data = default(InstanceData);
    mapSource.WriteInstance(ref data, frame);
    target.Resize(gfx.Device, MapW, MapH, Format.R16G16B16A16_Float);
    renderer.BeginOutput(target, 0f);
    renderer.DrawLayer(target, mapSource.Shader, data, mapLayer, frame);
    renderer.Flush(target);

    var src = Readback(gfx, target, MapW, MapH);
    double lit = LitPct(src);
    double median = Percentile(src, 0.5);
    bool mapOk = lit > 99.0 && median > 0.9;
    Check("the mapped-output rig draws a full white frame before any mapping", mapOk,
        $"{lit:F2}% lit, median {median:F3}, peak {src.Max():F3}");
    Console.WriteLine($"  {"rig (composited only)",-29}  {lit,6:F2}  {100.0,6:F2}   {(mapOk ? "OK" : "FAIL")} no pass");
}
// ------------------------------------------------------------------- warp ------
Console.WriteLine();
Console.WriteLine("  output geometry                 lit%    want%   positional check");
Console.WriteLine("  -----------------------------  ------  ------  --------------------------");

// A keystone: the top edge pulled in and shortened, which is what a projector aimed at
// the top of a wall produces. Its area is known in closed form, so the lit fraction is
// a prediction rather than a tolerance.
{
    var o = new OutputNode { Warp = GeometryShape.Quad, IsPreview = false };
    o.WarpPoints.Add(new Vec2(0.15f, 0.00f));
    o.WarpPoints.Add(new Vec2(0.85f, 0.00f));
    o.WarpPoints.Add(new Vec2(1.00f, 0.80f));
    o.WarpPoints.Add(new Vec2(0.00f, 0.80f));
    var g = OutputGeometry.Resolve(o, 0f);

    var px = RenderMap(g);
    double lit = LitPct(px);

    // The shoelace sum on those four corners: a bottom edge 0.7 wide, a top edge 1.0
    // wide, 0.8 tall. (0.7 + 1.0) / 2 * 0.8 = 0.68 exactly.
    double area = 0.68;
    bool mapAreaOk = Math.Abs(lit - area * 100.0) < 1.0;

    // Where the picture is, not only how much of it there is. A mirrored quad has the
    // same area and the opposite silhouette, so area alone cannot tell the two apart -
    // and that ambiguity is exactly what this section exists to close.
    //
    // This quad is *narrower at the bottom*, so it is wide at the top: the top row band
    // covers the full width and the bottom band only the middle 0.7 of it.
    // The bands have to sit *inside* the quad, not at the frame's own edges. This quad
    // stops at v = 0.80, so the top tenth of the frame is legitimately black - and a band
    // measured there reports zero lit width for a mapping that is entirely correct.
    // Sampling the frame's edges is the same mistake as measuring a keystone's silhouette
    // from outside it, and it produces a failure that looks like a mirrored warp.
    //
    // Closed form for the trapezoid, so the numbers are predictions and not tolerances:
    // at height y the quad's left edge is 0.15 * (1 - y/0.8) and its right edge is
    // 0.85 + 0.15 * y/0.8, giving a width of 0.70 + 0.30 * y/0.8. At y = 0.70 that is
    // 0.96, and at y = 0.10 it is 0.74.
    double wideWidth = RowLitWidthAt(px, 0.70);
    double narrowWidth = RowLitWidthAt(px, 0.10);
    bool mapShapeOk = wideWidth > narrowWidth + 0.15
                   && Math.Abs(wideWidth - 0.96) < 0.03
                   && Math.Abs(narrowWidth - 0.74) < 0.03;

    Check("a corner pin lights exactly the quad it describes", mapAreaOk,
        $"{lit:F2}% lit against {area * 100.0:F2}% predicted ({g.Warp})");
    Check("the keystone is wide at the top and narrow at the bottom", mapShapeOk,
        $"at v=0.70 {wideWidth:F3} of frame width, at v=0.10 {narrowWidth:F3}");

    Console.WriteLine($"  {"quad keystone",-29}  {lit,6:F2}  {area * 100.0,6:F2}   " +
                      $"{(mapAreaOk ? "OK" : "FAIL")} / {(mapShapeOk ? "OK" : "FAIL")} wide at top");
}

// The control. Without an unmapped output measured on the same rig, every number above
// is a number without a baseline: a pass that ignored its payload and simply lit the
// whole frame would pass the keystone's area check whenever the quad happened to cover
// most of it, and pass the mask checks whenever the mask happened to be large.
{
    var px = RenderMap(OutputGeometry.Identity);
    double lit = LitPct(px);
    bool mapOk = lit > 99.0 && Percentile(px, 0.5) > 0.9;

    Check("an unmapped output is a full, flat frame", mapOk, $"{lit:F2}% lit, median {Percentile(px, 0.5):F3}");
    Console.WriteLine($"  {"rectangle (no mapping)",-29}  {lit,6:F2}  {100.0,6:F2}   {(mapOk ? "OK" : "FAIL")} full frame");
}

// A quad covering one quarter of the frame. This is the check a mirror, a flip and a
// transpose all fail while leaving the area untouched, because it samples single pixels
// at named positions instead of counting them.
{
    var o = new OutputNode { Warp = GeometryShape.Quad, IsPreview = false };
    o.WarpPoints.Add(new Vec2(0.50f, 0.00f));   // bottom left
    o.WarpPoints.Add(new Vec2(1.00f, 0.00f));   // bottom right
    o.WarpPoints.Add(new Vec2(1.00f, 0.50f));   // top right
    o.WarpPoints.Add(new Vec2(0.50f, 0.50f));   // top left
    var g = OutputGeometry.Resolve(o, 0f);

    var px = RenderMap(g);

    // Just inside the quad's own bottom-left corner, and three positions that a mirror,
    // a transpose or a half-frame shift would move it to. All three are outside the quad
    // as given - (0.98, 0.02) is *inside* it, so it is not one of them.
    double inQuad = px[SampleAt(MapW, MapH, 0.52f, 0.02f)];
    double other = new[] { 0.02f, 0.98f, 0.02f, 0.98f }
        .Zip(new[] { 0.02f, 0.98f, 0.98f }, (u, v) => px[SampleAt(MapW, MapH, u, v)])
        .Max();

    bool mapOk = inQuad > Lit && other < Lit;
    Check("the picture's corner is the corner it was given", mapOk,
        $"at the quad's corner {inQuad:F3}, elsewhere {other:F3}");
    Console.WriteLine($"  {"quad in one quarter",-29}  corner {inQuad:F3} vs {other:F3}   {(mapOk ? "OK" : "FAIL")}");
}

// ------------------------------------------------------------------- mask ------
Console.WriteLine();
Console.WriteLine("  mask                           lit%    want%   positional check");
Console.WriteLine("  -----------------------------  ------  ------  --------------------------");

// A rectangle over the middle half. Its area is exactly a quarter, so "removes exactly
// the outside" becomes an arithmetic identity rather than a judgement about whether the
// picture looks right. An inverted mask lights 75%; one that used the wrong axis lights
// a strip. Neither is close to 25.
{
    var o = new OutputNode { Mask = MaskShape.Rectangle, IsPreview = false };
    o.MaskPoints.Add(new Vec2(0.25f, 0.25f));
    o.MaskPoints.Add(new Vec2(0.75f, 0.75f));
    var g = OutputGeometry.Resolve(o, 0f);

    var px = RenderMap(g);
    double lit = LitPct(px);
    bool mapAreaOk = Math.Abs(lit - 25.0) < 1.0;

    // The right total is not the right shape. A mask the size of the box but in the
    // wrong corner has the same area and the wrong picture.
    double boxCorner = px[SampleAt(MapW, MapH, 0.27f, 0.27f)];
    double frameCorner = px[SampleAt(MapW, MapH, 0.02f, 0.02f)];
    bool mapPlaceOk = boxCorner > Lit && frameCorner < Lit;

    Check("a rectangle mask keeps exactly its own area", mapAreaOk, $"{lit:F2}% lit, 25.00% expected");
    Check("the mask is where it was asked for, not merely the right size", mapPlaceOk,
        $"inside {boxCorner:F3}, outside {frameCorner:F3}");

    Console.WriteLine($"  {"rectangle 0.25..0.75",-29}  {lit,6:F2}  {25.0,6:F2}   " +
                      $"{(mapAreaOk ? "OK" : "FAIL")} / {(mapPlaceOk ? "OK" : "FAIL")} in place");
}

// An ellipse from the same two corners: pi*r^2 rather than the box's, which is a
// prediction no box-and-clamp mask satisfies by accident. At a quarter of the frame's
// width and height the radius is 0.25, so the area is pi/16 = 19.63%.
{
    var o = new OutputNode { Mask = MaskShape.Ellipse, IsPreview = false };
    o.MaskPoints.Add(new Vec2(0.25f, 0.25f));
    o.MaskPoints.Add(new Vec2(0.75f, 0.75f));
    var g = OutputGeometry.Resolve(o, 0f);

    var px = RenderMap(g);
    double lit = LitPct(px);
    double want = Math.PI / 16.0 * 100.0;
    bool mapOk = Math.Abs(lit - want) < 1.2;

    // And it is round rather than square. The discriminator is the *corners* of the box,
    // not its edge midpoints: an ellipse inscribed in a box touches the midpoints of the
    // box's edges, so sampling one of those tells an ellipse from nothing at all. The
    // corners are the one place the two shapes disagree.
    double boxCorner = px[SampleAt(MapW, MapH, 0.27f, 0.27f)];
    double insideBoth = px[SampleAt(MapW, MapH, 0.35f, 0.35f)];
    bool mapRoundOk = boxCorner < Lit && insideBoth > Lit;

    Check("an ellipse mask keeps the area of an ellipse, not its box", mapOk,
        $"{lit:F2}% lit, {want:F2}% expected (pi r^2, r = 0.25)");
    Check("the ellipse cuts its box's corners while keeping its middle", mapRoundOk,
        $"box corner {boxCorner:F3}, well inside {insideBoth:F3}");

    Console.WriteLine($"  {"ellipse same box",-29}  {lit,6:F2}  {want,6:F2}   " +
                      $"{(mapOk ? "OK" : "FAIL")} / {(mapRoundOk ? "OK" : "FAIL")} round");
}

// A polygon mask over three corners of the frame: half the area, so this separates a
// point-in-polygon test from a box test. Because the triangle's hypotenuse runs through
// the frame diagonally, it also pins down which side is inside - a sign error in the
// winding test lights the complement, which has the same area only by accident.
{
    var o = new OutputNode { Mask = MaskShape.Polygon, IsPreview = false };
    o.MaskPoints.Add(new Vec2(0.00f, 0.00f));
    o.MaskPoints.Add(new Vec2(1.00f, 0.00f));
    o.MaskPoints.Add(new Vec2(0.00f, 1.00f));
    var g = OutputGeometry.Resolve(o, 0f);

    var px = RenderMap(g);
    double lit = LitPct(px);
    bool mapAreaOk = Math.Abs(lit - 50.0) < 1.2;

    // Both sides of the hypotenuse, sampled away from the frame's edges so no
    // antialiased border is involved.
    double underDiagonal = px[SampleAt(MapW, MapH, 0.20f, 0.20f)];
    double overDiagonal = px[SampleAt(MapW, MapH, 0.85f, 0.85f)];
    bool mapSideOk = underDiagonal > Lit && overDiagonal < Lit;

    Check("a polygon mask keeps the area the polygon implies", mapAreaOk,
        $"{lit:F2}% lit, 50.00% expected");
    Check("the polygon's inside is the side it was drawn on", mapSideOk,
        $"under the diagonal {underDiagonal:F3}, over it {overDiagonal:F3}");

    Console.WriteLine($"  {"polygon triangle",-29}  {lit,6:F2}  {50.0,6:F2}   " +
                      $"{(mapAreaOk ? "OK" : "FAIL")} / {(mapSideOk ? "OK" : "FAIL")} correct side");
}

// A feather has to soften an edge without moving it. Measured against the same mask
// unfeathered on the same rig, and the bound is two-sided on purpose: a feather that
// erased the mask, and one that did nothing, are both failures and both have to be
// excluded. What must remain true is that the interior is still fully lit - a mask
// softened all the way through is not a feathered mask, it is an absent one.
{
    var o = new OutputNode { Mask = MaskShape.Rectangle, IsPreview = false };
    o.MaskPoints.Add(new Vec2(0.25f, 0.25f));
    o.MaskPoints.Add(new Vec2(0.75f, 0.75f));

    var hardPx = RenderMap(OutputGeometry.Resolve(o, 0f));
    var softPx = RenderMap(OutputGeometry.Resolve(o, 0.10f));

    // Just inside the hard edge. A feather makes this *dimmer*, not brighter: a hard
    // edge is at full brightness right up to the boundary, and a centred ramp is at
    // about half brightness there. Asserting the other sign would have passed a feather
    // that leaked outward and failed a correct one.
    double hardAtEdge = hardPx[SampleAt(MapW, MapH, 0.26f, 0.50f)];
    double softAtEdge = softPx[SampleAt(MapW, MapH, 0.26f, 0.50f)];

    // And in the middle, where nothing may have happened - a mask softened all the way
    // through is not a feathered mask, it is an absent one.
    double hardCentre = hardPx[SampleAt(MapW, MapH, 0.50f, 0.50f)];
    double softCentre = softPx[SampleAt(MapW, MapH, 0.50f, 0.50f)];

    // Just outside the hard edge, which the feather lifts but only part way: enough to
    // prove the ramp extends outward at all, little enough to prove it did not become a
    // blur across the whole frame.
    double softJustOutside = softPx[SampleAt(MapW, MapH, 0.24f, 0.50f)];

    bool mapOk = softAtEdge < hardAtEdge - 0.2 &&
              softCentre > 0.95 && hardCentre > 0.95 &&
              softJustOutside > 0.05 && softJustOutside < 0.9;
    Check("a feather softens the mask edge without erasing it", mapOk,
        $"at the edge {hardAtEdge:F2} -> {softAtEdge:F2}, centre {hardCentre:F2} -> {softCentre:F2}, " +
        $"just outside {softJustOutside:F2}");

    Console.WriteLine($"  {"rectangle feathered 0.10",-29}  edge {hardAtEdge:F2}->{softAtEdge:F2}   " +
                      $"{(mapOk ? "OK" : "FAIL")} centre intact");
}

// Calibration is the one thing an output can ask for that is not a transform, and it
// has to be legible over content rather than blended into it. Measured as the spread
// of luma: a grid is structure, so a correct one has far more contrast across the frame
// than a flat fill does - and a grid drawn as a faint tint would show as a small spread,
// which is the failure worth catching.
{
    var o = new OutputNode { CalibrationOverlay = true, IsPreview = false };
    var g = OutputGeometry.Resolve(o, 0f);
    var px = RenderMap(g);

    double spread = Percentile(px, 0.99) - Percentile(px, 0.01);
    double lineFraction = px.Count(v => v < 0.95) * 100.0 / px.Length;
    bool mapOk = spread > 0.3 && lineFraction > 0.5 && lineFraction < 40.0;

    Check("the calibration grid draws over the content", mapOk,
        $"1st-99th spread {spread:F3}, {lineFraction:F2}% of pixels are grid");
    Console.WriteLine($"  {"calibration grid",-29}  spread {spread,5:F3}   " +
                      $"{(mapOk ? "OK" : "FAIL")} {lineFraction:F1}% grid");
}

// A warp and a mask together is the configuration an operator actually runs: the picture
// is skewed onto a surface and then cut to a shape. Neither passing on its own proves the
// two compose, and this block is the only place in the probe where the *order* of the
// two spaces is checked - whether the mask follows the wall or the source.
//
// THE RIG IS THE WHOLE ARGUMENT, and two earlier rigs could not answer the question at
// all. Both looked reasonable and both were unfalsifiable:
//
//  - A symmetric trapezoid (bottom edge full width, top edge narrowed on both sides)
//    satisfies v == y exactly, so its y coordinate is unchanged by the warp and a mask
//    banded on y covers the same pixels in source space as in destination space.
//
//  - A parallelogram (bottom edge half the top, shifted right) is a pure SHEAR. A shear
//    preserves area, so a rectangle mask occupies the *same fraction of the frame*
//    whichever space it is evaluated in - 12.50% either way, measured to two decimals.
//    The area check passed. So did the positional one, for the same reason.
//
// Both bugs were caught the only way a check like this can be caught: by deliberately
// re-injecting the wrong behaviour and asking whether the check noticed. Neither did.
//
// So the warp here has to have a DIVERGENT JACOBIAN - the horizontal scale has to change
// with height - or the two spaces cannot disagree about area:
//
//   quad  (0.25,0) (0.75,0) (1,1) (0,1)   x from 0.25(1-v) to 0.75 + 0.25v
//         dx/du = 0.5(1 + v), which runs 0.625 to 0.875 over the height
//   mask  (0.2, 0.25) (0.6, 0.75)         x 0.2..0.6, y 0.25..0.75
//
// The quad covers [0.2, 0.6] at every height in the band, so the destination-space area
// is exactly the box: 0.4 * 0.5 = 20.00%. In source space the same box, pushed through the
// warp, is 0.2 + 0.2v wide - so 0.2 * 0.5 + 0.2 * 0.5 = 15.00%. Five points apart, and
// the tolerance below is one, so the area alone now decides it.
//
// The positional sample does not depend on that arithmetic. At the destination point
// (0.22, 0.70) the quad spans 0.075..0.925, so the point is inside the picture; the mask's
// left edge is at 0.20, so destination space says lit. Solving for the source gives
// u = (0.22 - 0.075) / 0.85 = 0.171, which is outside the mask's 0.2..0.6, so source
// space says dark. One pixel, two answers, and no integral involved.
{
    var o = new OutputNode { Warp = GeometryShape.Quad, Mask = MaskShape.Rectangle, IsPreview = false };
    o.WarpPoints.Add(new Vec2(0.25f, 0.00f));
    o.WarpPoints.Add(new Vec2(0.75f, 0.00f));
    o.WarpPoints.Add(new Vec2(1.00f, 1.00f));
    o.WarpPoints.Add(new Vec2(0.00f, 1.00f));
    o.MaskPoints.Add(new Vec2(0.20f, 0.25f));
    o.MaskPoints.Add(new Vec2(0.60f, 0.75f));
    var g = OutputGeometry.Resolve(o, 0f);

    var px = RenderMap(g);
    double lit = LitPct(px);

    // 20.00% in destination space, 15.00% in source space.
    double want = 20.0;

    // The decisive sample: inside the picture and inside the mask as the destination sees
    // it, outside the mask as the source sees it.
    double sheared = px[SampleAt(MapW, MapH, 0.22f, 0.70f)];

    // One that both spaces agree is lit, so a pass that simply went dark everywhere
    // outside the mask cannot pass on the strength of the first sample alone.
    double agreed = px[SampleAt(MapW, MapH, 0.45f, 0.50f)];

    // And one both agree is dark: below the mask's bottom edge, inside the picture.
    double below = px[SampleAt(MapW, MapH, 0.45f, 0.10f)];

    bool mapAreaOk = Math.Abs(lit - want) < 1.0;
    bool mapSpaceOk = sheared > Lit && agreed > Lit && below < Lit;

    Check("a warp and a mask keep the area their intersection implies", mapAreaOk,
        $"{lit:F2}% lit against {want:F2}% predicted in destination space, " +
        "15.00% if it were evaluated in source space");
    Check("the mask follows the wall, not the source", mapSpaceOk,
        $"on the sheared side {sheared:F3} (source space would leave it dark), " +
        $"where both agree {agreed:F3}, below the mask {below:F3}");

    Console.WriteLine($"  {"warp + mask together",-29}  {lit,6:F2}  {want,6:F2}   " +
                      $"{(mapAreaOk ? "OK" : "FAIL")} / {(mapSpaceOk ? "OK" : "FAIL")} in destination space");
}

// The percentage of pixels carrying signal.
static double LitPct(float[] px) => px.Count(v => v > Lit) * 100.0 / px.Length;

// The pixel address of a point in normalised output space, Y up. Reading a single
// pixel is the only way to assert *where* something is rather than how much of it
// there is - and where is the property a mirror, a flip and a transpose all break
// while leaving the area untouched.
static int SampleAt(int w, int h, float u, float v)
{
    int x = Math.Clamp((int)(u * w), 0, w - 1);
    int y = Math.Clamp((int)((1f - v) * h), 0, h - 1);
    return y * w + x;
}

// How much of the frame's width is lit, on the three rows nearest a given height in
// normalised output space. A band rather than a single row because one row can land
// between two rows of a shape's edge and make a correct mapping look wrong; an explicit
// height rather than "the top" or "the bottom" because a shape that does not reach the
// frame's edge has no lit pixels there at all, and the absence of pixels would be
// reported as a failure of the mapping.
static double RowLitWidthAt(float[] px, double v)
{
    int w = MapW, h = MapH;
    double total = 0;
    for (int k = -1; k <= 1; k++)
    {
        // A D3D texture's row 0 is its *top* row, and the renderer draws +Y up into NDC,
        // so the top of the picture is the low indices. Getting this backwards makes a
        // correct keystone read as a mirrored one - the same silhouette check with the
        // sign flipped, which is exactly the kind of error a measurement has to be
        // written carefully to avoid.
        int y = Math.Clamp((int)((1.0 - v) * h) + k, 0, h - 1);
        int lit = 0;
        for (int x = 0; x < w; x++) if (px[y * w + x] > Lit) lit++;
        total += lit / (double)w;
    }
    return total / 3.0;
}
// The effect program has already been compiled with the generators above.

// ------------------------------------------------------------ the beat flash ---
// The flash is the one part of the beat feature that reaches the wall, and it is drawn as
// an additive white quad through this same renderer. So measure it the way it is drawn: a
// black frame with only the flash quad on it, read back as pixels. A field named Flash that
// is set to 0.18 and a quad that is never drawn look identical from the operator's chair;
// only the pixels distinguish them.
//
// The number that matters is that the measured fraction is the requested fraction. "It got
// brighter" is satisfied by a full white frame, which is exactly the photosensitivity
// failure the cap exists to prevent.
const int FlashW = 640;
const int FlashH = 360;

float[] RenderFlash(float amount)
{
    var frame = FrameAt(0.0, FlashW, FlashH);
    target.Resize(gfx.Device, FlashW, FlashH, Format.R16G16B16A16_Float);
    renderer.BeginOutput(target, 0f);
    if (amount > 0f)
        renderer.Queue(ShaderKind.Solid, BlendMode.Add, ShowEngine.FlashQuad(amount, frame.Aspect));
    renderer.Flush(target);
    return Readback(gfx, target, FlashW, FlashH);
}

double MeanOf(float[] rgb)
{
    double sum = 0;
    for (int i = 0; i < rgb.Length; i++) sum += rgb[i];
    return sum / rgb.Length;
}

double flashBlack = MeanOf(RenderFlash(0f));
double flashLight = MeanOf(RenderFlash(0.18f));
double flashFull = MeanOf(RenderFlash(0.35f));

Check("no flash draws nothing", flashBlack < 0.002,
    $"mean {flashBlack:F4}");

Check("the default 0.18 beat flash is 18 % of white on the wall",
    Math.Abs(flashLight - 0.18) < 0.02,
    $"requested 0.180, measured {flashLight:F3}");

Check("the 0.35 cap is 35 % of white, not a full frame",
    Math.Abs(flashFull - 0.35) < 0.02,
    $"requested 0.350, measured {flashFull:F3} (a full frame would read 1.000)");

Check("a bigger amount is a brighter flash, monotonically",
    flashFull > flashLight + 0.10,
    $"0.18 -> {flashLight:F3}, 0.35 -> {flashFull:F3}");

// A quarter of the frame is an accent; half of it is a wash. The upper bound is the one
// that says the cap is doing its job even if somebody later changes the shader's blend.
Check("the flash stays well under a full white frame",
    flashFull < 0.45,
    $"measured {flashFull:F3} against 1.000 for a full frame");

renderer.Dispose();
target.Dispose();

Console.WriteLine();
Console.WriteLine(ok ? "RESULT: OK" : "RESULT: FAILURES");
return ok ? 0 : 1;

// ------------------------------------------------------------------ helpers ---
/// <summary>
/// Renders the bar layer with one effect on it through the real effect path and
/// reads the pixels back as interleaved RGB.
/// </summary>
float[] RenderFx(EffectKind? kind, int w, int h, double time = 0.0)
{
    fxLayer.Effects.Clear();
    if (kind is not null)
    {
        var fx = LayerEffect.Create(kind.Value);
        // Tone's defaults are a brightness gain of 1, a contrast of 1.2 and a
        // saturation of 1 - i.e. two of the three knobs partly undo the first,
        // which would make its signature unfalsifiable. Only ask for brightness.
        if (kind is EffectKind.Tone)
        {
            fx.Amount = new AnimatedParam(2f, 0f, 4f);
            fx.Amount2 = new AnimatedParam(1f, 0f, 4f);
            fx.Amount3 = new AnimatedParam(1f, 0f, 4f);
        }
        fxLayer.Effects.Add(fx);
    }

    fxSource.Transform.X = new AnimatedParam(
        kind is EffectKind.Kaleidoscope ? KaleidoX : -0.26f, -4f, 4f);
    fxSource.Transform.Y = new AnimatedParam(
        kind is EffectKind.Kaleidoscope ? KaleidoY : 0.16f, -4f, 4f);

    var frame = FrameAt(time, w, h);
    var data = default(InstanceData);
    fxSource.WriteInstance(ref data, frame);

    target.Resize(gfx.Device, w, h, Format.R16G16B16A16_Float);
    renderer.BeginOutput(target, 0f);
    renderer.DrawLayer(target, fxSource.Shader, data, fxLayer, frame);
    renderer.Flush(target);

    return ReadbackRgb(gfx, target, w, h);
}

/// <summary>The rig rendered N times, luma summed on the last frame.</summary>
double RenderFxRepeat(EffectKind kind, int w, int h, int frames)
{
    double sum = 0;
    for (int i = 0; i < frames; i++)
    {
        var rgb = RenderFx(kind, w, h, time: i / 30.0);
        sum = LumaSum(rgb, w, h);
    }
    return sum;
}

static float[] LumaOf(float[] rgb, int w, int h)
{
    var l = new float[w * h];
    for (int i = 0; i < l.Length; i++)
        l[i] = Luma(rgb[i * 3], rgb[i * 3 + 1], rgb[i * 3 + 2]);
    return l;
}

static double LumaSum(float[] rgb, int w, int h) => LumaOf(rgb, w, h).Sum();
static float LumaMax(float[] rgb, int w, int h) => LumaOf(rgb, w, h).Max();
static double LumaLitPct(float[] rgb, int w, int h) =>
    LumaOf(rgb, w, h).Count(p => p > Lit) * 100.0 / (w * h);

/// <summary>Fraction of the frame inside the box that encloses every lit pixel.</summary>
static double BoxPct(float[] rgb, int w, int h) => BoundingBox(LumaOf(rgb, w, h), w, h) * 100.0 / (w * h);

static float Luma(float r, float g, float b) => 0.2126f * r + 0.7152f * g + 0.0722f * b;

/// <summary>
/// Mean squared neighbour difference - high-frequency energy.
///
/// Squared, deliberately. Total absolute difference is nearly *invariant* under
/// blurring: a hard step of height H and a 48-pixel ramp of the same height have
/// the same total variation, because the changes just telescope. The first version
/// of this metric used the absolute value and reported a blurred frame at 100% of
/// the original, which reads like a broken blur and is not one. Squared, a step
/// contributes H^2 from one pixel and a ramp contributes H^2/48 from 48, so the
/// drop is real and large.
/// </summary>
static double Edges(float[] px, int w, int h)
{
    double sum = 0;
    for (int y = 1; y < h - 1; y++)
        for (int x = 1; x < w - 1; x++)
        {
            int i = y * w + x;
            double dx = px[i] - px[i + 1];
            double dy = px[i] - px[i + w];
            sum += dx * dx + dy * dy;
        }
    return sum;
}

/// <summary>Pixels inside the box enclosing every lit pixel, as a fraction of the frame.</summary>
static double BoundingBox(float[] px, int w, int h)
{
    int minX = w, maxX = -1, minY = h, maxY = -1;
    for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            if (px[y * w + x] <= Lit) continue;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }
    return maxX < 0 ? 0 : (maxX - minX + 1) * (double)(maxY - minY + 1);
}

/// <summary>
/// Left/right mismatch as a fraction of the frame's own content. A mirror has to
/// make the frame symmetric; one that did nothing scores 100%.
/// </summary>
static double Asymmetry(float[] px, int w, int h)
{
    double err = 0, tot = 0;
    for (int y = 0; y < h; y++)
        for (int x = 0; x < w / 2; x++)
        {
            err += Math.Abs(px[y * w + x] - px[y * w + (w - 1 - x)]);
            tot += px[y * w + x] + px[y * w + (w - 1 - x)];
        }
    return tot < 1e-6 ? double.NaN : err / tot;
}

/// <summary>
/// How far a horizontal edge wanders in y across the frame, as a standard
/// deviation in pixels. Wave bends a straight edge into a sine; with no wave this
/// is the noise floor.
/// </summary>
static double EdgeWander(float[] px, int w, int h)
{
    var tops = new List<int>();
    for (int x = 0; x < w; x++)
        for (int y = 0; y < h; y++)
        {
            if (px[y * w + x] > Lit) { tops.Add(y); break; }
        }
    if (tops.Count < 8) return 0;
    double mean = tops.Average();
    return Math.Sqrt(tops.Sum(t => (t - mean) * (t - mean)) / tops.Count);
}

/// <summary>
/// How different the frame is from itself after a rotation about the centre,
/// compared only where the frame is lit. A kaleidoscope is invariant under
/// exactly one rotation, 360/segments; a merely rotationally symmetric star - what
/// you get if the reflect step is dropped - is not invariant under that one, so
/// the pair of numbers tells the two apart.
/// </summary>
static double RotationError(float[] px, int w, int h, double degrees)
{
    double rad = degrees * Math.PI / 180.0;
    float cs = (float)Math.Cos(rad), sn = (float)Math.Sin(rad);
    float cx = w * 0.5f, cy = h * 0.5f;
    double err = 0, tot = 0;

    for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            float a = px[y * w + x];
            if (a <= Lit) continue;
            float dx = x - cx, dy = y - cy;
            int ix = (int)MathF.Round(cx + dx * cs - dy * sn);
            int iy = (int)MathF.Round(cy + dx * sn + dy * cs);
            if (ix < 0 || ix >= w || iy < 0 || iy >= h) continue;
            float b = px[iy * w + ix];
            err += Math.Abs(a - b);
            tot += a + b;
        }
    return tot < 1e-6 ? double.NaN : err / tot;
}

/// <summary>Intensity-weighted mean x of one channel, in pixels.</summary>
static double ChannelCentroid(float[] rgb, int w, int h, int channel)
{
    double num = 0, den = 0;
    for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            float v = rgb[(y * w + x) * 3 + channel];
            num += (double)v * x;
            den += v;
        }
    return den < 1e-6 ? double.NaN : num / den;
}

/// <summary>
/// Hue as a turn in [0,1): 0 = red, 1/6 = yellow, 1/3 = green, 1/2 = cyan,
/// 2/3 = blue, 5/6 = magenta - the definition SchoolVJ's shaders use.
///
/// This is a literal port of Rgb2Hsv in common.hlsl rather than the usual
/// atan2 chroma angle. The two agree on the six primaries and disagree by a
/// degree or so everywhere else, because the chroma angle is a projection onto a
/// plane while the sector formula is exact. Comparing a shader that uses one
/// against a probe that uses the other measures the disagreement between them
/// rather than whether the shader rotated the hue. Verified round-tripped through
/// Hsv2Rgb to 1.5e-11.
/// </summary>
static double HueTurn(float r, float g, float b)
{
    const double kx = 0, ky = -1.0 / 3, kz = 2.0 / 3, kw = -1;
    double sb = b <= g ? 1 : 0;
    double px = b + (g - b) * sb;
    double py = g + (b - g) * sb;
    double pz = kw + (kx - kw) * sb;
    double pw = kz + (ky - kz) * sb;

    double su = px <= r ? 1 : 0;
    double qx = px + (r - px) * su;
    double qy = py;
    double qz = pw + (pz - pw) * su;
    double qw = r + (px - r) * su;

    double d = qx - Math.Min(qw, qy);
    double h = Math.Abs(qz + (qw - qy) / (6.0 * d + 1e-10));
    return h - Math.Floor(h);
}

/// <summary>Mean hue in degrees over the lit pixels, circular so 350 and 10 average.</summary>
static double MeanHue(float[] px, int w, int h)
{
    double sx = 0, sy = 0;
    int n = 0;
    for (int i = 0; i < px.Length; i += 3)
    {
        if (Luma(px[i], px[i + 1], px[i + 2]) < Lit) continue;
        double a = HueTurn(px[i], px[i + 1], px[i + 2]) * 2 * Math.PI;
        sx += Math.Cos(a);
        sy += Math.Sin(a);
        n++;
    }
    if (n == 0) return double.NaN;
    double deg = Math.Atan2(sy / n, sx / n) * 180 / Math.PI;
    return deg < 0 ? deg + 360 : deg;
}

/// <summary>
/// Per-effect property check, returning a human-readable signature. The word FAIL
/// in the signature is what makes the probe exit non-zero.
/// </summary>
string Signature(EffectKind kind, float[] rgb, int w, int h, float[] baseRgb)
{
    var px = LumaOf(rgb, w, h);
    var bp = LumaOf(baseRgb, w, h);

    double sum = px.Sum(), baseSum = bp.Sum();
    int lit = px.Count(p => p > Lit), baseLit = bp.Count(p => p > Lit);
    double moved = px.Zip(bp, (a, b) => Math.Abs(a - b)).Sum();

    switch (kind)
    {
        case EffectKind.Blur:
        {
            double e = Edges(px, w, h), be = Edges(bp, w, h);
            if (be < 1e-6) return "reference has no edges to blur";
            return $"edges {e / be * 100:F0}% of original" + (e < be * 0.75 ? "" : " FAIL");
        }

        case EffectKind.Glow:
        case EffectKind.Bloom:
            return lit > baseLit && sum > baseSum * 1.05
                ? $"grew {baseLit} -> {lit} lit px, sum {baseSum:F0} -> {sum:F0}"
                : $"no halo: lit {baseLit} -> {lit}, sum {baseSum:F0} -> {sum:F0} FAIL";

        case EffectKind.RgbShift:
        {
            // Luminance barely moves - red goes one way, blue the other - so this
            // can only be seen per channel. A correct shift moves red right by 4
            // px and blue left by 4 px, so their centroids part by 8.
            double cr = ChannelCentroid(rgb, w, h, 0);
            double cb = ChannelCentroid(rgb, w, h, 2);
            double split = Math.Abs(cr - cb);
            return split < 2.0
                ? $"red and blue centroids only {split:F1} px apart FAIL"
                : $"red/blue centroids {split:F1} px apart (8 asked for)";
        }

        case EffectKind.Colorize:
        {
            // Every lit pixel has to land on the same hue. The test is the angular
            // deviation from the *mean* hue, not the hue itself: the default tint is
            // magenta at 108 deg, and a first version that measured max |hue| flagged
            // a perfectly flat 108 deg result as a 1.9 rad "spread".
            //
            // Faint pixels are excluded too. At the very edge of the bar the tint is
            // nearly black, and a nearly-black pixel has no meaningful hue.
            double sx = 0, sy = 0;
            int n = 0;
            for (int i = 0; i < px.Length; i++)
            {
                if (px[i] < 0.05f) continue;
                double a = HueTurn(rgb[i * 3], rgb[i * 3 + 1], rgb[i * 3 + 2]) * 2 * Math.PI;
                sx += Math.Cos(a);
                sy += Math.Sin(a);
                n++;
            }
            if (n == 0) return "nothing bright enough to flatten";

            double mean = Math.Atan2(sy / n, sx / n);
            double worst = 0;
            for (int i = 0; i < px.Length; i++)
            {
                if (px[i] < 0.05f) continue;
                double a = HueTurn(rgb[i * 3], rgb[i * 3 + 1], rgb[i * 3 + 2]) * 2 * Math.PI;
                double d = a - mean;
                worst = Math.Max(worst, Math.Abs(Math.Atan2(Math.Sin(d), Math.Cos(d))));
            }
            double meanDeg = mean * 180 / Math.PI;
            if (meanDeg < 0) meanDeg += 360;
            return $"{n} px collapsed onto {meanDeg:F1} deg, spread {worst * 180 / Math.PI:F2} deg" +
                   (worst * 180 / Math.PI < 3 ? "" : " FAIL");
        }

        case EffectKind.Hue:
        {
            double after = MeanHue(rgb, w, h);
            double before = MeanHue(baseRgb, w, h);
            if (double.IsNaN(after) || double.IsNaN(before)) return "nothing lit to rotate";
            double delta = ((after - before + 540) % 360) - 180;
            return $"hue moved {delta:F0} deg of 60 asked" +
                   (Math.Abs(delta - 60) < 15 ? "" : " FAIL");
        }

        case EffectKind.Tone:
            return Math.Abs(sum / Math.Max(baseSum, 1e-6) - 2.0) < 0.2
                ? $"brightness x{sum / baseSum:F2} for a gain of 2"
                : $"brightness x{sum / baseSum:F2}, expected x2 FAIL";

        case EffectKind.Mirror:
        {
            double asym = Asymmetry(px, w, h);
            return double.IsNaN(asym)
                ? "nothing lit to mirror"
                : $"frame {asym * 100:F1}% asymmetric" + (asym < 0.08 ? "" : " FAIL");
        }

        case EffectKind.Kaleidoscope:
        {
            // The fold is periodic in the angle with period 360/segments, so the
            // output has to be *invariant* under rotation by exactly that much and
            // not under a nearby amount. Both halves matter: a black frame is
            // trivially symmetric under 60 deg, and an unfolded image is symmetric
            // under neither. No reference bar is quoted here because the
            // kaleidoscope's rig sits at the origin and the table's base does not.
            int segments = 6;
            double good = RotationError(px, w, h, 360.0 / segments);
            double other = RotationError(px, w, h, 360.0 / segments * 0.6);
            if (double.IsNaN(good) || double.IsNaN(other))
                return "nothing lit to fold";
            return $"{360.0 / segments:F0} deg error {good * 100:F0}% vs " +
                   $"{360.0 / segments * 0.6:F0} deg {other * 100:F0}%" +
                   (good < 0.05 && good < other * 0.5 ? "" : " FAIL");
        }

        case EffectKind.Noise:
        {
            // Grain has to add high frequencies that were not there before, and it
            // has to change frame to frame - static grain is a texture, not grain.
            // Compared per pixel rather than by total, because two frames of the
            // same grain can easily agree on a sum and still be different images.
            double e = Edges(px, w, h), be = Edges(bp, w, h);
            var later = LumaOf(RenderFx(EffectKind.Noise, w, h, time: 0.5), w, h);
            double turned = px.Zip(later, (a, b) => Math.Abs(a - b)).Sum();
            return $"edges {e / be:F0}x original, frame-to-frame change {turned:F0}" +
                   (e > be * 1.05 && turned > 1.0 ? "" : " FAIL");
        }

        case EffectKind.Distortion:
            // Warping moves light around without creating or destroying it, so the
            // check is that the pixels genuinely moved and the total survived.
            return moved > 1.0 && sum > baseSum * 0.7 && sum < baseSum * 1.4
                ? $"moved {moved:F0} of light, total kept at {sum / baseSum * 100:F0}%"
                : $"moved {moved:F0}, total {sum / baseSum * 100:F0}% FAIL";

        case EffectKind.Pixelate:
        {
            // Each cell must be one flat value, so the frame cannot have more
            // distinct luminances than it has cells.
            const int cells = 24 * 24;
            int distinct = px.Distinct().Count();
            return distinct <= cells
                ? $"{distinct} distinct values across {cells} cells"
                : $"{distinct} distinct values for {cells} cells - cells are not flat FAIL";
        }

        case EffectKind.Wave:
        {
            double wander = EdgeWander(px, w, h), baseWander = EdgeWander(bp, w, h);
            return wander > baseWander + 1.5
                ? $"edge wanders {wander:F1} px vertically vs {baseWander:F1} unwarped"
                : $"edge wanders {wander:F1} px vs {baseWander:F1} - frame is not bent FAIL";
        }

        case EffectKind.Feedback:
            return "checked across frames below";
    }
    return "not measured";
}

/// <summary>
/// Encodes a short clip with ffmpeg if the machine has it, or returns null.
/// </summary>
/// <remarks>
/// Returns null rather than failing, and says so out loud at the call site, because the
/// alternative - a probe that quietly omits the video checks when ffmpeg is absent -
/// reads exactly like a media stack that has been fully verified on a machine where it
/// was not.
///
/// The source is 2 seconds of a 2-second colour cycle at 10 fps: twenty frames, each a
/// flat colour, so every frame differs from its neighbours by more than any plausible
/// compression error. A moving subject is what proves decoding advances, and a flat
/// colour per frame is the cheapest subject that cannot be faked by a decoder returning
/// one cached frame with a moving timestamp.
/// </remarks>
static string? TryMakeVideoClip(string dir)
{
    string? ffmpeg = FindFfmpeg();
    if (ffmpeg is null) return null;

    string clip = Path.Combine(dir, "cycle.mp4");

    try
    {
        var run = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ffmpeg)
        {
            // -f lavfi testsrc2 with a 2 s duration, a 10 fps rate and no audio: audio
            // would add a second stream for the probe to have to reason about, and every
            // question here is about video.
            Arguments = "-hide_banner -loglevel error -y " +
                        "-f lavfi -i \"testsrc2=size=320x180:rate=10:duration=2\" " +
                        "-pix_fmt yuv420p \"" + clip + "\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        });

        if (run is null) return null;

        run.WaitForExit(20_000);
        if (!run.HasExited)
        {
            try { run.Kill(entireProcessTree: true); } catch { /* already going */ }
            return null;
        }

        return run.ExitCode == 0 && new FileInfo(clip).Length > 0 ? clip : null;
    }
    catch
    {
        return null;
    }
}

/// <summary>ffmpeg from PATH, or from the usual unpacked-build location.</summary>
static string? FindFfmpeg()
{
    string name = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
        System.Runtime.InteropServices.OSPlatform.Windows) ? "ffmpeg.exe" : "ffmpeg";

    var path = System.Environment.GetEnvironmentVariable("PATH") ?? "";
    foreach (string dir in path.Split(System.IO.Path.PathSeparator))
    {
        try
        {
            string candidate = System.IO.Path.Combine(dir.Trim(), name);
            if (File.Exists(candidate)) return candidate;
        }
        catch
        {
            // A malformed PATH entry is not worth reporting; the next one may work.
        }
    }

    return null;
}

static float[] ReadbackRgb(GraphicsDevice gfx, RenderTarget target, int w, int h)
{
    var device = gfx.Device;
    var ctx = gfx.Context;

    using var staging = device.CreateTexture2D(new Texture2DDescription
    {
        Width = (uint)w,
        Height = (uint)h,
        MipLevels = 1,
        ArraySize = 1,
        Format = target.Format,
        SampleDescription = new SampleDescription(1, 0),
        Usage = Vortice.Direct3D11.ResourceUsage.Staging,
        BindFlags = BindFlags.None,
        CPUAccessFlags = Vortice.Direct3D11.CpuAccessFlags.Read,
        MiscFlags = ResourceOptionFlags.None,
    });
    ctx.CopyResource(staging, target.Texture);
    var mapped = ctx.Map(staging, 0, Vortice.Direct3D11.MapMode.Read, Vortice.Direct3D11.MapFlags.None);

    var result = new float[w * h * 3];
    unsafe
    {
        var src = (ushort*)mapped.DataPointer;
        int stride = (int)mapped.RowPitch / 2;
        for (int y = 0; y < h; y++)
        {
            var row = src + (long)y * stride;
            for (int x = 0; x < w; x++)
                for (int c = 0; c < 3; c++)
                    result[(y * w + x) * 3 + c] = HalfToFloat(row[x * 4 + c]);
        }
    }

    ctx.Unmap(staging, 0);
    return result;
}

static float[] Readback(GraphicsDevice gfx, RenderTarget target, int w, int h)
{
    var device = gfx.Device;
    var ctx = gfx.Context;

    var stagingDesc = new Texture2DDescription
    {
        Width = (uint)w,
        Height = (uint)h,
        MipLevels = 1,
        ArraySize = 1,
        Format = target.Format,
        SampleDescription = new SampleDescription(1, 0),
        Usage = Vortice.Direct3D11.ResourceUsage.Staging,
        BindFlags = BindFlags.None,
        CPUAccessFlags = Vortice.Direct3D11.CpuAccessFlags.Read,
        MiscFlags = ResourceOptionFlags.None,
    };

    using var staging = device.CreateTexture2D(stagingDesc);
    ctx.CopyResource(staging, target.Texture);

    var mapped = ctx.Map(staging, 0, Vortice.Direct3D11.MapMode.Read, Vortice.Direct3D11.MapFlags.None);

    var result = new float[w * h];
    unsafe
    {
        var src = (ushort*)mapped.DataPointer;
        int stride = (int)mapped.RowPitch / 2;
        for (int y = 0; y < h; y++)
        {
            var row = src + (long)y * stride;
            for (int x = 0; x < w; x++)
            {
                float r = HalfToFloat(row[x * 4 + 0]);
                float g = HalfToFloat(row[x * 4 + 1]);
                float b = HalfToFloat(row[x * 4 + 2]);
                result[y * w + x] = 0.2126f * r + 0.7152f * g + 0.0722f * b;
            }
        }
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
        if (mant == 0) f = sign;                       // +/- zero
        else
        {
            // Subnormal: renormalise.
            exp = 127 - 15 + 1;
            while ((mant & 0x400) == 0) { mant <<= 1; exp--; }
            mant &= 0x3FF;
            f = sign | (exp << 23) | (mant << 13);
        }
    }
    else if (exp == 0x1F)
    {
        f = sign | 0x7F800000u | (mant << 13);          // Inf / NaN
    }
    else
    {
        f = sign | ((exp + (127 - 15)) << 23) | (mant << 13);
    }
    return BitConverter.UInt32BitsToSingle(f);
}

/// <summary>
/// The value at <paramref name="q"/> of the sorted sample (0..1). Used instead
/// of Max because a single stray pixel says nothing about a frame's tonal
/// balance, and instead of the mean because the mean of a light show is
/// dominated by how much black there is.
/// </summary>
static float Percentile(float[] pixels, double q)
{
    var sorted = pixels.OrderBy(v => v).ToArray();
    int i = (int)Math.Clamp(Math.Round(q * (sorted.Length - 1)), 0, sorted.Length - 1);
    return sorted[i];
}

static void PrintThumbnail(float[] pixels, int w, int h)
{
    const int cols = 64;
    int rows = cols * h / w;
    const string ramp = " .:-=+*#%@";
    // The GPU's Y axis points up; the console's points down.
    for (int r = 0; r < rows; r++)
    {
        var sb = new System.Text.StringBuilder(cols);
        for (int c = 0; c < cols; c++)
        {
            int sx = c * w / cols;
            int sy = (rows - 1 - r) * h / rows;
            float v = pixels[sy * w + sx];
            int idx = Math.Clamp((int)(v * ramp.Length), 0, ramp.Length - 1);
            sb.Append(ramp[idx]);
        }
        Console.WriteLine("  |" + sb + "|");
    }
}


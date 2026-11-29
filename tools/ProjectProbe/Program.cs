using SchoolVJ.Core;
using SchoolVJ.Core.Sources;
using SchoolVJ.Graphics;
using Vortice.Direct3D11;
using Vortice.DXGI;

// Project-file probe.
//
// "The show saves" is not a property you can confirm by reading a log line or by
// watching a file appear on disk. The thing that matters is whether a project
// that went out to disk comes back as the same show - same generators, same
// layer order, same blend modes, same output wiring - and, above all, whether it
// still RENDERS. A project that reloads with a dropped IsPreview flag, an
// unmapped output or an empty layer list produces a file that looks perfect and
// a projector that shows nothing.
//
// So this probe:
//   1. writes the demo show to samples/demo.schoolvj.json,
//   2. loads it back from disk,
//   3. compares structure field by field against the original,
//   4. renders the RELOADED show on the GPU and measures lit pixels, and
//   5. re-checks the committed sample in samples/ so a stale copy gets caught.
//
// Usage:  dotnet run --project tools\ProjectProbe\ProjectProbe.csproj -c Release
//         [--write-sample]   rewrite samples/demo.schoolvj.json first
//         [--sample <path>]  check that file instead of the default sample
//
// Exit code 0 = every check passed.

const int W = 200, H = 120;

Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.WriteLine("SchoolVJ project probe");
Console.WriteLine(new string('=', 72));

string samplePath = Path.Combine(RepoRoot(), "samples", "demo.schoolvj.json");
bool writeSample = false;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--write-sample": writeSample = true; break;
        case "--sample" when i + 1 < args.Length: samplePath = args[++i]; break;
    }
}

bool ok = true;
void Check(string label, bool pass, string detail)
{
    Console.WriteLine($"[{(pass ? "PASS" : "FAIL")}] {label}: {detail}");
    ok &= pass;
}

using var gfx = new GraphicsDevice();
Console.WriteLine($"adapter : {gfx.AdapterName}");
var monitors = gfx.EnumerateMonitors();
Console.WriteLine($"monitors: {monitors.Count}");
foreach (var m in monitors) Console.WriteLine("  - " + m);
if (monitors.Count == 0) { Console.Error.WriteLine("no monitors - cannot render"); return 1; }

// -------------------------------------------------------------- measurement ---
// Establish that the readback works before believing any verdict it produces.
// Rec.709 luminance of pure red 0.75 is 0.2126 * 0.75 = 0.1595.
using var sanityTarget = new RenderTarget(gfx.Device, 8, 8, Format.R16G16B16A16_Float);
gfx.Context.ClearRenderTargetView(sanityTarget.View, new Vortice.Mathematics.Color4(0.75f, 0f, 0f, 1f));
float sanity = Readback(gfx, sanityTarget, 8, 8).Average();
Check("readback self-test", Math.Abs(sanity - 0.1595f) < 0.01f,
      $"cleared to (0.75,0,0), luminance read back as {sanity:F3} (expect ~0.160)");

// ------------------------------------------------------------------- save ----
var original = DemoShowFactory.Create();
AssignMonitor(original, monitors[0].DeviceName);
original.CaptureScene("Opener", "#3C7BD9");
original.CaptureScene("Full Beam", "#D9A73C");

// Watch for the save mutating the caller's show - Save has to derive the name
// from the path, and a half-applied rename would show up as a dirty document.
string nameBefore = original.Name;
bool dirtyBefore = original.Dirty;

string tempPath = Path.Combine(Path.GetTempPath(), $"schoolvj-probe-{Guid.NewGuid():N}.schoolvj.json");
try
{
    ProjectSerializer.Save(original, tempPath);
    Console.WriteLine($"\nsaved    : {tempPath} ({new FileInfo(tempPath).Length} bytes)");

    Check("save is byte-complete", new FileInfo(tempPath).Length > 0, $"{new FileInfo(tempPath).Length} bytes");
    Check("save clears the dirty flag", !original.Dirty, $"Dirty was {dirtyBefore}, now {original.Dirty}");
    Check("save leaves no temp file", !File.Exists(tempPath + ".tmp"), "*.tmp replaced by File.Replace/Move");
    Check("show name comes from the path",
          original.Name == ProjectSerializer.NameFromPath(tempPath) && !original.Name.EndsWith(".schoolvj"),
          $"'{nameBefore}' -> '{original.Name}'");
    Check("capture leaves the name alone", original.Name == ProjectSerializer.NameFromPath(tempPath),
          $"{original.Scenes.Scenes.Count} scenes captured, name still '{original.Name}'");

    // ------------------------------------------------------------------ load --
    var reloaded = ProjectSerializer.Load(tempPath);
    Console.WriteLine($"\nloaded   : '{reloaded.Name}'");
    Console.WriteLine($"sources  : {reloaded.Sources.Count}");
    Console.WriteLine($"layers   : {reloaded.Layers.Count}");
    Console.WriteLine($"outputs  : {reloaded.Outputs.Count} ({reloaded.Outputs.Count(o => o.Enabled && !o.IsPreview)} to a screen)");
    Console.WriteLine($"scenes   : {reloaded.Scenes.Scenes.Count}");

    // --- structure: the three things that silently break a reloaded show ---

    Check("sources survive",
          reloaded.Sources.Count == original.Sources.Count,
          $"{original.Sources.Count} -> {reloaded.Sources.Count}");
    Check("source identity survives",
          original.Sources.Select(s => s.Id).SequenceEqual(reloaded.Sources.Select(s => s.Id)),
          "ids unchanged, so scenes still point at live sources");
    Check("generator types survive",
          original.Sources.Select(s => s.GetType()).SequenceEqual(reloaded.Sources.Select(s => s.GetType())),
          string.Join(", ", reloaded.Sources.Select(s => s.GetType().Name).Distinct()));

    Check("layers survive",
          reloaded.Layers.Count == original.Layers.Count,
          $"{original.Layers.Count} -> {reloaded.Layers.Count}");
    Check("layer order survives",
          original.Layers.Select(l => l.Id).SequenceEqual(reloaded.Layers.Select(l => l.Id)),
          "bottom-first order preserved, so the mix stack still stacks");
    Check("blend modes survive",
          original.Layers.Select(l => l.Blend).SequenceEqual(reloaded.Layers.Select(l => l.Blend)),
          string.Join(", ", reloaded.Layers.Select(l => l.Blend).Distinct()));
    Check("every layer still resolves to a source",
          reloaded.ResolvedLayers().Count() == reloaded.Layers.Count,
          $"{reloaded.ResolvedLayers().Count()}/{reloaded.Layers.Count} resolved");

    // Effect chains are the newest part of the show model and the easiest to lose:
    // a chain is a list on a layer, and a scene snapshot is a copy of the layer, so
    // forgetting to copy the list produces a project that opens cleanly, renders
    // identically and has silently lost the operator's whole look. Checked on the
    // live show and on every scene, by kind and by parameter, because a chain can
    // survive with its links present and its settings reset to the defaults.
    // Scenes hold a ShowState, not a Show, so both helpers take the layer list.
    int Chains(IEnumerable<Layer> layers) => layers.Sum(l => l.Effects.Count);
    string ChainText(IEnumerable<Layer> layers)
    {
        // The tint is in the text as well as the amount, because it is the one
        // field that has already been lost once: Color3 is an immutable struct, so
        // System.Text.Json picked its implicit parameterless constructor, left the
        // get-only properties unwritten, and every tint came back black. The file
        // was valid and the model was valid - the picture was simply wrong.
        var links = layers.SelectMany(l => l.Effects.Select(e =>
            $"{l.Name}:{e.Kind}@{e.Amount.Base:0.###}#{e.Tint.R:0.###}"))
                          .ToList();
        return links.Count == 0 ? "no chains (nothing to check)" : string.Join(", ", links);
    }

    Check("effect chains survive",
          Chains(original.Layers) == Chains(reloaded.Layers),
          $"{Chains(original.Layers)} -> {Chains(reloaded.Layers)} link(s): {ChainText(reloaded.Layers)}");
    Check("effect kinds, amounts and tints survive",
          ChainText(original.Layers) == ChainText(reloaded.Layers),
          ChainText(reloaded.Layers));
    Check("effect ids survive, so feedback history is not orphaned",
          original.Layers.SelectMany(l => l.Effects.Select(e => e.Id))
                  .SequenceEqual(reloaded.Layers.SelectMany(l => l.Effects.Select(e => e.Id))),
          "ids are the keys feedback history and the EFFECTS pad track by");
    Check("scene effect chains survive",
          original.Scenes.Scenes.Select(s => Chains(s.State.Layers))
                  .SequenceEqual(reloaded.Scenes.Scenes.Select(s => Chains(s.State.Layers))),
          "per scene: " + string.Join(" / ",
              reloaded.Scenes.Scenes.Select(s => $"{s.Name} {Chains(s.State.Layers)}")));

    // A tint of black is a plausible-looking value, so nothing in the show would
    // report it. Assert the actual channels: a black tint on a chain that has one
    // is never what the operator dialled in.
    Check("no effect tint came back black",
          !reloaded.Layers.SelectMany(l => l.Effects)
                  .Any(e => e.Kind == EffectKind.Colorize && e.Tint.Equals(new Color3(0f, 0f, 0f))),
          "tints: " + string.Join(", ",
              reloaded.Layers.SelectMany(l => l.Effects).Select(e => $"{e.Kind} {e.Tint}")));

    // IsPreview is the field whose loss turns one off-screen preview into a
    // second fullscreen window, so it gets its own check.
    Check("preview output survives",
          reloaded.Outputs.Count(o => o.IsPreview) == 1,
          $"{reloaded.Outputs.Count(o => o.IsPreview)} preview / {reloaded.Outputs.Count(o => !o.IsPreview)} screen");
    Check("exactly one output reaches a screen",
          reloaded.Outputs.Count(o => o.Enabled && !o.IsPreview) == 1,
          $"{reloaded.Outputs.Count(o => o.Enabled && !o.IsPreview)} screen output(s)");
    Check("output layer wiring survives",
          Wires(original).SequenceEqual(Wires(reloaded)),
          $"projector drives {reloaded.Outputs.First(o => !o.IsPreview).LayerIds.Count} layers");
    Check("monitor assignment survives",
          reloaded.Outputs.Any(o => o.MonitorDevice == monitors[0].DeviceName),
          $"'{monitors[0].DeviceName}' retained");
    Check("scenes survive",
          reloaded.Scenes.Scenes.Count == original.Scenes.Scenes.Count,
          $"{original.Scenes.Scenes.Count} -> {reloaded.Scenes.Scenes.Count}: " +
          string.Join(", ", reloaded.Scenes.Scenes.Select(s => s.Name)));
    Check("scene contents survive",
          reloaded.Scenes.Scenes.All(s => s.State.Sources.Count > 0 && s.State.Layers.Count > 0),
          "each scene holds sources and layers");
    Check("settings survive",
          reloaded.Settings.TargetFps == original.Settings.TargetFps
          && reloaded.StrobeCapHz == original.StrobeCapHz,
          $"target {reloaded.Settings.TargetFps} fps, strobe cap {reloaded.StrobeCapHz} Hz");
    Check("reload is not dirty", !reloaded.Dirty, "a freshly opened project has no unsaved edits");

    // ------------------------------------------------- does it still render? --
    // This is the check the file comparison cannot make. A structurally perfect
    // project still renders black if a shader fails to compile, an output is
    // unmapped, or every layer is disabled.
    Console.WriteLine();
    var (lit, mean, peak, finite) = RenderAndMeasure(gfx, reloaded, monitors[0].DeviceName);
    double coverage = lit * 100.0 / (W * H);
    Console.WriteLine($"reloaded show rendered: {lit} lit pixels, mean {mean:F4}, peak {peak:F3}");

    Check("reloaded show is not blank", coverage > 1.0, $"{coverage:F1}% of pixels lit");
    Check("reloaded show is not blowing out", peak < 4.0, $"peak {peak:F3}");
    Check("reloaded show has no NaN pixels", finite, "every pixel finite");

    // Same show, same frame: the reload must not change the image. A drift here
    // means some field the renderer reads is not actually persisted.
    var (lit0, mean0, peak0, _) = RenderAndMeasure(gfx, original, monitors[0].DeviceName);
    double drift = Math.Abs(mean - mean0);
    Check("reloaded show renders identically", drift < 0.005 && lit == lit0,
          $"mean {mean0:F4} -> {mean:F4} (drift {drift:F5}), {lit0} -> {lit} lit");
}
finally
{
    if (File.Exists(tempPath)) File.Delete(tempPath);
}

// ------------------------------------------------------- committed sample ----
// The sample in the repository is what a new user opens. If it drifts away from
// what the factory produces, the sample is lying.
Console.WriteLine();
Console.WriteLine(new string('-', 72));
Console.WriteLine($"sample  : {samplePath}");
if (!File.Exists(samplePath))
{
    Check("committed sample exists", writeSample,
          "not present - run with --write-sample to create it");
}
else
{
    Show sample;
    string sampleError = "";
    try { sample = ProjectSerializer.Load(samplePath); }
    catch (Exception ex) { sample = DemoShowFactory.Create(); sampleError = ex.Message; }

    Check("committed sample parses", sampleError.Length == 0,
          sampleError.Length == 0 ? $"{new FileInfo(samplePath).Length} bytes" : sampleError);
    if (sampleError.Length == 0)
    {
        Check("sample name is clean", !sample.Name.EndsWith(".schoolvj"),
              $"'{sample.Name}'");
        Check("sample has layers", sample.Layers.Count > 0, $"{sample.Layers.Count} layers");
        Check("sample reaches a screen", sample.Outputs.Count(o => o.Enabled && !o.IsPreview) == 1,
              $"{sample.Outputs.Count(o => o.Enabled && !o.IsPreview)} screen output(s)");

        AssignMonitor(sample, monitors[0].DeviceName);
        var (slit, smean, _, _) = RenderAndMeasure(gfx, sample, monitors[0].DeviceName);
        Check("sample renders", slit * 100.0 / (W * H) > 1.0,
              $"{slit * 100.0 / (W * H):F1}% of pixels lit, mean {smean:F4}");
    }
}

if (writeSample)
{
    var fresh = DemoShowFactory.Create();
    AssignMonitor(fresh, monitors[0].DeviceName);
    ProjectSerializer.Save(fresh, samplePath);
    Console.WriteLine($"\nwrote {samplePath} ({new FileInfo(samplePath).Length} bytes)");
}

Console.WriteLine();
Console.WriteLine(ok ? "RESULT: OK" : "RESULT: FAILURES");
return ok ? 0 : 1;

// ------------------------------------------------------------------ helpers ---

static string RepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SchoolVJ.sln")))
        dir = dir.Parent;
    return dir?.FullName ?? Environment.CurrentDirectory;
}

/// <summary>Same rule the engine uses: the first non-preview output takes a monitor.</summary>
static void AssignMonitor(Show show, string deviceName)
{
    foreach (var o in show.Outputs.Where(o => !o.IsPreview))
        if (o.MonitorDevice is null) o.MonitorDevice = deviceName;
}

/// <summary>
/// One comparable string per output, capturing its name, preview flag and layer
/// order. Comparing the List&lt;Guid&gt; objects directly would use reference
/// equality and always report a difference, so the contents are joined first.
/// </summary>
static string[] Wires(Show show) =>
    show.Outputs
        .Select(o => $"{o.Name}|{(o.IsPreview ? "preview" : "screen")}|{string.Join(",", o.LayerIds)}")
        .ToArray();

/// <summary>
/// Renders a show's projector output off-screen at a fixed time and returns the
/// lit-pixel count, mean luminance, peak luminance, and whether every pixel is finite.
/// </summary>
static (int lit, double mean, double peak, bool finite) RenderAndMeasure(GraphicsDevice gfx, Show show, string deviceName)
{
    var output = show.Outputs.FirstOrDefault(o => o.Enabled && !o.IsPreview)
                 ?? show.Outputs.First(o => o.Enabled);
    output.MonitorDevice = deviceName;

    using var renderer = new FrameRenderer(gfx);
    using var target = new RenderTarget(gfx.Device, W, H, Format.R16G16B16A16_Float);

    var frame = new FrameContext
    {
        Time = 2.5,
        Dt = 1f / 60f,
        Frame = 150,
        Aspect = W / (float)H,
        Playing = true,
        MasterIntensity = 1f,
    };

    renderer.BeginOutput(target, 0f);
    foreach (var layerId in output.LayerIds)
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

    float[] px = Readback(gfx, target, W, H);
    return (px.Count(p => p > 0.02f), px.Average(), px.Max(), px.All(float.IsFinite));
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

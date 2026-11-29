using System.Text.Json;
using System.Text.Json.Serialization;
using SchoolVJ.Core.Sources;

namespace SchoolVJ.Core;

/// <summary>Shared JSON settings for SchoolVJ project files (*.project / *.schoolvj.json).</summary>
public static class SchoolVJJson
{
    public static readonly JsonSerializerOptions Options = Create();

    public static JsonSerializerOptions Create()
    {
        var o = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        };
        return o;
    }
}

public static class ProjectSerializer
{
    public const string FileExtension = ".schoolvj.json";

    /// <summary>
    /// The show name implied by a project path: the file name with
    /// <see cref="FileExtension"/> removed.
    /// </summary>
    public static string NameFromPath(string path)
    {
        string name = System.IO.Path.GetFileName(path);
        if (name.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase))
            name = name[..^FileExtension.Length];
        return name;
    }

    public static void Save(Show show, string path)
    {
        // Strip the compound extension properly. GetFileNameWithoutExtension alone
        // turns "Demo.schoolvj.json" into "Demo.schoolvj", which then reappears in
        // the window title and in the next save's default filename.
        show.Name = NameFromPath(path);
        string json = JsonSerializer.Serialize(show, SchoolVJJson.Options);
        string? dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        // Write to a temp file first so a crash cannot destroy an existing project.
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        if (File.Exists(path)) File.Replace(tmp, path, null, true);
        else File.Move(tmp, path);
        show.FilePath = path;
        show.Dirty = false;
    }

    public static Show Load(string path)
    {
        string json = File.ReadAllText(path);
        var show = JsonSerializer.Deserialize<Show>(json, SchoolVJJson.Options)
                   ?? throw new InvalidDataException("Project file could not be parsed.");
        show.FilePath = path;
        show.Dirty = false;
        return show;
    }

    public static Show Clone(Show show)
    {
        var json = JsonSerializer.Serialize(show, SchoolVJJson.Options);
        return JsonSerializer.Deserialize<Show>(json, SchoolVJJson.Options)!;
    }
}

/// <summary>Builds the demo show that loads on first start so nothing is ever empty.</summary>
public static class DemoShowFactory
{
    public static Show Create()
    {
        var show = new Show { Name = "SchoolVJ Demo" };

        // Two outputs, and both are needed. "Preview" is rendered off-screen and
        // read back for the operator window; it never opens a window of its own.
        // "Projector" is the one the engine turns into a real fullscreen surface,
        // so the demo has to ship with a non-preview output or the show renders
        // to nothing at all. Width/Height 0 means "use the monitor's current mode".
        var preview = new OutputNode { Name = "Preview", IsPreview = true, Enabled = true, Width = 1280, Height = 720 };
        var projector = new OutputNode { Name = "Projector", IsPreview = false, Enabled = true };
        show.Outputs.Add(preview);
        show.Outputs.Add(projector);

        // Four beams on a cross-beam rig, each with its own colour and motion.
        //
        // These numbers are measured, not chosen by eye. RenderProbe renders the
        // demo and prints a coverage profile against the reference recordings: what
        // a beam needs is a highlight far above its own body, because the body is
        // what fills the frame and the highlight is what reads as light. With the
        // generator defaults the beam is a flat 0.06-0.10 smear - 5x from peak to
        // body, which is a fog, not a beam. Core intensity above 1 and a glow
        // radius pulled in from 3 to 1.8 give a 16x highlight-to-body ratio, a peak
        // of ~2.6 (the float target keeps the headroom, so overlapping beams blow
        // out the way a real projector does), and 1.35% of the frame above 0.5
        // luminance against the references' 1.34%.
        var colours = new (float r, float g, float b, string name)[]
        {
            (1.00f, 0.10f, 0.25f, "Beam Red"),
            (0.15f, 1.00f, 0.55f, "Beam Green"),
            (0.20f, 0.45f, 1.00f, "Beam Blue"),
            (1.00f, 0.85f, 0.20f, "Beam Amber"),
        };

        var beams = new List<BeamSource>();
        for (int i = 0; i < colours.Length; i++)
        {
            var beam = new BeamSource
            {
                Name = colours[i].name,
                Length = new AnimatedParam(0.42f, 0.001f, 8f),
                Width = new AnimatedParam(0.026f, 0.0005f, 2f),
                Spread = new AnimatedParam(0.30f, 0f, 4f),
                CoreIntensity = new AnimatedParam(2.2f, 0f, 8f),
                CoreWidth = new AnimatedParam(0.34f, 0.01f, 1f),
                Glow = new AnimatedParam(0.75f, 0f, 4f),
                GlowRadius = new AnimatedParam(1.8f, 0.1f, 24f),
                Falloff = new AnimatedParam(0.9f, 0f, 6f),
                Hotspot = new AnimatedParam(0.5f, 0f, 4f),
                SpinSpeed = new AnimatedParam(i % 2 == 0 ? 26f : -22f, -1440f, 1440f),
                OrbitRadius = new AnimatedParam(i % 2 == 0 ? 0.30f : 0.12f, 0f, 4f),
                OrbitSpeed = new AnimatedParam(i % 2 == 0 ? -14f : 19f, -1440f, 1440f),
                PhaseOffset = new AnimatedParam(i * 90f, -360f, 360f),
            };
            beam.Color.SetRgb(colours[i].r, colours[i].g, colours[i].b);
            beam.Transform.Y.Base = -0.34f;
            beam.Transform.RotationDeg.Base = i * 45f;
            beams.Add(beam);
        }

        // A slowly breathing ring behind the beams.
        var ring = new CircleSource
        {
            Name = "Ring",
            Radius = new AnimatedParam(0.26f, 0f, 4f),
            Thickness = new AnimatedParam(0.06f, 0.01f, 1f),
            SpinSpeed = new AnimatedParam(-8f, -1440f, 1440f),
            PulseSpeed = new AnimatedParam(0.12f, 0f, 16f),
            PulseDepth = new AnimatedParam(0.5f, 0f, 1f),
        };
        ring.Color.SetRgb(0.35f, 0.75f, 1f);

        var disc = new CircleSource
        {
            Name = "Glow Pool",
            Radius = new AnimatedParam(0.44f, 0f, 4f),
            SoftEdge = new AnimatedParam(0.30f, 0f, 0.5f),
        };
        disc.Color.SetRgb(0.10f, 0.20f, 0.55f);
        disc.Color.Brightness = new AnimatedParam(0.25f, 0f, 4f);

        var box = new RectangleSource
        {
            Name = "Grid Cell",
            Width = new AnimatedParam(0.14f, 0f, 8f),
            Height = new AnimatedParam(0.14f, 0f, 8f),
            SoftEdge = new AnimatedParam(0.01f, 0f, 0.5f),
            OrbitRadius = new AnimatedParam(0.34f, 0f, 4f),
            OrbitSpeed = new AnimatedParam(31f, -1440f, 1440f),
        };
        box.Color.SetRgb(1f, 0.6f, 0.1f);
        box.Color.Brightness = new AnimatedParam(0.8f, 0f, 4f);

        var sources = new List<SourceNode> { disc, ring, box };
        foreach (var b in beams) sources.Add(b);
        foreach (var s in sources) show.Sources.Add(s);

        // One effect chain in the demo, on the background wash rather than on a
        // beam. That placement is deliberate on two counts.
        //
        // The beams carry the tone profile - a highlight far above its own body -
        // which is the whole comparison against the reference recordings. Feedback
        // trails on a beam is the obvious demo, it is the look every VJ video
        // shows, but a trail is a smear and a smear raises the body: it would drag
        // the ratio down and lose the comparison the demo exists to make.
        //
        // And a chain that changes nothing is worse than no chain at all. Bloom on
        // this layer would look honest on the panel and be completely inert, since
        // a 0.25-brightness disc never crosses a threshold worth blooming. A hue
        // sweep on a slow oscillator is cheap, plainly visible, and proves two
        // things at once: that the chain runs, and that a modulated parameter
        // inside a chain is evaluated by the renderer rather than frozen at its
        // base.
        var sweep = LayerEffect.Create(EffectKind.Hue);
        sweep.Mix = new AnimatedParam(0.8f, 0f, 1f);
        sweep.Amount = new AnimatedParam(0f, -360f, 360f);
        sweep.Amount.Modulators.Add(new OscillatorModulator
        {
            Kind = ModulatorKind.Sine,
            Amount = 60f,
            Rate = 0.06f,
        });

        foreach (var s in sources)
        {
            var layer = new Layer
            {
                SourceId = s.Id,
                Name = s.Name,
                Blend = s is BeamSource ? BlendMode.Add : BlendMode.Screen,
            };
            if (s == disc) layer.Effects.Add(sweep);
            show.Layers.Add(layer);
            // The same layer id on both outputs: the projector and the preview
            // must show the identical stack, so they share one layer list.
            preview.LayerIds.Add(layer.Id);
            projector.LayerIds.Add(layer.Id);
        }

        show.CaptureScene("Warmup", "#3C7BD9");
        show.Dirty = false;
        return show;
    }
}

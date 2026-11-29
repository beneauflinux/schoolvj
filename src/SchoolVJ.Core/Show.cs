using System.Text.Json.Serialization;
using SchoolVJ.Core.Sources;

namespace SchoolVJ.Core;

/// <summary>
/// One entry on a projector. Points at a DXGI monitor, holds the ordered list of
/// layers that are mixed onto it, and owns the geometry mapping / masking that
/// Phase 4 will drive.
/// </summary>
public sealed class OutputNode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Output";

    /// <summary>DXGI device name, e.g. "\\.\DISPLAY2". Resolved against live monitors.</summary>
    public string? MonitorDevice { get; set; }

    public bool Enabled { get; set; }

    /// <summary>Resolution of the projector window. 0 = use the monitor's current mode.</summary>
    public int Width { get; set; }
    public int Height { get; set; }

    /// <summary>Internal render scale. 0.5 halves the pixel count on every projector.</summary>
    public double RenderScale { get; set; } = 1.0;

    public OutputAspect Aspect { get; set; } = OutputAspect.Stretch;

    /// <summary>Layer ids, bottom first.</summary>
    public List<Guid> LayerIds { get; set; } = new();

    // ---- Phase 4: geometry -------------------------------------------------

    public GeometryShape Warp { get; set; } = GeometryShape.Rectangle;
    /// <summary>Corner points in normalised output space (0..1, Y up). Phase 4.</summary>
    public List<Vec2> WarpPoints { get; set; } = new();
    public MaskShape Mask { get; set; } = MaskShape.None;
    public List<Vec2> MaskPoints { get; set; } = new();
    public AnimatedParam MaskFeather { get; set; } = new(0.02f, 0f, 0.5f);
    public bool CalibrationOverlay { get; set; }

    // ---- output colour -----------------------------------------------------

    public AnimatedParam Brightness { get; set; } = new(1f, 0f, 4f);
    public AnimatedParam Gamma { get; set; } = new(1f, 0.2f, 4f);
    public AnimatedParam Opacity { get; set; } = new(1f, 0f, 1f);

    /// <summary>
    /// True for the off-screen output the operator window previews. This is
    /// persisted: a project that does not record it reloads with the preview
    /// output turning into a second fullscreen window and the preview going dead.
    /// </summary>
    public bool IsPreview { get; set; }

    public int PixelWidth => Width > 0 ? Width : 1920;
    public int PixelHeight => Height > 0 ? Height : 1080;

    public OutputNode Clone()
    {
        return new OutputNode
        {
            Id = Id,
            Name = Name,
            MonitorDevice = MonitorDevice,
            Enabled = Enabled,
            Width = Width,
            Height = Height,
            RenderScale = RenderScale,
            Aspect = Aspect,
            LayerIds = LayerIds.ToList(),
            Warp = Warp,
            WarpPoints = WarpPoints.Select(p => p).ToList(),
            Mask = Mask,
            MaskPoints = MaskPoints.Select(p => p).ToList(),
            MaskFeather = MaskFeather.Clone(),
            CalibrationOverlay = CalibrationOverlay,
            Brightness = Brightness.Clone(),
            Gamma = Gamma.Clone(),
            Opacity = Opacity.Clone(),
            IsPreview = IsPreview,
        };
    }
}

/// <summary>Instantiation of a source on a layer, with the mix settings.</summary>
public sealed class Layer
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Layer";
    public bool Enabled { get; set; } = true;
    public Guid SourceId { get; set; }

    /// <summary>Additive is the default: light adds to what is already there.</summary>
    public BlendMode Blend { get; set; } = BlendMode.Add;
    public AnimatedParam Opacity { get; set; } = new(1f, 0f, 1f);
    /// <summary>Per layer brightness trim on top of the source intensity.</summary>
    public AnimatedParam Trim { get; set; } = new(1f, 0f, 4f);

    /// <summary>
    /// GPU post-processes, applied in order after the generator is drawn. Empty -
    /// the overwhelmingly common case - keeps the layer on the fast path, drawn
    /// straight into the output with its blend state and no offscreen target.
    /// </summary>
    public List<LayerEffect> Effects { get; set; } = new();

    /// <summary>Effects that will actually run. Skipped and disabled entries cost nothing.</summary>
    [JsonIgnore]
    public IEnumerable<LayerEffect> ActiveEffects => Effects.Where(e => e.Enabled);

    /// <summary>True when the layer has to be rendered offscreen before compositing.</summary>
    [JsonIgnore]
    public bool NeedsEffectChain => Effects.Any(e => e.Enabled);

    /// <summary>True when any active effect reads the previous frame of this layer.</summary>
    [JsonIgnore]
    public bool NeedsHistory =>
        Effects.Any(e => e.Enabled && e.NeedsHistory);

    public Layer Clone() => new()
    {
        Id = Id,
        Name = Name,
        Enabled = Enabled,
        SourceId = SourceId,
        Blend = Blend,
        Opacity = Opacity.Clone(),
        Trim = Trim.Clone(),
        Effects = Effects.Select(e => e.Clone()).ToList(),
    };
}

/// <summary>A named snapshot of the whole show. Triggered with a button or a hotkey.</summary>
public sealed class Scene
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Scene";
    public string Color { get; set; } = "#3C7BD9";
    /// <summary>Complete show state, stored as a nested JSON document.</summary>
    public ShowState State { get; set; } = new();
    public Scene Clone() => new() { Id = Id, Name = Name, Color = Color, State = State.DeepClone() };
}

/// <summary>Everything that a scene needs to restore the show.</summary>
public sealed class ShowState
{
    public List<SourceNode> Sources { get; set; } = new();
    public List<Layer> Layers { get; set; } = new();
    public List<OutputNode> Outputs { get; set; } = new();

    public ShowState DeepClone() => new()
    {
        Sources = Sources.Select(CloneSource).ToList(),
        Layers = Layers.Select(l => l.Clone()).ToList(),
        Outputs = Outputs.Select(o => o.Clone()).ToList(),
    };

    public static SourceNode CloneSource(SourceNode s)
    {
        // Round-trip through the shared JSON settings: guarantees the clone stays
        // identical to what a saved project file would contain.
        var json = System.Text.Json.JsonSerializer.Serialize(s, SchoolVJJson.Options);
        return System.Text.Json.JsonSerializer.Deserialize<SourceNode>(json, SchoolVJJson.Options)
               ?? throw new InvalidOperationException("source clone failed");
    }
}

public sealed class SceneBank
{
    public List<Scene> Scenes { get; set; } = new();
    public Guid? ActiveScene { get; set; }
}

/// <summary>Global performance and safety settings.</summary>
public sealed class ProjectSettings
{
    public int TargetFps { get; set; } = 60;
    public bool UnlimitedFps { get; set; }
    public int PreviewFps { get; set; } = 30;
    public int PreviewWidth { get; set; } = 960;
    public int MaxInstancesPerFrame { get; set; } = 512;
    public bool AllowHighIntensity { get; set; }
    public double StrobeMaxHz { get; set; } = 12.0;
    public bool StrobeWarningAcknowledged { get; set; }
    public bool AutoBlackoutOnMinimize { get; set; } = true;
    public string LastProjectPath { get; set; } = string.Empty;

    /// <summary>
    /// How much white to add on every beat, 0 = none.
    /// </summary>
    /// <remarks>
    /// <para>A fraction of the frame rather than a switch, because "a small flash on each
    /// beat" is a look, not an event: 0.15 reads as a pulse on a dark stage, 0.35 washes
    /// the whole picture out. Clamped on read by <see cref="Show.BeatFlash"/>, so a
    /// hand-edited project file cannot turn the show into a strobe.</para>
    ///
    /// <para>Defaulted on at a modest level. The alternative - off until found - leaves an
    /// operator with a beat tracker that appears to do nothing, and the feature that was
    /// asked for is exactly this one.</para>
    /// </remarks>
    public float BeatFlash { get; set; } = 0.18f;

    /// <summary>
    /// Whether motion follows the tempo of the music.
    /// </summary>
    /// <remarks>
    /// On the project rather than on each source because it is one decision about the
    /// whole show: a slow song should slow the beams down, all of them, or none of them.
    /// When on and nothing is locked the ratio is 1, so a silent machine renders exactly
    /// as it did before this existed.
    /// </remarks>
    public bool SyncMotionToTempo { get; set; } = true;
}

/// <summary>
/// The document. Sources are the generators, layers are their instantiations,
/// outputs are the projectors. Scenes and settings sit alongside.
/// </summary>
public sealed class Show
{
    public int FormatVersion { get; set; } = 1;
    public string Name { get; set; } = "Untitled Show";
    public List<SourceNode> Sources { get; set; } = new();
    public List<Layer> Layers { get; set; } = new();
    public List<OutputNode> Outputs { get; set; } = new();
    public SceneBank Scenes { get; set; } = new();
    public ProjectSettings Settings { get; set; } = new();

    [JsonIgnore]
    public string? FilePath { get; set; }

    [JsonIgnore]
    public bool Dirty { get; set; }

    /// <summary>
    /// The project's strobe cap, clamped on read. A hand-edited project file, or a
    /// file from a future version, must not be able to raise the ceiling above
    /// <see cref="StrobeLimiter.AbsoluteMaxHz"/>: the cap is a safety limit, not a
    /// preference, so it is enforced at the point of use rather than trusted.
    /// </summary>
    [JsonIgnore]
    public double StrobeCapHz =>
        Math.Clamp(Settings.StrobeMaxHz, 0.5, StrobeLimiter.AbsoluteMaxHz);

    /// <summary>
    /// The beat flash fraction the engine may use, clamped at the point of use.
    /// </summary>
    /// <remarks>
    /// 0.35 is the ceiling rather than 1.0 because a full-frame white flash on every beat
    /// is a strobe with a tempo, and this application's whole safety argument is that the
    /// operator's cap is the only thing between a show and somebody's eyes. A quarter of
    /// the frame is a visible accent; a whole one is a photo-sensitivity hazard wearing a
    /// different name.
    /// </remarks>
    /// <remarks>
    /// NaN is the one value that cannot be clamped into safety - <c>Math.Clamp</c> passes it
    /// straight through and every comparison against it is false, so a NaN amount would
    /// reach the shader and turn the flash into whatever the driver does with it. It reads
    /// as zero instead. Infinity is a large number and clamps like one, which keeps
    /// "a corrupted file never exceeds the cap" true for every value rather than for most
    /// of them.
    /// </remarks>
    [JsonIgnore]
    public float BeatFlashAmount =>
        float.IsNaN(Settings.BeatFlash)
            ? 0f
            : Math.Clamp(Settings.BeatFlash, 0f, 0.35f);

    // ---- lookup ------------------------------------------------------------

    public SourceNode? FindSource(Guid id) => Sources.FirstOrDefault(s => s.Id == id);
    public Layer? FindLayer(Guid id) => Layers.FirstOrDefault(l => l.Id == id);
    public OutputNode? FindOutput(Guid id) => Outputs.FirstOrDefault(o => o.Id == id);
    public SourceNode? SourceOfLayer(Layer l) => FindSource(l.SourceId);

    public IEnumerable<(Layer Layer, SourceNode Source)> ResolvedLayers()
    {
        foreach (var l in Layers)
        {
            var src = SourceOfLayer(l);
            if (src is not null) yield return (l, src);
        }
    }

    // ---- editing -----------------------------------------------------------

    public Layer AddLayer(SourceNode source, string? name = null)
    {
        var layer = new Layer
        {
            SourceId = source.Id,
            Name = name ?? source.Name,
            Blend = source is BeamSource ? BlendMode.Add : BlendMode.Normal,
        };
        Layers.Add(layer);
        Dirty = true;
        return layer;
    }

    public bool RemoveLayer(Guid id)
    {
        int i = Layers.FindIndex(l => l.Id == id);
        if (i < 0) return false;
        Layers.RemoveAt(i);
        foreach (var o in Outputs) o.LayerIds.Remove(id);
        Dirty = true;
        return true;
    }

    public void MoveLayer(Guid id, int delta)
    {
        int i = Layers.FindIndex(l => l.Id == id);
        if (i < 0) return;
        int j = MathUtil.ClampInt(i + delta, 0, Layers.Count - 1);
        if (i == j) return;
        // Hold the layer, then remove, then insert. Reading Layers[i] after the
        // removal would pick up whichever layer shifted down into that slot.
        var layer = Layers[i];
        Layers.RemoveAt(i);
        Layers.Insert(j, layer);
        Dirty = true;
    }

    /// <summary>Adds a source to the pool and puts it on a new layer, optionally wired to outputs.</summary>
    public Layer AddSource(SourceNode source, IEnumerable<OutputNode>? outputs = null)
    {
        Sources.Add(source);
        var layer = AddLayer(source);
        if (outputs is not null)
            foreach (var o in outputs)
                if (o.Enabled) o.LayerIds.Add(layer.Id);
        Dirty = true;
        return layer;
    }

    public bool RemoveSource(Guid id)
    {
        var used = Layers.Where(l => l.SourceId == id).Select(l => l.Id).ToList();
        foreach (var lid in used) RemoveLayer(lid);
        int i = Sources.FindIndex(s => s.Id == id);
        if (i < 0) return false;
        Sources.RemoveAt(i);
        Dirty = true;
        return true;
    }

    /// <summary>Every source whose generator type matches - used by the performance buttons.</summary>
    public IEnumerable<SourceNode> SourcesOfType<T>() where T : SourceNode => Sources.OfType<T>();

    // ---- scenes ------------------------------------------------------------

    public Scene CaptureScene(string name, string color = "#3C7BD9")
    {
        var scene = new Scene
        {
            Name = name,
            Color = color,
            State = new ShowState
            {
                Sources = Sources.Select(ShowState.CloneSource).ToList(),
                Layers = Layers.Select(l => l.Clone()).ToList(),
                Outputs = Outputs.Select(o => o.Clone()).ToList(),
            },
        };
        Scenes.Scenes.Add(scene);
        Scenes.ActiveScene = scene.Id;
        Dirty = true;
        return scene;
    }

    public bool LoadScene(Guid id)
    {
        var scene = Scenes.Scenes.FirstOrDefault(s => s.Id == id);
        if (scene is null) return false;
        Sources = scene.State.Sources.Select(ShowState.CloneSource).ToList();
        Layers = scene.State.Layers.Select(l => l.Clone()).ToList();
        Outputs = scene.State.Outputs.Select(o => o.Clone()).ToList();
        Scenes.ActiveScene = scene.Id;
        Dirty = true;
        return true;
    }

    public ShowState CaptureState() => new()
    {
        Sources = Sources.Select(ShowState.CloneSource).ToList(),
        Layers = Layers.Select(l => l.Clone()).ToList(),
        Outputs = Outputs.Select(o => o.Clone()).ToList(),
    };

    public void LoadState(ShowState state)
    {
        Sources = state.Sources.Select(ShowState.CloneSource).ToList();
        Layers = state.Layers.Select(l => l.Clone()).ToList();
        Outputs = state.Outputs.Select(o => o.Clone()).ToList();
        Dirty = true;
    }
}

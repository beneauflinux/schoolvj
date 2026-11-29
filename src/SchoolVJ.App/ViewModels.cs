using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using SchoolVJ.Core;
using SchoolVJ.Core.Sources;

namespace SchoolVJ.App;

/// <summary>Base for the view models: raises <see cref="PropertyChanged"/>.</summary>
public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

/// <summary>
/// Editable wrapper around one <see cref="AnimatedParam"/>.
///
/// The binding is deliberately one-way from the engine's point of view: the
/// render thread reads the parameter, and the UI writes to it. Live values are
/// pushed back from the status timer so the operator sees the modulated value
/// moving, without a two-way binding fighting the render loop.
/// </summary>
public sealed class ParamViewModel : Observable
{
    public ParamViewModel(string propertyName, AnimatedParam param)
    {
        PropertyName = propertyName;
        Param = param;
        _base = param.Base;
    }

    /// <summary>
    /// The parameter's own name, e.g. "StrobeHz". Always the code identifier -
    /// the operator-facing wording lives on <see cref="ParamRow.Label"/>. Keeping
    /// the two apart is what lets a row be found by identity, which is how the
    /// coverage tests prove no parameter is ever left without a slider.
    /// </summary>
    public string PropertyName { get; }
    public AnimatedParam Param { get; }

    private float _base;
    public float Base
    {
        get => _base;
        set => Set(ref _base, MathUtil.Clamp(value, Param.Min, Param.Max));
    }

    /// <summary>Live value including keyframes and modulators, refreshed by the UI timer.</summary>
    private float _live;
    public float Live
    {
        get => _live;
        internal set => Set(ref _live, value);
    }

    public float Min => float.IsFinite(Param.Min) ? Param.Min : -10f;
    public float Max => float.IsFinite(Param.Max) ? Param.Max : 10f;

    /// <summary>Small readout under the slider showing the animated value.</summary>
    public string Readout => IsAnimated ? $"{Live:0.###}  (live)" : $"{Base:0.###}";
    public bool IsAnimated => Param.IsAnimated;

    public void RefreshLive(double time)
    {
        Live = Param.Evaluate(time);
        Raise(nameof(Readout));
    }
}

/// <summary>One editable parameter row: label, slider and numeric readout.</summary>
public sealed class ParamRow : Observable
{
    public ParamRow(string label, ParamViewModel param, string? hint = null)
    {
        Label = label;
        Param = param;
        Hint = hint;
    }

    public string Label { get; }
    public ParamViewModel Param { get; }
    public string? Hint { get; }

    public float Value
    {
        get => Param.Base;
        set => Param.Base = value;
    }

    public double SliderMin => double.IsFinite(Param.Min) ? Param.Min : -10d;
    public double SliderMax => double.IsFinite(Param.Max) ? Param.Max : 10d;
}

/// <summary>
/// One entry in the effects add bar.
///
/// A wrapper rather than the bare enum so the operator reads "RGB shift" instead
/// of "RgbShift", and so the add bar can be filled straight from the enum when a
/// new effect is added - the list of what exists and the list of what can be
/// added are then the same list, and cannot drift apart.
/// </summary>
public sealed class EffectKindItem
{
    public EffectKindItem(EffectKind kind) => Kind = kind;

    public EffectKind Kind { get; }
    public string Name => EffectLabels.Title(Kind);
    public override string ToString() => Name;
}

/// <summary>
/// One row of the ADD GENERATOR picker. Carries the catalog entry, so the combo
/// needs no lookup table and a generator added to the catalog shows up here with
/// no UI change.
/// </summary>
public sealed class GeneratorKindItem
{
    public GeneratorKindItem(SourceCatalogEntry entry) => Entry = entry;

    public SourceCatalogEntry Entry { get; }
    public string Name => Entry.Title;
    /// <summary>Rendered as "Fills / Gradient" so the family is visible while picking.</summary>
    public string Name2 => Entry.Group;
    public override string ToString() => Entry.Title;
}

/// <summary>A source in the pool, with its layer wiring.</summary>
public sealed class SourceItem : Observable
{
    public SourceItem(SourceNode source) => Source = source;

    public SourceNode Source { get; }
    public Guid Id => Source.Id;
    public string Name => Source.Name;
    public string TypeName => Source.GetType().Name.Replace("Source", string.Empty);
    public string Shader => Source.Shader.ToString();

    public bool Enabled
    {
        get => Source.Enabled;
        set
        {
            if (Source.Enabled != value)
            {
                Source.Enabled = value;
                Raise();
            }
        }
    }

    /// <summary>Number of layers that reference this source.</summary>
    public int UseCount => Layers.Count;
    public ObservableCollection<Guid> Layers { get; } = new();

    /// <summary>Re-reads the derived properties after the layer stack changed.</summary>
    public void RefreshUsage() => Raise(nameof(UseCount));
}

/// <summary>A layer row in the layer list.</summary>
public sealed class LayerItem : Observable
{
    public LayerItem(Layer layer, SourceNode? source)
    {
        Layer = layer;
        _sourceName = source?.Name ?? "(missing source)";
    }

    public Layer Layer { get; }
    public Guid Id => Layer.Id;

    private string _sourceName;
    public string SourceName
    {
        get => _sourceName;
        internal set => Set(ref _sourceName, value);
    }

    public string Name => Layer.Name;

    private bool _enabled = true;
    public bool Enabled
    {
        get => _enabled;
        set { if (Set(ref _enabled, value)) { Layer.Enabled = value; Raise(); } }
    }

    public BlendMode Blend
    {
        get => Layer.Blend;
        set { if (Layer.Blend != value) { Layer.Blend = value; Raise(); } }
    }

    public IEnumerable<BlendMode> BlendModes => Enum.GetValues<BlendMode>();

    /// <summary>Indices in the outputs' layer stacks, for the "used on" readout.</summary>
    public string UsedOn
    {
        get
        {
            var names = _outputNames;
            return names.Count == 0 ? "-" : string.Join(", ", names);
        }
    }

    private List<string> _outputNames = new();
    internal void SetUsedOn(IEnumerable<string> names)
    {
        _outputNames = names.ToList();
        Raise(nameof(UsedOn));
    }
}

/// <summary>A projector output row.</summary>
public sealed class OutputItem : Observable
{
    public OutputItem(OutputNode output)
    {
        Output = output;
        _enabled = output.Enabled;
    }

    public OutputNode Output { get; }
    public Guid Id => Output.Id;
    public string Name => Output.Name;
    public bool IsPreview => Output.IsPreview;

    private bool _enabled;
    public bool Enabled
    {
        get => _enabled;
        set { if (Set(ref _enabled, value)) { Output.Enabled = value; Raise(); } }
    }

    public string Monitor => Output.MonitorDevice ?? "(not assigned)";

    /// <summary>
    /// Re-reads the monitor name after it has been reassigned. Without this the
    /// row keeps showing the old monitor until the whole list is rebuilt.
    /// </summary>
    public void RefreshMonitor() => Raise(nameof(Monitor));

    public IEnumerable<BlendMode> BlendModes => Enum.GetValues<BlendMode>();
}

/// <summary>A scene button.</summary>
public sealed class SceneItem : Observable
{
    public SceneItem(Scene scene) => Scene = scene;

    public Scene Scene { get; }
    public Guid Id => Scene.Id;
    public string Name => Scene.Name;

    /// <summary>Key hint shown on the button, e.g. "1".</summary>
    public string Hotkey { get; internal set; } = string.Empty;
}

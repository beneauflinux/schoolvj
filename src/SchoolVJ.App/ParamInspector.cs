using System.Reflection;
using System.Windows.Input;
using SchoolVJ.Core;
using SchoolVJ.Core.Sources;

namespace SchoolVJ.App;

/// <summary>Minimal ICommand over delegates. Keeps the view models free of WPF plumbing.</summary>
public sealed class RelayCommand : ICommand
{
    private readonly Action _execute;
    private readonly Func<bool>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;
    public void Execute(object? parameter) => _execute();
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>
/// Builds a slider row for every <see cref="AnimatedParam"/> the operator can
/// move, including the generator-specific ones. Reflection over the concrete
/// generator type means a new generator gets its parameters in the UI for free.
/// </summary>
public static class ParamInspector
{
    /// <summary>Parameters that live on the base class and are always shown, in order.</summary>
    private static readonly (string Label, string Property)[] Common =
    {
        ("Intensity", nameof(SourceNode.Intensity)),
        ("Position X", "Transform.X"),
        ("Position Y", "Transform.Y"),
        ("Rotation", "Transform.RotationDeg"),
        ("Scale X", "Transform.ScaleX"),
        ("Scale Y", "Transform.ScaleY"),
        ("Spin", "SpinSpeed"),
        ("Orbit", "OrbitRadius"),
        ("Orbit speed", "OrbitSpeed"),
        ("Sway", "SwayAmount"),
        ("Sway speed", "SwaySpeed"),
        ("Pulse", "PulseSpeed"),
        ("Pulse depth", "PulseDepth"),
        // Strobe is a base-class parameter but not a "common motion" one. It
        // still has to be listed here: the reflection pass below skips anything
        // declared on SourceNode, so omitting it makes the per-source strobe
        // rate un-reachable from the operator window entirely.
        ("Strobe rate", nameof(SourceNode.StrobeHz)),
        ("Strobe depth", nameof(SourceNode.StrobeDepth)),
        ("Phase", "PhaseOffset"),
        ("Hue", "Color.Hue"),
        ("Saturation", "Color.Saturation"),
        ("Brightness", "Color.Brightness"),
        ("Alpha", "Color.Alpha"),
    };

    public static List<ParamRow> ForSource(SourceNode source)
    {
        var rows = new List<ParamRow>();

        foreach (var (label, path) in Common)
        {
            if (Resolve(source, path) is AnimatedParam p)
                rows.Add(new ParamRow(label, new ParamViewModel(LeafName(path), p), HintFor(path)));
        }

        // Generator-specific parameters, in declaration order, skipping the ones
        // already listed above so nothing appears twice.
        foreach (var prop in source.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop.DeclaringType == typeof(SourceNode)) continue;
            if (prop.PropertyType != typeof(AnimatedParam)) continue;
            if (Common.Any(c => c.Property == prop.Name)) continue;
            if (prop.GetValue(source) is not AnimatedParam p) continue;
            rows.Add(new ParamRow(Humanise(prop.Name), new ParamViewModel(prop.Name, p)));
        }

        return rows;
    }

    /// <summary>"Transform.X" -&gt; "X". The row's identity is the leaf property.</summary>
    private static string LeafName(string path)
    {
        int dot = path.LastIndexOf('.');
        return dot < 0 ? path : path[(dot + 1)..];
    }

    /// <summary>
    /// Notes an operator needs next to a control they cannot exceed. The strobe
    /// slider reads 0-60 Hz but the show is capped lower, and a slider that lies
    /// about its own limit is worse than one that does not exist.
    /// </summary>
    private static string? HintFor(string path) => path switch
    {
        nameof(SourceNode.StrobeHz) => "clamped by the project strobe cap",
        nameof(SourceNode.StrobeDepth) => "0 = steady, 1 = full flash",
        _ => null,
    };

    /// <summary>
    /// Walks a dotted path such as "Transform.X" and returns the value, or null if
    /// any step of it is missing. Public because the effects panel reaches the same
    /// parameters the same way; a second hand-written resolver would drift from
    /// this one and quietly stop finding a parameter after a rename.
    /// </summary>
    public static object? Resolve(object root, string path)
    {
        object? cur = root;
        foreach (var part in path.Split('.'))
        {
            if (cur is null) return null;
            var p = cur.GetType().GetProperty(part, BindingFlags.Public | BindingFlags.Instance);
            if (p is null) return null;
            cur = p.GetValue(cur);
        }
        return cur;
    }

    /// <summary>"CoreIntensity" -> "Core intensity", so the UI reads like prose.</summary>
    private static string Humanise(string name)
    {
        if (name.Length <= 1) return name.ToUpperInvariant();
        var sb = new System.Text.StringBuilder(name.Length + 4);
        sb.Append(char.ToLowerInvariant(name[0]));
        for (int i = 1; i < name.Length; i++)
        {
            bool boundary = char.IsUpper(name[i]) && !char.IsUpper(name[i - 1]);
            if (boundary) sb.Append(' ');
            sb.Append(i == 0 ? name[i] : char.ToLowerInvariant(name[i]));
        }
        return sb.ToString();
    }
}

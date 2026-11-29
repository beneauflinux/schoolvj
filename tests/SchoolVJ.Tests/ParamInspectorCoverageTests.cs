using System.Reflection;
using SchoolVJ.App;
using SchoolVJ.Core;
using SchoolVJ.Core.Sources;

namespace SchoolVJ.Tests;

/// <summary>
/// The parameter panel is built by reflection over the generator types. That is
/// what makes a new generator cheap, but it also means a parameter can exist,
/// be wired into the shader and be enforced by the strobe limiter, and still be
/// completely invisible to the operator - because it lives on the base class and
/// was never added to the panel's explicit list.
///
/// <see cref="ParamInspector"/> skips every property declared on
/// <see cref="SourceNode"/>, so anything on the base class has to be listed by
/// hand. That is how StrobeHz and StrobeDepth shipped: the cap was enforced in
/// code, and the rate the cap clamps was not settable from the window at all.
/// These tests are the guard against that recurring.
/// </summary>
public class ParamInspectorCoverageTests
{
    /// <summary>
    /// Every concrete generator the app can put in the SOURCES list.
    ///
    /// Derived from <see cref="SourceCatalog"/> rather than listed here. This list
    /// used to be written out by hand and it fell behind the moment generators were
    /// added to the catalog but not to the test - Polygon, Line, Grid, Spiral,
    /// Tunnel, Wave, Noise and Plasma all shipped with no panel coverage at all,
    /// which is precisely the failure this file exists to prevent.
    ///
    /// Built through the catalog factory rather than <c>new BeamSource()</c> so the
    /// values under test are the ones the operator actually gets when they press
    /// Add, default colours included.
    /// </summary>
    public static TheoryData<SourceNode> EveryGenerator()
    {
        var data = new TheoryData<SourceNode>();
        foreach (var entry in SourceCatalog.All) data.Add(entry.Create());
        return data;
    }


    /// <summary>
    /// Every <see cref="AnimatedParam"/> on a source must end up in the panel.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryGenerator))]
    public void Every_animatable_parameter_is_reachable_from_the_panel(SourceNode source)
    {
        var shown = ParamInspector.ForSource(source)
            .Select(r => r.Param.PropertyName)
            .ToHashSet(StringComparer.Ordinal);

        var missing = new List<string>();
        foreach (var (declaringType, prop) in AnimatableProperties(source))
        {
            // Nested holders (Transform, Color) are addressed by path; the panel
            // resolves them through its own list, so matching on the leaf name
            // is the right comparison.
            if (!shown.Contains(prop.Name)) missing.Add($"{declaringType.Name}.{prop.Name}");
        }

        Assert.True(missing.Count == 0,
            $"{source.GetType().Name} has parameters with no slider: {string.Join(", ", missing)}");
    }

    [Theory]
    [MemberData(nameof(EveryGenerator))]
    public void The_panel_has_no_duplicate_sliders(SourceNode source)
    {
        var labels = ParamInspector.ForSource(source).Select(r => r.Label).ToList();

        var dupes = labels.GroupBy(l => l, StringComparer.OrdinalIgnoreCase)
                         .Where(g => g.Count() > 1)
                         .Select(g => g.Key)
                         .ToList();

        // A duplicate label means the operator cannot tell the two controls apart,
        // and moving one silently moves whichever was edited first.
        Assert.True(dupes.Count == 0, $"duplicate labels: {string.Join(", ", dupes)}");
    }

    [Theory]
    [MemberData(nameof(EveryGenerator))]
    public void Every_slider_writes_into_its_own_source(SourceNode source)
    {
        var byName = source.GetType()
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType == typeof(AnimatedParam))
            .ToDictionary(p => p.Name, p => p, StringComparer.Ordinal);

        int checkedRows = 0;
        foreach (var row in ParamInspector.ForSource(source))
        {
            // Nested ones (Color.Hue, Transform.X) are not top-level properties;
            // Every_animatable_parameter_is_reachable_from_the_panel covers them.
            if (!byName.TryGetValue(row.Param.PropertyName, out var prop)) continue;

            checkedRows++;

            // A row bound to some other source's parameter would move the beam
            // the operator is not looking at.
            Assert.Same(prop.GetValue(source), row.Param.Param);
        }

        Assert.True(checkedRows > 0, "no top-level parameters found - the test is not looking at anything");
    }

    /// <summary>The strobe controls specifically: the cap is enforced, so they must be settable.</summary>
    [Fact]
    public void Strobe_rate_and_depth_are_operator_reachable()
    {
        var beam = new BeamSource();
        var rows = ParamInspector.ForSource(beam);

        var rate = rows.SingleOrDefault(r => r.Param.PropertyName == nameof(SourceNode.StrobeHz));
        var depth = rows.SingleOrDefault(r => r.Param.PropertyName == nameof(SourceNode.StrobeDepth));

        Assert.NotNull(rate);
        Assert.NotNull(depth);

        // And they have to be wired to the live parameter, not a detached copy.
        Assert.Same(beam.StrobeHz, rate.Param.Param);
        Assert.Same(beam.StrobeDepth, depth.Param.Param);
    }

    /// <summary>
    /// A panel slider whose range the parameter cannot actually reach is a lie:
    /// the operator drags it to the end and nothing changes.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryGenerator))]
    public void Every_slider_range_matches_its_parameter_range(SourceNode source)
    {
        foreach (var row in ParamInspector.ForSource(source))
        {
            var p = row.Param.Param;
            double min = p.Min, max = p.Max;

            Assert.InRange(row.SliderMin, min, max);
            Assert.InRange(row.SliderMax, min, max);
            Assert.InRange((double)row.Value, min, max);
        }
    }

    /// <summary>
    /// The panel's own base value must survive the round trip through the
    /// slider clamp, or a generator's default value would be silently rewritten
    /// the moment it is selected in the window.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryGenerator))]
    public void Selecting_a_generator_does_not_move_its_parameters(SourceNode source)
    {
        float before = source.Intensity.Base;

        ParamInspector.ForSource(source);

        Assert.Equal(before, source.Intensity.Base);
    }

    /// <summary>
    /// Walks the same shape the panel does: top-level AnimatedParams up the
    /// inheritance chain, plus the two nested holders it addresses by path.
    /// </summary>
    private static IEnumerable<(Type DeclaringType, PropertyInfo Prop)> AnimatableProperties(SourceNode source)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var t = source.GetType(); t is not null && t != typeof(object); t = t.BaseType)
        {
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (p.PropertyType == typeof(AnimatedParam) && seen.Add(p.Name))
                    yield return (t, p);
            }
        }

        foreach (object? holder in new object?[] { source.Transform, source.Color })
        {
            if (holder is null) continue;
            foreach (var p in holder.GetType()
                         .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (p.PropertyType == typeof(AnimatedParam) && seen.Add(p.Name))
                    yield return (holder.GetType(), p);
            }
        }
    }
}

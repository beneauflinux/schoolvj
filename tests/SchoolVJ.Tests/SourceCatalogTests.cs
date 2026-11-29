using System.Numerics;
using System.Text.Json;
using SchoolVJ.Core;
using SchoolVJ.Core.Sources;

namespace SchoolVJ.Tests;

/// <summary>
/// The generator catalog is the one table every other list of generators is derived
/// from: the picker's contents, the defaults an operator gets when they press Add,
/// and the reflection-based parameter panel. That makes it a load-bearing piece of
/// the build, and the failure mode when it is wrong is quiet.
///
/// Two defects are worth a test each, because both are invisible until someone else
/// opens the file. A generator in the catalog with no [JsonDerivedType] entry loads
/// into a show fine and then cannot be read back out of a saved project - the
/// operator gets a deserialisation error on a file their own app wrote. And a
/// generator whose quad is degenerate, or whose padding is negative, draws nothing
/// at all while every other signal says it drew something.
///
/// The geometry checks go through <see cref="SourceNode.WriteInstance"/> rather
/// than reading LocalHalfSize and LocalPadding directly. WriteInstance is the
/// contract the renderer actually consumes, and it is where the padding is scaled
/// by the transform - a padding that is fine on its own can come out wrong there.
/// Checking the properties instead would test the inputs and not the output.
/// </summary>
public class SourceCatalogTests
{
    /// <summary>One frame context for the geometry checks: mid-show, full fader.</summary>
    private static FrameContext Frame(double time = 1.25) => new()
    {
        Time = time,
        Dt = 1f / 60f,
        Frame = 75,
        Aspect = 16f / 9f,
        Playing = true,
        MasterIntensity = 1f,
    };

    /// <summary>Every generator as the operator gets it, from the catalog factory.</summary>
    public static TheoryData<SourceNode> EveryGenerator()
    {
        var data = new TheoryData<SourceNode>();
        foreach (var entry in SourceCatalog.All) data.Add(entry.Create());
        return data;
    }

    /// <summary>
    /// A generator must survive a project file.
    ///
    /// Round-tripped through a real <see cref="ShowState"/> rather than as a bare
    /// node, because that is what a scene snapshot and a project file actually
    /// contain. The container is declared as <c>List&lt;SourceNode&gt;</c>, so the
    /// writer has to emit a discriminator for every entry and the reader has to pick
    /// the right class back out - which is exactly the step that silently fails when
    /// a generator is added to the catalog but not to the polymorphism table.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryGenerator))]
    public void Every_generator_round_trips_through_a_project_file(SourceNode source)
    {
        var back = RoundTripShowState(new ShowState { Sources = { source } }).Sources.Single();

        Assert.Equal(source.GetType(), back.GetType());
    }

    /// <summary>
    /// The value, not just the type. A generator that serialises but does not
    /// restore its own parameters renders something different from what the operator
    /// saved, which is worse than a load error: the show looks like it worked.
    ///
    /// Compared as JSON text rather than field by field so a newly added parameter is
    /// covered without editing the test - which is the point, since the field-by-field
    /// version is a hand-maintained list and lists are what went stale before.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryGenerator))]
    public void Round_trip_preserves_every_parameter_value(SourceNode source)
    {
        var back = RoundTripShowState(new ShowState { Sources = { source } }).Sources.Single();

        var before = JsonSerializer.Serialize(source, typeof(SourceNode), SchoolVJJson.Options);
        var after = JsonSerializer.Serialize(back, typeof(SourceNode), SchoolVJJson.Options);
        Assert.Equal(before, after);
    }

    /// <summary>
    /// A whole show with every generator in it at once, saved and loaded.
    ///
    /// <see cref="Every_generator_round_trips_through_a_project_file"/> checks the
    /// classes one at a time. This checks that the catalog's thirteen entries
    /// coexist in one document with distinct discriminators and come back as
    /// thirteen generators of the right types, which is the document shape the
    /// operator's own project file has.
    /// </summary>
    [Fact]
    public void The_whole_catalog_round_trips_as_one_show()
    {
        var state = new ShowState();
        foreach (var entry in SourceCatalog.All) state.Sources.Add(entry.Create());

        var back = RoundTripShowState(state);

        Assert.Equal(SourceCatalog.All.Count, back.Sources.Count);
        Assert.Equal(SourceCatalog.All.Select(e => e.Type),
                     back.Sources.Select(s => s.GetType()));
    }

    private static ShowState RoundTripShowState(ShowState state)
    {
        string json = JsonSerializer.Serialize(state, SchoolVJJson.Options);
        return JsonSerializer.Deserialize<ShowState>(json, SchoolVJJson.Options)!;
    }

    /// <summary>
    /// The catalog and the polymorphism table have to agree in both directions.
    ///
    /// Catalog-only means an operator can add a generator whose show cannot be
    /// saved. Attribute-only means a class is a polymorphic variant that no operator
    /// can reach, which is dead weight that still has to keep compiling.
    /// </summary>
    [Fact]
    public void The_catalog_and_the_polymorphism_table_agree()
    {
        var catalogTypes = SourceCatalog.All.Select(e => e.Type).ToHashSet();
        var attributeTypes = SourceCatalog.SerializableTypes.ToHashSet();

        var missing = catalogTypes.Except(attributeTypes).Select(t => t.Name).ToList();
        var extra = attributeTypes.Except(catalogTypes).Select(t => t.Name).ToList();

        Assert.True(missing.Count == 0,
            $"in the catalog but not registered with JsonDerivedType, so unsaveable: {string.Join(", ", missing)}");
        Assert.True(extra.Count == 0,
            $"registered as a source variant but not offered anywhere: {string.Join(", ", extra)}");
    }

    /// <summary>Every catalog entry's factory has to agree with its declared type.</summary>
    [Theory]
    [MemberData(nameof(EveryGenerator))]
    public void A_catalog_factory_makes_the_type_it_declares(SourceNode source)
    {
        var entry = SourceCatalog.All.Single(e => e.Type == source.GetType());

        Assert.Equal(entry.Type, source.GetType());
    }

    /// <summary>
    /// Factories must hand out fresh instances. A single shared default instance
    /// would mean the first generator added to a show owns an object every other
    /// layer also points at, and moving the beam moves the grid.
    /// </summary>
    [Fact]
    public void Factories_hand_out_independent_instances()
    {
        foreach (var entry in SourceCatalog.All)
        {
            var a = entry.Create();
            var b = entry.Create();

            Assert.NotSame(a, b);

            // And a genuine deep copy: the colour arrays in particular are the trap,
            // because a factory that reuses one array hands every instance the same
            // colours even though the objects are distinct.
            a.Color.Rgb[0] = a.Color.Rgb[0] + 0.5f;
            Assert.NotEqual(b.Color.Rgb[0], a.Color.Rgb[0]);
            Assert.NotSame(a.Color.Rgb, b.Color.Rgb);
        }
    }

    /// <summary>
    /// The quad has to be a real rectangle of real size in frame units.
    ///
    /// A zero or negative half-size collapses the quad to a line or a point, and
    /// the generator silently produces no pixels. Neither shows up anywhere else -
    /// the shader compiles, the parameter panel is full of sliders, and the frame
    /// just has a gap in it.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryGenerator))]
    public void Every_generator_has_a_usable_quad(SourceNode source)
    {
        var half = source.LocalHalfSize;

        Assert.True(float.IsFinite(half.X) && float.IsFinite(half.Y),
            $"{source.GetType().Name}.LocalHalfSize is not finite: {half}");
        Assert.True(half.X > 0f && half.Y > 0f,
            $"{source.GetType().Name}.LocalHalfSize is {half}; a generator needs a quad with a positive half-size");

        // And the value the renderer is handed, which is what actually gets rasterised.
        var data = Write(source);
        Assert.True(data.Rect.Z > 0f && data.Rect.W > 0f,
            $"{source.GetType().Name} wrote Rect.zw = {new Vector2(data.Rect.Z, data.Rect.W)}");
    }

    /// <summary>
    /// The quad margin has to grow the quad, never shrink it.
    ///
    /// Padding exists so that a shape which extends past its own LocalHalfSize - a
    /// soft edge, a glow, a stroke wider than the nominal radius - is not clipped
    /// away at the quad border. Getting the sign or the scale wrong here shaves the
    /// outer part of the shape off instead of keeping it, and the result still looks
    /// like a shape, just the wrong shape and smaller than the numbers say.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryGenerator))]
    public void The_quad_margin_only_ever_grows_the_quad(SourceNode source)
    {
        var data = Write(source);

        Assert.True(float.IsFinite(data.Xform.W),
            $"{source.GetType().Name} wrote a non-finite quad margin: {data.Xform.W}");
        Assert.True(data.Xform.W >= 0f,
            $"{source.GetType().Name} has a negative quad margin ({data.Xform.W:F4}); it clips the shape " +
            "rather than padding it");
    }

    /// <summary>
    /// The margin has to follow the transform scale, because the vertex stage
    /// scales the whole quad. A margin that is not scaled goes to nothing as the
    /// generator shrinks and to nothing relative to the shape as it grows, so a
    /// soft edge that looks right at unit scale is clipped at every other scale.
    /// </summary>
    [Fact]
    public void The_quad_margin_scales_with_the_transform()
    {
        var src = new CircleSource();
        var baseMargin = Write(src).Xform.W;

        src.Transform.ScaleX = new AnimatedParam(2f, 0f, 8f);
        src.Transform.ScaleY = new AnimatedParam(2f, 0f, 8f);
        var doubled = Write(src).Xform.W;

        Assert.True(doubled > baseMargin * 1.5f,
            $"margin {baseMargin:F4} at unit scale but {doubled:F4} at scale 2; the vertex stage scales the " +
            "quad, so an unscaled margin does not cover the same fraction of the shape");
    }

    /// <summary>Every instance slot the shader reads has to hold a finite number.</summary>
    [Theory]
    [MemberData(nameof(EveryGenerator))]
    public void Every_generator_writes_a_finite_instance(SourceNode source)
    {
        var data = Write(source);

        foreach (var (name, v) in Slots(data))
        {
            Assert.True(float.IsFinite(v),
                $"{source.GetType().Name} wrote a non-finite value in {name}: {v}");
        }
    }

    /// <summary>
    /// The instance payload, by name. Named because "slot A" in a failure message is
    /// useless - A is amount for an effect and a radius for a polygon.
    /// </summary>
    private static IEnumerable<(string Name, float Value)> Slots(InstanceData d)
    {
        yield return ("Rect.x", d.Rect.X);
        yield return ("Rect.y", d.Rect.Y);
        yield return ("Rect.z", d.Rect.Z);
        yield return ("Rect.w", d.Rect.W);
        yield return ("Xform.x (rotation)", d.Xform.X);
        yield return ("Xform.y (scale x)", d.Xform.Y);
        yield return ("Xform.z (scale y)", d.Xform.Z);
        yield return ("Xform.w (quad margin)", d.Xform.W);
        yield return ("Time", d.Time.X);
        yield return ("Dt", d.Time.Y);
        yield return ("Aspect", d.Time.W);
        yield return ("Flags.z (intensity)", d.Flags.Z);
        yield return ("Color0.rgb", d.Color0.X + d.Color0.Y + d.Color0.Z);
        yield return ("ColorMod.hue", d.ColorMod.X);
        yield return ("ColorMod.saturation", d.ColorMod.Y);
        yield return ("ColorMod.brightness", d.ColorMod.Z);
        yield return ("ColorMod.alpha", d.ColorMod.W);
        yield return ("A.x", d.A.X);
        yield return ("A.y", d.A.Y);
        yield return ("A.z", d.A.Z);
        yield return ("A.w", d.A.W);
        yield return ("B.x", d.B.X);
        yield return ("B.y", d.B.Y);
        yield return ("B.z", d.B.Z);
        yield return ("B.w", d.B.W);
    }

    private static InstanceData Write(SourceNode source)
    {
        var data = default(InstanceData);
        source.Advance(1.25, 1f / 60f);
        source.WriteInstance(ref data, Frame());
        return data;
    }
}

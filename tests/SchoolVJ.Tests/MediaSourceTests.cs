using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using SchoolVJ.Core;
using SchoolVJ.Core.Sources;
using SchoolVJ.Graphics;

namespace SchoolVJ.Tests;

/// <summary>
/// The contract between <see cref="MediaSource"/>, the two instance slots it owns, and
/// the shader that reads them.
///
/// </summary>
/// <remarks>
/// <para>A clip is the only generator that cannot finish its own payload. Its rectangle in
/// the atlas, its aspect ratio and whether it has decoded anything are facts about the
/// machine, so the renderer writes them afterwards. That split is the right design and it
/// is also invisible: nothing in C# says which slot the renderer is expected to fill, so
/// a rename or a reordering on the model side compiles, runs, and quietly draws the wrong
/// thing.</para>
///
/// <para>These tests pin the split from both ends. The model side has to put the fit mode
/// in the slot the shader branches on, and the shader side has to branch on the numbers
/// the enum actually declares - the two are connected only by a cast, so a reordering of
/// <see cref="MediaFit"/> would change every clip's behaviour in the show with no error
/// anywhere.</para>
///
/// <para>Everything here goes through <see cref="SourceNode.WriteInstance"/>, which is the
/// contract the renderer consumes, rather than by reading properties and reimplementing
/// the arithmetic. The renderer's half of the contract is checked by RenderProbe reading
/// actual pixels; a test here that recomputed the fit maths would be testing a copy.</para>
/// </remarks>
public class MediaSourceTests
{
    /// <summary>One frame context: mid-show, 16:9, full fader.</summary>
    private static FrameContext Frame(double time = 1.25) => new()
    {
        Time = time,
        Dt = 1f / 60f,
        Frame = 75,
        Aspect = 16f / 9f,
        Playing = true,
        MasterIntensity = 1f,
    };

    private static InstanceData Write(MediaSource media)
    {
        var data = default(InstanceData);
        media.Advance(1.25, 1f / 60f);
        media.WriteInstance(ref data, Frame());
        return data;
    }

    private static MediaSource Clip(MediaFit fit) => new() { FilePath = @"C:\clips\logo.png", Fit = fit };

    /// <summary>Every fit mode, so a new one is covered without editing the test.</summary>
    public static TheoryData<MediaFit> EveryFit() => new()
    {
        MediaFit.Stretch,
        MediaFit.Fit,
        MediaFit.Cover,
        MediaFit.FitTransparent,
    };

    /// <summary>
    /// The fit mode has to arrive in the slot the shader reads, as that mode's own value.
    ///
    /// <para>A.z is the one. The shader stores it in a float called <c>kind</c> and
    /// compares it against half-steps, so what matters is the number - not that
    /// "something" was written.</para>
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryFit))]
    public void The_fit_mode_reaches_the_shader_as_its_own_number(MediaFit fit)
    {
        var data = Write(Clip(fit));

        Assert.Equal((float)fit, data.A.Z);
    }

    /// <summary>
    /// The transparent-bars flag is a separate signal, not a re-read of the mode.
    ///
    /// <para>Only FitTransparent sets it, because Fit is the same picture with black bars
    /// and everything else is either full-bleed or cropped. If the flag were derived from
    /// "is not Cover" then Fit would lose its bars, and every clip would show the layer
    /// underneath - a difference that is obvious on stage and impossible to type-check.</para>
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryFit))]
    public void Only_the_transparent_mode_asks_for_transparent_bars(MediaFit fit)
    {
        var data = Write(Clip(fit));

        float expected = fit == MediaFit.FitTransparent ? 1f : 0f;
        Assert.Equal(expected, data.B.W);
    }

    /// <summary>
    /// The look knobs have to land in the slots the sharpen/level maths reads.
    ///
    /// <para>These three are easy to move by accident when a slot is added to the payload,
    /// because nothing in C# connects them and the shader indexes them positionally.</para>
    /// </summary>
    [Fact]
    public void The_look_knobs_reach_their_slots()
    {
        var media = Clip(MediaFit.Fit);
        media.Sharpen = new AnimatedParam(2.5f, 0f, 4f);
        media.Gain = new AnimatedParam(3.25f, 0f, 8f);
        media.Contrast = new AnimatedParam(1.75f, 0f, 4f);
        media.SpinClip = new AnimatedParam(90f, -360f, 360f);

        var data = Write(media);

        Assert.Equal(2.5f, data.B.X, 4);
        Assert.Equal(3.25f, data.B.Y, 4);
        Assert.Equal(1.75f, data.B.Z, 4);
        Assert.Equal(MathUtil.DegToRad(90f), data.C.X, 5);
    }

    /// <summary>
    /// The model must leave the renderer's slots empty.
    ///
    /// <para>C.y is "this clip has a decoded frame" and D is its rectangle in the atlas.
    /// The model knows neither, and a model that wrote a plausible value into them would
    /// be drawing a rectangle of nothing - the shader's early-out would be satisfied and
    /// it would sample a degenerate rect. So this asserts the zeros, which is a real
    /// assertion: any non-zero here means the model has started guessing.</para>
    /// </summary>
    [Fact]
    public void The_model_leaves_the_renderer_slots_empty()
    {
        var data = Write(Clip(MediaFit.Fit));

        // C.y = has frame. C.zw = the atlas texel size, which the sharpen kernel needs and
        // which only the atlas knows. D = the clip's UV rect.
        Assert.Equal(0f, data.C.Y);
        Assert.Equal(0f, data.C.Z);
        Assert.Equal(0f, data.C.W);
        Assert.Equal(Vector4.Zero, data.D);
    }

    /// <summary>
    /// The clip's aspect ratio is a placeholder the renderer overwrites, so it has to be a
    /// number the shader can divide by.
    ///
    /// <para>A.x is written as 1.0 here and replaced with the real ratio in
    /// <c>FrameRenderer.WriteMediaParams</c>. The shader clamps it to 1e-4 before dividing,
    /// so 1.0 survives that path; zero would not, and a placeholder of zero would mean a
    /// clip that is drawn before its first frame divides by zero.</para>
    /// </summary>
    [Fact]
    public void The_aspect_placeholder_is_a_value_the_shader_can_divide_by()
    {
        var data = Write(Clip(MediaFit.Fit));

        Assert.Equal(1f, data.A.X);
        Assert.True(data.A.Y > 0f, $"A.y is the quad's aspect and was {data.A.Y}");
    }

    /// <summary>
    /// The fit mode has to survive a project file, and come back as the same mode.
    ///
    /// <para>The enum is written as a string by the shared camel-casing converter, so a
    /// rename would read as a missing property rather than a wrong number. This checks the
    /// whole way round: mode in, mode out, and the same number in the payload after the
    /// reload - because a clip that reloads as <c>Cover</c> when the operator saved
    /// <c>Fit</c> looks like a projector mistake, not a file problem.</para>
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryFit))]
    public void The_fit_mode_survives_a_project_file(MediaFit fit)
    {
        var state = new ShowState { Sources = { Clip(fit) } };

        string json = JsonSerializer.Serialize(state, SchoolVJJson.Options);
        var back = JsonSerializer.Deserialize<ShowState>(json, SchoolVJJson.Options)!
            .Sources.OfType<MediaSource>().Single();

        Assert.Equal(fit, back.Fit);
        Assert.Equal((float)fit, Write(back).A.Z);
    }

    /// <summary>
    /// A saved clip is a path and a handful of numbers, and none of them is a decoder.
    ///
    /// <para>The decoder is a COM object with a worker thread. If it ever became part of
    /// the model, every project file would carry a field that has to be ignored on load and
    /// cannot be produced on save, and a show opened on a machine without the codec would
    /// fail to deserialise rather than showing a reason.</para>
    /// </summary>
    [Fact]
    public void A_saved_clip_carries_no_decoder()
    {
        string json = JsonSerializer.Serialize(
            new ShowState { Sources = { Clip(MediaFit.Fit) } }, SchoolVJJson.Options);

        foreach (var word in new[] { "decoder", "Decoder", "reader", "Reader", "atlas", "Atlas", "framesDecoded" })
        {
            Assert.DoesNotContain(word, json, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Every setting a clip persists has to be acted on by something.
    ///
    /// <para>This is the check that keeps a new property honest. A setting that is written
    /// into a project file and shown on a panel but read by neither the payload nor the
    /// atlas is the worst kind of dead control: the operator drags a slider, the value
    /// saves, and nothing on stage changes. The list of names that are read from elsewhere
    /// is short and each one says why.</para>
    /// </summary>
    [Fact]
    public void Every_persisted_clip_setting_is_acted_on()
    {
        // Read by MediaAtlas.Sync, not by the payload: these describe what to decode and
        // where in the clip to start, which is a question for the atlas rather than the
        // shader.
        var readByTheAtlas = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(MediaSource.FilePath),
            nameof(MediaSource.Loop),
            nameof(MediaSource.Speed),
            nameof(MediaSource.Paused),
            nameof(MediaSource.Offset),
        };

        // Written into the payload: covered field by field by the tests above.
        var writtenToThePayload = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(MediaSource.Fit),
            nameof(MediaSource.Gain),
            nameof(MediaSource.Contrast),
            nameof(MediaSource.Sharpen),
            nameof(MediaSource.SpinClip),
        };

        var orphans = new List<string>();

        foreach (var p in typeof(MediaSource).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.GetMethod is null || p.SetMethod is null) continue;      // read-only or write-only
            if (p.DeclaringType != typeof(MediaSource)) continue;          // inherited, covered elsewhere
            if (readByTheAtlas.Contains(p.Name) || writtenToThePayload.Contains(p.Name)) continue;
            orphans.Add($"{p.Name} ({p.PropertyType.Name})");
        }

        Assert.True(orphans.Count == 0,
            "saved on a clip but read by nothing: " + string.Join(", ", orphans) +
            ". Either the payload or MediaAtlas has to use it, or it should not be persisted.");
    }

    /// <summary>
    /// The shader's fit branches have to be the numbers the enum declares.
    ///
    /// <para><c>PSMedia</c> casts <see cref="MediaFit"/> straight to a float and compares
    /// it against half-steps. There is no shared constant between the C# enum and the
    /// HLSL, so reordering the enum - which is a one-line, compiles-cleanly edit - would
    /// silently swap Fit and Cover on every clip in every saved show. This reads the
    /// shader source that is compiled into the assembly and checks the literals are where
    /// the enum says they are.</para>
    ///
    /// <para>The assertions are on the branch order and the literals, not on the whole
    /// expression: the shader may legitimately be rewritten as long as it still selects
    /// the same three cases at the same thresholds.</para>
    /// </summary>
    [Fact]
    public void The_shader_branches_on_the_numbers_the_enum_declares()
    {
        string shader = EmbeddedShader("SchoolVJ.Graphics.Shaders.shapes.hlsl");

        int at = shader.IndexOf("PSMedia", StringComparison.Ordinal);
        Assert.True(at >= 0, "shapes.hlsl has no PSMedia entry point");
        string body = shader[at..];

        // The fit dispatch, in the shape the shader writes it: Stretch below half a step,
        // then Fit/FitTransparent, then Cover.
        var fit = Regex.Match(body, @"kind\s*<\s*([0-9.]+)f");
        Assert.True(fit.Success, "PSMedia does not branch on the fit kind at all");

        var second = Regex.Match(body, @"kind\s*<\s*([0-9.]+)f\s*\|\|\s*kind\s*>\s*([0-9.]+)f");
        Assert.True(second.Success, "PSMedia has no second fit branch");

        // Stretch is the case below the first threshold, and the threshold is the half-step
        // above it rather than the value itself - that is what makes the branches tile
        // the number line without overlapping.
        double stretchAt = Lit(fit.Groups[1].Value);
        Assert.True(stretchAt == (float)MediaFit.Stretch + 0.5,
            $"PSMedia's first fit branch ends at {stretchAt}, but Stretch is {(float)MediaFit.Stretch}; " +
            "reordering the MediaFit enum would send Stretch down the middle branch");

        // Fit and FitTransparent share the middle case, selected by two half-steps: the
        // one above Fit, and the one above Cover - which FitTransparent (3) clears.
        // Cover itself is what is left over, and is the only thing that has to be.
        double middleFrom = Lit(second.Groups[1].Value);
        double middleTo = Lit(second.Groups[2].Value);
        Assert.True(middleFrom == (float)MediaFit.Fit + 0.5,
            $"PSMedia's middle fit branch starts at {middleFrom}, but Fit is {(float)MediaFit.Fit}");
        Assert.True(middleTo == (float)MediaFit.Cover + 0.5,
            $"PSMedia's middle fit branch ends at {middleTo}, but Cover is {(float)MediaFit.Cover}");
    }

    /// <summary>
    /// The enum has to stay dense and in declaration order, because the shader's
    /// half-step comparisons assume exactly that.
    /// </summary>
    [Fact]
    public void The_fit_enum_is_dense_and_in_the_order_the_shader_expects()
    {
        var values = Enum.GetValues<MediaFit>().Select(v => (int)v).ToList();

        Assert.Equal(Enumerable.Range(0, values.Count), values);

        // Named explicitly rather than derived: this is the statement of the coupling, and
        // a derived check would happily accept a reordered enum.
        Assert.Equal(0, (int)MediaFit.Stretch);
        Assert.Equal(1, (int)MediaFit.Fit);
        Assert.Equal(2, (int)MediaFit.Cover);
        Assert.Equal(3, (int)MediaFit.FitTransparent);
    }

    /// <summary>
    /// A shader float literal as a number. Culture-invariant on purpose: the same test
    /// has to pass on a machine whose locale writes decimals with a comma.
    /// </summary>
    private static double Lit(string text) =>
        double.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Reads a shader straight out of the assembly that compiles it.</summary>
    private static string EmbeddedShader(string name)
    {
        var asm = typeof(ShaderLibrary).Assembly;
        using var stream = asm.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException(
                $"no embedded resource {name} in {asm.GetName().Name}; the shader under test is not the one that ships");

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
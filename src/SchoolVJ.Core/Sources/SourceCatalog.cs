using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SchoolVJ.Core.Sources;

/// <summary>What the catalog needs in order to offer and build one generator.</summary>
/// <param name="Title">Display name for the operator.</param>
/// <param name="Group">Where it sits in the picker; adjacent entries read as family.</param>
/// <param name="Create">A fresh instance with sensible defaults.</param>
/// <param name="Type">Concrete generator type, used for coverage checks.</param>
public sealed record SourceCatalogEntry(string Title, string Group, Func<SourceNode> Create, Type Type);

/// <summary>
/// The single list of every generator the operator can add.
///
/// It exists because the alternative - one button per generator in the SOURCES
/// panel plus a hand-maintained test row - drifts silently. Thirteen buttons do not
/// fit the panel, and a generator added without a test row ships with no coverage
/// check that its parameters reach the UI at all. Deriving the picker, the coverage
/// test and the shader-compile check from this one table means a new generator
/// cannot be half-wired.
/// </summary>
public static class SourceCatalog
{
    /// <summary>All generators, in the order the picker lists them.</summary>
    public static IReadOnlyList<SourceCatalogEntry> All { get; } = new[]
    {
        // --- flat fills ------------------------------------------------------
        new SourceCatalogEntry("Solid", "Fills", static () => new SolidSource
        {
            Color = { Rgb = new[] { 0.1f, 0.12f, 0.2f } },
        }, typeof(SolidSource)),
        new SourceCatalogEntry("Gradient", "Fills", static () => new GradientSource(), typeof(GradientSource)),

        // --- hard shapes ----------------------------------------------------
        new SourceCatalogEntry("Rectangle", "Shapes", static () => new RectangleSource
        {
            Color = { Rgb = new[] { 1f, 0.6f, 0.1f } },
        }, typeof(RectangleSource)),
        new SourceCatalogEntry("Circle", "Shapes", static () => new CircleSource
        {
            Color = { Rgb = new[] { 0.3f, 0.7f, 1f } },
        }, typeof(CircleSource)),
        new SourceCatalogEntry("Polygon", "Shapes", static () => new PolygonSource
        {
            Color = { Rgb = new[] { 0.9f, 0.3f, 1f } },
        }, typeof(PolygonSource)),
        new SourceCatalogEntry("Grid", "Shapes", static () => new GridSource
        {
            Color = { Rgb = new[] { 0.2f, 0.9f, 0.7f } },
        }, typeof(GridSource)),
        new SourceCatalogEntry("Line", "Shapes", static () => new LineSource
        {
            Color = { Rgb = new[] { 1f, 1f, 1f } },
        }, typeof(LineSource)),

        // --- light ----------------------------------------------------------
        new SourceCatalogEntry("Beam", "Light", static () => new BeamSource(), typeof(BeamSource)),

        // --- fields ---------------------------------------------------------
        new SourceCatalogEntry("Spiral", "Fields", static () => new SpiralSource
        {
            Color = { Rgb = new[] { 1f, 0.35f, 0.8f } },
        }, typeof(SpiralSource)),
        new SourceCatalogEntry("Tunnel", "Fields", static () => new TunnelSource
        {
            Color = { Rgb = new[] { 0.4f, 0.8f, 1f } },
        }, typeof(TunnelSource)),
        new SourceCatalogEntry("Wave", "Fields", static () => new WaveSource
        {
            Color = { Rgb = new[] { 0.4f, 1f, 0.9f } },
        }, typeof(WaveSource)),
        new SourceCatalogEntry("Noise", "Fields", static () => new NoiseSource
        {
            Color = { Rgb = new[] { 0.5f, 0.6f, 1f } },
        }, typeof(NoiseSource)),
        new SourceCatalogEntry("Plasma", "Fields", static () => new PlasmaSource
        {
            Color = { Rgb = new[] { 0.8f, 0.4f, 1f } },
        }, typeof(PlasmaSource)),

        // --- clips ------------------------------------------------------------
        // No default colour and no default file. White is the honest default for
        // imagery, and a source with no file is a legal state that draws nothing
        // until the operator picks one - which is exactly the state a freshly added
        // clip should be in, so that Add does not silently load something.
        new SourceCatalogEntry("Clip", "Clips", static () => new MediaSource(), typeof(MediaSource)),
    };

    /// <summary>Distinct group names in catalog order, for the picker's sections.</summary>
    public static IReadOnlyList<string> Groups { get; } =
        All.Select(e => e.Group).Distinct().ToList();

    /// <summary>Distinct ShaderKind values the catalog needs compiled.</summary>
    public static IReadOnlyList<ShaderKind> Shaders { get; } =
        All.Select(e => ((SourceNode)e.Create()).Shader).Distinct().ToList();

    /// <summary>
    /// Every generator that carries a [JsonDerivedType] discriminator.
    ///
    /// Derived from the attribute rather than from <see cref="All"/>, and then
    /// cross-checked against it, because a generator can only be deserialised if
    /// both are true. A source class that is not registered loads but will not
    /// round-trip through a project file, which is the kind of defect that only
    /// shows up in someone else's saved show.
    /// </summary>
    public static IReadOnlyList<Type> SerializableTypes { get; } =
        typeof(SourceNode).GetCustomAttributes<JsonDerivedTypeAttribute>()
            .Select(a => a.DerivedType)
            .ToList();

    /// <summary>
    /// Round-trips a generator through JSON using the same options the project
    /// file uses, and the same declared type the project file uses.
    ///
    /// The declared type is the whole trick. <c>JsonSerializer.Serialize(node,
    /// node.GetType(), ...)</c> writes no discriminator, because the polymorphism
    /// attributes live on <see cref="SourceNode"/> and serialising a concrete type
    /// tells the writer there is nothing to disambiguate. Reading that back as a
    /// <see cref="SourceNode"/> then throws. A project file never hits this,
    /// because <c>ShowState.Sources</c> is declared as <c>List&lt;SourceNode&gt;</c>
    /// and the writer dispatches on that. Passing <c>typeof(SourceNode)</c> here
    /// reproduces the real path, so this helper is a genuine check of whether the
    /// generator is saveable rather than a check of a shape nothing writes.
    /// </summary>
    public static SourceNode RoundTrip(SourceNode node)
    {
        string json = JsonSerializer.Serialize(node, typeof(SourceNode), SchoolVJJson.Options);
        return (SourceNode)JsonSerializer.Deserialize(json, typeof(SourceNode), SchoolVJJson.Options)!;
    }
}
using System.Reflection;
using SchoolVJ.Core;
using Vortice.Direct3D11;
using Blob = Vortice.Direct3D.Blob;
using D3DCompiler = Vortice.D3DCompiler.Compiler;

namespace SchoolVJ.Graphics;

/// <summary>Raised when an embedded HLSL generator fails to compile or link.</summary>
public sealed class ShaderCompilationException : InvalidOperationException
{
    public ShaderCompilationException(string what, Blob? errors = null)
        : base("SchoolVJ shader problem: " + what + "." +
               (errors is null ? string.Empty : Environment.NewLine + errors.AsString()))
    {
    }
}

/// <summary>
/// Compiles the embedded HLSL at runtime with d3dcompiler_47. No Visual Studio
/// Effects, no fxc, no precompiled shader blobs in the repository - the whole
/// project builds with nothing but the .NET SDK.
/// </summary>
public sealed class ShaderLibrary : IDisposable
{
    public const string VertexProfile = "vs_5_0";
    public const string PixelProfile = "ps_5_0";
    private const string VertexEntry = "VSQuad";

    /// <summary>Effects use their own vertex stage (a full-screen quad) and pixel stage.</summary>
    private const string EffectVertexEntry = "VSFullscreen";
    private const string EffectPixelEntry = "PSEffect";

    /// <summary>Cache key for the single effect program.</summary>
    public const string EffectProgramName = "Effect";

    /// <summary>The output pass uses its own vertex stage, as the effects do.</summary>
    private const string OutputVertexEntry = "VSFullscreen";

    /// <summary>Cache key for the single projection-mapping program.</summary>
    public const string OutputProgramName = "Output";

    /// <summary>All generators live in one translation unit, concatenated once.</summary>
    private static readonly string ShapeSource =
        LoadResource("SchoolVJ.Graphics.Shaders.common.hlsl") + "\n" +
        LoadResource("SchoolVJ.Graphics.Shaders.shapes.hlsl");

    /// <summary>
    /// Effects are a second translation unit because they need a different vertex
    /// entry point. common.hlsl is prepended rather than #included because
    /// d3dcompiler is handed a single string and there is no include resolver here.
    /// </summary>
    private static readonly string EffectSource =
        LoadResource("SchoolVJ.Graphics.Shaders.common.hlsl") + "\n" +
        LoadResource("SchoolVJ.Graphics.Shaders.effects.hlsl");

    /// <summary>
    /// Projection mapping is a third translation unit for the same reason effects are a
    /// second one: its vertex stage is a full-screen quad, and sharing a translation unit
    /// with the generators would mean one broken generator could take the output pass
    /// down with it. They are compiled independently and cached separately, so the two
    /// failure modes stay separate too.
    /// </summary>
    private static readonly string OutputSource =
        LoadResource("SchoolVJ.Graphics.Shaders.common.hlsl") + "\n" +
        LoadResource("SchoolVJ.Graphics.Shaders.output.hlsl");

    private readonly ID3D11Device _device;
    private readonly Dictionary<string, CompiledShader> _cache = new();

    public ShaderLibrary(ID3D11Device device)
    {
        _device = device;
    }

    /// <summary>Resolves one generator program (vertex + pixel pair).</summary>
    public CompiledShader Get(ShaderKind kind) => Get(kind.ToString());

    /// <summary>
    /// The single program every per-layer effect runs on. Kept separate from
    /// <see cref="Get(ShaderKind)"/> so adding a generator shader cannot disturb
    /// the effect path, and so the effect vertex stage is only compiled when an
    /// effect actually exists.
    /// </summary>
    public CompiledShader GetEffect()
    {
        if (_cache.TryGetValue(EffectProgramName, out var cached)) return cached;
        var compiled = Compile(EffectSource, "effects.hlsl", EffectVertexEntry, EffectPixelEntry);
        _cache[EffectProgramName] = compiled;
        return compiled;
    }

    /// <summary>
    /// The single program the projection-mapping output pass runs on, compiled only
    /// when an output actually asks for a warp, a mask or a calibration grid. A show
    /// that never maps anything never compiles it - which is the point, since it keeps
    /// the ordinary path free of both the pass and the shader.
    /// </summary>
    public CompiledShader GetOutput()
    {
        if (_cache.TryGetValue(OutputProgramName, out var cached)) return cached;
        var compiled = Compile(OutputSource, "output.hlsl", OutputVertexEntry, "PSOutput");
        _cache[OutputProgramName] = compiled;
        return compiled;
    }

    public CompiledShader Get(string name)
    {
        if (_cache.TryGetValue(name, out var cached)) return cached;
        var compiled = Compile(ShapeSource, "shapes.hlsl", VertexEntry, "PS" + name);
        _cache[name] = compiled;
        return compiled;
    }

    private CompiledShader Compile(string source, string fileName, string vsEntry, string psEntry)
    {
        var vsResult = D3DCompiler.Compile(source, vsEntry, fileName, VertexProfile, out Blob vsBlob, out Blob vsErr);
        if (vsResult.Failure) throw new ShaderCompilationException($"vertex shader '{vsEntry}' ({fileName})", vsErr);

        var psResult = D3DCompiler.Compile(source, psEntry, fileName, PixelProfile, out Blob psBlob, out Blob psErr);
        if (psResult.Failure) throw new ShaderCompilationException($"pixel shader '{psEntry}' ({fileName})", psErr);

        using (vsBlob)
        using (psBlob)
        {
            var vshader = _device.CreateVertexShader(vsBlob);
            var pshader = _device.CreatePixelShader(psBlob);
            return new CompiledShader(vshader, pshader, psEntry);
        }
    }

    private static string LoadResource(string name)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded shader '{name}' not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public void Dispose()
    {
        foreach (var s in _cache.Values) s.Dispose();
        _cache.Clear();
    }
}

public sealed class CompiledShader : IDisposable
{
    public ID3D11VertexShader Vertex { get; }
    public ID3D11PixelShader Pixel { get; }
    public string Name { get; }

    public CompiledShader(ID3D11VertexShader vs, ID3D11PixelShader ps, string name)
    {
        Vertex = vs; Pixel = ps; Name = name;
    }

    public void Dispose()
    {
        Vertex?.Dispose();
        Pixel?.Dispose();
    }
}

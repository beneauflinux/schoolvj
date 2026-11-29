using SchoolVJ.Core;
using SchoolVJ.Core.Sources;
using SchoolVJ.Graphics.Media;
using System.Numerics;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Device = Vortice.Direct3D11.ID3D11Device;
using D3DTex = Vortice.Direct3D11.ID3D11Texture2D;
using RTV = Vortice.Direct3D11.ID3D11RenderTargetView;
using BlendState = Vortice.Direct3D11.ID3D11BlendState;
using GpuFormat = Vortice.DXGI.Format;

namespace SchoolVJ.Graphics;

/// <summary>An off-screen target that owns its texture and view.</summary>
public sealed class RenderTarget : IDisposable
{
    public D3DTex Texture { get; private set; } = null!;
    public RTV View { get; private set; } = null!;
    public int Width { get; private set; }
    public int Height { get; private set; }
    public Format Format { get; private set; }

    public RenderTarget(Device device, int width, int height, Format format)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        Format = format;
        var desc = new Texture2DDescription
        {
            Width = (uint)Width,
            Height = (uint)Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        };
        Texture = device.CreateTexture2D(desc);
        View = device.CreateRenderTargetView(Texture, null);
    }

    /// <summary>Reallocates if the size or format changed. Returns true when reallocated.</summary>
    public bool Resize(Device device, int width, int height, Format format)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (Width == width && Height == height && Format == format) return false;

        View.Dispose();
        Texture.Dispose();
        Width = width; Height = height; Format = format;
        var desc = new Texture2DDescription
        {
            Width = (uint)Width, Height = (uint)Height,
            MipLevels = 1, ArraySize = 1, Format = format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        };
        Texture = device.CreateTexture2D(desc);
        View = device.CreateRenderTargetView(Texture, null);
        return true;
    }

    public void Dispose()
    {
        View.Dispose();
        Texture.Dispose();
    }
}

/// <summary>One draw batch: a shader plus a blend mode, with its instance list.</summary>
internal sealed class DrawBatch
{
    public ShaderKind Shader;
    public BlendMode Blend;
    public readonly List<InstanceData> Instances = new();
}

/// <summary>
/// Immediate-mode batcher for generator draws.
///
/// Every queued generator is one column of a shared float4 texture, and a whole
/// output is submitted with one DrawInstanced per (shader, blend) pair;
/// <c>SV_InstanceID</c> does the indexing. Only the instance data crosses the bus -
/// no input layout, no vertex buffer, no per-draw constant buffers, no texture
/// binds, no pipeline changes beyond the blend state.
/// </summary>
public sealed class FrameRenderer : IDisposable
{
    /// <summary>float4 fields per instance. Mirrors <see cref="InstanceData.Size"/>.</summary>
    public const int InstanceRows = InstanceData.Size / 16;

    /// <summary>Generators per frame, across every output.</summary>
    public const int MaxInstances = 2048;

    private readonly GraphicsDevice _gfx;
    private readonly ShaderLibrary _shaders;
    private readonly D3DTex _instanceTexture;
    private readonly Vortice.Direct3D11.ID3D11ShaderResourceView _instanceView;
    private readonly BlendState[] _blendStates;
    private readonly Vortice.Direct3D11.ID3D11SamplerState? _samplerState;
    private readonly Vortice.Direct3D11.ID3D11RasterizerState _rasterizerState;
    private readonly Vortice.Direct3D11.ID3D11DepthStencilState _depthState;

    private readonly List<DrawBatch> _batches = new();
    private readonly InstanceData[] _uploadBuffer = new InstanceData[MaxInstances];

    /// <summary>
    /// The shared per-layer target. A layer with no effects is never drawn here -
    /// it goes straight to the output - so this is allocated only once something
    /// actually needs an offscreen pass.
    /// </summary>
    public RenderTarget? Scratch { get; private set; }

    /// <summary>
    /// Second half of the effect chain's ping-pong. A layer is drawn into
    /// <see cref="Scratch"/>, then each effect reads one target and writes the
    /// other, so a chain of any length needs exactly two.
    /// </summary>
    private RenderTarget? _scratchB;

    private ID3D11ShaderResourceView? _outputSourceView;
    private ID3D11ShaderResourceView? _scratchAView;
    private ID3D11ShaderResourceView? _scratchBView;
    private (int Width, int Height, Format Format) _scratchViewKey;

    /// <summary>Blend state with blending off, for passes that overwrite their target.</summary>
    private BlendState? _overwriteState;

    private readonly Dictionary<string, HistorySlot> _history = new(StringComparer.Ordinal);

    /// <summary>History keys used since the last <see cref="PruneHistory"/>.</summary>
    private readonly HashSet<string> _historyTouched = new(StringComparer.Ordinal);

    /// <summary>Reused so a per-frame effect chain allocates nothing.</summary>
    private readonly List<LayerEffect> _activeEffects = new();

    /// <summary>
    /// A layer's previous frame, kept only for the layers that actually need it.
    /// Keyed by layer id *and* resolution: the preview renders at a different size
    /// from the projector, and one shared texture would resize every frame.
    /// </summary>
    private sealed class HistorySlot : IDisposable
    {
        public RenderTarget Target = null!;
        public ID3D11ShaderResourceView? View;

        public void Dispose() { View?.Dispose(); Target?.Dispose(); }
    }

    public ShaderLibrary Shaders => _shaders;

    /// <summary>
    /// Every clip's current frame, side by side. Created on first use rather than in the
    /// constructor, so a show with no clips in it never allocates a texture - and a show
    /// that never touches media does not need Media Foundation started at all.
    /// </summary>
    private MediaAtlas? _mediaAtlas;

    /// <summary>
    /// Fills in the parts of a clip layer's instance the model cannot know.
    ///
    /// <para><see cref="SourceNode.WriteInstance"/> writes everything the show decides:
    /// quad, transform, colour, gain, contrast, sharpen. It cannot write the clip's
    /// rectangle in the atlas, because that depends on which other clips are on stage and
    /// on the frame that has just been decoded. So this runs immediately afterwards and
    /// writes the rest — the same split the effect chain already uses, where the renderer
    /// writes the texel size into the payload after the model has filled in the rest.</para>
    ///
    /// <para>Also the only thing that uploads a decoded frame, and the only thing that
    /// decides whether the clip has a frame at all: a clip still opening writes
    /// <c>C.y = 0</c> and the shader draws nothing, rather than showing whatever the atlas
    /// held for a different clip.</para>
    ///
    /// <para>Never blocks. A decode that has not finished is simply not there yet, which is
    /// why this answers a question rather than a picture: the caller is told "no frame"
    /// and the shader draws nothing, instead of being handed a payload describing a clip
    /// that has not opened.</para>
    /// </summary>
    /// <returns>true when a decoded frame is uploaded and the payload describes it.</returns>
    public bool WriteMediaParams(MediaSource source, ref InstanceData data, in FrameContext frame)
    {
        _mediaAtlas ??= new MediaAtlas(_gfx.Device);

        bool ready = _mediaAtlas.Sync(source, frame, out var rect, out double clipAspect);

        // A.x: the clip's own aspect ratio, which only exists once a frame has decoded.
        // 1.0 means "not known", and the shader's fit maths divides by it behind a clamp
        // so a not-yet-decoded clip cannot produce a NaN that poisons the quad.
        data.A = new Vector4((float)clipAspect, frame.Aspect, (float)source.Fit, 1f);

        // C.y: whether there is a decoded frame. C.zw: one texel, so the sharpen kernel
        // knows how far to step without the shader having to know the atlas size.
        data.C = new Vector4(data.C.X, ready ? 1f : 0f, 1f / _mediaAtlas.Size, 1f / _mediaAtlas.Size);

        // D: the clip's rectangle. A zero rect when there is nothing to draw is
        // deliberate - sampling a degenerate rectangle would still read a texel and the
        // clip would show a one-pixel smear of an unrelated frame.
        data.D = ready ? rect : default;

        return ready;
    }

    /// <summary>Why a clip is not showing, for the operator's panel and the log.</summary>
    public string? DescribeClip(MediaSource source) => _mediaAtlas?.Describe(source) ?? "not opened yet";

    /// <summary>The media atlas, or null if no clip has been drawn yet.</summary>
    public MediaAtlas? Media => _mediaAtlas;

    /// <summary>
    /// Releases clips the show has stopped using and says nothing else. Called where
    /// <see cref="PruneHistory"/> is, at the end of a rendered frame.
    /// </summary>
    public void PruneMedia(ulong currentFrame) => _mediaAtlas?.Prune(currentFrame);

    public FrameRenderer(GraphicsDevice gfx)
    {
        _gfx = gfx;
        _shaders = new ShaderLibrary(gfx.Device);

        // One ROW per instance, one column per float4 of the payload, so field r
        // of instance i is texel (r, i).
        //
        // The column-per-instance layout is the intuitive one and it cannot be
        // uploaded. UpdateSubresource copies row-major: one source row lands in one
        // destination row, and the source rows have to be contiguous. A
        // column-per-instance texture would need the payload interleaved
        // field-major (all instances' Rect, then all their Xform, ...) while the
        // source array is instance-major, so there is no srcRowPitch that fills it
        // correctly - the copy is either transposed or out of bounds, and D3D11
        // reports neither. Keeping the array instance-major and the texture
        // row-per-instance makes the upload a straight memcpy with no CPU cost.
        _instanceTexture = gfx.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = InstanceRows,
            Height = MaxInstances,
            MipLevels = 1,
            ArraySize = 1,
            Format = GpuFormat.R32G32B32A32_Float,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        });
        _instanceView = gfx.Device.CreateShaderResourceView(_instanceTexture, null);

        _blendStates = new BlendState[Enum.GetValues<BlendMode>().Length];
        foreach (var mode in Enum.GetValues<BlendMode>())
            _blendStates[(int)mode] = CreateBlendState(gfx.Device, mode);

        _samplerState = gfx.Device.CreateSamplerState(SamplerDescription.LinearClamp);

        // Blending off. The effect chain's passes write a full-screen quad that
        // replaces their target completely; leaving the layer's blend state on
        // would blend the transparent background of one pass into the next.
        var overwrite = new BlendDescription { IndependentBlendEnable = false };
        overwrite.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = false,
            SourceBlend = Blend.One,
            DestinationBlend = Blend.Zero,
            BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.One,
            DestinationBlendAlpha = Blend.Zero,
            BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All,
        };
        _overwriteState = gfx.Device.CreateBlendState(overwrite);

        // D3D11, unlike D3D9, has no default state objects. With no rasterizer
        // state bound, every DrawInstanced is silently discarded and the output
        // stays at whatever the clear left - which looks exactly like a broken
        // shader. There is no depth buffer in this renderer, so depth testing
        // stays off and only the state object is there to satisfy the pipeline.
        _rasterizerState = gfx.Device.CreateRasterizerState(new RasterizerDescription
        {
            FillMode = FillMode.Solid,
            CullMode = CullMode.None,
            FrontCounterClockwise = false,
            DepthClipEnable = true,
            ScissorEnable = false,
            MultisampleEnable = false,
        });
        _depthState = gfx.Device.CreateDepthStencilState(DepthStencilDescription.Default);
    }

    /// <summary>
    /// Blend state per mode. All shaders output premultiplied alpha, so the fixed
    /// function blend is all that is needed for these modes - no extra pass.
    /// </summary>
    private static BlendState CreateBlendState(Device device, BlendMode mode)
    {
        // Every generator shader writes premultiplied alpha, so the fixed-function
        // blender alone implements all of these modes - no extra full-screen pass.
        var rt = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            SourceBlend = Blend.One,                      // premultiplied source
            DestinationBlend = Blend.InverseSourceAlpha,  // "over"
            BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.One,
            DestinationBlendAlpha = Blend.InverseSourceAlpha,
            BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All,
        };

        switch (mode)
        {
            case BlendMode.Normal:
                break;
            case BlendMode.Add:
                rt.DestinationBlend = Blend.One;
                rt.DestinationBlendAlpha = Blend.One;
                break;
            case BlendMode.Multiply:
                // src * dst  (dst * premultiplied src)
                rt.SourceBlend = Blend.DestinationColor;
                rt.DestinationBlend = Blend.Zero;
                break;
            case BlendMode.Screen:
                // dst + src * (1 - dst)
                rt.SourceBlend = Blend.One;
                rt.DestinationBlend = Blend.InverseDestinationColor;
                rt.DestinationBlendAlpha = Blend.One;
                break;
            case BlendMode.Overlay:
                // dst * (1 + src): DEST_COLOR/ONE, the usual fixed-function
                // stand-in for the true overlay curve. Exact overlay
                // (2*src*dst below the midpoint, 1-2*(1-src)*(1-dst) above) is
                // not expressible here, because the destination term can only
                // be scaled by destination components - it cannot pick up src.
                //
                // The alpha slots deliberately stay on ONE/ONE rather than
                // tracking the colour formula. D3D11 accepts only the
                // alpha-bearing factors in SourceBlendAlpha/DestinationBlendAlpha
                // - ZERO, ONE, SRC_ALPHA, INV_SRC_ALPHA, DEST_ALPHA,
                // INV_DEST_ALPHA, SRC_ALPHA_SAT, BLEND_FACTOR and its inverse -
                // and returns E_INVALIDARG for every colour factor. So
                // DestinationColor is legal on the colour blend here but
                // rejected on the alpha blend; measured, not assumed.
                rt.SourceBlend = Blend.DestinationColor;
                rt.DestinationBlend = Blend.One;
                rt.DestinationBlendAlpha = Blend.One;
                break;
            case BlendMode.Lighten:
                rt.SourceBlend = Blend.One;
                rt.DestinationBlend = Blend.One;
                rt.BlendOperation = BlendOperation.Max;
                rt.DestinationBlendAlpha = Blend.One;
                break;
            case BlendMode.Darken:
                rt.SourceBlend = Blend.One;
                rt.DestinationBlend = Blend.One;
                rt.BlendOperation = BlendOperation.Min;
                rt.DestinationBlendAlpha = Blend.One;
                break;
        }

        var d = new BlendDescription { IndependentBlendEnable = false };
        d.RenderTarget[0] = rt;
        return device.CreateBlendState(d);
    }

    /// <summary>Clears the output target and resets batching.</summary>
    public void BeginOutput(RenderTarget target, float blackLevel = 0f)
    {
        var ctx = _gfx.Context;
        ctx.RSSetState(_rasterizerState);
        ctx.OMSetDepthStencilState(_depthState, 0);
        // A D3D11 viewport defaults to zero size, so this must be set per target
        // or nothing rasterizes.
        ctx.RSSetViewport(0f, 0f, target.Width, target.Height, 0f, 1f);
        ctx.OMSetRenderTargets(1, new[] { target.View }, null);
        var c = new Vortice.Mathematics.Color4(blackLevel, blackLevel, blackLevel, 1f);
        ctx.ClearRenderTargetView(target.View, c);
        _batches.Clear();
    }

    /// <summary>The shared per-layer target. Reused for every layer of every output.</summary>
    public void EnsureScratch(int width, int height, Format format)
    {
        Scratch ??= new RenderTarget(_gfx.Device, width, height, format);
        Scratch.Resize(_gfx.Device, width, height, format);

        _scratchB ??= new RenderTarget(_gfx.Device, width, height, format);
        _scratchB.Resize(_gfx.Device, width, height, format);

        // The shader samples these, and a view is bound to a specific resource -
        // after a resize the old view still points at the freed texture, so the
        // views have to be rebuilt whenever the size changes. Resizing the preview
        // every frame is cheap precisely because this is the only thing that has to
        // be thrown away.
        var key = (width, height, format);
        if (_scratchViewKey == key && _scratchAView is not null && _scratchBView is not null) return;
        _scratchViewKey = key;

        _scratchAView?.Dispose();
        _scratchBView?.Dispose();
        _scratchAView = _gfx.Device.CreateShaderResourceView(Scratch.Texture, null);
        _scratchBView = _gfx.Device.CreateShaderResourceView(_scratchB.Texture, null);
    }

    /// <summary>
    /// Drops the previous frame of every layer that has not asked for it recently.
    /// Feedback is the only consumer, so without this a deleted layer's history
    /// texture would sit at full output resolution for the rest of the session.
    /// </summary>
    public void PruneHistory()
    {
        if (_history.Count == 0) return;
        var stale = new List<string>();
        foreach (var kv in _history)
        {
            if (!_historyTouched.Contains(kv.Key)) stale.Add(kv.Key);
        }
        foreach (var key in stale)
        {
            _history[key].Dispose();
            _history.Remove(key);
        }
        _historyTouched.Clear();
    }

    /// <summary>Queues one generator draw.</summary>
    public void Queue(ShaderKind shader, in InstanceData data) => Queue(shader, BlendMode.Normal, data);

    public void Queue(ShaderKind shader, BlendMode blend, in InstanceData data)
    {
        DrawBatch? batch = null;
        foreach (var b in _batches)
        {
            if (b.Shader == shader && b.Blend == blend) { batch = b; break; }
        }
        batch ??= AddBatch(shader, blend);

        if (batch.Instances.Count >= MaxInstances) return;
        batch.Instances.Add(data);
    }

    private DrawBatch AddBatch(ShaderKind shader, BlendMode blend)
    {
        var b = new DrawBatch { Shader = shader, Blend = blend };
        _batches.Add(b);
        return b;
    }

    /// <summary>Submits all queued draws to <paramref name="target"/>.</summary>
    public void Flush(RenderTarget target)
    {
        if (_batches.Count == 0) return;
        var ctx = _gfx.Context;

        ctx.RSSetState(_rasterizerState);
        ctx.OMSetDepthStencilState(_depthState, 0);
        ctx.RSSetViewport(0f, 0f, target.Width, target.Height, 0f, 1f);
        ctx.OMSetRenderTargets(1, new[] { target.View }, null);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        ctx.VSSetShaderResource(0, _instanceView);

        // t1 is the media atlas. Bound here rather than inside the media batch so the
        // binding is true for every draw in the flush - D3D11 keeps a pipeline's bindings
        // between draws, so setting it once and relying on "nothing else touched t1" is a
        // way to get a stale atlas the first time an effect chain runs in between.
        //
        // Only bound when it exists. A flush with no clip in it has no media shader to
        // run, so t1 holds whatever it held - and the alternative, a 4 MB atlas allocated
        // for every show whether it plays video or not, is the more expensive way of
        // making that safe.
        if (_mediaAtlas?.View is { } atlas) ctx.PSSetShaderResource(1, atlas);

        if (_samplerState != null) ctx.PSSetSamplers(0, new[] { _samplerState });

        foreach (var batch in _batches)
        {
            if (batch.Instances.Count == 0) continue;
            var program = _shaders.Get(batch.Shader);

            ctx.VSSetShader(program.Vertex);
            ctx.PSSetShader(program.Pixel);
            ctx.OMSetBlendState(_blendStates[(int)batch.Blend]);

            // Split if the batch exceeds the texture capacity.
            int offset = 0;
            while (offset < batch.Instances.Count)
            {
                int count = Math.Min(MaxInstances, batch.Instances.Count - offset);
                batch.Instances.CopyTo(offset, _uploadBuffer, 0, count);
                Upload(_uploadBuffer, count);
                ctx.DrawInstanced(4, (uint)count, 0, 0);
                offset += count;
            }
        }

        _batches.Clear();
    }

    /// <summary>
    /// Writes <paramref name="count"/> instances into the top rows of the instance
    /// texture, one instance per row. Only the used region is touched, so the cost
    /// scales with the number of generators that are actually on stage.
    /// </summary>
    /// <remarks>
    /// Because the texture is row-per-instance, the destination region is
    /// <c>count</c> rows of <see cref="InstanceRows"/> texels and the source row
    /// pitch is exactly one <see cref="InstanceData"/>. Both numbers are fixed by
    /// the layout, not by <paramref name="count"/> - which is what makes this a
    /// straight copy of the first <c>count * InstanceData.Size</c> bytes.
    /// </remarks>
    private void Upload(InstanceData[] data, int count)
    {
        var region = new Vortice.Mathematics.Box
        {
            Left = 0,
            Top = 0,
            Front = 0,
            Right = InstanceRows,
            Bottom = count,
            Back = 1,
        };

        var ctx = _gfx.Context;
        unsafe
        {
            fixed (InstanceData* src = data)
            {
                ctx.UpdateSubresource(
                    _instanceTexture, 0, region,
                    (IntPtr)src,
                    (uint)InstanceData.Size,   // source row pitch: one instance
                    0);                        // source depth pitch (unused for 2D)
            }
        }
    }

    // -----------------------------------------------------------------------
    // Per-layer effect chain
    // -----------------------------------------------------------------------

    /// <summary>
    /// The final pass of a chain: sample the layer and change nothing.
    ///
    /// The chain writes offscreen and this composites, rather than the last effect
    /// writing straight into the output. That costs one extra full-screen draw and
    /// buys two things: the layer's blend state is applied in exactly one place,
    /// and the finished layer exists as a texture, which is what the next frame's
    /// feedback pass samples.
    /// </summary>
    private const uint FxPassthrough = 14u;

    /// <summary>
    /// Submits one layer, through its effect chain if it has one.
    ///
    /// This is the whole per-layer route, and both the engine and the render probe
    /// go through it. It used to be an if/else the two of them each wrote out, and
    /// they drifted: the probe drew a chain without the scratch target the engine
    /// allocates first, so the first show with an effect in it threw from the probe
    /// while the app ran fine. One method cannot drift from itself.
    ///
    /// The scratch target is sized here rather than by the caller. It only has to
    /// exist when a chain runs, and making it the caller's job is what let a caller
    /// forget: the failure mode was an exception in the middle of a frame.
    /// </summary>
    public void DrawLayer(
        RenderTarget output,
        ShaderKind generatorShader,
        in InstanceData generator,
        Layer layer,
        in FrameContext frame)
    {
        if (!layer.NeedsEffectChain)
        {
            Queue(generatorShader, layer.Blend, generator);
            return;
        }

        EnsureScratch(output.Width, output.Height, output.Format);

        // Effects composite in layer order, so anything batched ahead of this layer
        // has to be submitted before the chain runs - otherwise a fast-path layer
        // below an effected one would land on top of it.
        Flush(output);
        DrawEffectedLayer(output, generatorShader, generator, layer, frame);
    }

    /// <summary>
    /// Applies an output's projection geometry: samples the composited target through
    /// the inverse of its corner pin, applies its mask, and draws its calibration grid.
    /// </summary>
    /// <remarks>
    /// <para><b>Why this replaces the copy instead of being layered on it.</b> It reads
    /// the composited target and writes the swap chain back buffer, which is the same
    /// pair the plain <c>CopyResource</c> used. Running it as an extra pass after a copy
    /// would cost a second full-resolution write and leave the copy as dead weight on
    /// every mapped frame.</para>
    ///
    /// <para><b>Why the caller decides.</b> The engine checks
    /// <see cref="OutputGeometry.IsPlainCopy"/> and takes the raw copy when it is true,
    /// so this method is only ever called for an output that genuinely needs the pass.
    /// Deciding inside here instead would need the flag as an argument and would allow a
    /// caller to pay for the pass and get nothing for it.</para>
    ///
    /// <para><b>Why every piece of state is bound.</b> D3D11 has no default state
    /// objects, so a rasterizer state, a depth state and a viewport all have to be set
    /// before a draw or it is silently discarded - a missing rasterizer state is not an
    /// error, it is an empty target. The batched layer path binds them in
    /// <see cref="Flush"/>; this method is a separate draw outside any batch and so has
    /// to bind them for itself.</para>
    ///
    /// <para><b>Why the sampler is set here.</b> The last thing that ran may have left
    /// no sampler bound at all - the plain-copy path runs no pixel shader - and a
    /// sample from an unbound sampler reads zero. The effect chain sets it for the same
    /// reason, independently.</para>
    /// </remarks>
    public void DrawOutput(RenderTarget composited, ID3D11RenderTargetView destination, int width, int height, OutputGeometry geometry, in FrameContext frame)
    {
        var ctx = _gfx.Context;
        int w = width;
        int h = height;
        if (w <= 0 || h <= 0) return;

        var program = _shaders.GetOutput();

        // Instance 0 carries the geometry. The output pass reads a single row, and
        // ReadInstance(0u) in its vertex stage is what makes that row the only one.
        _uploadBuffer[0] = default;
        geometry.WriteInstance(ref _uploadBuffer[0], w, h, frame.Aspect);
        Upload(_uploadBuffer, 1);

        ctx.RSSetState(_rasterizerState);
        ctx.OMSetDepthStencilState(_depthState, 0);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        ctx.RSSetViewport(0f, 0f, w, h, 0f, 1f);
        ctx.VSSetShaderResource(0, _instanceView);

        ctx.VSSetShader(program.Vertex);
        ctx.PSSetShader(program.Pixel);
        if (_samplerState is not null) ctx.PSSetSamplers(0, new[] { _samplerState });

        // Overwrite rather than blend: the pass writes every pixel of the back buffer,
        // with black where the mask and the warp exclude it, so there is nothing behind
        // it to blend with. Leaving the previous frame's blend state on would accumulate
        // the grid and the content into each other over successive frames.
        ctx.OMSetBlendState(_overwriteState!);

        // The composited target is still the bound render target: RenderLayers drew into
        // it and nothing has released it. D3D11 resolves that conflict by *unbinding*
        // the resource from any shader slot that also references it, and a sample from
        // an unbound slot reads zero - with no error, and with the debug layer usually
        // absent. Binding it as t1 first would therefore be undone by the next line, and
        // the output would come back black while every check reported success.
        //
        // Nothing is rendered between here and the rebind, so the target is simply
        // released. The effect chain never hits this because it reads one scratch target
        // and writes another, and the plain-copy path never samples anything.
        ctx.OMSetRenderTargets(0, Array.Empty<ID3D11RenderTargetView>(), null);

        _outputSourceView?.Dispose();
        _outputSourceView = _gfx.Device.CreateShaderResourceView(composited.Texture, null);
        ctx.PSSetShaderResource(1, _outputSourceView);

        ctx.OMSetRenderTargets(1, new[] { destination }, null);
        ctx.DrawInstanced(4, 1, 0, 0);
    }

    /// <summary>
    /// Draws one layer with its GPU effect chain into <paramref name="output"/>.
    ///
    /// A layer with no enabled effects falls straight back to the batched queue,
    /// so the caller may route every layer through here without giving up the fast
    /// path. <see cref="DrawLayer"/> is the entry point; this is the chain itself.
    /// </summary>
    public void DrawEffectedLayer(
        RenderTarget output,
        ShaderKind generatorShader,
        in InstanceData generator,
        Layer layer,
        in FrameContext frame)
    {
        var scratchA = Scratch
            ?? throw new InvalidOperationException(
                "EnsureScratch must be called before an effect chain is drawn.");
        var scratchB = _scratchB!;

        _activeEffects.Clear();
        foreach (var e in layer.Effects)
        {
            if (e.Enabled) _activeEffects.Add(e);
        }
        if (_activeEffects.Count == 0)
        {
            Queue(generatorShader, layer.Blend, generator);
            return;
        }

        var ctx = _gfx.Context;
        int w = output.Width;
        int h = output.Height;

        ctx.RSSetState(_rasterizerState);
        ctx.OMSetDepthStencilState(_depthState, 0);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        ctx.RSSetViewport(0f, 0f, w, h, 0f, 1f);
        ctx.VSSetShaderResource(0, _instanceView);

        // Step 1 below draws the *generator*, so a clip layer needs the media atlas at t1
        // before that draw - the effect chain rebinds t1 to the scratch target afterwards,
        // which is why it cannot simply be left bound from the last flush.
        if (generatorShader == ShaderKind.Media && _mediaAtlas?.View is { } clipAtlas)
            ctx.PSSetShaderResource(1, clipAtlas);

        // --- 1. the layer itself, into scratch A ------------------------------
        // This pass uses the *generator's* program, not the effect one. VSFullscreen
        // has no notion of Rect or Xform, so running a generator instance through it
        // would stretch the shape over the whole frame and shade it with PSEffect
        // reading a kind out of a slot that never held one. The resulting image
        // looks like a plausible effect rather than like an error, which is exactly
        // why it needs saying out loud.
        var generatorProgram = _shaders.Get(generatorShader);
        ctx.VSSetShader(generatorProgram.Vertex);
        ctx.PSSetShader(generatorProgram.Pixel);

        // Transparent clear: the effects sample alpha as well as colour, and an
        // opaque black clear would make Glow and Bloom halo the entire frame.
        ctx.OMSetRenderTargets(1, new[] { scratchA.View }, null);
        ctx.OMSetBlendState(_blendStates[(int)BlendMode.Normal]);
        ctx.ClearRenderTargetView(scratchA.View, new Vortice.Mathematics.Color4(0f, 0f, 0f, 0f));
        _uploadBuffer[0] = generator;
        Upload(_uploadBuffer, 1);
        ctx.DrawInstanced(4, 1, 0, 0);

        // --- 2. the chain, ping-ponging between the two targets ----------------
        var program = _shaders.GetEffect();
        if (_samplerState is not null) ctx.PSSetSamplers(0, new[] { _samplerState });
        ctx.VSSetShader(program.Vertex);
        ctx.PSSetShader(program.Pixel);

        var history = layer.NeedsHistory ? HistoryFor(layer.Id, w, h, output.Format) : null;

        var src = scratchA;
        var srcView = _scratchAView!;
        var dst = scratchB;
        var dstView = _scratchBView!;

        var e1 = default(InstanceData);
        for (int i = 0; i < _activeEffects.Count; i++)
        {
            _activeEffects[i].WriteInstance(ref e1, frame);
            e1.D = new Vector4(1f / w, 1f / h, 0f, 0f);

            ctx.OMSetRenderTargets(1, new[] { dst.View }, null);
            // Every chain pass overwrites its whole target; leaving blending on
            // would let the transparent background accumulate with each step.
            ctx.OMSetBlendState(_overwriteState!);
            ctx.PSSetShaderResource(1, srcView);
            // Only a feedback effect reads t2, and a feedback effect always has a
            // history allocated, so pointing t2 at the layer is never observed.
            ctx.PSSetShaderResource(2, history?.View ?? srcView);

            _uploadBuffer[0] = e1;
            Upload(_uploadBuffer, 1);
            ctx.DrawInstanced(4, 1, 0, 0);

            // Ping-pong: this pass becomes the next pass's input.
            (src, dst) = (dst, src);
            (srcView, dstView) = (dstView, srcView);
        }

        // --- 3. composite the finished layer with the layer's own blend -------
        var pass = default(InstanceData);
        pass.SetShaderA(0f, 0f, 0f, 1f);
        pass.SetShaderB(FxPassthrough, 0f, 0f, 0f);
        pass.Time = new Vector4((float)frame.Time, frame.Dt, frame.Frame, frame.Aspect);
        pass.D = new Vector4(1f / w, 1f / h, 0f, 0f);

        ctx.OMSetRenderTargets(1, new[] { output.View }, null);
        ctx.OMSetBlendState(_blendStates[(int)layer.Blend]);
        ctx.PSSetShaderResource(1, srcView);
        ctx.PSSetShaderResource(2, srcView);
        _uploadBuffer[0] = pass;
        Upload(_uploadBuffer, 1);
        ctx.DrawInstanced(4, 1, 0, 0);

        // --- 4. remember this frame for the next one --------------------------
        // A GPU-side copy issued after the pass that read the texture: D3D11
        // executes in order, so there is no read-write hazard.
        if (history is not null) ctx.CopyResource(history.Target.Texture, src.Texture);
    }

    private HistorySlot HistoryFor(Guid layerId, int w, int h, Format format)
    {
        var key = $"{layerId:N}@{w}x{h}";
        _historyTouched.Add(key);
        if (_history.TryGetValue(key, out var existing)) return existing;

        var slot = new HistorySlot { Target = new RenderTarget(_gfx.Device, w, h, format) };
        slot.View = _gfx.Device.CreateShaderResourceView(slot.Target.Texture, null);
        _history[key] = slot;
        return slot;
    }

    public void Dispose()
    {
        _mediaAtlas?.Dispose();
        foreach (var slot in _history.Values) slot.Dispose();
        _history.Clear();
        _outputSourceView?.Dispose();
        _scratchAView?.Dispose();
        _scratchBView?.Dispose();
        _scratchB?.Dispose();
        _overwriteState?.Dispose();
        Scratch?.Dispose();
        Scratch = null;
        foreach (var b in _blendStates) b?.Dispose();
        _samplerState?.Dispose();
        _depthState?.Dispose();
        _rasterizerState?.Dispose();
        _instanceView?.Dispose();
        _instanceTexture?.Dispose();
        _shaders.Dispose();
    }
}

// SchoolVJ shared shader code.
// Compiled at runtime via d3dcompiler_47 - no fxc, no precompiled blobs in the repo.

#ifndef SCHOOLVJ_COMMON
#define SCHOOLVJ_COMMON

// ---------------------------------------------------------------------------
// Per-instance payload. Must stay byte-identical to SchoolVJ.Core.InstanceData
// (15 x float4 = 240 bytes). One instance = one generator quad.
// ---------------------------------------------------------------------------
struct Instance
{
    float4 Rect;      // xy = centre in frame units, zw = half size in frame units
    float4 Xform;     // x = rotation rad, yz = scale, w = padding in frame units
    float4 Color0;    // primary colour rgba
    float4 Color1;    // secondary colour rgba
    float4 ColorMod;  // x = hue deg, y = saturation, z = brightness, w = alpha
    float4 Time;      // x = time s, y = dt s, z = frame index, w = aspect
    float4 A;
    float4 B;
    float4 C;
    float4 D;
    float4 E;
    float4 F;
    float4 G;
    float4 TexRect;
    float4 Flags;
};

// RGB <-> HSV.
//
// Both halves need a guard that the textbook versions omit. Rgb2Hsv divides by
// the largest component, so a black or exactly neutral pixel divides by ~zero and
// comes back with an enormous saturation; Hsv2Rgb then multiplies by it and turns
// that black pixel into a saturated colour. On a frame that is mostly black - a
// light show is, by definition - that lights up the entire background. The guard
// reports black as hue 0, saturation 0, so a round trip is the identity.
float3 Rgb2Hsv(float3 c)
{
    float4 K = float4(0.0f, -1.0f / 3.0f, 2.0f / 3.0f, -1.0f);
    float4 p = lerp(float4(c.bg, K.wz), float4(c.gb, K.xy), step(c.b, c.g));
    float4 q = lerp(float4(p.xyw, c.r), float4(c.r, p.yzx), step(p.x, c.r));
    float d = q.x - min(q.w, q.y);
    float maxc = max(q.x, 0.0f);
    float sat = maxc <= 0.0f ? 0.0f : d / maxc;
    return float3(abs(q.z + (q.w - q.y) / (6.0f * d + 1e-10f)), sat, maxc);
}

float3 Hsv2Rgb(float3 c)
{
    // The sector form: hue * 6 puts us in one of six 60-degree wedges, the +0/+4/+2
    // offsets sample the triangle wave for the three channels out of phase, and
    // lerping from white by c.y applies saturation. Verified against all six
    // primaries and round-tripped through Rgb2Hsv to 1.5e-11.
    float3 k = c.x * 6.0f + float3(0.0f, 4.0f, 2.0f);
    float3 t = saturate(abs(frac(k * (1.0f / 6.0f)) * 6.0f - 3.0f) - 1.0f);
    return c.z * lerp(float3(1.0f, 1.0f, 1.0f), t, c.y);
}

float3 ResolveColor(Instance inst)
{
    float3 rgb = inst.Color0.rgb;
    float hue = inst.ColorMod.x;
    if (abs(hue) > 0.001f)
    {
        float3 hsv = Rgb2Hsv(rgb);
        hsv.x = frac(hsv.x + hue / 360.0f);
        rgb = Hsv2Rgb(hsv);
    }
    float sat = max(inst.ColorMod.y, 0.0f);
    if (abs(sat - 1.0f) > 0.001f)
    {
        float lum = dot(rgb, float3(0.2126f, 0.7152f, 0.0722f));
        rgb = lum + (rgb - lum) * sat;
    }
    return max(rgb * inst.ColorMod.z, 0.0f);
}

// ---------------------------------------------------------------------------
// Per-instance values forwarded to the fragment stage. They are constant across
// the quad, so interpolating them costs nothing.
// ---------------------------------------------------------------------------
struct VSOut
{
    float4 pos    : SV_Position;
    float2 uv     : TEXCOORD0;
    float2 local  : TEXCOORD1;
    float4 colorA : TEXCOORD2;   // resolved primary colour + alpha
    float4 A      : TEXCOORD3;
    float4 B      : TEXCOORD4;
    float4 C      : TEXCOORD5;
    float4 D      : TEXCOORD6;
    float2 time   : TEXCOORD7;
    float4 colorB : TEXCOORD8;   // second stop, raw
    float4 colorM : TEXCOORD9;   // colour modulation, reused for the second stop
};

// ---------------------------------------------------------------------------
// Per-instance values, read out of a float4 texture indexed by SV_InstanceID.
//
// Field r of instance i is texel (r, i): one ROW per instance. That is not the
// intuitive layout - column per instance reads better - but it is the only one
// the upload can express. UpdateSubresource copies row-major, so one source row
// becomes one destination row, and the source is a plain array of InstanceData,
// which is instance-major. Row-per-instance makes the upload a straight memcpy.
// A column-per-instance texture would need the payload interleaved field-major
// instead, and any mismatch there is silent: D3D11 raises nothing and renders
// transposed geometry, which is exactly what it used to do - see the remarks on
// FrameRenderer.Upload.
// ---------------------------------------------------------------------------
Texture2D<float4> gInstances : register(t0);

#define INSTANCE_ROWS 15

Instance ReadInstance(uint iid)
{
    int i = int(iid);
    Instance inst;
    inst.Rect     = gInstances.Load(int3( 0, i, 0));
    inst.Xform    = gInstances.Load(int3( 1, i, 0));
    inst.Color0   = gInstances.Load(int3( 2, i, 0));
    inst.Color1   = gInstances.Load(int3( 3, i, 0));
    inst.ColorMod = gInstances.Load(int3( 4, i, 0));
    inst.Time     = gInstances.Load(int3( 5, i, 0));
    inst.A        = gInstances.Load(int3( 6, i, 0));
    inst.B        = gInstances.Load(int3( 7, i, 0));
    inst.C        = gInstances.Load(int3( 8, i, 0));
    inst.D        = gInstances.Load(int3( 9, i, 0));
    inst.E        = gInstances.Load(int3(10, i, 0));
    inst.F        = gInstances.Load(int3(11, i, 0));
    inst.G        = gInstances.Load(int3(12, i, 0));
    inst.TexRect  = gInstances.Load(int3(13, i, 0));
    inst.Flags    = gInstances.Load(int3(14, i, 0));
    return inst;
}

// Premultiplied output: the engine mixes layers with additive or alpha blending.
//
// The colour is deliberately NOT clamped. A beam's core is several times brighter
// than its halo, and the whole reason for compositing into a float target is to
// keep that headroom: clamping the colour to 1.0 flattens the core into the halo,
// and a beam whose brightest pixel is its average does not read as light. The
// reference recordings put ~9% of the frame above 0.25 luminance with blown
// highlights, which a clamped 0..1 colour cannot produce at all.
//
// Alpha is a different matter. The blend states in FrameRenderer use the
// destination alpha term (InverseSourceAlpha and friends), so alpha has to stay
// in 0..1 or an over-bright layer starts occluding the layers under it. Colour
// and alpha therefore get different treatment from the same mask.
float4 Emit(VSOut i, float mask)
{
    mask = max(mask, 0.0f);
    float a = saturate(mask * i.colorA.w);
    float3 rgb = i.colorA.rgb * mask * i.colorA.w;   // premultiplied, may exceed 1
    return float4(rgb, a);
}

// Same, but with a colour the shader chose instead of the resolved layer colour.
// Only the *gradient* generator needs this, and it needs it for a reason that is
// easy to get wrong: PSGradient has to interpolate between two stops and optionally
// re-hue them, so it computes its own rgb. Returning Emit(i, mask) there compiles
// fine and renders a flat block - the colour is computed and then dropped on the
// floor. The gradient parameters all appear in the UI and all do nothing.
float4 EmitColor(VSOut i, float mask, float3 rgb)
{
    mask = max(mask, 0.0f);
    float a = saturate(mask * i.colorA.w);
    return float4(rgb * mask * i.colorA.w, a);
}

// ---------------------------------------------------------------------------
// Value noise for beam haze and later particle/grid shaders.
// ---------------------------------------------------------------------------
float Hash21(float2 p)
{
    p = frac(p * float2(123.34f, 456.21f));
    p += dot(p, p + 45.32f);
    return frac(p.x * p.y);
}

float ValueNoise(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0f - 2.0f * f);
    float a = Hash21(i);
    float b = Hash21(i + float2(1.0f, 0.0f));
    float c = Hash21(i + float2(0.0f, 1.0f));
    float d = Hash21(i + float2(1.0f, 1.0f));
    return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

// Fractal sum of value noise, normalised to 0..1 so that changing the octave count
// changes the texture but not the overall brightness. That matters: an unnormalised
// fbm gets darker every time the operator adds an octave, which reads as the
// generator drifting rather than as a parameter being moved.
// `levels` is clamped to FBM_MAX_OCTAVES, which is a compile-time bound so the
// loop unrolls and there is no dynamic loop overhead per pixel.
static const int FBM_MAX_OCTAVES = 6;

float Fbm(float2 p, float levels, float lacunarity, float gain)
{
    int octaves = (int)clamp(levels, 1.0f, (float)FBM_MAX_OCTAVES);
    float sum = 0.0f;
    float amp = 1.0f;
    float norm = 0.0f;
    [unroll(FBM_MAX_OCTAVES)]
    for (int o = 0; o < FBM_MAX_OCTAVES; o++)
    {
        if (o >= octaves) break;
        sum += amp * ValueNoise(p);
        norm += amp;
        p *= lacunarity;
        // Rotate each octave so the lattice grids of successive levels do not line
        // up; without this the noise shows obvious axis-aligned cross patterns.
        p = float2(p.x * 0.8f - p.y * 0.6f, p.x * 0.6f + p.y * 0.8f);
        amp *= gain;
    }
    return sum / max(norm, 1e-5f);
}

#endif // SCHOOLVJ_COMMON

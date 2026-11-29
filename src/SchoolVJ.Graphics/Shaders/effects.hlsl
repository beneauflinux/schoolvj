// SchoolVJ per-layer GPU effects.
//
// One pixel shader serves every effect, dispatched on the kind. Two reasons for a
// single entry point:
//
//   - The renderer draws each effect as a full-screen quad with one instance, so
//     all of them share one vertex stage and the standard instance payload. A
//     shader per effect would be fourteen copies of the same plumbing.
//   - Compiling is cheap but not free; one program keeps startup to one compile.
//
// The layer arrives in the texture bound at t1 and leaves as premultiplied alpha,
// the same convention Emit uses, so the last pass of a chain can composite
// straight into the output target with the layer's own blend state.
//
// common.hlsl is prepended by ShaderLibrary, which is why this file carries no
// #include of its own. Instance, ReadInstance, Hash21, ValueNoise, Rgb2Hsv and
// Hsv2Rgb all come from there.

SamplerState gLayerSampler : register(s0);

Texture2D<float4> gLayer   : register(t1);
Texture2D<float4> gHistory : register(t2);

// Must match SchoolVJ.Core.EffectKind, in order. Named rather than inlined as
// literals because a literal is checked by nothing: reorder the enum and the
// shader keeps compiling, still renders, and quietly applies the wrong effect.
static const uint FX_BLUR         =  0u;
static const uint FX_GLOW         =  1u;
static const uint FX_BLOOM        =  2u;
static const uint FX_RGB_SHIFT    =  3u;
static const uint FX_COLORIZE     =  4u;
static const uint FX_HUE          =  5u;
static const uint FX_TONE         =  6u;
static const uint FX_MIRROR       =  7u;
static const uint FX_KALEIDOSCOPE =  8u;
static const uint FX_NOISE        =  9u;
static const uint FX_DISTORTION   = 10u;
static const uint FX_PIXELATE     = 11u;
static const uint FX_WAVE         = 12u;
static const uint FX_FEEDBACK     = 13u;
// Not user-selectable: the final pass of a chain, which composites the finished
// layer with the layer's own blend state and changes nothing else.
static const uint FX_PASSTHROUGH  = 14u;

// Payload slots, written by LayerEffect.WriteInstance:
//   A.x amount   A.y amount2   A.z amount3   A.w mix
//   B.x kind     B.y threshold
//   Color0.rgb tint
//   Time = (t, dt, frame, aspect)
//   D.xy = one texel of the target, so a pixel-denominated amount means the same
//          thing at 1080p and at 4K. Effects use no other A..G slot, so D is free
//          here even though the generators spend it on shape parameters.
struct EffectOut
{
    float4 pos : SV_Position;
    float2 uv  : TEXCOORD0;
    Instance inst : TEXCOORD1;
};

// A full-screen quad. The generators build geometry from their own Rect/Xform; an
// effect has no geometry, it just covers the target.
EffectOut VSFullscreen(uint vid : SV_VertexID)
{
    static const float2 corners[4] = {
        float2(-1.0f, -1.0f), float2(1.0f, -1.0f),
        float2(-1.0f,  1.0f), float2(1.0f,  1.0f)
    };
    float2 p = corners[vid & 3u];

    EffectOut o;
    o.pos = float4(p, 0.0f, 1.0f);
    o.uv = p * 0.5f + 0.5f;      // 0..1, +Y up to match the frame convention
    o.inst = ReadInstance(0u);
    return o;
}

float Luma(float3 c) { return dot(c, float3(0.2126f, 0.7152f, 0.0722f)); }

// ---------------------------------------------------------------------------
// Box tap. `radius` is in pixels and `taps` is the number of samples per axis, so
// the caller trades sharpness for cost. Both axes are sampled in one pass: a
// truly separable blur would need two passes and two targets, and at these radii
// the difference is invisible while the extra full-screen draw is not.
//
// threshold >= 0 switches on the bright-pass, which is what separates a bloom
// from a blur: a bloom should halo the highlights and leave the dim body of the
// beam alone. `softness` ramps that pass band in so its edge is not a visible
// step in the halo. A negative threshold means "no threshold" (plain blur).
//
// The loop bounds are integers and the loop is marked [loop] on purpose. With
// float bounds the compiler tries to unroll, gives up, and fails the compile with
// "loop does not appear to terminate in a timely manner". The sample count is
// also clamped: taps is a user parameter, and a loop bound of 1024 would either
// blow the shader instruction limit or hang the compiler.
// ---------------------------------------------------------------------------
static const float kMaxTaps = 13.0f;   // 13 samples per axis = 169 taps, the budget

float4 BoxTap(float2 uv, float2 texel, float2 radius, float taps,
              float threshold, float softness)
{
    int half_ = (int)clamp(floor(taps * 0.5f), 0.0f, floor(kMaxTaps * 0.5f));
    float4 sum = 0.0f;
    float w = 0.0f;

    [loop]
    for (int y = -half_; y <= half_; y++)
    {
        [loop]
        for (int x = -half_; x <= half_; x++)
        {
            float4 c = gLayer.Sample(gLayerSampler, uv + float2(x, y) * radius * texel);
            if (threshold >= 0.0f)
            {
                float lum = Luma(c.rgb);
                if (softness > 0.001f)
                {
                    c *= saturate(max(lum - threshold, 0.0f) / softness);
                }
                else
                {
                    c *= (lum > threshold) ? 1.0f : 0.0f;
                }
            }
            sum += c;
            w += 1.0f;
        }
    }
    return sum / max(w, 1.0f);
}

// Mirror about `split`: fold the axis so everything past the split reflects back.
float2 MirrorUV(float2 uv, float axis, float split)
{
    bool vertical = axis < 0.5f;              // fold x => a left/right mirror
    float v = vertical ? uv.x : uv.y;
    v = v <= split ? v : 2.0f * split - v;
    return vertical ? float2(v, uv.y) : float2(uv.x, v);
}

// ---------------------------------------------------------------------------
// Kaleidoscope: fold the plane into `segments` mirror-symmetric wedges.
//
// The construction is a fold into one wedge, `frac(a / seg) * seg`, followed by a
// reflection about its centre, `abs(x - seg/2)`. Three things matter here and all
// three are easy to get wrong:
//
//   - The reflection is what makes it a kaleidoscope. Dropping it leaves a
//     rotationally symmetric star.
//   - The fold has to map the full circle onto a `seg/2` wedge. A fold that
//     instead lands on `0.75 * seg` is still periodic in `seg` - so it still
//     *looks* like it has the right number of sectors - but it is really a
//     different, higher count, and the `segments` control quietly does nothing.
//   - The angle has to be measured in pixels, not in the uv*2-1 square. That
//     square is stretched on any frame that is not square, so on 16:9 the wedges
//     are ellipses: the output still looks kaleidoscopic and still appears to
//     have `segments` sectors, but rotating the image by 360/segments no longer
//     lands it on itself. The symptom is subtle enough that it will not show up
//     in a screenshot - it shows up only if you ask whether the frame is
//     actually rotationally invariant, which is exactly what a kaleidoscope is.
//     `texel` is one over the target size, so dividing by it converts uv to
//     pixels, and the origin is the frame centre either way.
float2 KaleidoscopeUV(float2 uv, float2 texel, float segments, float rotDeg)
{
    float2 p = float2((uv.x - 0.5f) / texel.x, (0.5f - uv.y) / texel.y);
    float r = length(p);
    float seg = 6.2831853f / max(segments, 2.0f);

    float a = atan2(p.y, p.x) + rotDeg * 0.01745329f;
    a = frac(a / seg) * seg;
    a = abs(a - seg * 0.5f);

    float2 q = float2(cos(a), sin(a)) * r;
    return float2(q.x * texel.x + 0.5f, 0.5f - q.y * texel.y);
}

float4 PSEffect(EffectOut i) : SV_Target
{
    uint kind = (uint)(i.inst.B.x + 0.5f);
    float amount  = i.inst.A.x;
    float amount2 = i.inst.A.y;
    float amount3 = i.inst.A.z;
    float mix     = saturate(i.inst.A.w);
    float thr     = i.inst.B.y;
    float3 tint   = i.inst.Color0.rgb;

    float t     = i.inst.Time.x;
    float2 texel = max(i.inst.D.xy, float2(1e-6f, 1e-6f));

    // ---- geometric warps: applied to the lookup, before any sampling ----------
    float2 uv = i.uv;

    if (kind == FX_MIRROR)
    {
        uv = MirrorUV(uv, amount, amount2);
    }
    else if (kind == FX_KALEIDOSCOPE)
    {
        uv = KaleidoscopeUV(uv, texel, amount, amount2);
    }
    else if (kind == FX_PIXELATE)
    {
        // Snap to the centre of the cell, not its corner, so blocks stay the
        // requested size wherever the sample lands.
        float2 cells = max(float2(amount, amount2), float2(1.0f, 1.0f));
        uv = (floor(uv * cells) + 0.5f) / cells;
    }
    else if (kind == FX_WAVE)
    {
        uv.y += sin(uv.x * amount2 + t * amount3) * amount;
    }
    else if (kind == FX_DISTORTION)
    {
        float2 np = uv * amount2 + float2(0.0f, t * 0.05f);
        float2 n = float2(ValueNoise(np), ValueNoise(np * 2.13f - float2(t * 0.03f, 0.0f)));
        uv += (n - 0.5f) * amount * 2.0f;
    }

    float4 src = gLayer.Sample(gLayerSampler, uv);
    float3 rgb = src.rgb;
    float  a   = src.a;

    // ---- per-kind colour work ----------------------------------------------
    if (kind == FX_BLUR)
    {
        // Amount is the radius in pixels, Amount2 the taps per axis.
        rgb = BoxTap(uv, texel, float2(amount, amount), amount2, -1.0f, 0.0f).rgb;
        a = src.a;
    }
    else if (kind == FX_GLOW)
    {
        // A halo *added* to the original. A glow that replaced the source would
        // just be a blur with extra steps. Amount3 is the halo's strength.
        float4 halo = BoxTap(uv, texel, float2(amount, amount), amount2, thr, amount3);
        rgb = src.rgb + halo.rgb * amount3;
        a = saturate(src.a + halo.a * amount3);
    }
    else if (kind == FX_BLOOM)
    {
        // Amount is the strength here, Amount2 the radius: a bloom is a wide,
        // weak halo rather than a tight strong one, and the parameter order is
        // reversed from Blur and Glow to say so.
        float4 halo = BoxTap(uv, texel, float2(amount2, amount2), 5.0f, thr, amount3);
        rgb = src.rgb + halo.rgb * amount;
        a = saturate(src.a + halo.a * amount);
    }
    else if (kind == FX_RGB_SHIFT)
    {
        float2 off = float2(amount * texel.x, 0.0f);
        // Clamped sampling means an offset running off the edge repeats the border
        // rather than fading to black, which is what a shifted channel through a
        // projector actually does.
        rgb = float3(gLayer.Sample(gLayerSampler, uv + off).r,
                     src.g,
                     gLayer.Sample(gLayerSampler, uv - off).b);
        a = src.a;
    }
    else if (kind == FX_COLORIZE)
    {
        // Keep the luminance structure, discard the hue.
        rgb = tint * Luma(rgb) * amount * 2.0f;
    }
    else if (kind == FX_HUE)
    {
        float3 hsv = Rgb2Hsv(rgb);
        hsv.x = frac(hsv.x + amount / 360.0f);
        rgb = Hsv2Rgb(hsv);
    }
    else if (kind == FX_TONE)
    {
        rgb = max(rgb * max(amount, 0.0f), 0.0f);               // brightness
        rgb = max((rgb - 0.5f) * amount2 + 0.5f, 0.0f);        // contrast about mid grey
        float l = Luma(rgb);
        rgb = max(l + (rgb - l) * amount3, 0.0f);              // saturation
    }
    else if (kind == FX_NOISE)
    {
        // Grain is sized in pixels, not in UV, so it looks identical at any output
        // resolution - the difference between grain and a shimmering mess.
        float2 cell = max(float2(amount2, amount2) * texel, 1e-6f);
        float n = Hash21(floor(i.uv / cell) + floor(t * 30.0f) * 7.13f);
        rgb += (n - 0.5f) * amount * 2.0f;
        a = saturate(a + (n - 0.5f) * amount);
    }
    else if (kind == FX_FEEDBACK)
    {
        // Zoom and rotate the previous frame slightly, then add it back. Without
        // the zoom a feedback trail is a smear of the same frame; the zoom is what
        // makes it read as light travelling through a volume.
        float2 p = i.uv * 2.0f - 1.0f;
        p *= amount2;
        float rot = amount3 * 0.01745329f;
        float cs = cos(rot), sn = sin(rot);
        p = float2(p.x * cs - p.y * sn, p.x * sn + p.y * cs);

        float4 prev = gHistory.Sample(gLayerSampler, p * 0.5f + 0.5f);
        rgb = src.rgb + prev.rgb * amount;
        a = saturate(a + prev.a * amount);
    }

    rgb = max(rgb, 0.0f);

    // Mix against the untouched layer, sampled at the *unwarped* uv on purpose:
    // mix means "how much of the effect", not "how much of the displacement".
    if (mix < 0.999f)
    {
        rgb = lerp(gLayer.Sample(gLayerSampler, i.uv).rgb, rgb, mix);
    }

    return float4(rgb, saturate(a));
}

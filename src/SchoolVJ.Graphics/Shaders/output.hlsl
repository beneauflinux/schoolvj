// SchoolVJ projection-mapping output pass.
//
// One full-screen draw per output. It samples the composited layer target through
// the inverse of an output's corner pin, applies the output's mask, and optionally
// draws the calibration grid on top. It replaces a straight CopyResource of the
// composited target into the swap chain back buffer, which is what the engine still
// does when an output asks for none of this (OutputGeometry.IsPlainCopy).
//
// The layer target is bound at t1 and holds premultiplied alpha, so attenuating it
// through a mask means multiplying colour and alpha by the same coverage - the
// convention Emit writes and the blend states expect.
//
// common.hlsl is prepended by ShaderLibrary, which is why this file carries no
// #include of its own. Instance and ReadInstance are from there.

SamplerState gOutSampler : register(s0);

// The composited layer target for this output. t1 rather than t0 because t0 is the
// instance payload on every draw in this renderer, and this pass reads the instance
// texture for its geometry exactly as the generators and effects do.
Texture2D<float4> gComposited : register(t1);

// Must match SchoolVJ.Core.MaskShape, in order.
static const uint MASK_NONE      = 0u;
static const uint MASK_RECTANGLE = 1u;
static const uint MASK_ELLIPSE   = 2u;
static const uint MASK_POLYGON   = 3u;

// Payload slots, written by OutputGeometry.WriteInstance. The output pass is the one
// shader that reads the payload as GEOMETRY rather than as a shape, which is why it
// uses the spare A..G slots. Nothing else is free: Rect and Xform describe a
// generator's geometry, Color0..ColorMod are colour, and the effects read A..D for
// their own parameters in a different pass - one draw, one meaning.
//
//   A = P0.xy, P1.xy      the warp corners, BL BR TR TL, normalised output space
//   B = P2.xy, P3.xy
//   C = M0.xy, M1.xy      mask points, in the same order OutputGeometry resolved
//   D = M2.xy, M3.xy
//   E = M4.xy, M5.xy
//   F = M6.xy, M7.xy
//   G = (maskCount, maskFeather, calibrationOn, maskKind)
//   TexRect = (warpOn, 1/widthPx, 1/heightPx, 0)
//   Time = (t, dt, frame, aspect)
//
// The mask point cap is a compile-time loop bound here and a model constant there
// (OutputGeometry.MaxMaskPoints). The two have to agree, and the model's tests assert
// the value this shader is written for.
static const int MAX_MASK_POINTS = 8;

// The mask points live in fixed struct members, which HLSL will not index with a
// running value - hence the switch rather than an array lookup. Eight cases is the
// point of the cap: the alternative is four more slots and a much larger payload for
// the same information.
float2 MaskPoint(Instance inst, int i)
{
    switch (i)
    {
        case 0: return inst.C.xy;
        case 1: return inst.C.zw;
        case 2: return inst.D.xy;
        case 3: return inst.D.zw;
        case 4: return inst.E.xy;
        case 5: return inst.E.zw;
        case 6: return inst.F.xy;
        default: return inst.F.zw;
    }
}

struct OutputOut
{
    float4 pos : SV_Position;
    float2 uv : TEXCOORD0;      // 0..1, +Y up, matching frame units
    Instance inst : TEXCOORD1;
};

// A full-screen quad. Same vertex stage the effect chain uses - this pass has no
// geometry of its own, it covers the target.
OutputOut VSFullscreen(uint vid : SV_VertexID)
{
    static const float2 corners[4] = {
        float2(-1.0f, -1.0f), float2(1.0f, -1.0f),
        float2(-1.0f,  1.0f), float2(1.0f,  1.0f)
    };
    float2 p = corners[vid & 3u];

    OutputOut o;
    o.pos = float4(p, 0.0f, 1.0f);
    o.uv = p * 0.5f + 0.5f;
    o.inst = ReadInstance(0u);
    return o;
}

// The bilinear map from the unit square to the corner quad:
//
//   p(u,v) = P0 + u*A + v*B + u*v*C     A = P1-P0,  B = P3-P0,  C = (P2-P3) - A
//
// The shader needs the INVERSE of that: for each destination pixel, which source
// pixel does it show? There is no closed-form bilinear inverse that stays well
// behaved, so this is Newton iteration on the forward map, seeded at the identity.
//
// The seed is not an approximation dressed up as a solution: for the identity quad
// P0=(0,0) P1=(1,0) P2=(1,1) P3=(0,1), the forward map IS p(u,v)=(u,v), so the very
// first residual is zero and the loop exits having done nothing. A real projector
// keystone moves the corners by a few percent, so the seed is already within a few
// percent of the solution and four iterations of a quadratic converge to far below a
// pixel.
//
// The CPU has already refused the degenerate quads where the Jacobian vanishes
// (OutputGeometry.HasUsableCorners), so the guard below is belt and braces: it stops
// the iteration rather than letting a divide-by-tiny-number fling the sample point
// somewhere unrelated. Stopping leaves the seed, which for a refused quad the engine
// never reaches anyway.
float2 SolveWarp(float2 target, float2 P0, float2 P1, float2 P2, float2 P3)
{
    float2 A = P1 - P0;
    float2 B = P3 - P0;
    float2 C = (P2 - P3) - A;

    float2 uv = target;
    [unroll(4)]
    for (int i = 0; i < 4; i++)
    {
        float2 r = target - (P0 + uv.x * A + uv.y * B + uv.x * uv.y * C);
        if (dot(r, r) < 1e-12f) break;            // converged

        // Jacobian columns: the partial derivatives of p with respect to u and v.
        float2 du = A + uv.y * C;
        float2 dv = B + uv.x * C;
        float det = du.x * dv.y - du.y * dv.x;
        if (abs(det) < 1e-9f) break;              // singular: leave uv where it is

        // One Newton step: J * [du, dv] = r, solved in closed form.
        uv.x += (r.x * dv.y - r.y * dv.x) / det;
        uv.y += (r.y * du.x - r.x * du.y) / det;
    }
    return uv;
}

// Signed distance to a box, negative inside. Exact.
float SdBox(float2 p, float2 c, float2 half_)
{
    float2 d = abs(p - c) - half_;
    return length(max(d, 0.0f)) + min(max(d.x, d.y), 0.0f);
}

// Distance from p to the segment a..b.
float SdSegment(float2 p, float2 a, float2 b)
{
    float2 pa = p - a;
    float2 ba = b - a;
    float h = saturate(dot(pa, ba) / max(dot(ba, ba), 1e-12f));
    return length(pa - ba * h);
}

// Signed distance to the mask polygon: the distance to its boundary, negated inside.
//
// The crossing-number winding test rides along in the same loop rather than being a
// separate pass. It cannot be hoisted out without a second traversal of the points,
// and a convex-hull assumption instead would be wrong for the concave shapes an
// operator draws - while a distance with no sign would turn the feather into a halo
// around the shape instead of an edge on it.
float PolygonDistance(Instance inst, float2 p, int n)
{
    float d = 1e9f;
    bool inside = false;

    [unroll(MAX_MASK_POINTS)]
    for (int i = 0; i < MAX_MASK_POINTS; i++)
    {
        if (i >= n) break;
        int j = (i + 1 == n) ? 0 : i + 1;
        float2 a = MaskPoint(inst, i);
        float2 b = MaskPoint(inst, j);

        d = min(d, SdSegment(p, a, b));

        // Crossing number, counted per edge. The first clause is the edge spanning
        // the horizontal line through p, and it already guarantees a.y != b.y, so the
        // division below cannot divide by zero - no epsilon is wanted here, because
        // nudging the denominator would move the crossing point.
        if (((a.y > p.y) != (b.y > p.y)) &&
            (p.x < a.x + (b.x - a.x) * (p.y - a.y) / (b.y - a.y)))
        {
            inside = !inside;
        }
    }
    return inside ? -d : d;
}

// Turns a signed distance into coverage, with the edge softened by `feather`.
//
// The ramp is centred on the edge rather than starting at it, so a feather of f
// spreads f/2 in and f/2 out. Starting the ramp at the edge would make every mask
// grow as it was softened, which reads as the mask being wrong rather than the
// feather being wrong.
float Coverage(float sd, float feather)
{
    if (feather <= 0.0f) return sd <= 0.0f ? 1.0f : 0.0f;
    return saturate(0.5f - sd / feather);
}

// The mask, given the destination position. The mask shapes the wall, so it is
// evaluated in destination space and not in the solved source space - otherwise a
// keystone would drag the mask shape along with it, and the two would fight.
float MaskCoverage(Instance inst, float2 dest)
{
    int n = (int)(inst.G.x + 0.5f);
    if (n < 2) return 1.0f;

    float feather = inst.G.y;
    uint kind = (uint)(inst.G.w + 0.5f);
    if (kind == MASK_NONE) return 1.0f;

    // A rectangle and an ellipse are both resolved from a box, stored as the four
    // corners of it. Points 0 and 2 are opposite corners by construction, which is
    // what makes the shape independent of the direction the operator dragged it.
    float2 cornerA = MaskPoint(inst, 0);
    float2 cornerC = MaskPoint(inst, 2);
    float2 centre = (cornerA + cornerC) * 0.5f;
    float2 half_ = abs(cornerC - cornerA) * 0.5f;

    if (kind == MASK_RECTANGLE) return Coverage(SdBox(dest, centre, half_), feather);

    if (kind == MASK_ELLIPSE)
    {
        // An ellipse has no cheap exact signed distance, and feathering one is all
        // this is used for. Dividing by the radius turns the implicit test into a
        // unit circle; scaling the result back by the smaller radius gives a distance
        // in output units close enough that the feather is the same width all the way
        // round. An exact ellipse distance would need a root solve per pixel to soften
        // a boundary that is soft by definition.
        float2 radius = max(half_, float2(1e-6f, 1e-6f));
        float2 q = (dest - centre) / radius;
        return Coverage((length(q) - 1.0f) * min(half_.x, half_.y), feather);
    }

    if (kind == MASK_POLYGON) return Coverage(PolygonDistance(inst, dest, n), feather);

    return 1.0f;
}

// One line of constant screen-pixel width at position `c` along `axis`.
//
// Working in pixels rather than UV is what keeps the grid one pixel wide on a 720p
// preview and on a 4K projector. In UV, the same fraction is four times thicker on
// the long axis of a 16:9 output, and the grid stops being a guide and becomes grey
// bars across the picture.
float GridLine(float coord, float c, float pixelsPerUnit, float halfWidth)
{
    float d = abs(coord - c) * pixelsPerUnit;    // distance in pixels
    return saturate(halfWidth + 0.5f - d);
}

// The calibration grid, in DESTINATION space, so it shows where the projector is
// pointing rather than where the content came from - which is the entire point of
// putting a grid on a wall.
//
// Returns premultiplied colour and coverage in .w, matching the composited target's
// convention so the caller can composite it with one lerp.
float4 CalibrationGrid(float2 uv, float2 inverseSize)
{
    // Pixels per UV unit on each axis.
    float2 ppu = 1.0f / max(inverseSize, float2(1e-6f, 1e-6f));

    float3 col = float3(0, 0, 0);
    float a = 0.0f;

    // Rule-of-thirds guides, dim: they are a reference, not content.
    float g = 0.0f;
    [unroll]
    for (int k = 1; k < 3; k++)
    {
        float c = (float)k * (1.0f / 3.0f);
        g = max(g, GridLine(uv.x, c, ppu.x, 0.5f));
        g = max(g, GridLine(uv.y, c, ppu.y, 0.5f));
    }
    col += float3(0.25, 0.45, 0.80) * g;
    a = max(a, g * 0.45f);

    // Centre cross, at full strength, because it is the alignment reference.
    float cross = max(GridLine(uv.x, 0.5f, ppu.x, 1.0f), GridLine(uv.y, 0.5f, ppu.y, 1.0f));
    col = lerp(col, float3(1.0f, 0.85f, 0.20f), cross);
    a = max(a, cross);

    // A border, so the edge of the mapped area is unambiguous rather than inferred
    // from where the picture happens to stop.
    float2 edge = abs(uv - 0.5f) * 2.0f;
    float inside = step(max(edge.x, edge.y), 1.0f);
    float border = inside * step(0.985f, max(edge.x, edge.y));
    col = lerp(col, float3(1.0f, 0.20f, 0.20f), border);
    a = max(a, border);

    // Outside the frame there is no projected area to calibrate. The engine never
    // asks for it - every output pixel is inside its own frame - but the grid is a
    // function of uv and uv is continuous, so the region is clamped rather than left
    // to decide for itself.
    return float4(col, a) * inside;
}

float4 PSOutput(OutputOut i) : SV_Target
{
    Instance inst = i.inst;

    float2 src = i.uv;
    if (inst.TexRect.x > 0.5f)
    {
        src = SolveWarp(i.uv, inst.A.xy, inst.A.zw, inst.B.xy, inst.B.zw);
    }

    // Outside the solved quad is the keystone's dark surround, and it is dropped to
    // nothing rather than clamped to the edge: clamping would smear the border pixels
    // outwards, which reads as a glowing border on a projector that is merely aimed
    // at a wall.
    float inside = step(0.0f, src.x) * step(src.x, 1.0f)
                 * step(0.0f, src.y) * step(src.y, 1.0f);
    float4 colour = inside > 0.0f ? gComposited.Sample(gOutSampler, src) : float4(0, 0, 0, 0);

    // Premultiplied: colour and alpha take the same factor, or the masked edge shifts
    // hue as it fades.
    colour *= MaskCoverage(inst, i.uv);

    if (inst.G.z > 0.5f)
    {
        float4 cal = CalibrationGrid(i.uv, inst.TexRect.yz);

        // Over, not blended by alpha: the grid is a guide drawn on the wall, so where
        // it is opaque it replaces the content rather than tinting it.
        colour.rgb = lerp(colour.rgb, cal.rgb, cal.a);
        colour.a = max(colour.a, cal.a);
    }

    return colour;
}
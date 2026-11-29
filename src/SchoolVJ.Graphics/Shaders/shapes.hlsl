// SchoolVJ generator shaders.
//
// One vertex shader expands a unit triangle-strip quad from SV_VertexID and reads
// the per-instance payload out of a float4 texture indexed by SV_InstanceID, so a
// whole layer list is drawn with a single DrawInstanced call per (shader, blend)
// pair - no vertex buffer, no input layout, no constant buffers.
//
// common.hlsl is prepended by SchoolVJ.Graphics.ShaderLibrary before compiling,
// which is why this file carries no #include of its own. VSOut, Instance,
// ReadInstance, Emit and the instance texture come from there.

VSOut VSQuad(uint vid : SV_VertexID, uint iid : SV_InstanceID)
{
    Instance inst = ReadInstance(iid);

    static const float2 corners[4] = {
        float2(0.0f, 0.0f), float2(1.0f, 0.0f),
        float2(0.0f, 1.0f), float2(1.0f, 1.0f)
    };
    float2 uv = corners[vid & 3u];

    // Pad the quad so glow and soft edges are never clipped by the quad border.
    float2 halfSize = inst.Rect.zw + inst.Xform.w;

    float2 p = uv * 2.0f - 1.0f;
    float2 local = p * halfSize;

    float s, c;
    sincos(inst.Xform.x, s, c);
    float2 rot = float2(local.x * c - local.y * s,
                         local.x * s + local.y * c);
    rot *= inst.Xform.yz;

    float2 world = inst.Rect.xy + rot;

    VSOut o;
    o.pos = float4(world.x * 2.0f, world.y * 2.0f, 0.0f, 1.0f);
    o.uv = uv;
    // Normalised coordinates: -1..1 over the un-padded quad.
    o.local = p * (halfSize / max(inst.Rect.zw, 1e-6f));
    o.colorA = float4(ResolveColor(inst), inst.ColorMod.w);
    o.A = inst.A; o.B = inst.B; o.C = inst.C; o.D = inst.D;
    o.time = float2(inst.Time.x, inst.Time.w);
    o.colorB = inst.Color1;
    o.colorM = inst.ColorMod;
    return o;
}

// ---------------------------------------------------------------------------
// Solid: flat colour.
// ---------------------------------------------------------------------------
float4 PSSolid(VSOut i) : SV_Target
{
    return Emit(i, 1.0f);
}

// ---------------------------------------------------------------------------
// Gradient: linear or radial two-stop, with optional rainbow repeats.
//   A.x = angle (rad), A.y = radial 0..1, A.z = repeats, A.w = rainbow 0..1
//   B.x = hue shift applied to the second stop
// ---------------------------------------------------------------------------
float4 PSGradient(VSOut i) : SV_Target
{
    float radial = i.A.y;
    float repeats = max(i.A.z, 1.0f);
    float rainbow = i.A.w;

    float t;
    if (radial > 0.001f)
    {
        t = saturate(length(i.local) * 0.5f);
        t = lerp(t, t * t, radial);
    }
    else
    {
        float2 dir = float2(cos(i.A.x), sin(i.A.x));
        t = saturate(dot(i.local, dir) * 0.5f + 0.5f);
    }

    // Second stop: same colour, shifted in hue.
    float3 rgb1 = i.colorB.rgb;
    if (abs(i.B.x) > 0.001f)
    {
        float3 hsv = Rgb2Hsv(rgb1);
        hsv.x = frac(hsv.x + i.B.x / 360.0f);
        rgb1 = Hsv2Rgb(hsv);
    }
    rgb1 *= i.colorM.z;
    float3 rgb = lerp(i.colorA.rgb, rgb1, t);

    if (rainbow > 0.001f)
    {
        float3 hsv = Rgb2Hsv(rgb);
        hsv.x = frac(hsv.x + t * repeats);
        rgb = Hsv2Rgb(hsv);
    }
    return EmitColor(i, 1.0f, rgb);
}

// ---------------------------------------------------------------------------
// Rectangle: rounded corners, soft edge, optional border.
//   A.x = roundness 0..1, A.y = soft edge, A.z = border 0..1
// ---------------------------------------------------------------------------
float4 PSRectangle(VSOut i) : SV_Target
{
    float2 p = abs(i.local);
    float roundness = saturate(i.A.x);
    float soft = max(i.A.y, 1e-4f) * 2.0f;

    // Rounded-box signed distance in normalised local space: negative inside the
    // shape, positive outside, and the smoothstep below turns that into a mask.
    //
    // The standard rounded-box form is
    //     d = length(max(q, 0)) + min(max(q.x, q.y), 0) - r,  q = abs(p) - size + r
    // with both terms *added*. Building q from the inset (1 - p) instead, which
    // reads more naturally here, gives the negated vector, and then the second
    // term has to be negated as well. Writing it the other way round - taking
    // length(max(q,0)) and then max-ing in the negated interior term - produces a
    // field that is zero almost everywhere: the shape collapses to a single point
    // at the centre and vanishes entirely once SoftEdge is 0.
    float2 b = float2(1.0f, 1.0f) - p;               // distance to each edge, + inside
    float r = roundness * min(1.0f, min(b.x, b.y) + roundness);
    float2 q = p - (1.0f - r);
    float d = length(max(q, 0.0f)) + min(max(q.x, q.y), 0.0f) - r;

    float mask = 1.0f - smoothstep(-soft, soft, d);

    float border = saturate(i.A.z);
    if (border > 0.001f)
    {
        float inner = 1.0f - smoothstep(-soft, soft, d + border * 0.35f);
        mask = saturate(mask - inner);
    }
    return Emit(i, mask);
}

// ---------------------------------------------------------------------------
// Circle / ring / spoke fan.
//   A.x = thickness 0..1, A.y = soft edge, A.z = spokes, A.w = spoke width
//   B.x = spoke phase (rad)
// ---------------------------------------------------------------------------
float4 PSCircle(VSOut i) : SV_Target
{
    float2 p = i.local;
    float r = length(p);
    float ang = atan2(p.y, p.x);

    float thickness = saturate(i.A.x);
    float soft = max(i.A.y, 1e-4f) * 2.0f;

    // Ring band: outer radius 1, inner radius (1 - thickness).
    float inner = 1.0f - thickness;
    float band = max(thickness * 0.5f, soft * 0.5f);
    float d = abs(r - (inner + band)) - band;
    float mask = 1.0f - smoothstep(-soft, soft, d);

    float spokes = i.A.z;
    if (spokes > 0.5f)
    {
        float sector = 6.2831853f / spokes;
        float a = frac((ang + i.B.x) / sector);
        mask *= smoothstep(i.A.w, max(i.A.w - 0.15f, 0.0f), a);
    }
    return Emit(i, mask);
}

// ---------------------------------------------------------------------------
// Beam: the artificial light-beam generator.
//
// Local space: the quad spans -1..1 in x (across) and y (along the beam).
// The lamp sits at the base (y = -1) and the beam grows towards +y.
// Everything is analytic - distance to the beam axis, cone spread, length
// falloff, core, halo and turbulence. No textures and no blur passes needed.
//
//   A.x = length, A.y = width, A.z = spread, A.w = total length (incl. tail)
//   B.x = core intensity, B.y = core width, B.z = softness, B.w = falloff
//   C.x = glow, C.y = glow radius, C.z = hotspot, C.w = tail length
//   D.x = haze, D.y = haze scale, D.z = haze speed, D.w = phase
// ---------------------------------------------------------------------------
float4 PSBeam(VSOut i) : SV_Target
{
    float beamLength = max(i.A.x, 1e-4f);
    float total      = max(i.A.w, beamLength);
    float width      = max(i.A.y, 1e-4f);
    float spread     = i.A.z;
    float coreIntensity = i.B.x;
    float coreWidth  = max(i.B.y, 1e-3f);
    float softness   = clamp(i.B.z, 0.01f, 1.0f);
    float falloff    = i.B.w;
    float glow       = i.C.x;
    float glowRadius = max(i.C.y, 1.0f);
    float hotspot    = i.C.z;
    float tail       = max(i.C.w, 0.0f);
    float haze       = i.D.x;
    float hazeScale  = i.D.y;
    float hazeSpeed  = i.D.z;

    // Distance along the beam: 0 at the lamp, 1 at the far end of the quad.
    float along = saturate((i.local.y + 1.0f) * 0.5f);

    // Across the beam, in the same units as `width`.
    float x = abs(i.local.x);

    // Cone: the beam widens towards the tip.
    float coneHalfWidth = width * (1.0f + spread * along) * 0.5f;

    // Normalised across-distance, 0 on the axis, 1 at the beam edge.
    float u = x / max(coneHalfWidth * glowRadius, 1e-5f);

    // ---- core: the hard bright centre line --------------------------------
    float coreU = x / max(coneHalfWidth * coreWidth, 1e-5f);
    float core = exp(-coreU * coreU * 2.2f) * coreIntensity;

    // ---- halo: the soft light around the beam ----------------------------
    float haloK = lerp(9.0f, 0.9f, softness);
    float halo = exp(-u * u * haloK) * glow;

    // ---- falloff along the length ----------------------------------------
    float bodyT = saturate(along * total / max(total, 1e-4f));
    float tailT = saturate((along * total - beamLength) / max(tail, 1e-4f));
    float fall  = pow(saturate(1.0f - bodyT), max(falloff, 0.0f));
    fall *= 1.0f - smoothstep(0.5f, 1.0f, tailT);

    // ---- lamp hotspot -----------------------------------------------------
    float hot = hotspot * exp(-(along / 0.055f) * (along / 0.055f));
    // ---- turbulence: haze or smoke in the air -----------------------------
    if (haze > 0.001f)
    {
        float t = i.time.x;
        float2 np = float2(i.local.x * hazeScale, along * total * hazeScale);
        float n1 = ValueNoise(np + float2(0.0f, t * hazeSpeed));
        float n2 = ValueNoise(np * 2.13f - float2(t * hazeSpeed * 0.7f, 0.0f));
        float turb = lerp(1.0f, 0.35f + 1.3f * (n1 * 0.65f + n2 * 0.35f), saturate(haze));
        fall *= turb;
    }

    float amount = (core + halo + hot) * fall;

    // Hide the outer rim of the quad so its border is never visible.
    amount *= 1.0f - smoothstep(0.8f, 1.0f, u);

    return Emit(i, amount);
}

// ---------------------------------------------------------------------------
// Polygon: regular n-gon, filled or outlined.
//
// The edge is a half-plane intersection rather than a distance to a curve, which
// makes it exact for every side count: the signed distance to a convex polygon is
// the maximum of the signed distances to its supporting half-planes, and the
// half-plane nearest a point is the one whose normal is nearest the angle of that
// angle. So one atan2, one floor and one dot give the whole shape.
//
//   A.x = sides, A.y = soft edge, A.z = border 0..1, A.w = phase (rad)
// ---------------------------------------------------------------------------
float4 PSPolygon(VSOut i) : SV_Target
{
    float sides = max(floor(i.A.x + 0.5), 3.0f);
    float soft = max(i.A.y, 1e-4f) * 2.0f;
    float phase = i.A.w;

    // Apothem of a polygon with circumradius 1. A square gives cos(45) = 0.7071,
    // so it is the same square Rectangle draws with Roundness = 0 - the probe
    // checks the two against each other.
    float apothem = cos(3.14159265f / sides);
    float sector = 6.2831853f / sides;

    float ang = atan2(i.local.y, i.local.x);
    // Pick the half-plane nearest this direction *in the rotated frame*, then undo
    // the rotation for the normal itself; picking on the unrotated angle would
    // select the wrong side anywhere more than half a sector from the axis.
    float k = floor((ang + phase) / sector + 0.5f);
    float na = k * sector - phase;
    float2 n = float2(cos(na), sin(na));

    float d = dot(i.local, n) - apothem;
    float mask = 1.0f - smoothstep(-soft, soft, d);

    float border = saturate(i.A.z);
    if (border > 0.001f)
    {
        float inner = 1.0f - smoothstep(-soft, soft, d + border * apothem * 0.35f);
        mask = saturate(mask - inner);
    }
    return Emit(i, mask);
}

// ---------------------------------------------------------------------------
// Line: a hard-edged bar with rounded caps, along local +Y.
//
// Deliberately not a beam. A beam is light in air and therefore has a halo and a
// lengthwise falloff; a scanned laser line is a shape with a width, and softening
// it is what makes cheap output look cheap.
//
//   A.x = half width, A.y = half length (frame units), A.z = soft edge, A.w = caps
// ---------------------------------------------------------------------------
float4 PSLine(VSOut i) : SV_Target
{
    float w = max(i.A.x, 1e-5f);
    float L = max(i.A.y, 1e-5f);
    float soft = max(i.A.z, 1e-5f);
    float caps = saturate(i.A.w);

    // Normalised local space is [-1,1] over the quad, whose half size is exactly
    // (w, L + w * caps), so this recovers frame units.
    float2 p = i.local * float2(w, L + w * caps);

    // Capsule: distance to the segment from (0,-L) to (0,L), inflated by w.
    float2 pa = p - float2(0.0f, -L);
    float2 ba = float2(0.0f, 2.0f * L);
    float h = saturate(dot(pa, ba) / max(dot(ba, ba), 1e-10f));
    float dRound = length(pa - ba * h) - w;

    // Square cut: a plain box, so the bar has no rounded ends at all.
    float2 q = abs(p) - float2(w, L);
    float dSquare = length(max(q, 0.0f)) + min(max(q.x, q.y), 0.0f);

    float d = lerp(dSquare, dRound, caps);
    return Emit(i, 1.0f - smoothstep(-soft, soft, d));
}

// ---------------------------------------------------------------------------
// Grid: a rectangular lattice of tiles and/or lines.
//
//   A.x = columns, A.y = rows, A.z = line width, A.w = fill
//   B.x = checker 0..1, B.y = softness
// ---------------------------------------------------------------------------
float4 PSGrid(VSOut i) : SV_Target
{
    float cols = max(floor(i.A.x + 0.5), 1.0f);
    float rows = max(floor(i.A.y + 0.5), 1.0f);
    float lineOn = step(1e-4f, i.A.z);
    float fillOn = step(1e-4f, i.A.w);

    float lw = saturate(i.A.z) * 0.5f;
    float fh = saturate(i.A.w) * 0.5f;
    float soft = max(i.B.y, 1e-4f) * 0.5f;

    // Cell coordinates with the grid lines on the integers. Local space is -1..1,
    // so the half factor is what makes the count `cols` cells rather than 2*cols.
    float2 g = i.local * float2(cols * 0.5f, rows * 0.5f);
    float2 fr = frac(g);
    float2 toLine = min(fr, 1.0f - fr);        // 0 on a line, 0.5 at a cell centre
    float2 toCentre = 0.5f - toLine;           // 0.5 at a centre, 0 on a line

    float2 lines = 1.0f - smoothstep(float2(lw - soft, lw - soft), float2(lw + soft, lw + soft), toLine);
    float2 tiles = 1.0f - smoothstep(float2(fh - soft, fh - soft), float2(fh + soft, fh + soft), toCentre);

    // Lines union (a lattice is stripes in both directions crossing), tiles
    // intersect (a tile is the overlap of an x band and a y band). Union-ing the
    // tiles as well gives infinite stripes with 3/4 of the quad lit instead of the
    // 1/4 that fill = 0.5 asks for - a pattern that looks like a grid but has the
    // wrong area, and is invisible to any check that only counts runs.
    float lines1 = max(lines.x, lines.y) * lineOn;
    float tiles1 = min(tiles.x, tiles.y) * fillOn;
    float mask = max(lines1, tiles1);

    float chk = saturate(i.B.x);
    if (chk > 0.001f)
    {
        float odd = step(0.5f, frac(floor(g.x) + floor(g.y)));
        mask = saturate(mask * lerp(1.0f, 1.0f - 0.85f * odd, chk));
    }
    return Emit(i, mask);
}

// ---------------------------------------------------------------------------
// Spiral: Archimedean arm sweeping from the inner radius to the outer.
//
//   A.x = inner radius, A.y = outer radius, A.z = turns, A.w = thickness
//   B.x = soft edge
// ---------------------------------------------------------------------------
float4 PSSpiral(VSOut i) : SV_Target
{
    float R1 = max(i.A.y, 1e-4f);
    float R0 = clamp(i.A.x, 0.0f, R1);
    float turns = max(i.A.z, 0.25f);
    float thick = saturate(i.A.w);
    float soft = max(i.B.x, 1e-5f);

    // Local space is normalised so 1 == the outer radius, in both axes.
    float2 p = i.local * R1;
    float r = length(p);
    float ang = atan2(p.y, p.x);

    // atan2 is -pi..pi, so shift by half a turn to make the coordinate run
    // 0..turns across the sweep. Adding a whole turn instead - the obvious way to
    // make it non-negative - puts the arm at half its radial range: the hub
    // quarter of the way out and the last quarter of the arm off the quad, so the
    // shape is a truncated arc that never reaches the centre or the rim.
    float t = (ang * (1.0f / 6.2831853f) + 0.5f) * turns;
    float Rarm = R0 + (R1 - R0) * t / turns;

    // Radial gap, widened by sqrt(1 + (dR/dtheta)^2) so the stroke keeps a roughly
    // constant width measured across the arm rather than radially. Without it a
    // fast-expanding spiral draws a wedge that is thick at the rim and razor-thin
    // at the hub.
    float dR = (R1 - R0) * (1.0f / (6.2831853f * turns));
    float band = thick * (R1 - R0) / turns * 0.5f * sqrt(1.0f + dR * dR);

    float d = abs(r - Rarm) - band;
    return Emit(i, 1.0f - smoothstep(-soft, soft, d));
}

// ---------------------------------------------------------------------------
// Tunnel: concentric rings receding towards a vanishing point.
//
// "Depth" is a faked perspective: the ring field shrinks towards the rim and
// twists more the deeper it sits. A real tunnel needs a projection matrix per
// ring; this needs one length() and one sincos() per pixel, and it is what makes
// the pattern read as depth on a flat wall.
//
//   A.x = rings, A.y = line width, A.z = speed (rings/s), A.w = twist (rad)
//   B.x = depth 0..1, B.y = softness
//   D.x = phase, in rings
// ---------------------------------------------------------------------------
float4 PSTunnel(VSOut i) : SV_Target
{
    float rings = max(floor(i.A.x + 0.5), 1.0f);
    float halfW = saturate(i.A.y) * 0.5f;
    float soft = max(i.B.y, 1e-4f) * 0.5f;
    float depth = saturate(i.B.x);

    float2 p = i.local;
    float rr = saturate(length(p));

    // Depth profile: flat at the rim, deepest at the vanishing point.
    float z = pow(rr, depth * 2.0f);
    p *= (1.0f - depth * 0.5f * z);

    // Twist is zero at the rim and full at the centre, which is what sells it.
    float tw = i.A.w * (1.0f - z);
    float s, c;
    sincos(tw, s, c);
    p = float2(p.x * c - p.y * s, p.x * s + p.y * c);

    float f = length(p) * rings - i.time.x * i.A.z + i.D.x * rings;
    // Distance to the nearest ring centre, normalised to 0..1 of the spacing.
    float band = min(frac(f), 1.0f - frac(f)) * 2.0f;
    return Emit(i, 1.0f - smoothstep(halfW - soft, halfW + soft, band));
}

// ---------------------------------------------------------------------------
// Wave: stacked sine bands.
//
//   A.x = bands, A.y = amplitude, A.z = frequency, A.w = thickness
//   B.x = speed (cycles/s), B.y = soft edge
// ---------------------------------------------------------------------------
float4 PSWave(VSOut i) : SV_Target
{
    float bands = max(i.A.x, 0.25f);
    float amp = i.A.y;
    float thick = saturate(i.A.w) * 0.5f;
    float soft = max(i.B.y, 1e-4f) * 0.5f;

    float u = i.local.x * 0.5f + 0.5f;             // 0..1 across
    float v = i.local.y * 0.5f + 0.5f;             // 0..1 up

    float wave = sin(u * i.A.z * 6.2831853f + i.time.x * i.B.x * 6.2831853f);
    float y = v * bands - amp * wave;

    // Bands sit on the integers of y; this is the distance to the nearest one.
    float g = abs(frac(y + 0.5f) - 0.5f);
    return Emit(i, 1.0f - smoothstep(thick - soft, thick + soft, g));
}

// ---------------------------------------------------------------------------
// Noise: fractal value noise, thresholded into soft banks.
//
//   A.x = scale, A.y = levels, A.z = lacunarity, A.w = gain
//   B.x = speed, B.y = threshold, B.z = contrast, B.w = softness
//   C.x = seed
// ---------------------------------------------------------------------------
float4 PSNoise(VSOut i) : SV_Target
{
    float speed = i.B.x;
    float t = i.time.x * speed;
    float2 q = i.local * max(i.A.x, 1e-3f) + float2(i.C.x, i.C.x * 0.37f)
             + float2(t, t * 0.7f);

    float n = Fbm(q, i.A.y, max(i.A.z, 1.2f), saturate(i.A.w));

    // Contrast about the threshold, then a soft threshold at the midpoint.
    float v = (n - i.B.y) * max(i.B.z, 1e-3f) + 0.5f;
    float soft = max(i.B.w, 1e-4f);
    return Emit(i, smoothstep(0.5f - soft, 0.5f + soft, v));
}

// ---------------------------------------------------------------------------
// Plasma: a sum of four sines.
//
//   A.x = scale, A.y = speed, A.z = contrast, A.w = threshold
//   B.x = softness, B.y = seed
// ---------------------------------------------------------------------------
float4 PSPlasma(VSOut i) : SV_Target
{
    float t = i.time.x * i.A.y;
    float2 p = i.local * max(i.A.x, 1e-3f) + float2(i.B.y, i.B.y * 0.61f);

    float v = sin(p.x + t)
            + sin(p.y * 1.3f + t * 0.7f)
            + sin((p.x + p.y) * 0.7f + t * 1.3f)
            + sin(length(p) * 1.7f - t * 0.9f);
    v *= 0.25f;                                    // -1..1

    float m = (v - i.A.w) * max(i.A.z, 1e-3f) + 0.5f;
    float soft = max(i.B.x, 1e-4f);
    return Emit(i, smoothstep(0.5f - soft, 0.5f + soft, m));
}

// ---------------------------------------------------------------------------
// Media: a decoded clip, sampled from the shared atlas.
//
// The only generator that reads a second texture. Every clip's current frame lives
// in one atlas at t1 and its rectangle arrives in D, which is why a whole layer list
// of clips is still a single DrawInstanced: a per-source SRV would mean one draw
// per clip and would give up the batching the rest of the renderer depends on.
//
//   A.x = clip aspect (w/h), A.y = quad aspect (w/h), A.z = fit kind, A.w = flip y
//   B.x = sharpen, B.y = gain, B.z = contrast, B.w = letterbox is transparent
//   C.x = spin (rad), C.y = 1 when there is a decoded frame at all,
//   C.zw = 1 / atlas size in texels
//   D    = atlas UV rect (u0, v0, u1, v1)
//
// The colour is a *multiply* by the resolved layer colour rather than a
// replacement: a clip is imagery and the layer's colour fader is a tint and a
// master gain, so ResolveColor's hue rotation, saturation, brightness and
// intensity all have to reach the picture. Replacing it - calling Emit and
// ignoring the sample - would make every colour control on a clip layer dead.
// ---------------------------------------------------------------------------
Texture2D<float4> gMedia : register(t1);
SamplerState gMediaSampler : register(s0);

// Samples the clip's rectangle, clamping to it so a sharpen tap at the border can
// never reach into the neighbouring clip in the atlas. Unclamped taps are the
// classic atlas bleed: a one-pixel bright line appears along whichever edge of the
// atlas the clip happens to sit against.
float4 SampleClip(float2 local01, float4 rect)
{
    float2 c = clamp(local01, 0.0f, 1.0f);
    return gMedia.Sample(gMediaSampler, rect.xy + c * rect.zw);
}

float4 PSMedia(VSOut i) : SV_Target
{
    // No decoded frame yet: draw nothing rather than whatever the atlas held
    // before. A brand new clip used to inherit the previous clip's pixels here,
    // which is the worst kind of wrong - a picture of something else.
    if (i.C.y < 0.5f) return float4(0.0f, 0.0f, 0.0f, 0.0f);

    float4 rect = i.D;

    // The quad's own uv runs 0..1, with v increasing upwards, while a decoded frame
    // has row 0 at the top. Without the flip every clip arrives upside down - and
    // upside-down is the one orientation error an image hides best, because text and
    // faces are the only things that reveal it.
    float2 uv01 = float2(i.uv.x, i.A.w > 0.5f ? 1.0f - i.uv.y : i.uv.y);

    // Clip spin, about the centre of the quad.
    if (i.C.x != 0.0f)
    {
        float s, c;
        sincos(i.C.x, s, c);
        float2 p = uv01 - 0.5f;
        uv01 = float2(p.x * c - p.y * s, p.x * s + p.y * c) + 0.5f;
    }

    // Fit. fx/fy are the fractions of the quad the clip occupies; (1,1) means the
    // ratios already agree and the mapping is the identity. Stretch is (1,1) by
    // definition, Fit and FitTransparent take the smaller, Cover the larger.
    //
    // Three distinct cases and not two: an earlier version tested only "cover or
    // not", which quietly turned Stretch into Fit. Every 16:9 clip looks right
    // either way, so the defect only appeared on the school projector with the
    // 4:3 logo - the one case the feature exists for.
    float clipA = max(i.A.x, 1e-4f);
    float quadA = max(i.A.y, 1e-4f);
    float k = clipA / quadA;
    float kind = i.A.z;
    float2 span = (kind < 0.5f)
        ? float2(1.0f, 1.0f)                                // Stretch
        : (kind < 1.5f || kind > 2.5f)
            ? float2(min(1.0f, k), min(1.0f, 1.0f / k))      // Fit, FitTransparent
            : float2(max(1.0f, k), max(1.0f, 1.0f / k));     // Cover

    float2 scaled = (uv01 - 0.5f) * span + 0.5f;

    // Letterbox / crop edge, antialiased against the pixel grid. A hard step here
    // crawls along the bars on any projector, and projectors are exactly where you
    // do not want a crawling edge.
    //
    // Measured against `uv01`, not against `scaled`. This distinction is the whole
    // feature: `scaled` is the *clip* coordinate and is inside 0..1 by construction,
    // so masking on it is a mask that never rejects anything - `Fit` filled the quad
    // edge to edge, quietly cropping the clip instead of barbing it, and showing the
    // wrong 12% of the picture while looking perfectly plausible. The bars are the part
    // of the *quad* that falls outside the rectangle the clip is displayed in, and
    // that is what `uv01` against `edge` says.
    float2 edge = (1.0f - span) * 0.5f;
    float2 fw = fwidth(uv01) * 0.5f + 1e-5f;
    float2 inside = smoothstep(edge - fw, edge + fw, min(uv01, 1.0f - uv01));
    float mask = min(inside.x, inside.y);

    float4 tex = SampleClip(scaled, rect);

    // Sobel, 8 taps. A projector throws away most of the apparent resolution a
    // clip has, and a soft clip goes to mush on a wall; this is how a bitmapped
    // logo and a soft video both survive the same wall. Guarded, so the default
    // Sharpen = 0 costs nothing.
    float sharpen = i.B.x;
    if (sharpen > 1e-3f)
    {
        // One atlas texel, in the clip's own 0..1 space. The atlas size comes from
        // the instance rather than being baked in, so changing the atlas does not
        // silently change how hard the sharpen bites.
        float2 t = max(float2(i.C.z / max(rect.z, 1e-6f), i.C.w / max(rect.w, 1e-6f)), 1e-6f);
        float4 tl = SampleClip(scaled + float2(-t.x, -t.y), rect);
        float4 tc = SampleClip(scaled + float2(0.0f, -t.y), rect);
        float4 tr = SampleClip(scaled + float2( t.x, -t.y), rect);
        float4 ml = SampleClip(scaled + float2(-t.x, 0.0f), rect);
        float4 mr = SampleClip(scaled + float2( t.x, 0.0f), rect);
        float4 bl = SampleClip(scaled + float2(-t.x,  t.y), rect);
        float4 bc = SampleClip(scaled + float2(0.0f,  t.y), rect);
        float4 br = SampleClip(scaled + float2( t.x,  t.y), rect);

        float3 gx = (tr.rgb + 2.0f * mr.rgb + br.rgb) - (tl.rgb + 2.0f * ml.rgb + bl.rgb);
        float3 gy = (bl.rgb + 2.0f * bc.rgb + br.rgb) - (tl.rgb + 2.0f * tc.rgb + tr.rgb);
        tex.rgb = max(tex.rgb + sharpen * (gx + gy) * 0.125f, 0.0f);
    }

    // Gain and contrast about mid grey, then the layer's own colour as a multiply.
    float3 rgb = tex.rgb * max(i.B.y, 0.0f);
    rgb = (rgb - 0.5f) * max(i.B.z, 0.0f) + 0.5f;
    rgb *= i.colorA.rgb;
    rgb *= mask;

    // The bars, and the only difference between Fit and FitTransparent.
    //
    // Premultiplied alpha makes this one number. An opaque black bar is (0,0,0,1) and a
    // transparent one is (0,0,0,0) - so the bar region is "black" or "nothing", and the
    // colour is already zero there because of the `mask` above. Blending towards the
    // bar by `1 - mask` also antialiases the bar's edge against the picture, which a
    // branch on the mode could not do.
    //
    // This replaced a version that set the mask to 1 for transparent bars and forced
    // alpha to 1 as well. Both were backwards at once: the bars kept the picture's
    // edge-extended colour, because the sample clamps at the rectangle's border, and
    // they were drawn *opaque*, so FitTransparent was the least transparent mode
    // available. It is also why nothing caught it - a clip alone on a black background
    // looks the same either way, and a clip on a projector is rarely alone.
    float barAlpha = i.B.w > 0.5f ? 0.0f : 1.0f;
    float a = lerp(barAlpha, tex.a, mask);

    // EmitColor, not Emit: the colour is computed here and Emit would discard it -
    // the same mistake PSGradient made.
    return float4(rgb, saturate(a * i.colorA.w));
}


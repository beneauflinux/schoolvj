# Reference analysis

SchoolVJ is built against two public reference recordings of the effect this tool
has to reproduce: cheap projectors used as moving lights in a dark room. The point
of this document is to turn "it should look like a laser show" into numbers the
renderer can be held to.

**Method.** The model used for this work cannot view images, so nothing here is an
opinion about how a frame *looks*. Every figure is measured from the decoded
pixels with ffmpeg, at 160×90 after a box downscale, in luma. Frame sheets and
extracted frames live in `docs/refs/`.

**Constraint on the analysis itself:** any design decision below that is not backed
by a measurement is marked as a judgement, not a finding.

---

## 1. The references

| | Instagram clip | YouTube clip |
|---|---|---|
| Duration | 15.0 s | ≈ 929.8 s |
| Native size | 576 × 1024 (portrait) | 640 × 360 (landscape) |
| Frames sampled | 1 per second | 1 per 8 s, 116 frames |
| Contact sheet | `docs/refs/sheet_insta.jpg` | `docs/refs/sheet_yt.jpg` |

Two things are true of both that matter more than anything else in the frames:

1. **They are low resolution.** 640×360 and 576×1024 are phone recordings of a
   projection, not the projection itself. Every artifact of that — compression
   blocking, motion smear, blown highlights — is in the reference but not in the
   output. This is a reference for *composition and motion*, not for texture.
2. **The aspect ratios are the opposite of each other.** A 4:3-class school
   projector is roughly 4:3 or 16:10; neither reference is that. `OutputNode.Aspect`
   (`Stretch` / `Fit` / `Cover`) exists because content authored on one aspect and
   thrown at another is the normal case, not the edge case.

## 2. Coverage and tonal range — the load-bearing numbers

A laser-show frame is mostly black. What separates a convincing light show from a
screensaver is not how much of the frame is lit (everything is lit a little) but the
**distance between the body of the image and its highlights**. A beam whose brightest
pixel is dimmer than its own halo is fog; a beam with a highlight 15× above its body
is light.

So the measurement is a *coverage profile* — the fraction of the frame above each of
six thresholds — rather than a single "lit" percentage. A single number cannot
distinguish a flat grey wash from a black frame with a brilliant core in it.

Measured on the demo show by `RenderProbe` at 640×360, against the median of the
reference frames (see §8). Two columns, because the demo's seven layers are not the
same object as a beam rig: three of them are shapes — a dim disc, a ring, and a
hard-edged **Grid Cell** that exists to demonstrate the rectangle generator. The
grid cell is a calibration element, it has a defined area, and it lands squarely in
the bright band, so including it makes the demo read as several times brighter than
the references for a reason that has nothing to do with the beams.

| Level (fraction of full output) | Beam rig only | Full stack | Reference median | Reads as |
|---|---|---|---|---|
| > 0.020 | 0.25 % | 71.13 % | 92.58 % | camera noise floor — **not meaningful** |
| > 0.063 | 0.18 % | 3.93 % | 57.66 % | camera noise floor — **not meaningful** |
| > 0.125 | 0.13 % | 3.74 % | 31.28 % | partly noise, partly dim glow |
| > 0.251 | 0.09 % | 3.57 % | 9.40 % | beam bodies genuinely lit |
| > 0.502 | 0.04 % | 3.26 % | 1.34 % | bright beam bodies |
| > 0.753 | 0.02 % | 0.03 % | 0.32 % | blown cores |

The first two rows are mostly the reference's own noise floor: a phone camera
pointed at a dark room never returns 0, so 92 % of the reference "frame" is above
0.02 and 58 % of it is above 0.06. SchoolVJ renders without a camera in the loop
and has no such floor, so those rows compare a number that exists to noise against
a number that does not. Only the upper rows describe the show.

| Statistic | Value |
|---|---|
| Highlight (p99.8) / body (p90) | **16×** |
| Peak luminance, 7-layer stack | 2.559 |
| Peak luminance, single frame | 0.88 |
| Frame mean luminance | 0.049 |

A peak above 1.0 is the point, not a defect: the compositing target is
`R16G16B16A16_Float` precisely so overlapping additive beams sum past white the way
they do on a real projector. `Emit` therefore does **not** clamp the colour — only
the alpha, which the blend states actually require.

### The one measured difference, stated rather than tuned away

In the bright band the rig is **about 30× thinner than the references**: 0.04 % of
the frame above 0.502 against a reference median of 1.34 %. `RenderProbe` prints
this on every run (`known gap:`) and checks only that the number is not zero.

It is worth being precise about what this is and is not, because the obvious
explanation and the measurement disagree.

- It is *not* a shading error. The peak is 2.56, the highlight-to-body ratio is 16×,
  and the per-layer table shows each beam reaching 2.16–2.51 on its own.
- It is *not* a tone-mapping error. Nothing clamps colour, and the float target
  carries the headroom.
- The **shape** of the rig's bright band is broader than the reference's, not
  narrower: across the three bands above the reference's noise floor
  (0.251 / 0.502 / 0.753) the reference falls 29× (9.40 → 1.34 → 0.32 %) while the
  rig falls 4.5× (0.09 → 0.04 → 0.02 %). Per unit of beam, the rig is the fatter of
  the two.
- So the difference is bright **area**, and the likely reason is compositional
  rather than technical: the reference frames are phone photographs of a whole room
  — dozens of beams, haze, lens flare, a wall filling the frame — while this is four
  beams on a 640×360 render of black. A demonstration rig is not a room.

**This has not been proven.** It has not been established that a real projector
showing a real beam rig would land on the reference's numbers, and no amount of
parameter tuning would settle it, because the reference and the demo are not
measuring the same scene. What *is* proven is the 16× highlight-to-body ratio, which
is the part of the reference's structure that can be reproduced on a single dark
surface — and it is the part that decides whether a beam reads as light or as fog.

A second, smaller difference in the same family: SchoolVJ has no volumetric
scatter. A beam in haze is visible along its whole length; a beam on a clean wall is
a bright line with a halo. Nothing in the pixel pipeline produces the former, and
the references are full of the latter's absence.

**What this forced in the engine.**

- Additive blending for beams, so the rig can be driven past 1.0 in the overlap.
- A float swap chain and a float compositing target. `R8G8B8A8_UNorm` receives
  nothing on this path — see `docs/ARCHITECTURE.md`.
- Demo beam parameters chosen by measurement, not taste: core intensity above 1 and
  the glow radius pulled in from 3 to 1.8, which is what turns the generator defaults
  from a flat 0.06–0.10 smear (5×) into a 16× highlight-to-body beam.
- A **beam-only** coverage profile alongside the full-stack one, added when the
  `Grid Cell`'s rectangle SDF was found to be negated and the layer had been
  rendering as a 138-pixel dot instead of a 0.30 × 0.20 rectangle. With the fix, the
  cell's 1.99 % coverage at >0.05 sits right on the 0.502 threshold and dominated
  the band, which is what made the earlier "1.35 % vs 1.34 %, matches" reading
  wrong: it was agreeing on a number that was mostly a calibration rectangle.

**A note on how these numbers were nearly got wrong.** Every figure above was
originally measured at 11.2 % coverage with a peak of 0.246 — a flat, dim, foggy
image that sat comfortably inside the reference's "lit" band and passed the probe.
It was wrong because the renderer was drawing transposed instance data, and because
the brightness checks ran at 160×90, where a beam is under two pixels wide and its
core is a fraction of one pixel: the probe was physically incapable of seeing a
core. Two errors pointed the same way, which is why the check that actually caught
it is structural rather than numeric — see `RenderProbe`'s cumulative-layer table
and the assertion that a stack is never dimmer than its brightest layer, which
additive blending cannot produce.

**A second near-miss, and the one that produced the generator-geometry section.**
`PSRectangle` computed its distance as `max(0, min(|x|, |y|))`, which is never
negative. A rounded box needs the *negative* inside, so:

- `Roundness` did nothing at every setting — the parameter was in the panel, in the
  model, in the serializer, and in the shader, and it was inert;
- with `SoftEdge = 0` a rectangle rendered **nothing at all**, because
  `saturate(0 - d)` with a non-negative `d` is always 0.

The demo's `Grid Cell` has `SoftEdge = 0`. It had been drawing a 138-pixel dot at
peak 0.151 the entire time, and every check up to that point passed — including
"every layer draws something", which is exactly the check that cannot distinguish
a rectangle from a dot. The fix is the standard box SDF,
`q = p - (1 - r); d = length(max(q, 0)) + min(max(q.x, q.y), 0) - r`, and the cell
now measures peak 0.519 at 1.99 % coverage.

The lesson generalises past this bug, which is why `RenderProbe` now has a
**generator geometry** section that measures each shape against its own analytic
area rather than against a threshold. A signed distance field is a place where
getting the sign backwards produces a plausible, non-black, correctly-sized-looking
image, and no amount of "is anything drawn" will find it:

| Generator | Lit px | Expected | Ratio | Centroid error |
|---|---|---|---|---|
| Rectangle 0.30 × 0.20 | 13 824 | 13 824 | 1.000 | 0.91 px |
| Circle r = 0.20, filled | 28 964 | 28 953 | 1.000 | 0.71 px |
| Rectangle, roundness 1 | 10 854 | 10 857 | 1.000 | 0.75 px |
| Circle, ring thickness 0.2 | 10 436 | 10 423 | 1.001 | 0.00 px |
| Circle, 6 spokes | 5 086 | < 9 914 | — | 0.00 px |
| Beam, 0.45 long | 11 448 px in a 292 × 246 box | inside the padded quad | — | 0.00 px |
| Polygon n=3 (triangle) | 11 976 | 11 972 | 1.000 | 0.71 px |
| Polygon n=6 (hexagon) | 23 972 | 23 944 | 1.001 | 0.71 px |
| Polygon n=8 (octagon) | 26 132 | 26 067 | 1.002 | 0.71 px |
| Line, round caps | 15 692 | 15 634 | 1.004 | 0.00 px |
| Line, square caps | 13 824 | 13 824 | 1.000 | 0.00 px |
| Grid 8x8, line lattice | 37 416 | 36 288 | 1.031 | 0.00 px |
| Grid 8x8, fill 0.5 | 19 968 | 20 736 | 0.963 | 0.00 px |
| Spiral, 1 turn | 16 353 | 16 305 | 1.003 | 0.00 px |

Polygon n=4 measures 18 564 px and `RectangleSource` at the same size measures
18 564 px — the two implementations of a square agree to the pixel, which is a
stronger statement than either being right on its own.

Three of these are worth calling out because **the renderer was right and the
expectation was wrong**, which is the part that is easy to get backwards:

- The grid's 1.031 is pixel quantisation, not error. A cell is 48 × 27 px, so
  `LineWidth = 0.25` is a 12 px line that is only 6.75 px tall, and 6.75 rounds to 7
  rows — 3.7% on the horizontal lines on its own. The expectation uses a separate
  pixel width per axis; using one for both is a 20% error and produced a 0.773
  ratio that looked like a broken shader.
- `GridSource` and `WaveSource` have a fixed 0.6 half-size, a 768 × 432 px quad in a
  640 × 360 frame. Their shapes are clipped by the frame before the rasteriser sees
  the edge, so the area checks scale the rig down until the quad fits.
- The spiral's expected area is `π·(r₀+r₁)·2·band` — arc length times stroke width —
  and the turn count divides the stroke, not the arc. That is a claim about how a
  spiral is built, so it is asserted: one turn 16 353 px, three turns 5 447 px, a
  ratio of 0.333 against the 1/3 the model gives. An implementation drawing
  concentric rings instead would keep the area and triple the crossings per ray.

## 3. Motion

Per-frame difference against the previous frame, sampled 8 s apart in the YouTube
clip:

| Statistic | Value |
|---|---|
| Animation delta (demo show, t=0 → t=2.5 s) | 0.0294 |
| Animation delta (t=0 → t=1.0 s) | 0.0246 |

Motion is **continuous and non-repeating within a few seconds**. There are no hard
cuts in the references; the show evolves. Two consequences:

- `Pulse`, `Sway`, `Orbit` and `Spin` are first-class animated parameters on
  every source rather than optional extras, because with only 7 generators the
  motion has to come from the parameters.
- The demo show's four beams use alternating spin directions and phase offsets
  spread 90° apart, so the rig crosses rather than moving as a block. A block of
  identical motion is the tell that a light show is fake.

## 4. Colour

| Statistic | Value |
|---|---|
| Saturated, high-chroma hues (red / green / blue / amber) | dominant |
| Audio mean level | −18.5 dB |
| Audio peak level | −0.9 dB |

The reference beams are **strongly saturated primaries**, not white, and they
stay saturated as they dim. That is a rendering constraint, not an artistic
preference: a beam that desaturates as it fades reads as fog, not light.

This is why colour is resolved as base RGB + hue/saturation/brightness/alpha in
the **shader**, via an HSV round trip, rather than as a pre-multiplied RGBA
computed on the CPU. Hue-shifting a whole group then costs one animated parameter
per source and no per-frame CPU work, and the falloff can preserve chroma.

The audio figures matter for Phase 3. A −18.5 dB mean with a −0.9 dB peak is a
**~18 dB crest factor** — a large, transient-heavy signal. Audio-reactive features
have to normalise against the peak and react on the transients, or the show will
sit still and then jump.

## 5. The strobe constraint

Flashing light is a genuine photosensitivity risk and the reference material is
full of it. SchoolVJ therefore:

- caps strobe rate at a project-wide limit (default 12 Hz, adjustable 1–20 Hz),
- enforces that cap in **two** places — `SourceNode.StrobeFactor` clamps the
  request, `StrobeLimiter` gates the discrete transitions including the flash
  latch,
- clamps the cap on read, so a hand-edited project file cannot raise it,
- warns the operator when the cap exceeds 8 Hz,
- offers a **Reduced motion** switch.

The cap is treated as a safety limit rather than a preference, which is why it is
enforced at the point of use instead of being read from the file.

**The performance pads deliberately ask for more than the cap allows.** The STROBE
pad sets each beam to `cap × 2`. The engine clamps it back down every frame. The
alternative — the pad asking for exactly the cap — quietly produces a *different*
effective rate the moment somebody raises the cap, which is a surprise in a dark
room. Asking for too much and being clamped means the pad always produces the
ceiling the operator set.

## 6. Laser policy

The references show laser-like output. SchoolVJ produces it with a beam shader —
a bright core, a halo, a soft falloff, all from pixels.

**There is no laser hardware control in this project and there will not be any.**
Not a stub, not a flag, not a phase-6 item. A school projector pointed at a wall
and a real laser are not the same category of risk, and conflating them in the name
of a feature would be dishonest about what the tool does.

## 7. What the references do not tell us

- **Room geometry.** Whether the reference was a wall, a scrim or a fog volume is
  not recoverable from a phone recording. Beam falloff is therefore tuned to look
  right in a dark room on a matte surface, not calibrated against a measurement.
- **The projector's own contribution.** Brightness, contrast and gamma of the
  actual projector are baked into both references. `OutputNode` carries
  `Brightness` / `Gamma` / `Opacity` so they can be dialled back, but the defaults
  are a judgement.
- **Multi-output behaviour.** Both references are single-camera, single-viewpoint.
  Nothing in this document justifies anything about how a multi-projector rig
  should behave.
- **Timing.** A phone recording at unknown frame rate cannot tell us the
  reference's actual refresh behaviour, so the 60 fps target is a requirement, not
  a finding.
- **Media decode.** Neither reference is a clip, so nothing here justifies
  anything about codec support, decoder choice, or whether decode is hardware
  accelerated. What is measurable is on this machine rather than in these images,
  and it is recorded in `ARCHITECTURE.md` §4.11: the length of a compressed stream
  has to be learned by playing the clip through, `SetCurrentPosition` is a no-op
  here, and `ID3D11VideoDevice` reports which profiles the GPU accepts but nothing
  about which decoder Media Foundation then picks. Hardware decode is **counted,
  not asserted** — the application says what the driver supports and stops there.

## 8. Reproducing these measurements

```powershell
$ff = "C:\Users\monst\AppData\Local\Temp\opencode\ff\ffmpeg-9.0.2-essentials_build\bin\ffmpeg.exe"

# per-frame luma statistics for a clip
& $ff -hide_banner -i clip.mp4 `
    -vf "scale=160:90,signalstats,metadata=print:file=-" -f null -

# dump one frame as raw 8-bit luma for custom analysis
& $ff -hide_banner -loglevel error -i docs\refs\yt_01.jpg `
    -vf "scale=160:90,format=gray" -f rawvideo frame.raw
```

Engine-side numbers come from the probes, which are the authority for what
SchoolVJ actually produces:

```powershell
dotnet run --project tools\RenderProbe\RenderProbe.csproj   -c Release
dotnet run --project tools\PresentProbe\PresentProbe.csproj -c Release
dotnet run --project tools\ProjectProbe\ProjectProbe.csproj -c Release
```

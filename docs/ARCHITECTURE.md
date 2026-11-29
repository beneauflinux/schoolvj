# SchoolVJ — architecture

A real-time graphics engine that turns ordinary school projectors into programmable
light sources. This document describes how it is put together and, more usefully,
**why several non-obvious decisions were made** — most of them because the obvious
approach fails silently.

---

## 1. The pipeline

```
  SOURCE          GENERATOR / EFFECT      LAYER            OUTPUT         PROJECTOR
  ──────          ──────────────────      ─────            ──────         ─────────
  BeamSource  →   HLSL entry point   →   BlendMode    →   OutputNode  →   OutputSurface
  CircleSource     premultiplied          Opacity           MonitorDevice    swap chain
  RectangleSource  fragment               Trim              LayerIds         fullscreen Win32
  SolidSource      pixel                                        Warp/Mask       window
  GradientSource
      │
      └─ AnimatedParam: Base + Keyframes + Modulators (Sine / Random / Noise / Audio / BPM / Envelope)
```

Each stage is a separate, independently testable object:

| Stage | Type | File |
|---|---|---|
| Source | `SourceNode` (abstract) | `src/SchoolVJ.Core/Sources/SourceNode.cs` |
| Generators | `BeamSource`, `CircleSource`, `RectangleSource`, `SolidSource`, `GradientSource` | `src/SchoolVJ.Core/Sources/Generators.cs` |
| Layer | `Layer` | `src/SchoolVJ.Core/Show.cs` |
| Output | `OutputNode` | `src/SchoolVJ.Core/Show.cs` |
| Projector | `OutputSurface` | `src/SchoolVJ.Graphics/OutputSurface.cs` |

## 2. Projects

| Project | Target | Responsibility |
|---|---|---|
| `SchoolVJ.Core` | `net8.0` | Model only. No GPU, no WPF, no Windows UI types. Serialisable. |
| `SchoolVJ.Graphics` | `net8.0-windows` | D3D11: device, shaders, batching, output windows. Knows nothing about the model. |
| `SchoolVJ.Audio` | `net8.0-windows` | WASAPI capture, the band analyser, and the wire protocol. Knows nothing about the model or the GPU. |
| `SchoolVJ.AudioHost` | `net8.0-windows` | The capture process. Exists to be the thing that is allowed to die — see §10.2. Also `--describe`, which lists the machine's endpoints without the renderer touching COM. |
| `SchoolVJ.Engine` | `net8.0-windows` | The render thread. Owns the frame loop, monitor resolution, strobe limiting, preview readback, and `AudioFeed`. |
| `SchoolVJ.App` | `net8.0-windows` | WPF operator console. Builds UI, pushes the model, never touches D3D. |
| `SchoolVJ.Tests` | `net8.0-windows` | 780 tests. Model, safety, output wiring, Win32 surface, panel coverage, audio DSP, the wire protocol, projection geometry, and the audio panel measured as a laid-out control. |
| `tools/RenderProbe` | `net8.0-windows` | Headless GPU smoke test with an ASCII thumbnail. 78 checks, including the projection-mapping section. |
| `tools/PresentProbe` | `net8.0-windows` | Drives a real fullscreen swap chain and measures its pixels. 15 checks: the swap chain, the engine's present path, motion rate, an output's mask applied on the way out, and a two-projector section that screenshots both monitors. |
| `tools/ProjectProbe` | `net8.0-windows` | Save → reload → render round trip. 35 checks. |
| `tools/AudioProbe` | `net8.0-windows` | Band analyser and spectrum frequency axis against synthesised signals, endpoint enumeration, loopback with a known tone, and the render thread's feed against a live host process. 55 checks (40 + 15 tempo). |
| `tools/ApiDump` | `net8.0` | Reflects over the Vortice assemblies and prints their real signatures. The reference for what a declaration must look like. |

`Core` deliberately targets plain `net8.0`. Anything that cannot be unit-tested
without a GPU belongs in `Graphics`; anything that cannot be reasoned about without
a window belongs in `Core`.

## 3. Threading

Two threads, one direction of ownership.

```
  UI thread (WPF)                     Render thread (ShowEngine)
  ───────────────                     ──────────────────────────
  edits the Show model
  PushShow()  ──── whole Show ────►   _pendingShow  (lock)
                                     frame loop:
                                       read model
                                       advance sources
                                       write instance data
                                       draw layers
                                       copy to each swap chain
  ◄──── PreviewReady (BGRA bytes)     read back the preview target
  WriteableBitmap
```

**The UI never blocks the renderer and the renderer never blocks the UI.** The
whole `Show` is handed over under a lock, not a stream of deltas: at 60 fps the
cost of copying the model is irrelevant next to the cost of getting the delta
logic subtly wrong, and a torn model renders garbage rather than failing visibly.

Blackout, white flash and master intensity are `volatile` fields on the engine
rather than model edits. They are performance controls that must land on the
**next** frame — a pad press that has to travel through a model copy and a
`PushShow` is a pad press that arrives late.

## 4. The GPU contract

### 4.1 Instance data travels as a texture, not a buffer

Each draw is one `DrawInstanced`. Per-instance data is 15 × `float4` (240 bytes),
uploaded as a **row** of a `Texture2D<float4>` sized `15 × MaxInstances`, and read in
the vertex shader with `ReadInstance(SV_InstanceID)`.

The obvious design — a structured buffer plus `IASetVertexBuffers` with an
`InputLayout` — was tried and abandoned. With no vertex buffer bound at all, the
vertex shader derives its own geometry from `SV_VertexID`, so the whole input
layout can be skipped: no `CreateInputLayout`, and **`IASetInputLayout` must not
be called**. The remaining per-draw payload still has to reach the shader somehow,
and a texture read is a well-trodden path that does not need a format description
to line up byte-for-byte with a C# struct.

**Row per instance, not column per instance.** The column layout is the readable
one and it *cannot be uploaded*. `UpdateSubresource` copies row-major: one source
row becomes one destination row, and source rows must be contiguous. The source is a
plain `InstanceData[]`, which is instance-major, so a column-per-instance texture
would require the payload interleaved field-major instead. There is no
`srcRowPitch` that fills a column-per-instance texture from an instance-major array.
With the obvious combination — column layout, `srcRowPitch = count * 16` — the
driver reads destination row *r* from source bytes `[r*count*16, (r+1)*count*16)`,
which is field *r* of instance 0 followed by field 0 of instance 1. Every batch
transposes.

The failure is **silent and was silent for a long time**: D3D11 reports nothing, the
debug layer is not installed, and it happens to be *correct* whenever a batch holds
exactly one instance — which is every isolated-generator test. The demo show's 3
Screen + 4 Add layers were both transposed. It was caught by a structural
assertion rather than a numeric threshold: see §4.8.

### 4.2 Vortice enums are correct; raw ints are not

Vortice's `Blend` enum values are right and are used by name everywhere.
Passing raw D3D11 integer blend constants produces wrong output and no error.
An earlier conclusion in this project that "Vortice is broken" was wrong and was
discarded after measurement — see §7.

### 4.3 Blend modes are done in fixed function, not in the shader

Every generator shader outputs **premultiplied alpha**. That single choice is what
lets all seven blend modes work as plain `D3D11_BLEND_DESC` states, with no
per-blend-mode shader variant:

| Mode | `BlendOp` | Src | Dest |
|---|---|---|---|
| Normal | `Add` | `One` | `InverseSourceAlpha` |
| Add | `Add` | `One` | `One` |
| Screen | `Add` | `One` | `InverseSourceColor` |
| Multiply | `Add` | `DestinationColor` | `Zero` |
| Overlay | `Add` | `SourceAlpha` | `InverseSourceAlpha` |
| Lighten | `Max` | `One` | `One` |
| Darken | `Min` | `One` | `One` |

`SourceBlendAlpha` / `DestinationBlendAlpha` accept **only alpha-bearing
factors**. Passing a colour factor there is the single cause of Overlay silently
rendering wrong.

### 4.4 There are no default state objects in D3D11

`FrameRenderer` binds a rasterizer state, a depth state and a viewport before
drawing. Omit any one of them and **every** `DrawInstanced` is discarded — no
error, no warning, a black frame. The D3D11 debug layer is normally not
installed, so a mis-marshalled description returns `S_OK` and renders wrong.

### 4.5 Colour is resolved in the shader

A source stores a base RGB triple plus animated hue / saturation / brightness /
alpha. The shader does the RGB → HSV → RGB round trip, so a whole group can be
hue-shifted by touching one animated parameter per source, with no CPU colour
maths and no per-frame CPU/GPU round trip of resolved colours.

`Emit` clamps the **alpha** but not the **colour**. A beam's core is several times
brighter than its halo, and the reason for compositing into a float target is that
headroom; clamping the colour to 1.0 flattens the core into the halo, and a beam
whose brightest pixel is its average does not read as light. Alpha is different —
the blend states use `InverseSourceAlpha` and friends, so alpha outside 0..1 would
make an over-bright layer occlude the layers under it. Colour and alpha therefore
get different treatment from the same mask.

### 4.6 Coordinate system

Frame units: `1.0` = frame height, origin at the frame centre, **+Y up**.
`Rect.zw` is the unscaled local half-size; the transform's scale lives in
`Xform.yz`; `QuadOffset` lets a generator pivot off-centre. One unit system for
every generator and every layer, so a beam's length and a rectangle's height are
directly comparable in a slider.

### 4.7 Shaders

`common.hlsl` is textually prepended to `shapes.hlsl` by `ShaderLibrary` and the
result is compiled at runtime with `d3dcompiler_47`. There is no `#include`, no
build step, and no shader file to copy next to the binary — which matters for a
tool that is meant to be dropped onto a school machine and run.

`ShaderKind` has thirteen generator entry points — `Solid`, `Gradient`,
`Rectangle`, `Circle`, `Polygon`, `Grid`, `Line`, `Beam`, `Spiral`, `Tunnel`,
`Wave`, `Noise`, `Plasma` — plus `Composite`, `Calibration` and `Output` reserved
for later phases. All thirteen compile at 26–99 ms on first use and are swept on
every probe run, so a shader that stops compiling fails before the window opens.

`effects.hlsl` is a **second translation unit** rather than a section of
`shapes.hlsl`, and `ShaderLibrary.GetEffect()` caches it under its own key. The
fourteen effects have nothing in common with the generators: they read a target
instead of an instance payload, they run on a fullscreen triangle, and they are
written once instead of per generator. Keeping them in the file the generators live
in would mean every generator recompiles to satisfy an effect.

`Hsv2Rgb` in `common.hlsl` uses the sector form. It is here because the first
version was wrong in a way no test caught: it returned `(1.667, 1, 1)` for pure red
instead of `(1, 0, 0)`, so every hue rotation and every colourised layer was tinted
with a component above 1. `Rgb2Hsv`/`Hsv2Rgb` now round-trip to 1.5e-11 and a 60°
rotation preserves value, both checked in the probe against all six primaries —
using the shader's *own* sector definition rather than the BT.601 chroma angle,
which agrees on the six primaries and differs by about a degree elsewhere.

**Every generator emits through `EmitColor(VSOut, mask, rgb)`, not `Emit`.** There
are two entry points and picking the wrong one is silent: `PSGradient` computed a
colour through both stops and then returned `Emit(i, 1.0f)`, which discards it. The
gradient rendered as a flat block of the resolved colour — plausible on a
projection, wrong on screen, and invisible to every check that only asks whether the
layer drew something. The parameter panel showed the angle and both stop colours, so
the operator was editing something that had no effect on the picture.

### 4.7.1 Shape conventions

`LocalHalfSize` is in **un-pulsed** values and the shader normalises to
`local ∈ [−1, 1]` on both axes, so a shape is specified as a ratio and frame units
only set the overall size. `LocalPadding` then has to cover everything the shape
draws *past* its own `LocalHalfSize` — a soft edge, a stroke, a glow — because
`VSQuad` grows the quad by exactly that much and the fragment stage never sees
outside it.

Getting this wrong does not look like a missing shape, it looks like a smaller one.
`SpiralSource` padded for its soft edge only, omitting the half-width of the arm's
own stroke, and the outer quarter of every arm was flat-cut at the quad border with
no tip at the hub. The probe caught it as a radial reach of 0.438 frame units
against a padded quad of 0.305.

Two conventions are load-bearing enough to be written down:

- **Grid lines union, tiles intersect.** `PSGrid` is a `max` over the lines and a
  `min` over the tiles. Unioning the tiles instead gives infinite stripes covering
  3/4 of the quad at `Fill = 0.5` where the right answer is 1/4 — measured 62 832
  against 20 736 — and the run-count check still sees a plausible grid, because the
  run count is the same either way. `max` vs `min` is invisible to anything but area.
- **`Turns` tightens a spiral, it does not lengthen it.** The arm always sweeps the
  same angular range from hub to rim; more turns means the radius grows faster with
  angle, and since `Thickness` is a fraction of the gap between windings the stroke
  narrows and the lit area falls as `1/turns`. Measured 16 353 px at one turn and
  5 447 px at three, a ratio of 0.333. An implementation that drew concentric rings
  would have left the area alone and raised the crossing count per ray.

### 4.8 Probe invariants beat thresholds

The transposed-instance bug in §4.1 survived every numeric check in this project,
because its numbers were wrong in a direction that looked fine: the demo rendered a
flat 0.06–0.10 image whose peak sat *inside* the reference band. Two checks found
it, and both are structural rather than numeric:

- **A layer stack is never dimmer than its brightest layer.** Add and Screen
  blending can only raise a pixel, so `peak(stack) ≥ max(peak(layer alone))` is an
  invariant that no amount of plausible-looking tuning can satisfy by accident.
  `RenderProbe` prints the cumulative table and asserts it.
- **Every layer draws something.** A layer rendered alone on black must put a
  measurable amount of light on the frame. This is what localised the fault to the
  renderer rather than to the demo show's parameters.

Both require the layers to be measured with the sources **frozen** (`step: false`):
`Advance` carries spin and orbit state forward, so a layer's peak measured now is
not comparable with the same layer's peak measured one render later. A comparison
table that advances state between its own rows reports differences caused by the
probe.

A third check, the highlight-to-body ratio, is what caught the tonal problem: it is
measured at 640×360, not at the 160×90 used for the ASCII thumbnail, because a demo
beam is under two pixels wide at thumbnail size and its core is a fraction of one —
any brightness check made there measures the probe rather than the beam.

### 4.9 A shape is checked against its own area, not against a threshold

`PSRectangle` had `d = max(0, min(|x|, |y|))` where a rounded box needs `d` to go
negative inside. `Roundness` was therefore inert, and a rectangle with
`SoftEdge = 0` rendered **nothing at all**, because `saturate(0 - d)` with a
non-negative `d` is zero. The demo's `Grid Cell` had `SoftEdge = 0` and had been
drawing a 138-pixel dot for a full phase.

Both of the checks in §4.8 pass on that. The layer drew something, and the stack
was not dimmer than its brightest layer. What distinguishes a 0.30 × 0.20 rectangle
from a dot is its **area**, and area is analytic:

| Generator | Lit px | Expected | Ratio |
|---|---|---|---|
| Rectangle 0.30 × 0.20 | 13 824 | 13 824 | 1.000 |
| Circle r = 0.20, filled | 28 964 | 28 953 | 1.000 |
| Rectangle, roundness 1 | 10 854 | 10 857 | 1.000 |
| Circle, ring thickness 0.2 | 10 436 | 10 423 | 1.001 |

The mapping is `pixel x = (world.x + 0.5) · W`, `pixel y = (0.5 − world.y) · H`, so
a shape with local half-size `(hx, hy)` covers `2·hx·W × 2·hy·H` pixels and an
inscribed ellipse covers `π·hx·W·hy·H`. Rasterisation samples at pixel centres, so
a hard edge can be off by a pixel in either direction; the ratios above are within
0.1 % and the residual is the rasteriser, not the shader.

`Roundness = 1` is a circle and measures π/4 of the square, which is the check that
pins the SDF's sign — a box that ignores roundness is still a box, and a box is
1.27× too large.

## 4.10 Per-layer effect chains

Effects belong to **layers**, not to the show, because a mix stack is where they are
useful: blurring only the beams, or pixelating only the background, is the point of
having layers. `Layer.NeedsEffectChain` is false for a layer with no enabled link,
and such a layer keeps the fast path — one instanced draw straight into the output
with its own blend state, no offscreen target at all.

A chain is drawn as:

1. the generator into scratch A, cleared transparent;
2. each enabled link ping-ponging A → B → A with **blending off** (`BlendEnable =
   false`), because a pass that reads and writes the same semantic colour must
   overwrite it rather than accumulate into it;
3. a final `FX_PASSTHROUGH` pass (kind `14`) compositing into the output with the
   layer's own blend state.

Step 3 exists so the layer's blend state is applied in exactly one place, and so the
finished layer exists as a texture — which is what the next frame's feedback pass
samples. Feedback history is one persistent `RenderTarget` + SRV per layer keyed
`"{layerId:N}@{w}x{h}"`, copied with `CopyResource` after the pass that read it, and
pruned at the end of `RenderShow`.

All fourteen effects share one `PSEffect`, dispatched on `B.x` = kind, and pack into
the standard instance slots: `A` = amount / amount2 / amount3 / mix, `B.x` = kind,
`B.y` = threshold, `Color0.rgb` = tint, and `D.xy` = **one texel of the target**.
`D.xy` was chosen over `Flags.yz` specifically so `Flags` stays purely
generator-semantic and never has to mean two things at once.

**The per-layer route is one method, and both the engine and the probe call it.**
`FrameRenderer.DrawLayer` sizes the scratch target, flushes the batch, and dispatches
to either the queue or the chain. This was an `if`/`else` written out in two places,
and the two drifted: the probe's copy was missing the `EnsureScratch` the engine
does first, so the first show with an effect in it threw from the probe while the app
ran perfectly. A probe that reimplements the thing it probes is a probe that can be
wrong, and being wrong about a *passing* probe is worse than having no probe.

## 4.11 Media: clips, stills and the atlas

### One atlas, because a batch is a batch

The renderer submits a whole output as one `DrawInstanced` per (shader, blend)
pair, which is the direct consequence of having no vertex buffers (see 4.1). A
per-clip SRV would break that outright: binding a different texture per instance
is not something D3D11 can do, so every clip would become its own draw call and
the whole batching argument would be lost to a feature that clips are used less
than they are added.

So all clip frames live side by side in **one** texture at `t1`, sampled by `s0`,
and each instance carries its own rectangle. `MediaAtlas` starts at 1024 squared,
doubles to at most 4096 squared when full, shelf-packs with a one-texel pad so a
neighbour cannot bleed into a clip's edge, and drops clips unused for 300 frames.
The pad and the prune grace are both deliberate: the pad because a rectangle
landing on a neighbour's pixels shows up as a coloured fringe on one edge, and the
grace because a scene change leaves the previous scene's clips unused for one
frame and a clip that unloads and immediately reloads pays for a full decode.

Instance slots for a clip, all four of which the shader receives:

| slot | holds | written by |
|---|---|---|
| `A` | clip aspect, quad aspect, fit kind, flip Y | model, then renderer overwrites `A.x` |
| `B` | sharpen, gain, contrast, letterbox-transparent | model |
| `C` | spin, **has a decoded frame**, one atlas texel | model writes `C.x`, renderer the rest |
| `D` | the clip's UV rect | renderer only |

`E`, `F` and `G` are **dead slots** for clips: `VSOut` does not forward them, so
anything written there would be a control that moves and changes nothing.

The split is not decoration. The model's aspect is a placeholder of `1.0` which
the renderer replaces with the ratio the decoder actually produced, `C.y` is the
one flag that decides whether a clip draws at all, and `D` depends on which other
clips are on stage - none of which a saved project could know.
`MediaSourceTests` pins both halves: the model must leave `C.y`, `C.zw` and `D`
at zero, and the fit mode must arrive in `A.z` as that mode's own number.

### The enum and the shader are connected by a cast, so the test reads the shader

`MediaFit` is cast straight to a float and `PSMedia` compares it against
half-steps: `kind < 0.5` is Stretch, `kind < 1.5 || kind > 2.5` is Fit and
FitTransparent, and Cover is what is left over. There is no shared constant
between the C# enum and the HLSL, so reordering the enum - a one-line edit that
compiles cleanly - would swap Fit and Cover on every clip in every saved show,
with no error anywhere.

`The_shader_branches_on_the_numbers_the_enum_declares` therefore reads
`shapes.hlsl` **out of the embedded resource in the assembly that compiles it**
and asserts the three thresholds are `Stretch + 0.5`, `Fit + 0.5` and
`Cover + 0.5`. This test found its own author first: the initial version asserted
the raw enum values, the shader's half-steps made it fail, and the bug was in the
expectation rather than the shader. The fact that the check can fail at all is
what makes it worth having.

### The model half of a clip is almost empty, on purpose

`MediaSource` holds the *intent*: which file, at what speed, fitted how, with what
look. It holds no decoder, no atlas rectangle, and no way to report whether its
file opened - those are live COM and D3D objects owned by the graphics layer, and
a project file that depended on them would fail to deserialise on a machine
without the codec instead of showing a reason. It also has **no `Opacity`**:
`Color.Alpha` and `Layer.Opacity` already exist, and a third alpha on the clip
panel would be one more control that reads as meaningful and multiplies twice.

### Length is measured, not declared

A compressed MP4 on this machine publishes **no duration anywhere**. Not on the
media type, not through `GetPresentationAttribute`, and Vortice exposes no entry
point for it. So the length is whatever playing the clip through taught the
decoder: `MediaReaderStatus.DurationSeconds` comes from the last *read* sample's
own timestamp plus that sample's duration, which for `cycle.mp4` measured
2.10 + 0.10 = **2.20 s at 10 fps** - exact, not rounded.

The consequence reaches the user, and the panel says so rather than guessing.
`MediaAtlas.Describe` prints "length not yet measured" until the clip has been
played through once, and `ClipDurationSeconds` returns null. A panel showing a
length the operator could not act on would be worse than one that admits it does
not know yet.

### Where the position comes from

One formula, shared by both decoders:

```
seconds = offset + (clip paused ? 0 : show time) * speed
```

`Hold()` applies only when the show is itself stopped with no offset, or the clip
is paused with speed near zero and no offset - and it stops the *position* moving,
not the picture appearing, which is why both workers guard the upload with
`if (_hold && _frame is not null)`.

The worker's target folds from **what the show asked for** (`_targetUs`), never
from the position the reader happens to be at. Folding wraps only when `Loop`;
otherwise it clamps to `[0, duration - frame]`, so a non-looping clip parks on
its last frame instead of vanishing at the end.

Four defects were found here by the probe, all of the same family - the picture
and the intent disagreed, and nothing said so:

1. **Frames were stamped with the target.** `Publish` filed samples under
   `_targetUs` rather than the sample's own timestamp, so a frame fetched for one
   moment was recorded as belonging to another.
2. **Length was learned from the published frame.** A published frame can be a
   stale fallback, so the decoder could learn a length from a frame it had already
   shown. Length now comes from the last sample actually *read*.
3. **A non-looping clip did not clamp.** `Fold` wrapped unconditionally, so a clip
   with `Loop = false` looped anyway - the opposite of the operator's instruction,
   and invisible unless you watched it twice.
4. **End of stream published nothing.** Hitting EOS dropped the frame, so a clip
   that had ended went black instead of holding its last picture. EOS now keeps
   and publishes the last sample that existed.

### Hardware decode: measured, and on this machine it is not there

The application logs what `ID3D11VideoDevice` says at startup, and on this machine
it says:

```
video decode: hardware video decode profile list: H.264: software only,
HEVC: software only, VP8: software only, VP9: software only
(capability only; Media Foundation picks the decoder per file)
```

The device *does* exist — a missing `ID3D11VideoDevice` is reported as its own
sentence rather than as four zeroes, because "this GPU cannot decode H.264" and
"this adapter has no video decoder interface at all" send an operator to different
places. The four profiles are simply not in
`GetVideoDecoderProfileList`, so on this hardware clips decode on the CPU. That is
a measured negative, stated rather than hidden, and it is why the app never logs
"hardware accelerated" on the strength of having opened a video file: Media
Foundation chooses among the MFTs the system has registered and does not report the
choice back through the source reader.

The architecture is still right for a machine that does have it — decoding on the
GPU is a property of the MFT Media Foundation picks, not of our draw calls, so the
same clip on a machine with a hardware H.264 MFT uses it with no code change.

### 4.12 The output pass, and why the mask is in destination space

`OutputGeometry.Resolve` is pure CPU arithmetic and knows nothing about the GPU. It
turns an `OutputNode`'s four warp points and up to eight mask points into four
corners, up to eight mask points, a feather, and `IsPlainCopy`.

Three decisions in that file are load-bearing, and all three were found by a check
failing to fail.

**`IsPlainCopy` keeps the ordinary path ordinary.** An output with no warp, no mask
and no calibration takes a raw `CopyResource` and pays nothing. A mapping pass that
could not be switched off would be a worse bug than one that could not be switched on,
so both states are asserted.

**A degenerate corner pin falls back to the full frame and says so.** A quad with two
coincident corners can still span the whole frame, so a bounding-box test passes while
the bilinear map is singular along the collapsed edge - and the inverse solve then
fills the output with garbage. `HasUsableCorners` therefore checks every *edge*
(each longer than `MinEdge`) and the *area* (`|twiceArea| > MinArea`). Any failure
resolves to the full frame **and** reports `GeometryShape.Rectangle`, so the engine
takes the plain copy rather than paying for a solve that does nothing.

**Corners are matched, not assumed.** An operator drags handles in whatever order they
like, so `Corners` tries all 4! = 24 assignments and keeps the one with the least total
squared distance.

`output.hlsl` is a separate translation unit with its own `VSFullscreen` / `PSOutput`;
the duplicate entry names against `effects.hlsl` are harmless because they are never in
the same translation unit. Its payload rides the spare instance slots: `A` and `B` hold
the four corners, `C`-`F` the mask points, `G` = (count, feather, calibration, kind),
`TexRect` = (warp on, 1/w, 1/h, -).

- The warp is inverted by Newton iteration on the bilinear map, seeded at the identity.
  A symmetric trapezoid has a closed form; the general bilinear map does not, and the
  shader takes four steps.
- **The mask is evaluated in destination space.** The mask describes the wall, and the
  wall is where the picture lands. This is the one claim in the section that is easy to
  write wrong, so it is worth saying exactly how a check can fail to catch it: if the
  warp's Jacobian determinant is constant - a pure shear, which is what a parallelogram
  is - then the map preserves area, and a rectangle mask covers the *same fraction of
  the frame* in either space. Measured to two decimals: 12.50% either way. The rig has
  to have a **divergent** Jacobian before the two spaces can disagree. With one that
  does, destination space predicts 20.00% and source space 15.00%.
- The calibration grid is drawn from destination uv and is deliberately **not** masked,
  so it stays visible as a guide while a mask hides the picture under it.

### 4.13 The preview runs the output pass too

`RenderPreview` used to stage the composited target directly, which meant the preview
showed the picture from *before* the mapping. That is not a cosmetic gap: the operator
sets a corner pin by dragging handles over the preview, and a preview they cannot steer
by makes the whole feature unusable.

It now resolves the output's geometry per frame and, when `IsPlainCopy` is false, runs
the same `FrameRenderer.DrawOutput` into a second off-screen target and stages that.
The composited target is left intact so the plain path stays a plain copy - a preview
that always ran the pass would cost a full-resolution pass on a 30 fps readback for an
output nobody has warped.

Measuring the engine's routing decision took two attempts, and the first one was wrong in
an instructive way. A swap chain back buffer belongs to its swap chain and cannot be read
from outside the engine, so the alternative is a screenshot of the monitor. That was
dismissed here as unsound: the capture returned the desktop, which stays lit at *exactly*
the same pixel count whether the mask is on or off, so a check resting on it would pass
for the wrong reason. `PresentProbe` measured through `PreviewReady` instead, which is a
production path and honest about being an in-process measurement.

The capture was not at fault. `RenderShow` reads its monitor list from a field the render
loop fills on entry, and `RenderOnce` never starts that loop, so no monitor resolved, no
window was opened, and there was nothing on the screen but the desktop. The premise
"a screenshot measures the desktop" was true; the reason was a missing `RefreshMonitors()`
call, not an unreadable back buffer. A blank capture and a window that was never created
are indistinguishable from the pixels alone.

`PreviewReady` remains the right instrument for the geometry checks: it is float and full
precision, where a screenshot arrives quantised to 8 bits in display space and cannot
resolve a mask edge to within a pixel. The screenshot earns its place on the two-output
section, where the question is which screen carries which colour rather than where an
edge falls - and there it is the only instrument there is.

### 4.14 Driving frames offline

`RenderOnce` is documented as the synchronous path for offline use, and it was neither.
The constructor started the render thread unconditionally, so `RenderOnce` raced it: both
called `RenderShow`, both wrote `EngineStats`, both resized the same output targets and
drove the same `FrameRenderer` from two threads. D3D11's immediate context is not
free-threaded, so this is undefined behaviour rather than a flaky measurement.

It presented as a counting bug, which is what made it worth chasing: `ActiveOutputs`
alternated between 1 and 2 across consecutive frames while `LayerCount` stayed correctly
at 2. Two outputs cannot both increment the counter and leave it at 1, so the disagreement
was between two writers rather than in the arithmetic.

The fix is a constructor flag:

```csharp
public ShowEngine(bool renderInBackground = true)
```

The thread is started only when asked, and `RenderOnce` throws if it is alive. The check
is deliberately a throw rather than a no-op: a silent no-op would let the offline path
keep reporting numbers that a live engine contradicts.

`RenderOnce` also assembles its `FrameContext` exactly as `RenderLoop` does, which it did
not. It omitted `StrobeMaxHz`, leaving it at 0, and `SourceNode.StrobeFactor` reads a 0
cap as "no strobe" and returns 1 - so every offline render silently had strobe disabled,
and a check written against `RenderOnce` would have reported the feature broken. The
frame-boundary state it now steps itself (`_strobe.Configure`, `StepFlash`, `Audio.Advance`)
is stepped there because in this mode there is no loop to step it.

`PreviewFps <= 0` now means "do not throttle". The preview readback is throttled below the
output rate in the app because it stalls the pipeline, which is irrelevant to an offline
caller stepping frames milliseconds apart - and a single tick could swallow every frame and
leave the caller waiting for one that was never coming.

## 5. Getting pixels onto a projector

`OutputSurface` creates and owns a real Win32 fullscreen window per output:

1. `RegisterClassEx` with a `WNDCLASSEX` that has **every** field filled in.
   Omitting `hbrBackground` makes the struct 8 bytes short, which puts a wrong
   value in `cbSize`, which makes the class name read from the wrong slot, which
   makes `RegisterClassEx` fail with `ERROR_INVALID_PARAMETER` (87).
2. `DefWindowProcW` resolved with `LoadLibraryW("user32.dll")` and
   `GetProcAddress`, declared `CharSet.Ansi` with `LPStr`. Resolving it from
   `GetModuleHandle(null)` — the executable, not user32 — yields `NULL`, and
   every window creation fails.
3. A **float** swap chain: `R16G16B16A16_FLOAT`, matching the compositing target.
   An `R8G8B8A8_UNORM` back buffer with an `R16G16B16A16_FLOAT` render target
   receives nothing: `CopyResource` requires identical formats, and
   `CopySubresourceRegion`'s format conversion does **not** apply to a swap chain
   back buffer. Both calls return success and copy zero bytes.
4. `Move` must not pass `SWP_NOMOVE`, or repositioning is a silent no-op and
   multi-output ends up stacked in the corner.

A show reaches a screen only if it has an output that is enabled, is not the
preview, and resolves to a detected monitor. `OutputWiringTests` pins all three
conditions; the engine logs loudly the first time an output cannot be resolved,
because silent skipping is how a show renders to nothing while looking healthy.

## 6. Preview

The preview output is rendered off-screen at a lower resolution and frame rate,
read back through a staging texture, handed to the UI as BGRA bytes, and blitted
into a single `WriteableBitmap` with `WritePixels`.

No `Freeze()` — a frozen `WriteableBitmap` is immutable, so the second write
throws. The hand-over between threads is `PreviewPublisher`: one frame in flight,
taken by the UI thread out of a slot under a lock before it is written, so a
queued frame is never overwritten while WPF is still reading it and a backlog
cannot build up.

**The preview is rendered last, after every projector has been presented.** A
staging readback does not return until the GPU has finished everything queued so
far, so wherever it sits in `RenderShow` is where the pipeline stall lands.
Rendering it first put that stall in front of the projector's own frame — the
projector waited on the preview, which is the opposite of what the preview is
for. Going last also leaves the shared scratch target at the projector's size
instead of resizing it to the preview's and back again on every frame.

### Three bugs that all looked like "the preview is not working"

None of them raised. The engine rendered the preview, counted the frames, logged a
preview frame rate, and the status bar showed it; the operator looked at a black
rectangle.

1. **A same-sized frame was treated as a frame with nothing to publish.** The
   bitmap's byte count was only recorded when the bitmap was *created*, and the
   early-out that skipped the write was keyed on that count matching — which it
   did for every frame after the first, because the size only changes on a resize.
   The preview froze on frame one. `WritePixels` is also what marks the surface
   dirty, so skipping it is what stops the view repainting; the pixels are not
   "already on screen", they are what was last copied there.

2. **Alpha was written on the wrong scale.** The render target holds
   premultiplied colour and `WriteableBitmap` wants straight alpha, so the colour
   is divided back out by alpha — and then every channel is scaled to 0..255.
   Alpha arrives on a 0..1 scale, so it is the one channel that also needs the
   255. Rounding it with the same 0..255 clamp gave 0 or 1: a frame that was fully
   opaque in the render target arrived with an alpha byte of 1, i.e. 0.4% opaque,
   composited over a black border. This is now `ShowEngine.WriteStraightPixel`,
   pinned by `PreviewPixelTests` on exact bytes — a tolerance would hide a scale
   error of this kind.

3. **A source's motion was integrated once per draw target.** See below.

### Motion belongs to the frame, not to the draw

Spin and orbit are *integrated*: `SourceNode.Advance` adds `SpinSpeed * dt` to an
accumulator, rather than reading the angle off the show time. That choice is what
makes the integrator's call site load-bearing. `Advance` used to be called from
inside `RenderLayers`, which runs once per output — so a source on a layer carried
by the preview *and* by a projector was stepped twice per frame, and once more per
extra monitor. Turning the preview off halved the speed of the beams; adding a
second projector would have doubled it again.

It is now called from `StepSources`, once per frame, before anything is drawn.
`PresentProbe` measures the rate through the production `RenderShow`: 60
`RenderOnce` calls at a fixed 1/60 s must turn the spin by exactly `SpinSpeed`, and
with the per-draw call put back it reports roughly three times that.

This is worth stating as a general rule for this codebase: **anything that
accumulates state is stepped at the frame boundary and nowhere else.** A still
image cannot show a rate error, and a frame counter cannot either.

It is also the thing that sets the frame rate. An unattended run of the demo show —
seven layers, one screen output — settles at **29–37 fps with the preview at
15–22 fps**, and the heartbeat's `cpu` figure is 0.4–15 ms, so the wait is not the
submit path. A staging readback is a pipeline stall: the CPU cannot run ahead of
the GPU once it has asked for the frame it just drew. Halving the preview rate
would not help much, because the stall lands on whichever frame does the read.

The projector output is still correct at that rate — `PresentProbe` confirms pixels
land and the frame advances. But 60 fps is a stated requirement and this machine
does not reach it with the preview open, so it is recorded here rather than left
as a passing mention of a target. Two things are known and neither is done: the
readback is on the render thread, so it could move to a second thread with its own
device, and the preview is rendered at a lower resolution *and* a lower frame rate,
which means the same source geometry is rasterised twice per presented frame.

## 7. Verification: measure pixels, never trust a log line

This is the single most important practice in the codebase.

The D3D11 debug layer is not installed, so mis-marshalled descriptions return
`S_OK`, failed copies return success, missing state objects draw nothing, and
format mismatches copy nothing. **Every one of those produced a "healthy" log and
a black projector.** Log-based review missed all of them.

So there are three probes, and each one **self-tests its own readback before
issuing a verdict** — a probe that cannot prove it can see a known value has not
earned the right to declare a failure:

| Probe | Question it answers | Verdict |
|---|---|---|
| `RenderProbe` | Do the shaders compile and draw? | 47 checks, all passing. 71.1% of pixels lit, max 0.882, animation delta 0.0294, no NaN, 14/14 effects, **13/13 generators** each drawn alone and measured against its own analytic area |
| `PresentProbe` | Does the swap chain actually receive pixels, and does each projector get its own show? | 17.8% of the back buffer lit, peak 2.467, animation reaches it, present completes. Two displays: A pure red (255,0,0), B pure blue (0,0,255), each window over its own monitor at native resolution, each mask landing on its own projector |
| `ProjectProbe` | Does a saved project come back as a working show? | 183 055 bytes, **byte-identical to the pre-save render** (drift 0.00000), 3 scenes |

`ProjectProbe` is the one that catches the failures a file comparison cannot: it
renders the *reloaded* show and compares it against the original at the same
timestamp. A project that reloads perfectly and renders black still fails.

The same practice reaches into the UI, where there are no pixels to read. A WPF
panel is built for real and walked as a visual tree (`EffectPanelStructureTests`),
so "the panel builds one slider per knob" is a measurement rather than a claim, and
building it is asserted to have no side effect on the show.

**A probe that reimplements what it probes is a probe that can be wrong.** The
render path was an `if`/`else` in both `ShowEngine` and `RenderProbe`, and the
probe's copy had drifted — see §4.10. When a check can be expressed as a call into
the production code, it is.

### 7.1 Never derive an expected pixel count on paper

Four of the checks written for the new generators were wrong before the renderer
was, and in every case the renderer turned out to be right:

- `GridSource` and `WaveSource` both have a fixed `LocalHalfSize` of `(0.6, 0.6)`,
  which is a 768 x 432 px quad inside a **640 x 360** probe frame. The outer bands
  fall off the image and the lit area comes out under the nominal figure. The wave
  rig now scales its transform to 0.5 so the quad fits. A shape that does not fit
  its frame cannot be checked by area at all.
- The grid is isotropic in local units and **not** on screen: a cell is 48 x 27 px,
  so `LineWidth = 0.25` gives a line 12 px wide and 6.75 px tall. One pixel width
  used for both axes is a 20% error on the horizontal lines, which was the entire
  difference between a 0.773 ratio and a passing one. The expectation now uses
  `lwX` and `lwY` separately, with a 5% tolerance because a 6.75 px band rounds
  to 7 rows.
- The first spiral expectation came from a per-ray radius measurement, which is
  unreliable at the seam: `atan2` is -pi..pi, so the horizontal rays *are* the seam
  and a spiral offset by half a turn still looks like a single arm from there. It is
  now area against arc length - `pi*(r0+r1)*2*band` - plus radial reach and a
  crossing count, and none of those three can be satisfied by a half-turn shift.
- The grid's centre row and centre column sit exactly *on* a grid line, so a pitch
  measured there comes back as one solid run. That check was deleted in favour of
  counting runs on the first row that has several.

A wrong expected value is worse than no check. It either fails a correct renderer
into a false alarm, or — once someone "fixes" it by loosening the tolerance — passes
a broken one. Every expected count now comes from a formula written next to the
threshold that consumes it, so a reviewer can see whether the formula or the
tolerance is the thing that moved.

### 7.2 A capture that returns the desktop is not proof the screen is unreadable

The two-projector section reads real monitors, and getting there first required
unlearning a conclusion that had been recorded as fact. Screenshots of a projector had
been dismissed as unsound because they returned desktop pixels that did not change when
the mask was toggled. That observation was accurate and the inference was wrong.

`RenderOnce` reads its monitor list from a field the render thread fills on entry, and
`RenderOnce` starts no thread. With no `RefreshMonitors()` call, `ResolveMonitor` returned
null for every output, no window was created, and the screenshot had nothing to see but
the wallpaper. **A missing method call and an unreadable back buffer produce identical
pixels**, and only the enumeration distinguishes them - which is why the section starts by
printing what the engine sees.

The lesson generalises past this codebase: when a measurement of an external surface comes
back suspiciously uniform, check what was asked of it before concluding what the surface is.
A black screen is evidence about the screen only once something is known to have drawn to
it.

Two further traps in the same section, both of which produce confident nonsense:

- **`BringWindowToTop` is not enough.** It orders a window within its own process's band,
  so the operator's editor and file browser stay on top of the projector output, and the
  capture returns *those* - as plausible-looking wrong colours. `HWND_TOPMOST` is the only
  way one process puts a window above another's.
- **Screenshot thresholds are display units.** A screenshot is gamma-encoded and
  quantised to 8 bits, so 12/255 is roughly 0.0035 linear - not the 0.02 the float
  buffer uses. Reusing the float threshold would classify a dark projector's own
  background as lit.

## 8. Safety

The strobe cap is enforced in **two independent places**, because one is not
enough to be trusted:

- `SourceNode.StrobeFactor` clamps the requested rate to `FrameContext.StrobeMaxHz`.
- `StrobeLimiter` gates discrete transitions, including the white-flash latch.

`Show.StrobeCapHz` clamps on read, so a hand-edited project file or a file from a
future version cannot raise the ceiling above `StrobeLimiter.AbsoluteMaxHz`. The
cap is a safety limit, not a preference, so it is enforced at the point of use
rather than trusted from the file. The operator is warned when the cap exceeds
8 Hz, the frequency at which flashing is generally considered a risk.

**SchoolVJ drives pixels only.** It contains no laser hardware control of any
kind and never will — the "laser look" is entirely produced by the beam shader.

## 9. Persistence

`*.schoolvj.json`, written atomically through a `.tmp` file so a crash cannot
destroy an existing project. `IsPreview` is persisted: if it were not, a reloaded
project would turn its off-screen preview into a second fullscreen window and the
operator preview would go dead. `OutputWiringTests` and `ProjectProbe` both cover
that round trip.

## 10. Known dead ends, recorded so they are not retried

- **Structured buffers + input layout** — works, but needs a layout that must
  match a C# struct byte for byte. Replaced by the instance texture (§4.1).
- **A column per instance in the instance texture** — looks correct, cannot be
  uploaded from a contiguous array, and is silently correct only for single-instance
  batches. Use a row per instance (§4.1).
- **Resolving `DefWindowProc` from the executable's module** — `NULL` wndproc,
  every window creation fails. Use `LoadLibraryW("user32.dll")`.
- **`CopySubresourceRegion` to convert swap chain formats** — the conversion
  does not apply to a back buffer. Make the swap chain float instead.
- **`KeyGesture` in WPF `InputBindings`** — throws for nearly every
  modifier-free key. Hotkeys are dispatched from `OnPreviewKeyDown` instead, which
  also makes them fire regardless of which control has focus.
- **`InvariantGlobalization=true`** — breaks WPF `StringFormat`. It is set only
  in `Directory.Build.props`, and explicitly `false` for the app.
- **Trusting `GetDescription` or a copy call's return value** — see §7.
- **PowerShell `Add-Type` for window-class calls** — returned misleading results.
  Build probes as real projects and run them with `dotnet run`.
- **UI Automation against the running app** — it perturbs the app: invoking
  controls in this build was observed to trigger a blackout and close the window.
  Verify with the probes and unattended log runs, not by clicking.
- **An immutable struct with no `[JsonConstructor]`** — `Color3` is a `readonly
  struct`, so it always has an implicit parameterless constructor, and
  `System.Text.Json` picks *that* one, leaving the get-only `R`/`G`/`B` with nothing
  to write into. Every effect tint deserialised as `(0, 0, 0)`: a colourised layer
  reopened as a black rectangle, with a valid file, a valid model, no error, and a
  wrong picture. Found only because the demo show grew an effect, so for a full
  phase no project on disk had ever contained a tint. `[JsonConstructor]` names the
  three-argument constructor explicitly.
- **`JsonSerializer.Serialize(node, node.GetType(), ...)` for a polymorphic node** —
  writes no discriminator, because the `[JsonPolymorphic]` attributes are on the base
  class and serialising a concrete type tells the writer there is nothing to
  disambiguate. Reading it back as the base type throws. Pass the *declared* type,
  which in a project file is what `ShowState.Sources` is anyway.
- **Shifting a polar coordinate by a whole turn to make it non-negative** — the
  obvious fix for `atan2` returning −π..π, and it puts the arm at half its radial
  range: hub a quarter of the way out, last quarter off the quad. Half a turn is
  what maps the range onto `[0, turns]`.
- **`max` where `min` belongs** — invisible to every run-count check, because the run
  count is identical. See §4.7.1.
- **An expected pixel count worked out on paper** — see §7.1.
- **Reimplementing the render path inside a probe** — see §4.10.
- **Hand-rolled WIC for still images** — written, debugged, abandoned. GDI+ via
  `System.Drawing.Common` 8.0.10 decodes PNG/JPEG/GIF/BMP/TIFF/ICO in a few
  lines and owns its own thread. The WIC interop was the only code in this
  project that crashed the process rather than throwing: the vtable slots for
  `GetFrameCount` (10) and `GetFrame` (11) returned garbage, and slot 13
  returned `S_OK` with a null frame. There is no `Vortice.WIC` package on
  NuGet, `Vortice.MediaFoundation` exports no WIC types, and the Windows SDK
  `Include` directory is absent on this machine, so none of it could be checked
  against a header. Slot numbers for the record: `CreateDecoderFromFilename` 3,
  `CreateFormatConverter` 10, `GetFrameCount` 10, `GetFrame` 11, `Initialize`
  3, `GetSize` 4, `CopyPixels` 9. A `Slot<T>` helper must take the **value** of
  a vtable entry, not its address.
- **`SetCurrentPosition` on a Media Foundation source reader** — a measured
  **no-op on this machine**. Every seek returns without error, sets no flag, and
  answers with the frame at 0.2 s. Seeking past the end is worse than useless: it
  throws `MF_E_INVALID_POSITION`. So backwards seeks and forward jumps both
  reopen the reader and read forward, which is slower and also means **a clip's
  length is only learned after a full play-through** — a clip scrubbed to the
  middle and left alone never learns its length. Reading forward is the only
  positioning that works, and the code is written around that rather than
  pretending otherwise.

## 10.1 Audio: what WASAPI actually did, measured

The audio layer is hand-rolled COM interop with no Vortice equivalent, and almost
every interesting fact about it was a measured one. Five of these are the kind of
finding that a correct-looking declaration will not tell you.

**Three declarations were wrong, all in the same way: too many parameters.**

| Declared | Real | Symptom |
|---|---|---|
| `EnumAudioEndpoints(flow, mask, out devices, out count)` | `(flow, mask, out devices)` | The extra `out uint count` was never written. A poisoned `0x5A5A5A5A` survived untouched, which is a plausible-looking four billion endpoints rather than an error. |
| `IAudioClient.Initialize(share, flags, buffer, periodicity, ref format, ref session)` | `(share, flags, period, sessionConfig)` | Access violation. See below. |
| `IMMDeviceCollection` absent entirely | — | The count parameter was the only thing stopping an array-walk over a single object. |

The `EnumAudioEndpoints` case is the instructive one: on x64 the extra argument spilled
onto the stack where the callee never looks, so the call *worked*. Only the count was
missing, and the count was the one thing the loop was sized by.

**`EnumAudioEndpoints` returns a collection, not an array.** The out-parameter is an
`IMMDeviceCollection**` — one pointer to one object. The first implementation walked it
as an array of endpoint pointers, which produced 24 plausible 16-byte-aligned addresses
that all answered `E_NOINTERFACE`. Asking the collection for its own `GetCount` is the
correct route regardless, and here the only one that worked: **17 playback, 7 recording**.

**Every endpoint on this machine refuses `QueryInterface` for `IID_IMMDevice`.** All 24,
including the single Active one. So do they refuse `IID_IMMEndpoint`, `IID_IAudioClient`,
and the enumerator's own IID. `IID_IUnknown` succeeds. The vtable is `MMDevApi.dll`'s
own — not a CLR trampoline — and `GetId`, `GetState` and `Activate` all answer correctly
when their slots are called directly.

The consequence is that a `[ComImport] IMMDevice` cannot be used at all, and neither can
a typed `out IMMDevice?` out-parameter, because the runtime QIs for the declared
interface *before* the caller sees the HRESULT and turns the refusal into an
`InvalidCastException` whose message blames the interface. `DeviceRef` holds the raw
pointer and calls the documented slots; `Item`, `GetDefaultAudioEndpoint` and `GetDevice`
all take `out IntPtr`.

**An endpoint id contains no name.** `{0.0.0.00000000}.{GUID}` for playback,
`{0.0.1.00000000}.{GUID}` for recording. The segment before the GUID reads like a
friendly name and is a constant placeholder — the earlier `ShortName` returned the eight
characters `00000000` for every device on the machine. The real name is
`PKEY_Device_FriendlyName` in the property store, reached through `OpenPropertyStore` and
`IPropertyStore::GetValue`, and the `PROPVARIANT` result must be released with
`PropVariantClear` or it leaks once per endpoint per device-list refresh. After the fix
the list reads `Lautsprecher (Realtek(R) Audio) [Active]`, `Stereo Mix (Realtek(R) Audio)
[Disabled]`, and so on.

**`IAudioClient::Initialize` ends the process on this machine.** A hardware access
violation inside `AUDIOSES.dll`, confirmed twice over: through the runtime's own COM
marshaller, and independently through a hand-rolled vtable delegate. It survives every
argument combination tried — share mode shared and exclusive, flags none and `LOOPBACK`,
device periods of 0, 10000 and 100000, and a null, a zeroed and a correctly sized session
configuration. Adjacent methods on the same vtable succeed, so the declaration is right:
`GetMixFormat` reports IEEE float 48 kHz stereo and `GetDevicePeriod` reports
106667/30000.

**It cannot be caught.** Not with `try`/`catch`, not with
`[HandleProcessCorruptedStateExceptions]`, and not with
`legacyCorruptedStateExceptionsPolicy` — all three tried, all three left the process
dead. A native access violation is not a managed exception, and .NET 8 has no way to
survive one. The only isolation is another process, which is why `AudioProbe` opens its
client in a child process and reads the verdict back from the exit code: `0xC0000005` is
the status a faulted process reports, and matching it turns "the probe stopped printing"
into a line in a report.

The consequence for the product is worth stating plainly, because it is a real risk and
not a theoretical one: **a show that must not die on a broken sound card needs audio
capture in a separate process.** 16 of 17 playback endpoints here are invalidated
(`GetState` = NotPresent, `Activate` → `AUDCLNT_E_DEVICE_INVALIDATED` = `0x88890004`),
so this is what a machine with a sick audio stack looks like, and a Bluetooth headset
switching mid-show is a realistic way to reach it.

**What is verified.** The band analyser is fully measured and needs no hardware: a
full-scale sine reads its own amplitude in its own band and ~0 elsewhere (1 kHz @ 0.5 →
mid 0.500; 60 Hz @ 0.8 → bass 0.800; 4 kHz @ 0.8 → treble 0.800), level RMS reads 0.7064
for a full-scale sine, silence reads exactly zero, and a 100 Hz tone leaks into treble by
a factor of 1.4 million.

**What is not.** The capture path end to end: no tone has yet been heard through a
loopback, because no client can be initialised here. The DSP is verified; the plumbing
around it is verified as far as `Initialize`, and no further.

### The frequency axis was wrong, and nothing else could see it

Worth recording as a class of bug, because it is invisible to every check that exists
except one.

The bands are *summed over a range*, so they read correctly even when the bin edges are
wrong: doubling every edge can move a tone's bins and a band's bins in ways that cancel.
The spectrum has no such slack — a tone has to land in the bin its own frequency names —
and the spectrum is what the UI draws.

`HertzPerBin` was `SampleRate / RealBins`, and `RealBins` was `(Count + 1) / 2`. Both
assumed the array held a full-length transform with a mirrored second half. It does not:
a transform of `N` **real** samples can only produce `N/2 + 1` distinct bins, and that
is exactly what the analyser sends. So the axis was halved *twice* over — `RealBins` said
513 where there were 1025, and `HertzPerBin` said 46.875 Hz where it is 23.4375 — which
put the last bin at 48 kHz instead of the 24 kHz that Nyquist requires and **doubled
every frequency the show reported**. The panel still drew bars that moved with the music.
The only symptom was that a hat landed on the bass meter.

It was found by a test that put a peak at a *stated frequency* and then read the bar back
off the strip to ask what frequency that bar stands for:

```
100 Hz tone reads back at its own frequency   peak bin 4 of 1025 reads   93.8 Hz
1000 Hz                                     peak bin 43 of 1025 reads 1007.8 Hz
5000 Hz                                     peak bin 213 of 1025 reads 4992.2 Hz
12000 Hz                                    peak bin 512 of 1025 reads 12000.0 Hz
the last bin is Nyquist, not twice it        1025 bins at 23.438 Hz each puts the last
                                            bin at 24000 Hz, and the rate is 48000
```

A hard-coded bin index would have passed forever, because it would have encoded whatever
the axis currently was. **Where the peak is placed is the assertion; where it comes out
is the measurement.** The panel test and `AudioProbe` section A1b now both do this, at
48 kHz and at 44.1 kHz, because endpoints negotiate and a fixed axis is wrong on one of
them.

### 10.3 Two build-level traps that make verification lie

Both of these produced a fully green run of code that was wrong, and both were found
only by being suspicious of a number that should have been impossible.

**Editing a `.hlsl` file does not necessarily rebuild the shader.** `SchoolVJ.Graphics`
embeds `Shaders\**\*.hlsl` as resources, and building the *dependent* project can leave
the previously built `SchoolVJ.Graphics.dll` in place. The probe then runs against the
old shader while the file on disk is the new one, and nothing says so. The symptom is
recognisable once seen: every projection-mapping check at once reports `99.87%` lit with
`median 0.464` - the rig itself stops being a flat white frame, which is impossible if
the rig code is unchanged. Fix: `dotnet build SchoolVJ.sln -c Release -t:Rebuild`. **Any
time a shader's behaviour changes unexpectedly, rebuild before believing anything.**

**"0 Warnung(en)" on an incremental build is not evidence of a clean build.** An
incremental build skips projects whose inputs are unchanged, so their warnings are not
re-emitted. Four real warnings had been sitting in the tree the whole time - a null
literal into a non-nullable parameter, two CS0420s on a `volatile` field that is only
ever reached through `Volatile.Read`/`Write` (so the keyword was never doing the work),
and an assigned-but-unused local. `-t:Rebuild` surfaced all four. The project's bar is
zero warnings; the only way to know it is met is to measure it on a rebuild.

## 10.2 Audio capture lives in another process, and the panel is the reason

`IAudioClient::Initialize` cannot be caught on this machine (§10.1), so it cannot be
allowed anywhere near the render thread. `SchoolVJ.AudioHost.exe` is a separate process
that owns nothing but the audio capture; `AudioFeed` on the render thread owns a named
pipe and reads what the host publishes.

```
  render thread (ShowEngine)              SchoolVJ.AudioHost.exe
  ─────────────────────────               ───────────────────────
  AudioFeed.Start(SystemAudio)
    creates the pipe  ─────────────────►  connects, opens the endpoint
                                          analyses, publishes
  reader thread ◄──── status, levels ──     kind 1, kind 2
  FrameContext.Audio = Advance(dt)          (length-prefixed, UTF-8, little-endian)
  AudioPanel reads Now, never Advance
```

Three decisions here are the ones worth arguing about.

**Why a pipe and not a file.** A file is polled, so it cannot say "the levels changed"
and every reader invents a staleness rule. A pipe delivers, blocks, and *ends*: when the
host dies the read returns end-of-stream, which is a definite event rather than an absence
of data. That distinction is the whole design — a feed that cannot notice its writer dying
would freeze the show on the last bass reading it happened to see.

**Why the pipe server reads.** The host is the client and it writes, so the server reads.
The reverse is the natural-looking mistake — the side that *creates* the pipe looks like
the side that talks — and it fails at the first `Read` with `Stream does not support
reading`. That is at least an answer rather than silence, which is how it was found.
The reader also has to `WaitForConnection` before reading, because the pipe exists before
the host does; skipping that fails with `Pipe hasn't been connected yet` on any machine
slow enough to lose the race.

**Why the spectrum is always sent.** An earlier design had the host skip the spectrum
unless some modulator had asked for a point along it. That is about 4 KB per analysis
against ~30 bytes, and it saved nothing worth a flag threaded through three layers and a
second reason for the host to restart. So it is always on, and the reason is a comment at
the call site rather than a conditional.

### The audio panel exists because audio fails four ways that look identical

From the projector, all four of these are the same picture: a dark beam and a silent
meter.

| What is wrong | What the panel says |
|---|---|
| No host running | `the audio host stopped with code …` |
| No endpoint at all | `no capture endpoint is available` |
| The endpoint refuses to open | the host's own sentence, read down the pipe |
| The host opens and hears nothing | `listening to <device>`, meters at zero |

So the panel is one combo, four meters, a logarithmic spectrum strip, and **a status
sentence in the host's own words** — and the log gets the same line. The meters are drawn
even when nothing is listening, because an operator turning audio on for the first time
needs to see it doing something before they build a show on top of it; a flat panel says
nothing about whether the fault is the setting or the show.

The strip is logarithmic, not because it looks better. The bins are evenly spaced in
*frequency*, so a linear grouping leaves almost every bar empty and jams all the
information into the first three, which is a picture of nothing. And each bar shows the
**peak** in its range rather than the mean, because that is what a spectrum analyser
shows; an average would make a bass note's tail light the whole low end.

`AudioPanel` is measured as a laid-out control rather than asserted about as an object —
ten tests that call `Measure`/`Arrange` and then ask what came out. A `UniformGrid` asked
for zero columns, a resource lookup that returned nothing, a panel whose height resolved
to zero: none are type errors, all would show an operator an empty box, and none would be
caught by a test that only checked the object exists.

### What the failure actually looks like, measured end to end

`AudioProbe` section A4 runs the production `AudioFeed` against a real host process, which
is the only way to check this path without a working sound card. On this machine:

```
feed status:  the audio host hit an access violation in the audio driver - this machine's
              audio stack faults when a capture is opened, so nothing can be heard.
              The show is unaffected.
analyses:     0
probe survived: yes, which is the result being measured
[PASS] the feed does not claim audio it does not have
[PASS] turning audio off silences the feed at once
```

Both outcomes count as passing — audio flowing on a healthy machine, a named failure here
— because the checks are about the feed, not about the audio stack. What must not happen
either way is a feed that reports audio reactivity it does not have. That sentence is the
one the isolation bought.

## 10.4 Tempo and the beat grid

The request behind this section is one sentence long: **a small flash on every beat, and the
lasers moving more slowly on a slower song.** Neither half can be built from a BPM number
alone. A flash needs *phase* - where the next beat is, to a few tens of milliseconds - and a
BPM number measured ten times a second cannot place anything inside a 469 ms beat. So the
feature is two measurements and two clocks.

### The measurement runs at the hop rate, and that was not true before

`BandAnalyser.Push` analysed once per call. Every capture on this machine hands over whole
driver buffers - 4800 samples for a 100 ms winmm buffer - so nine hops arrived in one call
and eight were never looked at. Measured: **33 analyses in six seconds where 562 were
possible**, with the 43 ms window sliding forward 100 ms at a time, leaving 57 percent of the
audio unanalysed. Nothing noticed, because the numbers that came out were plausible: the
level was the block's own and the bands were the last 43 ms of it. What could not work was
the beat, because 10 Hz is a tenth of a beat at 128 BPM.

`Push` now splits a block at hop boundaries and analyses every complete hop, returning the
last snapshot. One second of 100 ms buffers is 93 analyses, which is what the hop rate says
it should be (93.75/s), and it is checkable without a sound card - `AudioProbe` A8 does
exactly that, and the falsifier (analyse once per call) turns it into 10.

### The tracker: onsets, autocorrelation, phase

`TempoTracker` lives inside `BandAnalyser` and is fed every analysed spectrum. Only three
scalars leave it - BPM, phase, confidence - so nothing downstream needs a spectrum to know
the tempo.

* **Onsets from spectral flux, weighted to the low end.** A beat is an event, not a level:
  what a kick, a snare or a stab have in common is that energy appears where there was
  little. Summing the positive change per bin finds them without deciding in advance that
  the beat is a kick. The sum is weighted `1/(1+(f/700 Hz)²)`, and that weight is not a
  detail: measured on a synthetic kick-plus-hats track, the unweighted flux from the hats
  was **69 against 22 from the kick**, and the tracker reported **140 BPM for a 70 BPM
  song**, phase-locked to a hat. With the weight, the same track reads 70.07.
* **Period from autocorrelation, with a tempo prior.** The onset envelope is correlated with
  itself over lags from 60 to 200 BPM, each correlation multiplied by a log-normal prior
  centred at 125 BPM. The prior is what decides between a tempo and its double when both
  correlate; the parabolic interpolation around the peak is what makes 128 read as 127.98
  rather than 127.3, because a lag can only be a whole analysis.
* **Phase from the first harmonic.** The period says how often, not when. The argument of
  the onset envelope's first Fourier harmonic at the beat frequency is the grid's offset, and
  it is stable against a missed onset because every other onset still votes. An onset is
  timestamped one analysis *earlier* than the one that first sees it, since that is the last
  analysis that provably did not contain it; without that correction the grid sits about
  20 ms late, which is the difference between a flash that looks on the beat and one that
  looks almost on it.

Measured through the production analyser, in 4800-sample blocks, 16 seconds per track
(`AudioProbe` A8):

| track | measured | error | grid error |
|---|---|---|---|
| 70 BPM kick | 70.07 | 0.10 % | −4.8 ms |
| 90 BPM kick | 90.00 | 0.00 % | −6.2 ms |
| 128 BPM kick | 127.98 | 0.02 % | −5.5 ms |
| 140 BPM kick | 140.21 | 0.15 % | −1.9 ms |
| 174 BPM kick | 174.46 | 0.27 % | +0.6 ms |
| 70 BPM + off-beat hats | 70.07 | 0.10 % | — |
| 128 BPM + off-beat hats | 127.97 | 0.02 % | — |
| 174 BPM + off-beat hats | 174.47 | 0.27 % | — |
| a sustained chord | no lock | — | confidence 0.03 |

### The known limitation: the metrical level

A song whose kick is on 1 and 3 and whose snare is on 2 and 4 repeats its pattern every two
beats, so its autocorrelation peak is at **half the tempo**: 128 BPM reads as 64. Resolving
that needs the listener's knowledge that a snare is a beat and a hi-hat is not, and the
measurement says the two are indistinguishable at the onset level - the autocorrelation one
beat out is 0.27 for the backbeat and 0.28 for the hats of a 70 BPM track, while every rule
that would pull the backbeat up to 128 also pulls the 70 BPM track up to 140. The tracker
therefore reports the half level, which flashes on every other kick and halves the motion
speed. It is honest about being a lock (confidence 1.00), because it is locked - to a
metrical level. `TempoTrackerTests` pins down the part that must not break: the answer is
always the tempo or its half, never a number unrelated to the music.

### The clocks: a PLL for the beat, an integrated clock for motion

Ten measurements a second cannot place a flash inside a beat that lasts a twentieth of a
second, so `BeatClock` runs at frame rate and is *steered* by the measurements. Each one
corrects a fraction (0.35) of the phase error, rejects a jump of more than a quarter beat as
a different answer rather than a correction, and adopts a tempo change of more than twenty
percent whole - holding a 90 BPM grid through a change to 140 would leave the flash on the
wrong side of the beat for as long as the song lasted. The pulse is an exponential envelope
(110 ms) rather than a flag, because a light that is on for exactly one frame at 60 Hz is
invisible on most projectors.

`MusicClock` advances `dt × tempoScale`, so motion follows the song while **keyframes, the
timeline and media playback stay on real time**. A dissolve that takes two seconds must take
two seconds; only motion is musical. The clock is integrated rather than computed as
`time × scale`, because a re-lock would otherwise multiply the whole history by a new number
and teleport every spinning beam.

`FrameContext.MotionTime` and `MotionScale` carry both into the renderer. `OscillatorModulator`
and the sway/pulse shapes read `Motion`, so every oscillator follows the tempo without any
generator knowing that tempo exists; `SourceNode.Advance` takes the ratio directly for the
two things that accumulate - spin and orbit - because an angle cannot be re-evaluated from a
clock. With no lock the ratio is exactly 1, so a silent machine renders as it did before.

### Safety

The beat flash is a fraction of the frame, **capped at 0.35** at the point of use, not at
the slider: a hand-edited project file cannot make it a full-frame strobe. Reduced motion
multiplies it by 0.4 rather than removing it, for the same reason the strobe gate does.
It cannot approach the strobe cap either - the tracker reports at most 200 BPM, which is
3.3 flashes a second, below the 8 Hz warning threshold and far below the 12 Hz default
ceiling - and it is deliberately not run through the one-shot strobe limiter, which would
swallow it.

## 11. Phase status

| Phase | Scope | State |
|---|---|---|
| 1 | Beam/circle/rectangle/solid/gradient generators, layers, 7 blend modes, one fullscreen output, preview, performance pads, scenes, hotkeys, project files, strobe safety | **complete** |
| 2 | GPU post effects | **complete** — 14 per-layer effects, the EFFECTS panel, the instant-look pad, round-trip coverage |
| 2b | More generators, media clips | **complete** — 13 generators (5 original + Polygon, Grid, Line, Spiral, Tunnel, Wave, Noise, Plasma), each with analytic area checks in the probe. Media: MP4/MOV/WebM video and PNG/JPG/GIF stills through one atlas, four fit modes, four positioning defects found and fixed, clip operator UI, 19 media tests. Still open: 60 FPS with preview enabled, and the beam's over-padding |
| 2c | Preview correctness | **complete** — three defects found by measurement, all of which presented as "the preview is not working" while every counter stayed healthy: a same-size early-out that skipped every write after the first, an alpha channel written on a 0..1 scale as if it were 0..255, and a source's motion integrated once per draw target instead of once per frame (§6). 574 tests at the time |
| 3 | Audio reactivity, timeline, MIDI | **audio reactivity complete** — the engine, the UI panel, and the modulators (`Audio` and `Envelope`) are wired and measured; capture runs in an isolated process because `Initialize` faults here (§10.1, §10.2). The frequency axis was found wrong by a panel test and fixed (§10.1). **Timeline editor in** - keyframe tracks over the show clock, playhead drag, play and loop. **MIDI is the one item never started**: no code exists for it, not even the controller abstraction. Beat and tempo are measured against synthetic tracks (§10.4): 70–174 BPM within 0.3 percent and the grid within 7 ms, with the beat flash and tempo-following motion wired into the engine and the Settings panel |
| 4 | Projection mapping, corner pin, calibration, masking | **renderer complete (4a)** - `OutputGeometry` with exhaustive corner matching and a degenerate-quad fallback, `output.hlsl` (Newton-solved bilinear warp, destination-space mask with feather, calibration grid), `FrameRenderer.DrawOutput`, the per-output `IsPlainCopy` branch in `PresentSurface`, and the preview running the same pass. Measured by 34 geometry unit tests and 15 pixel checks, each proven to fail when the behaviour it guards is re-injected (S4.12). **The MAPPING panel is in** - dragging the four corner and mask handles over the preview, each point an animated parameter |
| 5 | Multi-output beyond one monitor | **verified on two displays** (1920x1200 @60Hz primary, 2560x1440 @144Hz, side by side, both on the AMD Radeon). 6 checks in `PresentProbe` covering enumeration, window placement, per-output sizing at native resolution, per-output layer assignment, and per-output geometry; the last four each proven to fail when re-injected. Two engine defects found and fixed on the way: `RenderOnce` raced the render thread, and it omitted `StrobeMaxHz` so offline renders had strobe silently disabled (S4.14). App-side: an unresolvable monitor pin now falls back to the first usable display and says so, and the log lists every display with its state |
| 6 | Polish, packaging | **partly in** - beat flash, tempo-following motion, the BPM readout and the two Settings controls. Open: packaging, the DPI manifest, the full baseline with a beamer attached |

## 12. The UI is not a mirror of the model

Two panels in this window are generated and two are hand-written, and the difference
is not accidental.

**Generated: the source parameters.** `ParamInspector` reflects over the concrete
generator type, so a new generator gets its sliders for free. The exception is
anything on the base `SourceNode`, which the inspector deliberately skips, so those
must be listed by hand — that is how `StrobeHz` and `StrobeDepth` shipped with the
cap enforced in code and the rate unsettable from the window. `ParamInspectorCoverageTests`
is the guard: every base-class property must be on the list.

**The list of generators is also generated**, from `SourceCatalog`. Thirteen
per-generator Add buttons do not fit the SOURCES panel, and a hand-maintained
catalog is worse than a hand-maintained button row: the first version had a test that
enumerated five generators by hand, so Polygon, Grid, Line, Spiral, Tunnel, Wave,
Noise and Plasma all shipped with *no* panel coverage — the exact failure that file
exists to prevent. The picker, the default colours an operator gets when they press
Add, the shader-compile sweep and the coverage theories all read the one table now, so
a generator cannot be half-wired. `SourceCatalogTests` closes the loop from the other
side: catalog and `[JsonDerivedType]` table must agree in both directions, every
entry must survive a real `ShowState` round trip with its parameter values intact,
factories must hand out independent instances, and every generator must write a
finite instance with a positive quad.

The geometry half of that test goes through `SourceNode.WriteInstance` rather than
reading `LocalHalfSize` and `LocalPadding` directly, because `WriteInstance` is what
the renderer consumes and it is where the margin is multiplied by the transform
scale. Checking the properties would test the inputs, not the output.

**Hand-written: the effect knobs.** They cannot be reflected over. The renderer packs
all fourteen effects into the same four instance slots and dispatches on a kind, so
`Amount` is a radius in pixels for Blur, a strength for Bloom, a rotation in degrees
for Hue and an *axis* for Mirror. `EffectLabels` is therefore the single place that
knows which slot each effect reads, and it is checked in both directions —
`EffectPanelCoverageTests` fails if a listed knob does not resolve to a real
parameter, if a title is a code identifier, if a default falls outside its own range,
or if the panel offers a tint the shader ignores.

Hand-written means a control can go missing, so the panel is also **built and
inspected as a visual tree** in `EffectPanelStructureTests`: one strip per link, one
slider per listed knob, three sliders for a tint, and a combo box instead of a
slider for Mirror's axis. Those tests run on an STA thread, because constructing a
WPF `Slider` touches the input manager and fails outright otherwise.

**The EFFECTS pad owns exactly the links it added.** A pad is the one control a VJ
reaches for without looking, so its contract is that pressing it twice is a way
back. Clearing every chain on the way out would destroy the operator's own work, and
the usual way this goes wrong is the reverse — pressing twice adds two chains and
the pad can never be turned off. `PerformancePads` keeps a list of the ids it added
and removes precisely those, and forgets them on a scene load or project open so a
new show never inherits stale references.

**Hand-written: the clip transport.** `MediaPanel` sits above the generated sliders
when the selected source is a clip, because two things about a clip cannot be
sliders. Choosing the file needs a real file dialog — the point is that the
operator does not have to know where on disk their footage lives — and the state of
the decoder is an *answer*, not a setting. So the panel carries the path, Fit, Loop
and Pause, and a status line. `Speed` and `Offset` are deliberately **not**
repeated there: they are `AnimatedParam`s like any other, so the generated panel
already gives them sliders *with modulators attached*, and a second plain slider on
the same value would give the operator two controls with different lifetimes and no
way to tell which one a modulator follows.

The status line is the part that earns its place. A clip that fails to open draws
nothing, and a layer that draws nothing is indistinguishable from a layer that was
never switched on — the only thing standing between that and a dark projector with
no explanation is a sentence saying why. So `ShowEngine` publishes a
`ClipReport` per clip four times a second and the panel reads that, rather than
inspecting the model, which knows nothing about decoders. The report is a
**published snapshot, not a live query**: the atlas and its decoder threads belong
to the render thread, so the UI thread can only read what was last said. When
nothing has been published the panel says "waiting for the renderer" rather than
showing the model, which would read as "everything is fine".

Two supporting decisions came out of that. Clips that fail to open are logged from
the engine's publish loop, not from the panel, so a clip the operator never clicks
still says so — the log is the only place that sees every clip in the show. And
`ShowEngineHost.Note` queues lines raised before the operator window exists and
replays them in `AttachLog`, because otherwise "this GPU cannot decode H.265" is
written to a file nobody opens.

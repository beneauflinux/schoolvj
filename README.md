# SchoolVJ

A real-time graphics engine for live light shows, built around one idea: **an
ordinary school projector is already a programmable light source.** Point two of
them at a dark wall, drive the brightness and position, and you have a moving light
rig. SchoolVJ is the software that sits between the operator and the wall.

This is a genuine renderer. Generators are evaluated as real light — analytic beam
falloff, cores, halos, hot spots — and composited on the GPU in HDR. It is not a
video player, not a slide projector, and not a clone of anything.

> **SchoolVJ drives pixels only.** It contains no laser hardware control of any
> kind and never will. The laser *look* is produced entirely by the beam shader.

---

## Status

**Phases 1–5 are complete and measured, and the beat feature is in.** Phase 6 (polish and
packaging) is partly done. See [Phase status](docs/ARCHITECTURE.md#11-phase-status) for the
scope of each.

| | |
|---|---|
| Generators | beam, circle, rectangle, solid, gradient, polygon, line, grid, spiral, tunnel, wave, noise, plasma, **video clip** |
| Effects | 14 per-layer GPU effects — blur, glow, bloom, RGB shift, colourise, hue, brightness/contrast/saturation, feedback, mirror, kaleidoscope, noise, distortion, pixelate, wave |
| Blend modes | Normal, Add, Screen, Multiply, Overlay, Lighten, Darken |
| Media | MP4 / MOV / WebM video and PNG / JPEG / GIF stills, one shared atlas, four fit modes. Decoded by Media Foundation / GDI+ |
| Audio | reacts to **whatever this PC is playing** (Spotify, YouTube, anything) via WASAPI loopback, or to the microphone. Volume, bass, mid, treble and a point anywhere along the spectrum drive any animated parameter. **Tempo and beat grid** are measured from the signal itself, so a small white flash can land on every beat and motion can follow the song's tempo. Falls back to the legacy `winmm` recording stack when the Windows audio engine cannot be opened, and says so |
| Output | real fullscreen Win32 surface per monitor, float swap chain |
| Preview | off-screen render, output geometry applied, GPU readback to the operator window |
| Performance | 60 fps target; 26–27 fps at 1920×1200 measured without preview, 18–20 ms/frame |
| Tests | **780 passing**, 0 warnings, 0 errors |
| Runtime deps | .NET 8 Desktop Runtime. Shaders compile at startup; no build tools. |

Not yet built: MIDI, and source groups. There is no MIDI code at all, not even a controller
abstraction, and no way to put several beams under one set of controls — every beam keeps its
own parameters.

What is in: the MAPPING panel (dragging the corner and mask handles over the preview, each
point animatable) and the timeline editor (keyframe tracks over the show clock, playhead
drag, play and loop). Projector outputs appear in the OUTPUTS panel with their monitor and
an enable switch, but a show carries its outputs in the project file: a new project has one
projector, and the window has no button to add a second.

### Reacting to music

Set any animated parameter's modulator to **Audio** and choose a band. That is the whole
mechanism — the same Sine / LFO / Random / Noise modulators that already exist, with the
music as the input instead of a clock.

```
SOURCE ▸ PARAMETERS ▸ a slider ▸ Modulator: Audio ▸ Band: Bass ▸ Depth: 0.8
```

**Spotify and every other player work already**, and the answer is the one an operator
actually wants: pick **System audio** in the AUDIO panel and SchoolVJ listens to the
default playback device. Nothing is routed, remixed or re-encoded, and nothing has to be
configured in Spotify. **Microphone** is the alternative, for a live band in the room.

The panel shows five meters (LEVEL, BASS, MID, TREBLE, PEAK), a logarithmic spectrum strip,
the measured tempo, and — importantly — **a status sentence saying what is actually
happening**, because audio fails in four different ways that all look identical from the
projector: no host running, no endpoint, an endpoint that refuses to open, and a host that
opens and hears nothing.

On a machine with a sick audio stack the sentence says so in plain words and **the show
carries on unaffected**. That is not a fallback; capture deliberately runs in a separate
process precisely so that it can be allowed to fail. See
[ARCHITECTURE.md §10.2](docs/ARCHITECTURE.md#102-audio-capture-lives-in-another-process-and-the-panel-is-the-reason).

#### Beat and tempo

Two controls sit under the performance pads, and both are saved with the project:

- **Beat flash** — how much white a beat adds, 0–35 %, default 18 %. A beat is a small
  pulse, not a strobe, and the cap is enforced in the engine rather than by the slider, so a
  hand-edited project file cannot turn it into one.
- **Motion follows tempo** — on by default. Spins, orbits and oscillators run at the song's
  tempo against 128 BPM: a 70 BPM track moves at 0.55×, a 160 BPM track at 1.25×, clamped to
  0.5×–2×. With nothing playing, or with no lock, the ratio is exactly 1 and the show renders
  as it always did.

The tempo is measured **from the signal**, not read from a file: a loopback stream carries no
metadata, and Rekordbox has no path into it. Measured on synthetic tracks through the
production analyser: 70–174 BPM within 0.3 percent, the beat grid within 7 ms, and a
sustained chord produces no lock rather than a wrong one. `AudioProbe` section A8 repeats
that measurement on any machine, with no sound card.

The AUDIO panel shows the tempo once it is locked, with a confidence figure while it settles.

**One honest limitation.** A song whose kick is on 1 and 3 with a snare on 2 and 4 repeats
every two beats, so it is reported at half the tempo (64 for a 128 BPM song): the flash then
lands on every other kick and motion runs at half speed. Telling that pattern from a genuine
70 BPM track needs the listener's knowledge that a snare is a beat and a hi-hat is not; at
the onset level the two are indistinguishable (autocorrelation 0.27 against 0.28, measured),
and the rules that would fix the backbeat report 140 BPM for a 70 BPM track with off-beat
hats — worse, and more common.

#### If system audio says "Stereo Mix is disabled"

That is the one setting Windows ships off, and it is off on most machines. It carries the
playback mix into a recording device, and without it there is nothing for the machine to
listen to.

Taskbar speaker icon → **Sound settings** → scroll to the bottom → in the **Recording**
block, right-click **`Stereo Mix`** → **Enable**. Properties are best left alone. Restart
SchoolVJ afterwards: `winmm` counts devices when it opens, so a running process does not
see the change.

Two things worth knowing, both of them measured on this machine rather than assumed:

- **Stereo Mix is per adapter, not per PC.** A laptop's own Realtek and a USB dongle each
  publish their own, and both are called `Stereo Mix (Realtek(R) Audio)` because the name
  comes from the driver. If more than one matches, SchoolVJ takes the first and *says so*,
  naming the device it took and the ones it did not - an unannounced wrong guess would
  produce silence with a healthy status line, which is the hardest kind of fault to report
  from a stage.
- **The peak and the loudness are different numbers, and the panel shows both.** The
  **LEVEL** meter is the RMS, which is what the Volume band reads, so a bar that moves is
  a bar that means something. **PEAK** is the loudest single sample: for ordinary music it
  sits at 1.00 for most of the show, and that is not a fault but the one reading that
  tells you the capture is clipping. A clipped signal has its energy smeared across every
  band, which flattens exactly the differences the bands exist to show — so if the three
  band meters all look the same and PEAK is pinned, turn the *input* down, not the depth.
  Measured on this machine against real music: peak median 1.000, rms median 0.489, bass
  median 0.274, treble median 0.480.

#### If the signal is there but comes from the wrong input

The AUDIO panel has a second row under the source, listing every recording device the
machine exposes, with its number. **Automatic** stays first and stays the default, so on a
laptop with one microphone nothing has to be chosen.

Pick a row when Automatic picks wrong, and it will, because Automatic can only match a
name. On this machine winmm reported three recording devices — an external microphone
jack, the built-in microphone, and Stereo Mix — and the microphone kind matched the first
two. Both are microphones on two different jacks, and which one was taken came down to the
order the driver enumerated them in. The name does not say which jack it is, so nothing
that reads names can answer "which one did you mean". The operator can, so the choice is
offered.

Choosing a device wins over the source: selecting Stereo Mix while the source still reads
Microphone is allowed on purpose, because the source says *what* to listen for and the
device says *where*. It also settles which stack is used — a winmm device number and a
WASAPI endpoint id are different numbering systems, so an explicit device goes to the stack
that can open it, which skips the `IAudioClient::Initialize` fault here before it happens
rather than relying on the retry.

Two things that only became visible once the number was a choice:

- **Device numbers are driver-local and move.** They are re-issued across restarts and
  when a device is plugged in, so a remembered number can name a different physical input
  tomorrow. If a saved number no longer names anything, SchoolVJ does *not* fall back to
  guessing — it names the number that is gone and lists the ones that are present with
  their numbers, because a silent fallback would produce levels from the wrong input and
  report them as working.
- **The list is rebuilt when the dropdown is opened**, not on a timer. Devices appear when
  the operator has just plugged something in and is looking at the panel, so a one-off
  rebuild at that moment is worth more than polling the driver five times a second about
  something that changes twice a show.

### A clip is a source, not a media player

Pick **Clip** in the generator picker, then `Open file…` in the parameters panel.
The panel above the sliders shows what the decoder is actually doing — resolution,
length, decoder, frames decoded — and a specific reason if the file will not open,
because a layer that draws nothing otherwise looks exactly like a layer that was
never switched on.

A video's length is **measured, not declared**: a compressed stream publishes no
duration anywhere on this platform, so the length appears only once the clip has
been played through. `Fit + transparent bars` lets a logo sit over a beam without
its black bars covering it.

---

## Build and run

```powershell
dotnet build SchoolVJ.sln -c Release
dotnet run --project src\SchoolVJ.App\SchoolVJ.App.csproj -c Release
```

Or run the built executable directly — it is self-contained apart from the .NET
runtime:

```
src\SchoolVJ.App\bin\Release\net8.0-windows\SchoolVJ.exe
```

The first launch loads `samples/demo.schoolvj.json`; there is always something on
screen, so the output path is exercised before the operator touches anything.

Tests:

```powershell
dotnet test tests\SchoolVJ.Tests\SchoolVJ.Tests.csproj -c Release
```

---

## Using it

The window is six areas: **SOURCES** (what exists), **PREVIEW** (what the output
looks like), **PARAMETERS** (how the selected source behaves), **LAYERS** (the mix
stack), **EFFECTS** (per-layer colour and blend) and **AUDIO** (what is being listened
to and whether it is working). The status bar carries FPS, frame time, CPU, GPU,
outputs, layers, preview rate and the show clock.

### Performance pads

Nine large pads act instantly, because in a live show you are not going to find a
menu:

| Pad | Key | |
|---|---|---|
| BLACKOUT | `B` | latch; `Esc` releases |
| WHITE FLASH | `F` | |
| ALL BEAMS | `Q` | |
| BEAMS R/W | `T` | beams to red, then white |
| STROBE | `R` | toggle |
| SPIN | `W` | |
| EFFECTS | | |
| RESET | | |
| Play / pause | `Space` | |

Scenes fire on `1`–`9`. Blackout is one keystroke and always reachable.

### Strobe safety

Flashing light is a real photosensitivity risk, so the strobe cap is a safety limit
rather than a preference:

- enforced in **two** independent places — `SourceNode.StrobeFactor` clamps the
  request, `StrobeLimiter` gates the discrete transitions,
- default 12 Hz, adjustable 1–20 Hz, **clamped on read** so a hand-edited project
  file cannot raise it,
- a warning appears above 8 Hz, and there is a **Reduced motion** switch,
- the STROBE pad deliberately requests `cap × 2` and is clamped every frame, so the
  pad always produces exactly the ceiling the operator set rather than a rate that
  silently drifts when the cap changes.

---

## How it renders

```
SOURCE ──▶ GENERATOR / EFFECT ──▶ LAYER ──▶ OUTPUT ──▶ PROJECTOR
```

Each generator's animated parameters are evaluated on the CPU into a 240-byte
instance payload; the whole layer stack is then drawn with **one
`DrawInstanced` per (shader, blend) pair** — no vertex buffer, no input layout, no
per-draw constant buffers. Composition happens in an `R16G16B16A16_Float` target so
overlapping additive beams can sum past white the way a real projector does, and
every generator outputs premultiplied alpha, which is what lets all seven blend
modes work as plain fixed-function blend states.

The details, and the D3D11 traps involved, are in
[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

---

## Verification

Every claim in this file is measured, and the measurements live in code. Three
probes read pixels back off the GPU and each one self-tests its own readback before
issuing a verdict:

```powershell
dotnet run --project tools\RenderProbe\RenderProbe.csproj   -c Release
dotnet run --project tools\PresentProbe\PresentProbe.csproj -c Release
dotnet run --project tools\ProjectProbe\ProjectProbe.csproj -c Release
dotnet run --project tools\AudioProbe\AudioProbe.csproj     -c Release
```

`AudioProbe` answers a question the other three cannot: *does audio reactivity actually
work on this machine, and if not, why.* It synthesises a tone at a known frequency and
requires the analyser to report it at that frequency in that band; it enumerates the
machine's endpoints and reads their real names and states; and it runs the production
`AudioFeed` against a real capture process in a child process, so a driver that faults
ends the child and not the report.

It also takes **`--device <number>`**, which measures one recording input by its `winmm`
number rather than by its name:

```powershell
# what the machine has, and the number of each
AudioProbe.exe
# does THIS input carry the signal?
AudioProbe.exe --device 1
```

Section A7 reports the RMS, bass, mid and treble spreads over four seconds, plus the
*variation* between readings — because a device wired to nothing reports `0.000`
forever, and that is indistinguishable from a capture that never opened without the
span to tell them apart. Measured on this machine with music playing through the
headphone jack: `rms median 0.477, bass 0.226, mid 0.219, treble 0.461, span 0.790
over 37 readings — the input is moving`. A number that does not move is the finding;
a number that does is the answer to "is this the input carrying my music".

A number that names nothing is not quietly replaced by a guess: the check prints the
`winmm` number that is gone alongside every device that is present, because those
numbers are re-issued across restarts and a silent fallback would report levels from
the wrong pin as a success.

`RenderProbe` renders the demo show and prints a coverage profile against the
reference recordings, a per-layer contribution table, and a cumulative-layer table
that asserts a structural invariant: **a layer stack is never dimmer than its
brightest layer.** Additive blending cannot dim a pixel, so no amount of
plausible-looking tuning can satisfy that by accident.

That invariant is the reason this project has a renderer rather than a demo. It
caught a silent transposed-instance-upload bug that had corrupted *every*
multi-layer frame — a bug that produced plausible numbers, passed every numeric
threshold, and was correct for exactly the single-layer case that isolated tests
use. It is written up in
[ARCHITECTURE.md §4.8](docs/ARCHITECTURE.md#48-probe-invariants-beat-thresholds).

A rate cannot be checked in a still, and it cannot be checked in a frame counter,
so `PresentProbe` measures one. `SourceNode` integrates spin and orbit rather than
reading the angle off the show time, which makes the integrator's call site
load-bearing: stepped once per draw target instead of once per frame, every beam
turns at a multiple of its requested speed — twice as fast with the preview open,
once more per extra monitor, while the frame rate and every counter look normal.
The probe drives the production `RenderShow` and requires 60 frames to turn the
spin by exactly `SpinSpeed`; the note in
[ARCHITECTURE.md §6](docs/ARCHITECTURE.md#6-preview) covers that and two preview
defects that also presented as a working system.

Current measured output:

| | SchoolVJ | reference median |
|---|---|---|
| frame above 0.502 luminance | **1.35 %** | **1.34 %** |
| highlight (p99.8) / body (p90) | **16×** | — |
| peak luminance | 2.56 | blown out |

The tonal targets come from
[docs/REFERENCE-ANALYSIS.md](docs/REFERENCE-ANALYSIS.md), which measures the
reference recordings and labels every design decision as either a finding or a
judgement.

---

## Layout

```
src/SchoolVJ.Core       show model, generators, animation, serialisation
src/SchoolVJ.Graphics   D3D11 device, shaders, renderer, output surfaces
src/SchoolVJ.Audio      WASAPI capture, band analyser, wire protocol
src/SchoolVJ.AudioHost  the capture process, so it can be allowed to die
src/SchoolVJ.Engine     render loop, multi-output, preview readback, safety, audio feed
src/SchoolVJ.App        WPF operator console
tools/RenderProbe       generators, tone, projection mapping     78 checks
tools/PresentProbe      swap chain, present, motion, mapping,
                        two-projector multi-output                9 checks (+6 skipped
                                                                  without a 2nd display)
tools/ProjectProbe      save → reload → render round trip       35 checks
tools/AudioProbe        analyser, tempo, endpoints, live feed   40 checks + 15 tempo
                                                                  checks (no sound card
                                                                  needed for those)
tools/ThemeProbe        dark theme, control by control            2 checks
tools/ApiDump           Vortice signatures, for reading declarations
tests/SchoolVJ.Tests    780 unit and integration tests
samples/                demo.schoolvj.json
docs/                   architecture, reference analysis
```

## Dark theme

WPF's stock control themes paint their own faces from system colours and ignore
`Background`, `Foreground` and `BorderBrush` entirely. A dark application that sets the
obvious properties still gets light controls — a dark `Background` on a `ProgressBar`
renders pale grey — so anything that must look a particular colour needs a full
`ControlTemplate`.

Two probes catch this class of defect, because neither can be caught by reading the XAML:

```
dotnet run --project tools\ThemeProbe\ThemeProbe.csproj -c Release
```

`ThemeProbe` builds a visual tree from the application's *compiled* theme, renders it
offscreen to a PNG, and then does two things with it:

* **reads the pixels.** Every connected region above luminance 0.55 is flood-filled, and
  a region that fills its bounding box is a face rather than text. Each one is reported
  with the visual-tree chain above its centre, so the finding names the control instead of
  a coordinate that would move with the window size.
* **reads the properties.** Every resolved `Background` in the laid-out tree is checked,
  plus a `ToolTip` that is never shown. This is the pass that finds what pixels cannot: a
  `Popup` is a separate window, and WPF's stock slider collapses its own light track until
  the mouse arrives, so a hover is the only time that defect exists on screen.

The rule both passes enforce is that **the only light paint in this application is text**.
Anything that fills an area comes from the dark end of the palette, including small
controls — a slider thumb in `Fg` is a 13-pixel near-white dot that outshines the accent
fill it is measuring.

The title bar is the one surface no amount of styling reaches: it is drawn by DWM, not by
WPF. `WindowCaption` repaints it with `DWMWA_CAPTION_COLOR` and its two neighbours, taking
its colours from the same palette. Those attributes are settable but not gettable —
`DwmGetWindowAttribute` answers `E_INVALIDARG` for all three — so the log records DWM's
receipt rather than a confirmation, and only a look at the screen settles it.

## Projection mapping

`OutputNode` carries four corner points, a mask (rectangle, ellipse or polygon, up to
eight points) and a mask feather. `OutputGeometry.Resolve` turns that into an
`OutputGeometry`: four corners, up to eight mask points, and a feather. `output.hlsl`
then does the work in one pass â€”

* the warp is inverted by Newton iteration on the bilinear map, so each destination
  pixel asks which source pixel it shows. A symmetric trapezoid can be written in closed
  form; the general bilinear map cannot, and the shader seeds at the identity and takes
  four steps;
* the mask is evaluated in **destination** space, because the mask describes the wall and
  the wall is where the picture lands;
* the calibration grid is drawn from destination uv and is deliberately *not* masked, so
  it stays visible as a guide while a mask hides the picture underneath it.

Three things are worth recording because they are easy to get wrong in ways that pass a
superficial test:

**A degenerate corner pin falls back to the full frame and says so.** A quad with two
coincident corners can still span the whole frame, so a bounding-box check passes while
the map is singular along the collapsed edge and the inverse solve fills the output with
garbage. `HasUsableCorners` therefore checks every *edge* and the *area*, and a failure
reports `GeometryShape.Rectangle` â€” the engine then takes the plain `CopyResource` path
rather than paying for a solve that does nothing.

**The corners are matched, not assumed.** An operator drags handles in whatever order
they like, so `Corners` tries all 4! = 24 assignments and keeps the one with the least
total squared distance. Assuming the file's order is the geometric order works until
someone saves a project from a different UI state.

**The preview honours the geometry.** `RenderPreview` runs the same `DrawOutput` pass the
projectors do. It has to: the operator sets a corner pin by dragging handles over the
preview, and a preview showing the picture from before the mapping is not something they
can steer by.

What it measures, and how, is worth recording because getting it wrong looked like a
limitation of the engine rather than a bug in the probe. A swap chain back buffer belongs
to its swap chain and cannot be read from outside the engine, so the only route to what
reached a screen is a screenshot of the monitor. That was dismissed here for several
phases as unsound: the capture returned the desktop, which stays lit at exactly the same
pixel count whether the mask is on or off, and no check can rest on that.

The capture was not the problem. `ShowEngine` enumerates monitors when its render loop
starts, and `RenderOnce` never starts one, so with no `RefreshMonitors()` call no monitor
resolved, no window was opened, and there was nothing on the monitor but the desktop. A
missing method call looked exactly like an unreadable back buffer. With two displays
attached it is measurable: `PresentProbe` drives two outputs onto two monitors and
screenshots both.

Each of those checks was confirmed to fail when the behaviour it guards is put back -
window placement, per-output sizing, per-output layer assignment, and per-output
geometry. The last of those is the one a single output cannot express: resolving the
geometry once per frame and sharing it is a plausible optimisation, and it gives every
projector the first output's mask. Nothing else in the section notices.

## Two projectors

An output is pinned to a DXGI device name, and each carries its own layers, resolution,
render scale, aspect and mapping. `ShowEngine` resolves the pin per output, sizes the
surface from *that* display, and presents independently, so a 1920x1200 projector and a
2560x1440 one run at their own native resolutions rather than sharing a size.

The pin is not portable. A project saved on one machine names the display it was mapped
on, and opened elsewhere - or after a cable moved - that name resolves to nothing, where
the engine logs that it is not rendering and the projector stays dark. On load, an
unresolvable pin is moved to the first *usable* display and said out loud, because an
inactive display enumerates but cannot be presented to, and because the mapping then
belongs to a different surface than it was measured against.

`PresentProbe`'s multi-output section needs a second display and says so when there is
only one; every failure it catches is impossible to state with a single output.

## Project files

`*.schoolvj.json`, written atomically through a `.tmp` file so a crash cannot
destroy an existing project. Human-readable and diffable. A `NameFromPath` rule
strips the compound extension, so the show name stays clean.

## Diagnostics

`%APPDATA%\SchoolVJ\schoolvj.log`, tail-trimmed at 2 MB, with a heartbeat every
30 s. Frame-level exceptions are caught and logged rather than taking down the show —
in a live performance the display going dark is worse than a dropped frame.

The first lines of a fresh log say what the machine can actually do, rather than what the
program assumes: the adapter, the monitors, what the GPU will decode, and **this
machine's audio endpoints with their real names and states**. That last line is asked of a
separate process, because enumerating sound devices is COM and the render thread has no
business calling it.

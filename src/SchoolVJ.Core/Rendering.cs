using System.Numerics;
using System.Runtime.InteropServices;

namespace SchoolVJ.Core;

/// <summary>
/// Every fragment shader available to the engine. The renderer maps each of these
/// onto an HLSL entry point; adding a generator means adding one entry here.
/// </summary>
public enum ShaderKind
{
    Solid,
    Gradient,
    Rectangle,
    Circle,
    Beam,
    /// <summary>Regular n-gon outline or fill, 3 to 64 sides.</summary>
    Polygon,
    /// <summary>Hard-edged bar with rounded caps - a scanned laser line.</summary>
    Line,
    /// <summary>Rectangular lattice: tiles, grid lines, or both.</summary>
    Grid,
    /// <summary>Archimedean spiral, one or many arms.</summary>
    Spiral,
    /// <summary>Concentric rings receding towards a vanishing point.</summary>
    Tunnel,
    /// <summary>Stacked sine bands.</summary>
    Wave,
    /// <summary>Fractal value noise field.</summary>
    Noise,
    /// <summary>Sum-of-sines plasma field.</summary>
    Plasma,
    /// <summary>
    /// A decoded clip, sampled from the media atlas at t1.
    ///
    /// The only shader that reads a second texture. It does not get its own slot in
    /// the atlas decision - see MediaAtlas - because a per-source SRV would mean one
    /// draw per clip and the batcher's whole reason for existing is that a whole
    /// output is submitted as one DrawInstanced per (shader, blend).
    /// </summary>
    Media,
    /// <summary>Composites a previously rendered layer into the output (Phase 2).</summary>
    Composite,
    /// <summary>Calibration grid / geometry guides (Phase 4).</summary>
    Calibration,
    /// <summary>Final output pass: brightness, gamma, blackout, flash.</summary>
    Output,
}

/// <summary>How a layer is mixed into what is already on the output.</summary>
public enum BlendMode
{
    Normal,
    Add,
    Screen,
    Multiply,
    Overlay,
    Lighten,
    Darken,
}

/// <summary>Layer order in an output / layer list.</summary>
public enum LayerOrder { Bottom, Top }

public enum GeometryShape { Rectangle, Quad, Triangle, Polygon }

public enum MaskShape { None, Rectangle, Ellipse, Polygon }

public enum OutputAspect { Stretch, Fit, Cover }

/// <summary>
/// The exact per-draw GPU payload. The layout is mirrored 1:1 by the vertex shader
/// in shapes.hlsl; nothing else crosses the CPU/GPU boundary per draw.
/// 15 * float4 = 240 bytes per instance, uploaded as a column of a float4 texture.
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = Size)]
public struct InstanceData
{
    /// <summary>
    /// Payload size in bytes, and therefore the number of float4 rows one instance
    /// occupies in the GPU instance texture. Mirrored by the HLSL <c>Instance</c>
    /// struct and by <c>FrameRenderer.InstanceRows</c>.
    /// </summary>
    public const int Size = 15 * 16;

    /// <summary>x,y = centre in frame units; z,w = half size in frame units.</summary>
    public Vector4 Rect;
    /// <summary>x = rotation (rad); y,z = transform scale; w = padding (halo margin) in frame units.</summary>
    public Vector4 Xform;
    /// <summary>Primary colour, straight (non-premultiplied) RGBA 0..1.</summary>
    public Vector4 Color0;
    /// <summary>Secondary colour (gradient end / beam core tint), RGBA.</summary>
    public Vector4 Color1;
    /// <summary>x = hue rotation (deg); y = saturation; z = brightness; w = alpha.</summary>
    public Vector4 ColorMod;
    /// <summary>x = time (s); y = dt (s); z = frame index; w = aspect (width / height).</summary>
    public Vector4 Time;
    public Vector4 A;
    public Vector4 B;
    public Vector4 C;
    public Vector4 D;
    public Vector4 E;
    public Vector4 F;
    public Vector4 G;
    /// <summary>Texture sub-rect (u0,v0,u1,v1) inside the bound texture.</summary>
    public Vector4 TexRect;
    /// <summary>x = blend mode; y = layer opacity; z = shader flag 0; w = shader flag 1.</summary>
    public Vector4 Flags;

    public void SetShaderA(float a, float b, float c, float d) => A = new Vector4(a, b, c, d);
    public void SetShaderB(float a, float b, float c, float d) => B = new Vector4(a, b, c, d);
    public void SetShaderC(float a, float b, float c, float d) => C = new Vector4(a, b, c, d);
    public void SetShaderD(float a, float b, float c, float d) => D = new Vector4(a, b, c, d);
    public void SetShaderE(float a, float b, float c, float d) => E = new Vector4(a, b, c, d);
    public void SetShaderF(float a, float b, float c, float d) => F = new Vector4(a, b, c, d);
    public void SetShaderG(float a, float b, float c, float d) => G = new Vector4(a, b, c, d);
}

/// <summary>
/// What the audio looked like at the moment this frame was built.
/// </summary>
/// <remarks>
/// <para>This lives in <c>Core</c> rather than beside the code that produces it, for two
/// reasons, and both of them are about what <c>Core</c> is allowed to know. It targets
/// plain <c>net8.0</c> and models a show; it has no business naming WASAPI, a COM
/// interface or a sound card. And a modulator is model code - it is the thing that turns
/// a number into a movement - so the number it reads should be a number the model owns.</para>
///
/// <para>So this is the contract, not a copy of <c>SchoolVJ.Audio.AudioSnapshot</c>. The
/// audio layer fills it in once per frame; the renderer reads it. Neither has to know
/// about the other beyond these five fields, and both can be tested without a sound
/// card.</para>
///
/// <para>Every value is 0..1, and <see cref="IsSilent"/> means the capture is not
/// running or has heard nothing - which is a different thing from a band reading zero
/// because the music has a quiet bar in it. A parameter driven by audio should behave
/// predictably in both cases, so <c>default(AudioLevels)</c> is deliberately the silent,
/// inactive case rather than a plausible-looking set of zeroes.</para>
/// </remarks>
public readonly struct AudioLevels
{
    /// <summary>Overall loudness, 0..1, from the peak sample in the window.</summary>
    public float Level { get; init; }

    /// <summary>Root-mean-square loudness, 0..1. The steadier of the two.</summary>
    public float Rms { get; init; }

    /// <summary>20-250 Hz, 0..1.</summary>
    public float Bass { get; init; }

    /// <summary>250-2000 Hz, 0..1.</summary>
    public float Mid { get; init; }

    /// <summary>2000-16000 Hz, 0..1.</summary>
    public float Treble { get; init; }

    /// <summary>
    /// Measured tempo in beats per minute, or zero while nothing is locked.
    /// </summary>
    /// <remarks>
    /// A measurement, not a setting: it comes from the music and is only as good as the
    /// last few seconds of it. Everything that acts on it must also look at
    /// <see cref="BeatConfidence"/>.
    /// </remarks>
    public float Bpm { get; init; }

    /// <summary>Where the beat grid sits this frame: 0 is a beat, 0.5 halfway between two.</summary>
    public double BeatPhase { get; init; }

    /// <summary>How much the tempo and phase are trusted, 0..1.</summary>
    public float BeatConfidence { get; init; }

    /// <summary>
    /// The flash envelope: 1 on the beat, decaying to 0 before the next one.
    /// </summary>
    /// <remarks>
    /// The number an audio modulator reads when it is set to <see cref="AudioBand.Beat"/>,
    /// and the shape of the automatic beat flash. It is an envelope rather than a flag
    /// because a light that switches on for exactly one frame at 60 Hz is invisible on
    /// most projectors - the projector's own refresh would have to land inside it.
    /// </remarks>
    public float Beat { get; init; }

    /// <summary>Motion speed relative to 128 BPM, or 1 when nothing is locked.</summary>
    public float TempoScale => BeatClock.ScaleFor(Bpm, BeatConfidence);

    /// <summary>
    /// Per-bin magnitudes, low to high, or null when nothing asked for them.
    /// </summary>
    /// <remarks>
    /// Carrying a thousand-odd floats on every frame is only affordable because this is a
    /// reference to a list somebody else already allocated, and because the audio layer
    /// writes each analysis once and reuses the buffer rather than allocating per frame.
    /// The list is also the real half of the transform - see <see cref="RealBins"/> - so
    /// its length is what a frequency axis is derived from.</remarks>
    public IReadOnlyList<float>? Spectrum { get; init; }

    /// <summary>
    /// The rate the spectrum was captured at, or zero when it was not stated.
    /// </summary>
    /// <remarks>
    /// Carried because a bin index is not a frequency. Anything that wants to label the
    /// spectrum in hertz - a meter, a filter sweep - has to ask for this rather than
    /// assume, because endpoints negotiate between 44.1 and 48 kHz and a display that
    /// assumed one would call a bass note a hat on the other.</remarks>
    public int SampleRate { get; init; }

    /// <summary>Capture is running and has heard a signal.</summary>
    public bool IsActive { get; init; }

    /// <summary>
    /// The silent case: the default, and the answer whenever nothing is listening.
    /// </summary>
    public static AudioLevels Silent => default;

    /// <summary>
    /// How many bins carry distinct frequencies. Zero when there is no spectrum.
    /// </summary>
    /// <remarks>
    /// <para><b>The spectrum is already halved.</b> A transform of <c>N</c> real samples
    /// can only produce <c>N/2 + 1</c> distinct bins; everything above Nyquist is a mirror
    /// of what is below it and carries nothing new. The audio layer sends exactly those
    /// <c>N/2 + 1</c> values, so <em>every</em> bin here is real content and there is no
    /// second half to subtract.</para>
    ///
    /// <para>This is worth stating because the array that comes out of a general-purpose
    /// transform is twice as long, and halving a length that was never doubled is a quiet
    /// way to throw away the top of the spectrum: a meter would then show a hat as a bass
    /// note and nothing would look broken.</para>
    ///
    /// <para>The consequence for <see cref="HertzPerBin"/> is that <c>N</c> has to be
    /// recovered from the length before a bin can be turned into a frequency.</para></remarks>
    public int RealBins => Spectrum?.Count ?? 0;

    /// <summary>
    /// Hertz per bin, or zero when the rate or the spectrum is not usable.
    /// </summary>
    /// <remarks>
    /// <para><c>SampleRate / RealBins</c> is the wrong answer and was the wrong answer
    /// here for a while. The transform length is not the bin count: from
    /// <c>Count = N/2 + 1</c> bins, <c>N = 2 * (Count - 1)</c>, and bin <c>k</c> sits at
    /// <c>k * SampleRate / N</c>.</para>
    ///
    /// <para>The arithmetic is worth doing exactly because it is invisible when it is
    /// wrong. Dividing by the bin count put the top bin - Nyquist by definition - at half
    /// the sample rate, so every frequency in the display was doubled: a hat landed where
    /// a hat belongs and a bass note landed on the treble meter, and the panel still drew
    /// bars that moved with the music.</para></remarks>
    public double HertzPerBin =>
        SampleRate > 0 && RealBins > 1 ? SampleRate / (2.0 * (RealBins - 1)) : 0;

    /// <summary>
    /// One bin of the spectrum, read at a position along the audible range.
    /// </summary>
    /// <param name="position">0..1, where 0 is the lowest bin and 1 the highest.</param>
    /// <returns>0 when there is no spectrum, so a caller never has to check.</returns>
    public float Band(float position)
    {
        var bins = Spectrum;
        if (bins is null || bins.Count == 0) return 0f;

        // Clamped rather than wrapped: a parameter slid past the end of the slider
        // should pin to the top of the spectrum, not jump to the bottom of it. The top
        // of the spectrum is the last bin, and every bin is real content, so the whole
        // range of the slider is the range of the music.
        int index = (int)(MathUtil.Clamp01(position) * (RealBins - 1));
        return bins[index];
    }
}

/// <summary>
/// Everything a source needs in order to produce one frame of GPU payload.
/// Deliberately free of any D3D type so the whole model stays unit-testable.
/// </summary>
public readonly struct FrameContext
{
    /// <summary>Show time in seconds (starts at 0 when the transport starts).</summary>
    public double Time { get; init; }
    /// <summary>Seconds since the previous rendered frame.</summary>
    public float Dt { get; init; }
    /// <summary>Monotonic frame counter.</summary>
    public ulong Frame { get; init; }
    /// <summary>Output aspect ratio (width / height).</summary>
    public float Aspect { get; init; }
    /// <summary>Transport is running (space bar).</summary>
    public bool Playing { get; init; }
    /// <summary>Master blackout: forces everything to black regardless of parameters.</summary>
    public bool Blackout { get; init; }
    /// <summary>0..1 white flash overlay.</summary>
    public float Flash { get; init; }
    /// <summary>Master intensity multiplier (fader).</summary>
    public float MasterIntensity { get; init; }
    /// <summary>
    /// Hard ceiling on strobe frequency for this frame, in Hz. Every generator
    /// clamps its own strobe to this, so a mis-typed parameter or a hostile
    /// project file cannot exceed the safety limit.
    /// </summary>
    /// <remarks>
    /// A zero reads back as the absolute ceiling, so a <c>default(FrameContext)</c>
    /// is still bounded. The engine always sets this explicitly.
    /// </remarks>
    public float StrobeMaxHz
    {
        get => _strobeMaxHz > 0f ? _strobeMaxHz : AbsoluteStrobeHz;
        init => _strobeMaxHz = value > 0f ? value : AbsoluteStrobeHz;
    }
    private readonly float _strobeMaxHz;

    private static float AbsoluteStrobeHz => (float)StrobeLimiter.AbsoluteMaxHz;

    /// <summary>Reduced motion: softens strobes instead of removing them.</summary>
    public bool ReducedMotion { get; init; }

    /// <summary>
    /// The audio behind this frame. Silent unless a capture is running.
    /// </summary>
    /// <remarks>
    /// On the context rather than on the show, because it is a property of <i>now</i>,
    /// not of the project file. A show that says "this beam follows the bass" says the
    /// same thing whichever song is playing; what it follows is per frame. Keeping it
    /// out of the serialised model is also what lets a project file be opened on a
    /// machine with no sound card and render exactly as it always did.</remarks>
    public AudioLevels Audio { get; init; }

    /// <summary>
    /// The motion clock: tempo-scaled seconds, or null when the caller did not provide one.
    /// </summary>
    /// <remarks>
    /// <para>Null rather than zero, because zero is a legitimate time and a context built
    /// by a test or a probe must not silently claim that the show is at its first frame.
    /// <see cref="Motion"/> falls back to <see cref="Time"/>, so nothing that does not
    /// care about tempo has to know this exists.</para>
    ///
    /// <para>Motion only. Keyframes, the timeline and media playback keep using
    /// <see cref="Time"/>, because those are authored against real seconds and must not
    /// speed up or slow down with the song.</para>
    /// </remarks>
    public double? MotionTime { get; init; }

    /// <summary>The time motion should be evaluated at: the tempo clock, else show time.</summary>
    public double Motion => MotionTime ?? Time;

    /// <summary>
    /// How much a frame of real time advances motion: the tempo ratio, 1 = unchanged.
    /// </summary>
    /// <remarks>
    /// Beside <see cref="MotionTime"/> because an accumulated angle - a spin, an orbit -
    /// cannot be re-evaluated from a clock, only integrated. Both are fed from the same
    /// number so the two kinds of motion stay in step. A zero reads back as 1, so a
    /// <c>default(FrameContext)</c> is still bounded, exactly like
    /// <see cref="StrobeMaxHz"/>.
    /// </remarks>
    public float MotionScale
    {
        get => _motionScale > 0f ? _motionScale : 1f;
        init => _motionScale = value > 0f ? value : 1f;
    }
    private readonly float _motionScale;

    public static FrameContext Default => new() { Dt = 1f / 60f, Aspect = 16f / 9f };
}

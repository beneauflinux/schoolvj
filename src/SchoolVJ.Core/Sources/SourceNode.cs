using System.Numerics;
using System.Text.Json.Serialization;

namespace SchoolVJ.Core.Sources;

/// <summary>Shape of the strobe gate. Both are rate limited identically.</summary>
public enum StrobeWave { Square, Sine }

/// <summary>
/// Base class of every visual generator ("source" in the SchoolVJ pipeline:
/// SOURCE -> GENERATOR -> LAYER -> OUTPUT -> PROJECTOR).
/// A source owns its generator-specific parameters plus the transform and colour;
/// blending and layer opacity live on the <see cref="Show.Layer"/>, because that is
/// what actually gets mixed into the output.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(SolidSource), "solid")]
[JsonDerivedType(typeof(GradientSource), "gradient")]
[JsonDerivedType(typeof(RectangleSource), "rectangle")]
[JsonDerivedType(typeof(CircleSource), "circle")]
[JsonDerivedType(typeof(BeamSource), "beam")]
[JsonDerivedType(typeof(PolygonSource), "polygon")]
[JsonDerivedType(typeof(LineSource), "line")]
[JsonDerivedType(typeof(GridSource), "grid")]
[JsonDerivedType(typeof(SpiralSource), "spiral")]
[JsonDerivedType(typeof(TunnelSource), "tunnel")]
[JsonDerivedType(typeof(WaveSource), "wave")]
[JsonDerivedType(typeof(NoiseSource), "noise")]
[JsonDerivedType(typeof(PlasmaSource), "plasma")]
[JsonDerivedType(typeof(MediaSource), "media")]
public abstract class SourceNode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Source";
    public bool Enabled { get; set; } = true;

    public Transform2D Transform { get; set; } = new();
    public ColorParam Color { get; set; } = new();

    /// <summary>Multiplier on everything this source emits. 1 = full.</summary>
    public AnimatedParam Intensity { get; set; } = new(1f, 0f, 4f);

    // ---- continuous motion -------------------------------------------------
    // These are integrated per frame so that changing the speed live never causes
    // a jump, which is what makes a beam feel like a real moving light.

    /// <summary>Additional rotation in degrees per second.</summary>
    public AnimatedParam SpinSpeed { get; set; } = new(0f, -1440f, 1440f);
    /// <summary>Radius of a circular orbit around the transform position, frame units.</summary>
    public AnimatedParam OrbitRadius { get; set; } = new(0f, 0f, 4f);
    /// <summary>Orbit speed in degrees per second.</summary>
    public AnimatedParam OrbitSpeed { get; set; } = new(0f, -1440f, 1440f);
    /// <summary>Idle sway amplitude in degrees.</summary>
    public AnimatedParam SwayAmount { get; set; } = new(0f, 0f, 90f);
    /// <summary>Sway speed in Hz.</summary>
    public AnimatedParam SwaySpeed { get; set; } = new(0f, 0f, 8f);
    /// <summary>Pulse (breathing) speed in Hz.</summary>
    public AnimatedParam PulseSpeed { get; set; } = new(0f, 0f, 16f);
    /// <summary>Pulse depth: 0 = steady, 1 = full 0..1 breathing.</summary>
    public AnimatedParam PulseDepth { get; set; } = new(0f, 0f, 1f);

    // ---- strobe ------------------------------------------------------------
    // Strobe is deliberately separate from pulse: pulse is a slow sine breath,
    // strobe is a hard on/off gate. The frequency is clamped every frame by the
    // engine to the operator's cap, so this parameter can never produce a rate
    // above the safety limit no matter what a project file asks for.

    /// <summary>Strobe rate in Hz. 0 = off.</summary>
    public AnimatedParam StrobeHz { get; set; } = new(0f, 0f, 60f);
    /// <summary>How far the strobe gate reaches: 0 = off, 1 = full black-to-bright.</summary>
    public AnimatedParam StrobeDepth { get; set; } = new(0f, 0f, 1f);
    /// <summary>Square is a hard gate; sine is a softer shimmer.</summary>
    public StrobeWave StrobeShape { get; set; } = StrobeWave.Square;

    /// <summary>Offset so several copies of the same generator do not move in lockstep.</summary>
    public AnimatedParam PhaseOffset { get; set; } = new(0f, -360f, 360f);

    [JsonIgnore]
    public abstract ShaderKind Shader { get; }

    /// <summary>
    /// Half size of the generator's local quad in frame units, at unit scale and
    /// unit pulse. Generators with their own size parameters override this with an
    /// expression over those parameters; static generators return a constant.
    /// </summary>
    [JsonIgnore]
    public abstract Vector2 LocalHalfSize { get; }

    /// <summary>Extra quad margin so glow and soft edges are not clipped by the quad.</summary>
    [JsonIgnore]
    protected virtual float LocalPadding => 0f;

    /// <summary>
    /// Shifts the quad centre relative to the transform position, so a generator can
    /// have its pivot somewhere other than the middle. The beam uses this: its pivot
    /// (the lamp) sits at the bottom edge of the quad and the beam grows upwards.
    /// </summary>
    [JsonIgnore]
    protected virtual Vector2 QuadOffset => Vector2.Zero;

    // runtime-only accumulators (not part of the project file)
    [JsonIgnore] private float _spinAngle;
    [JsonIgnore] private float _orbitAngle;
    [JsonIgnore] private double _lastTime;
    [JsonIgnore] private bool _motionSeeded;

    /// <summary>
    /// The spin angle <see cref="Advance"/> has integrated, in degrees. Read-only,
    /// and not part of the project file.
    ///
    /// Exposed so the rate a show actually turns at can be measured. Spin is
    /// integrated rather than read from the show time, which is what makes it
    /// sensitive to being fed the wrong number of deltas: stepped once per draw
    /// target instead of once per frame, it still looks right in a still and only
    /// gives itself away by running at a multiple of the requested speed.
    /// </summary>
    [JsonIgnore] public float MotionAngle => _spinAngle;

    /// <summary>The orbit angle <see cref="Advance"/> has integrated, in degrees.</summary>
    [JsonIgnore] public float OrbitAngle => _orbitAngle;

    /// <summary>Advances the continuous motion. Called once per rendered frame.</summary>
    /// <param name="time">The time to evaluate the speed parameters at.</param>
    /// <param name="dt">Seconds since the last call.</param>
    /// <param name="tempoScale">
    /// Motion speed relative to real time, 1 = unchanged. Spin and orbit are integrated,
    /// so they cannot read a clock - they take the ratio directly.
    /// </param>
    public void Advance(double time, float dt, float tempoScale = 1f)
    {
        if (!_motionSeeded) { _lastTime = time; _motionSeeded = true; }

        float spin = SpinSpeed.Evaluate(time);
        float orbitSpeed = OrbitSpeed.Evaluate(time);

        // Integrate against wall-clock delta so speed changes are smooth.
        float step = dt > 0f ? dt : 0f;
        if (!(tempoScale > 0f)) tempoScale = 1f;

        _spinAngle = MathUtil.Wrap360(_spinAngle + spin * step * tempoScale);
        _orbitAngle = MathUtil.Wrap360(_orbitAngle + orbitSpeed * step * tempoScale);
        _lastTime = time;
    }

    /// <summary>
    /// Advances using the frame's own motion clock and tempo ratio.
    /// </summary>
    /// <remarks>
    /// The production path. The two-argument overload stays for probes and tests that
    /// build a frame without a tempo, where it means exactly what it says.
    /// </remarks>
    public void Advance(in FrameContext f) => Advance(f.Motion, f.Dt, f.MotionScale);

    public void ResetMotion()
    {
        _spinAngle = 0f;
        _orbitAngle = 0f;
        _motionSeeded = false;
    }

    /// <summary>1 = steady, 0..1 breathing factor.</summary>
    public float PulseFactor(in FrameContext f)
    {
        float speed = PulseSpeed.Evaluate(f.Time, f);
        if (MathF.Abs(speed) < 1e-4f) return 1f;
        float depth = MathUtil.Clamp01(PulseDepth.Evaluate(f.Time, f));
        float phase = (float)(f.Motion * speed * MathUtil.Tau) + MathUtil.DegToRad(PhaseOffset.Evaluate(f.Time, f));
        return 1f - depth * 0.5f * (1f - MathF.Sin(phase));
    }

    /// <summary>
    /// The strobe gate, always in 0..1. This is where the safety limit is applied:
    /// the requested rate is clamped to <see cref="FrameContext.StrobeMaxHz"/>, which
    /// the engine sets from the operator's cap and which is itself bounded by
    /// <see cref="StrobeLimiter.AbsoluteMaxHz"/>. Nothing downstream can widen it.
    /// </summary>
    public float StrobeFactor(in FrameContext f)
    {
        float depth = MathUtil.Clamp01(StrobeDepth.Evaluate(f.Time, f));
        if (depth <= 0.0001f) return 1f;

        float requested = MathF.Abs(StrobeHz.Evaluate(f.Time, f));
        if (requested < 1e-4f) return 1f;

        // Hard clamp. The context value is already <= AbsoluteMaxHz, so this is a
        // belt-and-braces ceiling and not the primary limit.
        float hz = MathF.Min(requested, MathF.Min(f.StrobeMaxHz, (float)StrobeLimiter.AbsoluteMaxHz));
        if (hz < 1e-4f) return 1f;

        double cycles = f.Time * hz + PhaseOffset.Evaluate(f.Time, f) / 360.0;
        double frac = cycles - Math.Floor(cycles);

        float gate = StrobeShape == StrobeWave.Square
            ? (frac < 0.5 ? 1f : 0f)
            : 0.5f + 0.5f * MathF.Sin((float)(frac * MathUtil.Tau));

        // Reduced motion never removes the effect outright (that would read as a
        // fault); it caps how dark the gate gets so the beat stays gentle.
        float floor = f.ReducedMotion ? 0.45f : 0f;
        gate = floor + gate * (1f - floor);

        return 1f - depth * (1f - gate);
    }

    /// <summary>Pulse and strobe combined: the single factor applied to brightness.</summary>
    public float ModulationFactor(in FrameContext f) => PulseFactor(f) * StrobeFactor(f);

    /// <summary>Fills the GPU payload for one frame. This is the only drawing contract.</summary>
    public virtual void WriteInstance(ref InstanceData d, in FrameContext f)
    {
        float pulse = ModulationFactor(f);
        float phase = MathUtil.DegToRad(PhaseOffset.Evaluate(f.Time, f));
        float swaySpeed = SwaySpeed.Evaluate(f.Time, f);
        float sway = SwayAmount.Evaluate(f.Time, f);
        float swayAngle = MathF.Sin((float)(f.Motion * swaySpeed * MathUtil.Tau) + phase) * MathUtil.DegToRad(sway);

        float rotation = Transform.RotationDeg.Evaluate(f.Time, f) + _spinAngle + MathUtil.RadToDeg(swayAngle);

        float orbitRadius = OrbitRadius.Evaluate(f.Time, f);
        float ox = MathF.Sin(MathUtil.DegToRad(_orbitAngle)) * orbitRadius;
        float oy = MathF.Cos(MathUtil.DegToRad(_orbitAngle)) * orbitRadius;

        float cx = Transform.X.Evaluate(f.Time, f) + ox;
        float cy = Transform.Y.Evaluate(f.Time, f) + oy;

        float scaleX = Transform.ScaleX.Evaluate(f.Time, f);
        float scaleY = Transform.ScaleY.Evaluate(f.Time, f);

        // Rect.zw is the *unscaled* local size so that the fragment shader can always
        // normalise its own coordinates to [-1,1]; scaling happens in the vertex stage.
        Vector2 half = LocalHalfSize * pulse;
        Vector2 quadOffset = QuadOffset;

        float intensity = Intensity.Evaluate(f.Time, f) * f.MasterIntensity;
        if (f.Blackout) intensity = 0f;

        d.Rect = new Vector4(cx + quadOffset.X, cy + quadOffset.Y, half.X, half.Y);
        d.Xform = new Vector4(MathUtil.DegToRad(rotation), scaleX, scaleY, LocalPadding * MathF.Max(MathF.Abs(scaleX), MathF.Abs(scaleY)));
        d.Time = new Vector4((float)f.Time, f.Dt, (float)f.Frame, f.Aspect);
        d.Flags = new Vector4(0f, 1f, intensity, 0f);
        d.Color0 = new Vector4(Color.R, Color.G, Color.B, 1f);
        d.Color1 = new Vector4(1f, 1f, 1f, 1f);
        d.ColorMod = new Vector4(
            Color.Hue.Evaluate(f.Time, f),
            Color.Saturation.Evaluate(f.Time, f),
            Color.Brightness.Evaluate(f.Time, f) * intensity,
            Color.Alpha.Evaluate(f.Time, f));

        WriteShapeParams(ref d, f, half);
    }

    /// <summary>Sources override this to fill A..G with their generator parameters.</summary>
    protected virtual void WriteShapeParams(ref InstanceData d, in FrameContext f, Vector2 halfSize) { }
}

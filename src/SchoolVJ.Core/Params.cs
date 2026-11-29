using System.Text.Json.Serialization;

namespace SchoolVJ.Core;

/// <summary>
/// A live parameter. It has a static base value, optional keyframe animation and
/// optional modulator chains. Every generator parameter that the operator can move
/// during a show is an AnimatedParam, so the same UI works with and without motion.
/// </summary>
public sealed class AnimatedParam
{
    public float Base { get; set; }

    /// <summary>
    /// Lower bound. The default is negative infinity ("unbounded"), which plain
    /// JSON cannot express, hence the converter.
    /// </summary>
    [JsonConverter(typeof(NonFiniteFloatConverter))]
    public float Min { get; set; } = float.NegativeInfinity;

    /// <summary>Upper bound. See <see cref="Min"/>.</summary>
    [JsonConverter(typeof(NonFiniteFloatConverter))]
    public float Max { get; set; } = float.PositiveInfinity;

    /// <summary>Optional keyframe track (Phase 4/5). Evaluated before modulators.</summary>
    public AnimationTrack? Track { get; set; }

    /// <summary>Additive modulators applied after the track (Phase 3).</summary>
    public List<Modulator> Modulators { get; set; } = new();

    [JsonIgnore]
    public bool IsAnimated => (Track is { Keys.Count: > 0 }) || Modulators.Count > 0;

    public AnimatedParam() { }

    public AnimatedParam(float value, float min = float.NegativeInfinity, float max = float.PositiveInfinity)
    {
        Base = value; Min = min; Max = max;
    }

    /// <summary>Effective value at a given show time, honouring track + modulators.</summary>
    /// <remarks>
    /// The frame carries whatever is not a function of time - currently the audio bands.
    /// It travels as an argument rather than through a static field because a static
    /// would make the value depend on which thread asked last, which is exactly the bug
    /// that shows up as a parameter that jitters only when the preview is closed.</remarks>
    public float Evaluate(double time, in FrameContext frame)
    {
        // Keyframes stay time-only: an operator who drew a ramp over the length of a
        // scene asked for that ramp, not for it to be squashed by whatever is playing.
        float v = Track is { Keys.Count: > 0 } ? Track!.Evaluate(time) : Base;
        for (int i = 0; i < Modulators.Count; i++)
            v += Modulators[i].Evaluate(time, frame) * Modulators[i].Amount;
        return MathUtil.Clamp(v, Min, Max);
    }

    /// <summary>
    /// Evaluates with no frame. Sound for tests and headless tools; silent for audio.
    /// </summary>
    public float Evaluate(double time) => Evaluate(time, FrameContext.Default);

    public AnimatedParam Clone() => new()
    {
        Base = Base,
        Min = Min,
        Max = Max,
        Track = Track?.Clone(),
        Modulators = Modulators.Select(m => m.Clone()).ToList(),
    };
}

public sealed class Keyframe
{
    public double Time { get; set; }
    public float Value { get; set; }
    public EasingKind Easing { get; set; } = EasingKind.Smooth;
    public Keyframe() { }
    public Keyframe(double time, float value, EasingKind easing = EasingKind.Smooth)
    { Time = time; Value = value; Easing = easing; }
    public Keyframe Clone() => new(Time, Value, Easing);
}

public sealed class AnimationTrack
{
    public List<Keyframe> Keys { get; set; } = new();
    public bool Loop { get; set; } = true;
    public double Duration { get; set; } = 10.0;

    public float Evaluate(double time)
    {
        if (Keys.Count == 0) return 0f;
        if (Keys.Count == 1) return Keys[0].Value;

        double t = time;
        if (Loop && Duration > 0.0001)
            t = ((t % Duration) + Duration) % Duration;

        var keys = Keys.OrderBy(k => k.Time).ToList();
        if (t <= keys[0].Time) return keys[0].Value;
        if (t >= keys[^1].Time) return keys[^1].Value;

        for (int i = 0; i < keys.Count - 1; i++)
        {
            var a = keys[i];
            var b = keys[i + 1];
            if (t < a.Time || t > b.Time) continue;
            double span = b.Time - a.Time;
            float local = span <= 0.0000001 ? 1f : (float)((t - a.Time) / span);
            return MathUtil.Lerp(a.Value, b.Value, Easing.Apply(a.Easing, local));
        }
        return keys[^1].Value;
    }

    public AnimationTrack Clone() => new()
    {
        Loop = Loop,
        Duration = Duration,
        Keys = Keys.Select(k => k.Clone()).ToList(),
    };
}

/// <summary>Which generator a modulator produces.</summary>
/// <remarks>
/// <c>Kind</c> picks the shape within a generator, so several kinds can share one
/// implementation - every oscillator shape is an <see cref="OscillatorModulator"/>
/// with a different <c>Kind</c>, while audio and envelope each need their own.
/// </remarks>
public enum ModulatorKind { Sine, Triangle, Saw, Square, Random, SmoothNoise, Audio, Envelope }

/// <summary>Which part of the signal an audio modulator follows.</summary>
public enum AudioBand
{
    /// <summary>Overall loudness.</summary>
    Volume,

    /// <summary>20-250 Hz. Bass drums and bass lines.</summary>
    Bass,

    /// <summary>250-2000 Hz. Vocals, guitars, most of a beat.</summary>
    Mid,

    /// <summary>2000-16000 Hz. Hats, cymbals, brilliance.</summary>
    Treble,

    /// <summary>
    /// The beat flash envelope: 1 on a beat, decaying to 0 before the next one.
    /// </summary>
    /// <remarks>
    /// Not a band of the spectrum. It is the tempo tracker's grid, turned into a shape a
    /// parameter can follow, because "pulse on every beat" is something an operator wires
    /// up far more often than any single frequency band - and doing it with the Bass band
    /// only works for music whose beat is carried by a kick drum.
    /// </remarks>
    Beat,

    /// <summary>One point along the whole spectrum, set by <see cref="AudioModulator.SpectrumAt"/>.</summary>
    Spectrum,
}

/// <summary>Base for all modulators. Evaluate returns roughly [-1,1].</summary>
/// <remarks>
/// The polymorphic discriminator is "type", not "kind": <see cref="Kind"/> is a
/// real property of this class, and two members called "kind" in one JSON object
/// make the document unreadable.
/// </remarks>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(OscillatorModulator), "osc")]
[JsonDerivedType(typeof(ValueNoiseModulator), "noise")]
[JsonDerivedType(typeof(AudioModulator), "audio")]
[JsonDerivedType(typeof(EnvelopeModulator), "env")]
public abstract class Modulator
{
    public ModulatorKind Kind { get; set; }
    /// <summary>Depth: how strongly the modulator contributes (in param units).</summary>
    public float Amount { get; set; } = 1f;
    /// <summary>Phase offset in degrees.</summary>
    public float Phase { get; set; }

    /// <summary>
    /// Evaluates without a frame, for the callers that have none.
    /// </summary>
    /// <remarks>
    /// Not every modulator can be evaluated this way. An
    /// <see cref="AudioModulator"/> is a function of the world rather than of time, so
    /// given no frame it returns silence - which is the honest answer, and better than
    /// throwing in the middle of a preview render. Everything that renders a frame has
    /// one, so this overload exists for tests and for headless tool work.</remarks>
    public float Evaluate(double time) => Evaluate(time, FrameContext.Default);

    public abstract float Evaluate(double time, in FrameContext frame);

    public abstract Modulator Clone();
}

public sealed class OscillatorModulator : Modulator
{
    /// <summary>Cycles per second.</summary>
    public float Rate { get; set; } = 0.5f;

    public override float Evaluate(double time, in FrameContext frame)
    {
        // Motion runs on the tempo clock when there is one, and on show time otherwise.
        // The caller's `time` is show time; a frame that carries a motion clock has
        // decided that all motion should follow the music, and every oscillator obeys
        // without having to be told. A frame without one - a test, a probe, a headless
        // tool - falls back to the argument, which is what keeps "evaluate at t" meaning
        // what it says.
        double clock = frame.MotionTime ?? time;

        double phase = clock * Rate + Phase / 360.0;
        phase -= Math.Floor(phase);

        return Kind switch
        {
            ModulatorKind.Sine => (float)Math.Sin(phase * MathUtil.Tau),
            ModulatorKind.Triangle => (float)(1.0 - Math.Abs((phase % 0.5) * 4.0 - 2.0)),
            ModulatorKind.Saw => (float)((phase % 0.25) * 4.0 - 1.0),
            // A true 50% duty square in [-1, 1], like every other shape here. A
            // smoothstep of phase/1.5 saturates at 1 for most of the cycle, which
            // gives an 81% high waveform - a brief dip, not a square.
            ModulatorKind.Square => phase < 0.5 ? 1f : -1f,
            _ => (float)Math.Sin(phase * MathUtil.Tau),
        };
    }

    public override Modulator Clone() => new OscillatorModulator { Kind = Kind, Amount = Amount, Phase = Phase, Rate = Rate };
}

public sealed class ValueNoiseModulator : Modulator
{
    public float Rate { get; set; } = 0.5f;
    public int Seed { get; set; }

    public override float Evaluate(double time, in FrameContext frame) =>
        MathUtil.ValueNoise1D((float)(time * Rate) + Phase / 360f, Seed);

    public override Modulator Clone() => new ValueNoiseModulator { Kind = Kind, Amount = Amount, Phase = Phase, Rate = Rate, Seed = Seed };
}

/// <summary>
/// Follows the music: any band of the live signal, scaled into 0..1 so it can be added to
/// a parameter like every other modulator.
/// </summary>
/// <remarks>
/// <para><b>Why the output is silent in silence.</b> A band at rest must contribute
/// exactly nothing, so the parameter sits at its base value and the show looks the same
/// with audio switched on as with it off. A modulator that answered a fraction of
/// something in a quiet room would leave the operator unable to tell whether their show
/// was doing what they set it to do.</para>
///
/// <para><b>Why there is a floor.</b> A room has noise: a fan, a projector, the operator
/// breathing. Without a threshold, that noise pins the modulator to a small permanent
/// offset and every "on the beat" look is really "on the beat plus never quite off".
/// <see cref="Floor"/> is the level below which the answer is silence.</para>
///
/// <para><b>Why <see cref="Depth"/> is a level and not a percentage.</b> Stating the
/// sensitivity as the band level at which the response reaches full is a number an
/// operator can set from what they hear. A percentage of the range above the floor reads
/// as a position on a slider whose meaning depends on where the floor happens to be.
/// </para>
///
/// <para><b>Why the output never goes negative.</b> A level carries no information about
/// how far <i>below</i> its own minimum to go - silence is that minimum, and there is
/// nothing quieter. So the modulator contributes zero in silence and a positive amount
/// when the music is loud, and an operator who wants a parameter to fall as the room
/// quiets sets a negative <see cref="Modulator.Amount"/>. The alternative, centring the band
/// so it swings both ways, was built here and measured: it is discontinuous at the floor,
/// snapping a parameter from its base value straight to fully inverted the instant the
/// signal crosses the threshold. A parameter that jumps is a parameter nobody can put on a
/// projector.</para>
/// </remarks>
public sealed class AudioModulator : Modulator
{
    /// <summary>Which part of the signal to follow.</summary>
    public AudioBand Band { get; set; } = AudioBand.Volume;

    /// <summary>Where along the spectrum <see cref="AudioBand.Spectrum"/> reads.</summary>
    public float SpectrumAt { get; set; } = 0.5f;

    /// <summary>Level below which there is nothing to react to, 0..1.</summary>
    public float Floor { get; set; } = 0.02f;

    /// <summary>
    /// The band level at which the response reaches full, 0..1.
    /// </summary>
    /// <remarks>
    /// Always taken to be at least just above <see cref="Floor"/>. Two settings that
    /// cross - a floor of 0.5 and a depth of 0.3 - describe no level at all, and the range
    /// between them is treated as empty rather than inverted, because a mis-set pair of
    /// sliders that made quiet music produce maximum movement would be found in a room
    /// with the projector running and nowhere else.
    /// </remarks>
    public float Depth { get; set; } = 0.8f;

    public override float Evaluate(double time, in FrameContext frame)
    {
        // Checked before reading anything: the one thing no band should ever do is react
        // to a signal that is not there.
        if (!frame.Audio.IsActive) return 0f;

        // Volume reads the RMS, not AudioLevels.Level, and the reason is what the two
        // numbers do to real music. Level is the peak sample of the window, so any track
        // mastered near full scale pins it at 1.0 - measured on this machine against
        // Stereo Mix: level 1.0000 with rms 0.5228. A modulator driven by that is at its
        // ceiling from the first beat to the last, so it reads as "the depth control does
        // nothing" while the panel shows a healthy signal. RMS is the steadier of the two
        // (it says so in AudioLevel) and it is what carries the dynamics.
        //
        // The peak is not discarded: it stays the number a meter shows, because a meter
        // that hides clipping is a meter that cannot warn you. Bass, Mid and Treble were
        // already mean-like and needed none of this.
        float raw = Band switch
        {
            AudioBand.Volume => frame.Audio.Rms,
            AudioBand.Bass => frame.Audio.Bass,
            AudioBand.Mid => frame.Audio.Mid,
            AudioBand.Treble => frame.Audio.Treble,
            AudioBand.Beat => frame.Audio.Beat,
            AudioBand.Spectrum => frame.Audio.Band(SpectrumAt),
            _ => frame.Audio.Rms,
        };

        float floor = MathUtil.Clamp01(Floor);
        float depth = MathUtil.Clamp01(Depth);

        // Max, not a bare subtraction: a depth below the floor would give a negative span
        // and invert the response.
        float span = Math.Max(0.0001f, depth - floor);
        float t = MathUtil.Clamp01((raw - floor) / span);

        // Squared rather than linear. A linear response spends most of its travel on
        // quiet passages and slams the rest; the square puts the bottom of the range
        // where a room's noise floor is and leaves the top of the range for the drop.
        //
        // It also leaves the curve's value at zero and its slope at zero at the floor, so
        // the response leaves silence smoothly instead of stepping off it - which a
        // measurement of monotonicity caught the first version failing to do.
        return t * t;
    }

    public override Modulator Clone() => new AudioModulator
    {
        Kind = Kind, Amount = Amount, Phase = Phase,
        Band = Band, SpectrumAt = SpectrumAt, Floor = Floor, Depth = Depth,
    };
}

/// <summary>
/// Attack / decay / sustain / release, repeating on a period measured in show time.
/// </summary>
/// <remarks>
/// <para>The one modulator that is neither periodic nor random, and the one that makes
/// a repeating look: it rises fast, falls slowly, holds, and resets. A slow envelope on
/// beam intensity is the difference between "breathing" and "flashing", and it is the
/// shape a spotlight operator reaches for without being able to name it.</para>
///
/// <para>It reads show time, not wall-clock time, so it pauses with the transport and
/// loops predictably in the preview exactly as it will on the projector.</para>
/// </remarks>
public sealed class EnvelopeModulator : Modulator
{
    /// <summary>Seconds from the start of the cycle to full.</summary>
    public float Attack { get; set; } = 0.05f;

    /// <summary>Seconds from full down to the sustain level.</summary>
    public float Decay { get; set; } = 0.4f;

    /// <summary>Level held between decay and release, 0..1.</summary>
    public float Sustain { get; set; } = 0.6f;

    /// <summary>Seconds from the sustain level back to silence.</summary>
    public float Release { get; set; } = 0.5f;

    /// <summary>Seconds per cycle. Zero or less is treated as one second.</summary>
    public float Period { get; set; } = 2f;

    /// <summary>Hold at full between attack and decay instead of passing straight on.</summary>
    public bool Hold { get; set; }

    public override float Evaluate(double time, in FrameContext frame)
    {
        double period = Math.Max(0.001, Period);
        double t = (time + Phase / 360.0 * period) % period;
        if (t < 0) t += period;

        double attack = Math.Max(0.0, Attack);
        double decay = Math.Max(0.0, Decay);
        double release = Math.Max(0.0, Release);
        double sustain = MathUtil.Clamp01(Sustain);

        // Stages are measured against the period rather than given fixed times, so
        // shortening the period compresses the whole shape instead of leaving the
        // attack at half a second of a 200 ms cycle and pushing everything off the end.
        double total = attack + decay + release;
        if (total > period)
        {
            double scale = period / total;
            attack *= scale; decay *= scale; release *= scale;
        }

        double level;
        if (t < attack)
        {
            level = attack <= 0 ? 1.0 : t / attack;
        }
        else if (t < attack + decay)
        {
            double u = decay <= 0 ? 1.0 : (t - attack) / decay;
            level = 1.0 + (sustain - 1.0) * u;
        }
        else if (Hold && t < period - release)
        {
            level = sustain;
        }
        else
        {
            double start = Hold ? period - release : attack + decay;
            double u = release <= 0 ? 1.0 : (t - start) / release;
            level = sustain * (1.0 - Math.Clamp(u, 0.0, 1.0));
        }

        // Centred like the audio one, so an envelope adds to a parameter rather than
        // pushing it always upwards.
        return (float)(level * 2.0 - 1.0);
    }

    public override Modulator Clone() => new EnvelopeModulator
    {
        Kind = Kind, Amount = Amount, Phase = Phase,
        Attack = Attack, Decay = Decay, Sustain = Sustain, Release = Release,
        Period = Period, Hold = Hold,
    };
}

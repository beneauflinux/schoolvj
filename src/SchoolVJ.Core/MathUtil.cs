using System.Globalization;
using System.Text.Json.Serialization;

namespace SchoolVJ.Core;

/// <summary>Small 2D vector. All engine coordinates are "frame units":
/// 1.0 = the height of the output frame, origin at the frame centre, +Y up.</summary>
public struct Vec2
{
    public float X, Y;

    [JsonConstructor]
    public Vec2(float x, float y) { X = x; Y = y; }

    public static Vec2 Zero => new(0, 0);
    public static Vec2 operator +(Vec2 a, Vec2 b) => new(a.X + b.X, a.Y + b.Y);
    public static Vec2 operator *(Vec2 a, float s) => new(a.X * s, a.Y * s);
    public static Vec2 operator *(float s, Vec2 a) => new(a.X * s, a.Y * s);
    public static Vec2 operator -(Vec2 a, Vec2 b) => new(a.X - b.X, a.Y - b.Y);

    public float Length => MathF.Sqrt(X * X + Y * Y);

    public override string ToString() =>
        string.Format(CultureInfo.InvariantCulture, "({0:0.###}, {1:0.###})", X, Y);
}

/// <summary>Math helpers shared by the model and the renderer.</summary>
public static class MathUtil
{
    public const float Tau = MathF.Tau;
    public const float Pi = MathF.PI;

    public static float Clamp(float v, float min, float max) => v < min ? min : v > max ? max : v;
    public static float Clamp01(float v) => Clamp(v, 0f, 1f);
    public static int ClampInt(int v, int min, int max) => v < min ? min : v > max ? max : v;

    public static float Lerp(float a, float b, float t) => a + (b - a) * t;

    public static float Remap(float v, float inMin, float inMax, float outMin, float outMax)
    {
        if (MathF.Abs(inMax - inMin) < 1e-9f) return outMin;
        return Lerp(outMin, outMax, Clamp01((v - inMin) / (inMax - inMin)));
    }

    public static float SmoothStep(float t)
    {
        t = Clamp01(t);
        return t * t * (3f - 2f * t);
    }

    public static float DegToRad(float deg) => deg * (Pi / 180f);
    public static float RadToDeg(float rad) => rad * (180f / Pi);

    /// <summary>Wraps degrees into [0, 360).</summary>
    public static float Wrap360(float deg) => deg - 360f * MathF.Floor(deg / 360f);

    /// <summary>Framerate independent exponential smoothing.</summary>
    public static float Damp(float current, float target, float halfLifeSeconds, float dt)
    {
        if (halfLifeSeconds <= 0f) return target;
        return Lerp(target, current, MathF.Exp(-dt * 0.6931472f / halfLifeSeconds));
    }

    /// <summary>Deterministic hash in [0,1). Used for reproducible noise/random.</summary>
    public static float Hash01(int a, int b = 0, int c = 0)
    {
        unchecked
        {
            uint h = 2166136261u;
            h = (h ^ (uint)a) * 16777619u;
            h = (h ^ (uint)b) * 16777619u;
            h = (h ^ (uint)c) * 16777619u;
            h ^= h >> 15;
            h *= 2246822519u;
            h ^= h >> 13;
            return (h & 0x00FFFFFFu) / 16777216f;
        }
    }

    public static float ValueNoise1D(float x, int seed = 0)
    {
        int i = (int)MathF.Floor(x);
        float f = x - i;
        float a = Hash01(i, seed);
        float b = Hash01(i + 1, seed);
        return Lerp(a, b, SmoothStep(f)) * 2f - 1f;
    }

    /// <summary>Smooth fractal noise in [-1,1]. Pure function, no allocation.</summary>
    public static float SmoothNoise1D(float x, int seed = 0, int octaves = 3)
    {
        float sum = 0f, amp = 1f, freq = 1f, norm = 0f;
        for (int o = 0; o < octaves; o++)
        {
            sum += ValueNoise1D(x * freq, seed + o * 17) * amp;
            norm += amp;
            amp *= 0.5f;
            freq *= 2.07f;
        }
        return norm > 0f ? sum / norm : 0f;
    }
}

/// <summary>Interpolation curves used by keyframes.</summary>
public enum EasingKind { Linear, Smooth, EaseIn, EaseOut, EaseInOut, Exponential, Step }

public static class Easing
{
    public static float Apply(EasingKind kind, float t)
    {
        t = MathUtil.Clamp01(t);
        return kind switch
        {
            EasingKind.Linear => t,
            EasingKind.Smooth => t * t * (3f - 2f * t),
            EasingKind.EaseIn => t * t,
            EasingKind.EaseOut => 1f - (1f - t) * (1f - t),
            EasingKind.EaseInOut => t < 0.5f ? 2f * t * t : 1f - MathF.Pow(-2f * t + 2f, 2f) / 2f,
            EasingKind.Exponential => t <= 0f ? 0f : 1f - MathF.Exp(-5f * t),
            EasingKind.Step => t < 1f ? 0f : 1f,
            _ => t,
        };
    }
}

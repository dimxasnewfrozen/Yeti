using System.Numerics;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>
/// Trauma-based camera shake on a camera entity (any camera, rig or not): add trauma on a hit or an explosion
/// (<see cref="AddTrauma"/>), it decays over time, and the shake strength is trauma raised to <see cref="Exponent"/>,
/// so small knocks barely move the view and big ones shake hard. The motion is smooth noise, seeded by
/// <see cref="Seed"/>: the same seed and the same trauma give the same shake every run.
/// </summary>
/// <remarks>
/// The shake is applied to the camera's render matrix only, in <see cref="Phase.PostUpdate"/> after the
/// <see cref="CameraRig"/> (<see cref="SystemOrder.Engine"/> + 60), so it never accumulates in the transform and gameplay
/// reading the camera's <c>Transform3D</c> or <c>WorldMatrix</c> doesn't see it. Its clock runs on the scaled frame time,
/// so it freezes while the game is paused.
/// </remarks>
public struct CameraShake : IComponent
{
    /// <summary>The current trauma, 0..1. Add to it with <see cref="AddTrauma"/>; it decays by <see cref="Decay"/> per second.</summary>
    [Range(0, 1)]
    public float Trauma;

    /// <summary>Trauma lost per second. Default 1 (a full shake settles in a second).</summary>
    [Range(0)]
    public float Decay;

    /// <summary>Shake strength = trauma ^ exponent. Default 2.</summary>
    public float Exponent;

    /// <summary>The largest yaw and pitch offset in degrees, at full strength. Default 3.</summary>
    [Range(0), Unit(FieldUnit.Degrees)]
    public float MaxAngle;

    /// <summary>The largest roll offset in degrees, at full strength. Default 2.</summary>
    [Range(0), Unit(FieldUnit.Degrees)]
    public float MaxRoll;

    /// <summary>The largest position offset in meters along the camera's own axes (right, up, back), at full strength. Default (0.1, 0.1, 0).</summary>
    [Unit(FieldUnit.Meters)]
    public Vector3 MaxOffset;

    /// <summary>How fast the noise moves, in cycles per second. Default 15.</summary>
    [Range(0), Unit(FieldUnit.Hertz)]
    public float Frequency;

    /// <summary>The noise seed. 0 works like any other value.</summary>
    public int Seed;

    /// <summary>The noise clock in seconds, advanced by the shake system.</summary>
    [Transient] public float Time;

    /// <summary>A shake with no trauma and the defaults listed on each field.</summary>
    public CameraShake()
    {
        Decay = 1f;
        Exponent = 2f;
        MaxAngle = 3f;
        MaxRoll = 2f;
        MaxOffset = new Vector3(0.1f, 0.1f, 0f);
        Frequency = 15f;
    }

    /// <summary>Adds <paramref name="amount"/> trauma (clamped to 0..1).</summary>
    public void AddTrauma(float amount) => Trauma = Math.Clamp(Trauma + amount, 0f, 1f);

    /// <summary>The current shake strength: <see cref="Trauma"/> ^ <see cref="Exponent"/>.</summary>
    public readonly float Strength => Trauma <= 0f ? 0f : MathF.Pow(Math.Clamp(Trauma, 0f, 1f), Exponent > 0f ? Exponent : 1f);
}

/// <summary>Seeded smooth noise for <see cref="CameraShake"/>: deterministic, allocation-free.</summary>
public static class ShakeNoise
{
    /// <summary>
    /// Smooth value noise in −1..1 at time <paramref name="t"/> (in noise cycles) for one <paramref name="channel"/>
    /// (yaw, pitch, roll, x, y, z use 0..5) and <paramref name="seed"/>. The same inputs always give the same value.
    /// </summary>
    public static float Sample(int seed, int channel, float t)
    {
        if (!float.IsFinite(t)) return 0f;
        var floor = MathF.Floor(t);
        var i = (long)floor;
        var f = t - floor;
        var a = Lattice(seed, channel, i);
        var b = Lattice(seed, channel, i + 1);
        var s = f * f * (3f - 2f * f); // smoothstep
        return a + (b - a) * s;
    }

    private static float Lattice(int seed, int channel, long i)
    {
        unchecked
        {
            var h = (uint)seed * 0x9E3779B1u ^ (uint)channel * 0x85EBCA77u ^ (uint)i * 0xC2B2AE3Du ^ (uint)(i >> 32) * 0x27D4EB2Fu;
            h ^= h >> 15;
            h *= 0x2C1B3C6Du;
            h ^= h >> 12;
            h *= 0x297A2D39u;
            h ^= h >> 15;
            return (h >> 8) * (2f / 16777216f) - 1f;
        }
    }

    /// <summary>
    /// The local offset a shake applies at time <paramref name="time"/> (seconds) with <paramref name="strength"/>: a
    /// rotation and translation in the camera's own space, as a matrix to multiply in front of its world matrix.
    /// </summary>
    public static Matrix4x4 Offset(in CameraShake shake, float time, float strength)
    {
        if (!(strength > 0f)) return Matrix4x4.Identity;
        var t = time * shake.Frequency;
        const float k = MathF.PI / 180f;
        var yaw = Sample(shake.Seed, 0, t) * shake.MaxAngle * strength * k;
        var pitch = Sample(shake.Seed, 1, t) * shake.MaxAngle * strength * k;
        var roll = Sample(shake.Seed, 2, t) * shake.MaxRoll * strength * k;
        var offset = new Vector3(Sample(shake.Seed, 3, t), Sample(shake.Seed, 4, t), Sample(shake.Seed, 5, t)) * shake.MaxOffset * strength;
        var m = Matrix4x4.CreateFromYawPitchRoll(yaw, pitch, roll);
        m.Translation = offset;
        return m;
    }
}

/// <summary>Decays trauma and shakes each <see cref="CameraShake"/> camera's render matrix, after the rig.</summary>
internal sealed class CameraShakeSystem : QuerySystem<CameraShake, RenderMatrix>
{
    protected override void OnUpdate()
    {
        var dt = Delta;
        foreach (var chunk in Query.Chunks)
        {
            var shakes = chunk.Span1;
            var matrices = chunk.Span2;
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var shake = ref shakes[i];
                shake.Time += dt;
                var strength = shake.Strength;
                if (strength > 0f) matrices[i].Value = ShakeNoise.Offset(shake, shake.Time, strength) * matrices[i].Value;
                if (dt > 0f) shake.Trauma = MathF.Max(0f, shake.Trauma - MathF.Max(shake.Decay, 0f) * dt);
            }
        }
    }
}

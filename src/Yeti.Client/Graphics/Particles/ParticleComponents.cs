using System.Numerics;

namespace Yeti.Graphics;

/// <summary>Where an emitter spawns its particles, in the emitter's local space.</summary>
public enum ParticleShape
{
    /// <summary>At the emitter's origin, moving along <see cref="ParticleEmitter.Direction"/>.</summary>
    Point,

    /// <summary>
    /// Inside a circle (2D, in the XY plane) or a sphere (3D) of <see cref="ParticleEmitter.Radius"/>, moving outwards
    /// from the center.
    /// </summary>
    Sphere,

    /// <summary>Inside a box of <see cref="ParticleEmitter.BoxSize"/> centered on the origin, moving along <see cref="ParticleEmitter.Direction"/>.</summary>
    Box,

    /// <summary>
    /// At the origin (or within <see cref="ParticleEmitter.Radius"/> of it), moving along <see cref="ParticleEmitter.Direction"/>
    /// spread by up to <see cref="ParticleEmitter.ConeAngle"/> degrees: a cone in 3D, an arc in 2D.
    /// </summary>
    Cone,
}

/// <summary>Which space live particles are simulated in.</summary>
public enum ParticleSpace
{
    /// <summary>Particles stay where they were spawned when the emitter moves (trails, smoke, impacts).</summary>
    World,

    /// <summary>Particles move, rotate and scale with the emitter (an aura around a character).</summary>
    Local,
}

/// <summary>How particles combine with what is behind them.</summary>
public enum ParticleBlend
{
    /// <summary>Ordinary transparency.</summary>
    Alpha,

    /// <summary>Colors add up and brighten (fire, sparks, magic). Order-independent.</summary>
    Additive,
}

/// <summary>
/// How 3D particles react to the scene's light and fog (<see cref="Graphics.Lighting"/>). Flags: combine
/// <see cref="Lit"/> and <see cref="Fog"/>. 2D particles ignore it.
/// </summary>
[Flags]
public enum ParticleLighting
{
    /// <summary>Drawn in their own colors, whatever the lights (fire, sparks, magic). The default.</summary>
    Unlit = 0,

    /// <summary>
    /// Shaded by the scene's ambient light plus its directional, point and spot lights (smoke, dust, snow). Each particle
    /// is lit once at its center, as a soft camera-facing card (half-Lambert, so lights behind it still show through a
    /// little); point and spot lights fade with distance like on surfaces. No shadows: particles neither cast nor
    /// receive them. Point and spot lights are the strongest ones reaching the emitter, up to
    /// <see cref="Particles.MaxLightsPerEmitter"/>.
    /// </summary>
    Lit = 1,

    /// <summary>
    /// Fade into <see cref="Graphics.Lighting.Fog"/> with distance from the camera, like surfaces. Alpha-blended
    /// particles take on the fog color; additive ones fade out. Nothing changes while there is no fog.
    /// </summary>
    Fog = 2,
}

/// <summary>What an untextured particle looks like.</summary>
public enum ParticleLook
{
    /// <summary>A solid square.</summary>
    Square,

    /// <summary>A solid disc.</summary>
    Circle,

    /// <summary>A disc that fades out towards its edge (smoke, glow).</summary>
    Soft,
}

/// <summary>
/// Where an emitter's particles are simulated: on the CPU (every backend, every emitter kind) or in compute on the GPU
/// (native Vulkan and SDL3; 3D billboard emitters). Configure the GPU side with <see cref="Particles.Gpu"/>.
/// </summary>
public enum ParticleSimulation
{
    /// <summary>On the CPU, on every backend. The default.</summary>
    Cpu,

    /// <summary>
    /// On the GPU when it can run there: the device has compute (<c>GpuCaps.Compute</c>: native Vulkan and SDL3), the
    /// emitter is a 3D billboard emitter (no <see cref="ParticleEmitter.Mesh"/>), the GPU budget isn't 0
    /// (<see cref="GpuParticleSettings.Capacity"/>, <see cref="RenderQuality.MaxGpuParticles"/>) and an emitter slot is
    /// free. Otherwise on the CPU, quietly.
    /// </summary>
    Auto,

    /// <summary>
    /// Like <see cref="Auto"/>, but falling back to the CPU logs one warning (on raylib/GL, which has no compute, for a 2D
    /// or mesh emitter, or with no slot free).
    /// </summary>
    Gpu,
}

/// <summary>
/// What a GPU-simulated particle does when it reaches the scene's depth buffer (last frame's, from the last camera that
/// drew GPU particles with a depth texture). The CPU simulation ignores it.
/// </summary>
public enum ParticleCollision
{
    /// <summary>Particles pass through everything. The default.</summary>
    None,

    /// <summary>Particles bounce off the surface, keeping <see cref="ParticleEmitter.Bounciness"/> of their speed into it.</summary>
    Bounce,

    /// <summary>Particles die where they hit (rain, sparks).</summary>
    Kill,
}

/// <summary>A random range: each particle picks a value between <see cref="Min"/> and <see cref="Max"/>.</summary>
public struct ParticleRange
{
    /// <summary>The smallest value.</summary>
    public float Min;

    /// <summary>The largest value.</summary>
    public float Max;

    /// <summary>A range from <paramref name="min"/> to <paramref name="max"/>.</summary>
    public ParticleRange(float min, float max)
    {
        Min = min;
        Max = max;
    }

    /// <summary>A constant value.</summary>
    public ParticleRange(float value) : this(value, value) { }

    /// <summary>The value at <paramref name="t"/> (0..1) between <see cref="Min"/> and <see cref="Max"/>.</summary>
    public readonly float Lerp(float t) => Min + (Max - Min) * t;
}

/// <summary>One key of a <see cref="ParticleCurve"/>.</summary>
public struct CurveKey
{
    /// <summary>Normalized lifetime, 0 (born) to 1 (dies).</summary>
    [Range(0, 1)]
    public float Time;

    /// <summary>The value at <see cref="Time"/>.</summary>
    public float Value;

    /// <summary>Creates a key.</summary>
    public CurveKey(float time, float value)
    {
        Time = time;
        Value = value;
    }
}

/// <summary>
/// A value over a particle's lifetime, linear between up to four keys sorted by time. With no keys
/// (<see cref="Count"/> = 0, the default) it is 1 throughout.
/// </summary>
public struct ParticleCurve
{
    /// <summary>The maximum number of keys.</summary>
    public const int MaxKeys = 4;

    /// <summary>How many of the keys are used, 0..4.</summary>
    public int Count;

    /// <summary>The first key.</summary>
    public CurveKey Key0;

    /// <summary>The second key.</summary>
    public CurveKey Key1;

    /// <summary>The third key.</summary>
    public CurveKey Key2;

    /// <summary>The fourth key.</summary>
    public CurveKey Key3;

    /// <summary>A straight line from <paramref name="start"/> at birth to <paramref name="end"/> at death.</summary>
    public static ParticleCurve Linear(float start, float end) =>
        new() { Count = 2, Key0 = new CurveKey(0, start), Key1 = new CurveKey(1, end) };

    /// <summary>Rises from <paramref name="start"/> to <paramref name="peak"/> at <paramref name="peakTime"/>, then falls to <paramref name="end"/>.</summary>
    public static ParticleCurve Peak(float start, float peak, float peakTime, float end) =>
        new() { Count = 3, Key0 = new CurveKey(0, start), Key1 = new CurveKey(peakTime, peak), Key2 = new CurveKey(1, end) };

    /// <summary>The value at normalized lifetime <paramref name="t"/>.</summary>
    public readonly float Evaluate(float t)
    {
        var count = Math.Min(Count, MaxKeys);
        if (count <= 0) return 1f;
        var previous = Key(0);
        if (count == 1 || t <= previous.Time) return previous.Value;
        for (var i = 1; i < count; i++)
        {
            var next = Key(i);
            if (t <= next.Time)
            {
                var span = next.Time - previous.Time;
                return span > 1e-6f ? previous.Value + (next.Value - previous.Value) * ((t - previous.Time) / span) : next.Value;
            }
            previous = next;
        }
        return previous.Value;
    }

    private readonly CurveKey Key(int i) => i switch { 0 => Key0, 1 => Key1, 2 => Key2, _ => Key3 };
}

/// <summary>One key of a <see cref="ColorGradient"/>.</summary>
public struct GradientKey
{
    /// <summary>Normalized lifetime, 0 (born) to 1 (dies).</summary>
    [Range(0, 1)]
    public float Time;

    /// <summary>The color (with alpha) at <see cref="Time"/>.</summary>
    public Color Color;

    /// <summary>Creates a key.</summary>
    public GradientKey(float time, Color color)
    {
        Time = time;
        Color = color;
    }
}

/// <summary>
/// A color over a particle's lifetime, blended linearly between up to four keys sorted by time. With no keys
/// (<see cref="Count"/> = 0, the default) it is white throughout.
/// </summary>
public struct ColorGradient
{
    /// <summary>The maximum number of keys.</summary>
    public const int MaxKeys = 4;

    /// <summary>How many of the keys are used, 0..4.</summary>
    public int Count;

    /// <summary>The first key.</summary>
    public GradientKey Key0;

    /// <summary>The second key.</summary>
    public GradientKey Key1;

    /// <summary>The third key.</summary>
    public GradientKey Key2;

    /// <summary>The fourth key.</summary>
    public GradientKey Key3;

    /// <summary>A blend from <paramref name="start"/> at birth to <paramref name="end"/> at death.</summary>
    public static ColorGradient Linear(Color start, Color end) =>
        new() { Count = 2, Key0 = new GradientKey(0, start), Key1 = new GradientKey(1, end) };

    /// <summary>A blend through three colors, the middle one at <paramref name="middleTime"/>.</summary>
    public static ColorGradient Three(Color start, Color middle, float middleTime, Color end) =>
        new() { Count = 3, Key0 = new GradientKey(0, start), Key1 = new GradientKey(middleTime, middle), Key2 = new GradientKey(1, end) };

    /// <summary>The color at normalized lifetime <paramref name="t"/>, as 0..1 RGBA.</summary>
    public readonly Vector4 Evaluate(float t)
    {
        var count = Math.Min(Count, MaxKeys);
        if (count <= 0) return Vector4.One;
        var previous = Key(0);
        if (count == 1 || t <= previous.Time) return ToVector(previous.Color);
        for (var i = 1; i < count; i++)
        {
            var next = Key(i);
            if (t <= next.Time)
            {
                var span = next.Time - previous.Time;
                var k = span > 1e-6f ? (t - previous.Time) / span : 1f;
                return Vector4.Lerp(ToVector(previous.Color), ToVector(next.Color), k);
            }
            previous = next;
        }
        return ToVector(previous.Color);
    }

    private static Vector4 ToVector(Color c) => new Vector4(c.R, c.G, c.B, c.A) * (1f / 255f);

    private readonly GradientKey Key(int i) => i switch { 0 => Key0, 1 => Key1, 2 => Key2, _ => Key3 };
}

/// <summary>A burst: <see cref="Count"/> particles at once, at <see cref="Time"/> seconds into each emitter cycle.</summary>
public struct ParticleBurst
{
    /// <summary>Seconds after the cycle starts.</summary>
    [Range(0), Unit(FieldUnit.Seconds)]
    public float Time;

    /// <summary>How many particles; 0 disables the burst.</summary>
    [Range(0)]
    public int Count;

    /// <summary>
    /// How many times it fires per cycle: 0 or 1 fire once; a negative value repeats every <see cref="Interval"/>
    /// until the cycle ends.
    /// </summary>
    public int Cycles;

    /// <summary>Seconds between repeats when <see cref="Cycles"/> isn't 0 or 1 (at least 0.01).</summary>
    [Range(0.01), Unit(FieldUnit.Seconds)]
    public float Interval;

    /// <summary>A burst that fires once.</summary>
    public ParticleBurst(float time, int count)
    {
        Time = time;
        Count = count;
        Cycles = 1;
    }

    /// <summary>A burst that fires <paramref name="cycles"/> times (negative: until the cycle ends), <paramref name="interval"/> seconds apart.</summary>
    public ParticleBurst(float time, int count, int cycles, float interval)
    {
        Time = time;
        Count = count;
        Cycles = cycles;
        Interval = interval;
    }
}

/// <summary>
/// Up to four <see cref="ParticleBurst"/>s. A fixed-size block, so <see cref="ParticleEmitter"/> stays plain data that
/// scenes save. Need more bursts? Each burst can repeat (<see cref="ParticleBurst.Cycles"/>, <see cref="ParticleBurst.Interval"/>);
/// beyond that, put a second emitter on a child entity with the remaining bursts, or call <see cref="Particles.Emit(Entity, int)"/>
/// from a timer.
/// </summary>
public struct ParticleBursts
{
    /// <summary>The maximum number of bursts.</summary>
    public const int MaxBursts = 4;

    /// <summary>How many of the bursts are used, 0..4.</summary>
    public int Count;

    /// <summary>The first burst.</summary>
    public ParticleBurst Burst0;

    /// <summary>The second burst.</summary>
    public ParticleBurst Burst1;

    /// <summary>The third burst.</summary>
    public ParticleBurst Burst2;

    /// <summary>The fourth burst.</summary>
    public ParticleBurst Burst3;

    /// <summary>One burst.</summary>
    public static ParticleBursts One(ParticleBurst burst) => new() { Count = 1, Burst0 = burst };

    /// <summary>Burst <paramref name="i"/> (0..3).</summary>
    public readonly ParticleBurst this[int i] => i switch { 0 => Burst0, 1 => Burst1, 2 => Burst2, _ => Burst3 };
}

/// <summary>
/// Spawns, moves and draws particles: a client-only, cosmetic effect (servers never simulate it). Put it on an entity
/// with a <c>Transform2D</c> for a 2D effect or a <c>Transform3D</c> for a 3D one; control it with <see cref="Particles"/>.
/// </summary>
/// <remarks>
/// <para>Create it with <c>new ParticleEmitter()</c> or an object initializer, which run the defaults below;
/// <c>default(ParticleEmitter)</c> emits nothing visible.</para>
/// <para>2D emitters sort with other 2D renderables by <see cref="DrawOrder"/> (layer and order); 3D emitters draw as
/// camera-facing billboards after opaque geometry, depth-tested but not writing depth, on <see cref="DrawOrder.Layer"/>
/// (default 0). 2D is y-down: "up" is (0, -1, 0). Particles are unlit unless <see cref="Lighting"/> says otherwise.</para>
/// <para>Particles live in pooled arrays owned by <see cref="Particles"/>, kept per entity and freed when the entity or
/// this component goes away. Changing fields takes effect for particles spawned afterwards (curves and colors apply to
/// live ones at once).</para>
/// </remarks>
public struct ParticleEmitter : IComponent
{
    // ------------------------------------------------------------ emission

    /// <summary>Start playing when the emitter first appears. Default true. Otherwise call <see cref="Particles.Play"/>.</summary>
    public bool PlayOnStart;

    /// <summary>Seconds per cycle. Bursts are timed within a cycle. Default 1.</summary>
    [Unit(FieldUnit.Seconds)]
    public float Duration;

    /// <summary>Start a new cycle when one ends (default true); otherwise stop emitting after one cycle.</summary>
    public bool Loop;

    /// <summary>For looping emitters: start as if one full cycle had already run, so the effect is already filled in.</summary>
    public bool Prewarm;

    /// <summary>Particles per second while playing. Default 10.</summary>
    [Range(0)]
    public float Rate;

    /// <summary>Bursts fired at fixed times in each cycle.</summary>
    public ParticleBursts Bursts;

    /// <summary>The most particles alive at once; extra spawns are dropped. Default 200, capped by <see cref="Particles.MaxParticlesPerEmitter"/> (100 000 by default).</summary>
    [Range(0)]
    public int MaxParticles;

    /// <summary>Where particles spawn. Default <see cref="ParticleShape.Point"/>.</summary>
    public ParticleShape Shape;

    /// <summary>Radius of <see cref="ParticleShape.Sphere"/>, and of the base of <see cref="ParticleShape.Cone"/>.</summary>
    [ShowIf(nameof(Shape), ParticleShape.Sphere, ParticleShape.Cone), Range(0)]
    public float Radius;

    /// <summary>Full size of <see cref="ParticleShape.Box"/>.</summary>
    [ShowIf(nameof(Shape), ParticleShape.Box)]
    public Vector3 BoxSize;

    /// <summary>Half-angle in degrees of <see cref="ParticleShape.Cone"/>: 0 is a straight line, 180 every direction. Default 25.</summary>
    [ShowIf(nameof(Shape), ParticleShape.Cone), Range(0, 180), Unit(FieldUnit.Degrees)]
    public float ConeAngle;

    /// <summary>The local direction particles move in (normalized when used). Default (0, 1, 0): up in 3D, down in 2D.</summary>
    public Vector3 Direction;

    /// <summary>Whether particles stay put in the world or move with the emitter. Default <see cref="ParticleSpace.World"/>.</summary>
    public ParticleSpace Space;

    /// <summary>Random seed; 0 (the default) derives one from the entity id.</summary>
    public int Seed;

    /// <summary>Delete the entity once it has stopped emitting and its last particle died (one-shot effects).</summary>
    public bool DestroyWhenDone;

    // ------------------------------------------------------------ particles

    /// <summary>Lifetime in seconds. Default 1.</summary>
    public ParticleRange Lifetime;

    /// <summary>Start speed in units per second. Default 1–2.</summary>
    public ParticleRange Speed;

    /// <summary>Start size (diameter) in world units. Default 0.2; use pixel-sized values in 2D.</summary>
    public ParticleRange Size;

    /// <summary>Start rotation in degrees.</summary>
    public ParticleRange Rotation;

    /// <summary>Spin in degrees per second.</summary>
    public ParticleRange AngularVelocity;

    /// <summary>
    /// Constant acceleration in units per second², e.g. (0, -9.8, 0) in 3D or (0, 400, 0) in 2D. In the simulation
    /// space: world axes for <see cref="ParticleSpace.World"/>, the emitter's axes for <see cref="ParticleSpace.Local"/>.
    /// </summary>
    public Vector3 Gravity;

    /// <summary>Air resistance: velocity shrinks by this fraction per second (0 none, 1 strong).</summary>
    public float Drag;

    /// <summary>Start color, multiplied by <see cref="ColorOverLifetime"/>. Default white.</summary>
    public Color Tint;

    /// <summary>Color (with alpha) over each particle's life. No keys: white.</summary>
    public ColorGradient ColorOverLifetime;

    /// <summary>Size multiplier over each particle's life. No keys: 1.</summary>
    public ParticleCurve SizeOverLifetime;

    /// <summary>Alpha multiplier over each particle's life. No keys: 1.</summary>
    public ParticleCurve AlphaOverLifetime;

    // ------------------------------------------------------------ rendering

    /// <summary>Optional texture. Without one, particles draw as <see cref="Look"/>.</summary>
    public Texture Texture;

    /// <summary>Columns of sprite-sheet frames in <see cref="Texture"/>. Default 1.</summary>
    public int SheetColumns;

    /// <summary>Rows of sprite-sheet frames in <see cref="Texture"/>. Default 1.</summary>
    public int SheetRows;

    /// <summary>Frames per second through the sheet; 0 (the default) plays all frames once over each particle's life.</summary>
    public float FrameRate;

    /// <summary>Start each particle on a random frame (and stay there if <see cref="FrameRate"/> is 0).</summary>
    public bool RandomFrame;

    /// <summary>The shape of untextured particles. Default <see cref="ParticleLook.Soft"/>.</summary>
    public ParticleLook Look;

    /// <summary>How particles blend. Default <see cref="ParticleBlend.Alpha"/>.</summary>
    public ParticleBlend Blend;

    /// <summary>Whether 3D billboard particles are lit and/or fogged. Default <see cref="ParticleLighting.Unlit"/>. Mesh particles are always lit by the lit shader.</summary>
    public ParticleLighting Lighting;

    // ------------------------------------------------------------ mesh particles

    /// <summary>
    /// 3D only: draw each particle as this mesh instead of a billboard (rock debris, leaves, shell casings). Each particle
    /// is the mesh scaled by its size (so a unit mesh with <see cref="Size"/> 0.2 is 20 cm across), turned by
    /// <see cref="Rotation"/> and <see cref="AngularVelocity"/> around its own random axis, tinted by
    /// <see cref="ColorOverLifetime"/>, and lit by the scene's lit shader with shadows received. Drawn instanced, one draw
    /// call per emitter. <c>default</c> (the default) draws billboards.
    /// </summary>
    /// <remarks>
    /// <see cref="Texture"/>, <see cref="Look"/>, <see cref="Blend"/>, <see cref="Lighting"/> and the sheet settings don't
    /// apply to mesh particles; their look is <see cref="MeshMaterial"/>. An opaque material draws in the opaque pass
    /// (alpha over lifetime then has no effect); an albedo alpha below 255 draws them in the transparent pass, faded by
    /// <see cref="AlphaOverLifetime"/>.
    /// </remarks>
    public Mesh Mesh;

    /// <summary>The material of mesh particles: albedo (multiplied per particle by its color), texture, emissive, custom shader. Default opaque white.</summary>
    public Material MeshMaterial;

    /// <summary>Whether mesh particles cast shadows. Default false (many small casters are costly).</summary>
    public bool MeshCastShadows;

    // ------------------------------------------------------------ GPU simulation

    /// <summary>
    /// Where the particles are simulated. Default <see cref="ParticleSimulation.Cpu"/>. GPU emitters keep every setting
    /// above (emission, shapes, curves, sheets, blend, lighting, fog), are capped by <see cref="GpuParticleSettings.Capacity"/>
    /// instead of <see cref="Particles.MaxParticlesPerEmitter"/>, and report an estimated <see cref="Particles.Count"/>
    /// (the GPU's own count is never read back).
    /// </summary>
    public ParticleSimulation Simulation;

    /// <summary>
    /// GPU only: the strength of curl-noise turbulence, an acceleration in units per second² added to
    /// <see cref="Gravity"/> (wind gusts, swirling smoke, fireflies). Default 0 (none).
    /// </summary>
    public float Turbulence;

    /// <summary>GPU only: the turbulence's spatial frequency, in noise cells per unit: higher swirls are smaller. Default 0.5.</summary>
    public float TurbulenceFrequency;

    /// <summary>GPU only: how fast the turbulence field drifts upward through the noise, in cells per second. Default 0.3.</summary>
    public float TurbulenceScroll;

    /// <summary>GPU only: what particles do at the scene's depth buffer. Default <see cref="ParticleCollision.None"/>. World-space emitters only.</summary>
    public ParticleCollision Collision;

    /// <summary>GPU only: the share of speed into a surface a <see cref="ParticleCollision.Bounce"/> keeps (0 stops, 1 is elastic). Default 0.5.</summary>
    public float Bounciness;

    /// <summary>
    /// GPU only: how far behind a surface (along the camera's view, in world units) a particle still counts as touching it;
    /// further behind, it is taken to be hidden behind it instead. Default 0.5.
    /// </summary>
    public float CollisionThickness;

    /// <summary>Creates an emitter with the defaults listed on each field: 10 soft white particles per second, looping.</summary>
    public ParticleEmitter()
    {
        PlayOnStart = true;
        Duration = 1f;
        Loop = true;
        Rate = 10f;
        MaxParticles = 200;
        ConeAngle = 25f;
        Direction = Vector3.UnitY;
        BoxSize = Vector3.One;
        Lifetime = new ParticleRange(1f);
        Speed = new ParticleRange(1f, 2f);
        Size = new ParticleRange(0.2f);
        Tint = Color.White;
        SheetColumns = 1;
        SheetRows = 1;
        Look = ParticleLook.Soft;
        MeshMaterial = new Material();
        TurbulenceFrequency = 0.5f;
        TurbulenceScroll = 0.3f;
        Bounciness = 0.5f;
        CollisionThickness = 0.5f;
    }
}

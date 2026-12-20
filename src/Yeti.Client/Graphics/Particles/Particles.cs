using System.Numerics;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>One live particle, in the emitter's simulation space.</summary>
internal struct Particle
{
    public Vector3 Position, Velocity;
    public float Age, Life, Size, Rotation, Spin;
    /// <summary>The sprite-sheet frame it started on.</summary>
    public int Frame;
    /// <summary>Mesh particles: the unit axis it spins around.</summary>
    public Vector3 Axis;
}

/// <summary>
/// The particles and playback state of one emitter entity. Pools are recycled (with their arrays) when their entity or
/// <see cref="ParticleEmitter"/> goes away, so a steady effect allocates nothing per frame.
/// </summary>
internal sealed class ParticlePool
{
    public Particle[] Items = new Particle[32];
    public int Count;
    /// <summary>The entity incarnation that owns the pool. Ids are reused, so lookups compare the full handle.</summary>
    public Entity Owner;
    public long Stamp;

    /// <summary>The most particles this pool may hold, whatever the emitter asks for (<see cref="Particles.MaxParticlesPerEmitter"/>).</summary>
    public int Limit = Particles.DefaultMaxParticlesPerEmitter;

    public bool Playing, Started;
    public float Time, Accumulator;
    public readonly int[] Fired = new int[ParticleBursts.MaxBursts];
    public uint Rng = 1;

    // Copied from the entity each simulated frame, so the render kinds don't touch the ECS.
    public ParticleEmitter Config;
    public Matrix4x4 Matrix = Matrix4x4.Identity;
    public bool Is3D;
    public DrawOrder Order;

    /// <summary>Bounds of the particles (including their size) in simulation space.</summary>
    public Vector3 Min, Max;

    public void Reset(Entity owner)
    {
        Count = 0;
        Owner = owner;
        Playing = Started = false;
        Time = Accumulator = 0;
        Array.Clear(Fired);
        Rng = 1;
        Config = default;
        Matrix = Matrix4x4.Identity;
        Is3D = false;
        Order = default;
        Min = Max = Vector3.Zero;
    }

    public float Next()
    {
        // xorshift32: cheap, allocation-free, seeded per emitter.
        var x = Rng;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        Rng = x;
        return (x >> 8) * (1f / 16777216f);
    }

    public float Range(in ParticleRange r) => r.Lerp(Next());
}

/// <summary>
/// Plays particle effects: controls <see cref="ParticleEmitter"/> entities and owns their particles. A client-only
/// resource added by <see cref="Client.ClientPlugin"/>; the simulation runs in <see cref="Phase.PostUpdate"/> (after
/// transforms propagate, so particles spawn at the emitter's current position) with the frame delta.
/// </summary>
/// <remarks>
/// <para>Every method ignores entities that are dead or have no <see cref="ParticleEmitter"/>, so effect code never
/// has to check. Call from the main thread.</para>
/// <para>Particles are cosmetic: servers don't add this resource and never simulate them. They pause with
/// <see cref="Time.Paused"/> and follow <see cref="Time.Scale"/>.</para>
/// </remarks>
public sealed class Particles
{
    /// <summary>The default for <see cref="MaxParticlesPerEmitter"/>: 100 000.</summary>
    public const int DefaultMaxParticlesPerEmitter = 100_000;

    private int _maxPerEmitter = DefaultMaxParticlesPerEmitter;

    private readonly Dictionary<int, ParticlePool> _byEntity = new();
    private readonly List<ParticlePool> _pools = [];
    private readonly Stack<ParticlePool> _free = new();
    private long _frame;

    internal Particles() { }

    /// <summary>The quality caps (M21), set by the client.</summary>
    internal RenderQuality? Quality { get; set; }

    /// <summary>
    /// A safety cap on <see cref="ParticleEmitter.MaxParticles"/>: no emitter holds more live particles than this, whatever
    /// its own setting. Defaults to 100 000. Applies to emitters as their state is (re)created.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative.</exception>
    public int MaxParticlesPerEmitter
    {
        get => _maxPerEmitter;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxPerEmitter = value;
            foreach (var pool in _pools) pool.Limit = value;
        }
    }

    /// <summary>
    /// How many point and spot lights (each) light one <see cref="ParticleLighting.Lit"/> emitter: the strongest whose
    /// range reaches its particles. Each costs every lit particle a little CPU time per frame. Defaults to 4; 0 leaves
    /// only ambient and directional light. Directional lights are all used (up to <see cref="Lighting.MaxDirectionalLights"/>).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..64.</exception>
    public int MaxLightsPerEmitter
    {
        get => _maxLights;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 64);
            _maxLights = value;
        }
    }

    private int _maxLights = 4;

    /// <summary>The live particles of every emitter together.</summary>
    public int TotalCount
    {
        get
        {
            var n = 0;
            foreach (var pool in _pools) n += pool.Count;
            return n;
        }
    }

    /// <summary>The emitters that currently hold particle state.</summary>
    internal List<ParticlePool> Pools => _pools;

    /// <summary>Starts (or restarts) the emitter's cycle; live particles are kept.</summary>
    public void Play(Entity emitter)
    {
        if (!TryGetOrCreate(emitter, out var pool)) return;
        pool.Playing = pool.Started = true;
        pool.Time = pool.Accumulator = 0;
        Array.Clear(pool.Fired);
    }

    /// <summary>Stops emitting. Live particles finish their lives unless <paramref name="clear"/> removes them now.</summary>
    public void Stop(Entity emitter, bool clear = false)
    {
        if (!TryGetOrCreate(emitter, out var pool)) return;
        pool.Playing = false;
        if (clear) pool.Count = 0;
    }

    /// <summary>Removes every live particle at once; playback carries on.</summary>
    public void Clear(Entity emitter)
    {
        if (TryGetOrCreate(emitter, out var pool)) pool.Count = 0;
    }

    /// <summary>Spawns <paramref name="count"/> particles now, from the emitter's shape, whether it is playing or not.</summary>
    public void Emit(Entity emitter, int count)
    {
        if (count <= 0 || !TryGetOrCreate(emitter, out var pool)) return;
        pool.Started = true;
        for (var i = 0; i < count; i++) Spawn(pool, null);
    }

    /// <summary>
    /// Spawns <paramref name="count"/> particles now with the emitter's shape centered on the world point
    /// <paramref name="position"/> instead of the emitter, e.g. one world-space emitter for every impact.
    /// </summary>
    public void Emit(Entity emitter, int count, Vector3 position)
    {
        if (count <= 0 || !TryGetOrCreate(emitter, out var pool)) return;
        pool.Started = true;
        // Spawn takes the point in simulation space; a local-space emitter inverts its matrix once per call.
        Vector3? at = position;
        if (pool.Config.Space != ParticleSpace.World)
            at = Matrix4x4.Invert(pool.Matrix, out var inverse) ? Vector3.Transform(position, inverse) : null;
        for (var i = 0; i < count; i++) Spawn(pool, at);
    }

    /// <summary>Whether the emitter is emitting (its live particles don't count).</summary>
    public bool IsPlaying(Entity emitter) => TryGet(emitter, out var pool) && pool.Playing;

    /// <summary>The emitter's live particles.</summary>
    public int Count(Entity emitter) => TryGet(emitter, out var pool) ? pool.Count : 0;

    private bool TryGet(Entity emitter, out ParticlePool pool)
    {
        pool = null!;
        return emitter.IsAlive && _byEntity.TryGetValue(emitter.Id, out pool!) && pool.Owner == emitter
            && emitter.Has<ParticleEmitter>();
    }

    /// <summary>The emitter's pool, created on first use with the component's current settings and matrix.</summary>
    private bool TryGetOrCreate(Entity emitter, out ParticlePool pool)
    {
        pool = null!;
        if (!emitter.IsAlive || !emitter.Has<ParticleEmitter>()) return false;
        var isNew = !TryFind(emitter, out pool!);
        if (isNew)
        {
            pool = Create(emitter, emitter.Get<ParticleEmitter>(), autoPlay: true);
            pool.Stamp = _frame;
        }
        Refresh(pool, emitter, emitter.Get<ParticleEmitter>());
        if (isNew) Prewarm(pool);
        return true;
    }

    /// <summary>
    /// The pool of this exact entity. A pool left behind by a deleted entity whose id was reused is recycled here, so
    /// the new entity never inherits its particles or playback state.
    /// </summary>
    private bool TryFind(Entity entity, out ParticlePool pool)
    {
        if (!_byEntity.TryGetValue(entity.Id, out pool!)) return false;
        if (pool.Owner == entity) return true;
        var index = _pools.IndexOf(pool);
        if (index >= 0) Recycle(index);
        else _byEntity.Remove(entity.Id);
        pool = null!;
        return false;
    }

    private void Recycle(int index)
    {
        var pool = _pools[index];
        if (_byEntity.TryGetValue(pool.Owner.Id, out var mapped) && mapped == pool) _byEntity.Remove(pool.Owner.Id);
        _pools[index] = _pools[^1];
        _pools.RemoveAt(_pools.Count - 1);
        pool.Count = 0;
        pool.Owner = default;
        pool.Config = default; // drop nothing big, but keep the arrays for the next emitter
        _free.Push(pool);
    }

    private ParticlePool Create(Entity entity, in ParticleEmitter config, bool autoPlay)
    {
        var pool = _free.Count > 0 ? _free.Pop() : new ParticlePool();
        pool.Reset(entity);
        pool.Limit = _maxPerEmitter;
        var seed = config.Seed != 0 ? (uint)config.Seed : (uint)entity.Id * 2654435761u;
        pool.Rng = seed == 0 ? 1u : seed;
        pool.Config = config;
        _byEntity.Add(entity.Id, pool);
        _pools.Add(pool);
        if (autoPlay && config.PlayOnStart) pool.Playing = pool.Started = true;
        return pool;
    }

    /// <summary>Runs a looping, prewarmed emitter through one full cycle, so it starts mid-effect.</summary>
    private static void Prewarm(ParticlePool pool)
    {
        ref readonly var config = ref pool.Config;
        if (!pool.Playing || !config.Prewarm || !config.Loop) return;
        var duration = MathF.Max(config.Duration, 0.01f);
        const float step = 1f / 30f;
        for (var t = 0f; t < duration; t += step) Step(pool, step);
    }

    private static void Refresh(ParticlePool pool, Entity entity, in ParticleEmitter config)
    {
        pool.Config = config;
        pool.Matrix = CurrentMatrix(entity);
        pool.Is3D = entity.Has<Transform3D>();
        pool.Order = entity.TryGet<DrawOrder>(out var order) ? order : default;
    }

    /// <summary>
    /// The emitter's world matrix. An entity created this frame has no <see cref="RenderMatrix"/> (or
    /// <see cref="WorldMatrix"/>) until transforms propagate, so this composes its local transform with its parent's.
    /// </summary>
    private static Matrix4x4 CurrentMatrix(Entity entity)
    {
        if (entity.TryGet<RenderMatrix>(out var render)) return render.Value;
        if (entity.TryGet<WorldMatrix>(out var world)) return world.Value;
        Matrix4x4 local;
        if (entity.TryGet<Transform3D>(out var t3)) local = t3.ToMatrix();
        else if (entity.TryGet<Transform2D>(out var t2)) local = t2.ToMatrix();
        else return Matrix4x4.Identity;
        var parent = entity.Parent;
        return parent.IsAlive ? local * CurrentMatrix(parent) : local;
    }

    // ---------------------------------------------------------------- simulation

    /// <summary>Simulates every emitter by <paramref name="dt"/>; called once per frame by <see cref="ParticleSystem"/>.</summary>
    internal void Simulate(Query<ParticleEmitter, RenderMatrix> query, float dt, CommandBuffer deletes)
    {
        _frame++;
        foreach (var chunk in query.Chunks)
        {
            var emitters = chunk.Span1;
            var matrices = chunk.Span2;
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                ref readonly var config = ref emitters[i];
                var isNew = !TryFind(entity, out var pool);
                if (isNew) pool = Create(entity, config, autoPlay: true);
                pool.Stamp = _frame;
                pool.Limit = Math.Min(_maxPerEmitter, Quality?.MaxParticlesPerEmitter ?? int.MaxValue); // M21: the quality tier's cap
                pool.Config = config;
                pool.Matrix = matrices[i].Value;
                pool.Is3D = entity.Has<Transform3D>();
                pool.Order = entity.TryGet<DrawOrder>(out var order) ? order : default;

                if (isNew) Prewarm(pool);
                Step(pool, dt);

                if (config.DestroyWhenDone && pool.Started && !pool.Playing && pool.Count == 0)
                    deletes.DeleteEntity(entity.Id);
            }
        }

        // Recycle the pools of entities that were deleted or lost their emitter (or their transform).
        for (var i = _pools.Count - 1; i >= 0; i--)
            if (_pools[i].Stamp != _frame) Recycle(i);
    }

    private static void Step(ParticlePool pool, float dt)
    {
        ref readonly var config = ref pool.Config;
        if (pool.Playing && dt > 0) Emit(pool, dt);

        // Move and age; stable compaction keeps spawn order (no popping when particles overlap).
        var gravity = config.Gravity * dt;
        var keep = MathF.Max(0f, 1f - config.Drag * dt);
        var maxSize = MaxSizeFactor(config.SizeOverLifetime);
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        var items = pool.Items;
        var write = 0;
        for (var i = 0; i < pool.Count; i++)
        {
            var p = items[i];
            p.Age += dt;
            if (p.Age >= p.Life) continue;
            p.Velocity = (p.Velocity + gravity) * keep;
            p.Position += p.Velocity * dt;
            p.Rotation += p.Spin * dt;
            items[write++] = p;
            var half = new Vector3(p.Size * maxSize * 0.5f);
            min = Vector3.Min(min, p.Position - half);
            max = Vector3.Max(max, p.Position + half);
        }
        pool.Count = write;
        pool.Min = write > 0 ? min : Vector3.Zero;
        pool.Max = write > 0 ? max : Vector3.Zero;
    }

    private static void Emit(ParticlePool pool, float dt)
    {
        ref readonly var config = ref pool.Config;
        var duration = MathF.Max(config.Duration, 0.01f);
        var start = pool.Time;
        pool.Time += dt;

        if (config.Rate > 0)
        {
            pool.Accumulator += config.Rate * dt;
            var n = (int)pool.Accumulator;
            pool.Accumulator -= n;
            for (var i = 0; i < n; i++) Spawn(pool, null);
        }

        var bursts = config.Bursts;
        var burstCount = Math.Min(bursts.Count, ParticleBursts.MaxBursts);
        for (var b = 0; b < burstCount; b++)
        {
            var burst = bursts[b];
            if (burst.Count <= 0) continue;
            var once = burst.Cycles is 0 or 1;
            var interval = MathF.Max(burst.Interval, 0.01f);
            while (true)
            {
                var fired = pool.Fired[b];
                if (once ? fired >= 1 : burst.Cycles > 0 && fired >= burst.Cycles) break;
                var at = burst.Time + (once ? 0 : fired * interval);
                if (at > pool.Time || at >= duration && fired > 0) break;
                for (var i = 0; i < burst.Count; i++) Spawn(pool, null);
                pool.Fired[b] = fired + 1;
            }
        }

        if (pool.Time < duration) return;
        if (config.Loop)
        {
            pool.Time = start + dt - duration;
            if (pool.Time > duration) pool.Time %= duration; // a huge step skips cycles
            Array.Clear(pool.Fired);
        }
        else
        {
            pool.Playing = false;
        }
    }

    private static float MaxSizeFactor(in ParticleCurve curve)
    {
        var count = Math.Min(curve.Count, ParticleCurve.MaxKeys);
        if (count <= 0) return 1f;
        var max = MathF.Abs(curve.Key0.Value);
        if (count > 1) max = MathF.Max(max, MathF.Abs(curve.Key1.Value));
        if (count > 2) max = MathF.Max(max, MathF.Abs(curve.Key2.Value));
        if (count > 3) max = MathF.Max(max, MathF.Abs(curve.Key3.Value));
        return max;
    }

    /// <summary>
    /// Spawns one particle from the emitter's shape, at the emitter or around <paramref name="at"/>: a world point for a
    /// world-space emitter, a point in the emitter's local space for a local one.
    /// </summary>
    private static void Spawn(ParticlePool pool, Vector3? at)
    {
        ref readonly var config = ref pool.Config;
        var limit = Math.Clamp(config.MaxParticles, 0, pool.Limit);
        if (pool.Count >= limit) return;
        if (pool.Count == pool.Items.Length) Array.Resize(ref pool.Items, Math.Min(pool.Items.Length * 2, Math.Max(limit, 32)));

        var is3D = pool.Is3D;
        var direction = config.Direction;
        if (!is3D) direction.Z = 0;
        direction = direction.LengthSquared() > 1e-12f ? Vector3.Normalize(direction) : (is3D ? Vector3.UnitY : -Vector3.UnitY);
        var axis = direction;

        Vector3 position;
        switch (config.Shape)
        {
            case ParticleShape.Sphere:
            {
                var outward = RandomDirection(pool, is3D);
                var r = config.Radius * (is3D ? MathF.Cbrt(pool.Next()) : MathF.Sqrt(pool.Next()));
                position = outward * r;
                direction = outward;
                break;
            }
            case ParticleShape.Box:
                position = new Vector3(pool.Next() - 0.5f, pool.Next() - 0.5f, is3D ? pool.Next() - 0.5f : 0) * config.BoxSize;
                break;
            case ParticleShape.Cone:
            {
                var spread = Math.Clamp(config.ConeAngle, 0f, 180f) * (MathF.PI / 180f);
                direction = is3D ? ConeDirection(pool, direction, spread) : ArcDirection(pool, direction, spread);
                position = Vector3.Zero;
                if (config.Radius > 0)
                {
                    // Spawn across the cone's base: a disc perpendicular to the axis in 3D, a segment in 2D.
                    position = is3D
                        ? Vector3.Transform(Perpendicular(axis), Quaternion.CreateFromAxisAngle(axis, pool.Next() * MathF.Tau)) * (config.Radius * MathF.Sqrt(pool.Next()))
                        : new Vector3(-axis.Y, axis.X, 0) * (config.Radius * (pool.Next() * 2f - 1f));
                }
                break;
            }
            default:
                position = Vector3.Zero;
                break;
        }

        var velocity = direction * pool.Range(config.Speed);
        ref readonly var m = ref pool.Matrix;
        if (config.Space == ParticleSpace.World)
        {
            position = at is { } point ? point + Vector3.TransformNormal(position, m) : Vector3.Transform(position, m);
            var v = Vector3.TransformNormal(velocity, m);
            var speed = velocity.Length();
            velocity = v.LengthSquared() > 1e-12f ? Vector3.Normalize(v) * speed : velocity;
        }
        else if (at is { } point)
        {
            position += point; // already in the emitter's local space (see Emit)
        }
        if (!is3D)
        {
            position.Z = 0;
            velocity.Z = 0;
        }

        var frames = Math.Max(1, config.SheetColumns) * Math.Max(1, config.SheetRows);
        // Mesh particles spin around their own random axis (drawn after the shared draws, so billboards keep their sequence).
        var meshAxis = is3D && config.Mesh.IsValid;
        pool.Items[pool.Count++] = new Particle
        {
            Position = position,
            Velocity = velocity,
            Life = MathF.Max(pool.Range(config.Lifetime), 0.001f),
            Size = pool.Range(config.Size),
            Rotation = pool.Range(config.Rotation) * (MathF.PI / 180f),
            Spin = pool.Range(config.AngularVelocity) * (MathF.PI / 180f),
            Frame = config.RandomFrame ? Math.Min((int)(pool.Next() * frames), frames - 1) : 0,
            Axis = meshAxis ? RandomDirection(pool, true) : Vector3.UnitY,
        };
    }

    private static Vector3 RandomDirection(ParticlePool pool, bool is3D)
    {
        var angle = pool.Next() * MathF.Tau;
        if (!is3D) return new Vector3(MathF.Cos(angle), MathF.Sin(angle), 0);
        var z = pool.Next() * 2f - 1f;
        var r = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
        return new Vector3(r * MathF.Cos(angle), r * MathF.Sin(angle), z);
    }

    private static Vector3 ArcDirection(ParticlePool pool, Vector3 axis, float spread)
    {
        var angle = (pool.Next() * 2f - 1f) * spread;
        var (s, c) = MathF.SinCos(angle);
        return new Vector3(axis.X * c - axis.Y * s, axis.X * s + axis.Y * c, 0);
    }

    private static Vector3 ConeDirection(ParticlePool pool, Vector3 axis, float spread)
    {
        // Uniform over the spherical cap: cos(theta) uniform in [cos(spread), 1].
        var cosTheta = 1f - pool.Next() * (1f - MathF.Cos(spread));
        var sinTheta = MathF.Sqrt(MathF.Max(0f, 1f - cosTheta * cosTheta));
        var (s, c) = MathF.SinCos(pool.Next() * MathF.Tau);
        var u = Perpendicular(axis);
        var w = Vector3.Cross(axis, u);
        return axis * cosTheta + (u * c + w * s) * sinTheta;
    }

    private static Vector3 Perpendicular(Vector3 v)
    {
        var other = MathF.Abs(v.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitX;
        return Vector3.Normalize(Vector3.Cross(v, other));
    }
}

/// <summary>Simulates every <see cref="ParticleEmitter"/> in <see cref="Phase.PostUpdate"/> and deletes finished one-shot emitters.</summary>
internal sealed class ParticleSystem(Particles particles) : QuerySystem<ParticleEmitter, RenderMatrix>
{
    private CommandBuffer _deletes = null!;

    protected override void OnAttach() => _deletes = World.CreateCommandBuffer();

    protected override void OnUpdate()
    {
        particles.Simulate(Query, Delta, _deletes);
        if (_deletes.Count > 0) _deletes.Playback();
    }
}

using System.Numerics;
using Raylib_cs;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>How a <see cref="Trail"/>'s texture runs along it.</summary>
public enum TrailTextureMode
{
    /// <summary>Once over the whole trail, head (u = 0) to tail (u = 1), stretching as it grows.</summary>
    Stretch,

    /// <summary>Repeats every <see cref="Trail.TileLength"/> meters from the head, so the pattern keeps its size.</summary>
    Tile,
}

/// <summary>Which way a <see cref="Trail"/>'s ribbon spreads.</summary>
public enum TrailAlignment
{
    /// <summary>Across the trail, facing the camera, <see cref="Trail.Width"/> wide: a streak behind a projectile or a hand.</summary>
    View,

    /// <summary>
    /// Between the sampled point and a second point <see cref="Trail.Edge"/> away in the sampled frame: a blade's swept
    /// surface from its hilt to its tip. <see cref="Trail.WidthOverLength"/> still narrows it towards the tail.
    /// </summary>
    Local,
}

/// <summary>
/// A ribbon that follows a moving point: it samples a position (the entity's own, another entity's, or a bone of an
/// animated model) as it moves, keeps each sample for <see cref="Lifetime"/> seconds, and draws a strip through them in
/// the transparent pass: sword swings, projectile streaks, tyre marks in the air, magic. Client only, like particles.
/// </summary>
/// <remarks>
/// <para><b>What it follows.</b> <see cref="Source"/> (default: this entity) at <see cref="Offset"/> in its frame; with a
/// <see cref="Bone"/>, that bone of the source's <see cref="Animator"/> (see <see cref="Animators.TryGetBoneLocalMatrix(Entity, string, out Matrix4x4)"/>),
/// where it is drawn. A new point is added once the head moves <see cref="MinVertexDistance"/> from the last one; the
/// head itself is always drawn at the current position, so the ribbon never lags.</para>
/// <para><b>Looks.</b> <see cref="Width"/> × <see cref="WidthOverLength"/> and <see cref="Tint"/> × <see cref="ColorOverLength"/>,
/// evaluated from the head (0) to the tail (1) by each point's age, so the tail thins and fades as it dies. Blending,
/// lighting and fog work as for particles (D-055): <see cref="ParticleLighting.Lit"/> shades each vertex on the CPU with the scene's
/// lights, no shadows.</para>
/// <para><b>Memory.</b> Point buffers are pooled per entity by <see cref="Trails"/> and reused when a trail goes away;
/// sampling and drawing allocate nothing once a buffer has grown to <see cref="MaxPoints"/>.</para>
/// <para><c>new Trail()</c> gives the defaults on each field; <c>default(Trail)</c> draws nothing.</para>
/// </remarks>
public struct Trail : IComponent
{
    /// <summary>Whether new points are added. Turn it off to let the trail die out (a sword between swings). Default true.</summary>
    public bool Emitting;

    /// <summary>Seconds each point lives. Default 0.4.</summary>
    public float Lifetime;

    /// <summary>How far the head moves before a new point is added, in meters. Default 0.05.</summary>
    public float MinVertexDistance;

    /// <summary>The most points kept (oldest dropped first), 2..1024. Default 64.</summary>
    public int MaxPoints;

    /// <summary>The ribbon's width in meters, for <see cref="TrailAlignment.View"/>. Default 0.2.</summary>
    public float Width;

    /// <summary>Width multiplier from head (0) to tail (1). No keys: 1. E.g. <c>ParticleCurve.Linear(1, 0)</c> for a point at the tail.</summary>
    public ParticleCurve WidthOverLength;

    /// <summary>The color, multiplied by <see cref="ColorOverLength"/>. Default white.</summary>
    public Color Tint;

    /// <summary>Color and alpha from head (0) to tail (1). No keys: white.</summary>
    public ColorGradient ColorOverLength;

    /// <summary>Optional texture: u runs along the trail (see <see cref="TextureMode"/>), v across it. Default none (plain color).</summary>
    public Texture Texture;

    /// <summary>How the texture runs along the trail. Default <see cref="TrailTextureMode.Stretch"/>.</summary>
    public TrailTextureMode TextureMode;

    /// <summary>Meters per texture repeat for <see cref="TrailTextureMode.Tile"/>. Default 1.</summary>
    public float TileLength;

    /// <summary>How it blends. Default <see cref="ParticleBlend.Additive"/> (order-independent glow).</summary>
    public ParticleBlend Blend;

    /// <summary>Lit and/or fogged like particles (<see cref="ParticleLighting"/>). Default <see cref="ParticleLighting.Unlit"/>.</summary>
    public ParticleLighting Lighting;

    /// <summary>Camera-facing or spread to <see cref="Edge"/>. Default <see cref="TrailAlignment.View"/>.</summary>
    public TrailAlignment Alignment;

    /// <summary>The sampled point in the source's (or bone's) local space. Default zero.</summary>
    public Vector3 Offset;

    /// <summary>For <see cref="TrailAlignment.Local"/>: the second edge of the ribbon, from <see cref="Offset"/>, in the same local space (a blade's length).</summary>
    public Vector3 Edge;

    /// <summary>The entity to follow; default (none) follows this entity.</summary>
    public Entity Source;

    /// <summary>A bone of <see cref="Source"/>'s <see cref="Animator"/> to follow (a hand, a weapon socket). Null or empty: the entity itself.</summary>
    public string? Bone;

    /// <summary>A trail with the defaults listed on each field.</summary>
    public Trail()
    {
        Emitting = true;
        Lifetime = 0.4f;
        MinVertexDistance = 0.05f;
        MaxPoints = 64;
        Width = 0.2f;
        Tint = Color.White;
        TileLength = 1f;
        Blend = ParticleBlend.Additive;
    }

    /// <summary>A blade trail: a ribbon from <paramref name="hilt"/> to <paramref name="hilt"/> + <paramref name="blade"/> in <paramref name="bone"/>'s space of <paramref name="source"/>.</summary>
    public static Trail Blade(Entity source, string bone, Vector3 hilt, Vector3 blade) => new()
    {
        Source = source,
        Bone = bone,
        Offset = hilt,
        Edge = blade,
        Alignment = TrailAlignment.Local,
        Lifetime = 0.25f,
        MinVertexDistance = 0.02f,
        ColorOverLength = ColorGradient.Linear(new Color(255, 255, 255, 200), new Color(255, 255, 255, 0)),
    };
}

/// <summary>One sample of a trail.</summary>
internal struct TrailPoint
{
    public Vector3 Position, Edge;
    public float Time;
}

/// <summary>
/// One trail's points, a ring buffer (oldest at <see cref="Start"/>) plus the live head. Pooled by <see cref="Trails"/>.
/// </summary>
internal sealed class TrailBuffer
{
    public TrailPoint[] Points = new TrailPoint[16];
    public int Start, Count;
    public Vector3 Head, HeadEdge;
    public bool HasHead;
    public float Clock;
    public Entity Owner;
    public long Stamp;
    public Trail Config;
    public int Layer;
    public int Bone = -2; // the bone index, -2 not looked up yet
    public Entity BoneSource;
    public Vector3 Min, Max;

    public void Reset(Entity owner)
    {
        Start = Count = 0;
        HasHead = false;
        Clock = 0;
        Owner = owner;
        Config = default;
        Layer = 0;
        Bone = -2;
        BoneSource = default;
        Min = Max = Vector3.Zero;
    }

    /// <summary>Point <paramref name="i"/> from the oldest (0).</summary>
    public ref TrailPoint this[int i] => ref Points[(Start + i) & (Points.Length - 1)];

    /// <summary>
    /// Advances the trail by <paramref name="dt"/>: drops points older than the lifetime, and while
    /// <paramref name="emitting"/> moves the head to (<paramref name="position"/>, <paramref name="edge"/>) and adds a point
    /// once it is <see cref="Trail.MinVertexDistance"/> from the newest one. Allocates only when the ring grows.
    /// </summary>
    public void Sample(Vector3 position, Vector3 edge, bool emitting, float dt, in Trail config)
    {
        Config = config;
        if (dt > 0f) Clock += dt;
        var life = MathF.Max(config.Lifetime, 1e-3f);
        while (Count > 0 && Clock - this[0].Time > life)
        {
            Start = (Start + 1) & (Points.Length - 1);
            Count--;
        }
        HasHead = emitting && float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z);
        if (!HasHead) return;
        Head = position;
        HeadEdge = edge;
        var minDistance = MathF.Max(config.MinVertexDistance, 0f);
        if (Count > 0 && Vector3.DistanceSquared(this[Count - 1].Position, position) < minDistance * minDistance
            && Vector3.DistanceSquared(this[Count - 1].Edge, edge) < minDistance * minDistance)
            return;
        var max = Math.Clamp(config.MaxPoints, 2, 1024);
        while (Count >= max)
        {
            Start = (Start + 1) & (Points.Length - 1);
            Count--;
        }
        if (Count == Points.Length) Grow(Math.Min(Points.Length * 2, 1024));
        this[Count] = new TrailPoint { Position = position, Edge = edge, Time = Clock };
        Count++;
    }

    private void Grow(int size)
    {
        size = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(size, 2));
        if (size <= Points.Length) return;
        var next = new TrailPoint[size];
        for (var i = 0; i < Count; i++) next[i] = this[i];
        Points = next;
        Start = 0;
    }

    /// <summary>The number of vertices the ribbon has: the points plus the head (if it isn't on the newest point).</summary>
    public int VertexCount => Count + (HasHead && (Count == 0 || this[Count - 1].Time != Clock) ? 1 : 0);

    /// <summary>Vertex <paramref name="i"/> from the tail (oldest, 0) to the head: position, edge and age in seconds.</summary>
    public void Vertex(int i, out Vector3 position, out Vector3 edge, out float age)
    {
        if (i < Count)
        {
            ref readonly var p = ref this[i];
            (position, edge, age) = (p.Position, p.Edge, Clock - p.Time);
            return;
        }
        (position, edge, age) = (Head, HeadEdge, 0f);
    }

    /// <summary>Recomputes the bounds of every vertex, widened by <paramref name="pad"/>.</summary>
    public void UpdateBounds(float pad)
    {
        var n = VertexCount;
        if (n == 0)
        {
            Min = Max = Vector3.Zero;
            return;
        }
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        for (var i = 0; i < n; i++)
        {
            Vertex(i, out var p, out var e, out _);
            min = Vector3.Min(min, Vector3.Min(p, e));
            max = Vector3.Max(max, Vector3.Max(p, e));
        }
        Min = min - new Vector3(pad);
        Max = max + new Vector3(pad);
    }
}

/// <summary>
/// Owns the point buffers of every <see cref="Trail"/> and samples them each frame. A client-only resource added by
/// <see cref="Client.ClientPlugin"/>; trails simulate in <see cref="Phase.PostUpdate"/> after animation is posed
/// (<see cref="SystemOrder.Late"/> + 10), with the scaled frame time, so they pause with the game.
/// </summary>
public sealed class Trails
{
    private readonly Dictionary<int, TrailBuffer> _byEntity = new();
    private readonly List<TrailBuffer> _buffers = [];
    private readonly Stack<TrailBuffer> _free = new();
    private long _frame;

    internal Trails() { }

    /// <summary>The bone lookup for <see cref="Trail.Bone"/> (set by the client plugin when animation is on).</summary>
    internal Animators? Animators { get; set; }

    internal List<TrailBuffer> Buffers => _buffers;

    /// <summary>How many trails hold points now.</summary>
    public int ActiveCount => _buffers.Count;

    /// <summary>The number of points (the head included) <paramref name="trail"/> would draw now.</summary>
    public int PointCount(Entity trail) => TryFind(trail, out var b) ? b.VertexCount : 0;

    /// <summary>Removes every point of <paramref name="trail"/> at once (a teleport, a respawn).</summary>
    public void Clear(Entity trail)
    {
        if (!TryFind(trail, out var b)) return;
        b.Start = b.Count = 0;
        b.HasHead = false;
    }

    private bool TryFind(Entity entity, out TrailBuffer buffer)
    {
        buffer = null!;
        return entity.IsAlive && _byEntity.TryGetValue(entity.Id, out buffer!) && buffer.Owner == entity;
    }

    /// <summary>Samples every trail by <paramref name="dt"/>; called once per frame by <see cref="TrailSystem"/>.</summary>
    internal void Simulate(Query<Trail> query, float dt)
    {
        _frame++;
        foreach (var chunk in query.Chunks)
        {
            var trails = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = entities[i];
                ref readonly var config = ref trails[i];
                if (!_byEntity.TryGetValue(entity.Id, out var buffer) || buffer.Owner != entity)
                {
                    if (buffer != null) Recycle(buffer);
                    buffer = _free.Count > 0 ? _free.Pop() : new TrailBuffer();
                    buffer.Reset(entity);
                    _byEntity[entity.Id] = buffer;
                    _buffers.Add(buffer);
                }
                buffer.Stamp = _frame;
                buffer.Layer = entity.TryGet<DrawOrder>(out var order) ? order.Layer : 0;
                var position = Vector3.Zero;
                var edge = Vector3.Zero;
                var emitting = config.Emitting && TrySample(entity, config, buffer, out position, out edge);
                buffer.Sample(position, edge, emitting, dt, config);
                buffer.UpdateBounds(MathF.Max(config.Width, 0f) * 0.5f);
            }
        }
        for (var i = _buffers.Count - 1; i >= 0; i--)
            if (_buffers[i].Stamp != _frame) Recycle(_buffers[i]);
    }

    private void Recycle(TrailBuffer buffer)
    {
        if (_byEntity.TryGetValue(buffer.Owner.Id, out var mapped) && mapped == buffer) _byEntity.Remove(buffer.Owner.Id);
        var index = _buffers.IndexOf(buffer);
        if (index >= 0)
        {
            _buffers[index] = _buffers[^1];
            _buffers.RemoveAt(_buffers.Count - 1);
        }
        buffer.Reset(default);
        _free.Push(buffer);
    }

    /// <summary>The sampled point and edge in world space, where they are drawn this frame.</summary>
    private bool TrySample(Entity entity, in Trail config, TrailBuffer buffer, out Vector3 position, out Vector3 edge)
    {
        position = edge = default;
        var source = config.Source.IsAlive ? config.Source : entity;
        if (!source.TryGet<RenderMatrix>(out var render)) return false;
        var frame = render.Value;
        if (!string.IsNullOrEmpty(config.Bone))
        {
            if (Animators is not { } animators) return false;
            if (buffer.Bone == -2 || buffer.BoneSource != source)
            {
                buffer.BoneSource = source;
                buffer.Bone = animators.BoneCount(source) > 0 ? animators.FindBone(source, config.Bone) : -2;
                if (buffer.Bone == -2) return false; // not posed yet: look again next frame
            }
            if (buffer.Bone < 0 || !animators.TryGetBoneLocalMatrix(source, buffer.Bone, out var bone)) return false;
            frame = bone * frame;
        }
        position = Vector3.Transform(config.Offset, frame);
        edge = Vector3.Transform(config.Offset + config.Edge, frame);
        return true;
    }
}

/// <summary>Samples every <see cref="Trail"/> in PostUpdate, after animation and IK pose the bones.</summary>
internal sealed class TrailSystem(Trails trails) : QuerySystem<Trail>
{
    protected override void OnUpdate() => trails.Simulate(Query, Delta);
}

/// <summary>
/// Draws <see cref="Trail"/>s as ribbons in the transparent pass (depth-tested, not writing depth, both faces), through
/// <see cref="Batch3D"/> on the device (M19 S7d) like 3D particles.
/// </summary>
internal sealed class TrailKind3D : RenderableKind3D<TrailKind3D.Item>
{
    private const int Quads = 0x0007; // RL_QUADS

    internal struct Item
    {
        public TrailBuffer Buffer;
    }

    private Trails _trails = null!;
    private Textures _textures = null!;
    private ParticleLights _lights = null!;
    private Particles? _particles;
    private LitShader _shader = null!;
    private Batch3D? _batch;

    /// <summary>The frame's gathered lights, for lit trails (set by the client plugin).</summary>
    public Renderer3D? Lights { get; set; }

    public override void Attach(App app, LitShader shader)
    {
        _shader = shader;
        app.Resources.TryGet(out _batch);
        _trails = app.Resources.Get<Trails>();
        _textures = app.Resources.Get<Textures>();
        _lights = new ParticleLights(app.Resources.Get<Lighting>());
        app.Resources.TryGet(out _particles);
    }

    public override void Gather(RenderQueue3D queue)
    {
        ClearPayload();
        foreach (var buffer in _trails.Buffers)
        {
            if (buffer.VertexCount < 2) continue;
            var center = (buffer.Min + buffer.Max) * 0.5f;
            var radius = (buffer.Max - buffer.Min).Length() * 0.5f;
            var payload = AddPayload(new Item { Buffer = buffer });
            queue.Add(Id, payload, buffer.Layer, 0, transparent: true, center, radius);
        }
    }

    public override void DrawDepth(ReadOnlySpan<RenderItem3D> run, Raylib_cs.Material depth) { }

    /// <inheritdoc />
    public override bool UsesDevice => true; // M19 S7d: ribbons through Batch3D

    public override void Draw(ReadOnlySpan<RenderItem3D> run)
    {
        var meshes = _shader.MeshDraw;
        var batch = meshes.Active ? _batch : null;
        var view = batch != null ? meshes.View.View : Rlgl.GetMatrixModelview();
        var eye = Matrix4x4.Invert(Matrix4x4.Transpose(view), out var inverse) ? inverse.Translation : Vector3.Zero;
        if (batch != null)
        {
            // On the device: the camera's pass, depth-tested without writing, both faces.
            batch.Begin(Batch3DTarget.ForCamera(meshes), Yeti.Backend.DepthState.ReadOnly, twoSided: true);
            foreach (ref readonly var item in run) DrawTrail(Payload(item.Payload).Buffer, eye, batch);
            batch.End();
            return;
        }
        MeshDraw.ToRaylib(); // transitional: a camera that isn't on the device
        Rlgl.DrawRenderBatchActive();
        Rlgl.DisableDepthMask();
        Renderer3D.SetTwoSided(true);
        foreach (ref readonly var item in run) DrawTrail(Payload(item.Payload).Buffer, eye, null);
        Rlgl.DrawRenderBatchActive();
        Renderer3D.SetTwoSided(false);
        Rlgl.EnableDepthMask();
    }

    private void DrawTrail(TrailBuffer b, Vector3 eye, Batch3D? batch)
    {
        ref readonly var config = ref b.Config;
        var n = b.VertexCount;
        if (n < 2) return;
        var textureId = config.Texture.IsValid ? _textures.Resolve(config.Texture.Id).Id : Rlgl.GetTextureIdDefault();
        if (textureId == 0) return;
        var handle = batch != null ? GpuInterop.HandleOf(textureId) : default; // raylib's default texture: null, the batch's white
        var additive = config.Blend == ParticleBlend.Additive;
        var center = (b.Min + b.Max) * 0.5f;
        var lights = config.Lighting != ParticleLighting.Unlit
                     && _lights.Prepare(config.Lighting, center, (b.Max - b.Min).Length() * 0.5f, Lights, _particles?.MaxLightsPerEmitter ?? 4)
            ? _lights
            : null;
        var life = MathF.Max(config.Lifetime, 1e-3f);
        var tint = new Vector4(config.Tint.R, config.Tint.G, config.Tint.B, config.Tint.A) * (1f / 255f);
        var total = 0f;
        for (var i = 1; i < n; i++)
        {
            b.Vertex(i - 1, out var p0, out _, out _);
            b.Vertex(i, out var p1, out _, out _);
            total += Vector3.Distance(p0, p1);
        }

        if (batch != null)
        {
            batch.Flush();
            if (additive) batch.SetBlend(Batch2D.Blend.Additive);
        }
        else if (additive) Raylib.BeginBlendMode(BlendMode.Additive);
        // Walk from the head (newest) to the tail, so u runs head → tail.
        TrailMath.Corners(b, n - 1, eye, out var aLeft, out var aRight, out var aAge);
        var along = 0f;
        b.Vertex(n - 1, out var previous, out _, out _);
        var aColor = Shade(TrailMath.Color(config, tint, aAge / life), (aLeft + aRight) * 0.5f, eye, lights, additive);
        var aU = 0f;
        for (var i = n - 2; i >= 0; i--)
        {
            TrailMath.Corners(b, i, eye, out var bLeft, out var bRight, out var bAge);
            b.Vertex(i, out var point, out _, out _);
            along += Vector3.Distance(previous, point);
            previous = point;
            var bU = config.TextureMode == TrailTextureMode.Tile ? along / MathF.Max(config.TileLength, 1e-3f) : (total > 0 ? along / total : 1f);
            var bColor = Shade(TrailMath.Color(config, tint, bAge / life), (bLeft + bRight) * 0.5f, eye, lights, additive);
            if ((aColor.W > 0.002f || bColor.W > 0.002f) && batch != null)
                batch.RibbonSegment(handle, aLeft, aRight, ToColor(aColor), aU, bLeft, bRight, ToColor(bColor), bU);
            else if (aColor.W > 0.002f || bColor.W > 0.002f)
            {
                Rlgl.CheckRenderBatchLimit(4);
                Rlgl.SetTexture(textureId);
                Rlgl.Begin(Quads);
                Color(aColor); Rlgl.TexCoord2f(aU, 0f); Rlgl.Vertex3f(aLeft.X, aLeft.Y, aLeft.Z);
                Color(bColor); Rlgl.TexCoord2f(bU, 0f); Rlgl.Vertex3f(bLeft.X, bLeft.Y, bLeft.Z);
                Color(bColor); Rlgl.TexCoord2f(bU, 1f); Rlgl.Vertex3f(bRight.X, bRight.Y, bRight.Z);
                Color(aColor); Rlgl.TexCoord2f(aU, 1f); Rlgl.Vertex3f(aRight.X, aRight.Y, aRight.Z);
                Rlgl.End();
            }
            (aLeft, aRight, aColor, aU) = (bLeft, bRight, bColor, bU);
        }
        if (batch != null)
        {
            batch.Core.SetTexture(default);
            batch.Flush();
            if (additive) batch.SetBlend(Batch2D.Blend.Alpha);
            return;
        }
        Rlgl.SetTexture(0);
        Rlgl.DrawRenderBatchActive();
        if (additive) Raylib.EndBlendMode();
    }

    private static Yeti.Color ToColor(Vector4 c) => new(ToByte(c.X), ToByte(c.Y), ToByte(c.Z), ToByte(c.W));

    private static Vector4 Shade(Vector4 color, Vector3 at, Vector3 eye, ParticleLights? lights, bool additive) =>
        lights != null ? lights.Shade(color, at, eye, additive) : color;

    private static void Color(Vector4 c) => Rlgl.Color4ub(ToByte(c.X), ToByte(c.Y), ToByte(c.Z), ToByte(c.W));

    private static byte ToByte(float v) => (byte)(Math.Clamp(v, 0f, 1f) * 255f + 0.5f);
}

/// <summary>Trail geometry: the ribbon's two corners at each vertex, and its color by age. No allocation.</summary>
internal static class TrailMath
{
    /// <summary>The color at normalized age <paramref name="t"/> (0 head, 1 tail): tint × the gradient.</summary>
    public static Vector4 Color(in Trail config, Vector4 tint, float t) => tint * config.ColorOverLength.Evaluate(Math.Clamp(t, 0f, 1f));

    /// <summary>The ribbon's corners at vertex <paramref name="i"/> (0 the oldest) seen from <paramref name="eye"/>, and the vertex's age.</summary>
    public static void Corners(TrailBuffer b, int i, Vector3 eye, out Vector3 left, out Vector3 right, out float age)
    {
        ref readonly var config = ref b.Config;
        b.Vertex(i, out var p, out var edge, out age);
        var t = Math.Clamp(age / MathF.Max(config.Lifetime, 1e-3f), 0f, 1f);
        var widthScale = config.WidthOverLength.Evaluate(t);
        if (config.Alignment == TrailAlignment.Local)
        {
            // From the point towards the edge, narrowed around their middle by the width curve.
            var middle = (p + edge) * 0.5f;
            var half = (edge - p) * 0.5f * widthScale;
            left = middle - half;
            right = middle + half;
            return;
        }
        var n = b.VertexCount;
        b.Vertex(Math.Max(i - 1, 0), out var before, out _, out _);
        b.Vertex(Math.Min(i + 1, n - 1), out var after, out _, out _);
        var tangent = after - before;
        var side = Vector3.Cross(tangent, eye - p);
        var length = side.Length();
        side = length > 1e-8f ? side / length : Vector3.UnitY;
        var halfWidth = MathF.Max(config.Width, 0f) * 0.5f * widthScale;
        left = p - side * halfWidth;
        right = p + side * halfWidth;
    }
}

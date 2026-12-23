using System.Numerics;
using Yeti.Assets;
using Yeti.Scatter;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Physics3D;

/// <summary>
/// Gives the instances of a <see cref="ScatterData"/> (trees, rocks) static colliders, but only near what matters: the
/// chunks within <see cref="Radius"/> of an entity tagged <see cref="ScatterFocus"/> (the player, say) get one static
/// body per instance; chunks further away have none. Put it next to the <c>ScatterRenderer</c> (or alone, on a server),
/// with a <c>Transform3D</c>. <see cref="Physics3DPlugin"/> runs it.
/// </summary>
/// <remarks>
/// <para><b>Shapes.</b> <see cref="Prototypes"/> holds one collider per prototype index, in the instance's space; the
/// instance's scale multiplies its sizes and offset (physics ignores scale). A collider with no size (no radius, a zero
/// box and no mesh), or an index past the array, gives no body.</para>
/// <para><b>Generated entities.</b> Each body is a root entity with <c>Transform3D</c>, <see cref="RigidBody3D.Static"/>,
/// <see cref="Collider3D"/> and <see cref="ScatterCollider"/> (which instance it is, for raycast hits). They are made and
/// deleted in <see cref="Phase.FixedUpdate"/> before physics, so they are runtime state: don't save a scene while they
/// exist (the editor's Play/Stop restores the world anyway).</para>
/// <para><b>Streaming.</b> At most <see cref="Physics3DConfig.ScatterSpawnBudget"/> bodies are made per fixed step, over
/// every field, chunks nearest a focus first; a chunk left unfinished continues on the next step. Moving, rotating or
/// scaling the field's entity moves (and rescales) its colliders in the same step.</para>
/// <para>For a game hook instead (colliders of your own, gameplay triggers), use <see cref="ScatterData.Near"/> around
/// your focus each tick.</para>
/// </remarks>
public struct ScatterColliders : IComponent
{
    /// <summary>The instances.</summary>
    public ScatterAsset Data;

    /// <summary>The collider of each prototype index, in instance space (before the instance's scale).</summary>
    public Collider3D[]? Prototypes;

    /// <summary>
    /// Chunks within this many meters (XZ) of a <see cref="ScatterFocus"/> get colliders. 0 gives every instance a
    /// collider, focus or not (small sets, servers). Default 40.
    /// </summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float Radius;

    /// <summary>
    /// Chunks that have colliders keep them until no <see cref="ScatterFocus"/> is within this many meters (XZ): the
    /// hysteresis that stops a focus pacing along a chunk border from deleting and re-creating colliders every step. A
    /// value below <see cref="Radius"/> counts as <see cref="Radius"/> (no hysteresis). Default 50.
    /// </summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float UnloadRadius;

    /// <summary>Creates the component with the default radii (load 40 m, unload 50 m).</summary>
    public ScatterColliders()
    {
        Radius = 40f;
        UnloadRadius = 50f;
    }

    /// <summary>Creates the component for <paramref name="data"/> with one collider per prototype.</summary>
    public ScatterColliders(ScatterAsset data, params Collider3D[] prototypes) : this()
    {
        Data = data;
        Prototypes = prototypes;
    }
}

/// <summary>Marks an entity whose surroundings get scatter colliders (see <see cref="ScatterColliders"/>).</summary>
public struct ScatterFocus : ITag;

/// <summary>On a collider entity made by <see cref="ScatterColliders"/>: the scatter entity and the instance it stands for. Runtime only.</summary>
[Transient]
public struct ScatterCollider : IComponent
{
    /// <summary>The entity with the <see cref="ScatterColliders"/>.</summary>
    public Entity Field;

    /// <summary>The instance (as it was when the collider was made).</summary>
    public ScatterInstance Instance;
}

/// <summary>Streams scatter colliders around the focus entities (see <see cref="ScatterColliders"/>).</summary>
internal sealed class ScatterColliderSystem(AssetServer assets, int spawnBudget) : GameSystem
{
    /// <summary>A chunk whose instances have bodies, made a few per step.</summary>
    private sealed class ActiveChunk
    {
        public int Version;
        public int Next; // the next instance to make a body for; Count when done
        public readonly List<Entity> Bodies = [];
    }

    /// <summary>A scatter field's chunks with bodies, and where it was when they were made.</summary>
    private sealed class FieldState
    {
        public ScatterData? Data;
        public Matrix4x4 World;
        public bool Placed;
        public readonly Dictionary<ScatterChunk, ActiveChunk> Active = [];
        public readonly HashSet<ScatterChunk> Wanted = [];
        public bool Seen;
    }

    private static readonly Comparison<(float Distance, ScatterChunk Chunk)> ByDistance = static (a, b) => a.Distance.CompareTo(b.Distance);

    private readonly Dictionary<Entity, FieldState> _fields = [];
    private readonly List<Vector3> _focus = [];
    private readonly List<ScatterChunk> _drop = [];
    private readonly List<(float Distance, ScatterChunk Chunk)> _pending = [];
    private readonly List<Entity> _gone = [];
    private Query<WorldMatrix, ScatterColliders> _query = null!;
    private Query<WorldMatrix> _foci = null!;
    private int _budget;

    protected override void OnAttach()
    {
        _query = World.Query<WorldMatrix, ScatterColliders>();
        _foci = World.Query<WorldMatrix>().WithTag<ScatterFocus>();
    }

    protected override void OnUpdate()
    {
        _budget = spawnBudget > 0 ? spawnBudget : int.MaxValue;
        _focus.Clear();
        foreach (var chunk in _foci.Chunks)
            foreach (ref var m in chunk.Span1) _focus.Add(m.Value.Translation);
        foreach (var state in _fields.Values) state.Seen = false;
        foreach (var chunk in _query.Chunks)
        {
            var ms = chunk.Span1; var cs = chunk.Span2;
            for (var i = 0; i < chunk.Length; i++) Update(chunk.Entities[i], ms[i].Value, cs[i]);
        }
        _gone.Clear();
        foreach (var (entity, state) in _fields)
            if (!state.Seen) _gone.Add(entity);
        foreach (var entity in _gone)
        {
            Release(_fields[entity], all: true);
            _fields.Remove(entity);
        }
    }

    private void Update(Entity entity, in Matrix4x4 world, in ScatterColliders colliders)
    {
        if (!_fields.TryGetValue(entity, out var state)) _fields[entity] = state = new FieldState();
        state.Seen = true;
        ScatterData? data = null;
        if (colliders.Data.IsValid && assets.TryGet<ScatterData>(colliders.Data.Id, out var loaded)) data = loaded;
        if (data != state.Data)
        {
            Release(state, all: true); // a reload or another file
            state.Data = data;
        }
        var prototypes = colliders.Prototypes;
        if (state.Placed && state.World != world && prototypes != null) Move(state, world, prototypes); // the field moved
        state.World = world;
        state.Placed = true;

        state.Wanted.Clear();
        Matrix4x4.Invert(world, out var inverse);
        if (data != null && prototypes is { Length: > 0 })
        {
            var unload = colliders.Radius > 0 ? MathF.Max(colliders.Radius, colliders.UnloadRadius) : 0f; // radius 0: all
            foreach (var chunk in data.Chunks)
            {
                if (chunk.Count == 0) continue;
                // Hysteresis: a chunk with colliders keeps them out to the unload radius; a new one needs the load radius.
                var radius = state.Active.ContainsKey(chunk) ? unload : colliders.Radius;
                if (!(radius > 0) || Distance(chunk, data.ChunkSize, inverse) <= radius) state.Wanted.Add(chunk);
            }
        }
        Release(state, all: false);
        if (data == null) return;

        // Make bodies for chunks that need them, nearest a focus first, within this step's budget.
        _pending.Clear();
        foreach (var chunk in state.Wanted)
        {
            if (!state.Active.TryGetValue(chunk, out var active)) state.Active[chunk] = active = new ActiveChunk { Version = chunk.Version };
            else if (active.Version != chunk.Version)
            {
                Delete(active.Bodies); // edited: start over
                active.Version = chunk.Version;
                active.Next = 0;
            }
            if (active.Next < chunk.Count) _pending.Add((_focus.Count > 0 ? Distance(chunk, data.ChunkSize, inverse) : 0f, chunk));
        }
        if (_pending.Count > 1) _pending.Sort(ByDistance);
        foreach (var (_, chunk) in _pending)
        {
            if (_budget <= 0) break;
            Spawn(entity, world, chunk, prototypes!, state.Active[chunk]);
        }
    }

    /// <summary>The XZ distance, in the field's space, from the nearest focus to a chunk's square (infinity with no focus).</summary>
    private float Distance(ScatterChunk chunk, float size, in Matrix4x4 inverse)
    {
        float x0 = chunk.X * size, z0 = chunk.Z * size;
        var best = float.PositiveInfinity;
        foreach (var focus in _focus)
        {
            var local = Vector3.Transform(focus, inverse);
            var dx = MathF.Max(0, MathF.Max(x0 - local.X, local.X - (x0 + size)));
            var dz = MathF.Max(0, MathF.Max(z0 - local.Z, local.Z - (z0 + size)));
            best = MathF.Min(best, MathF.Sqrt(dx * dx + dz * dz));
        }
        return best;
    }

    private void Spawn(Entity field, in Matrix4x4 world, ScatterChunk chunk, Collider3D[] prototypes, ActiveChunk active)
    {
        var instances = chunk.Instances;
        for (; active.Next < instances.Length && _budget > 0; active.Next++)
        {
            var instance = instances[active.Next];
            if (!Place(instance, world, prototypes, out var transform, out var collider)) continue;
            var body = World.CreateEntity(transform, RigidBody3D.Static, collider, new ScatterCollider { Field = field, Instance = instance });
            active.Bodies.Add(body);
            _budget--;
        }
    }

    /// <summary>Moves (and rescales) a field's existing bodies to its new world matrix.</summary>
    private static void Move(FieldState state, in Matrix4x4 world, Collider3D[] prototypes)
    {
        foreach (var active in state.Active.Values)
            foreach (var body in active.Bodies)
            {
                if (!body.IsAlive || !body.TryGet<ScatterCollider>(out var source)) continue;
                if (!Place(source.Instance, world, prototypes, out var transform, out var collider)) continue;
                body.Get<Transform3D>() = transform;
                ref var current = ref body.Get<Collider3D>();
                if (current.Radius != collider.Radius || current.Height != collider.Height || current.Size != collider.Size || current.Offset != collider.Offset)
                    current = collider;
            }
    }

    /// <summary>An instance's body pose and scaled collider; false when its prototype has no collider.</summary>
    private static bool Place(in ScatterInstance instance, in Matrix4x4 world, Collider3D[] prototypes, out Transform3D transform, out Collider3D collider)
    {
        transform = default;
        collider = default;
        if ((uint)instance.Prototype >= (uint)prototypes.Length) return false;
        collider = prototypes[instance.Prototype];
        if (!(collider.Radius > 0) && collider.Size == Vector3.Zero && !collider.Mesh.IsValid) return false;
        Matrix4x4.Decompose(instance.ToMatrix() * world, out var scale, out var rotation, out var position);
        var k = MathF.Max(scale.X, MathF.Max(scale.Y, scale.Z)); // the instance's scale times the field's
        collider.Radius *= k;
        collider.Height *= k;
        collider.Size = collider.Mesh.IsValid ? collider.Size * scale : collider.Size * k;
        collider.Offset *= k;
        transform = new Transform3D(position, rotation);
        return true;
    }

    private void Release(FieldState state, bool all)
    {
        _drop.Clear();
        foreach (var chunk in state.Active.Keys)
            if (all || !state.Wanted.Contains(chunk)) _drop.Add(chunk);
        foreach (var chunk in _drop)
        {
            Delete(state.Active[chunk].Bodies);
            state.Active.Remove(chunk);
        }
    }

    private static void Delete(List<Entity> bodies)
    {
        foreach (var body in bodies)
            if (body.IsAlive) body.Delete();
        bodies.Clear();
    }
}

using System.Numerics;
using Friflo.Engine.ECS;
using Microsoft.Extensions.Logging;
// Engine-internal: this system runs directly on the ECS storage for its hierarchy walk and change events.
using FEntity = Friflo.Engine.ECS.Entity;
using FCommandBuffer = Friflo.Engine.ECS.CommandBuffer;
using FChunkEntities = Friflo.Engine.ECS.ChunkEntities;

namespace Yeti.Transforms;

/// <summary>
/// Computes <see cref="WorldMatrix"/> and <see cref="RenderMatrix"/> for every entity with a transform,
/// walking the parent/child tree depth-first. Allocation-free in steady state.
/// </summary>
internal sealed class TransformPropagationSystem : GameSystem
{
    private struct Frame
    {
        public int Id;
        public Matrix4x4 ParentWorld;
        public Matrix4x4 ParentRender;
    }

    private readonly EntityStore _world; // the storage of the app's World
    private readonly Time _time;
    private readonly ILogger _log;

    private readonly ArchetypeQuery<Transform2D> _roots2D;   // 2D-only entities
    private readonly ArchetypeQuery<Transform3D> _roots3D;
    private readonly ArchetypeQuery<Transform2D> _missing2D; // lacking WorldMatrix or RenderMatrix
    private readonly ArchetypeQuery<Transform3D> _missing3D;
    private readonly ArchetypeQuery<Transform2D, Transform3D> _both;
    private readonly ArchetypeQuery<WorldMatrix> _staleWorld;    // matrices left behind by a removed transform
    private readonly ArchetypeQuery<RenderMatrix> _staleRender;

    private readonly FCommandBuffer _commands;
    // Ids already warned about. Bounded by live entities: ids are dropped when their entity is deleted,
    // so a recycled id warns again.
    private readonly HashSet<int> _warnedBoth = new();
    // Children whose parent changed since the last PostUpdate (may contain duplicates and deleted ids).
    private readonly List<int> _reparented = new();
    private Frame[] _stack = new Frame[64];
    private float _alpha;

    public TransformPropagationSystem(World appWorld, Time time, ILogger log)
    {
        var world = appWorld.Store;
        _world = world;
        _time = time;
        _log = log;

        var t3 = ComponentTypes.Get<Transform3D>();
        var transforms = ComponentTypes.Get<Transform2D, Transform3D>();
        var matrices = ComponentTypes.Get<WorldMatrix, RenderMatrix>();
        _roots2D = world.Query<Transform2D>().WithoutAnyComponents(t3);
        _roots3D = world.Query<Transform3D>();
        _missing2D = world.Query<Transform2D>().WithoutAllComponents(matrices);
        _missing3D = world.Query<Transform3D>().WithoutAllComponents(matrices);
        _both = world.Query<Transform2D, Transform3D>();
        _staleWorld = world.Query<WorldMatrix>().WithoutAnyComponents(transforms);
        _staleRender = world.Query<RenderMatrix>().WithoutAnyComponents(transforms);

        _commands = world.GetCommandBuffer();
        _commands.ReuseBuffer = true;

        // The system lives as long as the app and its world, so these are never unsubscribed.
        world.OnChildEntitiesChanged += OnChildEntitiesChanged;
        world.OnEntityDelete += OnEntityDelete;
    }

    /// <summary>Number of entity ids currently remembered as warned (for tests).</summary>
    internal int WarnedCount => _warnedBoth.Count;

    private void OnChildEntitiesChanged(ChildEntitiesChanged change) => _reparented.Add(change.ChildId);

    private void OnEntityDelete(EntityDelete delete)
    {
        if (_warnedBoth.Count != 0)
            _warnedBoth.Remove(delete.Entity.Id);
    }

    protected override void OnUpdate()
    {
        _alpha = Math.Clamp((float)_time.FixedAlpha, 0f, 1f);
        SyncMatrixComponents();
        WarnAboutDoubleTransforms();
        SnapReparented();

        foreach (var (_, entities) in _roots3D.Chunks)
            ProcessCandidates(entities);
        foreach (var (_, entities) in _roots2D.Chunks)
            ProcessCandidates(entities);
    }

    /// <summary>
    /// Adds WorldMatrix/RenderMatrix to entities with a transform that lack them, and removes them from
    /// entities that no longer have a transform (so renderers don't keep drawing a stale pose).
    /// </summary>
    private void SyncMatrixComponents()
    {
        if (_missing2D.Count == 0 && _missing3D.Count == 0 && _staleWorld.Count == 0 && _staleRender.Count == 0)
            return;
        var identityWorld = new WorldMatrix { Value = Matrix4x4.Identity };
        var identityRender = new RenderMatrix { Value = Matrix4x4.Identity };
        foreach (var (_, entities) in _missing2D.Chunks)
            foreach (var id in entities.Ids)
            {
                _commands.AddComponent(id, identityWorld);
                _commands.AddComponent(id, identityRender);
            }
        foreach (var (_, entities) in _missing3D.Chunks)
            foreach (var id in entities.Ids)
            {
                _commands.AddComponent(id, identityWorld);
                _commands.AddComponent(id, identityRender);
            }
        foreach (var (_, entities) in _staleWorld.Chunks)
            foreach (var id in entities.Ids)
                _commands.RemoveComponent<WorldMatrix>(id);
        foreach (var (_, entities) in _staleRender.Chunks)
            foreach (var id in entities.Ids)
                _commands.RemoveComponent<RenderMatrix>(id);
        _commands.Playback();
    }

    private void WarnAboutDoubleTransforms()
    {
        if (_both.Count == 0)
            return;
        foreach (var (_, _, entities) in _both.Chunks)
            foreach (var id in entities.Ids)
                if (_warnedBoth.Add(id))
                    _log.LogWarning("Entity {Id} has both Transform2D and Transform3D; Transform3D is used.", id);
    }

    /// <summary>
    /// An interpolated entity whose parent changed has a Previous* that is local to the old parent;
    /// blending it with the new local would smear across the scene for one step. Snap it instead.
    /// </summary>
    private void SnapReparented()
    {
        if (_reparented.Count == 0)
            return;
        foreach (var id in _reparented)
        {
            if (!_world.TryGetEntityById(id, out var entity) || entity.IsNull)
                continue;
            if (entity.HasComponent<PreviousTransform3D>() && entity.TryGetComponent<Transform3D>(out var t3))
                entity.GetComponent<PreviousTransform3D>().Value = t3;
            if (entity.HasComponent<PreviousTransform2D>() && entity.TryGetComponent<Transform2D>(out var t2))
                entity.GetComponent<PreviousTransform2D>().Value = t2;
        }
        _reparented.Clear();
    }

    /// <summary>Starts a traversal at every entity that has no transform-carrying ancestor.</summary>
    private void ProcessCandidates(FChunkEntities entities)
    {
        // TODO(perf, N4): children are looked up by id and walk their ancestors every frame (O(N * depth))
        // only to be skipped; flat roots read/write components per entity instead of through chunk spans.
        // Fine at 10k entities (see TransformPropagationBenchmarks); revisit with a cached root list or
        // a separate flat-only query if scenes grow.
        foreach (var id in entities.Ids)
        {
            var entity = _world.GetEntityById(id);
            var parent = entity.Parent;
            if (parent.IsNull)
            {
                if (entity.ChildCount == 0)
                    UpdateFlat(entity);
                else
                    Traverse(id);
            }
            else if (!HasTransformAncestor(parent))
            {
                Traverse(id);
            }
            // else: an ancestor with a transform starts the traversal that reaches this entity.
        }
    }

    private static bool HasTransformAncestor(FEntity ancestor)
    {
        while (!ancestor.IsNull)
        {
            if (ancestor.HasComponent<Transform3D>() || ancestor.HasComponent<Transform2D>())
                return true;
            ancestor = ancestor.Parent;
        }
        return false;
    }

    private void UpdateFlat(FEntity entity)
    {
        if (!TryGetLocal(entity, out var local, out var localRender))
            return;
        entity.GetComponent<WorldMatrix>().Value = local;
        entity.GetComponent<RenderMatrix>().Value = localRender;
    }

    private void Traverse(int rootId)
    {
        var count = 0;
        _stack[count++] = new Frame { Id = rootId, ParentWorld = Matrix4x4.Identity, ParentRender = Matrix4x4.Identity };
        while (count > 0)
        {
            var frame = _stack[--count];
            var entity = _world.GetEntityById(frame.Id);

            Matrix4x4 world, render;
            if (TryGetLocal(entity, out var local, out var localRender))
            {
                world = local * frame.ParentWorld;
                render = localRender * frame.ParentRender;
                entity.GetComponent<WorldMatrix>().Value = world;
                entity.GetComponent<RenderMatrix>().Value = render;
            }
            else
            {
                // No transform: counts as identity and passes the parent's matrices through.
                world = frame.ParentWorld;
                render = frame.ParentRender;
            }

            var children = entity.ChildIds;
            if (children.Length == 0)
                continue;
            if (count + children.Length > _stack.Length)
                Array.Resize(ref _stack, Math.Max(_stack.Length * 2, count + children.Length));
            // Push in reverse so children are visited in order.
            for (var i = children.Length - 1; i >= 0; i--)
                _stack[count++] = new Frame { Id = children[i], ParentWorld = world, ParentRender = render };
        }
    }

    /// <summary>Gets the current local matrix and the (possibly interpolated) local render matrix.</summary>
    private bool TryGetLocal(FEntity entity, out Matrix4x4 local, out Matrix4x4 localRender)
    {
        if (entity.TryGetComponent<Transform3D>(out var t3))
        {
            local = t3.ToMatrix();
            localRender = entity.TryGetComponent<PreviousTransform3D>(out var prev3)
                ? Interpolate(prev3.Value, t3, _alpha).ToMatrix()
                : local;
            return true;
        }
        if (entity.TryGetComponent<Transform2D>(out var t2))
        {
            local = t2.ToMatrix();
            localRender = entity.TryGetComponent<PreviousTransform2D>(out var prev2)
                ? Interpolate(prev2.Value, t2, _alpha).ToMatrix()
                : local;
            return true;
        }
        local = localRender = Matrix4x4.Identity;
        return false;
    }

    internal static Transform2D Interpolate(in Transform2D from, in Transform2D to, float alpha) => new()
    {
        Position = Vector2.Lerp(from.Position, to.Position, alpha),
        Rotation = from.Rotation + ShortestAngle(from.Rotation, to.Rotation) * alpha,
        Scale = Vector2.Lerp(from.Scale, to.Scale, alpha),
    };

    internal static Transform3D Interpolate(in Transform3D from, in Transform3D to, float alpha) => new()
    {
        Position = Vector3.Lerp(from.Position, to.Position, alpha),
        Rotation = Quaternion.Slerp(from.Rotation, to.Rotation, alpha),
        Scale = Vector3.Lerp(from.Scale, to.Scale, alpha),
    };

    /// <summary>The signed difference <c>to - from</c>, wrapped to [-π, π).</summary>
    internal static float ShortestAngle(float from, float to)
    {
        var diff = (to - from) % MathF.Tau;          // (-τ, τ)
        if (diff >= MathF.PI) diff -= MathF.Tau;
        else if (diff < -MathF.PI) diff += MathF.Tau;
        return diff;
    }
}

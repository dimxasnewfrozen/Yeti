using System.Numerics;
using Friflo.Engine.ECS;
using Microsoft.Extensions.Logging;
// Engine-internal: this system runs directly on the ECS storage for its hierarchy walk and change events.
using FCommandBuffer = Friflo.Engine.ECS.CommandBuffer;

namespace Yeti.Transforms;

/// <summary>
/// Computes <see cref="WorldMatrix"/> and <see cref="RenderMatrix"/> for every entity with a transform,
/// walking the parent/child tree depth-first. Allocation-free in steady state.
/// </summary>
/// <remarks>
/// Entities without a parent or children are updated through chunk spans. Every other entity is reached by one
/// depth-first traversal from its top-level ancestor (any entity with children and no parent), so there is no
/// per-entity ancestor walk.
/// </remarks>
internal sealed class TransformPropagationSystem : GameSystem
{
    /// <summary>An entity on the traversal stack, with its parent's matrices.</summary>
    private struct Frame
    {
        public int Id;
        public Matrix4x4 ParentWorld;
        public Matrix4x4 ParentRender;
        public bool Blended; // ParentRender differs from ParentWorld (an interpolated ancestor)
    }

    private readonly EntityStore _world; // the storage of the app's World
    private readonly Time _time;
    private readonly ILogger _log;

    // Entities without children (no TreeNode); 3D wins over 2D, as in TryGetLocal.
    private readonly ArchetypeQuery<Transform3D, WorldMatrix, RenderMatrix> _flat3D;
    private readonly ArchetypeQuery<Transform3D, PreviousTransform3D, WorldMatrix, RenderMatrix> _flat3DInterpolated;
    private readonly ArchetypeQuery<Transform2D, WorldMatrix, RenderMatrix> _flat2D;
    private readonly ArchetypeQuery<Transform2D, PreviousTransform2D, WorldMatrix, RenderMatrix> _flat2DInterpolated;
    private readonly ArchetypeQuery<TreeNode> _treeNodes; // entities with (or that had) children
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

        var transforms = ComponentTypes.Get<Transform2D, Transform3D>();
        var matrices = ComponentTypes.Get<WorldMatrix, RenderMatrix>();
        var tree = ComponentTypes.Get<TreeNode>();
        _flat3D = world.Query<Transform3D, WorldMatrix, RenderMatrix>()
            .WithoutAnyComponents(ComponentTypes.Get<TreeNode, PreviousTransform3D>());
        _flat3DInterpolated = world.Query<Transform3D, PreviousTransform3D, WorldMatrix, RenderMatrix>().WithoutAnyComponents(tree);
        _flat2D = world.Query<Transform2D, WorldMatrix, RenderMatrix>()
            .WithoutAnyComponents(ComponentTypes.Get<Transform3D, TreeNode, PreviousTransform2D>());
        _flat2DInterpolated = world.Query<Transform2D, PreviousTransform2D, WorldMatrix, RenderMatrix>()
            .WithoutAnyComponents(ComponentTypes.Get<Transform3D, TreeNode>());
        _treeNodes = world.Query<TreeNode>();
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
        // Deleting a parent detaches its children without raising OnChildEntitiesChanged (Friflo 3.6, checked
        // for direct and CommandBuffer deletes), so they are snapped here like any other reparent.
        foreach (var child in delete.Entity.ChildIds)
            _reparented.Add(child);
    }

    protected override void OnUpdate()
    {
        _alpha = Math.Clamp((float)_time.FixedAlpha, 0f, 1f);
        SyncMatrixComponents();
        WarnAboutDoubleTransforms();
        SnapReparented();

        UpdateFlat();
        UpdateTrees();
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

    /// <summary>
    /// Entities with no parent and no children: the local matrix is the world matrix. Iterated through chunk
    /// spans; an entity that has a parent is skipped here, because the traversal from its root reaches it.
    /// </summary>
    private void UpdateFlat()
    {
        foreach (var chunk in _flat3D.Chunks)
        {
            var transforms = chunk.Chunk1.Span;
            var worlds = chunk.Chunk2.Span;
            var renders = chunk.Chunk3.Span;
            var ids = chunk.Entities.Ids;
            for (var i = 0; i < transforms.Length; i++)
            {
                if (HasParent(ids[i])) continue;
                var m = transforms[i].ToMatrix();
                worlds[i].Value = m;
                renders[i].Value = m;
            }
        }
        foreach (var chunk in _flat3DInterpolated.Chunks)
        {
            var transforms = chunk.Chunk1.Span;
            var previous = chunk.Chunk2.Span;
            var worlds = chunk.Chunk3.Span;
            var renders = chunk.Chunk4.Span;
            var ids = chunk.Entities.Ids;
            for (var i = 0; i < transforms.Length; i++)
            {
                if (HasParent(ids[i])) continue;
                worlds[i].Value = transforms[i].ToMatrix();
                renders[i].Value = Interpolate(previous[i].Value, transforms[i], _alpha).ToMatrix();
            }
        }
        foreach (var chunk in _flat2D.Chunks)
        {
            var transforms = chunk.Chunk1.Span;
            var worlds = chunk.Chunk2.Span;
            var renders = chunk.Chunk3.Span;
            var ids = chunk.Entities.Ids;
            for (var i = 0; i < transforms.Length; i++)
            {
                if (HasParent(ids[i])) continue;
                var m = transforms[i].ToMatrix();
                worlds[i].Value = m;
                renders[i].Value = m;
            }
        }
        foreach (var chunk in _flat2DInterpolated.Chunks)
        {
            var transforms = chunk.Chunk1.Span;
            var previous = chunk.Chunk2.Span;
            var worlds = chunk.Chunk3.Span;
            var renders = chunk.Chunk4.Span;
            var ids = chunk.Entities.Ids;
            for (var i = 0; i < transforms.Length; i++)
            {
                if (HasParent(ids[i])) continue;
                worlds[i].Value = transforms[i].ToMatrix();
                renders[i].Value = Interpolate(previous[i].Value, transforms[i], _alpha).ToMatrix();
            }
        }
    }

    private bool HasParent(int id) => !_world.GetEntityById(id).Parent.IsNull;

    /// <summary>
    /// Starts one depth-first traversal at every top-level entity that has children (with or without a
    /// transform). Entities without a transform pass their parent's matrices through, so a transform under a
    /// plain grouping entity still starts from identity. No entity walks its ancestors.
    /// </summary>
    private void UpdateTrees()
    {
        foreach (var (_, entities) in _treeNodes.Chunks)
            foreach (var id in entities.Ids)
                if (!HasParent(id))
                    Traverse(id);
    }

    private void Traverse(int rootId)
    {
        var count = 0;
        _stack[count++] = new Frame { Id = rootId, ParentWorld = Matrix4x4.Identity, ParentRender = Matrix4x4.Identity };
        while (count > 0)
        {
            var frame = _stack[--count];
            var data = _world.GetEntityById(frame.Id).Data; // resolves the archetype once for all the component lookups below

            Matrix4x4 world, render;
            var blended = frame.Blended;
            var kind = TryGetLocal(data, out var local, out var localRender);
            if (kind != LocalKind.None)
            {
                world = local * frame.ParentWorld;
                blended |= kind == LocalKind.Interpolated;
                // Without interpolation on the path, render == world: skip the second multiply.
                render = blended ? localRender * frame.ParentRender : world;
                data.Get<WorldMatrix>().Value = world;
                data.Get<RenderMatrix>().Value = render;
            }
            else
            {
                // No transform: counts as identity and passes the parent's matrices through.
                world = frame.ParentWorld;
                render = frame.ParentRender;
            }

            if (!data.TryGet<TreeNode>(out var node))
                continue;
            var children = node.GetChildIds(_world);
            if (children.Length == 0)
                continue;
            if (count + children.Length > _stack.Length)
                Array.Resize(ref _stack, Math.Max(_stack.Length * 2, count + children.Length));
            // Push in reverse so children are visited in order.
            for (var i = children.Length - 1; i >= 0; i--)
                _stack[count++] = new Frame { Id = children[i], ParentWorld = world, ParentRender = render, Blended = blended };
        }
    }

    /// <summary>Gets the current local matrix and the (possibly interpolated) local render matrix.</summary>
    private enum LocalKind : byte { None, Plain, Interpolated }

    private LocalKind TryGetLocal(in EntityData entity, out Matrix4x4 local, out Matrix4x4 localRender)
    {
        if (entity.TryGet<Transform3D>(out var t3))
        {
            local = t3.ToMatrix();
            if (entity.TryGet<PreviousTransform3D>(out var prev3))
            {
                localRender = Interpolate(prev3.Value, t3, _alpha).ToMatrix();
                return LocalKind.Interpolated;
            }
            localRender = local;
            return LocalKind.Plain;
        }
        if (entity.TryGet<Transform2D>(out var t2))
        {
            local = t2.ToMatrix();
            if (entity.TryGet<PreviousTransform2D>(out var prev2))
            {
                localRender = Interpolate(prev2.Value, t2, _alpha).ToMatrix();
                return LocalKind.Interpolated;
            }
            localRender = local;
            return LocalKind.Plain;
        }
        local = localRender = Matrix4x4.Identity;
        return LocalKind.None;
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

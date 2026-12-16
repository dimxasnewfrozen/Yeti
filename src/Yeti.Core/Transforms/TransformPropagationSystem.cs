using System.Numerics;
using Friflo.Engine.ECS;
using Friflo.Engine.ECS.Systems;
using Microsoft.Extensions.Logging;

namespace Yeti.Transforms;

/// <summary>
/// Computes <see cref="WorldMatrix"/> and <see cref="RenderMatrix"/> for every entity with a transform,
/// walking Friflo's parent/child tree depth-first. Allocation-free in steady state.
/// </summary>
internal sealed class TransformPropagationSystem : BaseSystem
{
    private struct Frame
    {
        public int Id;
        public Matrix4x4 ParentWorld;
        public Matrix4x4 ParentRender;
    }

    private readonly EntityStore _world;
    private readonly Time _time;
    private readonly ILogger _log;

    private readonly ArchetypeQuery<Transform2D> _roots2D;   // 2D-only entities
    private readonly ArchetypeQuery<Transform3D> _roots3D;
    private readonly ArchetypeQuery<Transform2D> _missing2D; // lacking WorldMatrix or RenderMatrix
    private readonly ArchetypeQuery<Transform3D> _missing3D;
    private readonly ArchetypeQuery<Transform2D, Transform3D> _both;

    private readonly CommandBuffer _commands;
    private readonly HashSet<int> _warnedBoth = new();
    private Frame[] _stack = new Frame[64];
    private float _alpha;

    public TransformPropagationSystem(EntityStore world, Time time, ILogger log)
    {
        _world = world;
        _time = time;
        _log = log;

        var t3 = ComponentTypes.Get<Transform3D>();
        var matrices = ComponentTypes.Get<WorldMatrix, RenderMatrix>();
        _roots2D = world.Query<Transform2D>().WithoutAnyComponents(t3);
        _roots3D = world.Query<Transform3D>();
        _missing2D = world.Query<Transform2D>().WithoutAllComponents(matrices);
        _missing3D = world.Query<Transform3D>().WithoutAllComponents(matrices);
        _both = world.Query<Transform2D, Transform3D>();

        _commands = world.GetCommandBuffer();
        _commands.ReuseBuffer = true;
    }

    protected override void OnUpdateGroup()
    {
        _alpha = Math.Clamp((float)_time.FixedAlpha, 0f, 1f);
        AddMissingMatrices();
        WarnAboutDoubleTransforms();

        foreach (var (_, entities) in _roots3D.Chunks)
            ProcessCandidates(entities);
        foreach (var (_, entities) in _roots2D.Chunks)
            ProcessCandidates(entities);
    }

    private void AddMissingMatrices()
    {
        if (_missing2D.Count == 0 && _missing3D.Count == 0)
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

    /// <summary>Starts a traversal at every entity that has no transform-carrying ancestor.</summary>
    private void ProcessCandidates(ChunkEntities entities)
    {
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

    private static bool HasTransformAncestor(Entity ancestor)
    {
        while (!ancestor.IsNull)
        {
            if (ancestor.HasComponent<Transform3D>() || ancestor.HasComponent<Transform2D>())
                return true;
            ancestor = ancestor.Parent;
        }
        return false;
    }

    private void UpdateFlat(Entity entity)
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
    private bool TryGetLocal(Entity entity, out Matrix4x4 local, out Matrix4x4 localRender)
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

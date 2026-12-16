using Friflo.Engine.ECS;
using Friflo.Engine.ECS.Systems;

namespace Yeti.Transforms;

/// <summary>Copies current transforms into their Previous* snapshot at the start of each fixed step.</summary>
internal sealed class TransformSnapshotSystem : BaseSystem
{
    private readonly ArchetypeQuery<Transform2D, PreviousTransform2D> _query2D;
    private readonly ArchetypeQuery<Transform3D, PreviousTransform3D> _query3D;

    public TransformSnapshotSystem(EntityStore world)
    {
        _query2D = world.Query<Transform2D, PreviousTransform2D>();
        _query3D = world.Query<Transform3D, PreviousTransform3D>();
    }

    protected override void OnUpdateGroup()
    {
        foreach (var (current, previous, _) in _query2D.Chunks)
        {
            var cur = current.Span;
            var prev = previous.Span;
            for (var i = 0; i < cur.Length; i++)
                prev[i].Value = cur[i];
        }
        foreach (var (current, previous, _) in _query3D.Chunks)
        {
            var cur = current.Span;
            var prev = previous.Span;
            for (var i = 0; i < cur.Length; i++)
                prev[i].Value = cur[i];
        }
    }
}

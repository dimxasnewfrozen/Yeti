namespace Yeti.Transforms;

/// <summary>Copies current transforms into their Previous* snapshot at the start of each fixed step.</summary>
internal sealed class TransformSnapshotSystem : GameSystem
{
    private readonly Query<Transform2D, PreviousTransform2D> _query2D;
    private readonly Query<Transform3D, PreviousTransform3D> _query3D;

    public TransformSnapshotSystem(World world)
    {
        _query2D = world.Query<Transform2D, PreviousTransform2D>();
        _query3D = world.Query<Transform3D, PreviousTransform3D>();
    }

    protected override void OnUpdate()
    {
        foreach (var chunk in _query2D.Chunks)
        {
            var cur = chunk.Span1;
            var prev = chunk.Span2;
            for (var i = 0; i < cur.Length; i++)
                prev[i].Value = cur[i];
        }
        foreach (var chunk in _query3D.Chunks)
        {
            var cur = chunk.Span1;
            var prev = chunk.Span2;
            for (var i = 0; i < cur.Length; i++)
                prev[i].Value = cur[i];
        }
    }
}

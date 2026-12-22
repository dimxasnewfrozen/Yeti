using System.Numerics;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>Gathers and draws <see cref="CircleShape"/>s.</summary>
internal sealed class CircleKind : RenderableKind<CircleKind.Item>
{
    /// <summary>A circle to draw.</summary>
    internal struct Item
    {
        public Vector2 Center;
        public float Radius;
        public Color Color;
    }

    private Batch2D _batch = null!;
    private Query<RenderMatrix, CircleShape> _plain = null!;
    private Query<RenderMatrix, CircleShape, DrawOrder> _ordered = null!;

    public override void Attach(App app)
    {
        var world = app.World;
        _batch = app.Resources.Get<Batch2D>();
        _plain = world.Query<RenderMatrix, CircleShape>().Without<DrawOrder>();
        _ordered = world.Query<RenderMatrix, CircleShape, DrawOrder>();
    }

    public override void Gather(RenderQueue queue)
    {
        ClearPayload();
        var none = default(DrawOrder);
        foreach (var chunk in _plain.Chunks)
        {
            var ms = chunk.Span1; var cs = chunk.Span2;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, cs[i], none);
        }
        foreach (var chunk in _ordered.Chunks)
        {
            var ms = chunk.Span1; var cs = chunk.Span2; var os = chunk.Span3;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, cs[i], os[i]);
        }
    }

    private void Add(RenderQueue queue, in Matrix4x4 m, in CircleShape shape, in DrawOrder order)
    {
        if (shape.Color.A == 0 || !(shape.Radius > 0)) return;
        var center = new Vector2(m.M41, m.M42);
        var radius = shape.Radius * new Vector2(m.M11, m.M12).Length();
        var payload = AddPayload(new Item { Center = center, Radius = radius, Color = shape.Color });
        var extent = new Vector2(radius);
        queue.Add(Id, payload, order, 0, center - extent, center + extent);
    }

    public override void Draw(ReadOnlySpan<RenderItem> run, in RenderContext context)
    {
        foreach (ref readonly var item in run)
        {
            ref readonly var c = ref Payload(item.Payload);
            Shapes2D.CircleV(_batch, c.Center, c.Radius, c.Color);
        }
    }
}

/// <summary>Gathers and draws <see cref="RectShape"/>s (rotated and scaled by the transform).</summary>
internal sealed class RectKind : RenderableKind<RectKind.Item>
{
    /// <summary>A rectangle to draw.</summary>
    internal struct Item
    {
        public Rect Rect;
        public Vector2 Origin;
        public float RotationDegrees;
        public Color Color;
    }

    private Batch2D _batch = null!;
    private Query<RenderMatrix, RectShape> _plain = null!;
    private Query<RenderMatrix, RectShape, DrawOrder> _ordered = null!;

    public override void Attach(App app)
    {
        var world = app.World;
        _batch = app.Resources.Get<Batch2D>();
        _plain = world.Query<RenderMatrix, RectShape>().Without<DrawOrder>();
        _ordered = world.Query<RenderMatrix, RectShape, DrawOrder>();
    }

    public override void Gather(RenderQueue queue)
    {
        ClearPayload();
        var none = default(DrawOrder);
        foreach (var chunk in _plain.Chunks)
        {
            var ms = chunk.Span1; var rs = chunk.Span2;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, rs[i], none);
        }
        foreach (var chunk in _ordered.Chunks)
        {
            var ms = chunk.Span1; var rs = chunk.Span2; var os = chunk.Span3;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, rs[i], os[i]);
        }
    }

    private void Add(RenderQueue queue, in Matrix4x4 m, in RectShape shape, in DrawOrder order)
    {
        if (shape.Color.A == 0) return;
        var axisX = new Vector2(m.M11, m.M12);
        var axisY = new Vector2(m.M21, m.M22);
        var size = shape.Size * new Vector2(axisX.Length(), axisY.Length());
        if (!(size.X > 0) || !(size.Y > 0)) return;
        var position = new Vector2(m.M41, m.M42);
        var origin = shape.Pivot * size;

        // World bounds of the rotated rectangle: transform the local corners (relative to the pivot).
        var lo = -shape.Pivot * shape.Size;
        var hi = lo + shape.Size;
        var c0 = position + axisX * lo.X + axisY * lo.Y;
        var c1 = position + axisX * hi.X + axisY * lo.Y;
        var c2 = position + axisX * lo.X + axisY * hi.Y;
        var c3 = position + axisX * hi.X + axisY * hi.Y;

        var payload = AddPayload(new Item
        {
            Rect = new Rect(position.X, position.Y, size.X, size.Y),
            Origin = origin,
            RotationDegrees = MathF.Atan2(m.M12, m.M11) * (180f / MathF.PI),
            Color = shape.Color,
        });
        queue.Add(Id, payload, order, 0,
            Vector2.Min(Vector2.Min(c0, c1), Vector2.Min(c2, c3)),
            Vector2.Max(Vector2.Max(c0, c1), Vector2.Max(c2, c3)));
    }

    public override void Draw(ReadOnlySpan<RenderItem> run, in RenderContext context)
    {
        foreach (ref readonly var item in run)
        {
            ref readonly var r = ref Payload(item.Payload);
            Shapes2D.RectanglePro(_batch, r.Rect, r.Origin, r.RotationDegrees, r.Color);
        }
    }
}

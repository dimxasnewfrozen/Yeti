using System.Numerics;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Yeti.Editor;

/// <summary>
/// Finds the entity under the cursor. 2D: rect and circle shapes, sprites and text, tested as oriented boxes through
/// <see cref="RenderMatrix"/>, topmost by <see cref="DrawOrder"/> (then by kind, as the renderer draws them). 3D: the
/// ray against each mesh's or model's bounding sphere, nearest first. If nothing is hit, the entity whose origin is
/// closest to the cursor (within a few pixels) is picked, so entities without visuals can be clicked too.
/// </summary>
internal sealed class Picking(App app)
{
    private const float OriginPickPixels = 10f;

    private readonly World _world = app.World;
    private readonly Textures _textures = app.Resources.Get<Textures>();
    private readonly Draw _draw = app.Resources.Get<Draw>();
    private readonly Meshes _meshes = app.Resources.Get<Meshes>();
    private readonly Models _models = app.Resources.Get<Models>();
    private readonly Query<RenderMatrix, RectShape> _rects = app.World.Query<RenderMatrix, RectShape>();
    private readonly Query<RenderMatrix, CircleShape> _circles = app.World.Query<RenderMatrix, CircleShape>();
    private readonly Query<RenderMatrix, Sprite> _sprites = app.World.Query<RenderMatrix, Sprite>();
    private readonly Query<RenderMatrix, Text2D> _texts = app.World.Query<RenderMatrix, Text2D>();
    private readonly Query<RenderMatrix, MeshRenderer> _meshRenderers = app.World.Query<RenderMatrix, MeshRenderer>();
    private readonly Query<RenderMatrix, ModelRenderer> _modelRenderers = app.World.Query<RenderMatrix, ModelRenderer>();
    private readonly Query<WorldMatrix> _all = app.World.Query<WorldMatrix>();

    // ---------------------------------------------------------------- 2D

    public Entity Pick2D(in CameraView view, Vector2 screen)
    {
        var point = view.ScreenToWorld(screen);
        var best = default(Entity);
        var bestKey = (Layer: int.MinValue, Order: float.MinValue, Kind: -1);
        // Kinds in the renderer's registration order: rects, circles, sprites, text (text draws on top at equal order).
        Consider(_rects, 1);
        Consider(_circles, 2);
        Consider(_sprites, 3);
        Consider(_texts, 4);
        return best.IsAlive ? best : NearestOrigin(in view, screen, false);

        void Consider<T>(Query<RenderMatrix, T> query, int kind) where T : struct, IComponent
        {
            foreach (var chunk in query.Chunks)
                for (var i = 0; i < chunk.Length; i++)
                {
                    var entity = chunk.Entities[i];
                    if (!Shape2D(entity, out var shape) || !shape.Contains(point)) continue;
                    var order = entity.TryGet<DrawOrder>(out var o) ? o : default;
                    var key = (Math.Clamp(order.Layer, 0, 31), order.Order, kind);
                    if (key.CompareTo(bestKey) < 0) continue;
                    bestKey = key;
                    best = entity;
                }
        }
    }

    /// <summary>A 2D visual's outline: an oriented box (local <see cref="Lo"/>..<see cref="Hi"/> through <see cref="Matrix"/>) or a circle.</summary>
    public struct Shape
    {
        public Matrix4x4 Matrix;
        public Vector2 Lo, Hi;
        /// <summary>World radius; > 0 for circles.</summary>
        public float Radius;

        public readonly Vector2 Center => new(Matrix.M41, Matrix.M42);

        public readonly Vector2 Corner(int i) => ToWorld(new Vector2((i & 1) == 0 ? Lo.X : Hi.X, i < 2 ? Lo.Y : Hi.Y));

        public readonly Vector2 ToWorld(Vector2 local) =>
            Center + new Vector2(Matrix.M11, Matrix.M12) * local.X + new Vector2(Matrix.M21, Matrix.M22) * local.Y;

        public readonly bool Contains(Vector2 world)
        {
            if (Radius > 0) return Vector2.DistanceSquared(world, Center) <= Radius * Radius;
            var ax = new Vector2(Matrix.M11, Matrix.M12);
            var ay = new Vector2(Matrix.M21, Matrix.M22);
            var det = ax.X * ay.Y - ax.Y * ay.X;
            if (MathF.Abs(det) < 1e-12f) return false;
            var d = world - Center;
            var u = (d.X * ay.Y - d.Y * ay.X) / det;
            var v = (ax.X * d.Y - ax.Y * d.X) / det;
            return u >= Lo.X && u <= Hi.X && v >= Lo.Y && v <= Hi.Y;
        }
    }

    /// <summary>The outline of an entity's 2D visual (rect, circle, sprite or text, in that preference), if it has one.</summary>
    public bool Shape2D(Entity entity, out Shape shape)
    {
        shape = default;
        if (!entity.TryGet<RenderMatrix>(out var rm)) return false;
        var m = rm.Value;
        shape.Matrix = m;
        if (entity.TryGet<RectShape>(out var rect))
            return Box(ref shape, rect.Size, rect.Pivot);
        if (entity.TryGet<CircleShape>(out var circle))
        {
            shape.Radius = circle.Radius * new Vector2(m.M11, m.M12).Length();
            return shape.Radius > 0;
        }
        if (entity.TryGet<Sprite>(out var sprite))
        {
            var texture = _textures.Resolve(sprite.Texture.Id);
            var src = sprite.Source.IsEmpty ? new Vector2(texture.Width, texture.Height) : sprite.Source.Size;
            return Box(ref shape, sprite.Size.X > 0 && sprite.Size.Y > 0 ? sprite.Size : src, sprite.Pivot);
        }
        if (entity.TryGet<Text2D>(out var text) && !string.IsNullOrEmpty(text.Text) && text.Size > 0)
            return Box(ref shape, _draw.MeasureText(text.Font, text.Text, text.Size), text.Pivot);
        return false;

        static bool Box(ref Shape shape, Vector2 size, Vector2 pivot)
        {
            shape.Lo = -pivot * size;
            shape.Hi = shape.Lo + size;
            return size.X > 0 && size.Y > 0;
        }
    }

    // ---------------------------------------------------------------- 3D

    public Entity Pick3D(in CameraView view, Vector2 screen)
    {
        var (origin, direction) = view.ScreenRay(screen);
        var best = default(Entity);
        var bestT = float.PositiveInfinity;
        foreach (var chunk in _meshRenderers.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                if (_meshes.TryGet(chunk.Span2[i].Mesh.Id, out _, out var b))
                    Test(chunk.Entities[i], chunk.Span1[i].Value, b.Center, b.Radius);
        foreach (var chunk in _modelRenderers.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                if (_models.TryGet(chunk.Span2[i].Model.Id, out var model))
                    Test(chunk.Entities[i], chunk.Span1[i].Value, model.Bounds.Center, model.Bounds.Radius);
        return best.IsAlive ? best : NearestOrigin(in view, screen, true);

        void Test(Entity entity, in Matrix4x4 m, Vector3 localCenter, float localRadius)
        {
            var center = Vector3.Transform(localCenter, m);
            var radius = localRadius * RenderQueue3D.MaxScale(m);
            if (!RaySphere(origin, direction, center, radius, out var t) || t >= bestT) return;
            bestT = t;
            best = entity;
        }
    }

    /// <summary>
    /// The distance along the ray to the sphere. When the ray starts inside the sphere (the camera is inside a big
    /// ground mesh's bounds), the exit distance counts, so smaller objects in front of it still win.
    /// </summary>
    private static bool RaySphere(Vector3 origin, Vector3 direction, Vector3 center, float radius, out float t)
    {
        var oc = origin - center;
        var b = Vector3.Dot(oc, direction);
        var c = oc.LengthSquared() - radius * radius;
        var disc = b * b - c;
        t = 0;
        if (disc < 0) return false;
        var sqrt = MathF.Sqrt(disc);
        var near = -b - sqrt;
        var far = -b + sqrt;
        if (far < 0) return false;
        t = near >= 0 ? near : far;
        return true;
    }

    /// <summary>The bounding-sphere radius of an entity's mesh or model in world units (1 if it has none).</summary>
    public static float Radius3D(App app, Entity entity)
    {
        if (!entity.TryGet<RenderMatrix>(out var m)) return 1f;
        if (entity.TryGet<MeshRenderer>(out var mesh) && app.Resources.Get<Meshes>().TryGet(mesh.Mesh.Id, out _, out var b))
            return b.Radius * RenderQueue3D.MaxScale(m.Value);
        if (entity.TryGet<ModelRenderer>(out var model) && app.Resources.Get<Models>().TryGet(model.Model.Id, out var asset))
            return asset.Bounds.Radius * RenderQueue3D.MaxScale(m.Value);
        return 1f;
    }

    // ---------------------------------------------------------------- box select

    /// <summary>
    /// Every entity of this view's kind (cameras excepted) whose origin, or in 2D its visual's centre, is inside the
    /// screen rectangle <paramref name="lo"/>..<paramref name="hi"/>. Fills <paramref name="into"/> (cleared first).
    /// </summary>
    public void InBox(in CameraView view, Vector2 lo, Vector2 hi, bool is3D, List<Entity> into)
    {
        into.Clear();
        foreach (var chunk in _all.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                if (is3D ? !entity.Has<Transform3D>() : !entity.Has<Transform2D>()) continue;
                if (entity.Has<Camera2D>() || entity.Has<Camera3D>()) continue;
                var p = chunk.Span1[i].Value.Translation;
                Vector2 s;
                if (is3D) { if (!view.TryWorldToScreen(p, out s)) continue; }
                else s = view.WorldToScreen(Shape2D(entity, out var shape) ? shape.ToWorld((shape.Lo + shape.Hi) * 0.5f) : new Vector2(p.X, p.Y));
                if (s.X >= lo.X && s.X <= hi.X && s.Y >= lo.Y && s.Y <= hi.Y) into.Add(entity);
            }
    }

    // ---------------------------------------------------------------- fallback

    private Entity NearestOrigin(in CameraView view, Vector2 screen, bool is3D)
    {
        var best = default(Entity);
        var bestDistance = OriginPickPixels * OriginPickPixels;
        foreach (var chunk in _all.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                if (is3D ? !entity.Has<Transform3D>() : !entity.Has<Transform2D>()) continue;
                if (entity.Has<Camera2D>() || entity.Has<Camera3D>()) continue;
                var p = chunk.Span1[i].Value.Translation;
                Vector2 s;
                if (is3D) { if (!view.TryWorldToScreen(p, out s)) continue; }
                else s = view.WorldToScreen(new Vector2(p.X, p.Y));
                var d = Vector2.DistanceSquared(s, screen);
                if (d >= bestDistance) continue;
                bestDistance = d;
                best = entity;
            }
        return best;
    }
}

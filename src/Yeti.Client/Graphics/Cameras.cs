using System.Numerics;
using Yeti.Transforms;
using RlCamera2D = Raylib_cs.Camera2D;

namespace Yeti.Graphics;

/// <summary>
/// Converts between screen and world coordinates. A resource added by <see cref="Client.ClientPlugin"/>.
/// </summary>
/// <remarks>
/// The overloads without a camera use the main camera: the <see cref="Camera2D"/> entity with the lowest
/// <see cref="Camera2D.Order"/>, or the default screen-space camera (an identity mapping) when there is none.
/// Conversions use the cameras' <see cref="RenderMatrix"/>, i.e. what was last drawn.
/// </remarks>
public sealed class Cameras
{
    private readonly Window _window;
    private readonly Query<Camera2D, RenderMatrix> _query;

    internal Cameras(World world, Window window)
    {
        _window = window;
        _query = world.Query<Camera2D, RenderMatrix>();
    }

    /// <summary>The number of camera entities (entities with a <see cref="Camera2D"/> and a transform).</summary>
    public int Count => _query.Count;

    /// <summary>Maps a screen point (pixels, top-left origin) to the main camera's world.</summary>
    public Vector2 ScreenToWorld(Vector2 screen) => MainView().ScreenToWorld(screen);

    /// <summary>Maps a world point to screen pixels through the main camera.</summary>
    public Vector2 WorldToScreen(Vector2 world) => MainView().WorldToScreen(world);

    /// <summary>Maps a screen point to the world of <paramref name="camera"/>.</summary>
    /// <exception cref="ArgumentException">The entity has no <see cref="Camera2D"/> and <see cref="RenderMatrix"/>.</exception>
    public Vector2 ScreenToWorld(Entity camera, Vector2 screen) => ViewOf(camera).ScreenToWorld(screen);

    /// <summary>Maps a world point to screen pixels through <paramref name="camera"/>.</summary>
    /// <exception cref="ArgumentException">The entity has no <see cref="Camera2D"/> and <see cref="RenderMatrix"/>.</exception>
    public Vector2 WorldToScreen(Entity camera, Vector2 world) => ViewOf(camera).WorldToScreen(world);

    private CameraView ViewOf(Entity camera)
    {
        if (!camera.IsAlive || !camera.Has<Camera2D>() || !camera.Has<RenderMatrix>())
            throw new ArgumentException("The entity is not a camera (it needs a Camera2D and a Transform2D).", nameof(camera));
        return CameraView.From(camera, camera.Get<Camera2D>(), camera.Get<RenderMatrix>().Value, _window.Width, _window.Height);
    }

    private CameraView MainView()
    {
        var found = false;
        var best = default(CameraView);
        foreach (var chunk in _query.Chunks)
        {
            var cams = chunk.Span1;
            var mats = chunk.Span2;
            var entities = chunk.Entities;
            for (var i = 0; i < cams.Length; i++)
            {
                var id = entities.Ids[i];
                if (found && (cams[i].Order > best.Order || (cams[i].Order == best.Order && id > best.Entity.Id))) continue;
                best = CameraView.From(entities[i], cams[i], mats[i].Value, _window.Width, _window.Height);
                found = true;
            }
        }
        return found ? best : CameraView.Screen(_window.Width, _window.Height);
    }

    /// <summary>
    /// Fills <paramref name="views"/> with every camera, sorted by order (then entity id), growing it if needed.
    /// Returns the count; with no camera entity, one default screen-space view.
    /// </summary>
    internal int Collect(ref CameraView[] views)
    {
        int width = _window.Width, height = _window.Height;
        var count = 0;
        foreach (var chunk in _query.Chunks)
        {
            var cams = chunk.Span1;
            var mats = chunk.Span2;
            var entities = chunk.Entities;
            for (var i = 0; i < cams.Length; i++)
            {
                if (count == views.Length) Array.Resize(ref views, views.Length * 2);
                var view = CameraView.From(entities[i], cams[i], mats[i].Value, width, height);
                // Insertion sort: there are only a handful of cameras.
                var j = count++;
                while (j > 0 && Before(view, views[j - 1]))
                {
                    views[j] = views[j - 1];
                    j--;
                }
                views[j] = view;
            }
        }
        if (count == 0) views[count++] = CameraView.Screen(width, height);
        return count;
    }

    private static bool Before(in CameraView a, in CameraView b) =>
        a.Order < b.Order || (a.Order == b.Order && a.Entity.Id < b.Entity.Id);
}

/// <summary>A camera resolved for one frame: the mapping world → screen and what it draws.</summary>
internal struct CameraView
{
    public Entity Entity;
    public int Order;
    public uint LayerMask;
    public bool IsScreen;
    public Color? ClearColor;

    /// <summary>Viewport in pixels.</summary>
    public int ViewportX, ViewportY, ViewportWidth, ViewportHeight;

    /// <summary>Whether the viewport covers the whole window (no scissor needed).</summary>
    public bool FullWindow;

    /// <summary>World point shown at <see cref="Offset"/>.</summary>
    public Vector2 Target;

    /// <summary>Absolute screen point that <see cref="Target"/> maps to.</summary>
    public Vector2 Offset;

    /// <summary>View rotation in radians (the negated camera rotation).</summary>
    public float Rotation;

    public float Zoom;

    /// <summary>The default camera: screen space, identity mapping, all layers, full window.</summary>
    public static CameraView Screen(int width, int height) => new()
    {
        LayerMask = uint.MaxValue,
        IsScreen = true,
        ViewportWidth = width,
        ViewportHeight = height,
        FullWindow = true,
        Zoom = 1f,
    };

    public static CameraView From(Entity entity, in Camera2D camera, in Matrix4x4 m, int width, int height)
    {
        var vp = camera.Viewport;
        if (vp.Width <= 0 || vp.Height <= 0) vp = Rect.Unit;
        var x = (int)MathF.Round(vp.X * width);
        var y = (int)MathF.Round(vp.Y * height);
        var w = Math.Max(0, (int)MathF.Round((vp.X + vp.Width) * width) - x);
        var h = Math.Max(0, (int)MathF.Round((vp.Y + vp.Height) * height) - y);
        var offset = camera.Offset ?? new Vector2(w * 0.5f, h * 0.5f);
        return new CameraView
        {
            Entity = entity,
            Order = camera.Order,
            LayerMask = camera.LayerMask,
            ClearColor = camera.ClearColor,
            ViewportX = x,
            ViewportY = y,
            ViewportWidth = w,
            ViewportHeight = h,
            FullWindow = x == 0 && y == 0 && w == width && h == height,
            Target = new Vector2(m.M41, m.M42),
            Offset = new Vector2(x, y) + offset,
            Rotation = -MathF.Atan2(m.M12, m.M11),
            Zoom = camera.Zoom > 0 ? camera.Zoom : 1f,
        };
    }

    public readonly Vector2 WorldToScreen(Vector2 world)
    {
        if (IsScreen) return world;
        var (sin, cos) = MathF.SinCos(Rotation);
        var d = world - Target;
        return new Vector2(d.X * cos - d.Y * sin, d.X * sin + d.Y * cos) * Zoom + Offset;
    }

    public readonly Vector2 ScreenToWorld(Vector2 screen)
    {
        if (IsScreen) return screen;
        var (sin, cos) = MathF.SinCos(Rotation);
        var d = (screen - Offset) / Zoom;
        return new Vector2(d.X * cos + d.Y * sin, -d.X * sin + d.Y * cos) + Target;
    }

    /// <summary>The world-space bounding box of the viewport, for culling.</summary>
    public readonly void WorldBounds(out Vector2 min, out Vector2 max)
    {
        var a = ScreenToWorld(new Vector2(ViewportX, ViewportY));
        var b = ScreenToWorld(new Vector2(ViewportX + ViewportWidth, ViewportY));
        var c = ScreenToWorld(new Vector2(ViewportX, ViewportY + ViewportHeight));
        var d = ScreenToWorld(new Vector2(ViewportX + ViewportWidth, ViewportY + ViewportHeight));
        min = Vector2.Min(Vector2.Min(a, b), Vector2.Min(c, d));
        max = Vector2.Max(Vector2.Max(a, b), Vector2.Max(c, d));
    }

    /// <summary>The backend camera. Raylib applies: translate(-target), rotate, scale(zoom), translate(offset).</summary>
    public readonly RlCamera2D ToRaylib() => new()
    {
        Offset = Offset,
        Target = Target,
        Rotation = Rotation * (180f / MathF.PI),
        Zoom = Zoom,
    };
}

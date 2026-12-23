using System.Numerics;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>
/// Converts between screen and world coordinates. A resource added by <see cref="Client.ClientPlugin"/>.
/// </summary>
/// <remarks>
/// <para>The 2D overloads without a camera use the main 2D camera: the <see cref="Camera2D"/> entity with the lowest
/// <see cref="Camera2D.Order"/>, or the default screen-space camera (an identity mapping) when there is none.
/// The 3D overloads (<see cref="ScreenRay(Vector2)"/>, <see cref="WorldToScreen(Vector3)"/>) use the main 3D camera: the
/// <see cref="Camera3D"/> entity with the lowest <see cref="Camera3D.Order"/>, or, when there is none (or it has no
/// <see cref="RenderMatrix"/> yet, before its first frame), a default <c>new Camera3D()</c> at the origin looking down -Z.</para>
/// <para>While the active scene's <see cref="Scenes.SceneSettings.DefaultCamera"/> is alive and has a
/// <see cref="Camera2D"/> (or <see cref="Camera3D"/>) and a <see cref="RenderMatrix"/>, it is the main 2D (or 3D) camera
/// instead, whatever its order. Render order is not affected.</para>
/// <para>Conversions use the cameras' <see cref="RenderMatrix"/>, i.e. what was last drawn.</para>
/// </remarks>
public sealed class Cameras
{
    private readonly Window _window;
    private readonly Query<Camera2D, RenderMatrix> _query;
    private readonly Query<Camera3D, RenderMatrix> _query3D;
    private readonly Scenes.ActiveSceneSettings? _settings;
    private readonly RenderTargets? _targets;

    internal Cameras(World world, Window window, Scenes.ActiveSceneSettings? settings = null, RenderTargets? targets = null)
    {
        _window = window;
        _settings = settings;
        _targets = targets;
        _query = world.Query<Camera2D, RenderMatrix>();
        _query3D = world.Query<Camera3D, RenderMatrix>();
    }

    /// <summary>The number of camera entities, 2D and 3D (entities with a <see cref="Camera2D"/> or <see cref="Camera3D"/> and a transform).</summary>
    public int Count => _query.Count + _query3D.Count;

    /// <summary>Whether there is a 3D camera entity, so the 3D conversions can be used.</summary>
    public bool Has3D => _query3D.Count > 0;

    /// <summary>
    /// The world-space ray through a screen point (pixels, top-left origin) of the main 3D camera, for picking. The
    /// origin lies on the near plane; the direction is normalized.
    /// </summary>
    public (Vector3 Origin, Vector3 Direction) ScreenRay(Vector2 screen) => MainView3D().ScreenRay(screen);

    /// <summary>The world-space ray through a screen point of <paramref name="camera"/>.</summary>
    /// <exception cref="ArgumentException">The entity has no <see cref="Camera3D"/> and <see cref="RenderMatrix"/>.</exception>
    public (Vector3 Origin, Vector3 Direction) ScreenRay(Entity camera, Vector2 screen) => ViewOf3D(camera).ScreenRay(screen);

    /// <summary>
    /// Maps a world point to screen pixels through the main 3D camera. A point behind the camera has no screen
    /// position and gives <c>(NaN, NaN)</c>; use <see cref="TryWorldToScreen(Vector3, out Vector2)"/> to check.
    /// </summary>
    public Vector2 WorldToScreen(Vector3 world) =>
        MainView3D().TryWorldToScreen(world, out var screen) ? screen : new Vector2(float.NaN);

    /// <summary>Maps a world point to screen pixels through the main 3D camera; false if it is behind the camera.</summary>
    public bool TryWorldToScreen(Vector3 world, out Vector2 screen) => MainView3D().TryWorldToScreen(world, out screen);

    /// <summary>Maps a world point to screen pixels through <paramref name="camera"/>; <c>(NaN, NaN)</c> if behind it.</summary>
    /// <exception cref="ArgumentException">The entity has no <see cref="Camera3D"/> and <see cref="RenderMatrix"/>.</exception>
    public Vector2 WorldToScreen(Entity camera, Vector3 world) =>
        ViewOf3D(camera).TryWorldToScreen(world, out var screen) ? screen : new Vector2(float.NaN);

    private CameraView ViewOf3D(Entity camera)
    {
        if (!camera.IsAlive || !camera.Has<Camera3D>() || !camera.Has<RenderMatrix>())
            throw new ArgumentException("The entity is not a 3D camera (it needs a Camera3D and a Transform3D).", nameof(camera));
        var cam = camera.Get<Camera3D>();
        SizeOf(cam.Target, out var w, out var h);
        return CameraView.From3D(camera, cam, camera.Get<RenderMatrix>().Value, w, h);
    }

    /// <summary>The surface size a camera draws into: its target's (zero once released), else the window's.</summary>
    private bool SizeOf(RenderTarget target, out int width, out int height)
    {
        if (!target.IsValid)
        {
            width = _window.Width;
            height = _window.Height;
            return true;
        }
        if (_targets != null && _targets.TrySize(target.Id, out width, out height)) return true;
        width = height = 0;
        return false;
    }

    /// <summary>The scene's default camera, if it is alive; the null entity otherwise.</summary>
    private Entity SceneCamera() =>
        _settings is { HasValue: true } s && s.Value.DefaultCamera.IsAlive ? s.Value.DefaultCamera : default;

    private CameraView MainView3D()
    {
        var scene = SceneCamera();
        if (scene.IsAlive && scene.TryGet<Camera3D>(out var sceneCam) && scene.TryGet<RenderMatrix>(out var sceneMat))
        {
            SizeOf(sceneCam.Target, out var sw, out var sh);
            return CameraView.From3D(scene, sceneCam, sceneMat.Value, sw, sh);
        }
        var found = false;
        var best = default(CameraView);
        foreach (var chunk in _query3D.Chunks)
        {
            var cams = chunk.Span1;
            var mats = chunk.Span2;
            var entities = chunk.Entities;
            for (var i = 0; i < cams.Length; i++)
            {
                if (found && !Better(cams[i].Target.IsValid, cams[i].Order, entities.Ids[i], best)) continue;
                SizeOf(cams[i].Target, out var w, out var h);
                best = CameraView.From3D(entities[i], cams[i], mats[i].Value, w, h);
                found = true;
            }
        }
        return found ? best : CameraView.From3D(default, new Camera3D(), Matrix4x4.Identity, _window.Width, _window.Height);
    }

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
        var cam = camera.Get<Camera2D>();
        SizeOf(cam.Target, out var w, out var h);
        return CameraView.From(camera, cam, camera.Get<RenderMatrix>().Value, w, h);
    }

    private CameraView MainView()
    {
        var scene = SceneCamera();
        if (scene.IsAlive && scene.TryGet<Camera2D>(out var sceneCam) && scene.TryGet<RenderMatrix>(out var sceneMat))
        {
            SizeOf(sceneCam.Target, out var sw, out var sh);
            return CameraView.From(scene, sceneCam, sceneMat.Value, sw, sh);
        }
        var found = false;
        var best = default(CameraView);
        foreach (var chunk in _query.Chunks)
        {
            var cams = chunk.Span1;
            var mats = chunk.Span2;
            var entities = chunk.Entities;
            for (var i = 0; i < cams.Length; i++)
            {
                if (found && !Better(cams[i].Target.IsValid, cams[i].Order, entities.Ids[i], best)) continue;
                SizeOf(cams[i].Target, out var w, out var h);
                best = CameraView.From(entities[i], cams[i], mats[i].Value, w, h);
                found = true;
            }
        }
        return found ? best : CameraView.Screen(_window.Width, _window.Height);
    }

    /// <summary>
    /// The camera world-space UI projects through by default: the main 3D camera when a 3D camera exists, else the main
    /// 2D camera (or the screen mapping).
    /// </summary>
    internal CameraView MainViewForUi() => Has3D ? MainView3D() : MainView();

    /// <summary>The view of a specific 2D or 3D camera entity; false if it isn't one (or has no matrix yet).</summary>
    internal bool TryViewOf(Entity camera, out CameraView view)
    {
        view = default;
        if (!camera.IsAlive || !camera.Has<RenderMatrix>()) return false;
        if (camera.Has<Camera3D>()) view = ViewOf3D(camera);
        else if (camera.Has<Camera2D>()) view = ViewOf(camera);
        else return false;
        return true;
    }

    /// <summary>Main-camera preference: window cameras before target cameras, then lower order, then lower id.</summary>
    private static bool Better(bool hasTarget, int order, int id, in CameraView best)
    {
        if (hasTarget != best.HasTarget) return !hasTarget;
        return order < best.Order || (order == best.Order && id < best.Entity.Id);
    }

    /// <summary>
    /// Fills <paramref name="views"/> with every camera, 2D and 3D: cameras drawing into a <see cref="RenderTarget"/>
    /// first, then by order (then entity id), growing it if needed. Cameras whose target was released are skipped.
    /// Returns the count; with no window camera entity, a default screen-space view comes last. While
    /// <see cref="Override"/> is set, the target cameras are followed by the override view only.
    /// </summary>
    internal int Collect(ref CameraView[] views)
    {
        int width = _window.Width, height = _window.Height;
        var overriding = Override.HasValue;
        var count = 0;
        var windowViews = 0;
        foreach (var chunk in _query.Chunks)
        {
            var cams = chunk.Span1;
            var mats = chunk.Span2;
            var entities = chunk.Entities;
            for (var i = 0; i < cams.Length; i++)
            {
                var hasTarget = cams[i].Target.IsValid;
                if (overriding && !hasTarget) continue;
                if (!SizeOf(cams[i].Target, out var w, out var h)) continue;
                Insert(ref views, ref count, CameraView.From(entities[i], cams[i], mats[i].Value, w, h));
                if (!hasTarget) windowViews++;
            }
        }
        foreach (var chunk in _query3D.Chunks)
        {
            var cams = chunk.Span1;
            var mats = chunk.Span2;
            var entities = chunk.Entities;
            for (var i = 0; i < cams.Length; i++)
            {
                var hasTarget = cams[i].Target.IsValid;
                if (overriding && !hasTarget) continue;
                if (!SizeOf(cams[i].Target, out var w, out var h)) continue;
                Insert(ref views, ref count, CameraView.From3D(entities[i], cams[i], mats[i].Value, w, h));
                if (!hasTarget) windowViews++;
            }
        }
        if (count == views.Length) Array.Resize(ref views, views.Length * 2);
        if (Override is { } o) views[count++] = OverrideView(o, width, height);
        else if (windowViews == 0) views[count++] = CameraView.Screen(width, height);
        return count;
    }

    /// <summary>
    /// Engine-internal (the editor): when set, the render pass draws only through this camera instead of the camera
    /// entities. The public conversions above keep using the game's cameras.
    /// </summary>
    internal CameraOverride? Override { get; set; }

    /// <summary>The view of <paramref name="o"/> for a window of the given size.</summary>
    internal static CameraView OverrideView(in CameraOverride o, int width, int height) => o.Is3D
        ? CameraView.From3D(default, o.Camera3D, o.Matrix, width, height) with { Look = o.Look }
        : CameraView.From(default, o.Camera2D, o.Matrix, width, height);

    /// <summary>The current override's view, for the editor's own picking and gizmos.</summary>
    internal CameraView OverrideView(in CameraOverride o) => OverrideView(o, _window.Width, _window.Height);

    /// <summary>Insertion sort: there are only a handful of cameras.</summary>
    private static void Insert(ref CameraView[] views, ref int count, in CameraView view)
    {
        if (count == views.Length) Array.Resize(ref views, views.Length * 2);
        var j = count++;
        while (j > 0 && Before(view, views[j - 1]))
        {
            views[j] = views[j - 1];
            j--;
        }
        views[j] = view;
    }

    private static bool Before(in CameraView a, in CameraView b) =>
        a.HasTarget != b.HasTarget ? a.HasTarget
        : a.Order < b.Order || (a.Order == b.Order && a.Entity.Id < b.Entity.Id);
}

/// <summary>A camera that replaces the camera entities while set on <see cref="Cameras.Override"/> (the editor's).</summary>
internal struct CameraOverride
{
    public bool Is3D;
    /// <summary>Used when 2D.</summary>
    public Camera2D Camera2D;
    /// <summary>Used when 3D.</summary>
    public Camera3D Camera3D;
    /// <summary>The camera's world matrix (what <see cref="RenderMatrix"/> would hold).</summary>
    public Matrix4x4 Matrix;
    /// <summary>When 3D, the camera entity whose <see cref="Sky"/> and <see cref="PostProcess"/> it shows, or none.</summary>
    public Entity Look;
}

/// <summary>A camera resolved for one frame: the mapping world → screen and what it draws.</summary>
internal struct CameraView
{
    public Entity Entity;
    public int Order;

    /// <summary>For a view without a camera entity (the editor's): the one whose sky and post-processing it shows.</summary>
    public Entity Look;

    /// <summary>The entity with the view's sky and post-processing: its camera, or <see cref="Look"/>. May be none.</summary>
    public readonly Entity LookSource => Entity.IsAlive ? Entity : Look;

    /// <summary>The <see cref="RenderTarget"/> id the camera draws into; 0 for the window.</summary>
    public int TargetId;

    public readonly bool HasTarget => TargetId != 0;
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

    // --- 3D cameras only ---

    /// <summary>Whether the camera draws directional shadows (<see cref="Camera3D.Shadows"/>, resolved against its target).</summary>
    public bool Shadows;

    /// <summary>
    /// Near and far distances. <see cref="Far"/> bounds culling (<see cref="CullingViewProjection"/>), shadow cascades, the
    /// light clusters and the fog volume; it clips depth only where <see cref="InfiniteFar"/> is false.
    /// </summary>
    public float Near, Far;

    /// <summary>
    /// Whether <see cref="Projection"/> is the infinite-far perspective: a perspective camera on the
    /// native full tier, whose reverse-Z depth stores <c>near / view depth</c>, so nothing is clipped beyond
    /// <see cref="Far"/>. False on SDL3 and raylib, for orthographic cameras and for views built by hand.
    /// </summary>
    public bool InfiniteFar;

    /// <summary><see cref="Camera3D.LayerCullDistances"/>: per-layer maximum draw distances, or null.</summary>
    public float[]? LayerCullDistances;

    /// <summary><see cref="Camera3D.IgnoreOccluderFades"/>.</summary>
    public bool IgnoreOccluderFades;

    /// <summary>Whether this is a <see cref="Camera3D"/> (the 2D fields above are unused).</summary>
    public bool Is3D;

    /// <summary>Camera position, forward (-Z) and up (+Y) axes, normalized.</summary>
    public Vector3 Position, Forward, Up;

    /// <summary>
    /// View, OpenGL-style projection (clip z in -1..1) and their product, in System.Numerics row-vector order. The
    /// projection is the one the GPU draws with and depth decodes against (infinite far with <see cref="InfiniteFar"/>);
    /// CPU code that needs the far plane uses <see cref="CullingProjection"/>.
    /// </summary>
    public Matrix4x4 View, Projection, ViewProjection;

    /// <summary>
    /// <see cref="Projection"/> with its far plane at <see cref="Far"/>: the same matrix unless <see cref="InfiniteFar"/>,
    /// whose x and y rows it shares (only depth differs). For frustum culling, cascade fitting, picking rays and the
    /// clusters' and fog's slices, which unproject the far plane.
    /// </summary>
    public readonly Matrix4x4 CullingProjection
    {
        get
        {
            if (!InfiniteFar) return Projection;
            var m = Projection;
            m.M33 = (Far + Near) / (Near - Far);
            m.M43 = 2f * Far * Near / (Near - Far);
            return m;
        }
    }

    /// <summary><see cref="View"/> times <see cref="CullingProjection"/>: the camera's frustum, far plane at <see cref="Far"/>.</summary>
    public readonly Matrix4x4 CullingViewProjection => InfiniteFar ? View * CullingProjection : ViewProjection;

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

    private static void PixelViewport(Rect vp, int width, int height, out int x, out int y, out int w, out int h)
    {
        if (vp.Width <= 0 || vp.Height <= 0) vp = Rect.Unit;
        x = (int)MathF.Round(vp.X * width);
        y = (int)MathF.Round(vp.Y * height);
        w = Math.Max(0, (int)MathF.Round((vp.X + vp.Width) * width) - x);
        h = Math.Max(0, (int)MathF.Round((vp.Y + vp.Height) * height) - y);
    }

    /// <summary>
    /// Whether perspective cameras draw with an infinite far plane on the current device: the native full tier, whose
    /// depth targets hold reverse-Z. SDL3 and raylib keep standard depth and the finite far plane.
    /// </summary>
    internal static bool DeviceInfiniteFar => GpuInterop.HasDevice && GpuInterop.Device.Conventions.ReverseZ;

    /// <summary>
    /// The view of a 3D camera. <paramref name="infiniteFar"/> (null: <see cref="DeviceInfiniteFar"/>) makes a perspective
    /// projection infinite-far (<see cref="InfiniteFar"/>).
    /// </summary>
    public static CameraView From3D(Entity entity, in Camera3D camera, in Matrix4x4 m, int width, int height, bool? infiniteFar = null)
    {
        PixelViewport(camera.Viewport, width, height, out var x, out var y, out var w, out var h);
        var position = m.Translation;
        var forward = -new Vector3(m.M31, m.M32, m.M33);
        var up = new Vector3(m.M21, m.M22, m.M23);
        forward = forward.LengthSquared() > 1e-12f ? Vector3.Normalize(forward) : -Vector3.UnitZ;
        up = up.LengthSquared() > 1e-12f ? Vector3.Normalize(up) : Vector3.UnitY;

        var near = camera.Near > 0 ? camera.Near : 0.1f;
        var far = camera.Far > near ? camera.Far : near + 1000f;
        var aspect = w > 0 && h > 0 ? (float)w / h : 1f;
        var view = Matrix4x4.CreateLookAt(position, position + forward, up);
        Matrix4x4 projection;
        var infinite = false;
        if (camera.Projection == ProjectionMode.Orthographic)
        {
            var halfHeight = (camera.OrthoSize > 0 ? camera.OrthoSize : 10f) * 0.5f;
            projection = GlOrthographic(halfHeight * aspect, halfHeight, near, far);
        }
        else
        {
            var fov = Math.Clamp(float.IsFinite(camera.FieldOfView) ? camera.FieldOfView : 60f, 1f, 179f) * (MathF.PI / 180f);
            infinite = infiniteFar ?? DeviceInfiniteFar;
            projection = infinite ? GlPerspectiveInfinite(fov, aspect, near) : GlPerspective(fov, aspect, near, far);
        }
        return new CameraView
        {
            Entity = entity,
            Order = camera.Order,
            TargetId = camera.Target.Id,
            LayerMask = camera.LayerMask,
            ClearColor = camera.ClearColor,
            ViewportX = x,
            ViewportY = y,
            ViewportWidth = w,
            ViewportHeight = h,
            FullWindow = x == 0 && y == 0 && w == width && h == height,
            Zoom = 1f,
            Is3D = true,
            Shadows = camera.Shadows == CameraShadows.On || (camera.Shadows == CameraShadows.Auto && !camera.Target.IsValid),
            Near = near,
            Far = far,
            InfiniteFar = infinite,
            LayerCullDistances = camera.LayerCullDistances,
            IgnoreOccluderFades = camera.IgnoreOccluderFades,
            Position = position,
            Forward = forward,
            Up = up,
            View = view,
            Projection = projection,
            ViewProjection = view * projection,
        };
    }

    /// <summary>OpenGL perspective (clip z -1..1), row-vector order; its memory layout is what rlgl expects.</summary>
    internal static Matrix4x4 GlPerspective(float fovY, float aspect, float near, float far)
    {
        var f = 1f / MathF.Tan(fovY * 0.5f);
        var m = default(Matrix4x4);
        m.M11 = f / aspect;
        m.M22 = f;
        m.M33 = (far + near) / (near - far);
        m.M34 = -1f;
        m.M43 = 2f * far * near / (near - far);
        return m;
    }

    /// <summary>
    /// OpenGL perspective with the far plane at infinity (clip z = w − 2·near, so NDC z = 1 − 2·near / w), row-vector
    /// order: <see cref="GlPerspective"/>'s limit as far grows. The native full tier's passes store GL depth reversed
    /// (1 − (z + 1) / 2), which here is <c>near / view depth</c>: 1 at the near plane, towards 0 at infinity, never
    /// clipped.
    /// </summary>
    internal static Matrix4x4 GlPerspectiveInfinite(float fovY, float aspect, float near)
    {
        var f = 1f / MathF.Tan(fovY * 0.5f);
        var m = default(Matrix4x4);
        m.M11 = f / aspect;
        m.M22 = f;
        m.M33 = -1f;
        m.M34 = -1f;
        m.M43 = -2f * near;
        return m;
    }

    /// <summary>Symmetric OpenGL orthographic projection (clip z -1..1), row-vector order.</summary>
    internal static Matrix4x4 GlOrthographic(float halfWidth, float halfHeight, float near, float far)
    {
        var m = default(Matrix4x4);
        m.M11 = 1f / halfWidth;
        m.M22 = 1f / halfHeight;
        m.M33 = -2f / (far - near);
        m.M43 = -(far + near) / (far - near);
        m.M44 = 1f;
        return m;
    }

    /// <summary>The world ray through a screen point: origin on the near plane, normalized direction.</summary>
    public readonly (Vector3 Origin, Vector3 Direction) ScreenRay(Vector2 screen)
    {
        var ndcX = (screen.X - ViewportX) / Math.Max(1, ViewportWidth) * 2f - 1f;
        var ndcY = 1f - (screen.Y - ViewportY) / Math.Max(1, ViewportHeight) * 2f;
        Matrix4x4.Invert(CullingViewProjection, out var inverse); // the far plane at Far: finite with an infinite projection too
        var n = Vector4.Transform(new Vector4(ndcX, ndcY, -1f, 1f), inverse);
        var f = Vector4.Transform(new Vector4(ndcX, ndcY, 1f, 1f), inverse);
        var a = new Vector3(n.X, n.Y, n.Z) / n.W;
        var b = new Vector3(f.X, f.Y, f.Z) / f.W;
        var d = b - a;
        return (a, d.LengthSquared() > 0 ? Vector3.Normalize(d) : Forward);
    }

    /// <summary>Projects a world point to screen pixels; false if it is behind the camera.</summary>
    public readonly bool TryWorldToScreen(Vector3 world, out Vector2 screen)
    {
        var clip = Vector4.Transform(new Vector4(world, 1f), ViewProjection);
        if (!(clip.W > 1e-6f))
        {
            screen = new Vector2(float.NaN);
            return false;
        }
        var ndcX = clip.X / clip.W;
        var ndcY = clip.Y / clip.W;
        screen = new Vector2(
            ViewportX + (ndcX + 1f) * 0.5f * ViewportWidth,
            ViewportY + (1f - ndcY) * 0.5f * ViewportHeight);
        return true;
    }

    public static CameraView From(Entity entity, in Camera2D camera, in Matrix4x4 m, int width, int height)
    {
        PixelViewport(camera.Viewport, width, height, out var x, out var y, out var w, out var h);
        var offset = camera.Offset ?? new Vector2(w * 0.5f, h * 0.5f);
        return new CameraView
        {
            Entity = entity,
            Order = camera.Order,
            TargetId = camera.Target.Id,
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
}

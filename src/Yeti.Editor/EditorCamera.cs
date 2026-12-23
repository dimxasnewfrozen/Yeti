using System.Numerics;
using ImGuiNET;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Yeti.Editor;

/// <summary>A saved <see cref="EditorCamera"/> placement (2D target and zoom, 3D orbit), carried across an editor restart.</summary>
internal sealed record EditorCameraState(
    bool Is3D, bool Manual, bool Init2D, Vector2 Target, float Zoom, bool Init3D, Vector3 Pivot, float Yaw, float Pitch, float Distance);

/// <summary>
/// The camera the scene is drawn through while editing (<see cref="Cameras.Override"/>): 2D pans with the middle (or
/// right) mouse button and zooms with the wheel around the cursor; 3D orbits with the right button, pans with the middle
/// one and zooms with the wheel, towards the surface under the cursor. <see cref="EditorKeys.FrameSelection"/> (F) frames the selection. Game cameras are not touched.
/// </summary>
internal sealed class EditorCamera(App app, EditorConfig config)
{
    private readonly Cameras _cameras = app.Resources.Get<Cameras>();
    private readonly Query<Camera2D, RenderMatrix> _games2D = app.World.Query<Camera2D, RenderMatrix>();
    private readonly Query<Camera3D, RenderMatrix> _games3D = app.World.Query<Camera3D, RenderMatrix>();

    private bool _init2D, _init3D;
    // 2D
    private Vector2 _target;
    private float _zoom = 1;
    private Color? _clear2D;
    // 3D: orbit around a pivot
    private Vector3 _pivot;
    private float _yaw, _pitch = -0.4f, _distance = 10;
    private Color? _clear3D;
    private float _fov = config.Camera3DFieldOfView;

    /// <summary>Whether the 3D camera is used (else 2D).</summary>
    public bool Is3D { get; private set; }

    /// <summary>Whether the 3D view shows the game camera's sky and post-processing (View &gt; Camera's Look).</summary>
    public bool ShowsGameLook { get; set; } = config.ShowCameraLook;

    /// <summary>The user picked 2D/3D with the toolbar toggle; stops following the scene.</summary>
    public bool Manual { get; set; }

    /// <summary>The current view, valid after <see cref="Apply"/>.</summary>
    public CameraView View { get; private set; }

    public bool Active => _cameras.Override != null;

    /// <summary>Picks 2D or 3D: 3D if any <see cref="Camera3D"/> exists or the selection has a <see cref="Transform3D"/>.</summary>
    public void Follow(Entity selected)
    {
        if (Manual) return;
        Is3D = _games3D.Count > 0 || (selected.IsAlive && selected.Has<Transform3D>() && !selected.Has<Transform2D>());
    }

    public void Toggle()
    {
        Manual = true;
        Is3D = !Is3D;
    }

    /// <summary>Handles mouse input over the viewport. <paramref name="hovered"/>: the cursor is over the scene, not a window.</summary>
    public void Control(bool hovered)
    {
        var io = ImGui.GetIO();
        if (Is3D) Control3D(io, hovered);
        else Control2D(io, hovered);
    }

    private void Control2D(ImGuiIOPtr io, bool hovered)
    {
        if (hovered && (ImGui.IsMouseDragging(ImGuiMouseButton.Middle, 0) || ImGui.IsMouseDragging(ImGuiMouseButton.Right, 0)))
            _target -= io.MouseDelta / _zoom; // rotation-free editor view
        if (hovered && io.MouseWheel != 0)
        {
            var before = View.ScreenToWorld(io.MousePos);
            _zoom = Math.Clamp(_zoom * MathF.Pow(1.15f, io.MouseWheel), 0.02f, 100f);
            Apply();
            _target += before - View.ScreenToWorld(io.MousePos); // zoom around the cursor
        }
    }

    private void Control3D(ImGuiIOPtr io, bool hovered)
    {
        if (hovered && ImGui.IsMouseDragging(ImGuiMouseButton.Right, 0))
        {
            _yaw -= io.MouseDelta.X * 0.005f;
            _pitch = Math.Clamp(_pitch - io.MouseDelta.Y * 0.005f, -1.55f, 1.55f);
        }
        if (hovered && ImGui.IsMouseDragging(ImGuiMouseButton.Middle, 0))
        {
            var perPixel = WorldPerPixel3D(_distance);
            var rotation = Rotation3D();
            var right = Vector3.Transform(Vector3.UnitX, rotation);
            var up = Vector3.Transform(Vector3.UnitY, rotation);
            _pivot += (-right * io.MouseDelta.X + up * io.MouseDelta.Y) * perPixel;
        }
        if (hovered && io.MouseWheel != 0)
        {
            var before = _distance;
            _distance = Math.Clamp(_distance * MathF.Pow(0.87f, io.MouseWheel), 0.05f, 10000f);
            // Towards what is under the cursor, which stays there: how you get around a large level.
            var (origin, direction) = View.ScreenRay(io.MousePos);
            if (config.Camera3DZoomsToCursor && app.Resources.TryGet<EditorSurfaces>(out var surfaces) && surfaces.Raycast(origin, direction, config.Camera3DFar, out var under, out _))
                _pivot = under + (_pivot - under) * (_distance / before);
        }
    }

    /// <summary>Centers the view on <paramref name="entity"/>.</summary>
    public void Frame(Entity entity)
    {
        if (Is3D && entity.TryGet<Terrain>(out var terrain) && terrain.Data.TryGet(app.Resources.Get<AssetServer>(), out var ground))
        {
            // All of it, from above: its position is only a corner.
            _pivot = Terrain.GetOrigin(entity) + new Vector3(ground.Size.X * 0.5f, ground.SampleHeight(ground.Size.X * 0.5f, ground.Size.Y * 0.5f), ground.Size.Y * 0.5f);
            _distance = MathF.Max(ground.Size.X, ground.Size.Y);
            _pitch = MathF.Min(_pitch, -0.6f);
            return;
        }
        if (!entity.TryGet<WorldMatrix>(out var m)) return;
        if (Is3D)
        {
            var (low, high) = (new Vector3(float.PositiveInfinity), new Vector3(float.NegativeInfinity));
            Extent(entity, ref low, ref high);
            _pivot = low.X <= high.X ? (low + high) * 0.5f : m.Value.Translation;
            _distance = low.X <= high.X ? Math.Clamp(Vector3.Distance(low, high) * 1.3f, 3f, 4000f) : 6f;
        }
        else _target = new Vector2(m.Value.M41, m.Value.M42);
    }

    /// <summary>Widens a box by what can be seen of an entity and everything under it.</summary>
    private void Extent(Entity entity, ref Vector3 low, ref Vector3 high)
    {
        if (entity.TryGet<RenderMatrix>(out var at) && (entity.Has<MeshRenderer>() || entity.Has<ModelRenderer>()))
        {
            var (center, radius) = Picking.Sphere3D(app, entity, at.Value);
            (low, high) = (Vector3.Min(low, center - new Vector3(radius)), Vector3.Max(high, center + new Vector3(radius)));
        }
        foreach (var child in entity.Children) Extent(child, ref low, ref high);
    }

    /// <summary>The 3D orbit camera's target point and its distance from the camera.</summary>
    public Vector3 Pivot3D => _pivot;
    public float Distance3D => _distance;

    /// <summary>World units per screen pixel at <paramref name="distance"/> in front of the 3D camera.</summary>
    public float WorldPerPixel3D(float distance) =>
        2f * distance * MathF.Tan(_fov * 0.5f * MathF.PI / 180f) / Math.Max(1, View.ViewportHeight);

    /// <summary>Lifts the 3D view out of the ground, where turning it around something low would put it: a terrain has nothing to see from below.</summary>
    private void StayAboveTerrain()
    {
        if (!config.Camera3DStaysAboveTerrain || !app.Resources.TryGet<TerrainQueries>(out var terrains)) return;
        var at = Placement3D.Translation;
        if (terrains.SampleHeight(at, out var ground) && at.Y < ground + 0.5f) _pivot.Y += ground + 0.5f - at.Y;
    }

    /// <summary>Where the 3D camera is and which way it looks, as a world matrix.</summary>
    public Matrix4x4 Placement3D
    {
        get
        {
            var rotation = Rotation3D();
            return Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(_pivot - OffCentre(rotation) + Vector3.Transform(Vector3.UnitZ, rotation) * _distance);
        }
    }

    /// <summary>
    /// How far, in pixels, the middle of what the panels leave free of the 3D view is from the window's middle. What the view
    /// looks at and turns around is there.
    /// </summary>
    public Vector2 FreeCentre { get; set; }

    private Vector3 OffCentre(Quaternion rotation) =>
        FreeCentre == Vector2.Zero ? Vector3.Zero : Vector3.Transform(new Vector3(FreeCentre.X, -FreeCentre.Y, 0), rotation) * WorldPerPixel3D(_distance);

    private Quaternion Rotation3D() => Quaternion.CreateFromYawPitchRoll(_yaw, _pitch, 0);

    /// <summary>Starts drawing through the editor camera, starting from the game's main camera the first time.</summary>
    public void Apply()
    {
        InitFromGame();
        var o = new CameraOverride { Is3D = Is3D };
        if (Is3D)
        {
            StayAboveTerrain();
            o.Camera3D = new Camera3D { FieldOfView = _fov, Near = config.Camera3DNear, Far = config.Camera3DFar, ClearColor = _clear3D ?? config.Colors.Background3D };
            o.Matrix = Placement3D;
            if (ShowsGameLook) o.Look = GameCamera();
        }
        else
        {
            o.Camera2D = new Camera2D { Zoom = _zoom, ClearColor = _clear2D ?? config.Colors.Background2D };
            o.Matrix = Matrix4x4.CreateTranslation(_target.X, _target.Y, 0);
        }
        _cameras.Override = o;
        View = _cameras.OverrideView(o);
    }

    /// <summary>The camera the game draws the window with: the lowest order wins, as what is drawn first is the scene.</summary>
    private Entity GameCamera()
    {
        var found = default(Entity);
        var order = int.MaxValue;
        foreach (var chunk in _games3D.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var camera = ref chunk.Span1[i];
                if (camera.Target.IsValid || camera.Order >= order) continue;
                (found, order) = (chunk.Entities[i], camera.Order);
            }
        return found;
    }

    /// <summary>Back to the game's cameras.</summary>
    public void Release() => _cameras.Override = null;

    /// <summary>The camera's placement, for a host that restarts the editor (the standalone editor's reload).</summary>
    public EditorCameraState Capture() => new(Is3D, Manual, _init2D, _target, _zoom, _init3D, _pivot, _yaw, _pitch, _distance);

    /// <summary>Puts back a placement from <see cref="Capture"/>; the game cameras' initial view is not re-read.</summary>
    public void Restore(EditorCameraState s)
    {
        Is3D = s.Is3D;
        Manual = s.Manual;
        if (s.Init2D) { _init2D = true; _target = s.Target; _zoom = s.Zoom > 0 ? s.Zoom : 1; }
        if (s.Init3D) { _init3D = true; _pivot = s.Pivot; _yaw = s.Yaw; _pitch = s.Pitch; _distance = s.Distance > 0 ? s.Distance : 10; }
    }

    private void InitFromGame()
    {
        if (Is3D && !_init3D)
        {
            _init3D = true;
            foreach (var chunk in _games3D.Chunks)
            {
                if (chunk.Length == 0) continue;
                var m = chunk.Span2[0].Value;
                var cam = chunk.Span1[0];
                var forward = -new Vector3(m.M31, m.M32, m.M33);
                if (forward.LengthSquared() < 1e-8f) break;
                forward = Vector3.Normalize(forward);
                _pitch = MathF.Asin(Math.Clamp(forward.Y, -1f, 1f));
                _yaw = MathF.Atan2(-forward.X, -forward.Z);
                _distance = 10f;
                _clear3D = cam.ClearColor;
                if (cam.FieldOfView is > 1 and < 179) _fov = cam.FieldOfView;
                _pivot = m.Translation + forward * _distance + OffCentre(Rotation3D());
                break;
            }
        }
        if (!Is3D && !_init2D)
        {
            _init2D = true;
            foreach (var chunk in _games2D.Chunks)
            {
                if (chunk.Length == 0) continue;
                var m = chunk.Span2[0].Value;
                _target = new Vector2(m.M41, m.M42);
                _zoom = chunk.Span1[0].Zoom > 0 ? chunk.Span1[0].Zoom : 1;
                _clear2D = chunk.Span1[0].ClearColor;
                break;
            }
        }
    }
}

using System.Numerics;
using ImGuiNET;
using Microsoft.Extensions.Logging;
using Yeti.Graphics;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Editor;

/// <summary>
/// Places prefabs by dragging a <c>.scene.json</c>/<c>.prefab.json</c> from the asset browser into the viewport (D-029),
/// and in 2D a texture as a <see cref="Sprite"/>. While the drag is over the viewport a ghost (the real instance, spawned
/// with <see cref="Scenes.Scenes.Spawn(Scenes.SceneHandle, World, Entity)"/>) follows the cursor; leaving the viewport or cancelling deletes it, and
/// dropping keeps it as one undo step and selects it.
/// </summary>
/// <remarks>
/// The placement point is the cursor's world position in 2D. In 3D it is where the cursor's ray first hits a mesh or
/// model surface (its triangles, the ghost itself excluded), or the y = 0 plane when it hits none. It snaps to the grid
/// when snapping is on (Ctrl inverts): in 3D on X and Z, keeping the surface height. Placed instances are flat copies; the editor keeps each
/// prefab loaded so its assets stay alive for the instances (D-022). A <see cref="SceneSettings"/> in the prefab is
/// dropped from the instance (and the ghost), so placing a whole scene doesn't bring in a second set of settings; edit
/// the scene's own in the Scene Settings panel. Placement is off in a networked app.
/// </remarks>
internal sealed class Placement(App app, EditorState state, UndoStack undo, GridSettings grid, Picking picking, ILogger log)
{
    private readonly Scenes.Scenes _scenes = app.Resources.Get<Scenes.Scenes>();
    private readonly Textures _textures = app.Resources.Get<Textures>();
    private readonly Dictionary<string, SceneHandle> _loaded = new(StringComparer.OrdinalIgnoreCase);
    private Entity _ghost;
    private string? _ghostPath, _failedPath;
    private bool _ghost3D;

    public static bool IsPrefab(string path) =>
        path.EndsWith(".scene.json", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".prefab.json", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".scene", StringComparison.OrdinalIgnoreCase);

    public static bool IsTexture(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tga" or ".gif" or ".qoi";

    public static bool CanPlace(string path, bool is3D) => IsPrefab(path) || (!is3D && IsTexture(path));

    /// <summary>The ghost while a drag is over the viewport, else the null entity.</summary>
    public Entity Ghost => _ghost;

    /// <summary>Follows an asset drag from the browser. Call once per frame in edit view, before picking.</summary>
    public void Update(in CameraView view, bool is3D, bool overViewport)
    {
        var path = AssetBrowser.DraggedPath;
        if (path == null) _failedPath = null;
        var dragging = ImGui.IsMouseDown(ImGuiMouseButton.Left) || ImGui.IsMouseReleased(ImGuiMouseButton.Left);
        if (path == null || !dragging || !overViewport || !CanPlace(path, is3D) || path == _failedPath || state.NetworkRole != null)
        {
            Cancel();
            return;
        }
        if (_ghostPath != path || _ghost3D != is3D || !_ghost.IsAlive)
        {
            Cancel();
            if (!Begin(path, is3D)) return;
        }
        MoveTo(PlacementPoint(in view, is3D, ImGui.GetIO().MousePos, grid.SnapNow(ImGui.GetIO().KeyCtrl)));
        if (ImGui.IsMouseReleased(ImGuiMouseButton.Left)) Commit();
    }

    /// <summary>Spawns the ghost of <paramref name="path"/> (a prefab, or a texture in 2D). False (logged) if it can't.</summary>
    public bool Begin(string path, bool is3D)
    {
        Cancel();
        try
        {
            Entity root;
            if (IsPrefab(path))
            {
                if (!_loaded.TryGetValue(path, out var handle)) _loaded[path] = handle = _scenes.Load(path);
                root = _scenes.Spawn(handle, app.World);
                SettingsStrip.StripTree(root, "placed copy", log);
                if (!root.Has<Transform2D>() && !root.Has<Transform3D>())
                {
                    if (is3D) root.Add(Transform3D.Identity);
                    else root.Add(Transform2D.Identity);
                }
            }
            else root = app.World.CreateEntity(Transform2D.Identity, new Sprite(_textures.Load(path)));
            if (!root.Has<Name>()) root.Add(new Name(Stem(path)));
            _ghost = root;
            _ghostPath = path;
            _ghost3D = is3D;
            return true;
        }
        catch (Exception e)
        {
            _failedPath = path;
            log.LogWarning("Editor: can't place {Path}: {Message}", path, e.Message);
            return false;
        }
    }

    /// <summary>Moves the ghost's root to <paramref name="world"/> (it is a root entity, so local is world).</summary>
    public void MoveTo(Vector3 world)
    {
        if (!_ghost.IsAlive) return;
        if (_ghost.TryGet<Transform3D>(out var t3)) _ghost.Teleport(t3 with { Position = world });
        else if (_ghost.TryGet<Transform2D>(out var t2)) _ghost.Teleport(t2 with { Position = new Vector2(world.X, world.Y) });
    }

    /// <summary>Keeps the ghost as a placed instance: one undo step, selected. Returns it.</summary>
    public Entity Commit()
    {
        var placed = _ghost;
        if (!placed.IsAlive) return default;
        _ghost = default;
        _ghostPath = null;
        undo.Execute(SubtreeCommand.Created(placed));
        state.Selected = placed;
        log.LogInformation("Editor: placed {Name} at {Position}", placed.TryGet<Name>(out var n) ? n.Value : "entity", Position(placed));
        return placed;
    }

    /// <summary>Deletes the ghost, if any.</summary>
    public void Cancel()
    {
        if (_ghost.IsAlive) _ghost.DeleteTree();
        _ghost = default;
        _ghostPath = null;
    }

    /// <summary>Where a drop at <paramref name="screen"/> lands: the cursor's world point in 2D; in 3D the ray's first surface hit, else y = 0.</summary>
    public Vector3 PlacementPoint(in CameraView view, bool is3D, Vector2 screen, bool snap)
    {
        if (!is3D)
        {
            var p = view.ScreenToWorld(screen);
            return new Vector3(snap ? grid.SnapPoint(p) : p, 0);
        }
        var (origin, direction) = view.ScreenRay(screen);
        if (picking.Surface(origin, direction, 1000f, _ghost, out var surface))
            return snap ? new Vector3(GridSettings.SnapTo(surface.X, grid.Step3D), surface.Y, GridSettings.SnapTo(surface.Z, grid.Step3D)) : surface;
        Vector3 hit;
        if (MathF.Abs(direction.Y) > 1e-5f && -origin.Y / direction.Y is var t and > 0 and < 1000f) hit = origin + direction * t;
        else
        {
            // Looking along or away from the ground: a point in front of the camera, dropped onto it.
            hit = origin + direction * 10f;
            hit.Y = 0;
        }
        return snap ? grid.SnapPoint(hit) with { Y = 0 } : hit with { Y = 0 };
    }

    private static string Stem(string path)
    {
        var name = Path.GetFileName(path);
        foreach (var ext in (ReadOnlySpan<string>)[".scene.json", ".prefab.json"])
            if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return name[..^ext.Length];
        return Path.GetFileNameWithoutExtension(name);
    }

    internal static string Position(Entity e) =>
        e.TryGet<Transform3D>(out var t3) ? t3.Position.ToString() : e.TryGet<Transform2D>(out var t2) ? t2.Position.ToString() : "-";
}

/// <summary>Removes <see cref="SceneSettings"/> from placed and pasted entities (D-029: one set of settings per scene).</summary>
internal static class SettingsStrip
{
    /// <summary>Removes it from <paramref name="entities"/>; logs one line if any had it. Returns how many.</summary>
    public static int Strip(ReadOnlySpan<Entity> entities, string what, ILogger log)
    {
        var n = 0;
        foreach (var e in entities)
        {
            if (!e.IsAlive || !e.Has<SceneSettings>()) continue;
            e.Remove<SceneSettings>();
            n++;
        }
        if (n > 0) Log(log, what);
        return n;
    }

    /// <summary>Removes it from <paramref name="root"/> and its descendants; logs one line if any had it.</summary>
    public static int StripTree(Entity root, string what, ILogger log)
    {
        var found = new List<Entity>();
        var stack = new Stack<Entity>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var e = stack.Pop();
            if (!e.IsAlive) continue;
            if (e.Has<SceneSettings>()) found.Add(e);
            var children = e.Children;
            for (var i = 0; i < children.Count; i++) stack.Push(children[i]);
        }
        return Strip(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(found), what, log);
    }

    private static void Log(ILogger log, string what) =>
        log.LogInformation("Editor: removed SceneSettings from the {What}; the scene's own settings stay in effect (edit them in the Scene Settings panel)", what);
}

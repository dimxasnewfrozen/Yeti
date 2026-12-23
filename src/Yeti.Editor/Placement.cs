using System.Numerics;
using ImGuiNET;
using Microsoft.Extensions.Logging;
using Yeti.Graphics;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Editor;

/// <summary>
/// Places prefabs and models by dragging a <c>.scene.json</c>, <c>.prefab.json</c> or model file from the asset browser into
/// the viewport, and in 2D a texture as a <see cref="Sprite"/>. While the drag is over the viewport a ghost (the real instance, spawned
/// with <see cref="Scenes.Scenes.Spawn(Scenes.SceneHandle, World, Entity)"/>) follows the cursor; leaving the viewport or cancelling deletes it, and
/// dropping keeps it as one undo step and selects it.
/// </summary>
/// <remarks>
/// <para>
/// The placement point is the cursor's world position in 2D. In 3D it is where the cursor's ray first hits a mesh or
/// model surface (its triangles, the ghost itself excluded), or the y = 0 plane when it hits none. It snaps to the grid
/// when snapping is on (Ctrl inverts): in 3D on X and Z, keeping the surface height. Placement is off in a networked app.
/// </para>
/// <para>
/// <b>Models</b> become an object named after the file, with a <see cref="ModelRenderer"/>, and an <see cref="Animator"/> on
/// its idle clip (else the first) when the file has any. One whose origin isn't at its foot is raised to stand on the surface.
/// </para>
/// <para>
/// <b>Linked or flat:</b> a scene is placed as a <b>linked</b> instance (<see cref="SpawnOptions.Linked"/>: it
/// follows its source file, and its content is read-only here) when <see cref="EditorConfig.PlaceLinkedByDefault"/> is on
/// (the default), and as a flat copy of its entities otherwise; holding Alt places the other kind. Either way the
/// placed entities are <see cref="Authored"/>. A linked drop that would make the edited scene contain itself is refused
/// and the chain is shown as an error. The editor keeps each placed scene loaded so its assets stay alive for the
/// instances. A flat copy's <see cref="SceneSettings"/> is dropped, so placing a whole scene doesn't bring in a
/// second set of settings; edit the scene's own in the Scene Settings panel.
/// </para>
/// </remarks>
internal sealed class Placement(App app, EditorState state, UndoStack undo, GridSettings grid, Picking picking, ILogger log)
{
    private readonly Scenes.Scenes _scenes = app.Resources.Get<Scenes.Scenes>();
    private readonly Textures _textures = app.Resources.Get<Textures>();
    private readonly Dictionary<string, SceneHandle> _loaded = new(StringComparer.OrdinalIgnoreCase);
    private Entity _ghost;
    private string? _ghostPath, _failedPath;
    private bool _ghost3D, _ghostLinked, _failedLinked;
    private float _lift; // how far a model's foot is below its origin

    /// <summary>The last refused drop's reason (a cycle chain or a load error), shown by the editor; cleared by the next drag.</summary>
    public string? LastError { get; private set; }

    /// <summary>Whether a drop now places a linked instance: <see cref="EditorConfig.PlaceLinkedByDefault"/>, flipped while Alt is held.</summary>
    public bool LinkedNow => state.Config.PlaceLinkedByDefault != ImGui.GetIO().KeyAlt;

    public static bool IsPrefab(string path) =>
        path.EndsWith(".scene.json", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".prefab.json", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".scene", StringComparison.OrdinalIgnoreCase);

    public static bool IsTexture(string path) => Backend.ImageFiles.IsLoadable(path);

    public static bool IsModel(string path) => AssetBrowser.KindOf(path) == "Model";

    public static bool CanPlace(string path, bool is3D) => IsPrefab(path) || (is3D ? IsModel(path) : IsTexture(path));

    /// <summary>Why a file can't be placed in this view though it could in the other, or null.</summary>
    private static string? WrongView(string path, bool is3D) =>
        !is3D && IsModel(path) ? "Models are 3D: switch the view to 3D (the 2D button in the toolbar) to place one."
        : is3D && IsTexture(path) ? "An image can't stand in a 3D scene by itself: drop it onto a material's texture, or switch the view to 2D to place it as a sprite."
        : null;

    /// <summary>Follows an asset drag from the browser. Call once per frame in edit view, before picking.</summary>
    public void Update(in CameraView view, bool is3D, bool overViewport)
    {
        var path = AssetBrowser.DraggedPath;
        if (path == null) _failedPath = null;
        else if (path != _failedPath && (Backend.ImageFiles.WhyUnsupported(path) ?? (overViewport ? WrongView(path, is3D) : null)) is { } why)
            (LastError, _failedPath, _failedLinked) = (why, path, LinkedNow);
        var linked = LinkedNow;
        var dragging = ImGui.IsMouseDown(ImGuiMouseButton.Left) || ImGui.IsMouseReleased(ImGuiMouseButton.Left);
        if (path != null && path == _failedPath && linked == _failedLinked && LastError != null && dragging)
        {
            ImGui.BeginTooltip(); // the refused drop's reason (a cycle names its chain) follows the cursor
            Ui.Error(LastError, wrap: UiScaling.Px(420));
            ImGui.EndTooltip();
        }
        if (path == null || !dragging || !overViewport || !CanPlace(path, is3D) || (path == _failedPath && linked == _failedLinked) || state.NetworkRole != null)
        {
            Cancel();
            return;
        }
        if (_ghostPath != path || _ghost3D != is3D || !_ghost.IsAlive || (_ghostLinked != linked && IsPrefab(path)))
        {
            Cancel();
            if (!Begin(path, is3D, linked)) return;
        }
        MoveTo(PlacementPoint(in view, is3D, ImGui.GetIO().MousePos, grid.SnapNow(ImGui.GetIO().KeyCtrl)));
        if (ImGui.IsMouseReleased(ImGuiMouseButton.Left)) Commit();
    }

    /// <summary>
    /// Spawns the ghost of <paramref name="path"/> (a prefab, or a texture in 2D): a linked instance when
    /// <paramref name="linked"/> (default: <see cref="EditorConfig.PlaceLinkedByDefault"/>), else a flat copy. False
    /// (logged, and in <see cref="LastError"/>) if it can't, e.g. when linking would make the edited scene contain itself.
    /// </summary>
    public bool Begin(string path, bool is3D, bool? linked = null)
    {
        Cancel();
        var link = linked ?? state.Config.PlaceLinkedByDefault;
        LastError = null;
        try
        {
            Entity root;
            if (IsPrefab(path))
            {
                if (!_loaded.TryGetValue(path, out var handle)) _loaded[path] = handle = _scenes.Load(path);
                if (link && !string.IsNullOrEmpty(state.ScenePath) && _scenes.WouldContainItself(state.ScenePath, handle, out var chain))
                {
                    _failedPath = path;
                    _failedLinked = link;
                    LastError = $"Can't link {path} here: the scene would contain itself ({chain}). Hold Alt to place a flat copy.";
                    log.LogError("Editor: {Error}", LastError);
                    return false;
                }
                if (link)
                {
                    root = _scenes.Spawn(handle, app.World, default, SpawnOptions.Linked | SpawnOptions.Authored);
                }
                else
                {
                    root = _scenes.Spawn(handle, app.World, default, SpawnOptions.Authored);
                    SettingsStrip.StripTree(root, "placed copy", log);
                    Authoring.MarkNew(root); // a flat copy's entities are new to this scene: fresh ids at the next save
                }
                if (!root.Has<Transform2D>() && !root.Has<Transform3D>())
                {
                    if (is3D) root.Add(Transform3D.Identity);
                    else root.Add(Transform2D.Identity);
                }
                if (link) root.Get<Authored>().Id = 0;
            }
            else if (IsModel(path)) root = Model(path);
            else root = app.World.CreateEntity(Transform2D.Identity, new Sprite(_textures.Load(path)), new Authored());
            if (!root.Has<Name>()) root.Add(new Name(Stem(path)));
            _ghost = root;
            _ghostPath = path;
            _ghost3D = is3D;
            _ghostLinked = link;
            _lift = root.TryGet<ModelRenderer>(out var model) && !IsPrefab(path) ? LiftOf(model.Model) : 0f;
            return true;
        }
        catch (Exception e)
        {
            _failedPath = path;
            _failedLinked = link;
            LastError = $"Can't place {path}: {e.Message}";
            log.LogWarning("Editor: can't place {Path}: {Message}", path, e.Message);
            return false;
        }
    }

    private Entity Model(string path)
    {
        var models = app.Resources.Get<Models>();
        var entity = app.World.CreateEntity(Transform3D.Identity, new ModelRenderer(models.Load(path)), new Authored());
        if (AnimationsOf(models, path) is { } clips) entity.Add(new Animator(clips, FirstClip(models, clips)));
        return entity;
    }

    /// <summary>The clip to start with: an idle, by its name, else the first.</summary>
    private static string? FirstClip(Models models, ModelAnimations clips)
    {
        for (var i = 0; i < models.ClipCount(clips); i++)
            if (models.ClipName(clips, i) is { } name && name.Contains("idle", StringComparison.OrdinalIgnoreCase)) return name;
        return models.ClipName(clips, 0);
    }

    /// <summary>The model file's clips, or null when it has none.</summary>
    private static ModelAnimations? AnimationsOf(Models models, string path)
    {
        if (!path.EndsWith(".glb", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var clips = models.LoadAnimations(path);
            if (models.ClipCount(clips) > 0) return clips;
            models.Release(clips);
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException) { } // no clips to play
        return null;
    }

    /// <summary>How far to raise a model so that it stands on the surface: 0 when its origin is at its foot already (or its roots reach a little below).</summary>
    internal float LiftOf(Model model)
    {
        if (!app.Resources.Get<Models>().TryGet(model.Id, out var asset)) return 0f;
        var (bottom, top) = (asset.Native.BoundsMin.Y, asset.Native.BoundsMax.Y);
        return -bottom > (top - bottom) * 0.15f ? -bottom : 0f;
    }

    /// <summary>
    /// Places <paramref name="path"/> at once: at <paramref name="at"/>, or under <paramref name="parent"/> at its origin. One undo
    /// step, selected. A null entity, with <see cref="LastError"/>, when it can't.
    /// </summary>
    public Entity PlaceAt(string path, bool is3D, Vector3 at, Entity parent = default)
    {
        if (state.NetworkRole != null) return default;
        if (!CanPlace(path, is3D))
        {
            LastError = Backend.ImageFiles.WhyUnsupported(path) ?? WrongView(path, is3D) ?? $"{path} can't be placed: drop it onto a field in the inspector instead.";
            return default;
        }
        if (!Begin(path, is3D)) return default;
        if (parent.IsAlive)
        {
            var placed = _ghost;
            parent.AddChild(placed);
            _ghost = default;
            _ghostPath = null;
            undo.Execute(SubtreeCommand.Created(placed));
            state.Selected = placed;
            return placed;
        }
        MoveTo(at);
        return Commit();
    }

    /// <summary>Moves the ghost's root to <paramref name="world"/> (it is a root entity, so local is world).</summary>
    public void MoveTo(Vector3 world)
    {
        if (!_ghost.IsAlive) return;
        if (_ghost.TryGet<Transform3D>(out var t3)) _ghost.Teleport(t3 with { Position = world with { Y = world.Y + _lift } });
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
        log.LogInformation("Editor: placed {Name} at {Position}{Kind}", placed.TryGet<Name>(out var n) ? n.Value : "entity", Position(placed),
            placed.Has<SceneLink>() ? " (linked)" : "");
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

/// <summary>
/// Removes the scene-wide components, <see cref="SceneSettings"/> and <see cref="SceneLook"/> (with the default
/// <see cref="PostProcess"/> beside it), from placed and pasted entities: one set per scene.
/// </summary>
internal static class SettingsStrip
{
    /// <summary>Removes them from <paramref name="entities"/>; logs one line if any had one.</summary>
    public static void Strip(ReadOnlySpan<Entity> entities, string what, ILogger log)
    {
        var any = false;
        foreach (var e in entities)
        {
            if (!e.IsAlive || !Has(e)) continue;
            if (e.Has<SceneLook>())
            {
                e.Remove<SceneLook>();
                if (e.Has<PostProcess>() && !e.Has<Camera3D>() && !e.Has<Camera2D>()) e.Remove<PostProcess>(); // a camera's is its own
            }
            if (e.Has<SceneSettings>()) e.Remove<SceneSettings>();
            any = true;
        }
        if (any) Log(log, what);
    }

    /// <summary>Removes them from <paramref name="root"/> and its descendants; logs one line if any had one.</summary>
    public static void StripTree(Entity root, string what, ILogger log)
    {
        var found = new List<Entity>();
        var stack = new Stack<Entity>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var e = stack.Pop();
            if (!e.IsAlive) continue;
            if (Has(e)) found.Add(e);
            var children = e.Children;
            for (var i = 0; i < children.Count; i++) stack.Push(children[i]);
        }
        Strip(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(found), what, log);
    }

    private static bool Has(Entity e) => e.Has<SceneSettings>() || e.Has<SceneLook>();

    private static void Log(ILogger log, string what) =>
        log.LogInformation("Editor: removed the scene settings and look from the {What}; the scene's own stay in effect (edit them in the Scene Settings and Lighting panels)", what);
}

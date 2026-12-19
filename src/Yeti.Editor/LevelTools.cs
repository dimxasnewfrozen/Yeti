using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Backend;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Editor;

/// <summary>
/// Copy, cut and paste of the selection's subtrees as scene JSON on the system clipboard (D-029), through the scene
/// writer and reader, so copies work between scenes and editor sessions.
/// </summary>
/// <remarks>
/// A copied child is written at its world placement, because it pastes as a root. Paste puts the copies at their
/// original positions offset by one grid step, or with their centre at a given point (Ctrl+Shift+V: the cursor); it is
/// one undo step and selects the result. Text that isn't a scene is ignored (and logged), as is text over
/// <see cref="MaxTextBytes"/> or a scene over <see cref="MaxEntities"/>. The editor keeps one reference to each distinct
/// asset a paste named, so the instances' assets stay loaded (D-022) without holding every pasted scene. A pasted
/// <see cref="SceneSettings"/> is dropped (the scene's own settings stay in effect; edit them in the Scene Settings
/// panel). Pasted entities are marked <see cref="Authored"/> with fresh ids (D-044). Paste is off in a networked app. If the system clipboard can't be read at all (another process holds it
/// open), the editor's own last copy is pasted.
/// </remarks>
internal sealed class SceneClipboard(App app, EditorState state, UndoStack undo, EntityLabels labels, GridSettings grid, ILogger log)
{
    private const string DisplayPath = "<clipboard>";

    /// <summary>The client backend's platform, for the system clipboard; null without a client (tests).</summary>
    private IPlatform? Platform => app.Resources.TryGet<IPlatform>(out var platform) ? platform : null;
    private readonly Scenes.Scenes _scenes = app.Resources.Require<Scenes.Scenes>("The editor's clipboard",
        "It comes from Core's ScenesPlugin: keep DefaultPlugins.Scenes (and DefaultPlugins.Assets) in AppConfig.DefaultPlugins.");
    private readonly AssetServer _assets = app.Resources.Require<AssetServer>("The editor's clipboard",
        "It comes from Core's AssetsPlugin: keep DefaultPlugins.Assets in AppConfig.DefaultPlugins, or add your own AssetsPlugin through AppConfig.EarlyPlugins.");
    private readonly List<Entity> _roots = [];
    private readonly HashSet<int> _heldAssets = [];

    /// <summary>The largest clipboard text paste accepts (UTF-8 bytes; <see cref="EditorConfig.ClipboardMaxBytes"/>).</summary>
    public int MaxTextBytes { get; } = state.Config.ClipboardMaxBytes;

    /// <summary>The most entities paste instantiates (<see cref="EditorConfig.ClipboardMaxEntities"/>).</summary>
    public int MaxEntities { get; } = state.Config.ClipboardMaxEntities;
    private string? _lastCopy; // used when the system clipboard can't be read (another process holds it)

    /// <summary>Copies the root-most selected entities with their subtrees. Returns how many roots were copied.</summary>
    public int Copy()
    {
        state.RootMost(_roots, labels);
        if (_roots.Count == 0) return 0;
        // Write children at their world placement (they paste as roots), then put their local transforms back. Nothing
        // runs in between, so nothing else sees the temporary values.
        var saved = new List<(Entity Entity, Transform2D? T2, Transform3D? T3)>();
        foreach (var root in _roots)
        {
            if (!root.Parent.IsAlive || !root.TryGet<WorldMatrix>(out var world)) continue;
            if (root.TryGet<Transform2D>(out var t2))
            {
                saved.Add((root, t2, null));
                root.Get<Transform2D>() = TransformMath.Local2D(world.Value, Matrix4x4.Identity, t2);
            }
            else if (root.TryGet<Transform3D>(out var t3))
            {
                saved.Add((root, null, t3));
                root.Get<Transform3D>() = TransformMath.Local3D(world.Value, Matrix4x4.Identity, t3);
            }
        }
        byte[] bytes;
        try { bytes = _scenes.WriteToMemory(CollectionsMarshal.AsSpan(_roots), DisplayPath); }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
            log.LogWarning("Editor: can't copy: {Message}", e.Message);
            return 0;
        }
        finally
        {
            foreach (var (entity, t2, t3) in saved)
            {
                if (t2 is { } a) entity.Get<Transform2D>() = a;
                if (t3 is { } b) entity.Get<Transform3D>() = b;
            }
        }
        _lastCopy = Encoding.UTF8.GetString(bytes);
        Platform?.SetClipboard(_lastCopy);
        log.LogInformation("Editor: copied {Count} entit{Y} to the clipboard", _roots.Count, _roots.Count == 1 ? "y" : "ies");
        return _roots.Count;
    }

    /// <summary>
    /// Pastes the clipboard's scene: centred on <paramref name="at"/> if given, else at the original positions offset by
    /// one grid step. Returns the new top-level entities, or null if the clipboard holds no scene.
    /// </summary>
    public List<Entity>? Paste(Vector3? at, bool is3D)
    {
        var text = Platform?.GetClipboard();
        if (string.IsNullOrEmpty(text) && _lastCopy != null)
        {
            log.LogInformation("Editor: the system clipboard can't be read; pasting the editor's last copy");
            text = _lastCopy;
        }
        return PasteText(text, at, is3D);
    }

    /// <summary>Pastes scene JSON <paramref name="text"/> (see <see cref="Paste"/>); null if it isn't a scene.</summary>
    public List<Entity>? PasteText(string? text, Vector3? at, bool is3D)
    {
        if (state.NetworkRole != null)
        {
            log.LogInformation("Editor: paste is off in a networked {Role}", state.NetworkRole);
            return null;
        }
        if (string.IsNullOrWhiteSpace(text) || !text.TrimStart().StartsWith('{'))
        {
            log.LogInformation("Editor: paste ignored: the clipboard doesn't hold a scene");
            return null;
        }
        if (text.Length > MaxTextBytes || Encoding.UTF8.GetByteCount(text) > MaxTextBytes)
        {
            log.LogWarning("Editor: paste ignored: the clipboard text is over {Max} MB", MaxTextBytes / (1024.0 * 1024.0));
            return null;
        }
        Scene scene;
        try { scene = _scenes.ParseFromMemory(Encoding.UTF8.GetBytes(text), DisplayPath); }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException)
        {
            log.LogInformation("Editor: paste ignored: the clipboard doesn't hold a scene ({Message})", e.Message);
            return null;
        }
        if (scene.EntityCount == 0)
        {
            scene.ReleaseAssets(_assets);
            log.LogInformation("Editor: paste ignored: the clipboard scene is empty");
            return null;
        }
        if (scene.EntityCount > MaxEntities)
        {
            scene.ReleaseAssets(_assets);
            log.LogWarning("Editor: paste ignored: the clipboard scene has {Count} entities (at most {Max})", scene.EntityCount, MaxEntities);
            return null;
        }
        var created = Scenes.Scenes.Instantiate(scene, app.World);
        HoldAssets(scene);
        SettingsStrip.Strip(created, "pasted copy", log);
        var roots = new List<Entity>();
        for (var i = 0; i < created.Length; i++)
            if (scene.Entities[i].ParentIndex < 0) roots.Add(created[i]);

        // Where they go: a step off the originals, or centred on the point.
        var centre = Vector3.Zero;
        var placed = 0;
        foreach (var root in roots)
        {
            if (root.TryGet<Transform3D>(out var t3)) centre += t3.Position;
            else if (root.TryGet<Transform2D>(out var t2)) centre += new Vector3(t2.Position, 0);
            else continue;
            placed++;
        }
        if (placed > 0) centre /= placed;
        var step = grid.MoveStep(is3D);
        var delta = at is { } p ? p - centre : is3D ? new Vector3(step, 0, step) : new Vector3(step, step, 0);
        if (at != null && !is3D) delta.Z = 0;
        foreach (var root in roots)
        {
            if (root.TryGet<Transform3D>(out var t3)) root.Teleport(t3 with { Position = t3.Position + delta });
            else if (root.TryGet<Transform2D>(out var t2)) root.Teleport(t2 with { Position = t2.Position + new Vector2(delta.X, delta.Y) });
        }

        Authoring.MarkNew(roots); // pasted entities belong to the edited scene, with fresh ids at the next save
        undo.Execute(SubtreeCommand.Created(roots)); // one snapshot on undo: references between the roots survive
        state.SetSelection(roots);
        log.LogInformation("Editor: pasted {Count} entit{Y} ({Total} with children)", roots.Count, roots.Count == 1 ? "y" : "ies", created.Length);
        return roots;
    }

    /// <summary>
    /// Keeps one reference per distinct asset the parsed scene loaded and drops the rest, so the scene itself needn't
    /// be kept: the instances' handles stay valid, and repeated pastes don't pile up references.
    /// </summary>
    private void HoldAssets(Scene scene)
    {
        foreach (var asset in scene.Assets)
        {
            var id = asset.LoadedId;
            if (id <= 0) continue;
            if (!_heldAssets.Add(id)) _assets.Release(id);
            asset.LoadedId = 0;
        }
    }
}

/// <summary>Which edge or middle of the selection's bounds to align to.</summary>
internal enum AlignTo { Min, Center, Max }

/// <summary>
/// Align and distribute for a multi-selection, each one undo step. 2D uses each entity's visual bounds (rect, circle,
/// sprite or text; the origin if it has none); 3D uses origins. Both act on the root-most selected entities.
/// </summary>
internal sealed class Aligner(EditorState state, EntityLabels labels, Gizmo gizmo, Picking picking)
{
    private readonly List<Entity> _roots = [];

    /// <summary>Lines up the selection's <paramref name="edge"/> on <paramref name="axis"/> (0 x, 1 y, 2 z). False if fewer than 2.</summary>
    public bool Align(int axis, AlignTo edge, bool is3D)
    {
        if (!Begin(is3D, 2, out var lo, out var hi)) return false;
        var n = lo.Length;
        var min = float.MaxValue;
        var max = float.MinValue;
        for (var i = 0; i < n; i++)
        {
            min = MathF.Min(min, SelectionTransform.Get(lo[i], axis));
            max = MathF.Max(max, SelectionTransform.Get(hi[i], axis));
        }
        var target = edge switch { AlignTo.Min => min, AlignTo.Max => max, _ => (min + max) * 0.5f };
        var deltas = new Vector3[n];
        for (var i = 0; i < n; i++)
        {
            var a = SelectionTransform.Get(lo[i], axis);
            var b = SelectionTransform.Get(hi[i], axis);
            var current = edge switch { AlignTo.Min => a, AlignTo.Max => b, _ => (a + b) * 0.5f };
            deltas[i] = SelectionTransform.With(Vector3.Zero, axis, target - current);
        }
        gizmo.Transform.TranslateEach(deltas, null);
        return true;
    }

    /// <summary>Spaces the selection's centres evenly on <paramref name="axis"/>, the outermost two staying. False if fewer than 3.</summary>
    public bool Distribute(int axis, bool is3D)
    {
        if (!Begin(is3D, 3, out var lo, out var hi)) return false;
        var n = lo.Length;
        var centres = new float[n];
        var order = new int[n];
        for (var i = 0; i < n; i++)
        {
            centres[i] = (SelectionTransform.Get(lo[i], axis) + SelectionTransform.Get(hi[i], axis)) * 0.5f;
            order[i] = i;
        }
        Array.Sort((float[])centres.Clone(), order);
        var first = centres[order[0]];
        var last = centres[order[^1]];
        var deltas = new Vector3[n];
        for (var k = 0; k < n; k++)
        {
            var i = order[k];
            deltas[i] = SelectionTransform.With(Vector3.Zero, axis, first + (last - first) * k / (n - 1) - centres[i]);
        }
        gizmo.Transform.TranslateEach(deltas, null);
        return true;
    }

    /// <summary>Starts a transform on the root-most selection and measures each entity's world bounds, by begin order.</summary>
    private bool Begin(bool is3D, int atLeast, out Vector3[] lo, out Vector3[] hi)
    {
        lo = hi = [];
        state.RootMost(_roots, labels);
        if (!gizmo.Resolve(_roots, state.Selected, is3D, out var reference, out var pivot) || gizmo.Targets.Count < atLeast) return false;
        var transform = gizmo.Transform;
        transform.Begin(gizmo.Targets, reference, is3D, pivot);
        if (transform.Count < atLeast) return false;
        lo = new Vector3[transform.Count];
        hi = new Vector3[transform.Count];
        for (var i = 0; i < transform.Count; i++)
        {
            var p = transform.StartPosition(i);
            lo[i] = hi[i] = p;
            if (is3D || !picking.Shape2D(transform.EntityAt(i), out var shape)) continue;
            if (shape.Radius > 0)
            {
                var c = new Vector3(shape.Center, 0);
                lo[i] = c - new Vector3(shape.Radius, shape.Radius, 0);
                hi[i] = c + new Vector3(shape.Radius, shape.Radius, 0);
                continue;
            }
            var min = new Vector2(float.MaxValue);
            var max = new Vector2(float.MinValue);
            for (var k = 0; k < 4; k++)
            {
                var corner = shape.Corner(k);
                min = Vector2.Min(min, corner);
                max = Vector2.Max(max, corner);
            }
            lo[i] = new Vector3(min, 0);
            hi[i] = new Vector3(max, 0);
        }
        return true;
    }
}

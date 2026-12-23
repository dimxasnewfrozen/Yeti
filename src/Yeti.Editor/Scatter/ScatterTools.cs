using System.Numerics;
using ImGuiNET;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Scatter;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Yeti.Editor.Scatter;

/// <summary>
/// The scatter brush: paints and erases the instances of the selected entity's <see cref="ScatterRenderer"/> onto
/// any surface <see cref="EditorSurfaces"/> hits (meshes, and terrain through a raycast hook). Built on the public
/// extension API: a panel (Window &gt; Scatter: prototypes, brush settings, Save), a viewport gizmo (the brush outline and
/// painting) and an update hook (shortcuts from <see cref="ScatterEditorConfig"/>, viewport capture). Every stroke is
/// one undo step; Save, or saving the scene, writes the <c>.scatter</c> file.
/// </summary>
internal sealed class ScatterTools : IEditorGizmo, IEditorPanel
{
    private static readonly string[] Tools = ["Select", "Paint", "Erase"];

    private readonly App _app;
    private readonly ScatterEditorConfig _config;
    private readonly EditorExtensions _extensions;
    private readonly EditorSurfaces _surfaces;
    private readonly AssetServer _assets;
    internal readonly ScatterBrush Brush = new();
    private readonly HashSet<int> _unsaved = [];
    private readonly TerrainQueries? _terrains;
    private EditorState? _state;
    private Entity _strokeEntity;

    /// <summary>The terrain layer nothing is placed on (a path), or -1 for none.</summary>
    internal int KeepOff = -1;
    private Vector3 _lastDab;
    private string _newPath = "scatter/new.scatter";

    // The probe's frame for the current dab: the field's world matrix and its inverse, and the vertical range.
    private Matrix4x4 _field, _inverse;
    private float _probeTop;
    private readonly ScatterSurfaceProbe _probe;

    private ScatterTools(App app, ScatterEditorConfig config, EditorSurfaces surfaces, EditorExtensions extensions)
    {
        _extensions = extensions;
        _app = app;
        _config = config;
        _surfaces = surfaces;
        _assets = app.Resources.Get<AssetServer>();
        _terrains = app.Resources.TryGet<TerrainQueries>(out var terrains) ? terrains : null;
        _probe = Probe;
    }

    /// <summary>Adds the scatter tools and the <see cref="EditorSurfaces"/> resource. Called by <see cref="EditorPlugin"/>.</summary>
    internal static void Install(App app, EditorExtensions extensions, ScatterEditorConfig config)
    {
        if (!app.Resources.TryGet<Meshes>(out _)) return; // no client rendering: nothing to paint on
        app.OnStartup(a =>
        {
            var surfaces = a.Resources.GetOrInsert(() => new EditorSurfaces(a));
            var tools = new ScatterTools(a, config, surfaces, extensions);
            extensions.AddPanel(tools, EditorDock.Right, open: false);
            extensions.AddGizmo(tools);
            extensions.AddUpdate(tools.Update);
            a.Resources.Insert(tools); // the terrain tools move what stands on the ground through it
        });
    }

    /// <inheritdoc />
    public string Title => "Scatter";

    /// <summary>The selected entity, if it has an editable <see cref="ScatterRenderer"/>.</summary>
    internal static Entity Target(EditorContext ctx)
    {
        var e = ctx.State.Selected;
        return e.IsAlive && e.Has<ScatterRenderer>() && !ctx.IsReadOnly(e) ? e : default;
    }

    /// <summary>From the first use on, the sets are saved with the scene, as terrains are.</summary>
    private void Attach(EditorContext ctx)
    {
        if (_state != null) return;
        _state = ctx.State;
        _state.SceneSaving += _ => SaveAll(ctx);
    }

    private void Update(EditorContext ctx)
    {
        Attach(ctx);
        var target = Target(ctx);
        if (Brush.Stroking && (!ImGui.IsMouseDown(ImGuiMouseButton.Left) || target != _strokeEntity || !ctx.IsEditView)) EndStroke(ctx);
        if (!ctx.IsEditView || !target.IsAlive || !ctx.Viewport.Is3D) return;
        if (!ImGui.GetIO().WantTextInput)
        {
            if (_config.Paint.PressedOnce()) Brush.Tool = ScatterTool.Paint;
            else if (_config.Erase.PressedOnce()) Brush.Tool = ScatterTool.Erase;
            else if (_config.Select.PressedOnce()) Brush.Tool = ScatterTool.Select;
            else if (_config.Smaller.PressedOnce()) Brush.Settings.Radius = MathF.Max(0.25f, Brush.Settings.Radius / _config.RadiusStep);
            else if (_config.Larger.PressedOnce()) Brush.Settings.Radius = MathF.Min(500f, Brush.Settings.Radius * _config.RadiusStep);
        }
        if (Brush.Tool != ScatterTool.Select) ctx.CaptureViewport = true;
    }

    // ---------------------------------------------------------------- viewport

    /// <inheritdoc />
    public void Draw(EditorContext ctx)
    {
        var target = Target(ctx);
        if (!ctx.IsEditView || !target.IsAlive || !ctx.Viewport.Is3D || Brush.Tool == ScatterTool.Select) return;
        var view = ctx.Viewport;
        var (origin, direction) = view.ScreenRay(ctx.Gui.MousePosition);
        if (!_surfaces.Raycast(origin, direction, _config.MaxRayDistance, out var hit, out _)) return;
        var color = Brush.Tool == ScatterTool.Erase ? _config.EraseColor : _config.PaintColor;
        DrawRing(ctx, hit, Brush.Settings.Radius, color);

        ref readonly var renderer = ref target.Get<ScatterRenderer>();
        if (!renderer.Data.TryGet(_assets, out var data)) return;
        Brush.Fit(renderer.Prototypes?.Length ?? 0);
        _field = target.TryGet<WorldMatrix>(out var wm) ? wm.Value : Matrix4x4.Identity;
        if (!Matrix4x4.Invert(_field, out _inverse)) return;
        var local = Vector3.Transform(hit, _inverse);
        if (view.Hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            Brush.BeginStroke(renderer.Data.Id);
            _strokeEntity = target;
            Dab(data, local);
        }
        else if (Brush.Stroking && Vector3.Distance(local, _lastDab) >= Brush.Settings.Radius * _config.DabSpacing)
            Dab(data, local);
    }

    private void Dab(ScatterData data, Vector3 local)
    {
        _lastDab = local;
        if (Brush.Tool == ScatterTool.Erase) Brush.Erase(data, local);
        else
        {
            _probeTop = local.Y + _config.ProbeHeight;
            Brush.Paint(data, local, _probe);
        }
    }

    /// <summary>The surface under a local XZ point: a ray down through the field's frame.</summary>
    private bool Probe(Vector2 xz, out Vector3 point, out Vector3 normal)
    {
        point = normal = default;
        var origin = Vector3.Transform(new Vector3(xz.X, _probeTop, xz.Y), _field);
        var down = Vector3.TransformNormal(-Vector3.UnitY, _field);
        if (!_surfaces.Raycast(origin, down, down.Length() * _config.ProbeHeight * 2f, out var hit, out var n)) return false;
        if (KeepOff >= 0 && LayerWeight(hit, KeepOff) > _config.KeepOffWeight) return false;
        point = Vector3.Transform(hit, _inverse);
        normal = Vector3.TransformNormal(n, _inverse);
        return true;
    }

    private void EndStroke(EditorContext ctx)
    {
        var command = Brush.EndStroke(ctx.UndoStack, _assets, MarkUnsaved);
        _strokeEntity = default;
        if (command == null) return;
        MarkUnsaved(command.AssetId);
        ctx.SetStatus(command.Added.Count > 0
            ? $"Scattered {command.Added.Count} instances" + (command.Removed.Count > 0 ? $", erased {command.Removed.Count}" : "")
            : $"Erased {command.Removed.Count} instances");
    }

    /// <summary>How much of a terrain's layer is painted at a world point, 0 to 1; 0 where there is no terrain.</summary>
    private float LayerWeight(Vector3 at, int layer)
    {
        if (_terrains == null || !_terrains.SampleHeight(at, out _, out var terrain) || !_terrains.TryGetData(terrain, out var data) || layer >= data.Layers.Length) return 0f;
        var local = at - Terrain.GetOrigin(terrain);
        var x = Math.Clamp((int)MathF.Round(local.X / data.Size.X * (data.SplatWidth - 1)), 0, data.SplatWidth - 1);
        var z = Math.Clamp((int)MathF.Round(local.Z / data.Size.Y * (data.SplatDepth - 1)), 0, data.SplatDepth - 1);
        return data.GetWeight(x, z, layer) / 255f;
    }

    /// <summary>Scatters over every terrain at once with the brush's rules, as one stroke: dabs on a grid that cover it evenly.</summary>
    internal void FillTerrains(EditorContext ctx, Entity target, ScatterData data, int asset)
    {
        Attach(ctx);
        _field = target.TryGet<WorldMatrix>(out var wm) ? wm.Value : Matrix4x4.Identity;
        if (!Matrix4x4.Invert(_field, out _inverse)) return;
        var settings = Brush.Settings;
        if (!(settings.Density > 0f)) return;
        // Dabs of one instance each, whatever the brush: a dab fills up to its density, so a large one would crowd what little
        // room the rules leave in it, such as beside a path. Dense sets get dabs of a meter.
        Brush.Settings.Radius = MathF.Max(1f, MathF.Sqrt(1f / (MathF.PI * settings.Density)));
        var step = Brush.Settings.Radius * MathF.Sqrt(MathF.PI); // squares as large as the dabs
        Brush.BeginStroke(asset);
        foreach (var chunk in ctx.App.World.Query<Terrain>().Chunks)
            foreach (var entity in chunk.Entities)
            {
                if (_terrains == null || !_terrains.TryGetData(entity, out var ground)) continue;
                var corner = Terrain.GetOrigin(entity);
                for (var z = step * 0.5f; z < ground.Size.Y; z += step)
                    for (var x = step * 0.5f; x < ground.Size.X; x += step)
                    {
                        var center = Vector3.Transform(corner + new Vector3(x, ground.SampleHeight(x, z), z), _inverse);
                        _probeTop = center.Y + _config.ProbeHeight;
                        Brush.Paint(data, center, _probe);
                    }
            }
        Brush.Settings = settings;
        EndStroke(ctx);
    }

    /// <summary>Notes how high the ground is under everything that is scattered on <paramref name="terrain"/>, before it changes; null when nothing is.</summary>
    internal ScatterGround? CaptureGround(Entity terrain, TerrainData ground)
    {
        var captured = new ScatterGround { Corner = Terrain.GetOrigin(terrain) };
        foreach (var chunk in _app.World.Query<ScatterRenderer>().Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var set = chunk.Span1[i].Data;
                if (!set.TryGet(_assets, out var data) || data.Count == 0 || captured.Sets.Exists(s => s.Asset == set.Id)) continue;
                var field = chunk.Entities[i].ComputeWorldMatrix();
                if (!Matrix4x4.Invert(field, out _)) continue;
                var items = new List<(ScatterInstance, float)>();
                foreach (var part in data.Chunks)
                    foreach (ref readonly var item in part.Instances)
                    {
                        var at = Vector3.Transform(item.Position, field) - captured.Corner;
                        if (at.X >= 0f && at.Z >= 0f && at.X <= ground.Size.X && at.Z <= ground.Size.Y) items.Add((item, ground.SampleHeight(at.X, at.Z)));
                    }
                if (items.Count > 0) captured.Sets.Add((set.Id, field, items));
            }
        return captured.Sets.Count > 0 ? captured : null;
    }

    /// <summary>Raises or lowers what was captured with the ground under it, as undoable edits.</summary>
    internal void FollowGround(EditorContext ctx, ScatterGround before, TerrainData ground)
    {
        Attach(ctx);
        foreach (var (asset, field, items) in before.Sets)
        {
            if (!_assets.TryGet<ScatterData>(asset, out var data) || data == null || !Matrix4x4.Invert(field, out var inverse)) continue;
            List<ScatterInstance> added = [], removed = [];
            foreach (var (item, height) in items)
            {
                var world = Vector3.Transform(item.Position, field);
                var moved = ground.SampleHeight(world.X - before.Corner.X, world.Z - before.Corner.Z) - height;
                if (MathF.Abs(moved) < 1e-3f || !data.Remove(item)) continue;
                removed.Add(item);
                added.Add(item with { Position = Vector3.Transform(world + new Vector3(0, moved, 0), inverse) });
            }
            if (added.Count == 0) continue;
            data.AddRange(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(added));
            ctx.State.Undo.Execute(new ScatterStrokeCommand(_assets, asset, [.. added], [.. removed], MarkUnsaved));
            MarkUnsaved(asset);
        }
    }

    private void MarkUnsaved(int id)
    {
        _unsaved.Add(id);
        _state?.MarkDirty(); // saving the scene saves it
    }

    private static void DrawRing(EditorContext ctx, Vector3 center, float radius, Color color)
    {
        const int segments = 48;
        var view = ctx.Viewport;
        var have = view.TryWorldToScreen(center + new Vector3(radius, 0, 0), out var previous);
        for (var i = 1; i <= segments; i++)
        {
            var a = MathF.Tau * i / segments;
            var ok = view.TryWorldToScreen(center + new Vector3(MathF.Cos(a) * radius, 0, MathF.Sin(a) * radius), out var p);
            if (ok && have) ctx.Gui.DrawLine(previous, p, color, 2f);
            (previous, have) = (p, ok);
        }
        if (view.TryWorldToScreen(center, out var c)) ctx.Gui.DrawCircleFilled(c, 3f, color);
    }

    // ---------------------------------------------------------------- panel

    /// <inheritdoc />
    void IEditorPanel.Draw(EditorContext ctx)
    {
        var gui = ctx.Gui;
        var target = Target(ctx);
        if (!target.IsAlive)
        {
            gui.LabelWrapped("Trees, rocks and other things there are many of. Select a scatter set to paint it, or make a new one:");
            gui.TextField("File", ref _newPath);
            if (gui.Button("Create Scatter Set")) Create(ctx);
            return;
        }
        ref readonly var renderer = ref target.Get<ScatterRenderer>();
        var prototypes = renderer.Prototypes ?? [];
        Brush.Fit(prototypes.Length);
        var path = _assets.GetPath(renderer.Data.Id);
        if (!renderer.Data.TryGet(_assets, out var data))
        {
            gui.LabelDim(renderer.Data.IsValid ? $"Loading {path}..." : "The ScatterRenderer has no data: set its Data to a .scatter file.");
            return;
        }
        gui.LabelDim($"{Path.GetFileName(path)}: {data.Count} placed");
        gui.Tooltip($"{path}, in {data.Chunks.Count} chunks of {data.ChunkSize:0.#} m");
        var unsaved = _unsaved.Contains(renderer.Data.Id);
        gui.BeginDisabled(!unsaved || path == null);
        if (gui.Button(unsaved ? "Save set*" : "Save set")) Save(ctx, renderer.Data.Id, data, path!);
        gui.EndDisabled();
        gui.Tooltip("Writes the .scatter file. Saving the scene saves every edited set too.");

        if (gui.CollapsingHeader("Models"))
        {
            if (prototypes.Length == 0) gui.LabelWrapped("None yet. Add the models to scatter: trees in one set, rocks in another, or both in one.");
            for (var i = 0; i < prototypes.Length; i++)
            {
                gui.PushId(i);
                gui.Checkbox(prototypes[i].Name is { Length: > 0 } name ? name : $"Prototype {i}", ref Brush.Enabled[i]);
                gui.SameLine();
                gui.SetNextWidth(80);
                var weight = Brush.Weights[i];
                if (gui.FloatField("Weight", ref weight, 0.05f, 0f, 100f)) Brush.Weights[i] = MathF.Max(0, weight);
                gui.PopId();
            }
            if (gui.FileButton(Icons.Add + " Add Model...", [.. _assets.ExtensionsOf(typeof(ModelAsset))]) is { } model) AddModel(ctx, target, model);
            gui.Tooltip("Adds a model from the project (or drop one here). Its levels of detail are set up when its parts are named _LOD0, _LOD1 and so on.\nThe rest of its settings are in the Inspector, under Scatter Renderer.");
            gui.Checkbox("Erase checked only", ref Brush.EraseCheckedOnly);
            if (_extensions.MakeScatterSolid is { } solidify && prototypes.Length > 0)
            {
                if (gui.Button("Make Solid")) solidify(ctx, target);
                gui.Tooltip("Gives every model a shape to bump into, made from the model: a post for a tree's trunk, a ball or a box for the rest.\nThey are the Scatter Colliders in the Inspector, to change by hand. Click again after adding a model.");
            }
        }
        if (gui.CollapsingHeader("Brush"))
        {
            var tool = (int)Brush.Tool;
            if (gui.Combo("Tool", ref tool, Tools)) Brush.Tool = (ScatterTool)tool;
            gui.Tooltip($"Shortcuts: {_config.Paint} paint, {_config.Erase} erase, {_config.Select} select; {_config.Smaller}/{_config.Larger} size.");
            gui.Fields(ref Brush.Settings, 7101);
            DrawKeepOff(ctx);
            var none = Brush.Choices().IsEmpty;
            gui.BeginDisabled(none);
            if (gui.Button("Fill the Terrain")) FillTerrains(ctx, target, data, renderer.Data.Id);
            gui.EndDisabled();
            gui.Tooltip("Scatters the checked models over the whole terrain with these rules (all but the radius). One undo step.");
        }
    }

    /// <summary>The layer of the terrain that stays free: a drop-down of the first terrain's layers.</summary>
    private void DrawKeepOff(EditorContext ctx)
    {
        var layers = Array.Empty<TerrainLayer>();
        foreach (var chunk in ctx.App.World.Query<Terrain>().Chunks)
            foreach (var entity in chunk.Entities)
                if (layers.Length == 0 && _terrains != null && _terrains.TryGetData(entity, out var ground)) layers = ground.Layers;
        if (layers.Length < 2) return;
        if (_layerNames.Length != layers.Length + 1 || !_layersNamed.AsSpan().SequenceEqual(layers))
        {
            _layersNamed = [.. layers];
            _layerNames = ["None", .. layers.Select(static (l, i) => l.Texture is { Length: > 0 } t ? $"{i}: {Path.GetFileNameWithoutExtension(t)}" : $"{i}: (no texture)")];
        }
        var choice = KeepOff < layers.Length ? KeepOff + 1 : 0;
        if (ctx.Gui.Combo("Keep off layer", ref choice, _layerNames)) KeepOff = choice - 1;
        ctx.Gui.Tooltip("Leaves the ground free where this layer is painted, such as a path.");
    }

    private TerrainLayer[] _layersNamed = [];
    private string[] _layerNames = [];

    /// <summary>Adds a model to what the selected set draws, with its levels of detail.</summary>
    private void AddModel(EditorContext ctx, Entity target, string path)
    {
        var models = _app.Resources.Get<Models>();
        try
        {
            var model = models.Load(path);
            var levels = models.TryGet(model.Id, out var asset) ? asset.MaxLod + 1 : 1;
            var renderer = target.Get<ScatterRenderer>();
            renderer.Prototypes = [.. renderer.Prototypes ?? [], Prototype(model, Path.GetFileNameWithoutExtension(path), levels)];
            ctx.SetComponent(target, renderer);
            ctx.SetStatus($"Added {path}" + (levels > 1 ? $" with {levels} levels of detail" : ""));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException or InvalidOperationException)
        {
            ctx.SetStatus($"Couldn't add {path}: {e.Message}");
        }
    }

    /// <summary>
    /// A prototype for a model. One with levels of detail gets them all, each until it is half as large on screen as the one
    /// before, and a picture of itself beyond the last; one without is drawn as it is.
    /// </summary>
    internal static ScatterPrototype Prototype(Model model, string name, int levels)
    {
        var prototype = ScatterPrototype.ForModel(model, name);
        if (levels < 2) return prototype;
        ref var lod = ref prototype.Lod;
        lod.Level0 = new LodLevel(model, 0.24f);
        lod.Level1 = new LodLevel(model, 0.12f);
        if (levels > 2) lod.Level2 = new LodLevel(model, 0.06f);
        if (levels > 3) lod.Level3 = new LodLevel(model, 0.03f);
        lod.Impostor = true;
        lod.FadeBand = 0.15f;
        lod.Shadows = LodShadows.OneCoarser;
        return prototype;
    }

    /// <summary>Writes every set painted since its last save.</summary>
    internal void SaveAll(EditorContext ctx)
    {
        foreach (var id in _unsaved.ToArray())
            if (_assets.GetPath(id) is { } path && _assets.TryGet<ScatterData>(id, out var data) && data != null) Save(ctx, id, data, path);
            else _unsaved.Remove(id);
    }

    private void Save(EditorContext ctx, int id, ScatterData data, string path)
    {
        try
        {
            data.Save(path);
            _unsaved.Remove(id);
            ctx.SetStatus($"Saved {Path.GetFileName(path)}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ctx.SetStatus("Save failed: " + e.Message);
        }
    }

    private void Create(EditorContext ctx)
    {
        try
        {
            var path = _newPath.EndsWith(ScatterData.Extension, StringComparison.OrdinalIgnoreCase) ? _newPath : _newPath + ScatterData.Extension;
            var full = Path.GetFullPath(path, _assets.Root);
            if (!File.Exists(full)) new ScatterData().Save(full);
            var handle = ScatterAsset.LoadNow(_assets, full);
            var e = _app.World.CreateEntity(new Transform3D(), new Name(Path.GetFileNameWithoutExtension(path)),
                new ScatterRenderer(handle));
            Tiles.TileEditor.MarkAuthored(e);
            ctx.RecordCreated(e);
            ctx.State.Selected = e;
            ctx.SetStatus($"Created a scatter set ({path}): add the models to scatter");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException or ArgumentException)
        {
            ctx.SetStatus("Create Scatter Set failed: " + ex.Message);
        }
    }
}

/// <summary>What stood on a terrain before it was sculpted: each scatter set's instances with the height of the ground under them.</summary>
internal sealed class ScatterGround
{
    public Vector3 Corner { get; init; }
    public List<(int Asset, Matrix4x4 Field, List<(ScatterInstance Item, float Height)> Items)> Sets { get; } = [];
}

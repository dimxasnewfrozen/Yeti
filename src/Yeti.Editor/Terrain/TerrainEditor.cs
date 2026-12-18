using System.Numerics;
using ImGuiNET;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Input;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Yeti.Editor.TerrainTools;

/// <summary>The terrain tools.</summary>
internal enum TerrainTool { Select, Raise, Lower, Smooth, Flatten, SetHeight, Paint }

/// <summary>
/// The terrain editor (M18): sculpts and paints the selected entity's <see cref="Terrain"/> with circular brushes, on the
/// public extension API like the tile tools: a panel (create, brushes, layers, heightmap import/export, save), a viewport
/// gizmo (the brush on the surface; strokes), an update hook (shortcuts, viewport capture) and a menu item. Each stroke is
/// one undo step (<see cref="TerrainEditCommand"/>). Terrain files are saved with the scene, or with the panel's Save.
/// </summary>
internal sealed class TerrainEditor : IEditorPanel, IEditorGizmo
{
    public const string WindowTitle = "Terrain";

    private static readonly string[] Resolutions = ["129", "257", "513", "1025"];
    private static readonly string[] ChunkSizes = ["16", "32", "64"];
    private static readonly string[] Tools = ["Select", "Raise", "Lower", "Smooth", "Flatten", "Set height", "Paint"];

    private readonly App _app;
    private readonly TerrainEditorConfig _config;
    private readonly HashSet<int> _unsaved = [];
    private EditorState? _state;

    internal TerrainTool Tool = TerrainTool.Select;
    internal TerrainBrush Brush;
    internal float Strength = 0.5f;
    internal float TargetHeight = 10f;
    internal int PaintLayer;
    internal float MinSlope, MaxSlope = 90f;

    // The stroke in progress.
    private TerrainStroke? _stroke;
    private Entity _strokeEntity;
    private float _flattenHeight;

    // Create dialog.
    private bool _showCreate;
    private float _createSize;
    private int _createResolution = 1, _createChunk = 1;
    private float _createHeight;
    private string _createName = "terrain";
    private string _pngPath = "heightmap.png";
    private string _status = "";

    private TerrainEditor(App app, TerrainEditorConfig config)
    {
        _app = app;
        _config = config;
        Brush = new TerrainBrush(config.BrushRadius);
        _createSize = config.DefaultSize;
        _createHeight = config.DefaultHeightScale;
        _createResolution = Math.Max(0, Array.IndexOf(Resolutions, config.DefaultResolution.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        _createChunk = Math.Max(0, Array.IndexOf(ChunkSizes, config.DefaultChunkSize.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    /// <summary>Adds the terrain tools to the editor. Called by <see cref="EditorPlugin"/>.</summary>
    internal static void Install(App app, EditorExtensions extensions, TerrainEditorConfig config)
    {
        var editor = new TerrainEditor(app, config);
        extensions.AddPanel(editor, EditorDock.Right);
        extensions.AddGizmo(editor);
        extensions.AddUpdate(editor.Update);
        extensions.AddMenuItem("Terrain/Create Terrain...", ctx => editor.ShowCreate(ctx));
        extensions.AddMenuItem("Terrain/Save Terrains", ctx => editor.SaveAll(ctx));
    }

    public string Title => WindowTitle;

    private AssetServer Assets => _app.Resources.Get<AssetServer>();

    /// <summary>The selected entity, if it has an editable terrain whose data is loaded.</summary>
    internal static Entity Target(EditorContext ctx, out TerrainData data)
    {
        data = null!;
        var e = ctx.State.Selected;
        if (!e.IsAlive || ctx.IsReadOnly(e) || !e.TryGet<Terrain>(out var t)) return default;
        return t.Data.TryGet(ctx.App.Resources.Get<AssetServer>(), out data) ? e : default;
    }

    internal void ShowCreate(EditorContext ctx)
    {
        _showCreate = true;
        ctx.Gui.FocusWindow(WindowTitle);
    }

    // ---------------------------------------------------------------- per frame

    private void Update(EditorContext ctx)
    {
        if (_state == null)
        {
            _state = ctx.State;
            _state.SceneSaving += _ => SaveAll(ctx); // terrain files are saved with the scene
        }
        var target = Target(ctx, out _);
        if (_stroke != null && (!ImGui.IsMouseDown(ImGuiMouseButton.Left) || target != _strokeEntity || !ctx.IsEditView))
            EndStroke(ctx);
        if (!ctx.IsEditView || !target.IsAlive || !ctx.Viewport.Is3D) return;

        if (!ImGui.GetIO().WantTextInput)
        {
            if (Pressed(_config.Raise)) Tool = TerrainTool.Raise;
            else if (Pressed(_config.Lower)) Tool = TerrainTool.Lower;
            else if (Pressed(_config.Smooth)) Tool = TerrainTool.Smooth;
            else if (Pressed(_config.Flatten)) Tool = TerrainTool.Flatten;
            else if (Pressed(_config.SetHeight)) Tool = TerrainTool.SetHeight;
            else if (Pressed(_config.Paint)) Tool = TerrainTool.Paint;
            else if (Pressed(_config.Select)) Tool = TerrainTool.Select;
            if (Pressed(_config.SmallerBrush)) Brush.Radius = MathF.Max(0.25f, Brush.Radius / _config.BrushResizeFactor);
            if (Pressed(_config.LargerBrush)) Brush.Radius = MathF.Min(_config.MaxBrushRadius, Brush.Radius * _config.BrushResizeFactor);
        }
        if (Tool != TerrainTool.Select) ctx.CaptureViewport = true;
    }

    void IEditorPanel.Draw(EditorContext ctx) => DrawPanel(ctx);

    void IEditorGizmo.Draw(EditorContext ctx) => DrawGizmo(ctx);

    private void DrawGizmo(EditorContext ctx)
    {
        if (Tool == TerrainTool.Select || !ctx.IsEditView || !ctx.Viewport.Is3D) return;
        var target = Target(ctx, out var data);
        if (!target.IsAlive) return;
        var corner = Terrain.GetOrigin(target);
        var view = ctx.Viewport;
        var (origin, direction) = view.ScreenRay(ctx.Gui.MousePosition);
        if (!data.Raycast(origin - corner, direction, 1e5f, out var hit)) return;
        var center = new Vector2(hit.Point.X, hit.Point.Z);
        DrawCircle(ctx, data, corner, center, Brush.Radius, _config.Brush);
        var inner = Brush.Radius * (1f - Math.Clamp(Brush.Falloff, 0f, 1f));
        if (inner > 0.05f) DrawCircle(ctx, data, corner, center, inner, _config.BrushInner);

        if (!view.Hovered && _stroke == null) return;
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && view.Hovered)
        {
            _stroke = new TerrainStroke(target.Get<Terrain>().Data.Id, Tools[(int)Tool]);
            _strokeEntity = target;
            _flattenHeight = data.SampleHeight(center.X, center.Y);
        }
        if (_stroke == null || !ImGui.IsMouseDown(ImGuiMouseButton.Left)) return;
        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.1f);
        Apply(data, _stroke, Tool, center, Brush, Strength, dt, _flattenHeight, TargetHeight, PaintLayer, MinSlope, MaxSlope, _config);
        _unsaved.Add(_stroke.AssetId);
    }

    /// <summary>One frame of a brush: snapshot the chunks it may touch, then sculpt or paint.</summary>
    internal static TerrainRect Apply(TerrainData data, TerrainStroke stroke, TerrainTool tool, Vector2 center, in TerrainBrush brush, float strength,
        float dt, float flattenHeight, float targetHeight, int layer, float minSlope, float maxSlope, TerrainEditorConfig config)
    {
        var r = brush.Radius;
        stroke.Touch(data, center.X - r - data.CellSize.X, center.Y - r - data.CellSize.Y, center.X + r + data.CellSize.X, center.Y + r + data.CellSize.Y);
        var blend = 1f - MathF.Exp(-strength * config.BlendRate * dt);
        return tool switch
        {
            TerrainTool.Raise => TerrainBrushes.Sculpt(data, center, brush, TerrainSculpt.Raise, strength * config.SculptSpeed * dt),
            TerrainTool.Lower => TerrainBrushes.Sculpt(data, center, brush, TerrainSculpt.Lower, strength * config.SculptSpeed * dt),
            TerrainTool.Smooth => TerrainBrushes.Sculpt(data, center, brush, TerrainSculpt.Smooth, blend),
            TerrainTool.Flatten => TerrainBrushes.Sculpt(data, center, brush, TerrainSculpt.Flatten, blend, flattenHeight),
            TerrainTool.SetHeight => TerrainBrushes.Sculpt(data, center, brush, TerrainSculpt.SetHeight, blend, targetHeight),
            TerrainTool.Paint => TerrainBrushes.Paint(data, center, brush, layer, blend, minSlope, maxSlope),
            _ => TerrainRect.Empty,
        };
    }

    private void EndStroke(EditorContext ctx)
    {
        var stroke = _stroke!;
        _stroke = null;
        if (stroke.IsEmpty || !Assets.TryGet<TerrainData>(stroke.AssetId, out var data)) return;
        Record(ctx, stroke.Finish(Assets, data, MarkUnsaved));
    }

    private void Record(EditorContext ctx, TerrainEditCommand command)
    {
        ctx.State.Undo.Execute(command);
        _unsaved.Add(command.AssetId);
    }

    private static void DrawCircle(EditorContext ctx, TerrainData data, Vector3 corner, Vector2 center, float radius, Color color)
    {
        var view = ctx.Viewport;
        var segments = Math.Max(8, 48);
        var lift = 0.05f;
        Vector2 previous = default;
        var hasPrevious = false;
        for (var i = 0; i <= segments; i++)
        {
            var a = i * MathF.Tau / segments;
            var p = center + new Vector2(MathF.Cos(a), MathF.Sin(a)) * radius;
            var world = corner + new Vector3(p.X, data.SampleHeight(p.X, p.Y) + lift, p.Y);
            if (!view.TryWorldToScreen(world, out var screen))
            {
                hasPrevious = false;
                continue;
            }
            if (hasPrevious) ctx.Gui.DrawLine(previous, screen, color, 2f);
            previous = screen;
            hasPrevious = true;
        }
    }

    // ---------------------------------------------------------------- panel

    private void DrawPanel(EditorContext ctx)
    {
        var gui = ctx.Gui;
        if (gui.Button("Create Terrain...")) _showCreate = !_showCreate;
        if (_showCreate) DrawCreate(ctx);
        gui.Separator();

        var target = Target(ctx, out var data);
        if (!target.IsAlive)
        {
            gui.LabelWrapped("Select an entity with a Terrain (whose data has loaded) to sculpt and paint it, or create one.");
            return;
        }
        var id = target.Get<Terrain>().Data.Id;
        var path = Assets.GetPath(id) ?? "";
        gui.LabelDim($"{Path.GetFileName(path)}: {data.SamplesX}x{data.SamplesZ} samples, {data.Size.X:0.#} x {data.Size.Y:0.#} m, {data.ChunksX * data.ChunksZ} chunks");
        var unsaved = _unsaved.Contains(id);
        gui.BeginDisabled(!unsaved || AssetServer.IsVirtualPath(path));
        if (gui.Button(unsaved ? "Save terrain*" : "Save terrain")) Save(ctx, id);
        gui.EndDisabled();
        gui.Tooltip("Writes the .terrain file. Saving the scene saves every edited terrain too.");

        if (gui.CollapsingHeader("Brush"))
        {
            var tool = (int)Tool;
            if (gui.Combo("Tool", ref tool, Tools)) Tool = (TerrainTool)tool;
            gui.Tooltip($"Shortcuts: {_config.Raise} raise, {_config.Lower} lower, {_config.Smooth} smooth, {_config.Flatten} flatten, {_config.SetHeight} set height, {_config.Paint} paint, {_config.Select} select; {_config.SmallerBrush}/{_config.LargerBrush} size.");
            gui.FloatField("Size (radius m)", ref Brush.Radius, 0.1f, 0.25f, _config.MaxBrushRadius);
            gui.SliderField("Strength", ref Strength, 0.01f, 1f);
            gui.SliderField("Falloff", ref Brush.Falloff, 0f, 1f);
            if (Tool == TerrainTool.SetHeight) gui.FloatField("Target height (m)", ref TargetHeight, 0.1f, 0f, data.HeightScale);
            if (Tool == TerrainTool.Paint)
            {
                gui.SliderField("Min slope", ref MinSlope, 0f, 90f);
                gui.SliderField("Max slope", ref MaxSlope, 0f, 90f);
            }
        }

        if (gui.CollapsingHeader("Layers"))
        {
            var layers = data.Layers;
            var changed = false;
            for (var i = 0; i < layers.Length; i++)
            {
                gui.PushId(i);
                ref var l = ref layers[i];
                if (gui.Selectable($"{i}: {(l.Texture.Length > 0 ? Path.GetFileName(l.Texture) : "(no texture)")}", PaintLayer == i))
                {
                    PaintLayer = i;
                    Tool = TerrainTool.Paint;
                }
                if (PaintLayer == i)
                {
                    gui.Indent();
                    changed |= gui.TextField("Texture", ref l.Texture);
                    changed |= gui.TextField("Normal map", ref l.NormalMap);
                    changed |= gui.FloatField("Tiling (m)", ref l.Tiling, 0.05f, 0.1f, 1000f);
                    changed |= gui.ColorField("Tint", ref l.Tint);
                    changed |= gui.Checkbox("Triplanar", ref l.Triplanar);
                    if (gui.SmallButton("Remove layer"))
                    {
                        var list = layers.ToList();
                        list.RemoveAt(i);
                        data.Layers = [.. list];
                        PaintLayer = Math.Max(0, PaintLayer - 1);
                        _unsaved.Add(id);
                        gui.Unindent();
                        gui.PopId();
                        break;
                    }
                    gui.Unindent();
                }
                gui.PopId();
            }
            gui.BeginDisabled(data.Layers.Length >= TerrainData.MaxLayers);
            if (gui.Button("+ Add layer"))
            {
                data.Layers = [.. data.Layers, new TerrainLayer()];
                PaintLayer = data.Layers.Length - 1;
                _unsaved.Add(id);
            }
            gui.EndDisabled();
            var sharp = data.BlendSharpness;
            if (gui.SliderField("Height blend", ref sharp, 0f, 1f))
            {
                data.BlendSharpness = sharp;
                changed = true;
            }
            if (changed)
            {
                data.MarkLayersChanged();
                _unsaved.Add(id);
            }
        }

        if (gui.CollapsingHeader("Heightmap", defaultOpen: false))
        {
            gui.TextField("PNG", ref _pngPath);
            gui.LabelDim("Relative to the asset root. 16-bit grayscale; black is 0, white the height scale.");
            if (gui.Button("Import")) Import(ctx, target, data, id);
            gui.SameLine();
            if (gui.Button("Export")) Export(data);
            if (_status.Length > 0) gui.LabelDim(_status);
        }
    }

    private void DrawCreate(EditorContext ctx)
    {
        var gui = ctx.Gui;
        gui.Indent();
        gui.FloatField("Size (m)", ref _createSize, 1f, 1f, 100000f);
        gui.Combo("Resolution", ref _createResolution, Resolutions);
        gui.Combo("Chunk size", ref _createChunk, ChunkSizes);
        gui.FloatField("Height range (m)", ref _createHeight, 1f, 1f, 100000f);
        gui.TextField("Name", ref _createName);
        gui.LabelDim($"Writes {_config.Folder}/{_createName}.terrain");
        if (gui.Button("Create")) Create(ctx);
        gui.Unindent();
    }

    internal Entity Create(EditorContext ctx)
    {
        var samples = int.Parse(Resolutions[_createResolution], System.Globalization.CultureInfo.InvariantCulture);
        var chunk = int.Parse(ChunkSizes[_createChunk], System.Globalization.CultureInfo.InvariantCulture);
        var name = string.IsNullOrWhiteSpace(_createName) ? "terrain" : _createName.Trim();
        var path = Path.Combine(_config.Folder, name + ".terrain");
        try
        {
            var data = new TerrainData(samples, samples, new Vector2(_createSize), _createHeight, chunk);
            var handle = TerrainAsset.Create(Assets, path, data);
            var e = ctx.App.World.CreateEntity(new Transform3D(new Vector3(-_createSize / 2, 0, -_createSize / 2)), new Terrain(handle), new Name("Terrain"));
            Tiles.TileEditor.MarkAuthored(e);
            ctx.RecordCreated(e);
            ctx.State.Selected = e;
            _showCreate = false;
            ctx.SetStatus($"Created {path}");
            return e;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ctx.SetStatus($"Create Terrain failed: {ex.Message}");
            return default;
        }
    }

    private void Import(EditorContext ctx, Entity target, TerrainData data, int id)
    {
        try
        {
            using var file = File.OpenRead(Path.GetFullPath(_pngPath, Assets.Root));
            var stroke = new TerrainStroke(id, "Import heightmap");
            stroke.TouchAll(data);
            TerrainHeightmap.ImportPng(data, file);
            Record(ctx, stroke.Finish(Assets, data, MarkUnsaved));
            _status = $"Imported {_pngPath}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            _status = $"Import failed: {ex.Message}";
        }
    }

    private void Export(TerrainData data)
    {
        try
        {
            var full = Path.GetFullPath(_pngPath, Assets.Root);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            using var file = File.Create(full);
            TerrainHeightmap.ExportPng(data, file);
            _status = $"Exported {_pngPath}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _status = $"Export failed: {ex.Message}";
        }
    }

    private void MarkUnsaved(int id) => _unsaved.Add(id);

    /// <summary>Writes every terrain edited since its last save.</summary>
    internal void SaveAll(EditorContext ctx)
    {
        foreach (var id in _unsaved.ToArray()) Save(ctx, id);
    }

    private void Save(EditorContext ctx, int id)
    {
        var path = Assets.GetPath(id);
        if (path == null || AssetServer.IsVirtualPath(path) || !Assets.TryGet<TerrainData>(id, out var data))
        {
            _unsaved.Remove(id);
            return;
        }
        try
        {
            TerrainFile.Save(data, path);
            _unsaved.Remove(id);
            ctx.SetStatus($"Saved {Path.GetFileName(path)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _app.Log.LogWarning("Saving terrain {Path} failed: {Message}", path, ex.Message);
            ctx.SetStatus($"Saving {Path.GetFileName(path)} failed: {ex.Message}");
        }
    }

    private static bool Pressed(EditorShortcut shortcut)
    {
        if (shortcut.Key == Key.None) return false;
        var io = ImGui.GetIO();
        if (io.KeyCtrl != shortcut.Ctrl || io.KeyShift != shortcut.Shift || io.KeyAlt != shortcut.Alt) return false;
        var key = shortcut.Key switch
        {
            >= Key.A and <= Key.Z => ImGuiKey.A + (shortcut.Key - Key.A),
            >= Key.Zero and <= Key.Nine => ImGuiKey._0 + (shortcut.Key - Key.Zero),
            >= Key.F1 and <= Key.F12 => ImGuiKey.F1 + (shortcut.Key - Key.F1),
            Key.Escape => ImGuiKey.Escape,
            Key.LeftBracket => ImGuiKey.LeftBracket,
            Key.RightBracket => ImGuiKey.RightBracket,
            Key.Minus => ImGuiKey.Minus,
            Key.Equal => ImGuiKey.Equal,
            _ => ImGuiKey.None,
        };
        return key != ImGuiKey.None && ImGui.IsKeyPressed(key, false);
    }
}

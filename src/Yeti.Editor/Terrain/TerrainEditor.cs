using System.Numerics;
using ImGuiNET;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Editor.Scatter;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Yeti.Editor.TerrainTools;

/// <summary>The terrain tools.</summary>
internal enum TerrainTool { Select, Raise, Lower, Smooth, Flatten, SetHeight, Paint }

/// <summary>
/// The terrain editor: sculpts and paints the selected entity's <see cref="Terrain"/> with circular brushes, on the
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
    internal float MinHeight, MaxHeight = float.PositiveInfinity;

    private static readonly string[] ImageEndings = [".png", ".jpg", ".jpeg", ".bmp"];

    // The stroke in progress.
    private TerrainStroke? _stroke;
    private Entity _strokeEntity;
    private ScatterGround? _planted; // what stood on the ground when it began
    private float _flattenHeight;
    private Vector2? _strokeAt; // where the stroke was the last frame

    // Create dialog.
    private bool _showCreate;
    private float _createSize;
    private int _createResolution = 1, _createChunk = 1;
    private float _createHeight;
    private string _createName = "terrain";
    private string _pngPath = "heightmap.png";
    private string _status = "";
    private (Vector2 At, float Height, float Slope)? _under; // the ground under the brush, for the panel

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
            if (_config.Raise.PressedOnce()) Tool = TerrainTool.Raise;
            else if (_config.Lower.PressedOnce()) Tool = TerrainTool.Lower;
            else if (_config.Smooth.PressedOnce()) Tool = TerrainTool.Smooth;
            else if (_config.Flatten.PressedOnce()) Tool = TerrainTool.Flatten;
            else if (_config.SetHeight.PressedOnce()) Tool = TerrainTool.SetHeight;
            else if (_config.Paint.PressedOnce()) Tool = TerrainTool.Paint;
            else if (_config.Select.PressedOnce()) Tool = TerrainTool.Select;
            if (_config.SmallerBrush.PressedOnce()) Brush.Radius = MathF.Max(0.25f, Brush.Radius / _config.BrushResizeFactor);
            if (_config.LargerBrush.PressedOnce()) Brush.Radius = MathF.Min(_config.MaxBrushRadius, Brush.Radius * _config.BrushResizeFactor);
        }
        if (Tool != TerrainTool.Select) ctx.CaptureViewport = true;
    }

    void IEditorPanel.Draw(EditorContext ctx) => DrawPanel(ctx);

    void IEditorGizmo.Draw(EditorContext ctx) => DrawGizmo(ctx);

    private void DrawGizmo(EditorContext ctx)
    {
        _under = null;
        if (Tool == TerrainTool.Select || !ctx.IsEditView || !ctx.Viewport.Is3D) return;
        var target = Target(ctx, out var data);
        if (!target.IsAlive) return;
        var corner = Terrain.GetOrigin(target);
        var view = ctx.Viewport;
        var (origin, direction) = view.ScreenRay(ctx.Gui.MousePosition);
        if (!data.Raycast(origin - corner, direction, 1e5f, out var hit)) return;
        var center = new Vector2(hit.Point.X, hit.Point.Z);
        if (view.Hovered || _stroke != null)
            _under = (center + new Vector2(corner.X, corner.Z), hit.Point.Y, MathF.Acos(Math.Clamp(data.SampleNormal(center.X, center.Y).Y, -1f, 1f)) * (180f / MathF.PI));
        DrawCircle(ctx, data, corner, center, Brush.Radius, _config.Brush);
        var inner = Brush.Radius * (1f - Math.Clamp(Brush.Falloff, 0f, 1f));
        if (inner > 0.05f) DrawCircle(ctx, data, corner, center, inner, _config.BrushInner);

        if (!view.Hovered && _stroke == null) return;
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && view.Hovered)
        {
            _stroke = new TerrainStroke(target.Get<Terrain>().Data.Id);
            _strokeEntity = target;
            _planted = Tool == TerrainTool.Paint ? null : Scatter?.CaptureGround(target, data);
            _flattenHeight = data.SampleHeight(center.X, center.Y);
            _strokeAt = null;
        }
        if (_stroke == null || !ImGui.IsMouseDown(ImGuiMouseButton.Left)) return;
        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.1f);
        // Along the way since the last frame, so that a quick stroke has no gaps.
        var from = _strokeAt ?? center;
        var moved = Vector2.Distance(from, center);
        var dabs = Math.Clamp((int)MathF.Ceiling(moved / (Brush.Radius * 0.25f)), 1, 256);
        // Paint goes on with the way the brush makes, like a real one: at full strength one pass covers. Standing still, it goes on with time.
        float? coat = _strokeAt == null || moved > 1e-3f ? 1f - MathF.Pow(1f - Math.Clamp(Strength, 0f, 1f), 0.25f) : null;
        for (var i = 1; i <= dabs; i++)
            Apply(data, _stroke, Tool, Vector2.Lerp(from, center, (float)i / dabs), Brush, Strength, dt / dabs, _flattenHeight, TargetHeight, PaintLayer, MinSlope, MaxSlope,
                _config, MinHeight, MaxHeight, coat);
        _strokeAt = center;
        MarkUnsaved(_stroke.AssetId);
    }

    /// <summary>One frame of a brush: snapshot the chunks it may touch, then sculpt or paint.</summary>
    internal static TerrainRect Apply(TerrainData data, TerrainStroke stroke, TerrainTool tool, Vector2 center, in TerrainBrush brush, float strength,
        float dt, float flattenHeight, float targetHeight, int layer, float minSlope, float maxSlope, TerrainEditorConfig config, float minHeight = 0f, float maxHeight = float.PositiveInfinity, float? coat = null)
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
            TerrainTool.Paint => TerrainBrushes.Paint(data, center, brush, layer, coat ?? blend, minSlope, maxSlope, minHeight, maxHeight),
            _ => TerrainRect.Empty,
        };
    }

    /// <summary>
    /// Paints a layer on the whole terrain where the slope (degrees) and the height (meters above the terrain's lowest) are
    /// within the limits. The edges are soft, and a height limit wavers a little, so that snow doesn't end on a contour line.
    /// </summary>
    internal static void Fill(TerrainData data, int layer, float minSlope, float maxSlope, float minHeight, float maxHeight, TerrainEditorConfig config)
    {
        var tx = data.Size.X / (data.SplatWidth - 1);
        var tz = data.Size.Y / (data.SplatDepth - 1);
        var splat = data.Splat;
        Span<float> w = stackalloc float[TerrainData.MaxLayers];
        for (var z = 0; z < data.SplatDepth; z++)
            for (var x = 0; x < data.SplatWidth; x++)
            {
                var (px, pz) = (x * tx, z * tz);
                var k = 1f;
                if (minSlope > 0f || maxSlope < 90f)
                {
                    var slope = MathF.Acos(Math.Clamp(data.SampleNormal(px, pz).Y, -1f, 1f)) * (180f / MathF.PI);
                    k *= Within(slope, minSlope, maxSlope >= 90f ? float.PositiveInfinity : maxSlope, config.FillSlopeBlend);
                }
                if (minHeight > 0f || float.IsFinite(maxHeight))
                {
                    var waver = config.FillHeightBlend * 0.5f * (MathF.Sin(px * 0.11f + 2f * MathF.Sin(pz * 0.07f)) * 0.5f + MathF.Sin(pz * 0.17f + 2f * MathF.Sin(px * 0.05f)) * 0.5f);
                    k *= Within(data.SampleHeight(px, pz) + waver, minHeight, maxHeight, config.FillHeightBlend);
                }
                if (k <= 0f) continue;
                var total = 0f;
                for (var i = 0; i < TerrainData.MaxLayers; i++) total += w[i] = splat[data.SplatIndex(x, z, i)];
                if (total <= 0f) (w[0], total) = (1f, 1f);
                var left = 255;
                for (var i = 0; i < TerrainData.MaxLayers; i++)
                {
                    if (i == layer) continue;
                    var b = (byte)Math.Min(left, (int)MathF.Round(w[i] / total * 255f * (1f - k)));
                    splat[data.SplatIndex(x, z, i)] = b;
                    left -= b;
                }
                splat[data.SplatIndex(x, z, layer)] = (byte)left;
            }
        data.MarkSplatChanged();

        // 1 inside the limits, 0 outside, and a smooth step around each of them; a limit of 0 or infinity is none.
        static float Within(float value, float min, float max, float blend)
        {
            blend = MathF.Max(blend, 1e-3f);
            var k = 1f;
            if (min > 0f) k *= Smooth((value - min) / blend + 0.5f);
            if (float.IsFinite(max)) k *= Smooth((max - value) / blend + 0.5f);
            return k;
        }

        static float Smooth(float t)
        {
            t = Math.Clamp(t, 0f, 1f);
            return t * t * (3f - 2f * t);
        }
    }

    private void EndStroke(EditorContext ctx)
    {
        var stroke = _stroke!;
        _stroke = null;
        if (stroke.IsEmpty || !Assets.TryGet<TerrainData>(stroke.AssetId, out var data)) return;
        Record(ctx, stroke.Finish(Assets, data, MarkUnsaved), _planted, data);
        _planted = null;
    }

    /// <summary>Records an edit that is done already. What was scattered on ground that moved goes with it, in the same undo step.</summary>
    private void Record(EditorContext ctx, TerrainEditCommand command, ScatterGround? planted, TerrainData data)
    {
        ctx.State.Undo.AsOne(() =>
        {
            ctx.State.Undo.Execute(command);
            if (planted != null) Scatter?.FollowGround(ctx, planted, data);
        });
        MarkUnsaved(command.AssetId);
    }

    /// <summary>The scatter tools, which know what stands on the terrain; null without client rendering.</summary>
    private ScatterTools? Scatter => _app.Resources.TryGet<ScatterTools>(out var tools) ? tools : null;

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
            gui.LabelDim(_under is { } under ? string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"Under the brush: x {MathF.Round(under.At.X) + 0f:0}, z {MathF.Round(under.At.Y) + 0f:0}, height {under.Height:0.#} m, slope {under.Slope:0}°") : "Under the brush: -");
            gui.Tooltip("Where the brush is, and the height and slope there: what the limits of Paint compare with.");
            gui.FloatField("Size (radius m)", ref Brush.Radius, 0.1f, 0.25f, _config.MaxBrushRadius);
            gui.FloatField("Strength", ref Strength, 0.005f, 0.01f, 1f);
            gui.FloatField("Falloff", ref Brush.Falloff, 0.005f, 0f, 1f);
            if (Tool == TerrainTool.SetHeight) gui.FloatField("Target height (m)", ref TargetHeight, 0.1f, 0f, data.HeightScale);
            if (Tool == TerrainTool.Paint)
            {
                gui.FloatField("Min slope (degrees)", ref MinSlope, 0.5f, 0f, 90f);
                gui.FloatField("Max slope (degrees)", ref MaxSlope, 0.5f, 0f, 90f);
                var top = MathF.Min(MaxHeight, data.HeightScale);
                gui.FloatField("Min height (m)", ref MinHeight, 0.5f, 0f, data.HeightScale);
                if (gui.FloatField("Max height (m)", ref top, 0.5f, 0f, data.HeightScale)) MaxHeight = top >= data.HeightScale ? float.PositiveInfinity : top;
                gui.BeginDisabled(PaintLayer >= data.Layers.Length);
                if (gui.Button("Paint Everywhere"))
                {
                    var all = new TerrainStroke(id);
                    all.TouchAll(data);
                    Fill(data, PaintLayer, MinSlope, MaxSlope, MinHeight, MaxHeight, _config);
                    Record(ctx, all.Finish(Assets, data, MarkUnsaved), null, data);
                    ctx.SetStatus("Painted the terrain where the slope and height fit");
                }
                gui.EndDisabled();
                gui.Tooltip("Paints the selected layer on the whole terrain at once, wherever its slope and height are within these limits, with soft edges. One undo step.");
            }
        }

        if (gui.CollapsingHeader("Layers"))
        {
            DrawLayers(ctx, data, id);
        }

        if (gui.CollapsingHeader("Heightmap", defaultOpen: false))
        {
            gui.FileField("Image", ref _pngPath, ".png");
            gui.LabelWrapped("A grayscale PNG: black is height 0, white the terrain's height range. 16-bit images are smoothest.");
            if (gui.Button("Import")) Import(ctx, data, id);
            gui.SameLine();
            if (gui.Button("Export")) Export(data);
            if (_status.Length > 0) gui.LabelDim(_status);
        }
    }

    private TerrainLayer[] _layersBefore = [];

    /// <summary>The list of layers, and the selected one's settings. Each change is an undo step; a drag is one.</summary>
    private void DrawLayers(EditorContext ctx, TerrainData data, int id)
    {
        var gui = ctx.Gui;
        var layers = data.Layers;
        if (_layersBefore.Length != layers.Length) _layersBefore = new TerrainLayer[layers.Length];
        layers.CopyTo(_layersBefore, 0);
        var sharp = data.BlendSharpness;
        string? changed = null; // which field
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
                if (gui.FileField("Texture", ref l.Texture, ImageEndings)) changed = "texture";
                if (gui.FileField("Normal map", ref l.NormalMap, ImageEndings)) changed = "normal map";
                l.Material ??= "";
                if (gui.FileField("Material", ref l.Material, ".material.json")) changed = "material";
                gui.Tooltip("A material file to take the texture, normal map and colour from, where the layer has none of its own.");
                if (gui.FloatField("Tiling (m)", ref l.Tiling, 0.05f, 0.1f, 1000f)) changed = "tiling";
                if (gui.ColorField("Tint", ref l.Tint)) changed = "tint";
                if (gui.Checkbox("Triplanar", ref l.Triplanar)) changed = "triplanar";
                var surface = (int)l.Surface.Id;
                if (gui.IntField("Surface", ref surface, 0.05f, 0, ushort.MaxValue)) (l.Surface, changed) = (new((ushort)surface), "surface");
                gui.Tooltip("What this ground is made of, as a number of your choice: 1 for grass, 2 for dirt, say. Footsteps plays the sound you gave the same number.");
                var remove = gui.SmallButton("Remove layer");
                gui.Unindent();
                if (remove)
                {
                    gui.PopId();
                    RemoveLayer(ctx, data, id, i);
                    return;
                }
            }
            gui.PopId();
        }
        gui.BeginDisabled(layers.Length >= TerrainData.MaxLayers);
        var add = gui.Button("+ Add layer");
        gui.EndDisabled();
        if (gui.FloatField("Height blend", ref sharp, 0.005f, 0f, 1f)) changed = "height blend";
        if (changed != null) SetLayers(ctx, data, id, [.. layers], sharp, (id, PaintLayer, changed));
        if (!add) return;
        SetLayers(ctx, data, id, [.. layers, new TerrainLayer()], sharp, null);
        PaintLayer = data.Layers.Length - 1;
    }

    /// <summary>Changes the layers from what they were at the start of the frame, as an undo step.</summary>
    private void SetLayers(EditorContext ctx, TerrainData data, int id, TerrainLayer[] layers, float sharpness, object? mergeKey)
    {
        ctx.State.Undo.Execute(new TerrainLayersCommand(Assets, id, ([.. _layersBefore], data.BlendSharpness), (layers, sharpness), mergeKey) { Changed = MarkUnsaved });
    }

    /// <summary>Takes a layer away with its paint: the layers after it move up with theirs, and where only it was, the first shows.</summary>
    internal void RemoveLayer(EditorContext ctx, TerrainData data, int id, int layer)
    {
        _layersBefore = [.. data.Layers];
        var left = data.Layers.ToList();
        left.RemoveAt(layer);
        ctx.State.Undo.AsOne(() =>
        {
            var stroke = new TerrainStroke(id);
            stroke.TouchAll(data);
            RemovePaint(data, layer);
            ctx.State.Undo.Execute(stroke.Finish(Assets, data, MarkUnsaved));
            SetLayers(ctx, data, id, [.. left], data.BlendSharpness, null);
        });
        PaintLayer = Math.Max(0, PaintLayer - 1);
    }

    private static void RemovePaint(TerrainData data, int layer)
    {
        var splat = data.Splat;
        Span<int> w = stackalloc int[TerrainData.MaxLayers];
        for (var z = 0; z < data.SplatDepth; z++)
            for (var x = 0; x < data.SplatWidth; x++)
            {
                var total = 0;
                for (var i = 0; i < TerrainData.MaxLayers; i++) total += w[i] = i < layer ? splat[data.SplatIndex(x, z, i)] : i + 1 < TerrainData.MaxLayers ? splat[data.SplatIndex(x, z, i + 1)] : 0;
                var rest = 255;
                for (var i = 1; i < TerrainData.MaxLayers; i++)
                {
                    var b = total > 0 ? Math.Min(rest, (w[i] * 255 + total / 2) / total) : 0;
                    splat[data.SplatIndex(x, z, i)] = (byte)b;
                    rest -= b;
                }
                splat[data.SplatIndex(x, z, 0)] = (byte)(total > 0 && w[0] == 0 ? 0 : rest);
                if (total > 0 && w[0] == 0 && rest > 0) // rounding: to the strongest, not to a layer that isn't there
                {
                    var most = 1;
                    for (var i = 2; i < TerrainData.MaxLayers; i++) if (w[i] > w[most]) most = i;
                    splat[data.SplatIndex(x, z, most)] += (byte)rest;
                }
            }
        data.MarkSplatChanged();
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
            ctx.State.Ui?.Camera.Frame(e); // it may be larger than the view, or around the camera
            _showCreate = false;
            ctx.SetStatus($"Created {_config.Folder}/{name}.terrain");
            return e;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ctx.SetStatus($"Create Terrain failed: {ex.Message}");
            return default;
        }
    }

    private void Import(EditorContext ctx, TerrainData data, int id)
    {
        try
        {
            using var file = File.OpenRead(Path.GetFullPath(_pngPath, Assets.Root));
            var stroke = new TerrainStroke(id);
            stroke.TouchAll(data);
            var planted = Scatter?.CaptureGround(ctx.State.Selected, data);
            TerrainHeightmap.ImportPng(data, file);
            Record(ctx, stroke.Finish(Assets, data, MarkUnsaved), planted, data);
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

    /// <summary>The file has changes; the scene shows it, since saving it saves them.</summary>
    private void MarkUnsaved(int id)
    {
        _unsaved.Add(id);
        _state?.MarkDirty();
    }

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
}

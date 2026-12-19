using System.Numerics;
using ImGuiNET;
using Yeti.Assets;
using Yeti.Tiled;
using Yeti.Tilemaps;
using Yeti.Transforms;

namespace Yeti.Editor.Tiles;

/// <summary>
/// The "Tile Map" panel: brush tools, the layer list (select, add, remove, reorder, show, lock, collision) and the
/// tileset palette (click a tile, or drag over several for a multi-tile stamp) for the selected <see cref="TileMap2D"/>;
/// with no tile map selected, "Create Tile Map" (from a tileset image) and "Import Tiled Map".
/// </summary>
internal sealed class TileMapPanel(TileEditor editor) : IEditorPanel
{
    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".tga", ".gif", ".qoi"];
    private static readonly string[] TiledExtensions = [".tmx", ".tmj"];
    private static readonly (TileTool Tool, string Label)[] Tools =
    [
        (TileTool.Select, "Select"), (TileTool.Paint, "Paint"), (TileTool.Erase, "Erase"),
        (TileTool.Rect, "Rect"), (TileTool.Fill, "Fill"), (TileTool.Pick, "Pick"),
    ];

    private float _zoom = editor.Config.PaletteZoom;
    private bool _selecting;
    private int _selStart, _selEnd;
    private string _image = "";
    private int _tileWidth = editor.Config.DefaultTileSize, _tileHeight = editor.Config.DefaultTileSize;
    private string _tiledPath = "";
    private string _collisionLayers = "";
    private string[]? _images, _tiledFiles;
    private string _layerName = "";
    private int _layerNameFor = -1;

    public string Title => "Tile Map";

    internal void ShowCreate(EditorContext ctx)
    {
        ctx.State.Selected = default;
        _images = null;
        ctx.Gui.FocusWindow(Title);
    }

    internal void ShowImport(EditorContext ctx)
    {
        ctx.State.Selected = default;
        _tiledFiles = null;
        ctx.Gui.FocusWindow(Title);
    }

    public void Draw(EditorContext ctx)
    {
        var target = TileEditor.Target(ctx);
        if (!target.IsAlive)
        {
            DrawCreate(ctx);
            ctx.Gui.Separator();
            DrawImport(ctx);
            return;
        }

        var map = target.Get<TileMap2D>();
        DrawTools(ctx);
        ImGui.Separator();
        if (ImGui.GetContentRegionAvail().X < 560f * ctx.Gui.UiScale)
        {
            // A narrow dock: the palette (sized to the tileset, at most 60% of the height), then the layers.
            DrawPalette(ctx, map, ImGui.GetContentRegionAvail().Y * 0.6f);
            if (ImGui.CollapsingHeader("Layers", ImGuiTreeNodeFlags.DefaultOpen)) DrawLayers(ctx, target, map);
            return;
        }
        if (ImGui.BeginTable("tilemap", 2, ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerV))
        {
            ImGui.TableSetupColumn("Layers", ImGuiTableColumnFlags.WidthFixed, 230f * ctx.Gui.UiScale);
            ImGui.TableSetupColumn("Palette", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            DrawLayers(ctx, target, map);
            ImGui.TableNextColumn();
            DrawPalette(ctx, map, 0f);
            ImGui.EndTable();
        }
    }

    // ---------------------------------------------------------------- tools

    private void DrawTools(EditorContext ctx)
    {
        var keys = editor.Config;
        foreach (var (tool, label) in Tools)
        {
            var key = tool switch
            {
                TileTool.Paint => keys.Paint,
                TileTool.Erase => keys.Erase,
                TileTool.Rect => keys.RectFill,
                TileTool.Fill => keys.Fill,
                TileTool.Pick => keys.Pick,
                _ => keys.Select,
            };
            if (ImGui.Selectable(label, editor.Tool == tool, ImGuiSelectableFlags.None, new Vector2(ImGui.CalcTextSize(label).X + 8f, 0)))
                editor.Tool = tool;
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(key.ToString());
            ImGui.SameLine();
        }
        ImGui.TextDisabled("|");
        ImGui.SameLine();
        ImGui.Checkbox("Show collision", ref editor.ShowCollision);
        ImGui.SameLine();
        ImGui.TextDisabled($"Brush {editor.StampWidth}x{editor.StampHeight}");
    }

    // ---------------------------------------------------------------- layers

    private void DrawLayers(EditorContext ctx, Entity target, TileMap2D map)
    {
        var layers = map.Layers ?? [];
        editor.Layer = layers.Length == 0 ? 0 : Math.Clamp(editor.Layer, 0, layers.Length - 1);
        ImGui.TextDisabled("Layers (top first)   show lock solid");
        for (var i = layers.Length - 1; i >= 0; i--)
        {
            ImGui.PushID(i);
            var layer = layers[i];
            var visible = !layer.Hidden;
            if (ImGui.Selectable(layer.Name.Length > 0 ? layer.Name : $"Layer {i}", editor.Layer == i, ImGuiSelectableFlags.AllowOverlap,
                    new Vector2(120f * ctx.Gui.UiScale, 0)))
                editor.Layer = i;
            ImGui.SameLine();
            if (ImGui.Checkbox("##show", ref visible)) Edit(ctx, target, map, i, (ref TileMapLayer l) => l.Hidden = !l.Hidden);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Visible");
            ImGui.SameLine();
            var locked = layer.Locked;
            if (ImGui.Checkbox("##lock", ref locked)) Edit(ctx, target, map, i, (ref TileMapLayer l) => l.Locked = !l.Locked);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Locked: the tile tools don't change it");
            ImGui.SameLine();
            var solid = layer.Collision;
            if (ImGui.Checkbox("##solid", ref solid)) Edit(ctx, target, map, i, (ref TileMapLayer l) => l.Collision = !l.Collision);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Collision layer: solid tiles become static boxes (Yeti.Physics2D)");
            ImGui.PopID();
        }

        if (ImGui.Button("Add"))
        {
            var list = new List<TileMapLayer>(layers);
            var at = layers.Length == 0 ? 0 : editor.Layer + 1;
            list.Insert(at, new TileMapLayer($"Layer {layers.Length + 1}"));
            ctx.SetComponent(target, map with { Layers = [.. list] });
            editor.Layer = at;
        }
        ImGui.SameLine();
        ImGui.BeginDisabled(layers.Length == 0);
        if (ImGui.Button("Remove"))
        {
            var list = new List<TileMapLayer>(layers);
            list.RemoveAt(editor.Layer);
            ctx.SetComponent(target, map with { Layers = [.. list] });
            editor.Layer = Math.Max(0, editor.Layer - 1);
        }
        ImGui.SameLine();
        if (ImGui.ArrowButton("up", ImGuiDir.Up) && editor.Layer < layers.Length - 1) Swap(ctx, target, map, editor.Layer, editor.Layer + 1);
        ImGui.SameLine();
        if (ImGui.ArrowButton("down", ImGuiDir.Down) && editor.Layer > 0) Swap(ctx, target, map, editor.Layer, editor.Layer - 1);
        ImGui.EndDisabled();

        if (layers.Length == 0) return;
        var current = layers[editor.Layer];
        if (_layerNameFor != editor.Layer || !ImGui.IsAnyItemActive()) { _layerName = current.Name; _layerNameFor = editor.Layer; }
        ImGui.SetNextItemWidth(-1);
        if (ImGui.InputText("##name", ref _layerName, 128, ImGuiInputTextFlags.EnterReturnsTrue) && _layerName != current.Name)
        {
            var name = _layerName;
            Edit(ctx, target, map, editor.Layer, (ref TileMapLayer l) => l.Name = name);
        }
        var grid = current.Tiles;
        ImGui.TextDisabled(grid is { Width: > 0 } ? $"{grid.Width}x{grid.Height} cells at {grid.Origin.X},{grid.Origin.Y}" : "empty");
        if (grid is { Width: > 0 } && ImGui.SmallButton("Trim bounds"))
        {
            var copy = TileEditor.DeepCopy(map);
            if (copy.Layers[editor.Layer].Tiles.Trim()) ctx.SetComponent(target, copy);
        }
        ImGui.TextDisabled("Objects: place entities or prefabs.");
    }

    private delegate void LayerEdit(ref TileMapLayer layer);

    /// <summary>Changes one layer's settings as one undoable edit (the grids are shared; the editor copies the component).</summary>
    private static void Edit(EditorContext ctx, Entity target, in TileMap2D map, int index, LayerEdit edit)
    {
        var layers = (TileMapLayer[])map.Layers.Clone();
        edit(ref layers[index]);
        ctx.SetComponent(target, map with { Layers = layers });
    }

    private void Swap(EditorContext ctx, Entity target, in TileMap2D map, int a, int b)
    {
        var layers = (TileMapLayer[])map.Layers.Clone();
        (layers[a], layers[b]) = (layers[b], layers[a]);
        ctx.SetComponent(target, map with { Layers = layers });
        editor.Layer = b;
    }

    // ---------------------------------------------------------------- palette

    private void DrawPalette(EditorContext ctx, in TileMap2D map, float maxHeight)
    {
        if (!editor.TryGetTileSet(map, out var set))
        {
            ImGui.TextDisabled("No tileset: set the TileMap2D's TileSet in the inspector.");
            return;
        }
        var tex = editor.Image(set.Image);
        ImGui.TextDisabled($"{set.Image}  {set.TileWidth}x{set.TileHeight}");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(90f * ctx.Gui.UiScale);
        ImGui.SliderFloat("Zoom", ref _zoom, 1f, 6f, "%.1fx");
        if (tex.Handle.IsNull || tex.Width == 0)
        {
            ImGui.TextDisabled("The tileset image isn't loaded.");
            return;
        }

        var columns = set.ColumnsFor(tex.Width);
        var count = set.CountFor(tex.Width, tex.Height);
        var zoom = _zoom * ctx.Gui.UiScale;
        var size = new Vector2(tex.Width, tex.Height) * zoom;
        // maxHeight 0: fill the rest of the column; otherwise fit the image (plus padding and a scrollbar), capped.
        var style = ImGui.GetStyle();
        var childSize = maxHeight > 0
            ? new Vector2(0, MathF.Min(size.Y + style.WindowPadding.Y * 2 + style.ScrollbarSize, MathF.Max(maxHeight, 48f * ctx.Gui.UiScale)))
            : Vector2.Zero;
        if (!ImGui.BeginChild("palette", childSize, ImGuiChildFlags.Borders, ImGuiWindowFlags.HorizontalScrollbar))
        {
            ImGui.EndChild();
            return;
        }
        var origin = ImGui.GetCursorScreenPos();
        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(origin, origin + size, 0xFF303030);
        dl.AddImage(ImGuiRenderer.TextureId(tex.Handle), origin, origin + size);
        ImGui.InvisibleButton("tiles", Vector2.Max(size, Vector2.One));
        var hoveredTile = TileAt(set, columns, count, (ImGui.GetIO().MousePos - origin) / zoom);
        if (ImGui.IsItemClicked(ImGuiMouseButton.Left) && hoveredTile >= 0)
        {
            _selecting = true;
            _selStart = _selEnd = hoveredTile;
        }
        if (_selecting)
        {
            if (hoveredTile >= 0) _selEnd = hoveredTile;
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                _selecting = false;
                SetStampFromPalette(columns, count);
                if (editor.Tool is TileTool.Select or TileTool.Erase or TileTool.Pick) editor.Tool = TileTool.Paint;
            }
        }

        // Grid over the tiles, the hovered tile, and the brush (when it came from the palette).
        var grid = EditorGui.ToU32(editor.Config.GridLine);
        for (var t = 0; t < count; t++)
        {
            var r = set.SourceRect(t, tex.Width);
            dl.AddRect(origin + r.Position * zoom, origin + (r.Position + r.Size) * zoom, grid);
        }
        if (hoveredTile >= 0 && ImGui.IsItemHovered())
        {
            var r = set.SourceRect(hoveredTile, tex.Width);
            dl.AddRect(origin + r.Position * zoom, origin + (r.Position + r.Size) * zoom, EditorGui.ToU32(editor.Config.Hover));
            ImGui.SetTooltip($"Tile {hoveredTile}{(set.GetClass(hoveredTile) is { Length: > 0 } c ? " (" + c + ")" : "")}");
        }
        var (c0, r0, c1, r1) = _selecting ? Span(columns, _selStart, _selEnd) : StampSpan(columns);
        if (c0 >= 0)
        {
            var a = set.SourceRect(r0 * columns + c0, tex.Width);
            var b = set.SourceRect(r1 * columns + c1, tex.Width);
            dl.AddRect(origin + a.Position * zoom, origin + (b.Position + b.Size) * zoom, EditorGui.ToU32(editor.Config.PaletteSelection), 0f, ImDrawFlags.None, 2f);
        }
        ImGui.EndChild();
    }

    private static int TileAt(TileSet set, int columns, int count, Vector2 pixel)
    {
        var col = (int)MathF.Floor((pixel.X - set.Margin) / (set.TileWidth + set.Spacing));
        var row = (int)MathF.Floor((pixel.Y - set.Margin) / (set.TileHeight + set.Spacing));
        if (col < 0 || row < 0 || col >= columns) return -1;
        var tile = row * columns + col;
        return tile < count ? tile : -1;
    }

    private static (int C0, int R0, int C1, int R1) Span(int columns, int a, int b) =>
        (Math.Min(a % columns, b % columns), Math.Min(a / columns, b / columns), Math.Max(a % columns, b % columns), Math.Max(a / columns, b / columns));

    /// <summary>The palette rectangle the brush covers, if the brush is a plain block of palette tiles.</summary>
    private (int, int, int, int) StampSpan(int columns)
    {
        var first = editor.Stamp[0];
        if (first.IsEmpty || first.FlipH || first.FlipV || first.FlipD) return (-1, 0, 0, 0);
        var c0 = first.Tile % columns;
        var r0 = first.Tile / columns;
        for (var y = 0; y < editor.StampHeight; y++)
            for (var x = 0; x < editor.StampWidth; x++)
                if (editor.Stamp[y * editor.StampWidth + x] != new TileCell((r0 + y) * columns + c0 + x)) return (-1, 0, 0, 0);
        return (c0, r0, c0 + editor.StampWidth - 1, r0 + editor.StampHeight - 1);
    }

    private void SetStampFromPalette(int columns, int count)
    {
        var (c0, r0, c1, r1) = Span(columns, _selStart, _selEnd);
        var w = c1 - c0 + 1;
        var h = r1 - r0 + 1;
        var stamp = new TileCell[w * h];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var tile = (r0 + y) * columns + c0 + x;
                stamp[y * w + x] = tile < count ? new TileCell(tile) : default;
            }
        editor.Stamp = stamp;
        editor.StampWidth = w;
        editor.StampHeight = h;
    }

    // ---------------------------------------------------------------- create / import

    private void DrawCreate(EditorContext ctx)
    {
        ImGui.TextUnformatted("Create Tile Map");
        ImGui.TextDisabled("Select an entity with a TileMap2D to paint it, or make a new one from a tileset image.");
        var assets = ctx.App.Resources.Get<AssetServer>();
        _images ??= ListFiles(assets.Root, ImageExtensions);
        FilePicker("Image", ref _image, _images, ref _images, assets.Root, ImageExtensions);
        ImGui.SetNextItemWidth(120f * ctx.Gui.UiScale);
        ImGui.InputInt("Tile width", ref _tileWidth);
        ImGui.SetNextItemWidth(120f * ctx.Gui.UiScale);
        ImGui.InputInt("Tile height", ref _tileHeight);
        _tileWidth = Math.Max(1, _tileWidth);
        _tileHeight = Math.Max(1, _tileHeight);
        ImGui.BeginDisabled(_image.Length == 0 || editor.Data == null);
        if (ImGui.Button("Create Tile Map")) Create(ctx, assets);
        ImGui.EndDisabled();
    }

    private void Create(EditorContext ctx, AssetServer assets)
    {
        try
        {
            var path = Path.ChangeExtension(_image, null) + ".tileset.data.json";
            var data = editor.Data!;
            var handle = File.Exists(Path.GetFullPath(path, assets.Root))
                ? data.LoadNow<TileSet>(path)
                : data.Create(path, new TileSet { Image = _image, TileWidth = _tileWidth, TileHeight = _tileHeight });
            var center = ctx.Viewport.Is3D ? Vector2.Zero : ctx.Viewport.ScreenToWorld(ctx.Viewport.Position + ctx.Viewport.Size * 0.5f);
            var e = ctx.App.World.CreateEntity(new Transform2D(center), new Name(Path.GetFileNameWithoutExtension(_image) + " map"),
                new TileMap2D(handle, "Layer 1"));
            TileEditor.MarkAuthored(e);
            ctx.RecordCreated(e);
            ctx.State.Selected = e;
            editor.Layer = 0;
            editor.SetStamp(0);
            editor.Tool = TileTool.Paint;
            ctx.SetStatus($"Created a tile map ({path})");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
        {
            ctx.SetStatus("Create Tile Map failed: " + ex.Message);
        }
    }

    private void DrawImport(EditorContext ctx)
    {
        ImGui.TextUnformatted("Import Tiled Map");
        ImGui.TextDisabled("Converts a .tmx/.tmj into a TileMap2D and writes a .tileset.data.json per tileset. Object layers are skipped.");
        var assets = ctx.App.Resources.Get<AssetServer>();
        _tiledFiles ??= ListFiles(assets.Root, TiledExtensions);
        FilePicker("Map", ref _tiledPath, _tiledFiles, ref _tiledFiles, assets.Root, TiledExtensions);
        ImGui.InputText("Collision layers", ref _collisionLayers, 256);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Comma-separated layer names that become collision layers (layers with a bool 'collision' property always do)");
        ImGui.BeginDisabled(_tiledPath.Length == 0 || editor.Data == null);
        if (ImGui.Button("Import")) Import(ctx, assets);
        ImGui.EndDisabled();
    }

    private void Import(EditorContext ctx, AssetServer assets)
    {
        var maps = ctx.App.Resources.TryGet<TileMaps>(out var existing) ? existing : new TileMaps(assets);
        TileMapHandle handle = default;
        try
        {
            handle = maps.Load(_tiledPath);
            var options = new TiledImportOptions
            {
                CollisionLayers = _collisionLayers.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            };
            var result = TiledImport.Import(ctx.App.World, maps.Get(handle), editor.Data!, assets, Vector2.Zero, options);
            TileEditor.MarkAuthored(result.Root);
            ctx.RecordCreated(result.Root);
            ctx.State.Selected = result.Root.Has<TileMap2D>() ? result.Root : FirstChildMap(result.Root);
            editor.Layer = 0;
            ctx.SetStatus(result.Warnings.Count == 0 ? $"Imported {_tiledPath}" : $"Imported {_tiledPath}: {string.Join(" ", result.Warnings)}");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
        {
            ctx.SetStatus("Import failed: " + ex.Message);
        }
        finally
        {
            if (handle.IsValid) maps.Release(handle);
        }
    }

    private static Entity FirstChildMap(Entity root)
    {
        foreach (var child in root.Children)
            if (child.Has<TileMap2D>()) return child;
        return root;
    }

    private static void FilePicker(string label, ref string value, string[] files, ref string[]? cache, string root, string[] extensions)
    {
        ImGui.SetNextItemWidth(260f * UiScaling.Current);
        if (ImGui.BeginCombo(label, value.Length > 0 ? value : "(choose)"))
        {
            foreach (var f in files)
                if (ImGui.Selectable(f, f == value)) value = f;
            if (files.Length == 0) ImGui.TextDisabled("No files under the asset root.");
            ImGui.EndCombo();
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("Refresh##" + label)) cache = ListFiles(root, extensions);
    }

    private static string[] ListFiles(string root, string[] extensions)
    {
        if (!Directory.Exists(root)) return [];
        var list = new List<string>();
        try
        {
            foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                if (Array.IndexOf(extensions, Path.GetExtension(f).ToLowerInvariant()) < 0) continue;
                list.Add(Path.GetRelativePath(root, f).Replace('\\', '/'));
                if (list.Count >= 500) break;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return [.. list];
    }
}

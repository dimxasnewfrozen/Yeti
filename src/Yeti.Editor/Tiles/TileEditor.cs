using System.Numerics;
using ImGuiNET;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Scenes;
using Yeti.Tilemaps;
using Yeti.Transforms;

namespace Yeti.Editor.Tiles;

/// <summary>The tile tools.</summary>
internal enum TileTool { Select, Paint, Erase, Rect, Fill, Pick }

/// <summary>
/// The tile map editor (D-046, Godot-style): paints the layers of the selected entity's <see cref="TileMap2D"/> with a
/// stamp picked from the tileset palette. Built on the public extension API: a panel (<see cref="TileMapPanel"/>), a
/// viewport gizmo (grid overlay, hover footprint, painting), an update hook (shortcuts, viewport capture) and menu
/// items. Every stroke is one undoable <see cref="EditorContext.SetComponent{T}"/>.
/// </summary>
internal sealed class TileEditor : IEditorGizmo
{
    private readonly App _app;
    internal readonly TileEditorConfig Config;
    private DataAssets? _data;
    private Textures? _textures;
    private readonly Dictionary<string, int> _images = new(StringComparer.Ordinal);

    internal TileTool Tool = TileTool.Select;
    internal int Layer;
    internal bool ShowCollision;

    // The brush: a W x H block of cells (an empty cell leaves the map's cell as it is).
    internal int StampWidth = 1, StampHeight = 1;
    internal TileCell[] Stamp = [new TileCell(0)];

    // The stroke in progress: the map before it, restored before the one undoable edit is recorded.
    private bool _stroking;
    private Entity _strokeEntity;
    private TileMap2D _strokeBefore;
    private bool _strokeChanged;
    private TileCoord _last;
    private TileCoord _anchor; // rect fill and picker drags start here
    private readonly Stack<TileCoord> _fillStack = new();
    private readonly List<Rect> _collisionRects = [];
    private bool[]? _collisionScratch;

    private TileEditor(App app, TileEditorConfig config)
    {
        _app = app;
        Config = config;
    }

    /// <summary>Adds the tile tools to the editor. Called by <see cref="EditorPlugin"/>.</summary>
    internal static void Install(App app, EditorExtensions extensions, TileEditorConfig config)
    {
        var editor = new TileEditor(app, config);
        var panel = new TileMapPanel(editor);
        extensions.AddPanel(panel, EditorDock.Bottom);
        extensions.AddGizmo(editor);
        extensions.AddUpdate(editor.Update);
        extensions.AddMenuItem("Tiles/Create Tile Map...", ctx => panel.ShowCreate(ctx));
        extensions.AddMenuItem("Tiles/Import Tiled Map...", ctx => panel.ShowImport(ctx));
    }

    internal DataAssets? Data => _data ??= _app.Resources.TryGet<DataAssets>(out var d) ? d : null;

    internal Textures? Textures => _textures ??= _app.Resources.TryGet<Textures>(out var t) ? t : null;

    internal App App => _app;

    /// <summary>The selected entity, if it has an editable <see cref="TileMap2D"/>.</summary>
    internal static Entity Target(EditorContext ctx)
    {
        var e = ctx.State.Selected;
        return e.IsAlive && e.Has<TileMap2D>() && !ctx.IsReadOnly(e) ? e : default;
    }

    internal bool TryGetTileSet(in TileMap2D map, out TileSet set)
    {
        set = null!;
        return Data != null && map.TileSet.IsValid && Data.TryGet(map.TileSet, out set!) && set != null;
    }

    /// <summary>The device texture of a tileset image (loaded once and kept while the editor runs); empty if it can't load.</summary>
    internal TextureView Image(string path)
    {
        if (Textures == null || path.Length == 0) return default;
        if (!_images.TryGetValue(path, out var id))
        {
            try { id = Textures.Load(path).Id; }
            catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException) { id = 0; }
            _images[path] = id;
        }
        return id == 0 ? default : Textures.View(id);
    }

    /// <summary>Sets the brush to one tile.</summary>
    internal void SetStamp(int tile)
    {
        StampWidth = StampHeight = 1;
        Stamp = [new TileCell(tile)];
    }

    // ---------------------------------------------------------------- per frame

    private void Update(EditorContext ctx)
    {
        var target = Target(ctx);
        if (_stroking && (!ImGui.IsMouseDown(ImGuiMouseButton.Left) || target != _strokeEntity || !ctx.IsEditView))
            EndStroke(ctx);
        if (!ctx.IsEditView || !target.IsAlive || ctx.Viewport.Is3D) return;

        if (!ImGui.GetIO().WantTextInput)
        {
            if (Pressed(Config.Paint)) Tool = TileTool.Paint;
            else if (Pressed(Config.Erase)) Tool = TileTool.Erase;
            else if (Pressed(Config.RectFill)) Tool = TileTool.Rect;
            else if (Pressed(Config.Fill)) Tool = TileTool.Fill;
            else if (Pressed(Config.Pick)) Tool = TileTool.Pick;
            else if (Pressed(Config.Select)) Tool = TileTool.Select;
        }
        if (Tool != TileTool.Select) ctx.CaptureViewport = true;
    }

    /// <inheritdoc />
    public void Draw(EditorContext ctx)
    {
        var target = Target(ctx);
        if (!ctx.IsEditView || !target.IsAlive || ctx.Viewport.Is3D) return;
        ref var map = ref target.Get<TileMap2D>();
        if (!TryGetTileSet(map, out var set) || !map.TryGetCellSize(set, out var cell)) return;
        var layers = map.Layers ?? [];
        if (layers.Length == 0) return;
        Layer = Math.Clamp(Layer, 0, layers.Length - 1);
        ref var layer = ref layers[Layer];
        layer.Tiles ??= new TileGrid();
        var grid = layer.Tiles;

        // Map space → screen: the entity's world position and scale (rotation isn't supported for tile maps).
        var m = target.TryGet<WorldMatrix>(out var wm) ? wm.Value : Matrix4x4.Identity;
        var pos = new Vector2(m.M41, m.M42);
        var scale = new Vector2(new Vector2(m.M11, m.M12).Length(), new Vector2(m.M21, m.M22).Length());
        if (!(scale.X > 0) || !(scale.Y > 0)) return;
        var origin = pos + layer.Offset * scale;
        var view = ctx.Viewport;
        var toScreen = new MapView(view, origin, cell, scale);
        var mouseLocal = (view.ScreenToWorld(ctx.Gui.MousePosition) - origin) / scale;
        var hover = TileMap2D.LocalToCell(mouseLocal, cell);

        DrawGrid(ctx, grid, hover, toScreen);
        if (ShowCollision) DrawCollision(ctx, map, set, cell, pos, scale);
        if (Tool == TileTool.Select) return;

        var editable = !layer.Locked && !layer.Hidden;
        DrawFootprint(ctx, set, hover, toScreen, editable);
        if (!editable) return;

        var hovered = view.Hovered;
        var clicked = hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left);
        var released = ImGui.IsMouseReleased(ImGuiMouseButton.Left);
        string? refused = null;
        try
        {
            switch (Tool)
            {
                case TileTool.Paint or TileTool.Erase:
                    if (clicked)
                    {
                        BeginStroke(target, map);
                        Brush(grid, hover, hover);
                    }
                    else if (_stroking && hover != _last) Brush(grid, _last, hover);
                    _last = hover;
                    break;
                case TileTool.Rect:
                    if (clicked)
                    {
                        BeginStroke(target, map);
                        _anchor = hover;
                    }
                    else if (_stroking && released)
                        RectFill(grid, _anchor, hover);
                    break;
                case TileTool.Fill:
                    if (clicked)
                    {
                        BeginStroke(target, map);
                        FloodFill(ctx, grid, hover);
                    }
                    break;
                case TileTool.Pick:
                    if (clicked) _anchor = hover;
                    else if (released && hovered) PickFrom(grid, _anchor, hover);
                    break;
            }
        }
        catch (InvalidOperationException e)
        {
            // TileGrid.MaxCells: the layer would grow too large. Refuse this paint; the stroke keeps what it did so far.
            refused = e.Message;
        }
        if (_stroking && released) EndStroke(ctx);
        if (refused != null) ctx.SetStatus("Paint refused: " + refused);
    }

    // ---------------------------------------------------------------- strokes

    private void BeginStroke(Entity entity, in TileMap2D map)
    {
        _stroking = true;
        _strokeEntity = entity;
        _strokeChanged = false;
        _strokeBefore = DeepCopy(map);
    }

    /// <summary>
    /// Ends the stroke as one undoable edit: the entity gets its pre-stroke map back, then the painted map is set through
    /// <see cref="EditorContext.SetComponent{T}"/>, which records both.
    /// </summary>
    private void EndStroke(EditorContext ctx)
    {
        if (!_stroking) return;
        _stroking = false;
        var entity = _strokeEntity;
        _strokeEntity = default;
        if (!_strokeChanged || !entity.IsAlive || !entity.Has<TileMap2D>()) return;
        var after = entity.Get<TileMap2D>();
        entity.Get<TileMap2D>() = _strokeBefore;
        _strokeBefore = default;
        ctx.SetComponent(entity, after);
        ctx.SetStatus(Tool switch
        {
            TileTool.Erase => "Erased tiles",
            TileTool.Rect => "Filled rectangle",
            TileTool.Fill => "Filled area",
            _ => "Painted tiles",
        });
    }

    internal static TileMap2D DeepCopy(in TileMap2D map)
    {
        var copy = map;
        var layers = map.Layers ?? [];
        copy.Layers = new TileMapLayer[layers.Length];
        for (var i = 0; i < layers.Length; i++)
        {
            copy.Layers[i] = layers[i];
            copy.Layers[i].Tiles = layers[i].Tiles?.Clone() ?? new TileGrid();
        }
        return copy;
    }

    /// <summary>Stamps (or erases) along the line from <paramref name="from"/> to <paramref name="to"/>, so fast drags leave no gaps.</summary>
    private void Brush(TileGrid grid, TileCoord from, TileCoord to)
    {
        int x0 = from.X, y0 = from.Y, x1 = to.X, y1 = to.Y;
        int dx = Math.Abs(x1 - x0), dy = -Math.Abs(y1 - y0);
        int sx = x0 < x1 ? 1 : -1, sy = y0 < y1 ? 1 : -1;
        var err = dx + dy;
        while (true)
        {
            StampAt(grid, new TileCoord(x0, y0));
            if (x0 == x1 && y0 == y1) break;
            var e2 = 2 * err;
            if (e2 >= dy) { err += dy; x0 += sx; }
            if (e2 <= dx) { err += dx; y0 += sy; }
        }
    }

    private void StampAt(TileGrid grid, TileCoord at)
    {
        for (var y = 0; y < StampHeight; y++)
            for (var x = 0; x < StampWidth; x++)
            {
                if (Tool == TileTool.Erase)
                {
                    _strokeChanged |= grid.Set(at.X + x, at.Y + y, default);
                    continue;
                }
                var cell = Stamp[y * StampWidth + x];
                if (!cell.IsEmpty) _strokeChanged |= grid.Set(at.X + x, at.Y + y, cell);
            }
    }

    /// <summary>The brush cell for map cell <paramref name="at"/> when the brush is tiled from <paramref name="anchor"/>.</summary>
    private TileCell Pattern(TileCoord anchor, TileCoord at)
    {
        var x = ((at.X - anchor.X) % StampWidth + StampWidth) % StampWidth;
        var y = ((at.Y - anchor.Y) % StampHeight + StampHeight) % StampHeight;
        return Stamp[y * StampWidth + x];
    }

    private void RectFill(TileGrid grid, TileCoord a, TileCoord b)
    {
        var min = new TileCoord(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y));
        var max = new TileCoord(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
        grid.EnsureContains(min, max);
        for (var y = min.Y; y <= max.Y; y++)
            for (var x = min.X; x <= max.X; x++)
            {
                var cell = Pattern(min, new TileCoord(x, y));
                if (!cell.IsEmpty) _strokeChanged |= grid.Set(x, y, cell);
            }
    }

    /// <summary>Fills the 4-connected region of cells equal to the clicked one, inside the layer's bounds.</summary>
    private void FloodFill(EditorContext ctx, TileGrid grid, TileCoord start)
    {
        if (!grid.Contains(start.X, start.Y))
        {
            ctx.SetStatus("Fill works inside the layer's bounds: paint or rectangle-fill there first");
            return;
        }
        var match = grid.Get(start);
        if (StampWidth == 1 && StampHeight == 1 && Stamp[0] == match) return;
        var visited = new bool[grid.Width * grid.Height];
        _fillStack.Clear();
        _fillStack.Push(start);
        while (_fillStack.Count > 0)
        {
            var c = _fillStack.Pop();
            if (!grid.Contains(c.X, c.Y)) continue;
            var index = (c.Y - grid.Origin.Y) * grid.Width + c.X - grid.Origin.X;
            if (visited[index] || grid.Get(c) != match) continue;
            visited[index] = true;
            var cell = Pattern(start, c);
            if (!cell.IsEmpty) _strokeChanged |= grid.Set(c.X, c.Y, cell);
            _fillStack.Push(new TileCoord(c.X + 1, c.Y));
            _fillStack.Push(new TileCoord(c.X - 1, c.Y));
            _fillStack.Push(new TileCoord(c.X, c.Y + 1));
            _fillStack.Push(new TileCoord(c.X, c.Y - 1));
        }
    }

    /// <summary>Takes the cells from <paramref name="a"/> to <paramref name="b"/> as the brush, then switches to Paint.</summary>
    private void PickFrom(TileGrid grid, TileCoord a, TileCoord b)
    {
        var min = new TileCoord(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y));
        var w = Math.Abs(a.X - b.X) + 1;
        var h = Math.Abs(a.Y - b.Y) + 1;
        var stamp = new TileCell[w * h];
        var any = false;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                stamp[y * w + x] = grid.Get(min.X + x, min.Y + y);
                any |= !stamp[y * w + x].IsEmpty;
            }
        if (!any) return;
        Stamp = stamp;
        StampWidth = w;
        StampHeight = h;
        Tool = TileTool.Paint;
    }

    // ---------------------------------------------------------------- overlay

    private void DrawGrid(EditorContext ctx, TileGrid grid, TileCoord hover, in MapView toScreen)
    {
        var gui = ctx.Gui;
        var cellPixels = toScreen.At(new TileCoord(1, 0)).X - toScreen.At(default).X;
        var margin = Config.GridMargin;
        TileCoord min, max;
        if (grid.Width > 0)
        {
            min = new TileCoord(Math.Min(grid.Origin.X, hover.X) - margin, Math.Min(grid.Origin.Y, hover.Y) - margin);
            max = new TileCoord(Math.Max(grid.Origin.X + grid.Width, hover.X + 1) + margin, Math.Max(grid.Origin.Y + grid.Height, hover.Y + 1) + margin);
        }
        else
        {
            min = new TileCoord(hover.X - margin * 2, hover.Y - margin * 2);
            max = new TileCoord(hover.X + margin * 2 + 1, hover.Y + margin * 2 + 1);
        }
        if (MathF.Abs(cellPixels) >= Config.GridMinCellPixels && (max.X - min.X) <= 2048 && (max.Y - min.Y) <= 2048)
        {
            // Clip to the viewport so a big map draws only the lines on screen.
            var vp0 = ctx.Viewport.Position;
            var vp1 = vp0 + ctx.Viewport.Size;
            for (var x = min.X; x <= max.X; x++)
            {
                var a = toScreen.At(new TileCoord(x, min.Y));
                if (a.X < vp0.X || a.X > vp1.X) continue;
                var b = toScreen.At(new TileCoord(x, max.Y));
                gui.DrawLine(new Vector2(a.X, MathF.Max(a.Y, vp0.Y)), new Vector2(b.X, MathF.Min(b.Y, vp1.Y)), Config.GridLine);
            }
            for (var y = min.Y; y <= max.Y; y++)
            {
                var a = toScreen.At(new TileCoord(min.X, y));
                if (a.Y < vp0.Y || a.Y > vp1.Y) continue;
                var b = toScreen.At(new TileCoord(max.X, y));
                gui.DrawLine(new Vector2(MathF.Max(a.X, vp0.X), a.Y), new Vector2(MathF.Min(b.X, vp1.X), b.Y), Config.GridLine);
            }
        }
        if (grid.Width > 0)
            gui.DrawRect(toScreen.At(grid.Origin), toScreen.At(new TileCoord(grid.Origin.X + grid.Width, grid.Origin.Y + grid.Height)), Config.Bounds);
    }

    private void DrawCollision(EditorContext ctx, in TileMap2D map, TileSet set, Vector2 cell, Vector2 pos, Vector2 scale)
    {
        _collisionRects.Clear();
        TileCollision.BuildRects(map, set, cell, _collisionRects, ref _collisionScratch);
        var view = ctx.Viewport;
        foreach (var r in _collisionRects)
        {
            var a = view.WorldToScreen(pos + r.Position * scale);
            var b = view.WorldToScreen(pos + (r.Position + r.Size) * scale);
            ctx.Gui.DrawRectFilled(Vector2.Min(a, b), Vector2.Max(a, b), Config.Collision);
            ctx.Gui.DrawRect(Vector2.Min(a, b), Vector2.Max(a, b), Config.Collision with { A = 200 });
        }
    }

    private void DrawFootprint(EditorContext ctx, TileSet set, TileCoord hover, in MapView toScreen, bool editable)
    {
        if (!ctx.Viewport.Hovered && !_stroking) return;
        var color = !editable || Tool == TileTool.Erase ? Config.EraseHover : Config.Hover;
        TileCoord min = hover, max = hover;
        switch (Tool)
        {
            case TileTool.Paint or TileTool.Erase:
                max = new TileCoord(hover.X + StampWidth - 1, hover.Y + StampHeight - 1);
                if (Tool == TileTool.Paint && editable) DrawStampPreview(set, hover, toScreen);
                break;
            case TileTool.Rect when _stroking:
            case TileTool.Pick when ImGui.IsMouseDown(ImGuiMouseButton.Left):
                min = new TileCoord(Math.Min(_anchor.X, hover.X), Math.Min(_anchor.Y, hover.Y));
                max = new TileCoord(Math.Max(_anchor.X, hover.X), Math.Max(_anchor.Y, hover.Y));
                break;
        }
        var a = toScreen.At(min);
        var b = toScreen.At(new TileCoord(max.X + 1, max.Y + 1));
        ctx.Gui.DrawRect(Vector2.Min(a, b), Vector2.Max(a, b), color, 2f);
    }

    /// <summary>The brush's tiles, translucent, under the cursor.</summary>
    private void DrawStampPreview(TileSet set, TileCoord at, in MapView toScreen)
    {
        var tex = Image(set.Image);
        if (tex.Handle.IsNull || tex.Width == 0 || tex.Height == 0) return;
        var dl = ImGui.GetBackgroundDrawList();
        var size = new Vector2(tex.Width, tex.Height);
        var tint = EditorGui.ToU32(new Color(255, 255, 255, 150));
        for (var y = 0; y < StampHeight; y++)
            for (var x = 0; x < StampWidth; x++)
            {
                var c = Stamp[y * StampWidth + x];
                if (c.IsEmpty) continue;
                var src = set.SourceRect(c.Tile, tex.Width);
                var a = toScreen.At(new TileCoord(at.X + x, at.Y + y));
                var b = toScreen.At(new TileCoord(at.X + x + 1, at.Y + y + 1));
                dl.AddImage(ImGuiRenderer.TextureId(tex.Handle), Vector2.Min(a, b), Vector2.Max(a, b), src.Position / size, (src.Position + src.Size) / size, tint);
            }
    }

    /// <summary>Map cells of the active layer to screen pixels (a struct, so the overlay doesn't allocate per frame).</summary>
    private readonly struct MapView(EditorViewport view, Vector2 origin, Vector2 cell, Vector2 scale)
    {
        public Vector2 At(TileCoord c) => view.WorldToScreen(origin + new Vector2(c.X * cell.X, c.Y * cell.Y) * scale);
    }

    // ---------------------------------------------------------------- keys

    internal static bool Pressed(EditorShortcut shortcut)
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
            Key.Space => ImGuiKey.Space,
            Key.Tab => ImGuiKey.Tab,
            Key.Delete => ImGuiKey.Delete,
            Key.Backspace => ImGuiKey.Backspace,
            _ => ImGuiKey.None,
        };
        return key != ImGuiKey.None && ImGui.IsKeyPressed(key, false);
    }

    /// <summary>Marks a new entity as authored, so scene saves that keep only authored entities include it.</summary>
    internal static void MarkAuthored(Entity e)
    {
        if (!e.Has<Authored>()) e.Add(new Authored());
        foreach (var child in e.Children) MarkAuthored(child);
    }
}

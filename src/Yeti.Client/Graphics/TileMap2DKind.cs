using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Tilemaps;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>
/// Draws Yeti-native <see cref="TileMap2D"/> maps. Each visible layer is one render item, culled to the camera view
/// and drawn cell by cell with the same placement as Tiled layers (TileLayerKind.DrawTile): bottom-aligned
/// oversized tiles, the tileset's tile offset, flips and tile animations (on scaled time).
/// </summary>
/// <remarks>
/// A layer's draw order is the entity's <see cref="DrawOrder"/> with <see cref="TileMapLayer.ZIndex"/> added to its
/// order; at equal order, layers keep list order (the batch key holds entity and layer index) and draw beneath other
/// kinds. The entity's position, scale and rotation apply (unrotated maps take a fast path). The tileset image loads on first draw and stays
/// referenced until shutdown, or until its tileset names another image (then the old one is released, unless another
/// tileset still uses it).
/// </remarks>
internal sealed class TileMap2DKind : RenderableKind<TileMap2DKind.Item>
{
    /// <summary>A tile map layer to draw.</summary>
    internal struct Item
    {
        public TileGrid Grid;
        public TileSet Set;
        public int TextureId;
        public TileLayerTransform Transform;
        public Vector2 Cell;
        public Color Tint;
        public bool Animated;
    }

    private App _app = null!;
    private Textures _textures = null!;
    private Batch2D _batch = null!;
    private DataAssets? _data;
    private readonly Dictionary<string, int> _images = new(StringComparer.Ordinal);
    private readonly Dictionary<int, string> _setImages = new(); // tileset asset id -> the image it drew from
    private readonly Dictionary<TileSet, (TileSetTile[] Tiles, bool Animated)> _animated = new(ReferenceEqualityComparer.Instance);
    private Query<RenderMatrix, TileMap2D> _plain = null!;
    private Query<RenderMatrix, TileMap2D, DrawOrder> _ordered = null!;

    public override void Attach(App app)
    {
        _app = app;
        _textures = app.Resources.Get<Textures>();
        _batch = app.Resources.Get<Batch2D>();
        _plain = app.World.Query<RenderMatrix, TileMap2D>().Without<DrawOrder>();
        _ordered = app.World.Query<RenderMatrix, TileMap2D, DrawOrder>();
    }

    public override void Gather(RenderQueue queue)
    {
        ClearPayload();
        if (_plain.Count == 0 && _ordered.Count == 0) return;
        if (_data == null && !_app.Resources.TryGet(out _data)) return;

        var none = default(DrawOrder);
        foreach (var chunk in _plain.Chunks)
        {
            var ms = chunk.Span1; var ts = chunk.Span2; var es = chunk.Entities;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, ts[i], none, es[i].Id);
        }
        foreach (var chunk in _ordered.Chunks)
        {
            var ms = chunk.Span1; var ts = chunk.Span2; var os = chunk.Span3; var es = chunk.Entities;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, ts[i], os[i], es[i].Id);
        }
    }

    private void Add(RenderQueue queue, in Matrix4x4 m, in TileMap2D map, in DrawOrder order, int entityId)
    {
        var layers = map.Layers;
        if (layers == null || layers.Length == 0) return;
        if (!_data!.TryGet(map.TileSet, out var set) || set == null || set.Image.Length == 0) return;
        if (!map.TryGetCellSize(set, out var cell)) return;
        TrackImage(map.TileSet.Id, set.Image);
        var textureId = Texture(set.Image);
        if (textureId == 0) return;
        var animated = HasAnimation(set);

        var entity = TileLayerTransform.From(m);
        var overhang = new Vector2(set.TileWidth + MathF.Abs(set.TileOffset.X), set.TileHeight + MathF.Abs(set.TileOffset.Y));
        for (var l = 0; l < layers.Length; l++)
        {
            ref readonly var layer = ref layers[l];
            if (layer.Hidden || !(layer.Opacity > 0) || layer.Tiles is not { Width: > 0 } grid) continue;
            var transform = LayerTransform(entity, layer.Offset, grid.Origin, cell);
            transform.Bounds(-overhang, new Vector2(grid.Width, grid.Height) * cell + overhang, out var min, out var max);
            var alpha = (byte)Math.Clamp(MathF.Round(layer.Opacity * 255f), 0f, 255f);
            var payload = AddPayload(new Item
            {
                Grid = grid,
                Set = set,
                TextureId = textureId,
                Transform = transform,
                Cell = cell,
                Tint = new Color(255, 255, 255, alpha),
                Animated = animated,
            });
            var layerOrder = layer.ZIndex == 0 ? order : order with { Order = order.Order + layer.ZIndex };
            queue.Add(Id, payload, layerOrder, (uint)(((entityId & 0xFFF) << 8) | (l & 0xFF)), min, max);
        }
    }

    /// <summary>Whether some tile of <paramref name="set"/> has animation frames (cached per tile array).</summary>
    private bool HasAnimation(TileSet set)
    {
        if (_animated.TryGetValue(set, out var known) && ReferenceEquals(known.Tiles, set.Tiles)) return known.Animated;
        var animated = false;
        foreach (var tile in set.Tiles)
            if (tile.Animation is { Length: > 0 }) { animated = true; break; }
        if (_animated.Count > 64) _animated.Clear(); // reloaded sets are new objects: don't keep old ones forever
        _animated[set] = (set.Tiles, animated);
        return animated;
    }

    /// <summary>Releases a tileset's previous image when it now names another one and no other tileset uses it.</summary>
    private void TrackImage(int setId, string image)
    {
        if (_setImages.TryGetValue(setId, out var old) && string.Equals(old, image, StringComparison.Ordinal)) return;
        _setImages[setId] = image;
        if (old == null) return;
        foreach (var other in _setImages.Values)
            if (string.Equals(other, old, StringComparison.Ordinal)) return;
        if (_images.Remove(old, out var id) && id > 0 && _textures.Assets.GetState(id) != LoadState.NotLoaded)
            _textures.Assets.Release(id);
    }

    /// <summary>The texture id for a tileset image, loaded (and referenced) on first use; 0 if it can't be.</summary>
    private int Texture(string image)
    {
        if (_images.TryGetValue(image, out var id)) return id;
        try
        {
            id = _textures.Load(image).Id;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or InvalidDataException or NotSupportedException)
        {
            // Keep the failed asset referenced: it draws as the missing texture and hot reload retries it.
            _app.Log.LogWarning("Could not load tileset image {Path}: {Reason}", image, e.Message);
            id = _textures.Assets.TryGetId<TextureAsset>(image, out var failed) ? failed : 0;
            if (id != 0) _textures.Assets.AddRef(id);
        }
        _images[image] = id;
        return id;
    }

    public override void Draw(ReadOnlySpan<RenderItem> run, in RenderContext context)
    {
        var timeMs = (long)(context.Time * 1000.0);
        foreach (ref readonly var item in run)
            DrawLayer(Payload(item.Payload), context.ViewMin, context.ViewMax, timeMs);
    }

    private void DrawLayer(in Item item, Vector2 viewMin, Vector2 viewMax, long timeMs)
    {
        var texture = _textures.View(item.TextureId); // per draw, so hot reloads apply
        if (!texture.IsValid) return;
        var set = item.Set;
        var grid = item.Grid;
        var cell = item.Cell;
        var overhang = new Vector2(set.TileWidth + MathF.Abs(set.TileOffset.X), set.TileHeight + MathF.Abs(set.TileOffset.Y));
        if (!item.Transform.TryVisibleCells(viewMin, viewMax, cell, overhang / cell, out var lo, out var hi)) return;
        var x0 = Math.Max(0, (int)MathF.Floor(lo.X));
        var y0 = Math.Max(0, (int)MathF.Floor(lo.Y));
        var x1 = Math.Min(grid.Width - 1, (int)MathF.Ceiling(hi.X));
        var y1 = Math.Min(grid.Height - 1, (int)MathF.Ceiling(hi.Y));
        if (x0 > x1 || y0 > y1) return;

        var columns = set.ColumnsFor(texture.Width);
        var count = set.CountFor(texture.Width, texture.Height);
        var animated = item.Animated;
        var cells = grid.Cells;
        for (var y = y0; y <= y1; y++)
        {
            var row = y * grid.Width;
            for (var x = x0; x <= x1; x++)
            {
                var c = cells[row + x];
                if (c.IsEmpty) continue;
                var tile = c.Tile;
                if (animated) tile = Frame(set, tile, timeMs);
                if (count > 0 && tile >= count) continue;
                var src = SourceRect(set, tile, columns);
                TileLayerKind.DrawTile(_batch, texture, src, c.FlipH, c.FlipV, c.FlipD, set.TileOffset, item.Transform, item.Tint, x, y, cell);
            }
        }
    }

    /// <summary>Where a layer's cell (0, 0) of grid origin is drawn: the map's position plus the layer offset and grid origin, scaled.</summary>
    internal static Vector2 LayerOrigin(Vector2 position, Vector2 scale, Vector2 layerOffset, TileCoord gridOrigin, Vector2 cell) =>
        LayerTransform(new TileLayerTransform(position, scale, 0f), layerOffset, gridOrigin, cell).Position;

    /// <summary>A layer's transform: the map entity's, moved (along the entity's rotated axes) to the layer's cell (0, 0).</summary>
    internal static TileLayerTransform LayerTransform(in TileLayerTransform entity, Vector2 layerOffset, TileCoord gridOrigin, Vector2 cell) =>
        new(entity.ToWorld(layerOffset + new Vector2(gridOrigin.X, gridOrigin.Y) * cell), entity.Scale, entity.Degrees);

    /// <summary>Tile <paramref name="tile"/>'s rectangle in the tileset image of <paramref name="columns"/> columns.</summary>
    internal static Rect SourceRect(TileSet set, int tile, int columns) => new(
        set.Margin + tile % columns * (set.TileWidth + set.Spacing),
        set.Margin + tile / columns * (set.TileHeight + set.Spacing),
        set.TileWidth, set.TileHeight);

    private static int Frame(TileSet set, int tile, long timeMs)
    {
        var frames = set.GetAnimation(tile);
        if (frames.IsEmpty) return tile;
        var total = 0;
        foreach (var f in frames) total += Math.Max(0, f.DurationMs);
        if (total <= 0) return tile;
        var t = (int)(timeMs % total);
        foreach (var f in frames)
        {
            if (t < f.DurationMs) return f.Tile;
            t -= Math.Max(0, f.DurationMs);
        }
        return frames[^1].Tile;
    }

    /// <summary>Releases the tileset image references. Called at shutdown, before the textures unload.</summary>
    internal void Shutdown()
    {
        foreach (var id in _images.Values)
            if (id > 0 && _textures.Assets.GetState(id) != LoadState.NotLoaded) _textures.Assets.Release(id);
        _images.Clear();
        _setImages.Clear();
        _animated.Clear();
    }
}

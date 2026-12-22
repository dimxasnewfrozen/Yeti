using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Tiled;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>
/// Draws the tile layers spawned by <see cref="TileMaps.Spawn"/> (entities with <see cref="TileLayerRef"/>). Active
/// whenever such entities exist; the <see cref="TileMaps"/> resource is looked up on first use.
/// </summary>
/// <remarks>
/// <para>Each layer is one render item (one sort key), so a layer draws as a whole: with the same
/// <see cref="DrawOrder"/>, a map's layers keep their Tiled order (the batch key holds map and layer index) and draw
/// beneath other kinds. Only the cells inside the camera's view are drawn.</para>
/// <para>The layer entity's <c>RenderMatrix</c> gives the position (which already includes the layer offset), scale
/// and rotation. An unrotated layer takes a fast path (no trigonometry per tile); a rotated one turns each tile about
/// the layer's position and culls against the view rotated into the layer. Tiles larger than the grid are bottom-aligned to their cell, as in Tiled, and the
/// tileset's tile offset is applied. Flips (including diagonal), layer opacity and visibility, and tile animations
/// (on scaled time) are supported.</para>
/// </remarks>
internal sealed class TileLayerKind : RenderableKind<TileLayerKind.Item>
{
    /// <summary>A tile layer to draw.</summary>
    internal struct Item
    {
        public MapCache Map;
        public TileLayer Layer;
        public TileLayerTransform Transform;
        public Color Tint;
    }

    /// <summary>Resolved drawing data for one tile, filled lazily on first draw.</summary>
    internal struct TileInfo
    {
        public bool Ready;
        public bool Missing;
        public int TextureId;
        public Rect Source;
        public TileFrame[]? Animation;
        public int AnimationMs;
    }

    /// <summary>A tileset's tiles, looked up once with their textures.</summary>
    internal sealed class TilesetCache(Tileset tileset)
    {
        public readonly Tileset Tileset = tileset;
        // Atlas tilesets index by local id; image collections (sparse ids) use the dictionary.
        public readonly TileInfo[]? ByIndex = tileset.ImagePath.Length > 0 ? new TileInfo[Math.Max(0, tileset.TileCount)] : null;
        public readonly Dictionary<int, TileInfo>? ById = tileset.ImagePath.Length > 0 ? null : new();
        /// <summary>Texture references this tileset's resolved tiles hold (one per resolved tile); released with the map cache.</summary>
        public readonly List<int> TextureRefs = [];
    }

    /// <summary>What drawing a loaded map needs, built the first time it is drawn.</summary>
    internal sealed class MapCache(TileMap map)
    {
        public readonly TileMap Map = map;
        public readonly TilesetCache[] Tilesets = CreateTilesets(map);
        /// <summary>The largest tileset tile, in grid cells beyond one, for culling bottom-aligned oversized tiles.</summary>
        public readonly Vector2 Overhang = ComputeOverhang(map);

        private static TilesetCache[] CreateTilesets(TileMap map)
        {
            var sets = new TilesetCache[map.Tilesets.Count];
            for (var i = 0; i < sets.Length; i++) sets[i] = new TilesetCache(map.Tilesets[i]);
            return sets;
        }

        private static Vector2 ComputeOverhang(TileMap map)
        {
            var extra = Vector2.Zero;
            foreach (var ts in map.Tilesets)
                extra = Vector2.Max(extra, new Vector2(
                    ts.TileWidth + MathF.Abs(ts.TileOffset.X),
                    ts.TileHeight + MathF.Abs(ts.TileOffset.Y)));
            return extra;
        }

        /// <summary>Drops the texture references the resolved tiles hold, so the images can unload.</summary>
        public void Release(AssetServer assets)
        {
            foreach (var set in Tilesets)
            {
                foreach (var id in set.TextureRefs)
                    assets.Release(id);
                set.TextureRefs.Clear();
            }
        }
    }

    private App _app = null!;
    private Batch2D _batch = null!;
    private Textures _textures = null!;
    private TileMaps? _maps;
    private readonly Dictionary<int, MapCache> _cache = new();
    private Query<RenderMatrix, TileLayerRef> _plain = null!;
    private Query<RenderMatrix, TileLayerRef, DrawOrder> _ordered = null!;

    public override void Attach(App app)
    {
        _app = app;
        _textures = app.Resources.Get<Textures>();
        _batch = app.Resources.Get<Batch2D>();
        _plain = app.World.Query<RenderMatrix, TileLayerRef>().Without<DrawOrder>();
        _ordered = app.World.Query<RenderMatrix, TileLayerRef, DrawOrder>();
    }

    public override void Gather(RenderQueue queue)
    {
        ClearPayload();
        ReleaseUnloadedMaps(); // also after the last layer entity is gone
        if (_plain.Count == 0 && _ordered.Count == 0) return;
        if (_maps == null && !_app.Resources.TryGet(out _maps)) return;

        var none = default(DrawOrder);
        foreach (var chunk in _plain.Chunks)
        {
            var ms = chunk.Span1; var ls = chunk.Span2;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, ls[i], none);
        }
        foreach (var chunk in _ordered.Chunks)
        {
            var ms = chunk.Span1; var ls = chunk.Span2; var os = chunk.Span3;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, ls[i], os[i]);
        }
    }

    private void Add(RenderQueue queue, in Matrix4x4 m, in TileLayerRef layerRef, in DrawOrder order)
    {
        if (!_maps!.TryGet(layerRef.Map, out var map)) return;
        if ((uint)layerRef.LayerIndex >= (uint)map.TileLayers.Count) return;
        var layer = map.TileLayers[layerRef.LayerIndex];
        if (!layer.Visible || !(layer.Opacity > 0)) return;

        if (!_cache.TryGetValue(layerRef.Map.Id, out var cache) || cache.Map != map)
        {
            cache?.Release(_textures.Assets); // a map reload: the new cache loads its tile textures again
            _cache[layerRef.Map.Id] = cache = new MapCache(map);
        }

        var transform = TileLayerTransform.From(m);
        var cell = new Vector2(map.TileWidth, map.TileHeight);
        // Bottom-aligned oversized tiles reach up and right of their cell; tile offsets reach either way.
        transform.Bounds(-cache.Overhang, new Vector2(layer.Width, layer.Height) * cell + cache.Overhang, out var min, out var max);

        var alpha = (byte)Math.Clamp(MathF.Round(layer.Opacity * 255f), 0f, 255f);
        var payload = AddPayload(new Item
        {
            Map = cache,
            Layer = layer,
            Transform = transform,
            Tint = new Color(255, 255, 255, alpha),
        });
        queue.Add(Id, payload, order, (uint)(((layerRef.Map.Id & 0xFFF) << 8) | (layerRef.LayerIndex & 0xFF)), min, max);
    }

    public override void Draw(ReadOnlySpan<RenderItem> run, in RenderContext context)
    {
        var timeMs = (long)(context.Time * 1000.0);
        foreach (ref readonly var item in run)
            DrawLayer(Payload(item.Payload), context.ViewMin, context.ViewMax, timeMs);
    }

    private void DrawLayer(in Item item, Vector2 viewMin, Vector2 viewMax, long timeMs)
    {
        var map = item.Map.Map;
        var layer = item.Layer;
        var cell = new Vector2(map.TileWidth, map.TileHeight);
        if (!item.Transform.TryVisibleCells(viewMin, viewMax, cell, item.Map.Overhang / cell, out var lo, out var hi)) return;
        var x0 = Math.Max(0, (int)MathF.Floor(lo.X));
        var y0 = Math.Max(0, (int)MathF.Floor(lo.Y));
        var x1 = Math.Min(layer.Width - 1, (int)MathF.Ceiling(hi.X));
        var y1 = Math.Min(layer.Height - 1, (int)MathF.Ceiling(hi.Y));
        if (x0 > x1 || y0 > y1) return;

        var tiles = layer.Tiles;
        for (var y = y0; y <= y1; y++)
        {
            var row = y * layer.Width;
            for (var x = x0; x <= x1; x++)
            {
                var tile = tiles[row + x];
                if (tile.IsEmpty) continue;
                var set = item.Map.Tilesets[tile.TilesetIndex];
                ref readonly var info = ref Resolve(set, tile.LocalId);
                if (info.Missing) continue;

                ref readonly var shown = ref info;
                if (info.Animation != null)
                {
                    var t = (int)(timeMs % info.AnimationMs);
                    var frameId = info.Animation[^1].LocalId;
                    foreach (var frame in info.Animation)
                    {
                        if (t < frame.DurationMs) { frameId = frame.LocalId; break; }
                        t -= frame.DurationMs;
                    }
                    shown = ref Resolve(set, frameId);
                    if (shown.Missing) continue;
                }

                var texture = _textures.View(shown.TextureId); // per draw, so hot reloads apply; the missing texture while failed
                if (!texture.IsValid) continue;
                DrawTile(_batch, texture, shown.Source, tile, set.Tileset.TileOffset, item, x, y, cell);
            }
        }
    }

    private static void DrawTile(Batch2D b, in TextureView texture, Rect source, TileRef tile, Vector2 tileOffset, in Item item,
        int x, int y, Vector2 cell) =>
        DrawTile(b, texture, source, tile.FlipH, tile.FlipV, tile.FlipD, tileOffset, item.Transform, item.Tint, x, y, cell);

    /// <summary>
    /// Draws one tile at layer cell (<paramref name="x"/>, <paramref name="y"/>) the way Tiled places it. Shared with
    /// <see cref="TileMap2DKind"/>, so Yeti-native maps draw exactly like Tiled layers.
    /// </summary>
    internal static void DrawTile(Batch2D b, in TextureView texture, Rect source, bool flipH, bool flipV, bool flipD, Vector2 tileOffset,
        in TileLayerTransform transform, Color tint, int x, int y, Vector2 cell)
    {
        var p = Place(source, flipH, flipV, flipD, tileOffset, transform, x, y, cell);
        Shapes2D.TexturePro(b, texture, new Rect(p.Source.X, p.Source.Y, p.Source.Width, p.Source.Height),
            new Rect(p.Dest.X, p.Dest.Y, p.Dest.Width, p.Dest.Height), p.Origin, p.Rotation, tint);
    }

    /// <summary><see cref="Place(Rect, bool, bool, bool, Vector2, in TileLayerTransform, int, int, Vector2)"/> for an unrotated layer.</summary>
    internal static TilePlacement Place(Rect source, bool flipH, bool flipV, bool flipD, Vector2 tileOffset,
        Vector2 position, Vector2 scale, int x, int y, Vector2 cell) =>
        Place(source, flipH, flipV, flipD, tileOffset, new TileLayerTransform(position, scale, 0f), x, y, cell);

    /// <summary>
    /// Where DrawTile draws a tile: the (mirrored) source rectangle and the destination, origin and rotation
    /// passed to raylib's DrawTexturePro. Pure, so placement can be tested without a window.
    /// </summary>
    internal static TilePlacement Place(Rect source, bool flipH, bool flipV, bool flipD, Vector2 tileOffset,
        in TileLayerTransform transform, int x, int y, Vector2 cell)
    {
        var tile = (FlipH: flipH, FlipV: flipV, FlipD: flipD);
        var item = (Position: transform.Position, Scale: transform.Scale);
        // Layer-local placement, as Tiled does it: the drawn footprint's bottom-left on the bottom-left of the cell,
        // plus the tileset offset. A diagonal flip transposes the image, so its footprint is h x w, not w x h.
        var w = source.Width;
        var h = source.Height;
        var (footW, footH) = tile.FlipD ? (h, w) : (w, h);
        var center = new Vector2(x * cell.X + footW * 0.5f, (y + 1) * cell.Y - footH * 0.5f) + tileOffset;
        var world = transform.ToWorld(center);
        // The destination stays w x h before rotation; DrawTexturePro rotates it about its center (the origin below),
        // so after a 90/270 degree turn it covers exactly the footW x footH footprint centered on `center`.
        // With a non-uniform layer scale the axes swap under rotation, so scale the pre-rotation size accordingly.
        var size = tile.FlipD ? new Vector2(w * item.Scale.Y, h * item.Scale.X) : new Vector2(w * item.Scale.X, h * item.Scale.Y);

        // Tiled applies diagonal (transpose), then horizontal, then vertical flips. Expressed as raylib's
        // "mirror the source, then rotate clockwise" around the tile center:
        //   D      → rotate 90, mirror Y     D+H → rotate 90
        //   D+V    → rotate 270              D+H+V → rotate 90, mirror X
        bool flipX, flipY;
        var rotation = 0f;
        if (tile.FlipD)
        {
            rotation = 90f;
            (flipX, flipY) = (tile.FlipH, tile.FlipV) switch
            {
                (false, false) => (false, true),
                (true, false) => (false, false),
                (false, true) => (false, false),
                _ => (true, false),
            };
            if (!tile.FlipH && tile.FlipV) rotation = 270f;
        }
        else
        {
            flipX = tile.FlipH;
            flipY = tile.FlipV;
        }

        var src = new Rect(source.X, source.Y, flipX ? -w : w, flipY ? -h : h);
        var dest = new Rect(world.X, world.Y, size.X, size.Y);
        if (transform.Rotated)
        {
            rotation += transform.Degrees; // the tile turns with the layer, about its own center (which ToWorld moved)
            if (rotation >= 360f) rotation -= 360f;
        }
        return new TilePlacement(src, dest, size * 0.5f, rotation);
    }

    /// <summary>Gets (resolving and caching on first use) how to draw tile <paramref name="localId"/>.</summary>
    private ref readonly TileInfo Resolve(TilesetCache set, int localId)
    {
        if (set.ByIndex != null)
        {
            if ((uint)localId >= (uint)set.ByIndex.Length) return ref MissingTile;
            ref var slot = ref set.ByIndex[localId];
            if (!slot.Ready || IsStale(slot)) slot = Load(set, localId, slot);
            return ref slot;
        }

        ref var entry = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(set.ById!, localId, out _);
        if (!entry.Ready || IsStale(entry)) entry = Load(set, localId, entry);
        return ref entry;
    }

    /// <summary>
    /// Whether a cached tile points at a texture that has since been unloaded (<see cref="Textures.Unload"/>). Such
    /// entries are resolved again, which loads the image again under the same id. The cache holds only the asset id
    /// and the tileset's source rectangle, and resolves the GPU texture through the asset server on every draw, so a
    /// hot reload of the image needs nothing here; a reload of the map itself replaces the whole map cache.
    /// </summary>
    private bool IsStale(in TileInfo info) => !info.Missing && _textures.Assets.GetState(info.TextureId) == LoadState.NotLoaded;

    private static readonly TileInfo MissingInfo = new() { Ready = true, Missing = true };

    private static ref readonly TileInfo MissingTile => ref MissingInfo;

    /// <summary>
    /// Drops the cache of each Tiled map that was unloaded, releasing the tile textures it held, so they can unload
    /// too. Unload events arrive one frame late, so a map already loading again under the same id keeps its cache.
    /// </summary>
    internal void ReleaseUnloadedMaps()
    {
        if (_cache.Count == 0) return;
        var assets = _textures.Assets;
        foreach (var e in assets.Events)
        {
            if (e.Kind != AssetEventKind.Unloaded || !e.Is<TileMap>() || assets.GetState(e.Id) != LoadState.NotLoaded) continue;
            if (!_cache.Remove(e.Id, out var cache)) continue;
            cache.Release(assets);
        }
    }

    /// <summary>Test support: the maps with a texture cache.</summary>
    internal int CachedMapCount => _cache.Count;

    /// <summary>Test support: uses <paramref name="textures"/> without attaching to an app (the cache only).</summary>
    internal void AttachForTest(Textures textures) => _textures = textures;

    /// <summary>Test support: caches <paramref name="map"/> under <paramref name="id"/> as its first draw would (tiles resolve lazily).</summary>
    internal void CacheForTest(TileMap map, int id) => _cache[id] = new MapCache(map);

    /// <summary>Releases every texture reference the map caches hold. Called at shutdown, before the textures unload.</summary>
    internal void Shutdown()
    {
        foreach (var cache in _cache.Values)
            cache.Release(_textures.Assets);
        _cache.Clear();
    }

    private TileInfo Load(TilesetCache set, int localId, in TileInfo previous)
    {
        // A stale entry's texture was force-unloaded, which dropped all its references, so stop counting that one.
        if (previous.Ready && !previous.Missing) set.TextureRefs.Remove(previous.TextureId);
        var tileset = set.Tileset;
        var info = new TileInfo { Ready = true };
        if (!tileset.ContainsTile(localId)) { info.Missing = true; return info; }
        var path = tileset.GetTileImagePath(localId);
        try
        {
            info.TextureId = path.Length > 0 ? _textures.Load(path).Id : 0;
            if (info.TextureId != 0) set.TextureRefs.Add(info.TextureId);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or InvalidDataException or NotSupportedException)
        {
            // Keep the failed asset referenced: it draws as the missing texture, and hot reload retries it when the
            // file is fixed.
            _app.Log.LogWarning("Could not load tile image {Path}: {Reason}", path, e.Message);
            info.TextureId = _textures.Assets.TryGetId<TextureAsset>(path, out var failed) ? failed : 0;
            if (info.TextureId != 0)
            {
                _textures.Assets.AddRef(info.TextureId);
                set.TextureRefs.Add(info.TextureId);
            }
        }
        if (info.TextureId == 0) { info.Missing = true; return info; }

        var r = tileset.SourceRect(localId);
        info.Source = new Rect(r.X, r.Y, r.Width, r.Height);
        var animation = tileset.GetAnimation(localId);
        if (!animation.IsEmpty)
        {
            var total = 0;
            foreach (var f in animation) total += Math.Max(0, f.DurationMs);
            if (total > 0)
            {
                info.Animation = animation.ToArray();
                info.AnimationMs = total;
            }
        }
        return info;
    }
}

/// <summary>
/// A tile layer's placement in the world: position, scale and rotation, taken from its <c>RenderMatrix</c>. Points are
/// layer-local (unscaled pixels from the layer origin, y down). An unrotated layer (<see cref="Rotated"/> false) skips
/// all trigonometry.
/// </summary>
internal readonly struct TileLayerTransform
{
    public readonly Vector2 Position;
    public readonly Vector2 Scale;

    /// <summary>The rotation in degrees (raylib's sense: clockwise on screen with y down).</summary>
    public readonly float Degrees;

    private readonly float _cos, _sin;

    /// <summary>Whether the layer is rotated at all; false is the fast path.</summary>
    public bool Rotated => _sin != 0f || _cos != 1f;

    public TileLayerTransform(Vector2 position, Vector2 scale, float degrees)
    {
        Position = position;
        Scale = scale;
        if (degrees == 0f || !float.IsFinite(degrees))
        {
            Degrees = 0f;
            _cos = 1f;
            _sin = 0f;
            return;
        }
        Degrees = degrees;
        var radians = degrees * (MathF.PI / 180f);
        (_sin, _cos) = MathF.SinCos(radians);
    }

    /// <summary>The layer transform of a render matrix: its translation, axis lengths and X-axis angle (see <see cref="RenderMath"/>).</summary>
    public static TileLayerTransform From(in Matrix4x4 m)
    {
        var degrees = m.M12 == 0f && m.M11 >= 0f ? 0f : RenderMath.RotationDegrees(m);
        return new TileLayerTransform(new Vector2(m.M41, m.M42), RenderMath.Scale(m), degrees);
    }

    /// <summary>The world point of layer-local <paramref name="local"/>.</summary>
    public Vector2 ToWorld(Vector2 local)
    {
        var s = local * Scale;
        return Rotated ? Position + new Vector2(s.X * _cos - s.Y * _sin, s.X * _sin + s.Y * _cos) : Position + s;
    }

    /// <summary>The scaled layer-local offset of world point <paramref name="world"/> (ToWorld's inverse, before the scale).</summary>
    private Vector2 ToScaledLocal(Vector2 world)
    {
        var d = world - Position;
        return Rotated ? new Vector2(d.X * _cos + d.Y * _sin, -d.X * _sin + d.Y * _cos) : d;
    }

    /// <summary>The world AABB of the layer-local box <paramref name="localMin"/>..<paramref name="localMax"/>.</summary>
    public void Bounds(Vector2 localMin, Vector2 localMax, out Vector2 min, out Vector2 max)
    {
        var c0 = ToWorld(localMin);
        var c1 = ToWorld(localMax);
        if (!Rotated)
        {
            min = Vector2.Min(c0, c1);
            max = Vector2.Max(c0, c1);
            return;
        }
        var c2 = ToWorld(new Vector2(localMax.X, localMin.Y));
        var c3 = ToWorld(new Vector2(localMin.X, localMax.Y));
        min = Vector2.Min(Vector2.Min(c0, c1), Vector2.Min(c2, c3));
        max = Vector2.Max(Vector2.Max(c0, c1), Vector2.Max(c2, c3));
    }

    /// <summary>
    /// The range of cells (fractional, widened by <paramref name="pad"/> cells) that the world view rectangle covers,
    /// in layer cell coordinates. False when the layer has no area (a zero scale or cell).
    /// </summary>
    public bool TryVisibleCells(Vector2 viewMin, Vector2 viewMax, Vector2 cell, Vector2 pad, out Vector2 lo, out Vector2 hi)
    {
        var scaledCell = cell * Scale;
        if (!(scaledCell.X > 0) || !(scaledCell.Y > 0))
        {
            lo = hi = default;
            return false;
        }
        Vector2 a, b;
        if (!Rotated)
        {
            a = ToScaledLocal(viewMin);
            b = ToScaledLocal(viewMax);
        }
        else
        {
            var c0 = ToScaledLocal(viewMin);
            var c1 = ToScaledLocal(viewMax);
            var c2 = ToScaledLocal(new Vector2(viewMax.X, viewMin.Y));
            var c3 = ToScaledLocal(new Vector2(viewMin.X, viewMax.Y));
            a = Vector2.Min(Vector2.Min(c0, c1), Vector2.Min(c2, c3));
            b = Vector2.Max(Vector2.Max(c0, c1), Vector2.Max(c2, c3));
        }
        lo = a / scaledCell - pad;
        hi = b / scaledCell + pad;
        return true;
    }
}

/// <summary>The arguments of one tile's DrawTexturePro call (see <c>TileLayerKind.Place</c>).</summary>
internal readonly record struct TilePlacement(Rect Source, Rect Dest, Vector2 Origin, float Rotation);

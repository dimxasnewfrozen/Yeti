using System.Numerics;
using Yeti.Assets;
using DT = DotTiled;

namespace Yeti.Tiled;

/// <summary>Converts DotTiled's model into Yeti's. The only place DotTiled types are used.</summary>
internal static class TiledLoader
{
    private const uint GidMask = 0x0FFFFFFF;

    /// <summary>
    /// Loads the map at <paramref name="fullPath"/>, reading it and its external tilesets through
    /// <paramref name="context"/>'s file provider (the disk without one), and declares the tilesets as dependencies.
    /// </summary>
    public static TileMap Load(string fullPath, AssetLoadContext? context = null)
    {
        var exists = context != null ? context.Exists(fullPath) : File.Exists(fullPath);
        if (!exists)
            throw new FileNotFoundException($"Tiled map not found: {fullPath}", fullPath);
        var ext = Path.GetExtension(fullPath).ToLowerInvariant();
        if (ext is not (".tmx" or ".tmj" or ".json"))
            throw new NotSupportedException($"Unknown Tiled map extension '{ext}' ({fullPath}); expected .tmx or .tmj.");

        DT.Map map;
        try
        {
            var loader = context != null
                ? DT.Serialization.Loader.DefaultWith(resourceReader: new ProviderReader(context))
                : DT.Serialization.Loader.Default();
            map = loader.LoadMap(fullPath);
        }
        catch (Exception e) when (e is not (FileNotFoundException or DirectoryNotFoundException))
        {
            throw new InvalidDataException($"Could not read Tiled map {fullPath}: {e.Message}", e);
        }

        if (map.Infinite)
            throw new NotSupportedException($"Infinite Tiled maps are not supported ({fullPath}).");
        if (map.Orientation != DT.MapOrientation.Orthogonal)
            throw new NotSupportedException($"Only orthogonal Tiled maps are supported; {fullPath} is {map.Orientation}.");

        var mapDir = Path.GetDirectoryName(fullPath)!;
        // External tilesets (.tsx/.tsj) are separate files: changing one reloads the map.
        if (context != null)
            foreach (var ts in map.Tilesets)
                if (ts.Source.HasValue && !string.IsNullOrEmpty(ts.Source.Value))
                    context.Dependency(Path.Combine(mapDir, ts.Source.Value));
        var tilesets = new Tileset[map.Tilesets.Count];
        for (var i = 0; i < tilesets.Length; i++)
            tilesets[i] = ConvertTileset(map.Tilesets[i], mapDir);
        // Sorted copy of first gids for lookup (Tiled writes them ascending, but don't rely on it).
        var byGid = Enumerable.Range(0, tilesets.Length).OrderBy(i => tilesets[i].FirstGid).ToArray();

        var ctx = new Context(map, tilesets, byGid, fullPath);
        var tileLayers = new List<TileLayer>();
        var objectLayers = new List<ObjectLayer>();
        Flatten(ctx, map.Layers, Vector2.Zero, 1f, true, tileLayers, objectLayers);

        return new TileMap(fullPath, map.Class ?? "", map.Width, map.Height, map.TileWidth, map.TileHeight,
            ConvertProperties(map.Properties), tileLayers.ToArray(), objectLayers.ToArray(), tilesets);
    }

    /// <summary>The map being converted: its tilesets, and which tileset each global tile id belongs to.</summary>
    private sealed record Context(DT.Map Map, Tileset[] Tilesets, int[] ByGid, string Path);

    /// <summary>Gives DotTiled the map and its tilesets from the asset server's file provider.</summary>
    private sealed class ProviderReader(AssetLoadContext context) : DT.Serialization.IResourceReader
    {
        public string Read(string resourcePath)
        {
            using var reader = new StreamReader(context.OpenRead(context.Resolve(resourcePath)), System.Text.Encoding.UTF8);
            return reader.ReadToEnd();
        }
    }

    private static void Flatten(Context ctx, List<DT.BaseLayer> layers, Vector2 offset, float opacity, bool visible,
        List<TileLayer> tileLayers, List<ObjectLayer> objectLayers)
    {
        foreach (var layer in layers)
        {
            var o = offset + new Vector2(layer.OffsetX, layer.OffsetY);
            var a = opacity * layer.Opacity;
            var v = visible && layer.Visible;
            switch (layer)
            {
                case DT.Group group:
                    Flatten(ctx, group.Layers, o, a, v, tileLayers, objectLayers);
                    break;
                case DT.TileLayer tl:
                    tileLayers.Add(ConvertTileLayer(ctx, tl, o, a, v));
                    break;
                case DT.ObjectLayer ol:
                    objectLayers.Add(ConvertObjectLayer(ctx, ol, o, a, v));
                    break;
                default:
                    break; // image layers are not supported yet; skipped
            }
        }
    }

    private static TileLayer ConvertTileLayer(Context ctx, DT.TileLayer layer, Vector2 offset, float opacity, bool visible)
    {
        var tiles = new TileRef[layer.Width * layer.Height];
        if (layer.Data.HasValue && layer.Data.Value.GlobalTileIDs.HasValue)
        {
            var gids = layer.Data.Value.GlobalTileIDs.Value;
            var flags = layer.Data.Value.FlippingFlags.HasValue ? layer.Data.Value.FlippingFlags.Value : null;
            var n = Math.Min(gids.Length, tiles.Length);
            for (var i = 0; i < n; i++)
                tiles[i] = Decode(ctx, gids[i], flags != null && i < flags.Length ? flags[i] : DT.FlippingFlags.None);
        }
        return new TileLayer(layer.Name ?? "", layer.Class ?? "", visible, opacity, offset,
            ConvertProperties(layer.Properties), layer.Width, layer.Height, tiles);
    }

    private static ObjectLayer ConvertObjectLayer(Context ctx, DT.ObjectLayer layer, Vector2 offset, float opacity, bool visible)
    {
        var objects = new TiledObject[layer.Objects.Count];
        for (var i = 0; i < objects.Length; i++)
            objects[i] = ConvertObject(ctx, layer.Objects[i], offset);
        return new ObjectLayer(layer.Name ?? "", layer.Class ?? "", visible, opacity, offset,
            ConvertProperties(layer.Properties), objects);
    }

    private static TiledObject ConvertObject(Context ctx, DT.Object obj, Vector2 layerOffset)
    {
        var kind = TiledObjectKind.Rect;
        var tile = TileRef.Empty;
        Vector2[] points = [];
        switch (obj)
        {
            case DT.EllipseObject: kind = TiledObjectKind.Ellipse; break;
            case DT.PointObject: kind = TiledObjectKind.Point; break;
            case DT.PolygonObject p: kind = TiledObjectKind.Polygon; points = p.Points.ToArray(); break;
            case DT.PolylineObject p: kind = TiledObjectKind.Polyline; points = p.Points.ToArray(); break;
            case DT.TileObject t: kind = TiledObjectKind.Tile; tile = Decode(ctx, t.GID, t.FlippingFlags); break;
        }
        return new TiledObject(
            obj.ID.HasValue ? (int)obj.ID.Value : 0,
            obj.Name ?? "",
            obj.Type ?? "",
            kind,
            layerOffset + new Vector2(obj.X, obj.Y),
            new Vector2(obj.Width, obj.Height),
            obj.Rotation * (MathF.PI / 180f),
            obj.Visible,
            tile,
            points,
            ConvertProperties(obj.Properties));
    }

    private static TileRef Decode(Context ctx, uint rawGid, DT.FlippingFlags flags)
    {
        // DotTiled already splits the flip bits off; mask again in case a reader leaves them in.
        var gid = rawGid & GidMask;
        if (gid == 0) return TileRef.Empty;
        const uint h = 0x80000000, v = 0x40000000, d = 0x20000000;
        var flipH = (flags & DT.FlippingFlags.FlippedHorizontally) != 0 || (rawGid & h) != 0;
        var flipV = (flags & DT.FlippingFlags.FlippedVertically) != 0 || (rawGid & v) != 0;
        var flipD = (flags & DT.FlippingFlags.FlippedDiagonally) != 0 || (rawGid & d) != 0;

        for (var k = ctx.ByGid.Length - 1; k >= 0; k--)
        {
            var index = ctx.ByGid[k];
            var first = ctx.Tilesets[index].FirstGid;
            if (gid >= first)
                return new TileRef(index, (int)(gid - first), flipH, flipV, flipD);
        }
        throw new InvalidDataException($"Tile gid {gid} in {ctx.Path} belongs to no tileset.");
    }

    private static Tileset ConvertTileset(DT.Tileset ts, string mapDir)
    {
        // Image paths are relative to the file that declares them: the external tileset, or the map.
        var baseDir = mapDir;
        if (ts.Source.HasValue && !string.IsNullOrEmpty(ts.Source.Value))
            baseDir = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(mapDir, ts.Source.Value))) ?? mapDir;

        var imagePath = "";
        var imageSize = Vector2.Zero;
        if (ts.Image.HasValue)
        {
            var image = ts.Image.Value;
            imagePath = ResolveImage(baseDir, image);
            imageSize = new Vector2(image.Width.HasValue ? image.Width.Value : 0, image.Height.HasValue ? image.Height.Value : 0);
        }

        var tiles = new Dictionary<int, Tileset.TileData>(ts.Tiles.Count);
        foreach (var t in ts.Tiles)
        {
            var data = new Tileset.TileData
            {
                Class = t.Type ?? "",
                Properties = ConvertProperties(t.Properties),
                Animation = t.Animation.Select(f => new TileFrame((int)f.TileID, f.Duration)).ToArray(),
            };
            if (t.Image.HasValue)
            {
                var image = t.Image.Value;
                data.HasOwnImage = true;
                data.ImagePath = ResolveImage(baseDir, image);
                var iw = image.Width.HasValue ? image.Width.Value : 0;
                var ih = image.Height.HasValue ? image.Height.Value : 0;
                data.Rect = new Rect(t.X, t.Y, t.Width > 0 ? t.Width : iw, t.Height > 0 ? t.Height : ih);
            }
            tiles[(int)t.ID] = data;
        }

        var offset = ts.TileOffset.HasValue ? new Vector2(ts.TileOffset.Value.X, ts.TileOffset.Value.Y) : Vector2.Zero;
        var firstGid = ts.FirstGID.HasValue ? (int)ts.FirstGID.Value : 1;
        return new Tileset(ts.Name ?? "", ts.Class ?? "", imagePath, imageSize, ts.TileWidth, ts.TileHeight,
            ts.Columns, ts.Spacing, ts.Margin, ts.TileCount, offset, ConvertProperties(ts.Properties), tiles, firstGid);
    }

    private static string ResolveImage(string baseDir, DT.Image image) =>
        image.Source.HasValue && !string.IsNullOrEmpty(image.Source.Value)
            ? Path.GetFullPath(Path.Combine(baseDir, image.Source.Value))
            : "";

    private static TiledProperties ConvertProperties(IEnumerable<DT.IProperty>? props)
    {
        if (props == null) return TiledProperties.Empty;
        Dictionary<string, TiledProperties.Value>? values = null;
        foreach (var p in props)
        {
            TiledProperties.Value value;
            switch (p)
            {
                case DT.BoolProperty b: value = new(TiledProperties.Kind.Bool, b.Value ? 1 : 0, null, null); break;
                case DT.IntProperty i: value = new(TiledProperties.Kind.Int, i.Value, null, null); break;
                case DT.FloatProperty f: value = new(TiledProperties.Kind.Float, f.Value, null, null); break;
                case DT.StringProperty s: value = new(TiledProperties.Kind.String, 0, s.Value ?? "", null); break;
                case DT.FileProperty fp: value = new(TiledProperties.Kind.File, 0, fp.Value ?? "", null); break;
                case DT.ObjectProperty o: value = new(TiledProperties.Kind.Object, o.Value, null, null); break;
                case DT.ColorProperty c: value = new(TiledProperties.Kind.Color, c.Value.HasValue ? PackColor(c.Value.Value) : 0, null, null); break;
                case DT.EnumProperty e: value = new(TiledProperties.Kind.Enum, 0, string.Join(",", e.Value), null); break;
                case DT.ClassProperty cl: value = new(TiledProperties.Kind.Class, 0, null, ConvertProperties(cl.Value)); break;
                default: continue;
            }
            (values ??= new Dictionary<string, TiledProperties.Value>(StringComparer.Ordinal))[p.Name] = value;
        }
        return values == null ? TiledProperties.Empty : new TiledProperties(values);
    }

    private static uint PackColor(DT.TiledColor c) =>
        (uint)c.R << 24 | (uint)c.G << 16 | (uint)c.B << 8 | c.A;
}

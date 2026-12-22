using System.Numerics;
using Box2D.NET;
using Yeti.Assets;
using Yeti.Tilemaps;
using Yeti.Transforms;
using static Box2D.NET.B2Bodies;
using static Box2D.NET.B2Geometries;
using static Box2D.NET.B2MathFunction;
using static Box2D.NET.B2Shapes;
using static Box2D.NET.B2Types;
using static Box2D.NET.B2Worlds;

namespace Yeti.Physics2D;

/// <summary>Tile collision: one static body per <see cref="TileMap2D"/> with collision layers (see <see cref="TileCollider2D"/>).</summary>
/// <remarks>
/// The shapes are built per chunk of <see cref="TileChunkSize"/> × <see cref="TileChunkSize"/> map cells per layer
/// (boxes are merged inside a chunk, not across chunks). When a grid changes, each chunk's solid cells are compared with
/// what its shapes were built from, and only chunks that differ are rebuilt; bodies resting elsewhere keep their
/// contacts and see no exit/enter events. A change of the cell size, the collider settings or a layer's offset rebuilds
/// that whole map (or layer). Comparing costs O(cells) per change, without allocating once the chunks exist.
/// </remarks>
public sealed partial class PhysicsWorld2D
{
    /// <summary>The side of a tile collision chunk, in cells: the unit that is rebuilt when tiles change.</summary>
    internal const int TileChunkSize = 16;

    /// <summary>16×16 cells' solid mask and the shapes merged from it.</summary>
    private sealed class TileChunk
    {
        public ulong M0, M1, M2, M3; // solid cells, bit (y * 16 + x)
        public readonly List<B2ShapeId> Shapes = [];
        public int Stamp;
    }

    /// <summary>A tile map's static body and its chunks.</summary>
    private sealed class TileBody
    {
        public Entity Entity;
        public B2BodyId Body;
        public readonly Dictionary<(int Layer, int X, int Y), TileChunk> Chunks = new();
        public readonly List<(int Layer, int X, int Y)> Stale = [];
        public int Stamp;
        public int BuildStamp;
        // What the shapes were built from; any difference updates them.
        public TileMapLayer[] Layers = [];
        public int[] Versions = [];
        public TileSet? Set;
        public int SetRevision;
        public Vector2 Cell;
        public TileCollider2D Collider;
        // The pose pushed to the body.
        public Vector2 Position;
        public float Rotation;
    }

    private Query<TileMap2D, Transform2D>? _tileQuery;
    private DataAssets? _dataAssets;
    private readonly List<TileBody> _tileBodies = [];
    private readonly Dictionary<int, TileBody> _tileBodyByEntityId = new();
    private readonly List<Rect> _tileRects = [];
    private bool[]? _tileScratch; // one chunk's open cells

    /// <summary>Set by the plugin: whether tile collision is on, and where tilesets load from.</summary>
    internal void ConfigureTiles(bool enabled, DataAssets? dataAssets)
    {
        _dataAssets = dataAssets;
        _tileQuery = enabled ? _world.Query<TileMap2D, Transform2D>() : null;
    }

    /// <summary>The number of tile maps that currently have a collision body.</summary>
    public int TileBodyCount => _tileBodies.Count;

    /// <summary>Creates, rebuilds, moves and removes tile bodies to match the tile maps. Part of <see cref="SyncBodies"/>.</summary>
    private void SyncTileBodies()
    {
        if (_tileQuery == null)
        {
            if (_tileBodies.Count > 0) ClearTileBodies();
            return;
        }
        foreach (var chunk in _tileQuery.Chunks)
        {
            var maps = chunk.Span1;
            var transforms = chunk.Span2;
            var entities = chunk.Entities;
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var map = ref maps[i];
                if (!HasCollisionLayer(map)) continue;
                var entity = entities[i];
                TileSet? set = null;
                if (_dataAssets != null && map.TileSet.IsValid) _dataAssets.TryGet(map.TileSet, out set);
                if (!map.TryGetCellSize(set, out var cell)) continue;
                var collider = entity.TryGet<TileCollider2D>(out var c) ? c : TileCollider2D.Default;

                if (!_tileBodyByEntityId.TryGetValue(entity.Id, out var body) || !IsSame(body.Entity, entity))
                {
                    if (body != null) RemoveTileBody(body);
                    body = new TileBody { Entity = entity };
                    _tileBodies.Add(body);
                    _tileBodyByEntityId[entity.Id] = body;
                }
                body.Stamp = _stamp;

                var parented = TryGetParentWorld(entity, out var parentWorld);
                LocalToWorld(transforms[i], parented, parentWorld, out var position, out var rotation);
                if (!b2Body_IsValid(body.Body))
                {
                    var def = b2DefaultBodyDef();
                    def.type = B2BodyType.b2_staticBody;
                    def.position = ToMeters(position);
                    def.rotation = b2MakeRot(rotation);
                    def.userData = B2UserData.Signed(entity.Id);
                    body.Body = b2CreateBody(_worldId, def);
                    body.Position = position;
                    body.Rotation = rotation;
                    DestroyChunks(body, -1); // shapes of a body that no longer exists
                    body.Layers = []; // forces a build below
                }
                else if (position != body.Position || rotation != body.Rotation)
                {
                    b2Body_SetTransform(body.Body, ToMeters(position), b2MakeRot(rotation));
                    body.Position = position;
                    body.Rotation = rotation;
                }

                if (Changed(body, map, set, cell, collider)) RebuildTileShapes(body, map, set, cell, collider);
            }
        }

        for (var i = _tileBodies.Count - 1; i >= 0; i--)
            if (_tileBodies[i].Stamp != _stamp) RemoveTileBody(_tileBodies[i]);
    }

    private static bool HasCollisionLayer(in TileMap2D map)
    {
        var layers = map.Layers;
        if (layers == null) return false;
        foreach (ref readonly var layer in layers.AsSpan())
            if (layer.Collision) return true;
        return false;
    }

    private static bool Changed(TileBody body, in TileMap2D map, TileSet? set, Vector2 cell, in TileCollider2D collider)
    {
        if (body.Set != set || (set != null && set.Revision != body.SetRevision) || body.Cell != cell || !body.Collider.SameAs(collider))
            return true;
        var layers = map.Layers;
        if (layers.Length != body.Layers.Length) return true;
        for (var i = 0; i < layers.Length; i++)
        {
            ref readonly var now = ref layers[i];
            ref readonly var was = ref body.Layers[i];
            if (now.Collision != was.Collision) return true;
            if (!now.Collision) continue;
            if (!ReferenceEquals(now.Tiles, was.Tiles) || now.Offset != was.Offset
                || (now.Tiles != null && now.Tiles.Version != body.Versions[i]))
                return true;
        }
        return false;
    }

    /// <summary>Brings the body's shapes in line with the map, rebuilding only the chunks whose solid cells changed.</summary>
    private void RebuildTileShapes(TileBody body, in TileMap2D map, TileSet? set, Vector2 cell, in TileCollider2D collider)
    {
        var layers = map.Layers;
        // Geometry or shape settings changed: nothing built so far can be kept.
        if (body.Cell != cell || !body.Collider.SameAs(collider)) DestroyChunks(body, -1);
        else
            for (var i = 0; i < body.Layers.Length; i++)
                if (i >= layers.Length || layers[i].Offset != body.Layers[i].Offset) DestroyChunks(body, i);

        // Remember what this build used (a shallow copy of the layers: the grids are compared by reference and version).
        if (body.Layers.Length != layers.Length)
        {
            body.Layers = new TileMapLayer[layers.Length];
            body.Versions = new int[layers.Length];
        }
        for (var i = 0; i < layers.Length; i++)
        {
            body.Layers[i] = layers[i];
            body.Versions[i] = layers[i].Tiles?.Version ?? 0;
        }
        body.Set = set;
        body.SetRevision = set?.Revision ?? 0;
        body.Cell = cell;
        body.Collider = collider;

        var stamp = ++body.BuildStamp;
        for (var l = 0; l < layers.Length; l++)
        {
            ref readonly var layer = ref layers[l];
            if (!layer.Collision || layer.Tiles is not { Width: > 0 } grid) continue;
            int cx0 = FloorDiv(grid.Origin.X), cy0 = FloorDiv(grid.Origin.Y);
            int cx1 = FloorDiv(grid.Origin.X + grid.Width - 1), cy1 = FloorDiv(grid.Origin.Y + grid.Height - 1);
            for (var cy = cy0; cy <= cy1; cy++)
                for (var cx = cx0; cx <= cx1; cx++)
                {
                    SolidMask(grid, set, cx, cy, out var m0, out var m1, out var m2, out var m3);
                    var key = (l, cx, cy);
                    var empty = (m0 | m1 | m2 | m3) == 0;
                    if (!body.Chunks.TryGetValue(key, out var chunk))
                    {
                        if (empty) continue;
                        body.Chunks[key] = chunk = new TileChunk();
                    }
                    else if (chunk.M0 == m0 && chunk.M1 == m1 && chunk.M2 == m2 && chunk.M3 == m3)
                    {
                        chunk.Stamp = stamp;
                        continue;
                    }
                    if (empty) continue; // stays unstamped: removed below
                    chunk.Stamp = stamp;
                    (chunk.M0, chunk.M1, chunk.M2, chunk.M3) = (m0, m1, m2, m3);
                    BuildChunk(body, chunk, layer.Offset, cx, cy, cell, collider);
                }
        }

        // Chunks that are now empty, outside the grids, or on layers that no longer collide.
        body.Stale.Clear();
        foreach (var (key, chunk) in body.Chunks)
            if (chunk.Stamp != stamp) body.Stale.Add(key);
        foreach (var key in body.Stale)
        {
            DestroyChunkShapes(body.Chunks[key]);
            body.Chunks.Remove(key);
        }
        body.Stale.Clear();
    }

    private static int FloorDiv(int cell) => cell >= 0 ? cell / TileChunkSize : (cell - TileChunkSize + 1) / TileChunkSize;

    /// <summary>The solid cells of chunk (<paramref name="cx"/>, <paramref name="cy"/>) of a grid, as 256 bits.</summary>
    private static void SolidMask(TileGrid grid, TileSet? set, int cx, int cy, out ulong m0, out ulong m1, out ulong m2, out ulong m3)
    {
        m0 = m1 = m2 = m3 = 0;
        int x0 = cx * TileChunkSize, y0 = cy * TileChunkSize;
        int gx0 = Math.Max(x0, grid.Origin.X), gx1 = Math.Min(x0 + TileChunkSize, grid.Origin.X + grid.Width);
        int gy0 = Math.Max(y0, grid.Origin.Y), gy1 = Math.Min(y0 + TileChunkSize, grid.Origin.Y + grid.Height);
        var cells = grid.Cells;
        for (var y = gy0; y < gy1; y++)
        {
            var row = (y - grid.Origin.Y) * grid.Width - grid.Origin.X;
            for (var x = gx0; x < gx1; x++)
            {
                var c = cells[row + x];
                if (c.IsEmpty || (set != null && !set.IsSolid(c.Tile))) continue;
                var bit = (y - y0) * TileChunkSize + (x - x0);
                var mask = 1UL << (bit & 63);
                switch (bit >> 6)
                {
                    case 0: m0 |= mask; break;
                    case 1: m1 |= mask; break;
                    case 2: m2 |= mask; break;
                    default: m3 |= mask; break;
                }
            }
        }
    }

    // Rebuilds one chunk's shapes: its four 64-bit masks (one bit per solid tile) are unpacked and merged into as few boxes
    // as possible, which costs less than a box per tile and leaves fewer seams to catch on.
    private void BuildChunk(TileBody body, TileChunk chunk, Vector2 layerOffset, int cx, int cy, Vector2 cell, in TileCollider2D collider)
    {
        DestroyChunkShapes(chunk);
        var open = _tileScratch is { Length: >= TileChunkSize * TileChunkSize } ? _tileScratch : _tileScratch = new bool[TileChunkSize * TileChunkSize];
        for (var bit = 0; bit < TileChunkSize * TileChunkSize; bit++)
        {
            var word = (bit >> 6) switch { 0 => chunk.M0, 1 => chunk.M1, 2 => chunk.M2, _ => chunk.M3 };
            open[bit] = (word & (1UL << (bit & 63))) != 0;
        }
        _tileRects.Clear();
        var origin = layerOffset + new Vector2(cx * TileChunkSize * cell.X, cy * TileChunkSize * cell.Y);
        TileCollision.Merge(open.AsSpan(0, TileChunkSize * TileChunkSize), TileChunkSize, TileChunkSize, origin, cell, _tileRects);

        var def = b2DefaultShapeDef();
        def.density = 0f;
        def.material.friction = collider.Friction;
        def.material.restitution = collider.Restitution;
        def.isSensor = collider.IsTrigger;
        def.enableSensorEvents = true;
        def.enableContactEvents = true;
        def.enableCustomFiltering = true;
        def.filter.categoryBits = collider.Category;
        def.filter.maskBits = collider.Mask;
        def.userData = B2UserData.Signed(body.Entity.Id);
        foreach (var rect in _tileRects)
        {
            var hw = MathF.Max(rect.Width * 0.5f * _mpp, MinExtent);
            var hh = MathF.Max(rect.Height * 0.5f * _mpp, MinExtent);
            var center = ToMeters(rect.Position + rect.Size * 0.5f);
            var shape = b2CreatePolygonShape(body.Body, def, b2MakeOffsetBox(hw, hh, center, b2Rot_identity));
            _entityByShape[ShapeKey(shape)] = body.Entity;
            chunk.Shapes.Add(shape);
        }
    }

    private void DestroyChunkShapes(TileChunk chunk)
    {
        foreach (var shape in chunk.Shapes)
        {
            _retiredShapes.Add(ShapeKey(shape));
            if (b2Shape_IsValid(shape)) b2DestroyShape(shape, false);
        }
        chunk.Shapes.Clear();
    }

    /// <summary>Destroys the chunks of layer <paramref name="layer"/>, or of every layer for -1.</summary>
    private void DestroyChunks(TileBody body, int layer)
    {
        body.Stale.Clear();
        foreach (var (key, chunk) in body.Chunks)
            if (layer < 0 || key.Layer == layer)
            {
                DestroyChunkShapes(chunk);
                body.Stale.Add(key);
            }
        foreach (var key in body.Stale) body.Chunks.Remove(key);
        body.Stale.Clear();
    }

    private void RemoveTileBody(TileBody body)
    {
        foreach (var chunk in body.Chunks.Values)
        {
            foreach (var shape in chunk.Shapes) _retiredShapes.Add(ShapeKey(shape));
            chunk.Shapes.Clear();
        }
        body.Chunks.Clear();
        if (b2Body_IsValid(body.Body)) b2DestroyBody(body.Body);
        body.Body = default;
        _tileBodies.Remove(body);
        if (_tileBodyByEntityId.TryGetValue(body.Entity.Id, out var mapped) && mapped == body)
            _tileBodyByEntityId.Remove(body.Entity.Id);
    }

    private void ClearTileBodies()
    {
        for (var i = _tileBodies.Count - 1; i >= 0; i--) RemoveTileBody(_tileBodies[i]);
    }
}

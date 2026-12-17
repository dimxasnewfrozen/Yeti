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
public sealed partial class PhysicsWorld2D
{
    private sealed class TileBody
    {
        public Entity Entity;
        public B2BodyId Body;
        public readonly List<B2ShapeId> Shapes = [];
        public int Stamp;
        // What the shapes were built from; any difference rebuilds them.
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
    private bool _tileCollision = true;
    private readonly List<TileBody> _tileBodies = [];
    private readonly Dictionary<int, TileBody> _tileBodyByEntityId = new();
    private readonly List<Rect> _tileRects = [];
    private bool[]? _tileScratch;

    /// <summary>Set by the plugin: whether tile collision is on, and where tilesets load from.</summary>
    internal void ConfigureTiles(bool enabled, DataAssets? dataAssets)
    {
        _tileCollision = enabled;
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

    private void RebuildTileShapes(TileBody body, in TileMap2D map, TileSet? set, Vector2 cell, in TileCollider2D collider)
    {
        foreach (var shape in body.Shapes)
        {
            _retiredShapes.Add(ShapeKey(shape));
            if (b2Shape_IsValid(shape)) b2DestroyShape(shape, false);
        }
        body.Shapes.Clear();

        // Remember what this build used (a shallow copy of the layers: the grids are compared by reference and version).
        var layers = map.Layers;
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

        _tileRects.Clear();
        TileCollision.BuildRects(map, set, cell, _tileRects, ref _tileScratch);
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
            body.Shapes.Add(shape);
        }
    }

    private void RemoveTileBody(TileBody body)
    {
        foreach (var shape in body.Shapes) _retiredShapes.Add(ShapeKey(shape));
        body.Shapes.Clear();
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

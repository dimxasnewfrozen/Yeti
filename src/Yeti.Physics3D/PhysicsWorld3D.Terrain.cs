using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using Yeti.Terrains;

namespace Yeti.Physics3D;

// Terrain collision. Bepu has no heightfield shape, so each terrain chunk becomes a static triangle mesh built
// from the heightmap. Only chunks whose heights changed since they were built are rebuilt; the rest keep their
// contacts. The statics belong to the terrain entity (raycasts, events and controller hits report it), but they aren't
// body records: the terrain has no RigidBody3D or Collider3D.
public sealed partial class PhysicsWorld3D
{
    /// <summary>A terrain's collision, as last built.</summary>
    private sealed class TerrainRecord
    {
        public Entity Entity;
        public TerrainData Data = null!;
        public Vector3 Origin;
        public Terrain Settings;
        public int Stamp;
        public TerrainChunk[] Chunks = [];
    }

    /// <summary>A terrain chunk's static body and mesh.</summary>
    private struct TerrainChunk
    {
        public StaticHandle Static;
        public TypedIndex Shape;
        public int Serial;
        public int BuiltRevision; // the chunk's height revision when built; -1 not built
    }

    private readonly List<TerrainRecord> _terrains = [];
    private Query<Terrain>? _terrainQuery;
    private Vector3[] _terrainVertices = [];
    private int[] _terrainIndices = [];

    /// <summary>The number of terrain chunk colliders (statics) in the simulation.</summary>
    public int TerrainChunkCount
    {
        get
        {
            var n = 0;
            foreach (var t in _terrains)
                foreach (ref readonly var c in t.Chunks.AsSpan())
                    if (c.BuiltRevision >= 0) n++;
            return n;
        }
    }

    /// <summary>
    /// How many terrain chunk colliders have been (re)built since the world was created: for tests and profiling (an edit
    /// should rebuild only the chunks it touched).
    /// </summary>
    public long TerrainChunkBuilds { get; private set; }

    /// <summary>Creates, rebuilds and removes terrain chunk colliders to match the <see cref="Terrain"/> components.</summary>
    private void SyncTerrains()
    {
        if (_assets == null) return;
        _terrainQuery ??= _world.Query<Terrain>();
        foreach (var chunk in _terrainQuery.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var terrain = ref chunk.Span1[i];
                if (!terrain.Collision) continue; // unstamped: its chunks go below
                var entity = chunk.Entities[i];
                var record = FindTerrain(entity);
                if (!terrain.Data.TryGet(_assets, out var data))
                {
                    // The data is briefly unavailable (unloaded for a reload or refresh, or a new handle still loading):
                    // keep the chunks built from the last data, so whatever stands on the terrain doesn't fall through.
                    // They are rebuilt once data is back, and removed only when Collision goes off or the entity does.
                    if (record != null) record.Stamp = _stamp;
                    continue;
                }
                var origin = Terrain.GetOrigin(entity);
                if (record != null && (record.Data != data || record.Origin != origin || !SameTerrainSettings(record.Settings, terrain)))
                {
                    RemoveTerrain(record); // new data (a hot reload), a move or new collision settings: rebuild it all
                    record = null;
                }
                if (record == null)
                {
                    record = new TerrainRecord { Entity = entity, Data = data, Origin = origin, Settings = terrain, Chunks = new TerrainChunk[data.ChunksX * data.ChunksZ] };
                    for (var c = 0; c < record.Chunks.Length; c++) record.Chunks[c].BuiltRevision = -1;
                    _terrains.Add(record);
                }
                record.Stamp = _stamp;
                for (var cz = 0; cz < data.ChunksZ; cz++)
                    for (var cx = 0; cx < data.ChunksX; cx++)
                    {
                        var revision = data.GetChunkHeightRevision(cx, cz);
                        ref var c = ref record.Chunks[cz * data.ChunksX + cx];
                        if (c.BuiltRevision == revision) continue;
                        BuildTerrainChunk(record, cx, cz, ref c, revision);
                    }
            }
        for (var i = _terrains.Count - 1; i >= 0; i--)
            if (_terrains[i].Stamp != _stamp) RemoveTerrain(_terrains[i]);
    }

    private static bool SameTerrainSettings(in Terrain a, in Terrain b) =>
        a.Category == b.Category && a.Mask == b.Mask && a.Friction.Equals(b.Friction) && a.Data == b.Data;

    private TerrainRecord? FindTerrain(Entity entity)
    {
        foreach (var t in _terrains)
            if (IsSame(t.Entity, entity)) return t;
        return null;
    }

    private void BuildTerrainChunk(TerrainRecord record, int cx, int cz, ref TerrainChunk c, int revision)
    {
        var rebuilt = c.BuiltRevision >= 0;
        var serial = rebuilt ? c.Serial : ++_lastSerial;
        if (rebuilt) DestroyTerrainChunk(ref c, retire: false);

        var data = record.Data;
        var n = data.ChunkSize;
        var vertexCount = (n + 1) * (n + 1);
        if (_terrainVertices.Length < vertexCount) _terrainVertices = new Vector3[vertexCount];
        if (_terrainIndices.Length < n * n * 6) _terrainIndices = new int[n * n * 6];
        var (_, indexCount) = data.GetTriangles(cx * n, cz * n, cx * n + n, cz * n + n, _terrainVertices, _terrainIndices);
        // Vertices relative to the chunk's corner, which is the static's position.
        var corner = data.SamplePosition(cx * n, cz * n) with { Y = 0 };
        var count = indexCount / 3;
        _pool.Take<Triangle>(count, out var triangles);
        for (var t = 0; t < count; t++)
        {
            var a = _terrainVertices[_terrainIndices[3 * t]] - corner;
            var b = _terrainVertices[_terrainIndices[3 * t + 1]] - corner;
            var d = _terrainVertices[_terrainIndices[3 * t + 2]] - corner;
            triangles[t] = new Triangle(a, d, b); // Bepu's front is clockwise; the terrain's triangles are counter-clockwise
        }
        var mesh = new Mesh(triangles, Vector3.One, _pool);
        c.Shape = _sim.Shapes.Add(mesh);
        var pose = new RigidPose(record.Origin + corner);
        c.Static = _sim.Statics.Add(new StaticDescription(pose, c.Shape));
        c.Serial = serial;
        c.BuiltRevision = revision;
        ref readonly var s = ref record.Settings;
        _state.Info.Allocate(c.Static) = new ColliderInfo
        {
            Serial = serial, Category = s.Category, Mask = s.Mask, Friction = s.Friction, Restitution = 0f, IsTrigger = false,
        };
        _entityBySerial[serial] = new SerialEntry { Entity = record.Entity, Live = true };
        TerrainChunkBuilds++;
        if (rebuilt) WakeOverlapping(new CollidableReference(c.Static)); // bodies resting on the old surface react to the new one
    }

    private void DestroyTerrainChunk(ref TerrainChunk c, bool retire)
    {
        if (c.BuiltRevision < 0) return;
        WakeOverlapping(new CollidableReference(c.Static)); // bodies resting on it react when it changes or goes
        _sim.Statics.Remove(c.Static);
        _sim.Shapes.RemoveAndDispose(c.Shape, _pool);
        c.BuiltRevision = -1;
        if (!retire) return;
        ref var entry = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef(_entityBySerial, c.Serial);
        if (!System.Runtime.CompilerServices.Unsafe.IsNullRef(ref entry)) entry.Live = false;
        _retiredSerials.Add(c.Serial);
    }

    private void RemoveTerrain(TerrainRecord record)
    {
        for (var i = 0; i < record.Chunks.Length; i++) DestroyTerrainChunk(ref record.Chunks[i], retire: true);
        _terrains.Remove(record);
    }
}

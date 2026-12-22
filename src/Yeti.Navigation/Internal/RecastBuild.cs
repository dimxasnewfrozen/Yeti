using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Recast;
using DotRecast.Recast.Geom;

namespace Yeti.Navigation.Internal;

/// <summary>Bake input in DotRecast form: one chunky triangle mesh plus area volumes. Immutable once built.</summary>
internal sealed class GeomProvider : IRcInputGeomProvider
{
    private readonly RcTriMesh _mesh;
    private readonly RcTriMesh[] _meshes;
    private readonly RcVec3f _bmin, _bmax;
    private readonly List<RcConvexVolume> _volumes;
    private readonly List<RcOffMeshConnection> _none = [];

    public GeomProvider(NavGeometry geometry, RcVec3f bmin, RcVec3f bmax, List<RcConvexVolume> volumes)
    {
        var verts = geometry.Vertices.AsSpan(0, geometry.VertexFloats).ToArray();
        var tris = geometry.Indices.AsSpan(0, geometry.IndexCount).ToArray();
        _mesh = new RcTriMesh(verts, tris);
        _meshes = [_mesh];
        _bmin = bmin;
        _bmax = bmax;
        _volumes = volumes;
    }

    private GeomProvider(GeomProvider other, List<RcConvexVolume> volumes)
    {
        _mesh = other._mesh;
        _meshes = other._meshes;
        _bmin = other._bmin;
        _bmax = other._bmax;
        _volumes = volumes;
    }

    /// <summary>The same triangles with other volumes (the bake's own plus obstacles), sharing the chunky mesh.</summary>
    public GeomProvider WithVolumes(List<RcConvexVolume> volumes) => new(this, volumes);

    public RcTriMesh GetMesh() => _mesh;
    public RcVec3f GetMeshBoundsMin() => _bmin;
    public RcVec3f GetMeshBoundsMax() => _bmax;
    public IEnumerable<RcTriMesh> Meshes() => _meshes;
    public void AddConvexVolume(RcConvexVolume convexVolume) => throw new NotSupportedException();
    public IList<RcConvexVolume> ConvexVolumes() => _volumes;
    public List<RcOffMeshConnection> GetOffMeshConnections() => _none;
    public void AddOffMeshConnection(RcVec3f start, RcVec3f end, float radius, bool bidir, int area, int flags) => throw new NotSupportedException();
    public void RemoveOffMeshConnections(Predicate<RcOffMeshConnection> filter) => throw new NotSupportedException();
}

/// <summary>
/// Everything needed to bake or re-bake tiles of one navmesh: the geometry, the Recast config and the off-mesh links.
/// Thread-safe to use from several threads at once (each tile build has its own state).
/// </summary>
internal sealed class TileBaker
{
    public readonly NavMeshSettings Settings;
    public readonly GeomProvider Geom;
    public readonly RcConfig Config;
    public readonly List<RcConvexVolume> BaseVolumes;
    public readonly Vector3 BoundsMin;
    public readonly int TilesX, TilesZ;
    private readonly float[] _linkVerts;
    private readonly float[] _linkRad;
    private readonly int[] _linkDir, _linkArea, _linkFlags, _linkUser;

    /// <summary>The largest grid side, in cells, a navmesh may have (keeps the tile math far from overflow).</summary>
    public const int MaxGridCells = 1 << 24;

    /// <summary>
    /// The tile grid a bake of these bounds and settings has (the same math as the bake). Throws
    /// <see cref="InvalidOperationException"/> for bounds too large (or inverted) to grid.
    /// </summary>
    public static (int X, int Z) TileGrid(Vector3 boundsMin, Vector3 boundsMax, NavMeshSettings s)
    {
        var cellsX = ((double)boundsMax.X - boundsMin.X) / s.CellSize;
        var cellsZ = ((double)boundsMax.Z - boundsMin.Z) / s.CellSize;
        if (!(cellsX >= 0 && cellsX < MaxGridCells && cellsZ >= 0 && cellsZ < MaxGridCells))
            throw new InvalidOperationException($"The navmesh bounds ({boundsMin} to {boundsMax}) are too large for cells of {s.CellSize} m.");
        RcRecast.CalcGridSize(ToRc(boundsMin), ToRc(boundsMax), s.CellSize, out var gw, out var gh);
        return (Math.Max(1, (gw + s.TileSize - 1) / s.TileSize), Math.Max(1, (gh + s.TileSize - 1) / s.TileSize));
    }

    public TileBaker(NavGeometry source, NavMeshSettings settings, Vector3 boundsMin, Vector3 boundsMax)
    {
        Settings = settings;
        BoundsMin = boundsMin;
        var s = settings;
        var partition = s.Partition switch
        {
            NavPartition.Monotone => RcPartition.MONOTONE,
            NavPartition.Layers => RcPartition.LAYERS,
            _ => RcPartition.WATERSHED,
        };
        Config = new RcConfig(true, s.TileSize, s.TileSize, RcConfig.CalcBorder(s.AgentRadius, s.CellSize), partition,
            s.CellSize, s.CellHeight, s.AgentMaxSlope, s.AgentHeight, s.AgentRadius, s.AgentMaxClimb,
            // RcConfig wants areas in world units and divides them back into cells; the settings give a side in cells.
            s.RegionMinSize * s.RegionMinSize * s.CellSize * s.CellSize, s.RegionMergeSize * s.RegionMergeSize * s.CellSize * s.CellSize,
            s.EdgeMaxLength, s.EdgeMaxError, s.VertsPerPoly, s.DetailSampleDistance, s.DetailSampleMaxError,
            s.FilterLowHangingObstacles, s.FilterLedgeSpans, s.FilterWalkableLowHeightSpans,
            new RcAreaModification(RcRecast.RC_WALKABLE_AREA), true);
        BaseVolumes = [];
        foreach (var v in source.Volumes)
            BaseVolumes.Add(new RcConvexVolume { verts = v.Verts, hmin = v.MinY, hmax = v.MaxY, areaMod = new RcAreaModification(v.Area) });
        Geom = new GeomProvider(source, ToRc(boundsMin), ToRc(boundsMax), BaseVolumes);
        (TilesX, TilesZ) = TileGrid(boundsMin, boundsMax, s);

        var links = source.Links;
        var n = links.Count;
        _linkVerts = new float[n * 6];
        _linkRad = new float[n];
        _linkDir = new int[n];
        _linkArea = new int[n];
        _linkFlags = new int[n];
        _linkUser = new int[n];
        for (var i = 0; i < n; i++)
        {
            var l = links[i];
            _linkVerts[i * 6] = l.Start.X; _linkVerts[i * 6 + 1] = l.Start.Y; _linkVerts[i * 6 + 2] = l.Start.Z;
            _linkVerts[i * 6 + 3] = l.End.X; _linkVerts[i * 6 + 4] = l.End.Y; _linkVerts[i * 6 + 5] = l.End.Z;
            _linkRad[i] = l.Radius;
            _linkDir[i] = l.Bidirectional ? DtDetour.DT_OFFMESH_CON_BIDIR : 0;
            _linkArea[i] = Math.Min((int)l.Area, NavArea.Count - 1);
            _linkFlags[i] = l.Flags;
            _linkUser[i] = i;
        }
    }

    public float TileWorldSize => Settings.TileSize * Settings.CellSize;

    /// <summary>Bakes one tile from <paramref name="geom"/> (the base geometry or a copy with obstacle volumes). Null if it has no polygons.</summary>
    public DtMeshData? BuildTile(GeomProvider geom, int tx, int tz)
    {
        var builder = new RcBuilder();
        var result = builder.BuildTile(geom, Config, geom.GetMeshBoundsMin(), geom.GetMeshBoundsMax(), tx, tz, new DotRecast.Core.RcAtomicInteger(0), 1, false);
        var pmesh = result.Mesh;
        if (pmesh == null || pmesh.npolys == 0) return null;
        var flags = Settings.AreaFlags;
        for (var i = 0; i < pmesh.npolys; i++) pmesh.flags[i] = flags[pmesh.areas[i] & 63];
        var dmesh = result.MeshDetail;
        var p = new DtNavMeshCreateParams
        {
            verts = pmesh.verts,
            vertCount = pmesh.nverts,
            polys = pmesh.polys,
            polyAreas = pmesh.areas,
            polyFlags = pmesh.flags,
            polyCount = pmesh.npolys,
            nvp = pmesh.nvp,
            walkableHeight = Settings.AgentHeight,
            walkableRadius = Settings.AgentRadius,
            walkableClimb = Settings.AgentMaxClimb,
            bmin = pmesh.bmin,
            bmax = pmesh.bmax,
            cs = Settings.CellSize,
            ch = Settings.CellHeight,
            buildBvTree = true,
            tileX = tx,
            tileZ = tz,
            offMeshConCount = _linkRad.Length,
            offMeshConVerts = _linkVerts,
            offMeshConRad = _linkRad,
            offMeshConDir = _linkDir,
            offMeshConAreas = _linkArea,
            offMeshConFlags = _linkFlags,
            offMeshConUserID = _linkUser,
        };
        if (dmesh != null)
        {
            p.detailMeshes = dmesh.meshes;
            p.detailVerts = dmesh.verts;
            p.detailVertsCount = dmesh.nverts;
            p.detailTris = dmesh.tris;
            p.detailTriCount = dmesh.ntris;
        }
        return DtNavMeshBuilder.CreateNavMeshData(p);
    }

    /// <summary>Bakes every tile, in parallel. Throws <see cref="OperationCanceledException"/> when cancelled.</summary>
    public List<DtMeshData> BuildAll(CancellationToken cancel)
    {
        var total = TilesX * TilesZ;
        var results = new DtMeshData?[total];
        Parallel.For(0, total, new ParallelOptions { CancellationToken = cancel }, i =>
        {
            results[i] = BuildTile(Geom, i % TilesX, i / TilesX);
        });
        var list = new List<DtMeshData>(total);
        foreach (var r in results) if (r != null) list.Add(r);
        return list;
    }

    public static RcVec3f ToRc(Vector3 v) => new(v.X, v.Y, v.Z);

    public static Vector3 ToYeti(RcVec3f v) => new(v.X, v.Y, v.Z);
}

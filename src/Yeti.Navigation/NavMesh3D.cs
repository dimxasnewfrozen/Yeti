using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using DotRecast.Detour;
using DotRecast.Recast;
using Yeti.Assets;
using Yeti.Navigation.Internal;
using Yeti.Transforms;

namespace Yeti.Navigation;

/// <summary>
/// The 3D navmesh resource: bakes, loads and holds a tiled navmesh and answers path, raycast and nearest-point queries
/// on it. <see cref="NavigationPlugin"/> inserts one into <c>app.Resources</c>; <see cref="NavAgent"/>s on
/// <see cref="Transform3D"/> entities steer on it. Units are meters, +Y up.
/// </summary>
/// <remarks>
/// <para>
/// <b>Getting a navmesh:</b> <see cref="BakeAsync()"/> collects the <see cref="Sources"/> and
/// <see cref="NavOffMeshLink"/> components and bakes on a background thread; <see cref="BakeAsync(NavGeometry, NavMeshSettings?)"/>
/// bakes game-supplied geometry; <see cref="Use"/> follows a <c>.navmesh</c> asset (and its hot reloads);
/// <see cref="SetData"/> takes a <see cref="NavMeshData"/>. Finished work is applied on the main thread by
/// <see cref="Update"/>, which the plugin runs in <see cref="Phase.First"/>, so a frame never waits for a bake.
/// </para>
/// <para>
/// <b>Queries</b> run on the main thread (they share scratch buffers) and don't allocate once warm. Positions are
/// snapped to the navmesh within <see cref="QueryExtents"/>.
/// </para>
/// </remarks>
public sealed class NavMesh3D
{
    private readonly DtFilter _filter = new();
    private DtNavMesh? _mesh;
    private DtNavMeshQuery? _query;
    private NavMeshData? _data;
    private TileBaker? _baker;
    private readonly long[] _polys;
    private DtStraightPath[] _straight = new DtStraightPath[64];
    private NavBakeJob? _bake;
    private AssetServer? _assets;
    private NavMeshAsset _asset;
    private int _assetRevision;

    // Obstacles and tile rebuilds.
    private readonly Dictionary<int, ObstacleRecord> _obstacles = new();
    private readonly List<int> _obstacleGone = [];
    private readonly HashSet<(int X, int Z)> _dirtyTiles = [];
    private Task<List<(int X, int Z, DtMeshData? Data)>>? _rebuild;
    private int _obstacleStamp;

    /// <summary>An obstacle carved into the mesh, as last applied.</summary>
    private struct ObstacleRecord
    {
        public Vector3 Position;
        public float Yaw;
        public NavObstacle Shape;
        public Vector3 Min, Max; // carved footprint, for dirty tiles
        public float[] Verts;
        public float MinY, MaxY;
        public int Stamp;
    }

    /// <summary>Creates a standalone navmesh (for tools and tests); games get the plugin's from <c>app.Resources</c>.</summary>
    /// <param name="settings">Settings for <see cref="BakeAsync()"/>; null for defaults.</param>
    public NavMesh3D(NavMeshSettings? settings = null) : this(new NavigationConfig { NavMesh = settings ?? new NavMeshSettings() }, null) { }

    internal NavMesh3D(NavigationConfig config, World? world)
    {
        Settings = config.NavMesh.Copy();
        QueryExtents = config.QueryExtents;
        ObstacleMoveThreshold = config.ObstacleMoveThreshold;
        _polys = new long[config.MaxPathPolygons];
        World = world;
    }

    internal World? World { get; }

    /// <summary>The settings <see cref="BakeAsync()"/> bakes with. Copied when a bake starts.</summary>
    public NavMeshSettings Settings { get; set; }

    /// <summary>The geometry sources <see cref="BakeAsync()"/> collects from, in order.</summary>
    public List<INavGeometrySource> Sources { get; } = [];

    /// <summary>
    /// Half the size of the box a query position is snapped to the navmesh within, in meters. Defaults to
    /// <see cref="NavigationConfig.QueryExtents"/> (2, 4, 2).
    /// </summary>
    public Vector3 QueryExtents { get; set; }

    /// <summary>How far an obstacle moves before the tiles under it are rebuilt, in meters.</summary>
    public float ObstacleMoveThreshold { get; set; }

    /// <summary>Whether there is a navmesh to query.</summary>
    public bool IsReady => _mesh != null;

    /// <summary>The navmesh in use (as baked or loaded, without obstacle carving), or null.</summary>
    public NavMeshData? Data => _data;

    /// <summary>Goes up every time the navmesh changes (a bake or load applied, tiles rebuilt). Agents re-plan on a change.</summary>
    public int Version { get; private set; }

    /// <summary>The bake in progress or last finished, if any.</summary>
    public NavBakeJob? CurrentBake => _bake;

    /// <summary>Whether tiles are being rebuilt in the background (obstacles, <see cref="RebuildTiles"/>).</summary>
    public bool IsRebuildingTiles => _rebuild != null || _dirtyTiles.Count > 0;

    // ---------------------------------------------------------------- baking and loading

    /// <summary>
    /// Collects geometry from <see cref="Sources"/> and the <see cref="NavOffMeshLink"/> components (on the calling
    /// thread), then bakes with <see cref="Settings"/> on a background thread. The result replaces the navmesh in the
    /// first <see cref="Update"/> after it finishes. A newer bake cancels an older one.
    /// </summary>
    /// <exception cref="InvalidOperationException">This navmesh has no world (it isn't the plugin's).</exception>
    public NavBakeJob BakeAsync()
    {
        var world = World ?? throw new InvalidOperationException("This NavMesh3D has no world to collect from; use BakeAsync(geometry).");
        var geometry = new NavGeometry();
        foreach (var source in Sources) source.Collect(world, geometry);
        CollectLinks(world, geometry);
        return StartBake(geometry, Settings.Copy(), null);
    }

    /// <summary>
    /// Bakes <paramref name="geometry"/> on a background thread. The result replaces the navmesh in the first
    /// <see cref="Update"/> after it finishes. A newer bake cancels an older one.
    /// </summary>
    /// <param name="geometry">The input; copied before this returns.</param>
    /// <param name="settings">Bake settings; null for <see cref="Settings"/>.</param>
    public NavBakeJob BakeAsync(NavGeometry geometry, NavMeshSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return StartBake(geometry.Copy(), (settings ?? Settings).Copy(), null);
    }

    internal NavBakeJob StartBake(NavGeometry owned, NavMeshSettings settings, Action<CancellationToken>? beforeBuild)
    {
        _bake?.Cancel();
        var job = new NavBakeJob(owned, settings, beforeBuild);
        _bake = job;
        return job;
    }

    /// <summary>Bakes <paramref name="geometry"/> now, on the calling thread, and uses the result.</summary>
    /// <returns>The baked data (save it with <see cref="NavMeshData.Save"/>).</returns>
    public NavMeshData Bake(NavGeometry geometry, NavMeshSettings? settings = null)
    {
        var data = NavMeshData.Bake(geometry, settings ?? Settings);
        SetData(data);
        return data;
    }

    /// <summary>Uses <paramref name="data"/> as the navmesh (null clears it). Stops following an asset (<see cref="Use"/>).</summary>
    public void SetData(NavMeshData? data)
    {
        SupersedeBake();
        _asset = default;
        Apply(data);
    }

    /// <summary>
    /// A newer choice of navmesh (<see cref="Use"/>, <see cref="SetData"/>, <see cref="Clear"/>, an asset reload) wins
    /// over a bake still running: the bake is cancelled and never applied.
    /// </summary>
    private void SupersedeBake()
    {
        if (_bake is not { IsApplied: false } bake) return;
        bake.Cancel();
        bake.MarkApplied();
    }

    /// <summary>
    /// Follows a <c>.navmesh</c> asset: uses it once loaded, and again whenever it hot-reloads. Does not add a reference;
    /// keep the handle's reference while it is in use.
    /// </summary>
    /// <param name="asset">The navmesh asset.</param>
    /// <param name="assets">The asset server it was loaded from.</param>
    public void Use(NavMeshAsset asset, AssetServer assets)
    {
        ArgumentNullException.ThrowIfNull(assets);
        SupersedeBake();
        _assets = assets;
        _asset = asset;
        _assetRevision = -1;
        PollAsset();
    }

    /// <summary>Removes the navmesh (and cancels a bake in progress). Agents on it report <see cref="NavAgentStatus.PathFailed"/>.</summary>
    public void Clear() => SetData(null);

    /// <summary>
    /// Applies finished bakes, tile rebuilds and asset loads, and starts tile rebuilds for changed obstacles. The plugin
    /// calls it once per frame in <see cref="Phase.First"/>; call it yourself on a standalone navmesh.
    /// </summary>
    public void Update()
    {
        PollAsset();
        if (_bake is { IsApplied: false } bake && bake.IsCompleted)
        {
            bake.MarkApplied();
            if (bake.Succeeded && bake.Data != null)
            {
                _asset = default;
                Apply(bake.Data);
            }
        }
        if (World != null) SyncObstacles(World);
        FinishRebuild();
        StartRebuild();
    }

    private void PollAsset()
    {
        if (!_asset.IsValid || _assets == null) return;
        var rev = _assets.GetRevision(_asset.Id);
        if (rev == _assetRevision) return;
        if (_assets.GetState(_asset.Id) != LoadState.Loaded || !_assets.TryGet<NavMeshData>(_asset.Id, out var data)) return;
        _assetRevision = rev;
        SupersedeBake();
        Apply(data);
    }

    private void Apply(NavMeshData? data)
    {
        _data = data;
        _rebuild = null; // results for the old mesh are dropped
        _dirtyTiles.Clear();
        _obstacles.Clear(); // re-registered (and carved) on the next sync
        if (data == null)
        {
            _mesh = null;
            _query = null;
            _baker = null;
        }
        else
        {
            var tiles = data.TakeTiles();
            var p = new DtNavMeshParams
            {
                orig = TileBaker.ToRc(data.BoundsMin),
                tileWidth = data.Settings.TileSize * data.Settings.CellSize,
                tileHeight = data.Settings.TileSize * data.Settings.CellSize,
                // A slot per tile that exists, not per grid cell: rebuilds (obstacles carve with null areas, from the
                // same source) never make an empty cell walkable, so they only ever refill these tiles' slots. This keeps
                // a crafted file's huge, empty grid from allocating a slot per cell.
                maxTiles = Math.Max(1, Math.Min(tiles.Length, data.TilesX * data.TilesZ)),
                maxPolys = 1 << DtDetour.DT_POLY_BITS,
            };
            var mesh = new DtNavMesh();
            mesh.Init(p, data.Settings.VertsPerPoly);
            foreach (var tile in tiles) mesh.AddTile(tile, 0, 0, out _);
            _mesh = mesh;
            _query = new DtNavMeshQuery(mesh);
            _baker = data.GetBaker();
        }
        Version++;
    }

    private static void CollectLinks(World world, NavGeometry geometry)
    {
        foreach (var chunk in world.Query<NavOffMeshLink, Transform3D>().Chunks)
        {
            var links = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < links.Length; i++)
            {
                var m = entities[i].ComputeWorldMatrix();
                var l = links[i];
                l.Start = Vector3.Transform(l.Start, m);
                l.End = Vector3.Transform(l.End, m);
                geometry.AddOffMeshLink(l);
            }
        }
    }

    // ---------------------------------------------------------------- obstacles and tile rebuilds

    /// <summary>
    /// Re-bakes the tiles overlapping a box from the source geometry (plus current obstacles) in the background, e.g.
    /// after moving an off-mesh link. Does nothing without source geometry (<see cref="NavMeshData.HasSource"/>).
    /// </summary>
    public void RebuildTiles(Vector3 min, Vector3 max)
    {
        if (_baker == null) return;
        MarkDirty(min, max);
    }

    private void MarkDirty(Vector3 min, Vector3 max)
    {
        var b = _baker!;
        var size = b.TileWorldSize;
        var o = b.BoundsMin;
        var x0 = Math.Max(0, (int)MathF.Floor((min.X - o.X) / size));
        var x1 = Math.Min(b.TilesX - 1, (int)MathF.Floor((max.X - o.X) / size));
        var z0 = Math.Max(0, (int)MathF.Floor((min.Z - o.Z) / size));
        var z1 = Math.Min(b.TilesZ - 1, (int)MathF.Floor((max.Z - o.Z) / size));
        for (var z = z0; z <= z1; z++)
            for (var x = x0; x <= x1; x++)
                _dirtyTiles.Add((x, z));
    }

    private Query<NavObstacle, Transform3D>? _obstacleQuery;

    // Finds obstacles that appeared, moved, changed shape or vanished (their stamp wasn't refreshed) and marks the tiles
    // under their old and new bounds for a rebuild.
    internal void SyncObstacles(World world)
    {
        if (_baker == null) return;
        var stamp = ++_obstacleStamp;
        var s = _baker.Settings;
        _obstacleQuery ??= world.Query<NavObstacle, Transform3D>();
        foreach (var chunk in _obstacleQuery.Chunks)
        {
            var shapes = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < shapes.Length; i++)
            {
                var e = entities[i];
                var m = e.ComputeWorldMatrix();
                Matrix4x4.Decompose(m, out _, out var rot, out var pos);
                var fwd = Vector3.Transform(Vector3.UnitZ, rot);
                var yaw = MathF.Atan2(fwd.X, fwd.Z);
                ref readonly var shape = ref shapes[i];
                if (_obstacles.TryGetValue(e.Id, out var rec))
                {
                    var moved = Vector3.DistanceSquared(rec.Position, pos) > ObstacleMoveThreshold * ObstacleMoveThreshold
                                || MathF.Abs(AngleDiff(rec.Yaw, yaw)) > 0.05f || !SameShape(rec.Shape, shape);
                    if (!moved)
                    {
                        rec.Stamp = stamp;
                        _obstacles[e.Id] = rec;
                        continue;
                    }
                    MarkDirty(rec.Min, rec.Max);
                }
                rec = BuildObstacle(shape, pos, yaw, s);
                rec.Stamp = stamp;
                _obstacles[e.Id] = rec;
                MarkDirty(rec.Min, rec.Max);
            }
        }
        _obstacleGone.Clear();
        foreach (var (id, rec) in _obstacles)
            if (rec.Stamp != stamp) _obstacleGone.Add(id);
        foreach (var id in _obstacleGone)
        {
            var rec = _obstacles[id];
            _obstacles.Remove(id);
            MarkDirty(rec.Min, rec.Max);
        }
    }

    private static bool SameShape(in NavObstacle a, in NavObstacle b) =>
        a.Shape == b.Shape && a.Size == b.Size && a.Radius.Equals(b.Radius) && a.Height.Equals(b.Height) && a.Offset == b.Offset;

    private static float AngleDiff(float a, float b)
    {
        var d = (b - a) % MathF.Tau;
        if (d > MathF.PI) d -= MathF.Tau;
        if (d < -MathF.PI) d += MathF.Tau;
        return d;
    }

    private static ObstacleRecord BuildObstacle(in NavObstacle o, Vector3 pos, float yaw, NavMeshSettings s)
    {
        // Area marking runs after Recast's erosion, so the carved prism grows by the agent radius here.
        var grow = s.AgentRadius;
        var (sin, cos) = MathF.SinCos(yaw);
        var center = pos + new Vector3(o.Offset.X * cos + o.Offset.Z * sin, o.Offset.Y, -o.Offset.X * sin + o.Offset.Z * cos);
        float[] verts;
        float halfHeight;
        if (o.Shape == NavObstacleShape.Cylinder)
        {
            const int n = 12;
            var r = MathF.Max(0, o.Radius) + grow;
            r /= MathF.Cos(MathF.PI / n); // the polygon encloses the circle
            verts = new float[n * 3];
            for (var i = 0; i < n; i++)
            {
                var (si, ci) = MathF.SinCos(MathF.Tau * i / n);
                verts[i * 3] = center.X + ci * r;
                verts[i * 3 + 2] = center.Z + si * r;
            }
            halfHeight = MathF.Max(0, o.Height) * 0.5f;
        }
        else
        {
            var hx = MathF.Abs(o.Size.X) * 0.5f + grow;
            var hz = MathF.Abs(o.Size.Z) * 0.5f + grow;
            verts = new float[12];
            ReadOnlySpan<float> sx = [-1, 1, 1, -1];
            ReadOnlySpan<float> sz = [-1, -1, 1, 1];
            for (var i = 0; i < 4; i++)
            {
                var lx = sx[i] * hx;
                var lz = sz[i] * hz;
                verts[i * 3] = center.X + lx * cos + lz * sin;
                verts[i * 3 + 2] = center.Z - lx * sin + lz * cos;
            }
            halfHeight = MathF.Abs(o.Size.Y) * 0.5f;
        }
        // The floor under the obstacle sits at its bottom; reach a step below so its surface is inside the prism.
        var minY = center.Y - halfHeight - s.AgentMaxClimb - s.CellHeight;
        var maxY = center.Y + halfHeight;
        var min = new Vector3(float.MaxValue, minY, float.MaxValue);
        var max = new Vector3(float.MinValue, maxY, float.MinValue);
        for (var i = 0; i < verts.Length; i += 3)
        {
            verts[i + 1] = minY;
            min = Vector3.Min(min, new Vector3(verts[i], minY, verts[i + 2]));
            max = Vector3.Max(max, new Vector3(verts[i], maxY, verts[i + 2]));
        }
        return new ObstacleRecord { Position = pos, Yaw = yaw, Shape = o, Verts = verts, MinY = minY, MaxY = maxY, Min = min, Max = max };
    }

    private void StartRebuild()
    {
        if (_rebuild != null || _dirtyTiles.Count == 0 || _baker == null) return;
        var tiles = _dirtyTiles.ToArray();
        _dirtyTiles.Clear();
        var volumes = new List<RcConvexVolume>(_baker.BaseVolumes);
        foreach (var rec in _obstacles.Values)
            volumes.Add(new RcConvexVolume { verts = rec.Verts, hmin = rec.MinY, hmax = rec.MaxY, areaMod = new RcAreaModification(RcRecast.RC_NULL_AREA) });
        _rebuild = RunRebuild(_baker, _baker.Geom.WithVolumes(volumes), tiles);
    }

    // Separate so the closure is only allocated when a rebuild starts, not on every Update.
    private static Task<List<(int X, int Z, DtMeshData? Data)>> RunRebuild(TileBaker baker, GeomProvider geom, (int X, int Z)[] tiles) =>
        Task.Run(() =>
        {
            var results = new List<(int X, int Z, DtMeshData? Data)>(tiles.Length);
            foreach (var (x, z) in tiles) results.Add((x, z, baker.BuildTile(geom, x, z)));
            return results;
        });

    private void FinishRebuild()
    {
        if (_rebuild is not { IsCompleted: true } task) return;
        _rebuild = null;
        if (!task.IsCompletedSuccessfully || _mesh == null) return;
        foreach (var (x, z, data) in task.Result)
        {
            var old = _mesh.GetTileRefAt(x, z, 0);
            if (old != 0) _mesh.RemoveTile(old);
            if (data != null) _mesh.AddTile(data, 0, 0, out _);
        }
        Version++;
    }

    /// <summary>Waits for background tile rebuilds and applies them (for tests and tools). Main thread only.</summary>
    /// <param name="timeout">How long to wait.</param>
    /// <returns>False if a rebuild didn't finish in time.</returns>
    public bool CompleteTileRebuilds(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (_rebuild != null || _dirtyTiles.Count > 0)
        {
            StartRebuild();
            var left = deadline - DateTime.UtcNow;
            if (_rebuild != null && (left <= TimeSpan.Zero || !_rebuild.Wait(left))) return false;
            FinishRebuild();
        }
        return true;
    }

    // ---------------------------------------------------------------- queries

    /// <summary>
    /// Finds a path from <paramref name="start"/> to <paramref name="end"/> and writes its corners (start, turns,
    /// end) to <paramref name="corners"/>. Allocation-free.
    /// </summary>
    /// <param name="start">Where the path starts; snapped to the navmesh within <see cref="QueryExtents"/>.</param>
    /// <param name="end">Where it should end; snapped likewise.</param>
    /// <param name="corners">Receives the corners; its length is the most corners returned (at least 2).</param>
    /// <param name="cornerCount">How many corners were written.</param>
    /// <param name="filter">Which polygons to use and what areas cost; null for the default.</param>
    /// <returns><see cref="NavPathStatus.Complete"/>, <see cref="NavPathStatus.Partial"/> (the end is unreachable: the
    /// path leads as close as it can), or <see cref="NavPathStatus.Failed"/>.</returns>
    public NavPathStatus FindPath(Vector3 start, Vector3 end, Span<Vector3> corners, out int cornerCount, NavQueryFilter? filter = null) =>
        FindPath(start, end, corners, default, out cornerCount, filter);

    private Vector3[] _listCorners = [];

    /// <summary>
    /// Like <see cref="FindPath(Vector3, Vector3, Span{Vector3}, out int, NavQueryFilter?)"/>, into a list (cleared
    /// first). Allocation-free while the list has room, once a scratch buffer of <paramref name="maxCorners"/> has been
    /// grown (kept for reuse).
    /// </summary>
    /// <param name="start">Where the path starts.</param>
    /// <param name="end">Where it should end.</param>
    /// <param name="corners">Receives the corners.</param>
    /// <param name="filter">Which polygons to use and what areas cost; null for the default.</param>
    /// <param name="maxCorners">The most corners to return. Defaults to 256.</param>
    public NavPathStatus FindPath(Vector3 start, Vector3 end, List<Vector3> corners, NavQueryFilter? filter = null, int maxCorners = 256)
    {
        ArgumentNullException.ThrowIfNull(corners);
        corners.Clear();
        maxCorners = Math.Max(2, maxCorners);
        if (_listCorners.Length < maxCorners) _listCorners = new Vector3[maxCorners];
        var buffer = _listCorners.AsSpan(0, maxCorners);
        var status = FindPath(start, end, buffer, out var n, filter);
        for (var i = 0; i < n; i++) corners.Add(buffer[i]);
        return status;
    }

    /// <summary>The path query behind agents: also reports which corners start an off-mesh link.</summary>
    internal NavPathStatus FindPath(Vector3 start, Vector3 end, Span<Vector3> corners, Span<byte> flags, out int cornerCount, NavQueryFilter? filter)
    {
        cornerCount = 0;
        if (corners.Length < 2) throw new ArgumentException("The corner buffer needs room for at least 2 corners.", nameof(corners));
        if (_query == null || !NavGeometry.IsFinite(start) || !NavGeometry.IsFinite(end)) return NavPathStatus.Failed;
        var f = _filter.Use(filter);
        var ext = TileBaker.ToRc(QueryExtents);
        if (_query.FindNearestPoly(TileBaker.ToRc(start), ext, f, out var startRef, out var startPt, out _).Failed() || startRef == 0)
            return NavPathStatus.Failed;
        if (_query.FindNearestPoly(TileBaker.ToRc(end), ext, f, out var endRef, out var endPt, out _).Failed() || endRef == 0)
            return NavPathStatus.Failed;
        var status = _query.FindPath(startRef, endRef, startPt, endPt, f, _polys, out var polyCount, _polys.Length);
        if (status.Failed() || polyCount == 0) return NavPathStatus.Failed;
        var partial = status.IsPartial();
        var last = _polys[polyCount - 1];
        if (last != endRef)
        {
            partial = true;
            _query.ClosestPointOnPoly(last, endPt, out endPt, out _);
        }
        if (_straight.Length < corners.Length) _straight = new DtStraightPath[Math.Max(corners.Length, _straight.Length * 2)];
        var st = _query.FindStraightPath(startPt, endPt, _polys, polyCount, _straight, out var n, corners.Length, 0);
        if (st.Failed() || n == 0) return NavPathStatus.Failed;
        for (var i = 0; i < n; i++)
        {
            corners[i] = TileBaker.ToYeti(_straight[i].pos);
            if (i < flags.Length) flags[i] = _straight[i].flags;
        }
        cornerCount = n;
        if ((_straight[n - 1].flags & DtStraightPathFlags.DT_STRAIGHTPATH_END) == 0) partial = true;
        return partial ? NavPathStatus.Partial : NavPathStatus.Complete;
    }

    /// <summary>
    /// Walks along the navmesh surface from <paramref name="start"/> toward <paramref name="end"/> and reports the first
    /// wall in the way (a "can I walk straight there" check). Only horizontal motion counts; meant for short distances.
    /// </summary>
    /// <returns>True if a wall (or the edge of the usable navmesh) is in the way; <paramref name="hit"/> says where.</returns>
    public bool Raycast(Vector3 start, Vector3 end, out NavRaycastHit hit, NavQueryFilter? filter = null)
    {
        hit = new NavRaycastHit { Point = end, Fraction = 1, Distance = Horizontal(end - start) };
        if (_query == null || !NavGeometry.IsFinite(start) || !NavGeometry.IsFinite(end)) return false;
        var f = _filter.Use(filter);
        if (_query.FindNearestPoly(TileBaker.ToRc(start), TileBaker.ToRc(QueryExtents), f, out var startRef, out var startPt, out _).Failed() || startRef == 0)
            return false;
        var st = _query.Raycast(startRef, startPt, TileBaker.ToRc(end), f, out var t, out var normal, _polys, out _, _polys.Length);
        if (st.Failed() || t >= 1f) return false;
        var s = TileBaker.ToYeti(startPt);
        var p = s + (end - s) * t;
        hit = new NavRaycastHit { Point = p, Normal = TileBaker.ToYeti(normal), Fraction = t, Distance = Horizontal(p - s) };
        return true;
    }

    /// <summary>The nearest navmesh point within <paramref name="maxDistance"/> of <paramref name="position"/> (per axis).</summary>
    /// <returns>False if there is none.</returns>
    public bool SamplePosition(Vector3 position, float maxDistance, out Vector3 result, NavQueryFilter? filter = null)
    {
        var ok = Nearest(position, new Vector3(maxDistance), filter, out result, out _);
        if (ok && Vector3.Distance(position, result) > maxDistance * 1.7321f) ok = false; // outside the box's sphere bound
        if (!ok) result = position;
        return ok;
    }

    /// <summary>The nearest navmesh point to <paramref name="position"/> within <see cref="QueryExtents"/>.</summary>
    /// <returns>False if there is none.</returns>
    public bool ClosestPoint(Vector3 position, out Vector3 point, NavQueryFilter? filter = null) =>
        Nearest(position, QueryExtents, filter, out point, out _);

    internal bool Nearest(Vector3 position, Vector3 extents, NavQueryFilter? filter, out Vector3 point, out bool overPoly)
    {
        point = position;
        overPoly = false;
        if (_query == null || !NavGeometry.IsFinite(position) || !(extents.X >= 0)) return false;
        var st = _query.FindNearestPoly(TileBaker.ToRc(position), TileBaker.ToRc(extents), _filter.Use(filter), out var r, out var p, out overPoly);
        if (st.Failed() || r == 0) return false;
        point = TileBaker.ToYeti(p);
        return true;
    }

    private static float Horizontal(Vector3 v) => MathF.Sqrt(v.X * v.X + v.Z * v.Z);

    // ---------------------------------------------------------------- debug

    /// <summary>Fills <paramref name="results"/> (cleared first) with every navmesh triangle, for debug drawing.</summary>
    /// <returns>The number of triangles.</returns>
    public int GetDebugTriangles(List<NavDebugTriangle> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        results.Clear();
        if (_mesh == null) return 0;
        for (var ti = 0; ti < _mesh.GetMaxTiles(); ti++)
        {
            var tile = _mesh.GetTile(ti);
            var d = tile?.data;
            if (d?.header == null) continue;
            for (var pi = 0; pi < d.header.polyCount; pi++)
            {
                var poly = d.polys[pi];
                if (poly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_GROUND) continue;
                var area = (byte)poly.GetArea();
                var flags = (ushort)poly.flags;
                if (d.detailMeshes != null && pi < d.header.detailMeshCount)
                {
                    var dm = d.detailMeshes[pi];
                    for (var t = 0; t < dm.triCount; t++)
                    {
                        var b = (dm.triBase + t) * 4;
                        results.Add(new NavDebugTriangle
                        {
                            A = DetailVertex(d, poly, dm, d.detailTris[b]),
                            B = DetailVertex(d, poly, dm, d.detailTris[b + 1]),
                            C = DetailVertex(d, poly, dm, d.detailTris[b + 2]),
                            Area = area,
                            Flags = flags,
                        });
                    }
                }
                else
                {
                    for (var k = 2; k < poly.vertCount; k++)
                        results.Add(new NavDebugTriangle { A = Vertex(d, poly.verts[0]), B = Vertex(d, poly.verts[k - 1]), C = Vertex(d, poly.verts[k]), Area = area, Flags = flags });
                }
            }
        }
        return results.Count;
    }

    /// <summary>
    /// Fills <paramref name="results"/> (cleared first) with every polygon edge; <see cref="NavDebugEdge.IsBoundary"/>
    /// marks the navmesh's outline (walls and drops).
    /// </summary>
    /// <returns>The number of edges.</returns>
    public int GetDebugEdges(List<NavDebugEdge> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        results.Clear();
        if (_mesh == null) return 0;
        for (var ti = 0; ti < _mesh.GetMaxTiles(); ti++)
        {
            var d = _mesh.GetTile(ti)?.data;
            if (d?.header == null) continue;
            for (var pi = 0; pi < d.header.polyCount; pi++)
            {
                var poly = d.polys[pi];
                if (poly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_GROUND) continue;
                for (var k = 0; k < poly.vertCount; k++)
                {
                    var nei = poly.neis[k];
                    var internalEdge = nei != 0 && (nei & DtDetour.DT_EXT_LINK) == 0;
                    if (internalEdge && nei - 1 < pi) continue; // drawn once, from the lower index
                    results.Add(new NavDebugEdge
                    {
                        A = Vertex(d, poly.verts[k]),
                        B = Vertex(d, poly.verts[(k + 1) % poly.vertCount]),
                        IsBoundary = nei == 0,
                    });
                }
            }
        }
        return results.Count;
    }

    /// <summary>Fills <paramref name="results"/> (cleared first) with the baked off-mesh links, in world space.</summary>
    /// <returns>The number of links.</returns>
    public int GetDebugOffMeshLinks(List<NavOffMeshLink> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        results.Clear();
        if (_mesh == null) return 0;
        for (var ti = 0; ti < _mesh.GetMaxTiles(); ti++)
        {
            var d = _mesh.GetTile(ti)?.data;
            if (d?.header == null || d.offMeshCons == null) continue;
            for (var i = 0; i < d.header.offMeshConCount; i++)
            {
                var c = d.offMeshCons[i];
                var poly = d.polys[c.poly];
                results.Add(new NavOffMeshLink(TileBaker.ToYeti(c.pos[0]), TileBaker.ToYeti(c.pos[1]), (c.flags & DtDetour.DT_OFFMESH_CON_BIDIR) != 0)
                {
                    Radius = c.rad,
                    Area = (byte)poly.GetArea(),
                    Flags = (ushort)poly.flags,
                });
            }
        }
        return results.Count;
    }

    private static Vector3 Vertex(DtMeshData d, int i) => new(d.verts[i * 3], d.verts[i * 3 + 1], d.verts[i * 3 + 2]);

    private static Vector3 DetailVertex(DtMeshData d, DtPoly poly, DtPolyDetail dm, int t) =>
        t < poly.vertCount ? Vertex(d, poly.verts[t])
            : new Vector3(d.detailVerts[(dm.vertBase + t - poly.vertCount) * 3], d.detailVerts[(dm.vertBase + t - poly.vertCount) * 3 + 1],
                d.detailVerts[(dm.vertBase + t - poly.vertCount) * 3 + 2]);
}

/// <summary>A navmesh triangle for debug drawing (<see cref="NavMesh3D.GetDebugTriangles"/>).</summary>
public struct NavDebugTriangle
{
    /// <summary>A corner.</summary>
    public Vector3 A;

    /// <summary>A corner.</summary>
    public Vector3 B;

    /// <summary>A corner.</summary>
    public Vector3 C;

    /// <summary>The polygon's area (color by it).</summary>
    public byte Area;

    /// <summary>The polygon's flags.</summary>
    public ushort Flags;
}

/// <summary>A navmesh polygon edge for debug drawing (<see cref="NavMesh3D.GetDebugEdges"/>).</summary>
public struct NavDebugEdge
{
    /// <summary>One end.</summary>
    public Vector3 A;

    /// <summary>The other end.</summary>
    public Vector3 B;

    /// <summary>True on the navmesh's outline (no polygon on the other side).</summary>
    public bool IsBoundary;
}

/// <summary>
/// A background bake started by <see cref="NavMesh3D.BakeAsync()"/>. Poll it, or wait on <see cref="Task"/> from tools
/// and tests; the navmesh picks up the result in its next <see cref="NavMesh3D.Update"/>.
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "A CancellationTokenSource without timers holds no unmanaged resources; the job is a handle, not an owner.")]
public sealed class NavBakeJob
{
    private readonly CancellationTokenSource _cancel = new();

    internal NavBakeJob(NavGeometry geometry, NavMeshSettings settings, Action<CancellationToken>? beforeBuild)
    {
        var token = _cancel.Token;
        Task = System.Threading.Tasks.Task.Run(() =>
        {
            beforeBuild?.Invoke(token);
            return NavMeshData.BakeOwned(geometry, settings, token);
        }, token);
    }

    /// <summary>The bake; its result is the baked data.</summary>
    public Task<NavMeshData> Task { get; }

    /// <summary>Whether the bake has finished (successfully, with an error, or cancelled).</summary>
    public bool IsCompleted => Task.IsCompleted;

    /// <summary>Whether the bake finished with a navmesh.</summary>
    public bool Succeeded => Task.IsCompletedSuccessfully;

    /// <summary>The baked data, once <see cref="Succeeded"/>.</summary>
    public NavMeshData? Data => Task.IsCompletedSuccessfully ? Task.Result : null;

    /// <summary>Why the bake failed (null while running, on success, or when cancelled).</summary>
    public string? Error => Task.IsFaulted ? Task.Exception?.InnerException?.Message : null;

    /// <summary>Whether the navmesh has picked up the result (or discarded a failure).</summary>
    public bool IsApplied { get; private set; }

    /// <summary>Stops the bake. A cancelled bake is never applied.</summary>
    public void Cancel() => _cancel.Cancel();

    internal void MarkApplied() => IsApplied = true;
}

using System.Numerics;
using Yeti.Navigation;
using Yeti.Testing;
using static Yeti.Navigation.Tests.NavKit;

namespace Yeti.Navigation.Tests;

public class NavMeshTests
{
    private static readonly Vector3 Left = new(-5, 0, -5);
    private static readonly Vector3 Right = new(5, 0, -5);

    [Fact]
    public void Bake_SimpleLevel_PathGoesAroundTheWall()
    {
        var mesh = Mesh(WallLevel());
        Assert.True(mesh.IsReady);
        Assert.True(mesh.Data!.TileCount > 1); // tiled: the 20 m level spans several 16 m tiles

        Span<Vector3> corners = stackalloc Vector3[32];
        var status = mesh.FindPath(Left, Right, corners, out var n);

        Assert.Equal(NavPathStatus.Complete, status);
        Assert.True(n >= 3);
        Assert.True(HorizontalDistance(corners[0], Left) < 0.1f);
        Assert.True(HorizontalDistance(corners[n - 1], Right) < 0.1f);
        var maxZ = float.MinValue;
        for (var i = 0; i < n; i++) maxZ = MathF.Max(maxZ, corners[i].Z);
        Assert.True(maxZ > 6, $"the path should round the wall's end at z = 6, max z was {maxZ}");
        Assert.True(Length(corners[..n]) > 20);
    }

    [Fact]
    public void UnreachableTarget_ReturnsPartialPathToTheClosestPoint()
    {
        var mesh = Mesh(WallLevel());
        Span<Vector3> corners = stackalloc Vector3[32];

        var status = mesh.FindPath(Left, new Vector3(30, 0, 0), corners, out var n);

        Assert.Equal(NavPathStatus.Partial, status);
        Assert.True(n >= 1);
        Assert.True(corners[n - 1].X <= 10.01f, "the path ends on the main floor");
        // Far from any navmesh: no path at all.
        Assert.Equal(NavPathStatus.Failed, mesh.FindPath(Left, new Vector3(100, 0, 100), corners, out _));
    }

    [Fact]
    public void SlopeLimit_GentleRampIsWalkable_SteepRampIsNot()
    {
        var target = new Vector3(12, 2, 0);
        Span<Vector3> corners = stackalloc Vector3[32];

        var gentle = new NavGeometry();
        Floor(gentle, -5, 5, -2, 2);
        Ramp(gentle, 5, 10, 2); // 22 degrees
        Floor(gentle, 10, 14, -2, 2, top: 2);
        Assert.Equal(NavPathStatus.Complete, Mesh(gentle).FindPath(Vector3.Zero, target, corners, out _));

        var steep = new NavGeometry();
        Floor(steep, -5, 9, -2, 2);
        Ramp(steep, 9, 10, 2); // 63 degrees
        Floor(steep, 10, 14, -2, 2, top: 2);
        Assert.Equal(NavPathStatus.Partial, Mesh(steep).FindPath(Vector3.Zero, target, corners, out _));
    }

    [Theory]
    [InlineData(0.3f, NavPathStatus.Complete)]
    [InlineData(0.8f, NavPathStatus.Partial)]
    public void StepClimb_StepsUpToMaxClimbOnly(float height, NavPathStatus expected)
    {
        var g = new NavGeometry();
        Floor(g, -5, 5, -3, 3);
        g.AddBox(new Vector3(4, height, 4), At(4, height / 2, 0)); // a step from x = 2 to 6
        var mesh = Mesh(g, new NavMeshSettings { AgentMaxClimb = 0.4f });
        Span<Vector3> corners = stackalloc Vector3[32];

        Assert.Equal(expected, mesh.FindPath(new Vector3(-3, 0, 0), new Vector3(5, height, 0), corners, out _));
    }

    [Fact]
    public void OffMeshLink_ConnectsSeparatePlatforms()
    {
        var g = new NavGeometry();
        Floor(g, -2, 2, -2, 2);
        Floor(g, 4, 8, -2, 2);
        Span<Vector3> corners = stackalloc Vector3[32];
        var goal = new Vector3(6, 0, 0);
        Assert.Equal(NavPathStatus.Partial, Mesh(g).FindPath(Vector3.Zero, goal, corners, out _));

        g.AddOffMeshLink(new NavOffMeshLink(new Vector3(1.4f, 0, 0), new Vector3(4.6f, 0, 0), bidirectional: false));
        var mesh = Mesh(g);
        Assert.Equal(NavPathStatus.Complete, mesh.FindPath(Vector3.Zero, goal, corners, out var n));
        Assert.Contains(corners[..n].ToArray(), c => Vector3.Distance(c, new Vector3(1.4f, 0, 0)) < 0.3f);
        Assert.Contains(corners[..n].ToArray(), c => Vector3.Distance(c, new Vector3(4.6f, 0, 0)) < 0.3f);
        // One-way: no way back.
        Assert.Equal(NavPathStatus.Partial, mesh.FindPath(goal, Vector3.Zero, corners, out _));

        var links = new List<NavOffMeshLink>();
        Assert.Equal(1, mesh.GetDebugOffMeshLinks(links));
        Assert.False(links[0].Bidirectional);
    }

    [Fact]
    public void Raycast_HitsTheWall_SamplePositionFindsTheFloor()
    {
        var mesh = Mesh(WallLevel());

        Assert.True(mesh.Raycast(Left, Right, out var hit));
        Assert.InRange(hit.Point.X, -1.2f, -0.6f); // wall face at -0.5, minus the agent radius
        Assert.True(hit.Fraction is > 0 and < 1);
        Assert.False(mesh.Raycast(Left, new Vector3(-5, 0, 5), out _));

        Assert.True(mesh.SamplePosition(new Vector3(-5, 1.5f, -5), 2, out var onFloor));
        Assert.InRange(onFloor.Y, -0.2f, 0.2f);
        Assert.False(mesh.SamplePosition(new Vector3(-5, 30, -5), 2, out _));
        Assert.True(mesh.ClosestPoint(new Vector3(0, 0, -5), out var nearWall)); // inside the wall
        Assert.True(MathF.Abs(nearWall.X) >= 0.9f);
    }

    [Fact]
    public void AreaCostsAndExcludeFlags_SteerPathsAroundAreas()
    {
        var settings = new NavMeshSettings();
        settings.SetAreaFlags(5, 2);
        var g = OpenFloor();
        g.AddAreaBox(new Vector3(-2, -1, -10), new Vector3(2, 1, 4), 5); // "water" across the straight line
        var mesh = Mesh(g, settings);
        Span<Vector3> corners = stackalloc Vector3[32];

        Assert.Equal(NavPathStatus.Complete, mesh.FindPath(Left, Right, corners, out var n));
        Assert.True(Length(corners[..n]) < 10.5f, "by default water costs like ground");

        var pricey = new NavQueryFilter();
        pricey.SetAreaCost(5, 20);
        Assert.Equal(NavPathStatus.Complete, mesh.FindPath(Left, Right, corners, out n, pricey));
        Assert.True(MaxZ(corners[..n]) > 3.9f, "expensive water is walked around");

        var dry = new NavQueryFilter { ExcludeFlags = 2 };
        Assert.Equal(NavPathStatus.Complete, mesh.FindPath(Left, Right, corners, out n, dry));
        Assert.True(MaxZ(corners[..n]) > 3.9f, "excluded water is walked around");
    }

    [Fact]
    public void FindPath_IntoList_AndTruncatedBufferIsPartial()
    {
        var mesh = Mesh(WallLevel());
        var list = new List<Vector3>();
        Assert.Equal(NavPathStatus.Complete, mesh.FindPath(Left, Right, list));
        Assert.True(list.Count >= 3);

        Span<Vector3> two = stackalloc Vector3[2];
        Assert.Equal(NavPathStatus.Partial, mesh.FindPath(Left, Right, two, out var n));
        Assert.Equal(2, n);
    }

    [Fact]
    public void FindPath_IntoAList_DoesNotAllocate_EvenForLongCornerLimits()
    {
        var mesh = Mesh(WallLevel());
        var list = new List<Vector3>(1024);
        mesh.FindPath(Left, Right, list, maxCorners: 1000); // warm: grows the scratch once
        var before = GC.GetAllocatedBytesForCurrentThread();
        var failed = 0;
        for (var i = 0; i < 20; i++) failed += mesh.FindPath(Left, Right, list, maxCorners: 1000) == NavPathStatus.Complete ? 0 : 1;
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(0, failed);
    }

    [Fact]
    public void FindPath_DoesNotAllocate()
    {
        var mesh = Mesh(WallLevel());
        var filter = new NavQueryFilter();
        var corners = new Vector3[32];
        mesh.FindPath(Left, Right, corners, out _, filter);
        mesh.FindPath(Left, new Vector3(30, 0, 0), corners, out _, filter);
        mesh.Raycast(Left, Right, out _);
        mesh.SamplePosition(Left, 1, out _);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 50; i++)
        {
            mesh.FindPath(Left, Right, corners, out _, filter);
            mesh.FindPath(Left, new Vector3(30, 0, 0), corners, out _);
            mesh.Raycast(Left, Right, out _);
            mesh.SamplePosition(Left, 1, out _);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void SaveLoad_RoundTripGivesTheSameMeshAndPaths()
    {
        var baked = NavMeshData.Bake(WallLevel(), null, TestContext.Current.CancellationToken);
        var bytes = baked.ToBytes();
        var loaded = NavMeshData.Read(bytes);

        Assert.Equal(baked.TileCount, loaded.TileCount);
        Assert.Equal(baked.PolygonCount, loaded.PolygonCount);
        Assert.Equal(baked.BoundsMin, loaded.BoundsMin);
        Assert.True(loaded.HasSource);
        Assert.Equal(baked.GetSettings().CellSize, loaded.GetSettings().CellSize);

        var a = new NavMesh3D();
        a.SetData(baked);
        var b = new NavMesh3D();
        b.SetData(loaded);
        var pa = new Vector3[32];
        var pb = new Vector3[32];
        Assert.Equal(NavPathStatus.Complete, a.FindPath(Left, Right, pa, out var na));
        Assert.Equal(NavPathStatus.Complete, b.FindPath(Left, Right, pb, out var nb));
        Assert.Equal(pa[..na], pb[..nb]);

        var lean = NavMeshData.Read(baked.ToBytes(includeSource: false));
        Assert.False(lean.HasSource);
        Assert.True(baked.ToBytes(includeSource: false).Length < bytes.Length);
    }

    [Fact]
    public void Read_RefusesCorruptFiles()
    {
        var bytes = NavMeshData.Bake(OpenFloor(), null, TestContext.Current.CancellationToken).ToBytes();
        Assert.Throws<InvalidDataException>(() => NavMeshData.Read([1, 2, 3, 4]));
        Assert.Throws<InvalidDataException>(() => NavMeshData.Read(bytes[..(bytes.Length / 2)]));
        var flipped = (byte[])bytes.Clone();
        // Corrupt the first tile's polygon count (tile blobs start after the fixed header; find the Detour magic).
        var at = FindDetourMagic(flipped);
        BitConverter.GetBytes(int.MaxValue).CopyTo(flipped, at + 24);
        Assert.Throws<InvalidDataException>(() => NavMeshData.Read(flipped));
    }

    /// <summary>A baked file whose first tile went through <paramref name="mutate"/> (decoded, changed, re-encoded).</summary>
    private static byte[] CraftTile(Action<DotRecast.Detour.DtMeshData> mutate)
    {
        var bytes = NavMeshData.Bake(OpenFloor(), null, TestContext.Current.CancellationToken).ToBytes();
        var at = FindDetourMagic(bytes);
        var len = BitConverter.ToInt32(bytes, at - 4);
        var tile = new DotRecast.Detour.Io.DtMeshDataReader().Read(new DotRecast.Core.RcByteBuffer(bytes[at..(at + len)]), new NavMeshSettings().VertsPerPoly);
        mutate(tile);
        var blob = NavMeshData.TileToBytes(tile);
        return [.. bytes[..(at - 4)], .. BitConverter.GetBytes(blob.Length), .. blob, .. bytes[(at + len)..]];
    }

    /// <summary>Reads <paramref name="file"/>, which must be refused cleanly and without a large allocation.</summary>
    private static void AssertRefused(byte[] file)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => NavMeshData.Read(file));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 64L * file.Length + (4 << 20));
    }

    [Fact]
    public void Read_RefusesCraftedTileGridsAndTiles()
    {
        var good = NavMeshData.Bake(OpenFloor(), null, TestContext.Current.CancellationToken).ToBytes();
        var at = FindDetourMagic(good);
        // ... bounds (6 floats), tilesX, tilesZ, tile count, first tile's length, first tile.
        int TilesX() => at - 16;
        var tilesX = BitConverter.ToInt32(good, TilesX());
        var tilesZ = BitConverter.ToInt32(good, at - 12);

        // A grid the bounds don't bake to (a crafted file claiming a huge, empty grid to allocate tile slots).
        var grid = (byte[])good.Clone();
        BitConverter.GetBytes(2000).CopyTo(grid, TilesX());
        AssertRefused(grid);
        // Bounds too large to grid at all, with a grid that would fit the settings' MaxTiles.
        var huge = (byte[])good.Clone();
        BitConverter.GetBytes(1e30f).CopyTo(huge, TilesX() - 12);
        AssertRefused(huge);
        // More tiles than the grid holds.
        var many = (byte[])good.Clone();
        BitConverter.GetBytes(tilesX * tilesZ + 1).CopyTo(many, at - 8);
        AssertRefused(many);

        // Inside a tile: an internal neighbour, a BV leaf, a vertex index, a detail mesh range out of range.
        AssertRefused(CraftTile(t => t.polys[0].neis[0] = t.header.polyCount + 5));
        AssertRefused(CraftTile(t =>
        {
            var leaf = Array.FindIndex(t.bvTree, n => n.i >= 0);
            t.bvTree[leaf].i = t.header.polyCount + 3;
        }));
        AssertRefused(CraftTile(t => t.bvTree[0].i = -(t.header.bvNodeCount + 10))); // an escape past the tree's end
        AssertRefused(CraftTile(t => t.polys[0].verts[0] = t.header.vertCount + 1));
        AssertRefused(CraftTile(t =>
        {
            var d = t.detailMeshes[0];
            t.detailMeshes[0] = new DotRecast.Detour.DtPolyDetail(1 << 20, d.triBase, d.vertCount, d.triCount); // vertBase far past the detail vertices
        }));

        // The untouched round trip still loads and answers queries; external links (flagged) are allowed.
        var mesh = new NavMesh3D();
        mesh.SetData(NavMeshData.Read(CraftTile(_ => { })));
        Assert.Equal(NavPathStatus.Complete, mesh.FindPath(new Vector3(-5, 0, -5), new Vector3(5, 0, 5), new Vector3[32], out _));
    }

    [Fact]
    public void A_bake_finishing_after_SetData_Use_or_Clear_never_overrides_them()
    {
        using var t = TestApp.Create(app => app.AddPlugin(new NavigationPlugin()));
        var mesh = t.Get<NavMesh3D>();
        var chosen = NavMeshData.Bake(WallLevel(), null, TestContext.Current.CancellationToken);
        t.Files.Write("levels/wall.navmesh", chosen.ToBytes());

        foreach (var choose in new Action[]
                 {
                     () => mesh.SetData(chosen),
                     () => mesh.Clear(),
                     () => mesh.Use(NavMeshAsset.LoadNow(t.Assets, "levels/wall.navmesh"), t.Assets),
                 })
        {
            using var gate = new ManualResetEventSlim();
            var job = mesh.StartBake(OpenFloor(), new NavMeshSettings(), _ => gate.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            choose();
            var data = mesh.Data;
            gate.Set();
            Assert.ThrowsAny<Exception>(() => Wait(job.Task)); // cancelled
            t.Step(3);
            Assert.Same(data, mesh.Data);
            Assert.True(job.IsApplied);
            Assert.False(job.Succeeded);
        }
    }

    [Fact]
    public void NavMeshAsset_LoadsThroughTheAssetServer()
    {
        using var t = TestApp.Create(app => app.AddPlugin(new NavigationPlugin()));
        t.Files.Write("levels/wall.navmesh", NavMeshData.Bake(WallLevel(), null, TestContext.Current.CancellationToken).ToBytes());
        var mesh = t.Get<NavMesh3D>();
        Assert.False(mesh.IsReady);

        var asset = NavMeshAsset.Load(t.Assets, "levels/wall.navmesh");
        mesh.Use(asset, t.Assets);
        t.WaitForAssets().Step();

        Assert.True(mesh.IsReady);
        Assert.Equal(NavPathStatus.Complete, mesh.FindPath(Left, Right, new Vector3[32], out _));
    }

    [Fact]
    public void BakeAsync_RunsInTheBackgroundWithoutBlockingFrames()
    {
        using var t = TestApp.Create(app => app.AddPlugin(new NavigationPlugin()));
        var mesh = t.Get<NavMesh3D>();
        using var gate = new ManualResetEventSlim();

        var job = mesh.StartBake(WallLevel(), new NavMeshSettings(), _ => gate.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        t.Step(10); // frames keep running while the bake is held

        Assert.False(job.IsCompleted);
        Assert.False(mesh.IsReady);
        Assert.Same(job, mesh.CurrentBake);

        gate.Set();
        Assert.True(Wait(job.Task));
        Assert.True(job.Succeeded);
        Assert.False(mesh.IsReady, "results are applied on the main thread, in the next frame");
        t.Step();
        Assert.True(mesh.IsReady);
        Assert.True(job.IsApplied);
    }

    [Fact]
    public void BakeAsync_NewerBakeCancelsOlder_AndFailuresReportErrors()
    {
        using var t = TestApp.Create(app => app.AddPlugin(new NavigationPlugin()));
        var mesh = t.Get<NavMesh3D>();
        using var gate = new ManualResetEventSlim();
        var old = mesh.StartBake(WallLevel(), new NavMeshSettings(), token => gate.Wait(token));
        var empty = mesh.BakeAsync(new NavGeometry());
        Assert.Throws<AggregateException>(() => Wait(old.Task));
        Assert.False(old.Succeeded);
        Assert.Throws<AggregateException>(() => Wait(empty.Task));
        Assert.Contains("no triangles", empty.Error);
        t.Step();
        Assert.False(mesh.IsReady);
    }

    [Fact]
    public void DebugGeometry_CoversTheWalkableFloor()
    {
        var mesh = Mesh(OpenFloor());
        var tris = new List<NavDebugTriangle>();
        var edges = new List<NavDebugEdge>();
        Assert.True(mesh.GetDebugTriangles(tris) > 0);
        Assert.True(mesh.GetDebugEdges(edges) > 0);
        Assert.Contains(edges, e => e.IsBoundary);
        var area = 0f;
        foreach (var t in tris) area += Vector3.Cross(t.B - t.A, t.C - t.A).Length() / 2;
        Assert.InRange(area, 19 * 19 - 10, 20 * 20); // shrunk by the agent radius at the outer edge
        Assert.All(tris, t => Assert.Equal(NavArea.Walkable, t.Area));
    }

    [Fact]
    public void Settings_AreValidated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new NavMeshSettings { CellSize = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NavMeshSettings { VertsPerPoly = 7 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NavigationPlugin(new NavigationConfig { MaxCorners = 1 }));
        Assert.Throws<ArgumentException>(() => NavMeshData.Bake(new NavGeometry(), null, TestContext.Current.CancellationToken));
        Assert.Throws<InvalidOperationException>(() => NavMeshData.Bake(OpenFloor(), new NavMeshSettings { MaxTiles = 1, TileSize = 16 }, TestContext.Current.CancellationToken));
        var s = new NavMeshSettings();
        s.SetAreaFlags(3, 9);
        var copy = s.Copy();
        s.SetAreaFlags(3, 1);
        Assert.Equal(9, copy.GetAreaFlags(3));
    }

    [Fact]
    public void PublicApi_ExposesNoBackendTypes()
    {
        Assert.Empty(SdkBoundary.FindViolations(typeof(NavMesh3D).Assembly));
        Assert.Empty(SdkBoundary.FindViolations(typeof(Physics3D.PhysicsNavGeometrySource).Assembly));
        Assert.Contains("DotRecast", SdkBoundary.ForbiddenNamespaces);
    }

    private static float MaxZ(ReadOnlySpan<Vector3> corners)
    {
        var m = float.MinValue;
        foreach (var c in corners) m = MathF.Max(m, c.Z);
        return m;
    }

    private static int FindDetourMagic(byte[] bytes)
    {
        // Detour writes 'DNAV' as a little-endian int: bytes 'V','A','N','D'.
        for (var i = 0; i + 4 <= bytes.Length; i++)
            if (bytes[i] == 'V' && bytes[i + 1] == 'A' && bytes[i + 2] == 'N' && bytes[i + 3] == 'D') return i;
        throw new InvalidOperationException("no tile");
    }
}

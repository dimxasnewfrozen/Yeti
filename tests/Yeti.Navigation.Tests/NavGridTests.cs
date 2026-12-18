using System.Numerics;
using Yeti.Navigation;
using Yeti.Tilemaps;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Navigation.Tests;

public class NavGridTests
{
    private static Vector2 C(NavGrid2D g, int x, int y) => g.CellCenter(x, y);

    [Fact]
    public void FindPath_IntoAList_DoesNotAllocate_EvenForLongCornerLimits()
    {
        var g = new NavGrid2D(40, 40, Vector2.One) { Smoothing = false, Connectivity = NavGridConnectivity.Four };
        var list = new List<Vector2>(1024);
        g.FindPath(C(g, 0, 0), C(g, 30, 30), list, maxCorners: 1000); // warm: grows the scratch once
        var before = GC.GetAllocatedBytesForCurrentThread();
        var failed = 0;
        for (var i = 0; i < 20; i++) failed += g.FindPath(C(g, 0, 0), C(g, 30, 30), list, maxCorners: 1000) == NavPathStatus.Complete ? 0 : 1;
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(0, failed);
        Assert.True(list.Count >= 2);
    }

    [Fact]
    public void FourConnectivity_WalksAlongAxes()
    {
        var g = new NavGrid2D(10, 10, Vector2.One) { Connectivity = NavGridConnectivity.Four, Smoothing = false };
        Span<Vector2> corners = stackalloc Vector2[64];

        Assert.Equal(NavPathStatus.Complete, g.FindPath(C(g, 0, 0), C(g, 3, 3), corners, out var n));

        Assert.Equal(7, n); // start, 5 cells between, end: 6 axis steps
        for (var i = 1; i < n; i++)
        {
            var d = corners[i] - corners[i - 1];
            Assert.True(d.X == 0 || d.Y == 0, "4-connected steps are axis-aligned");
        }
    }

    [Fact]
    public void EightConnectivity_TakesDiagonals()
    {
        var g = new NavGrid2D(10, 10, Vector2.One) { Smoothing = false };
        Span<Vector2> corners = stackalloc Vector2[64];

        Assert.Equal(NavPathStatus.Complete, g.FindPath(C(g, 0, 0), C(g, 3, 3), corners, out var n));

        Assert.Equal(4, n); // three diagonal steps
    }

    [Fact]
    public void CornerCutting_IsARule()
    {
        var g = new NavGrid2D(4, 4, Vector2.One) { Smoothing = false };
        g.SetWalkable(1, 0, false);
        Span<Vector2> corners = stackalloc Vector2[16];

        g.Diagonals = NavGridDiagonals.NoCornerCutting;
        Assert.Equal(NavPathStatus.Complete, g.FindPath(C(g, 0, 0), C(g, 1, 1), corners, out var n));
        Assert.Equal(3, n); // around the blocked corner through (0, 1)
        Assert.Equal(C(g, 0, 1), corners[1]);

        g.Diagonals = NavGridDiagonals.CornerCutting;
        Assert.Equal(NavPathStatus.Complete, g.FindPath(C(g, 0, 0), C(g, 1, 1), corners, out n));
        Assert.Equal(2, n); // straight across the corner

        // Never between two blocked cells.
        g.SetWalkable(0, 1, false);
        Assert.Equal(NavPathStatus.Partial, g.FindPath(C(g, 0, 0), C(g, 1, 1), corners, out _));
    }

    [Fact]
    public void Smoothing_DropsCornersWithLineOfSight()
    {
        var g = new NavGrid2D(20, 20, new Vector2(16, 16));
        // A wall at x = 10 from y = 0 to 14.
        for (var y = 0; y < 15; y++) g.SetWalkable(10, y, false);
        Span<Vector2> corners = stackalloc Vector2[64];
        var start = C(g, 2, 2);
        var end = C(g, 17, 2);

        Assert.Equal(NavPathStatus.Complete, g.FindPath(start, end, corners, out var smooth));
        g.Smoothing = false;
        Assert.Equal(NavPathStatus.Complete, g.FindPath(start, end, corners, out var raw));

        Assert.True(smooth < raw);
        Assert.InRange(smooth, 3, 5); // start, around the wall's end, end
        g.Smoothing = true;
        g.FindPath(start, end, corners, out smooth);
        for (var i = 1; i < smooth; i++) Assert.True(g.HasLineOfSight(corners[i - 1], corners[i]));
    }

    [Fact]
    public void CostsAndUnreachable()
    {
        var g = new NavGrid2D(10, 3, Vector2.One) { Smoothing = false, Connectivity = NavGridConnectivity.Four };
        for (var x = 2; x < 8; x++) g.SetCost(x, 1, 50); // a swamp along the middle row
        Span<Vector2> corners = stackalloc Vector2[64];
        g.FindPath(C(g, 0, 1), C(g, 9, 1), corners, out var n);
        var usesSwamp = false;
        for (var i = 0; i < n; i++) usesSwamp |= corners[i].Y == 1.5f && corners[i].X is > 2 and < 8;
        Assert.False(usesSwamp, "costly cells are avoided");

        for (var y = 0; y < 3; y++) g.SetWalkable(5, y, false);
        Assert.Equal(NavPathStatus.Partial, g.FindPath(C(g, 0, 1), C(g, 9, 1), corners, out n));
        Assert.True(corners[n - 1].X < 5);
        Assert.Equal(NavPathStatus.Failed, g.FindPath(new Vector2(-5, -5), C(g, 9, 1), corners, out _));
    }

    [Fact]
    public void FindPath_DoesNotAllocate()
    {
        var g = new NavGrid2D(64, 64, Vector2.One);
        for (var y = 0; y < 60; y++) g.SetWalkable(32, y, false);
        var corners = new Vector2[64];
        g.FindPath(C(g, 1, 1), C(g, 62, 1), corners, out _);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 20; i++) g.FindPath(C(g, 1, 1), C(g, 62, 1), corners, out _);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void BuildFromTileMap_BlocksCollisionCells()
    {
        var map = new TileMap2D
        {
            CellSize = new Vector2(16, 16),
            Layers = [new TileMapLayer("floor") { Tiles = new TileGrid(10, 10) }, new TileMapLayer("walls") { Collision = true, Tiles = new TileGrid(10, 10) }],
        };
        map.Layers[0].Tiles.Fill(new TileCoord(0, 0), new TileCoord(9, 9), new TileCell(1));
        map.SetCell(1, 4, 4, new TileCell(2));
        var g = new NavGrid2D();

        Assert.True(g.BuildFromTileMap(map, null, new Vector2(100, 50)));

        Assert.Equal(10, g.Width);
        Assert.Equal(10, g.Height);
        Assert.Equal(new Vector2(100, 50), g.Origin);
        Assert.False(g.IsWalkable(4, 4));
        Assert.True(g.IsWalkable(3, 4));
        Assert.Equal((4, 4), g.WorldToCell(new Vector2(100 + 4 * 16 + 1, 50 + 4 * 16 + 1)));
    }

    [Fact]
    public void GridSource_KeepsTheResourceInSyncWithTheMap()
    {
        using var t = TestApp.Create(app => app.AddPlugin(new NavigationPlugin()));
        var map = new TileMap2D { CellSize = new Vector2(16, 16), Layers = [new TileMapLayer("walls") { Collision = true, Tiles = new TileGrid(8, 8) }] };
        var e = t.World.CreateEntity(new Transform2D(), map, new NavGridSource2D());
        t.Step();
        var grid = t.Get<NavGrid2D>();
        Assert.Equal(8, grid.Width);
        Assert.True(grid.IsWalkable(3, 3));

        e.Get<TileMap2D>().SetCell(0, 3, 3, new TileCell(1));
        t.Step();
        Assert.False(grid.IsWalkable(3, 3));
    }
}

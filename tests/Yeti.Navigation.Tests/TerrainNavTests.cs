using System.Numerics;
using Yeti.Assets;
using Yeti.Terrains;
using Yeti.Transforms;
using static Yeti.Navigation.Tests.NavKit;

namespace Yeti.Navigation.Tests;

/// <summary>M18: navmeshes bake from terrains through NavigationPlugin's terrain source, with no physics.</summary>
public class TerrainNavTests
{
    [Fact]
    public void A_navmesh_bakes_on_terrain_and_paths_go_around_a_steep_mound()
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        app.AddPlugin(new NavigationPlugin());
        app.Startup();
        var assets = app.Resources.Get<AssetServer>();
        var handle = TerrainAsset.LoadNow(assets, "yeti:terrain/flat?samples=65&size=64&chunk=16&height=50");
        Assert.True(handle.TryGet(assets, out var data));
        // Gentle waves (walkable) and a steep cone in the middle (too steep to cross).
        for (var z = 0; z < 65; z++)
            for (var x = 0; x < 65; x++)
            {
                var cone = MathF.Max(0f, 12f - 2.5f * Vector2.Distance(new Vector2(x, z), new Vector2(32, 32)));
                data.SetHeight(x, z, 5f + MathF.Sin(x * 0.2f) * 0.8f + cone);
            }
        data.MarkHeightsChanged();
        app.World.CreateEntity(new Transform3D(new Vector3(-32, 0, -32)), new Terrain(handle));

        var mesh = app.Resources.Get<NavMesh3D>();
        Assert.Contains(mesh.Sources, s => s is TerrainNavGeometrySource);
        var geometry = new NavGeometry();
        foreach (var source in mesh.Sources) source.Collect(app.World, geometry);
        Assert.Equal(64 * 64 * 2, geometry.TriangleCount);
        mesh.Bake(geometry);
        Assert.True(mesh.IsReady);

        var terrains = app.Resources.Get<Yeti.Terrains.TerrainQueries>();
        Assert.True(terrains.SampleHeight(new Vector3(-25, 0, 0), out var startY));
        Assert.True(terrains.SampleHeight(new Vector3(25, 0, 0), out var endY));
        Span<Vector3> corners = stackalloc Vector3[64];
        var status = mesh.FindPath(new Vector3(-25, startY, 0), new Vector3(25, endY, 0), corners, out var n);
        Assert.Equal(NavPathStatus.Complete, status);
        Assert.True(n >= 3, "the straight line crosses the cone, so the path bends");
        for (var i = 0; i < n; i++)
        {
            Assert.True(terrains.SampleHeight(corners[i], out var ground));
            Assert.InRange(corners[i].Y, ground - 1f, ground + 1f); // on the terrain's surface
            Assert.True(Vector2.Distance(new Vector2(corners[i].X, corners[i].Z), Vector2.Zero) > 3.5f, $"corner {corners[i]} is on the cone");
        }

        // Navigation can leave terrains out.
        var excluded = new App(new AppConfig());
        excluded.AddPlugin(new NavigationPlugin(new NavigationConfig { IncludeTerrain = false }));
        Assert.DoesNotContain(excluded.Resources.Get<NavMesh3D>().Sources, s => s is TerrainNavGeometrySource);
        app.Shutdown();
    }
}

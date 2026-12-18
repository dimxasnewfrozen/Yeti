using System.Numerics;
using Yeti.Terrains;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Editor.Tests;

/// <summary>M18 integration: the editor's painting surfaces include terrains, so the scatter brush paints onto them.</summary>
public class EditorSurfacesTerrainTests
{
    [Fact]
    public void Editor_surfaces_hit_terrains_unless_turned_off()
    {
        using var t = TestApp.Create();
        var handle = TerrainAsset.LoadNow(t.Assets, "yeti:terrain/flat?samples=65&size=64&chunk=16&height=50");
        Assert.True(handle.TryGet(t.Assets, out var data));
        for (var z = 0; z < 65; z++)
            for (var x = 0; x < 65; x++)
                data.SetHeight(x, z, 5f + 0.25f * x);
        data.MarkHeightsChanged();
        t.World.CreateEntity(new Transform3D(new Vector3(-32, 1, -32)), new Terrain(handle));
        var surfaces = new EditorSurfaces(null, t.Get<TerrainQueries>());

        // Straight down at x = 0 (local 32): 5 + 8 + the entity's 1.
        Assert.True(surfaces.Raycast(new Vector3(0, 50, 0), -Vector3.UnitY, 100f, out var point, out var normal));
        Assert.Equal(14f, point.Y, 3);
        Assert.True(Vector3.Distance(Vector3.Normalize(new Vector3(-0.25f, 1, 0)), normal) < 1e-3f);
        Assert.False(surfaces.Raycast(new Vector3(0, 50, 0), -Vector3.UnitY, 20f, out _, out _)); // out of reach

        // Terrains can be turned off.
        surfaces.IncludeTerrains = false;
        Assert.False(surfaces.Raycast(new Vector3(0, 50, 0), -Vector3.UnitY, 100f, out _, out _));
        surfaces.IncludeTerrains = true;

        // A game hook nearer than the terrain wins; a farther one doesn't.
        surfaces.Add((Vector3 o, Vector3 d, float max, out float distance, out Vector3 n) =>
        {
            distance = o.Y - 20f;
            n = Vector3.UnitY;
            return distance >= 0 && distance <= max;
        });
        Assert.True(surfaces.Raycast(new Vector3(0, 50, 0), -Vector3.UnitY, 100f, out point, out _));
        Assert.Equal(20f, point.Y, 3);
        Assert.True(surfaces.Raycast(new Vector3(30, 50, 0), -Vector3.UnitY, 100f, out point, out _));
        Assert.Equal(21.5f, point.Y, 3); // the terrain rises above the hook's plane there: 5 + 15.5 + 1
    }
}

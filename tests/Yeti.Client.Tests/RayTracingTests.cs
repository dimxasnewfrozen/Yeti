using System.Numerics;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Terrains;

namespace Yeti.Client.Tests;

/// <summary>
/// M23b B1 (D-077): the ray-tracing scene's pure parts. The build budget spreads bottom levels over frames and always moves
/// the queue; the top level is kept, refitted or rebuilt by what changed; capacities grow with headroom; a terrain's grid
/// is its height field at the chosen step, wound up; the settings check their ranges and default to off.
/// </summary>
public class RayTracingTests
{
    [Fact]
    public void The_build_budget_takes_the_longest_prefix_that_fits_and_never_stalls()
    {
        Assert.Equal(0, RayTracingPolicy.BuildBatch([], 1000));
        Assert.Equal(3, RayTracingPolicy.BuildBatch([100, 200, 300, 500], 600));
        Assert.Equal(4, RayTracingPolicy.BuildBatch([100, 200, 300, 400], 1000));
        Assert.Equal(1, RayTracingPolicy.BuildBatch([5000, 10, 10], 1000)); // larger than the budget: alone in its frame
        Assert.Equal(1, RayTracingPolicy.BuildBatch([600, 500], 1000)); // in order: the second doesn't fit, nothing skips ahead
    }

    [Fact]
    public void A_queue_over_the_budget_drains_over_frames()
    {
        var queue = new List<int>();
        for (var i = 0; i < 40; i++) queue.Add(12_000 + i * 500);
        var frames = 0;
        long total = 0;
        while (queue.Count > 0)
        {
            var n = RayTracingPolicy.BuildBatch(queue.ToArray(), 100_000);
            long built = 0;
            for (var i = 0; i < n; i++) built += queue[i];
            Assert.True(built <= 100_000 || n == 1);
            total += built;
            queue.RemoveRange(0, n);
            frames++;
        }
        Assert.Equal(40 * 12_000 + 500L * 39 * 40 / 2, total);
        Assert.InRange(frames, 9, 11); // 870,000 triangles at 100,000 a frame, whole meshes only
    }

    private static AccelerationStructureInstance Instance(float x, ulong blas = 0x1000, uint index = 0, byte mask = 1) =>
        AccelerationStructureInstance.Create(Matrix4x4.CreateTranslation(x, 0, 0), blas, index, mask);

    [Fact]
    public void The_top_level_is_rebuilt_when_the_instance_set_changes()
    {
        AccelerationStructureInstance[] last = [Instance(0), Instance(1, index: 1)];
        Assert.Equal(RayTracingTopLevelAction.Rebuilt, RayTracingPolicy.TopLevel(last, [], hasTopLevel: false, recreated: false, 0, 30));
        Assert.Equal(RayTracingTopLevelAction.Rebuilt, RayTracingPolicy.TopLevel(last, last, hasTopLevel: true, recreated: true, 0, 30));
        Assert.Equal(RayTracingTopLevelAction.Rebuilt, RayTracingPolicy.TopLevel([Instance(0)], last, true, false, 0, 30)); // one removed
        Assert.Equal(RayTracingTopLevelAction.Rebuilt, RayTracingPolicy.TopLevel([Instance(0), Instance(1, blas: 0x2000, index: 1)], last, true, false, 0, 30)); // another mesh
        Assert.Equal(RayTracingTopLevelAction.Rebuilt, RayTracingPolicy.TopLevel([Instance(0), Instance(1, index: 1, mask: 4)], last, true, false, 0, 30)); // another mask
    }

    [Fact]
    public void The_top_level_is_refitted_when_only_transforms_move_and_kept_when_nothing_does()
    {
        AccelerationStructureInstance[] last = [Instance(0), Instance(1, index: 1)];
        AccelerationStructureInstance[] moved = [Instance(0), Instance(1.5f, index: 1)];
        Assert.Equal(RayTracingTopLevelAction.Kept, RayTracingPolicy.TopLevel(last, last, true, false, 5, 30));
        Assert.Equal(RayTracingTopLevelAction.Refitted, RayTracingPolicy.TopLevel(moved, last, true, false, 29, 30));
        Assert.Equal(RayTracingTopLevelAction.Rebuilt, RayTracingPolicy.TopLevel(moved, last, true, false, 30, 30)); // refits drift: rebuilt every interval
        Assert.Equal(RayTracingTopLevelAction.Rebuilt, RayTracingPolicy.TopLevel(moved, last, true, false, 0, 0)); // interval 0: never refit
    }

    [Fact]
    public void A_refitted_bottom_level_makes_the_top_level_at_least_refit_though_nothing_moved()
    {
        // The M23b review: a dynamic mesh (rewritten through UpdateStream) refits its bottom level every frame, and may grow
        // past its old bounds; the top level holds the instance bounds, so it must take the new ones (Vulkan and DXR require it).
        AccelerationStructureInstance[] last = [Instance(0), Instance(1, index: 1)];
        Assert.Equal(RayTracingTopLevelAction.Refitted, RayTracingPolicy.TopLevel(last, last, true, false, 5, 30, bottomLevelsRefitted: true));
        Assert.Equal(RayTracingTopLevelAction.Rebuilt, RayTracingPolicy.TopLevel(last, last, true, false, 30, 30, bottomLevelsRefitted: true)); // the interval still applies
        Assert.Equal(RayTracingTopLevelAction.Kept, RayTracingPolicy.TopLevel(last, last, true, false, 5, 30, bottomLevelsRefitted: false));
    }

    [Fact]
    public void The_top_levels_capacity_has_headroom_within_the_limit()
    {
        Assert.Equal(64, RayTracingPolicy.Capacity(0, 1000));
        Assert.Equal(150, RayTracingPolicy.Capacity(100, 1000));
        Assert.Equal(1000, RayTracingPolicy.Capacity(900, 1000));
    }

    [Fact]
    public void Ray_tracing_is_off_by_default_and_its_settings_check_their_ranges()
    {
        var settings = new RayTracing();
        Assert.Equal(RayTracingMode.Off, settings.Mode);
        Assert.Equal(250_000, settings.BuildBudgetTriangles);
        Assert.True(settings.Compaction);
        Assert.Equal(0, settings.LodLevel);
        Assert.Equal(1, settings.TerrainSampleStep);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.BuildBudgetTriangles = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.MaxInstances = 1 << 24);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.TerrainSampleStep = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.FoliageMaxDensity = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.LodLevel = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.TopLevelRebuildInterval = -1);
    }

    [Theory]
    [InlineData(1, 17, 17)]
    [InlineData(2, 9, 9)]
    [InlineData(3, 7, 7)] // samples 0, 3, ..., 15 and the last one, 16
    public void A_terrains_grid_is_its_height_field_at_the_step(int step, int nx, int nz)
    {
        var data = new TerrainData(17, 17, new Vector2(32, 32), chunkSize: 16);
        for (var z = 0; z < 17; z++)
            for (var x = 0; x < 17; x++) data.SetHeight(x, z, x * 0.5f + z);
        var (positions, indices) = TerrainKind.TerrainGrid(data, step);
        Assert.Equal(nx * nz, positions.Length);
        Assert.Equal((nx - 1) * (nz - 1) * 6, indices.Length);
        Assert.Equal(new Vector3(0, 0, 0), positions[0]);
        Assert.Equal(new Vector3(32, 16 * 0.5f + 16, 32), positions[^1]); // the far corner is always a vertex
        Assert.Equal(data.GetHeight(step, 0), positions[1].Y);
        for (var t = 0; t < indices.Length; t += 3)
        {
            var a = positions[indices[t]];
            var n = Vector3.Cross(positions[indices[t + 1]] - a, positions[indices[t + 2]] - a);
            Assert.True(n.Y > 0, "every triangle faces up (counter-clockwise seen from above)");
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(8)] // a chunk is one quad
    public void A_terrains_grid_has_the_drawn_triangles_of_its_level(int step)
    {
        // Two by three chunks: every chunk's drawn triangles (no coarser neighbour), in world samples, are the traced ones.
        const int n = 8;
        var data = new TerrainData(2 * n + 1, 3 * n + 1, new Vector2(2 * n, 3 * n), chunkSize: n);
        var (positions, indices) = TerrainKind.TerrainGrid(data, step);
        var traced = new HashSet<(int, int, int)>();
        static int Key(int x, int z) => z * 1000 + x;
        static (int, int, int) Sorted(int a, int b, int c)
        {
            Span<int> k = [a, b, c];
            k.Sort();
            return (k[0], k[1], k[2]);
        }
        for (var t = 0; t < indices.Length; t += 3)
            traced.Add(Sorted(At(t), At(t + 1), At(t + 2)));
        int At(int i) => Key((int)MathF.Round(positions[indices[i]].X), (int)MathF.Round(positions[indices[i]].Z));

        var drawn = new HashSet<(int, int, int)>();
        var chunk = new List<ushort>();
        TerrainLod.Build(n, BitOperations.Log2((uint)step), 0, chunk);
        for (var cz = 0; cz < 3; cz++)
            for (var cx = 0; cx < 2; cx++)
                for (var t = 0; t < chunk.Count; t += 3)
                    drawn.Add(Sorted(Vertex(cx, cz, chunk[t]), Vertex(cx, cz, chunk[t + 1]), Vertex(cx, cz, chunk[t + 2])));
        Assert.True(drawn.SetEquals(traced));

        static int Vertex(int cx, int cz, int i) => Key(cx * n + i % (n + 1), cz * n + i / (n + 1));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)] // no level of detail has this step: the plain grid
    public void A_twisted_cell_is_split_along_the_terrains_diagonal(int step)
    {
        // One raised corner per cell of the step: the cell's middle is on the (x, z) to (x + 1, z + 1) diagonal, where
        // SampleHeight, collision and the drawn terrain have it, not on the other one.
        var data = new TerrainData(17, 17, new Vector2(16, 16), chunkSize: 16);
        int x = 2 * step, z = 2 * step; // an inner cell, away from the chunk's border strips
        data.SetHeight(x, z, 1f);
        var (positions, indices) = TerrainKind.TerrainGrid(data, step);
        var middle = new Vector2(x + step * 0.5f, z + step * 0.5f);
        var found = false;
        for (var t = 0; t < indices.Length; t += 3)
            for (var e = 0; e < 3; e++)
            {
                var a = positions[indices[t + e]];
                var b = positions[indices[t + (e + 1) % 3]];
                if (Vector2.Distance(new Vector2(a.X + b.X, a.Z + b.Z) * 0.5f, middle) > 1e-3f) continue;
                found = true;
                Assert.Equal(0.5f * (data.GetHeight(x, z) + data.GetHeight(x + step, z + step)), 0.5f * (a.Y + b.Y), 1e-3f);
            }
        Assert.True(found, "an edge crosses the cell's middle");
    }
}

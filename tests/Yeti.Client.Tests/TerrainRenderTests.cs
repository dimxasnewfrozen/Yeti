using System.Numerics;
using Yeti.Graphics;
using Yeti.Testing;

namespace Yeti.Client.Tests;

/// <summary>M18 terrain rendering logic without a window: level selection, seam stitching, and allocation-free culling.</summary>
public class TerrainRenderTests
{
    private static List<ushort> Build(int n, int level, int mask)
    {
        var list = new List<ushort>();
        TerrainLod.Build(n, level, mask, list);
        return list;
    }

    private static (int X, int Z) At(int index, int n) => (index % (n + 1), index / (n + 1));

    [Theory]
    [InlineData(4)]
    [InlineData(16)]
    [InlineData(32)]
    public void Every_level_and_seam_variant_covers_the_chunk_counter_clockwise(int n)
    {
        for (var level = 0; level < TerrainLod.LevelCount(n); level++)
            for (var mask = 0; mask < 16; mask++)
            {
                var indices = Build(n, level, mask);
                Assert.Equal(0, indices.Count % 3);
                long twiceArea = 0;
                for (var t = 0; t < indices.Count; t += 3)
                {
                    var (x0, z0) = At(indices[t], n);
                    var (x1, z1) = At(indices[t + 1], n);
                    var (x2, z2) = At(indices[t + 2], n);
                    var up = (z1 - z0) * (x2 - x0) - (x1 - x0) * (z2 - z0);
                    Assert.True(up > 0, $"n {n} level {level} mask {mask}: triangle {t / 3} isn't counter-clockwise from above");
                    twiceArea += up;
                }
                Assert.Equal(2L * n * n, twiceArea); // no gaps, no overlaps (all triangles face up)
            }
    }

    /// <summary>The positions along one side of a chunk that its triangles use.</summary>
    private static SortedSet<int> EdgeVertices(int n, List<ushort> indices, int side)
    {
        var set = new SortedSet<int>();
        foreach (var i in indices)
        {
            var (x, z) = At(i, n);
            switch (side)
            {
                case TerrainLod.NegZ when z == 0: set.Add(x); break;
                case TerrainLod.PosX when x == n: set.Add(z); break;
                case TerrainLod.PosZ when z == n: set.Add(x); break;
                case TerrainLod.NegX when x == 0: set.Add(z); break;
            }
        }
        return set;
    }

    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    public void A_stitched_side_meets_a_coarser_neighbour_vertex_for_vertex(int n)
    {
        for (var level = 0; level < TerrainLod.LevelCount(n) - 1; level++)
        {
            // This chunk's +X side, stitched, against the next chunk's -X side at one level coarser (not stitched).
            var fine = EdgeVertices(n, Build(n, level, TerrainLod.PosX), TerrainLod.PosX);
            var coarse = EdgeVertices(n, Build(n, level + 1, 0), TerrainLod.NegX);
            Assert.Equal(coarse, fine);
            // Unstitched, the same side uses every vertex of its own level.
            var own = EdgeVertices(n, Build(n, level, 0), TerrainLod.PosX);
            Assert.Equal(n / (1 << level) + 1, own.Count);
            // And every side can be stitched at once.
            var all = Build(n, level, 15);
            foreach (var side in new[] { TerrainLod.NegZ, TerrainLod.PosX, TerrainLod.PosZ, TerrainLod.NegX })
                Assert.Equal(coarse, EdgeVertices(n, all, side));
        }
    }

    [Fact]
    public void Levels_grow_with_distance_and_neighbours_differ_by_at_most_one()
    {
        Assert.Equal(0, TerrainLod.Select(10, 48, 4));
        Assert.Equal(1, TerrainLod.Select(48, 48, 4));
        Assert.Equal(2, TerrainLod.Select(100, 48, 4));
        Assert.Equal(4, TerrainLod.Select(10_000, 48, 4));
        Assert.Equal(0, TerrainLod.Select(10_000, 48, 0)); // LOD off

        // A 32 x 32 grid of 32 m chunks, base distance one chunk: any camera, any neighbours.
        var size = new Vector2(32);
        var random = new Random(7);
        for (var trial = 0; trial < 200; trial++)
        {
            var camera = new Vector3(random.NextSingle() * 1400 - 200, random.NextSingle() * 300, random.NextSingle() * 1400 - 200);
            for (var cz = 0; cz < 32; cz++)
                for (var cx = 0; cx < 31; cx++)
                {
                    var a = TerrainLod.ChunkLevel(camera, Vector3.Zero, size, cx, cz, 0, 80, 32.032f, 5);
                    var b = TerrainLod.ChunkLevel(camera, Vector3.Zero, size, cx + 1, cz, 0, 80, 32.032f, 5);
                    Assert.True(Math.Abs(a - b) <= 1, $"camera {camera}: chunks ({cx}, {cz}) and ({cx + 1}, {cz}) at levels {a} and {b}");
                }
        }
    }

    [Fact]
    public void The_index_table_holds_every_variant()
    {
        var table = TerrainIndexTable.Build(16);
        Assert.Equal(5, table.Levels);
        var (offset, count) = table.Range(0, 0);
        Assert.Equal((0, 16 * 16 * 6), (offset, count));
        var (o2, c2) = table.Range(2, 5);
        Assert.True(o2 > 0 && c2 > 0 && o2 + c2 <= table.Indices.Length);
        Assert.Equal(table.Range(4, 0).Count, table.Range(4, 9).Count); // the coarsest level never stitches
    }

    [Fact]
    public void Culling_and_level_selection_allocate_nothing()
    {
        // 32 x 32 chunks: cull their spheres against a camera frustum and pick each visible chunk's level and seams.
        const int chunks = 32;
        var size = new Vector2(16);
        var centers = new Vector3[chunks * chunks];
        for (var cz = 0; cz < chunks; cz++)
            for (var cx = 0; cx < chunks; cx++)
                centers[cz * chunks + cx] = new Vector3((cx + 0.5f) * size.X, 10, (cz + 0.5f) * size.Y);
        var camera = new Vector3(100, 30, 100);
        var view = Matrix4x4.CreateLookAt(camera, camera + new Vector3(1, -0.3f, 0.6f), Vector3.UnitY);
        var frustum = Frustum.From(view * Matrix4x4.CreatePerspectiveFieldOfView(1.1f, 16f / 9f, 0.1f, 1000f));
        var visible = 0;
        var levels = 0;
        void Select()
        {
            visible = levels = 0;
            for (var i = 0; i < centers.Length; i++)
            {
                if (!frustum.Intersects(centers[i], 12f)) continue;
                visible++;
                var (level, mask) = TerrainLod.LevelAndMask(camera, Vector3.Zero, size, i % chunks, i / chunks, chunks, chunks, 0, 20, 24.024f, 4);
                levels += level + mask;
            }
        }
        Action run = Select;
        run();
        Assert.InRange(visible, 1, centers.Length - 1); // some culled, some kept
        Allocations.AssertNone(run);
    }
}

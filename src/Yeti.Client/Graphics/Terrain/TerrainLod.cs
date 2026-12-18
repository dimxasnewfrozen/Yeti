using System.Numerics;

namespace Yeti.Graphics;

/// <summary>
/// Geomipmapping for terrain chunks: distance-based level of detail and the shared index buffers, with seams stitched
/// so neighbouring chunks at different levels meet without cracks. Pure maths (no GPU), so it is tested directly.
/// </summary>
/// <remarks>
/// <para>
/// <b>Levels.</b> Level <c>l</c> draws every <c>2^l</c>-th vertex of a chunk of <c>n</c> cells. A chunk at distance
/// <c>d</c> from the camera (to its box) uses level 0 within <c>base</c> meters, then one level more per doubling:
/// <c>floor(log2(d / base)) + 1</c>, capped at the maximum. With <c>base</c> at least one chunk's size, two neighbours'
/// distances differ by at most <c>base</c>, so their levels differ by at most one.
/// </para>
/// <para>
/// <b>Seams.</b> A side whose neighbour is one level coarser uses only every second edge vertex there, so both chunks
/// share exactly the same edge vertices (no T-junctions). Each chunk is an inner grid plus four border strips
/// triangulated between the edge and the first inner row; one index range per (level, coarser-sides mask) is built
/// once and shared by every chunk.
/// </para>
/// </remarks>
internal static class TerrainLod
{
    /// <summary>Mask bit: the -Z side (z = 0) borders a coarser chunk.</summary>
    public const int NegZ = 1;

    /// <summary>Mask bit: the +X side (x = n).</summary>
    public const int PosX = 2;

    /// <summary>Mask bit: the +Z side (z = n).</summary>
    public const int PosZ = 4;

    /// <summary>Mask bit: the -X side (x = 0).</summary>
    public const int NegX = 8;

    /// <summary>The number of levels a chunk of <paramref name="n"/> cells (a power of two) has: log2(n) + 1.</summary>
    public static int LevelCount(int n) => System.Numerics.BitOperations.Log2((uint)n) + 1;

    /// <summary>
    /// The distance from <paramref name="camera"/> to a chunk: horizontally to its XZ rectangle, vertically to the
    /// terrain's whole height range (so the result moves by at most a chunk's size between neighbours).
    /// </summary>
    public static float Distance(Vector3 camera, Vector2 min, Vector2 max, float minY, float maxY)
    {
        var dx = MathF.Max(MathF.Max(min.X - camera.X, camera.X - max.X), 0f);
        var dz = MathF.Max(MathF.Max(min.Y - camera.Z, camera.Z - max.Y), 0f);
        var dy = MathF.Max(MathF.Max(minY - camera.Y, camera.Y - maxY), 0f);
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>The level for a chunk at <paramref name="distance"/>, with level 0 out to <paramref name="baseDistance"/>.</summary>
    public static int Select(float distance, float baseDistance, int maxLevel)
    {
        if (!(distance >= baseDistance) || maxLevel <= 0) return 0;
        var level = (int)MathF.Floor(MathF.Log2(distance / baseDistance)) + 1;
        return Math.Clamp(level, 0, maxLevel);
    }

    /// <summary>The level of chunk (<paramref name="cx"/>, <paramref name="cz"/>) of a terrain whose sample (0, 0) is at <paramref name="origin"/>.</summary>
    public static int ChunkLevel(Vector3 camera, Vector3 origin, Vector2 chunkSize, int cx, int cz, float minY, float maxY, float baseDistance, int maxLevel)
    {
        var min = new Vector2(origin.X + cx * chunkSize.X, origin.Z + cz * chunkSize.Y);
        return Select(Distance(camera, min, min + chunkSize, minY + origin.Y, maxY + origin.Y), baseDistance, maxLevel);
    }

    /// <summary>
    /// The level and stitch mask of chunk (<paramref name="cx"/>, <paramref name="cz"/>) in a grid of
    /// <paramref name="chunksX"/> × <paramref name="chunksZ"/>: a side is stitched when the neighbour there is coarser.
    /// </summary>
    public static (int Level, int Mask) LevelAndMask(Vector3 camera, Vector3 origin, Vector2 chunkSize, int cx, int cz, int chunksX, int chunksZ,
        float minY, float maxY, float baseDistance, int maxLevel)
    {
        var level = ChunkLevel(camera, origin, chunkSize, cx, cz, minY, maxY, baseDistance, maxLevel);
        if (level >= maxLevel) return (level, 0);
        var mask = 0;
        if (cz > 0 && ChunkLevel(camera, origin, chunkSize, cx, cz - 1, minY, maxY, baseDistance, maxLevel) > level) mask |= NegZ;
        if (cx < chunksX - 1 && ChunkLevel(camera, origin, chunkSize, cx + 1, cz, minY, maxY, baseDistance, maxLevel) > level) mask |= PosX;
        if (cz < chunksZ - 1 && ChunkLevel(camera, origin, chunkSize, cx, cz + 1, minY, maxY, baseDistance, maxLevel) > level) mask |= PosZ;
        if (cx > 0 && ChunkLevel(camera, origin, chunkSize, cx - 1, cz, minY, maxY, baseDistance, maxLevel) > level) mask |= NegX;
        return (level, mask);
    }

    /// <summary>
    /// Appends the triangles of a chunk of <paramref name="n"/> cells at <paramref name="level"/> with the sides in
    /// <paramref name="mask"/> stitched to a level one coarser, as vertex indices <c>z * (n + 1) + x</c>,
    /// counter-clockwise seen from above.
    /// </summary>
    public static void Build(int n, int level, int mask, List<ushort> into)
    {
        var s = 1 << level;
        if (s >= n)
        {
            Quad(n, 0, 0, n, into);
            return;
        }
        // The inner grid: cells between the first inner rows on every side.
        for (var z = s; z < n - s; z += s)
            for (var x = s; x < n - s; x += s)
                Quad(n, x, z, s, into);
        // The four border strips, each between its edge (every s or 2s vertices) and the first inner row.
        for (var side = 0; side < 4; side++)
            Strip(n, s, side, (mask & (1 << side)) != 0 ? 2 * s : s, into);
    }

    private static void Quad(int n, int x, int z, int s, List<ushort> into)
    {
        Triangle(n, x, z, x, z + s, x + s, z + s, into);
        Triangle(n, x, z, x + s, z + s, x + s, z, into);
    }

    /// <summary>
    /// Zips the edge vertices (every <paramref name="edgeStep"/>, t = 0..n) to the inner row (every <paramref name="s"/>,
    /// t = s..n-s, at depth s) of one side.
    /// </summary>
    private static void Strip(int n, int s, int side, int edgeStep, List<ushort> into)
    {
        int e = 0, i = s;
        while (e < n || i < n - s)
        {
            var advanceEdge = i >= n - s || (e < n && e + edgeStep <= i + s);
            if (advanceEdge)
            {
                SideTriangle(n, side, e, 0, e + edgeStep, 0, i, s, into);
                e += edgeStep;
            }
            else
            {
                SideTriangle(n, side, e, 0, i, s, i + s, s, into);
                i += s;
            }
        }
    }

    /// <summary>A triangle given in a side's (along, depth) coordinates.</summary>
    private static void SideTriangle(int n, int side, int t0, int d0, int t1, int d1, int t2, int d2, List<ushort> into)
    {
        Map(n, side, t0, d0, out var x0, out var z0);
        Map(n, side, t1, d1, out var x1, out var z1);
        Map(n, side, t2, d2, out var x2, out var z2);
        Triangle(n, x0, z0, x1, z1, x2, z2, into);
    }

    private static void Map(int n, int side, int t, int d, out int x, out int z)
    {
        switch (side)
        {
            case 0: (x, z) = (t, d); break;          // -Z edge
            case 1: (x, z) = (n - d, t); break;      // +X edge
            case 2: (x, z) = (t, n - d); break;      // +Z edge
            default: (x, z) = (d, t); break;         // -X edge
        }
    }

    /// <summary>Adds a triangle, swapping two corners if needed so it is counter-clockwise seen from above (+Y).</summary>
    private static void Triangle(int n, int x0, int z0, int x1, int z1, int x2, int z2, List<ushort> into)
    {
        var up = (z1 - z0) * (x2 - x0) - (x1 - x0) * (z2 - z0);
        if (up == 0) return; // degenerate: never produced, but harmless
        if (up < 0) (x1, z1, x2, z2) = (x2, z2, x1, z1);
        into.Add((ushort)(z0 * (n + 1) + x0));
        into.Add((ushort)(z1 * (n + 1) + x1));
        into.Add((ushort)(z2 * (n + 1) + x2));
    }
}

/// <summary>Every (level, mask) index range of a chunk size, in one array (one GPU index buffer).</summary>
internal sealed class TerrainIndexTable
{
    public readonly int ChunkSize;
    public readonly int Levels;
    public readonly ushort[] Indices;
    private readonly int[] _offsets, _counts;

    private TerrainIndexTable(int n, ushort[] indices, int[] offsets, int[] counts)
    {
        ChunkSize = n;
        Levels = TerrainLod.LevelCount(n);
        Indices = indices;
        _offsets = offsets;
        _counts = counts;
    }

    public static TerrainIndexTable Build(int n)
    {
        var levels = TerrainLod.LevelCount(n);
        var offsets = new int[levels * 16];
        var counts = new int[levels * 16];
        var all = new List<ushort>();
        for (var level = 0; level < levels; level++)
            for (var mask = 0; mask < 16; mask++)
            {
                offsets[level * 16 + mask] = all.Count;
                TerrainLod.Build(n, level, level == levels - 1 ? 0 : mask, all);
                counts[level * 16 + mask] = all.Count - offsets[level * 16 + mask];
            }
        return new TerrainIndexTable(n, [.. all], offsets, counts);
    }

    /// <summary>The first index and index count of (<paramref name="level"/>, <paramref name="mask"/>).</summary>
    public (int Offset, int Count) Range(int level, int mask) => (_offsets[level * 16 + mask], _counts[level * 16 + mask]);
}

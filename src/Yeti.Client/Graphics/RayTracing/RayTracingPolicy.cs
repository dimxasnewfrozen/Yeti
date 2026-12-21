using System.Runtime.InteropServices;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// The ray-tracing scene's decisions (M23b B1), pure so the tests drive them by hand: how many queued bottom levels build
/// this frame, and whether the top level is kept, refitted or rebuilt.
/// </summary>
internal static class RayTracingPolicy
{
    /// <summary>
    /// How many of the queued bottom levels (their triangle counts in queue order, <paramref name="triangles"/>) build this
    /// frame within <paramref name="budget"/> triangles: the longest prefix that fits, and always at least the first (a mesh
    /// larger than the budget builds alone in its frame), so the queue always moves.
    /// </summary>
    public static int BuildBatch(ReadOnlySpan<int> triangles, long budget)
    {
        if (triangles.IsEmpty) return 0;
        long sum = triangles[0];
        var count = 1;
        while (count < triangles.Length && sum + triangles[count] <= budget) sum += triangles[count++];
        return count;
    }

    /// <summary>
    /// What happens to the top level this frame, from this frame's instances and last frame's
    /// (<paramref name="previous"/>, null when there is no top level yet): rebuilt when there was none, the instance count
    /// changed, the capacity grew (<paramref name="recreated"/>), an instance names another bottom level or changed its custom
    /// index, mask or flags, or after <paramref name="rebuildInterval"/> refits in a row
    /// (<paramref name="refitsSinceRebuild"/>); refitted when only transforms moved; kept when nothing changed.
    /// </summary>
    public static RayTracingTopLevelAction TopLevel(ReadOnlySpan<AccelerationStructureInstance> current, ReadOnlySpan<AccelerationStructureInstance> previous,
        bool hasTopLevel, bool recreated, int refitsSinceRebuild, int rebuildInterval)
    {
        if (!hasTopLevel || recreated || current.Length != previous.Length) return RayTracingTopLevelAction.Rebuilt;
        var moved = false;
        for (var i = 0; i < current.Length; i++)
        {
            ref readonly var a = ref current[i];
            ref readonly var b = ref previous[i];
            if (a.BottomLevelAddress != b.BottomLevelAddress || a.CustomIndexAndMask != b.CustomIndexAndMask || a.SbtOffsetAndFlags != b.SbtOffsetAndFlags)
                return RayTracingTopLevelAction.Rebuilt;
            moved |= a.Row0 != b.Row0 || a.Row1 != b.Row1 || a.Row2 != b.Row2;
        }
        if (!moved) return RayTracingTopLevelAction.Kept;
        return refitsSinceRebuild >= rebuildInterval ? RayTracingTopLevelAction.Rebuilt : RayTracingTopLevelAction.Refitted;
    }

    /// <summary>The top level's capacity for <paramref name="instances"/>: at least 64, half again what is needed, at most <paramref name="max"/>.</summary>
    public static int Capacity(int instances, int max) => Math.Min(max, Math.Max(64, instances + instances / 2));
}

/// <summary>Which rays see an instance: its top-level mask bits (B2's effects pick which kinds of surface they trace).</summary>
internal static class RayTracingMask
{
    /// <summary>Opaque surfaces.</summary>
    public const byte Opaque = 1 << 0;

    /// <summary>Alpha-tested (cutout) surfaces: hits are candidates (the instance is forced non-opaque).</summary>
    public const byte AlphaTested = 1 << 1;

    /// <summary>Blended (transparent) surfaces.</summary>
    public const byte Transparent = 1 << 2;

    /// <summary>Terrains.</summary>
    public const byte Terrain = 1 << 3;
}

/// <summary>
/// One instance's record (M23b B1), std430, 64 bytes, at the index a hit reports as its instance custom index in the
/// frame's record buffer (<see cref="RayTracingScene.Records"/>): where its geometry is (buffer device addresses of the
/// float3 positions, normals and texcoords, 0 where absent, and of the indices) and what its material is (the base colour's
/// combined heap slot, <c>yetiHeapCombined</c>, the tint, the alpha cutoff, and flags), so a pass that hits it can
/// interpolate attributes and shade.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct RayTracingRecord
{
    /// <summary>Bytes per record.</summary>
    public const int Size = 64;

    /// <summary>Flag bits of <see cref="Flags"/>: 16- or 32-bit indices (none: non-indexed).</summary>
    public const uint Indices16 = 1u << 0, Indices32 = 1u << 1;

    /// <summary>Flag bits: alpha-tested, two-sided, transparent.</summary>
    public const uint AlphaTested = 1u << 2, TwoSided = 1u << 3, Transparent = 1u << 4;

    /// <summary>The float3 position stream's address (12-byte stride).</summary>
    public ulong Positions;

    /// <summary>The float3 normal stream's address, or 0.</summary>
    public ulong Normals;

    /// <summary>The float2 texcoord stream's address, or 0.</summary>
    public ulong Texcoords;

    /// <summary>The index buffer's address (at the first index), or 0.</summary>
    public ulong Indices;

    /// <summary>The flags (<see cref="Indices16"/> and the rest).</summary>
    public uint Flags;

    /// <summary>The base colour texture's combined heap slot (0: white).</summary>
    public uint BaseColorTexture;

    /// <summary>The base colour tint, RGBA8 (R in the low byte).</summary>
    public uint BaseColor;

    /// <summary>The alpha cutoff (0: none).</summary>
    public float AlphaCutoff;

    /// <summary>The vertex count (bounds for attribute fetches).</summary>
    public uint VertexCount;

    /// <summary>The render queue kind the instance came from (debugging).</summary>
    public uint Kind;

    /// <summary>Padding to 64 bytes.</summary>
    public uint Reserved0, Reserved1;
}

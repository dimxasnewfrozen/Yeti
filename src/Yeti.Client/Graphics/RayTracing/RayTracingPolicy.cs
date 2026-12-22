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
    /// (<paramref name="refitsSinceRebuild"/>); refitted when only transforms moved, or when a bottom level an instance
    /// references was refitted this frame (<paramref name="bottomLevelsRefitted"/>: a dynamic mesh, whose new bounds the top
    /// level must take, as Vulkan and DXR require); kept when nothing changed.
    /// </summary>
    public static RayTracingTopLevelAction TopLevel(ReadOnlySpan<AccelerationStructureInstance> current, ReadOnlySpan<AccelerationStructureInstance> previous,
        bool hasTopLevel, bool recreated, int refitsSinceRebuild, int rebuildInterval, bool bottomLevelsRefitted = false)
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
        if (!moved && !bottomLevelsRefitted) return RayTracingTopLevelAction.Kept;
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

    /// <summary>
    /// M23b B2: the instance's renderer casts shadows (<c>CastShadows</c>): shadow rays see only these, so a lantern's glass
    /// or a firefly's glow doesn't shadow its own light.
    /// </summary>
    public const byte CastsShadows = 1 << 4;

    /// <summary>What shadow rays trace: shadow casters, opaque or alpha-tested (transparent surfaces don't cast).</summary>
    public const byte ShadowRays = CastsShadows;

    /// <summary>What occlusion and reflection rays trace: every opaque, alpha-tested and terrain surface.</summary>
    public const byte SurfaceRays = Opaque | AlphaTested | Terrain;
}

/// <summary>
/// Whether each ray-traced effect runs this frame (M23b B2), pure so the tests drive it: the scene's mode, the effect's
/// mode, the quality tier's cap and whether the device can trace. An effect that is wanted where it can't run falls back
/// quietly, with one log line.
/// </summary>
internal static class RayTracedEffectPolicy
{
    /// <summary>
    /// Whether an effect runs: the scene is on (<paramref name="scene"/>), the effect is <see cref="RayTracedEffectMode.On"/>,
    /// or <see cref="RayTracedEffectMode.Auto"/> with <paramref name="tierAllows"/>, and the device can trace
    /// (<paramref name="supported"/>). Wanted but unsupported: logs <paramref name="fallback"/> once through
    /// <paramref name="warning"/> (<paramref name="warned"/> remembers it) and returns false.
    /// </summary>
    public static bool Decide(bool scene, RayTracedEffectMode mode, bool tierAllows, bool supported, ref bool warned, Action<string>? warning, string fallback)
    {
        var wanted = scene && mode switch
        {
            RayTracedEffectMode.On => true,
            RayTracedEffectMode.Auto => tierAllows,
            _ => false,
        };
        if (!wanted) return false;
        if (supported) return true;
        if (!warned)
        {
            warned = true;
            warning?.Invoke(fallback);
        }
        return false;
    }

    /// <summary>Whether an effect at <paramref name="resolution"/> traces at full resolution (<see cref="RayTracingResolution.Auto"/>: the tier's <paramref name="tierFull"/>).</summary>
    public static bool FullResolution(RayTracingResolution resolution, bool tierFull) => resolution switch
    {
        RayTracingResolution.Full => true,
        RayTracingResolution.Half => false,
        _ => tierFull,
    };

    /// <summary>
    /// The history weight of a temporal accumulation that has averaged <paramref name="frames"/> frames so far, capped at
    /// <paramref name="maxFrames"/>: the running mean's 1 - 1/n, so the first frame keeps nothing and the history settles
    /// into an exponential average of about <paramref name="maxFrames"/> frames.
    /// </summary>
    public static float HistoryWeight(float frames, int maxFrames)
    {
        var n = Math.Min(Math.Max(frames, 0f) + 1f, Math.Max(1, maxFrames));
        return 1f - 1f / n;
    }

    /// <summary>
    /// Whether a camera's ray-traced history starts again this frame: none yet, its size changed, a cut (further than
    /// <paramref name="cutDistance"/> or turned more than <paramref name="cutAngle"/> degrees; 10 m and 45 degrees when
    /// those aren't positive), or a reset asked for (<see cref="MotionVectors.ResetHistory"/>).
    /// </summary>
    public static bool ResetHistory(bool hasHistory, bool resized, bool resetAsked, System.Numerics.Vector3 lastPosition, System.Numerics.Vector3 lastForward,
        System.Numerics.Vector3 position, System.Numerics.Vector3 forward, float cutDistance, float cutAngle) =>
        !hasHistory || resized || resetAsked
        || TemporalMath.IsCut(lastPosition, lastForward, position, forward, cutDistance > 0f ? cutDistance : 10f, cutAngle > 0f ? cutAngle : 45f);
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

    /// <summary>The emitted colour (linear) as half floats (M23b B3b): red and green, then blue in the low half.</summary>
    public uint Emission0, Emission1;
}

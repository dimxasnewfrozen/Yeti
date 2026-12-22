using System.Numerics;
using System.Runtime.InteropServices;

namespace Yeti.Backend;

/// <summary>
/// An acceleration structure (M23b B1, D-077; docs/design/native-vulkan.md D4, New operations): a bottom level over a
/// mesh's triangles or a top level over instances of bottom levels, which ray queries trace. Default = none. Made by
/// <see cref="IGpuDevice2.CreateAccelerationStructure"/>, built by <see cref="ICommandEncoder.BuildBottomLevel"/> and
/// <see cref="ICommandEncoder.BuildTopLevel"/>, destroyed by <see cref="IGpuDevice2.Destroy(GpuAccelerationStructure)"/>
/// (deferred until the GPU is done with it, as every resource).
/// </summary>
/// <param name="Value">The device's packed slot index and generation (<see cref="GpuHandle"/>).</param>
internal readonly record struct GpuAccelerationStructure(uint Value)
{
    /// <summary>Whether this is a handle at all.</summary>
    public bool IsNull => Value == 0;
}

/// <summary>Which level an acceleration structure is.</summary>
internal enum AccelerationStructureLevel : byte
{
    /// <summary>Triangles in object space (one mesh): a BLAS.</summary>
    Bottom,

    /// <summary>Instances of bottom levels, each with a transform, a mask and a custom index: a TLAS.</summary>
    Top,
}

/// <summary>How an acceleration structure is built.</summary>
[Flags]
internal enum AccelerationStructureFlags
{
    /// <summary>Built for fast tracing, never updated or compacted.</summary>
    None = 0,

    /// <summary>
    /// It can be updated (refitted) in place with <c>update: true</c>: same topology, moved vertices (a skinned or deformed
    /// mesh) or moved instances. Updates are cheaper than builds but trace slower as the shape drifts from the last build.
    /// </summary>
    AllowUpdate = 1 << 0,

    /// <summary>
    /// The build reports its compacted size, and <see cref="IGpuDevice2.TryCompact"/> can copy it into a smaller structure
    /// once the frame that built it has finished (typically half the size).
    /// </summary>
    AllowCompaction = 1 << 1,

    /// <summary>Built fast rather than for fast tracing (structures rebuilt every frame).</summary>
    PreferFastBuild = 1 << 2,
}

/// <summary>How the triangles of one geometry behave to rays.</summary>
[Flags]
internal enum GeometryFlags : byte
{
    /// <summary>
    /// Alpha-tested (or otherwise not opaque): ray queries see the hits as candidates to confirm (an any-hit decision,
    /// such as an alpha test against the material's texture).
    /// </summary>
    None = 0,

    /// <summary>Opaque: a hit is a hit (the fast path).</summary>
    Opaque = 1 << 0,

    /// <summary>Each candidate hit is reported once (for any-hit logic that counts).</summary>
    NoDuplicateAnyHit = 1 << 1,
}

/// <summary>
/// One geometry of a bottom level: triangles with float3 positions, indexed (16- or 32-bit) or not. The buffers must stay
/// alive while the structure is built or updated (a mesh's own streams).
/// </summary>
/// <param name="Positions">The position stream (float3 at offset 0 of each vertex).</param>
/// <param name="VertexStride">Bytes between vertices (12 for a packed float3 stream).</param>
/// <param name="VertexCount">Vertices in the stream.</param>
/// <param name="Indices">The index buffer, or a default slice for non-indexed triangles (three vertices each).</param>
/// <param name="IndexFormat">The index type.</param>
/// <param name="TriangleCount">Triangles.</param>
/// <param name="Flags">Opaque or alpha-tested.</param>
internal readonly record struct AccelerationStructureGeometry(BufferSlice Positions, int VertexStride, int VertexCount, BufferSlice Indices,
    IndexFormat IndexFormat, int TriangleCount, GeometryFlags Flags = GeometryFlags.Opaque)
{
    /// <summary>Whether the triangles are indexed.</summary>
    public bool Indexed => !Indices.Buffer.IsNull;
}

/// <summary>What <see cref="IGpuDevice2.CreateAccelerationStructure"/> makes.</summary>
/// <param name="Level">Bottom (geometry) or top (instances).</param>
/// <param name="Geometries">A bottom level's geometries (at least one); null for a top level.</param>
/// <param name="MaxInstances">A top level's capacity (builds take up to this many instances); 0 for a bottom level.</param>
/// <param name="Flags">Updates, compaction, build speed.</param>
/// <param name="Name">A debug name.</param>
internal readonly record struct AccelerationStructureDesc(AccelerationStructureLevel Level, AccelerationStructureGeometry[]? Geometries, int MaxInstances,
    AccelerationStructureFlags Flags = AccelerationStructureFlags.None, string? Name = null)
{
    /// <summary>A bottom level over <paramref name="geometries"/>.</summary>
    public static AccelerationStructureDesc Bottom(AccelerationStructureFlags flags, string? name, params AccelerationStructureGeometry[] geometries) =>
        new(AccelerationStructureLevel.Bottom, geometries, 0, flags, name);

    /// <summary>A top level of up to <paramref name="maxInstances"/> instances.</summary>
    public static AccelerationStructureDesc Top(int maxInstances, AccelerationStructureFlags flags = AccelerationStructureFlags.AllowUpdate, string? name = null) =>
        new(AccelerationStructureLevel.Top, null, maxInstances, flags, name);

    /// <summary>
    /// What's wrong with the description (null when it is valid): a bottom level needs geometries with positions, a
    /// positive stride, vertices and triangles, and indices within bounds of their slice; a top level a positive capacity.
    /// Every device checks this; the recording device and tests too.
    /// </summary>
    public string? Error()
    {
        if (Level == AccelerationStructureLevel.Top)
            return MaxInstances <= 0 ? $"a top level of {MaxInstances} instances" : Geometries is { Length: > 0 } ? "a top level with geometries" : null;
        if (Geometries is not { Length: > 0 }) return "a bottom level without geometries";
        if (MaxInstances != 0) return "a bottom level with an instance capacity";
        for (var i = 0; i < Geometries.Length; i++)
        {
            var g = Geometries[i];
            if (g.Positions.Buffer.IsNull) return $"geometry {i} has no position buffer";
            if (g.VertexStride < 12 || g.VertexStride % 4 != 0) return $"geometry {i}: a vertex stride of {g.VertexStride} (float3 positions need at least 12, a multiple of 4)";
            if (g.VertexCount <= 0 || g.TriangleCount <= 0) return $"geometry {i}: {g.VertexCount} vertices, {g.TriangleCount} triangles";
            if ((long)(g.VertexCount - 1) * g.VertexStride + 12 > g.Positions.Size) return $"geometry {i}: {g.VertexCount} vertices overrun the {g.Positions.Size}-byte position slice";
            if (g.Indexed)
            {
                var size = g.IndexFormat == IndexFormat.UInt32 ? 4 : 2;
                if ((long)g.TriangleCount * 3 * size > g.Indices.Size) return $"geometry {i}: {g.TriangleCount} triangles overrun the {g.Indices.Size}-byte index slice";
                if (g.Indices.Offset % size != 0) return $"geometry {i}: an index offset of {g.Indices.Offset} isn't aligned to its {size}-byte indices";
            }
            else if (g.TriangleCount * 3L > g.VertexCount) return $"geometry {i}: {g.TriangleCount} non-indexed triangles need {g.TriangleCount * 3} vertices";
        }
        return null;
    }
}

/// <summary>What a device made for an acceleration structure (<see cref="IGpuDevice2.Describe(GpuAccelerationStructure)"/>).</summary>
/// <param name="Level">Its level.</param>
/// <param name="Bytes">Its storage now (after compaction, the compacted size).</param>
/// <param name="BuildScratchBytes">The scratch memory a build takes.</param>
/// <param name="UpdateScratchBytes">The scratch memory an update takes (0 without <see cref="AccelerationStructureFlags.AllowUpdate"/>).</param>
/// <param name="Primitives">Triangles (bottom) or the instance capacity (top).</param>
/// <param name="Compacted">Whether it was compacted.</param>
/// <param name="Built">Whether a build has been recorded.</param>
internal readonly record struct AccelerationStructureInfo(AccelerationStructureLevel Level, ulong Bytes, ulong BuildScratchBytes, ulong UpdateScratchBytes,
    int Primitives, bool Compacted, bool Built);

/// <summary>How an instance's triangles face rays (<c>VkGeometryInstanceFlagBitsKHR</c>).</summary>
[Flags]
internal enum InstanceFlags : byte
{
    /// <summary>Back faces cull where a ray query asks for it.</summary>
    None = 0,

    /// <summary>Both faces hit, whatever the ray asks (two-sided materials).</summary>
    TriangleCullDisable = 1 << 0,

    /// <summary>The front face is clockwise (a mirroring transform).</summary>
    TriangleFlipFacing = 1 << 1,

    /// <summary>Treat every geometry as opaque.</summary>
    ForceOpaque = 1 << 2,

    /// <summary>Treat every geometry as not opaque (candidates to confirm).</summary>
    ForceNoOpaque = 1 << 3,
}

/// <summary>
/// One instance of a top level as the GPU reads it: exactly <c>VkAccelerationStructureInstanceKHR</c> (64 bytes): a 3×4
/// row-major object-to-world matrix, a 24-bit custom index (what a hit reports as <c>InstanceCustomIndex</c>: the renderer
/// puts the index of the instance's record there, so later passes find the mesh and material through the heap) with an
/// 8-bit mask (which rays see it), a 24-bit shader-binding-table offset with 8 bits of <see cref="InstanceFlags"/>, and the
/// bottom level's device address (<see cref="IGpuDevice2.DeviceAddressOf(GpuAccelerationStructure)"/>).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct AccelerationStructureInstance
{
    /// <summary>The size of one instance.</summary>
    public const int Size = 64;

    /// <summary>The largest custom index (24 bits).</summary>
    public const uint MaxCustomIndex = (1u << 24) - 1;

    /// <summary>Row 0 of the object-to-world transform (x' = dot(row0, (x, y, z, 1))).</summary>
    public Vector4 Row0;

    /// <summary>Row 1.</summary>
    public Vector4 Row1;

    /// <summary>Row 2.</summary>
    public Vector4 Row2;

    /// <summary>The custom index (low 24 bits) and the mask (high 8 bits).</summary>
    public uint CustomIndexAndMask;

    /// <summary>The shader-binding-table record offset (low 24 bits) and the <see cref="InstanceFlags"/> (high 8 bits).</summary>
    public uint SbtOffsetAndFlags;

    /// <summary>The bottom level's device address.</summary>
    public ulong BottomLevelAddress;

    /// <summary>The custom index.</summary>
    public readonly uint CustomIndex => CustomIndexAndMask & MaxCustomIndex;

    /// <summary>The visibility mask.</summary>
    public readonly byte Mask => (byte)(CustomIndexAndMask >> 24);

    /// <summary>The flags.</summary>
    public readonly InstanceFlags Flags => (InstanceFlags)(SbtOffsetAndFlags >> 24);

    /// <summary>
    /// An instance of the bottom level at <paramref name="address"/> placed by <paramref name="world"/> (System.Numerics
    /// order: row vectors, translation in the fourth row).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The custom index or the SBT offset needs more than 24 bits.</exception>
    public static AccelerationStructureInstance Create(in Matrix4x4 world, ulong address, uint customIndex, byte mask = 0xFF,
        InstanceFlags flags = InstanceFlags.None, uint sbtOffset = 0)
    {
        if (customIndex > MaxCustomIndex) throw new ArgumentOutOfRangeException(nameof(customIndex), $"A custom index of {customIndex} needs more than 24 bits.");
        if (sbtOffset > MaxCustomIndex) throw new ArgumentOutOfRangeException(nameof(sbtOffset), $"An SBT offset of {sbtOffset} needs more than 24 bits.");
        return new AccelerationStructureInstance
        {
            Row0 = new Vector4(world.M11, world.M21, world.M31, world.M41),
            Row1 = new Vector4(world.M12, world.M22, world.M32, world.M42),
            Row2 = new Vector4(world.M13, world.M23, world.M33, world.M43),
            CustomIndexAndMask = customIndex | ((uint)mask << 24),
            SbtOffsetAndFlags = sbtOffset | ((uint)flags << 24),
            BottomLevelAddress = address,
        };
    }

    /// <summary>The transform as a System.Numerics matrix (row vectors).</summary>
    public readonly Matrix4x4 World => new(Row0.X, Row1.X, Row2.X, 0, Row0.Y, Row1.Y, Row2.Y, 0, Row0.Z, Row1.Z, Row2.Z, 0, Row0.W, Row1.W, Row2.W, 1);
}

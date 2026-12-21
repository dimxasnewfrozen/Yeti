namespace Yeti.Backend;

/// <summary>Where a geometry's bottom level stands in the ray-tracing scene (M23b B1).</summary>
internal enum RayTracingGeometryState : byte
{
    /// <summary>Seen, not queued yet.</summary>
    New,

    /// <summary>Waiting in the build queue (the per-frame budget).</summary>
    Queued,

    /// <summary>Built: its instances are in the scene.</summary>
    Built,

    /// <summary>It couldn't be made (an invalid geometry); never retried.</summary>
    Failed,

    /// <summary>Its mesh was destroyed: its bottom level is freed and it stays out of the scene.</summary>
    Released,
}

/// <summary>
/// One geometry of the ray-tracing scene (M23b B1, D-077): a mesh's (<see cref="MeshGpu.RayTracing"/>) or a terrain's
/// triangles, the buffers ray-traced passes read its attributes from, and its bottom-level acceleration structure once
/// built. Made and kept by the client's ray-tracing scene; main thread only.
/// </summary>
internal sealed class RayTracingGeometry
{
    /// <summary>The triangles the bottom level is built from (positions and indices).</summary>
    public AccelerationStructureGeometry Geometry;

    /// <summary>The float3 normal stream, or none (records give its address).</summary>
    public GpuBuffer Normals;

    /// <summary>The float2 texcoord stream, or none.</summary>
    public GpuBuffer Texcoords;

    /// <summary>Whether the positions are rewritten at run time (CPU skinning): the bottom level allows updates and is refitted every frame.</summary>
    public bool Dynamic;

    /// <summary>The bottom level, once queued for its build.</summary>
    public GpuAccelerationStructure BottomLevel;

    /// <summary>Where it stands.</summary>
    public RayTracingGeometryState State;

    /// <summary>Its compaction is still to come (built with compaction, not compacted yet).</summary>
    public bool AwaitingCompaction;

    /// <summary>The bottom level's device address (refreshed after compaction).</summary>
    public ulong Address;

    /// <summary>The bottom level's size in bytes.</summary>
    public ulong Bytes;

    /// <summary>The geometry's triangles.</summary>
    public int Triangles => Geometry.TriangleCount;
}

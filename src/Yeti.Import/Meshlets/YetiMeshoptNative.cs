using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Yeti.Import.Meshlets;

/// <summary>
/// The P/Invoke surface of <c>yeti_meshopt</c> (native/meshoptimizer/yeti_meshopt.h): meshoptimizer v1.3 behind Yeti's
/// flat C wrapper. Every struct mirrors the C header field for field; all fields are 4-byte scalars, so the
/// layout is the same everywhere. Import time only: the library ships in the Yeti.Import package and its tool, never in a
/// game.
/// </summary>
internal static unsafe partial class YetiMeshoptNative
{
    public const string Library = "yeti_meshopt";

    /// <summary>The wrapper ABI this assembly was written against (YETI_MESHOPT_ABI).</summary>
    public const int Abi = 1;

    /// <summary>meshoptimizer's version the binding expects (MESHOPTIMIZER_VERSION of v1.3).</summary>
    public const int ExpectedVersion = 1030;

    /// <summary>A null pointer, a negative count, or a count that isn't a multiple of 3.</summary>
    public const long ErrorArgument = -1;

    /// <summary>max_vertices or max_triangles outside meshoptimizer's limits.</summary>
    public const long ErrorLimit = -2;

    /// <summary>An index at or past the vertex count.</summary>
    public const long ErrorIndex = -3;

    /// <summary>An output array smaller than the bound.</summary>
    public const long ErrorCapacity = -4;

    /// <summary>A meshlet's ranges in the shared vertex and triangle lists.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Meshlet
    {
        public uint VertexOffset, TriangleOffset, VertexCount, TriangleCount;
    }

    /// <summary>A meshlet's bounding sphere and normal cone.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Bounds
    {
        public float CenterX, CenterY, CenterZ, Radius;
        public float ApexX, ApexY, ApexZ;
        public float AxisX, AxisY, AxisZ, Cutoff, Reserved;
    }

    [LibraryImport(Library, EntryPoint = "yeti_meshopt_abi")]
    public static partial int AbiVersion();

    [LibraryImport(Library, EntryPoint = "yeti_meshopt_version")]
    public static partial int Version();

    [LibraryImport(Library, EntryPoint = "yeti_meshopt_optimize_vertex_cache")]
    public static partial int OptimizeVertexCache(uint* destination, uint* indices, long indexCount, long vertexCount);

    [LibraryImport(Library, EntryPoint = "yeti_meshopt_build_meshlets_bound")]
    public static partial long BuildMeshletsBound(long indexCount, int maxVertices, int maxTriangles);

    [LibraryImport(Library, EntryPoint = "yeti_meshopt_build_meshlets")]
    public static partial long BuildMeshlets(Meshlet* meshlets, long meshletCapacity, uint* meshletVertices, byte* meshletTriangles,
        uint* indices, long indexCount, float* positions, long vertexCount, long strideBytes, int maxVertices, int maxTriangles, float coneWeight);

    [LibraryImport(Library, EntryPoint = "yeti_meshopt_meshlet_bounds")]
    public static partial int MeshletBounds(Bounds* bounds, uint* meshletVertices, int meshletVertexCount, byte* meshletTriangles,
        int triangleCount, float* positions, long vertexCount, long strideBytes);

    /// <summary>Makes the P/Invokes above look next to this assembly first (<see cref="NativeLibraries.Load"/>).</summary>
    [ModuleInitializer]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "Registers the resolver before any P/Invoke in this assembly; it has no other effect.")]
    internal static void RegisterResolver() =>
        NativeLibrary.SetDllImportResolver(typeof(YetiMeshoptNative).Assembly, static (name, assembly, _) => name == Library ? NativeLibraries.Load(Library, assembly) : 0);
}

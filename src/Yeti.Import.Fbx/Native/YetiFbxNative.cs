using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Yeti.Import.Fbx;

/// <summary>
/// The P/Invoke surface of <c>yeti_fbx</c> (native/ufbx/yeti_fbx.h): ufbx behind Yeti's flat C wrapper. Every struct
/// mirrors the C header field for field; all fields are 4-byte scalars, so the layout is the same everywhere.
/// </summary>
internal static unsafe partial class YetiFbxNative
{
    public const string Library = "yeti_fbx";

    /// <summary>The wrapper ABI this assembly was written against (YETI_FBX_ABI).</summary>
    public const int Abi = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct Limits
    {
        public int MaxMemoryMb, MaxAllocations, NodeDepthLimit, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SceneInfo
    {
        public int NodeCount, MeshCount, MaterialCount, TextureCount, AnimCount, BlendShapeCount, WarningCount;
        public float FramesPerSecond;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Node
    {
        public int Parent, Mesh, IsBone, Reserved;
        public float Tx, Ty, Tz;
        public float Rx, Ry, Rz, Rw;
        public float Sx, Sy, Sz;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Mesh
    {
        public int PartCount, HasNormals, HasUv0, HasUv1, HasColors, HasTangents, JointCount, MaxFaceTriangles;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Part
    {
        public int TriangleCount, Material;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Vertex
    {
        public float Px, Py, Pz;
        public float Nx, Ny, Nz;
        public float U0, V0;
        public float U1, V1;
        public float R, G, B, A;
        public float Tx, Ty, Tz, Tw;
        public float W0, W1, W2, W3;
        public ushort J0, J1, J2, J3;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Material
    {
        public float BaseR, BaseG, BaseB, BaseA;
        public float EmissiveR, EmissiveG, EmissiveB;
        public float Metallic, Roughness, Opacity;
        public int BaseTexture, NormalTexture, EmissiveTexture, HasPbr;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BakedNode
    {
        public int Node, TranslationKeys, RotationKeys, ScaleKeys, ConstantTranslation, ConstantRotation, ConstantScale, Reserved;
    }

    [LibraryImport(Library, EntryPoint = "yeti_fbx_abi")]
    public static partial int AbiVersion();

    [LibraryImport(Library, EntryPoint = "yeti_fbx_ufbx_version")]
    public static partial uint UfbxVersion();

    [LibraryImport(Library, EntryPoint = "yeti_fbx_open")]
    public static partial nint Open(byte* data, nuint size, Limits* limits, byte* error, int errorCapacity);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_close")]
    public static partial void Close(nint fbx);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_last_error")]
    public static partial int LastError(nint fbx, byte* buffer, int capacity);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_scene")]
    public static partial int Scene(nint fbx, SceneInfo* info);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_warning")]
    public static partial int Warning(nint fbx, int index, byte* buffer, int capacity);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_node_info")]
    public static partial int NodeInfo(nint fbx, int node, Node* info);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_node_name")]
    public static partial int NodeName(nint fbx, int node, byte* buffer, int capacity);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_mesh_info")]
    public static partial int MeshInfo(nint fbx, int mesh, Mesh* info);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_mesh_name")]
    public static partial int MeshName(nint fbx, int mesh, byte* buffer, int capacity);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_part_info")]
    public static partial int PartInfo(nint fbx, int mesh, int part, Part* info);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_part_vertices")]
    public static partial int PartVertices(nint fbx, int mesh, int part, Vertex* vertices, int capacity);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_skin_joints")]
    public static partial int SkinJoints(nint fbx, int mesh, int* nodes, float* inverseBind, int capacity);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_material_info")]
    public static partial int MaterialInfo(nint fbx, int material, Material* info);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_material_name")]
    public static partial int MaterialName(nint fbx, int material, byte* buffer, int capacity);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_texture_path")]
    public static partial int TexturePath(nint fbx, int texture, byte* buffer, int capacity);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_texture_content")]
    public static partial long TextureContent(nint fbx, int texture, byte* buffer, long capacity);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_anim_name")]
    public static partial int AnimName(nint fbx, int anim, byte* buffer, int capacity);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_anim_bake")]
    public static partial int AnimBake(nint fbx, int anim, double sampleRate, int maxKeys);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_baked_duration")]
    public static partial float BakedDuration(nint fbx);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_baked_node_info")]
    public static partial int BakedNodeInfo(nint fbx, int index, BakedNode* info);

    [LibraryImport(Library, EntryPoint = "yeti_fbx_baked_keys")]
    public static partial int BakedKeys(nint fbx, int index, int channel, float* times, float* values, int capacity);

    /// <summary>
    /// Finds the native library in <c>runtimes/&lt;rid&gt;/native/</c> next to this assembly (a project reference or a
    /// RID-less build copies it there) before the default probing (the app folder, a published game's deps.json).
    /// </summary>
    [ModuleInitializer]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "Registers the resolver before any P/Invoke in this assembly; it has no other effect.")]
    internal static void RegisterResolver() =>
        NativeLibrary.SetDllImportResolver(typeof(YetiFbxNative).Assembly, Resolve);

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != Library) return 0;
        var file = OperatingSystem.IsWindows() ? "yeti_fbx.dll" : OperatingSystem.IsMacOS() ? "libyeti_fbx.dylib" : "libyeti_fbx.so";
        var rid = RuntimeRid();
        foreach (var dir in new[] { Path.GetDirectoryName(assembly.Location), AppContext.BaseDirectory })
        {
            if (string.IsNullOrEmpty(dir)) continue;
            foreach (var candidate in new[] { Path.Combine(dir, "runtimes", rid, "native", file), Path.Combine(dir, file) })
                if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle)) return handle;
        }
        return 0;
    }

    private static string RuntimeRid()
    {
        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            _ => "x64",
        };
        var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        return os + "-" + arch;
    }
}

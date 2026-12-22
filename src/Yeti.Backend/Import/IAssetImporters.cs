using Yeti.Assets;

namespace Yeti.Backend;

/// <summary>
/// A backend's CPU asset importers (docs/design/backend-abstraction.md 2.8, D-073): image decoding, font rasterizing,
/// model and animation import, and primitive mesh generation. The client asks for them through the backend
/// (<see cref="ClientBackend.CreateImporters"/>) and uploads the results to the GPU device itself.
/// </summary>
/// <remarks>
/// <see cref="TryDecodeImage"/> and <see cref="RasterizeFont"/> are CPU only and may run on asset workers. The rest run on
/// the main thread with the window open: on the raylib backend, model import goes through raylib's loader, which needs its
/// GL context. Mesh generation and the default font are C# ports shared by every backend (<see cref="MeshGen"/>,
/// <see cref="Backend.DefaultFont"/>).
/// </remarks>
internal interface IAssetImporters
{
    /// <summary>
    /// Decodes an image file's bytes (<paramref name="extension"/> with its dot, lower case) into rows top-down: RGBA8 for
    /// 8-bit images of any layout, R32F, RGBA16F or RGBA32F for float images. False with a reason when it can't.
    /// </summary>
    bool TryDecodeImage(ReadOnlySpan<byte> data, string extension, out ImageData? image, out string? error);

    /// <summary>
    /// Rasterizes a TTF/OTF font at <paramref name="size"/> pixels for <paramref name="codepoints"/>, packing the glyphs
    /// into an atlas with <paramref name="padding"/> pixels around each; null when the file isn't a font.
    /// </summary>
    FontData? RasterizeFont(ReadOnlySpan<byte> data, int size, ReadOnlySpan<int> codepoints, int padding);

    /// <summary>The built-in default font, once the window is open (null before, or on a backend without one).</summary>
    DefaultFontData? DefaultFont { get; }

    /// <summary>
    /// Imports a model file (glTF/GLB, OBJ, IQM, VOX, M3D) with its side files read through <paramref name="context"/>
    /// (or from <paramref name="stagedPath"/> on disk when given). Material textures are created on
    /// <paramref name="device"/> and owned by the result. Main thread, window open. With <paramref name="startBytes"/> above
    /// 0 (M24 A7, texture streaming), an importer that lists the maps it can read again (<see cref="ModelData.Streamed"/>)
    /// creates them with only their smallest mips that fit it.
    /// </summary>
    /// <exception cref="InvalidDataException">The file couldn't be loaded (missing side files are named).</exception>
    ModelData ImportModel(AssetLoadContext context, string? stagedPath, IGpuDevice device, int startBytes = 0);

    /// <summary>Imports the skeletal animation clips of a glTF/GLB file (side files through <paramref name="context"/>).</summary>
    /// <exception cref="InvalidDataException">The file has no animations or couldn't be read.</exception>
    AnimationData[] ImportAnimations(AssetLoadContext context);

    /// <summary>
    /// Builds a primitive mesh's CPU data (raylib's <c>GenMesh*</c> layout and tessellation): <paramref name="a"/>,
    /// <paramref name="b"/>, <paramref name="c"/>, <paramref name="i"/> and <paramref name="j"/> as <see cref="MeshPrimitive"/>
    /// documents. Main thread, window open.
    /// </summary>
    MeshData GenerateMesh(MeshPrimitive shape, float a, float b, float c, int i, int j);
}

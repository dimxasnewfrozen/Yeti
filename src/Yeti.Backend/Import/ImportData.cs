using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Yeti.Backend;

/// <summary>
/// A mesh's CPU data (docs/design/backend-abstraction.md 2.8): raylib's <c>Mesh</c> layout in managed arrays, so the
/// importers of every backend hand the renderers the same streams. Positions, normals and texture coordinates are
/// non-interleaved floats; colours are RGBA8; indices are 16-bit triangles. Picking, bounds and CPU skinning read it.
/// </summary>
/// <remarks>
/// <see cref="Gpu"/> is the device side once a client uploaded it. A CPU-skinned copy shares the static arrays with its
/// source and owns <see cref="AnimVertices"/>, <see cref="AnimNormals"/> and its own <see cref="Gpu"/>.
/// </remarks>
internal sealed class MeshData
{
    /// <summary>Vertices.</summary>
    public int VertexCount;

    /// <summary>Triangles (index count / 3, or vertex count / 3 without indices).</summary>
    public int TriangleCount;

    /// <summary>Positions (xyz per vertex); never null for a real mesh.</summary>
    public float[]? Vertices;

    /// <summary>Texture coordinates (uv per vertex), or null.</summary>
    public float[]? TexCoords;

    /// <summary>Second texture coordinates (uv per vertex), or null.</summary>
    public float[]? TexCoords2;

    /// <summary>Normals (xyz per vertex), or null.</summary>
    public float[]? Normals;

    /// <summary>Tangents (xyzw per vertex), or null.</summary>
    public float[]? Tangents;

    /// <summary>Colours (RGBA8 per vertex), or null.</summary>
    public byte[]? Colors;

    /// <summary>Triangle indices, or null for an unindexed mesh.</summary>
    public ushort[]? Indices;

    /// <summary>Skinned positions (CPU skinning writes them; the device draws them instead of <see cref="Vertices"/> when set).</summary>
    public float[]? AnimVertices;

    /// <summary>Skinned normals (with <see cref="AnimVertices"/>).</summary>
    public float[]? AnimNormals;

    /// <summary>Up to four bone indices per vertex, or null.</summary>
    public byte[]? BoneIndices;

    /// <summary>Up to four bone weights per vertex, or null.</summary>
    public float[]? BoneWeights;

    /// <summary>The bones the mesh's indices refer to (raylib's <c>boneCount</c>).</summary>
    public int BoneCount;

    /// <summary>The device side once uploaded (a client's <see cref="MeshGpu"/>), else null.</summary>
    public MeshGpu? Gpu;

    /// <summary>
    /// The mesh's meshlets (D-077 A7): from the model's <c>YETI_meshlets</c> stream, or built at load by the renderer
    /// on the native full tier; null for none (the classic path draws it). Shared with CPU-skinned copies.
    /// </summary>
    public MeshletData? Meshlets;

    /// <summary>A shallow copy: the same arrays, no device side.</summary>
    public MeshData Copy()
    {
        var copy = (MeshData)MemberwiseClone();
        copy.Gpu = null;
        return copy;
    }

    /// <summary>
    /// raylib's <c>GetMeshBoundingBox</c>: the minimum and maximum of the positions (zero for a mesh without them).
    /// </summary>
    public (Vector3 Min, Vector3 Max) Bounds()
    {
        var v = Vertices;
        if (v == null || VertexCount <= 0) return (Vector3.Zero, Vector3.Zero);
        var min = new Vector3(v[0], v[1], v[2]);
        var max = min;
        for (var i = 1; i < VertexCount; i++)
        {
            var p = new Vector3(v[i * 3], v[i * 3 + 1], v[i * 3 + 2]);
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        return (min, max);
    }
}

/// <summary>One material map: a texture (null: none), a colour and a value (raylib's <c>MaterialMap</c>).</summary>
internal struct MaterialMap
{
    /// <summary>The texture on the device, or null.</summary>
    public GpuTexture Texture;

    /// <summary>The map's colour (map 0: the albedo tint).</summary>
    public Color Color;

    /// <summary>The map's value.</summary>
    public float Value;
}

/// <summary>The twelve maps of a material (raylib's <c>MAX_MATERIAL_MAPS</c>): albedo, metalness, normal, roughness, ...</summary>
[InlineArray(Count)]
internal struct MaterialMaps
{
    /// <summary>How many maps a material has.</summary>
    public const int Count = 12;

    private MaterialMap _element;
}

/// <summary>A model's material: its maps (textures owned by the device, freed with the model).</summary>
internal struct MaterialData
{
    /// <summary>The maps.</summary>
    public MaterialMaps Maps;

    /// <summary>The PBR factors (M22 S2); <see cref="PbrFactors.FromFile"/> is false when the file had none.</summary>
    public PbrFactors Pbr;
}

/// <summary>A bone of a skeleton.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Parent">Its parent's index, or -1 for a root.</param>
internal readonly record struct BoneData(string Name, int Parent);

/// <summary>
/// One bone's pose: translation, rotation and scale, laid out like raylib's <c>Transform</c> (40 bytes). The client's
/// pose type has the same layout and reads these in place.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PoseData
{
    /// <summary>Translation.</summary>
    public Vector3 Translation;

    /// <summary>Rotation.</summary>
    public Quaternion Rotation;

    /// <summary>Scale.</summary>
    public Vector3 Scale;
}

/// <summary>
/// A model as an importer returns it: CPU meshes, materials with device textures, the skeleton and the root transform.
/// </summary>
internal sealed class ModelData
{
    /// <summary>The meshes.</summary>
    public MeshData[] Meshes = [];

    /// <summary>Problems the importer worked around (a meshlet stream it ignored); the client logs them. Null for none.</summary>
    public List<string>? Warnings;

    /// <summary>The materials (index 0 is the importer's default material).</summary>
    public MaterialData[] Materials = [];

    /// <summary>The material maps whose mips can stream (M24 A7): mipmapped, with an image that can be read again. Empty on importers that don't say.</summary>
    public List<StreamedMap> Streamed = [];

    /// <summary>Per mesh, its material's index.</summary>
    public int[] MeshMaterial = [];

    /// <summary>The skeleton's bones (empty for a static model).</summary>
    public BoneData[] Bones = [];

    /// <summary>The skeleton's bind pose, in model space (one per bone).</summary>
    public PoseData[] BindPose = [];

    /// <summary>The model's root transform, in raylib's (column-vector) order.</summary>
    public Matrix4x4 Transform = Matrix4x4.Identity;

    /// <summary>raylib's <c>GetModelBoundingBox</c>: the meshes' bounds, with <see cref="Transform"/> applied to the corners.</summary>
    public Vector3 BoundsMin, BoundsMax;

    /// <summary>The number of meshes.</summary>
    public int MeshCount => Meshes.Length;

    /// <summary>The number of materials.</summary>
    public int MaterialCount => Materials.Length;
}

/// <summary>One skeletal animation clip: keyframe poses sampled at the importer's rate (60 per second for glTF).</summary>
internal sealed class AnimationData
{
    /// <summary>The clip's name.</summary>
    public string Name = "";

    /// <summary>The bones each keyframe poses.</summary>
    public int BoneCount;

    /// <summary>The keyframes: [keyframe][bone], model space.</summary>
    public PoseData[][] Frames = [];
}

/// <summary>A glyph's metrics (raylib's <c>GlyphInfo</c> without its image).</summary>
/// <param name="Value">The codepoint.</param>
/// <param name="OffsetX">Horizontal offset of the glyph's box.</param>
/// <param name="OffsetY">Vertical offset of the glyph's box.</param>
/// <param name="AdvanceX">Horizontal advance (0: the box's width).</param>
internal readonly record struct GlyphData(int Value, int OffsetX, int OffsetY, int AdvanceX);

/// <summary>A rasterized font: glyph metrics, their rectangles in the atlas, the padding around them, and the atlas (RGBA8).</summary>
/// <param name="BaseSize">The pixel size it was rasterized at.</param>
/// <param name="Padding">The padding around each glyph in the atlas.</param>
/// <param name="Glyphs">The glyphs.</param>
/// <param name="Recs">Each glyph's rectangle in the atlas (index for index).</param>
/// <param name="Atlas">The atlas: RGBA8, white with the coverage in alpha (raylib's grey+alpha atlas, expanded).</param>
internal sealed record FontData(int BaseSize, int Padding, GlyphData[] Glyphs, Rect[] Recs, ImageData Atlas);

/// <summary>
/// The built-in default font (raylib's small pixel font) and the rectangle in its atlas that untextured 2D shapes sample
/// (raylib's shapes texture), so shapes and text batch together.
/// </summary>
/// <param name="Font">The font.</param>
/// <param name="ShapesRect">The white rectangle shapes sample, in atlas pixels.</param>
internal sealed record DefaultFontData(FontData Font, Rect ShapesRect);

/// <summary>A primitive mesh shape (<see cref="IAssetImporters.GenerateMesh"/>).</summary>
internal enum MeshPrimitive
{
    /// <summary>A box: <c>A</c>×<c>B</c>×<c>C</c> (width, height, length).</summary>
    Cube,

    /// <summary>A UV sphere: radius <c>A</c>, <c>I</c> rings, <c>J</c> slices.</summary>
    Sphere,

    /// <summary>A plane in XZ: <c>A</c>×<c>B</c> (width, length), <c>I</c>×<c>J</c> subdivisions.</summary>
    Plane,

    /// <summary>A capped cylinder from y = 0 to <c>B</c>: radius <c>A</c>, <c>I</c> slices.</summary>
    Cylinder,
}

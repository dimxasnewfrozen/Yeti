using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Yeti.Backend;

/// <summary>
/// M20 I1 (D-074): the text form of imported meshes, models and the default font that the raylib capture
/// (<c>Yeti.Backend.Raylib.Tests</c>, with a window) writes to <c>tests/Yeti.Backend.Sdl3.Tests/Snapshots/raylib-imports.txt</c>
/// and the SDL3 importer tests (no GPU) compare against. Streams are hashed byte for byte, floats are written as bits:
/// equal text means byte-identical data.
/// </summary>
internal static class ImportSnapshot
{
    /// <summary>The snapshot file, from the repository root.</summary>
    public static readonly string RelativePath = Path.Combine("tests", "Yeti.Backend.Sdl3.Tests", "Snapshots", "raylib-imports.txt");

    /// <summary>The primitive meshes the snapshot covers: (shape, a, b, c, i, j), as <c>IAssetImporters.GenerateMesh</c> takes them.</summary>
    public static readonly (MeshPrimitive Shape, float A, float B, float C, int I, int J)[] GeneratedMeshes =
    [
        (MeshPrimitive.Cube, 1, 1, 1, 0, 0),
        (MeshPrimitive.Cube, 2.5f, 0.75f, 3.1f, 0, 0),
        (MeshPrimitive.Plane, 2, 2, 0, 1, 1),
        (MeshPrimitive.Plane, 10, 5.5f, 0, 4, 3),
        (MeshPrimitive.Plane, 1, 1, 0, 0, 0),
        (MeshPrimitive.Sphere, 1, 0, 0, 16, 16),
        (MeshPrimitive.Sphere, 0.5f, 0, 0, 8, 12),
        (MeshPrimitive.Sphere, 2.25f, 0, 0, 32, 32),
        (MeshPrimitive.Sphere, 1, 0, 0, 3, 3),
        (MeshPrimitive.Sphere, 1, 0, 0, 2, 8),
        (MeshPrimitive.Cylinder, 0.5f, 2, 0, 16, 0),
        (MeshPrimitive.Cylinder, 1, 1, 0, 8, 0),
        (MeshPrimitive.Cylinder, 0.25f, 3.5f, 0, 24, 0),
        (MeshPrimitive.Cylinder, 1, 1, 0, 3, 0),
        (MeshPrimitive.Cylinder, 1, 1, 0, 2, 0),
    ];

    /// <summary>The models the snapshot covers, from the repository root.</summary>
    public static readonly string[] Models =
    [
        Path.Combine("samples", "Forest", "assets", "robot.glb"),
        Path.Combine("tests", "Yeti.Backend.Sdl3.Tests", "Fixtures", "fixture.gltf"),
        Path.Combine("tests", "Yeti.Backend.Sdl3.Tests", "Fixtures", "fixture.obj"),
    ];

    /// <summary>The header line of a generated mesh's section.</summary>
    public static string GeneratedKey((MeshPrimitive Shape, float A, float B, float C, int I, int J) g) =>
        FormattableString.Invariant($"genmesh {g.Shape} {g.A} {g.B} {g.C} {g.I} {g.J}");

    /// <summary>A mesh's counts and stream hashes, one line each.</summary>
    public static void Mesh(List<string> lines, string prefix, MeshData m)
    {
        lines.Add(FormattableString.Invariant($"{prefix}vertices={m.VertexCount} triangles={m.TriangleCount} bones={m.BoneCount}"));
        lines.Add($"{prefix}  positions {Hash(m.Vertices)}");
        lines.Add($"{prefix}  texcoords {Hash(m.TexCoords)}");
        lines.Add($"{prefix}  texcoords2 {Hash(m.TexCoords2)}");
        lines.Add($"{prefix}  normals {Hash(m.Normals)}");
        lines.Add($"{prefix}  tangents {Hash(m.Tangents)}");
        lines.Add($"{prefix}  colors {Hash(m.Colors)}");
        lines.Add($"{prefix}  indices {Hash(m.Indices)}");
        lines.Add($"{prefix}  boneIndices {Hash(m.BoneIndices)}");
        lines.Add($"{prefix}  boneWeights {Hash(m.BoneWeights)}");
    }

    /// <summary>A material map: its texture (<paramref name="texture"/>), colour and value; null when it is all defaults.</summary>
    public static string? Map(int material, int map, string texture, Color color, float value) =>
        texture == "none" && color.R == 0 && color.G == 0 && color.B == 0 && color.A == 0 && value == 0 ? null
            : FormattableString.Invariant($"material {material} map {map}: {texture} color={color.R},{color.G},{color.B},{color.A} value={Bits(value)}");

    /// <summary>A texture's description: its size and RGBA8 hash.</summary>
    public static string Texture(int width, int height, ReadOnlySpan<byte> rgba) => FormattableString.Invariant($"{width}x{height}:{Hash(rgba)}");

    /// <summary>A bone line.</summary>
    public static string Bone(int index, BoneData bone, PoseData pose) =>
        FormattableString.Invariant($"bone {index}: '{bone.Name}' parent={bone.Parent} pose={Bits(pose.Translation)} {Bits(pose.Rotation)} {Bits(pose.Scale)}");

    /// <summary>The default font, as lines.</summary>
    public static void Font(List<string> lines, DefaultFontData font)
    {
        var f = font.Font;
        lines.Add(FormattableString.Invariant($"font base={f.BaseSize} padding={f.Padding} glyphs={f.Glyphs.Length} atlas={f.Atlas.Width}x{f.Atlas.Height} {f.Atlas.Format} {Hash(f.Atlas.Pixels)}"));
        var metrics = new StringBuilder();
        for (var i = 0; i < f.Glyphs.Length; i++)
            metrics.Append(CultureInfo.InvariantCulture, $"{f.Glyphs[i]} {f.Recs[i]};");
        lines.Add($"font metrics {Hash(Encoding.UTF8.GetBytes(metrics.ToString()))}");
        lines.Add($"font shapes {font.ShapesRect}");
    }

    /// <summary>Bits of a float, so equal text means equal values (−0 and NaN payloads included).</summary>
    public static string Bits(float v) => BitConverter.SingleToInt32Bits(v).ToString("x8", CultureInfo.InvariantCulture);

    /// <summary>Bits of a vector.</summary>
    public static string Bits(Vector3 v) => $"{Bits(v.X)},{Bits(v.Y)},{Bits(v.Z)}";

    /// <summary>Bits of a quaternion.</summary>
    public static string Bits(Quaternion q) => $"{Bits(q.X)},{Bits(q.Y)},{Bits(q.Z)},{Bits(q.W)}";

    /// <summary>A stream's SHA-256 (first 16 hex digits) and length, or "-" for none.</summary>
    public static string Hash<T>(T[]? data) where T : unmanaged => data == null ? "-" : Hash(MemoryMarshal.AsBytes(data.AsSpan()));

    /// <summary>Bytes' SHA-256 (first 16 hex digits) and length.</summary>
    public static string Hash(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes))[..16] + "/" + bytes.Length.ToString(CultureInfo.InvariantCulture);

    /// <summary>The snapshot's sections by header line (a header is a line that doesn't start with a space).</summary>
    public static Dictionary<string, List<string>> Sections(IEnumerable<string> lines)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string>? current = null;
        foreach (var line in lines)
        {
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("== ", StringComparison.Ordinal)) result[line[3..]] = current = [];
            else current?.Add(line);
        }
        return result;
    }

    /// <summary>Finds the repository root (the folder with <c>Yeti.slnx</c>) above <paramref name="start"/>.</summary>
    public static string RepoRoot(string start)
    {
        for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Yeti.slnx"))) return dir.FullName;
        throw new DirectoryNotFoundException("Yeti.slnx not found above " + start);
    }
}

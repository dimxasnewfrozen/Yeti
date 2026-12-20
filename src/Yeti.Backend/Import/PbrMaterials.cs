using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

namespace Yeti.Backend;

/// <summary>
/// A material's metallic-roughness factors (M22 S2, D-076 D2): glTF's <c>pbrMetallicRoughness</c> factors, the normal
/// map's scale, the occlusion strength and the emissive factor. The textures stay in the material's maps (raylib's
/// layout: 1 metalness, 2 normal, 3 roughness, 4 occlusion, 5 emission); these multiply them.
/// </summary>
/// <remarks>
/// <see cref="FromFile"/> is false for a material whose file had no PBR data (OBJ, IQM, VOX, a generated mesh): the
/// renderer then uses <see cref="Default"/>.
/// </remarks>
internal struct PbrFactors
{
    /// <summary>The roughness of a material without PBR data (a matte dielectric), the same as a new Material's.</summary>
    public const float DefaultRoughness = 0.8f;

    /// <summary>Whether the file gave these values (else the renderer uses <see cref="Default"/>).</summary>
    public bool FromFile;

    /// <summary>Metalness, 0 (dielectric) .. 1 (metal); multiplies the metalness map's blue channel.</summary>
    public float Metallic;

    /// <summary>Perceptual roughness, 0 (mirror) .. 1; multiplies the roughness map's green channel.</summary>
    public float Roughness;

    /// <summary>The normal map's XY scale (glTF <c>normalTexture.scale</c>), 1 by default.</summary>
    public float NormalScale;

    /// <summary>How much the occlusion map darkens indirect light (glTF <c>occlusionTexture.strength</c>), 1 by default.</summary>
    public float OcclusionStrength;

    /// <summary>The emitted colour (linear), times the emission map; zero for none.</summary>
    public Vector3 Emissive;

    /// <summary>A matte dielectric: metallic 0, roughness <see cref="DefaultRoughness"/>, no emission.</summary>
    public static PbrFactors Default => new() { Roughness = DefaultRoughness, NormalScale = 1, OcclusionStrength = 1 };

    /// <summary>glTF's defaults for a material with <c>pbrMetallicRoughness</c>: metallic 1, roughness 1.</summary>
    public static PbrFactors GltfDefault => new() { FromFile = true, Metallic = 1, Roughness = 1, NormalScale = 1, OcclusionStrength = 1 };

    /// <summary>These factors if the file gave them, else <see cref="Default"/>.</summary>
    public readonly PbrFactors OrDefault => FromFile ? this : Default;
}

/// <summary>
/// Reads glTF materials' PBR factors (M22 S2) for both model importers: the SDL3 importer reads each material's JSON, the
/// raylib importer the whole file after raylib's loader (which keeps the factors only when a texture is present).
/// </summary>
internal static class GltfMaterials
{
    /// <summary>
    /// The factors of one glTF material object: glTF's defaults (metallic and roughness 1) where it leaves them out,
    /// <c>KHR_materials_emissive_strength</c> applied to the emissive factor.
    /// </summary>
    public static PbrFactors Factors(JsonElement material)
    {
        var f = PbrFactors.GltfDefault;
        if (material.ValueKind != JsonValueKind.Object) return f;
        if (material.TryGetProperty("pbrMetallicRoughness", out var pbr) && pbr.ValueKind == JsonValueKind.Object)
        {
            f.Metallic = Clamp01(Number(pbr, "metallicFactor", 1f));
            f.Roughness = Clamp01(Number(pbr, "roughnessFactor", 1f));
        }
        if (material.TryGetProperty("normalTexture", out var normal) && normal.ValueKind == JsonValueKind.Object)
            f.NormalScale = Number(normal, "scale", 1f);
        if (material.TryGetProperty("occlusionTexture", out var occlusion) && occlusion.ValueKind == JsonValueKind.Object)
            f.OcclusionStrength = Clamp01(Number(occlusion, "strength", 1f));
        if (material.TryGetProperty("emissiveFactor", out var emissive) && emissive.ValueKind == JsonValueKind.Array && emissive.GetArrayLength() >= 3)
            f.Emissive = new Vector3(Element(emissive, 0), Element(emissive, 1), Element(emissive, 2));
        if (material.TryGetProperty("extensions", out var ext) && ext.ValueKind == JsonValueKind.Object
            && ext.TryGetProperty("KHR_materials_emissive_strength", out var strength) && strength.ValueKind == JsonValueKind.Object)
            f.Emissive *= MathF.Max(0f, Number(strength, "emissiveStrength", 1f));
        return f;
    }

    /// <summary>
    /// The factors of every material of a .gltf (JSON) or .glb file, in file order; empty when the bytes aren't glTF or
    /// have no materials.
    /// </summary>
    public static PbrFactors[] Read(ReadOnlySpan<byte> file)
    {
        var json = Json(file);
        if (json.IsEmpty) return [];
        try
        {
            using var doc = JsonDocument.Parse(json.ToArray());
            if (!doc.RootElement.TryGetProperty("materials", out var materials) || materials.ValueKind != JsonValueKind.Array) return [];
            var result = new PbrFactors[materials.GetArrayLength()];
            var i = 0;
            foreach (var m in materials.EnumerateArray()) result[i++] = Factors(m);
            return result;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>The JSON of a .glb (its first chunk) or the bytes of a .gltf; empty for anything else.</summary>
    internal static ReadOnlySpan<byte> Json(ReadOnlySpan<byte> file)
    {
        if (file.Length >= 20 && BinaryPrimitives.ReadUInt32LittleEndian(file) == 0x46546C67) // "glTF"
        {
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(file[12..]);
            var type = BinaryPrimitives.ReadUInt32LittleEndian(file[16..]);
            if (type != 0x4E4F534A || length < 0 || 20 + length > file.Length) return []; // "JSON"
            return file.Slice(20, length);
        }
        var start = 0;
        if (file.Length >= 3 && file[0] == 0xEF && file[1] == 0xBB && file[2] == 0xBF) start = 3; // a UTF-8 BOM
        while (start < file.Length && file[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') start++;
        return start < file.Length && file[start] == (byte)'{' ? file[start..] : [];
    }

    /// <summary>Whether <paramref name="path"/> names a glTF file.</summary>
    public static bool IsGltf(string path) =>
        path.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".glb", StringComparison.OrdinalIgnoreCase);

    private static float Number(JsonElement obj, string name, float fallback) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) ? (float)d : fallback;

    private static float Element(JsonElement array, int i) =>
        array[i].ValueKind == JsonValueKind.Number && array[i].TryGetDouble(out var d) && double.IsFinite(d) ? MathF.Max(0f, (float)d) : 0f;

    private static float Clamp01(float v) => Math.Clamp(v, 0f, 1f);
}

/// <summary>
/// Tangent generation (M22 S2) for meshes whose material has a normal map and whose file brought no tangents: per
/// vertex, the triangles' UV-derived tangents accumulated with corner-angle weights (as MikkTSpace weights them),
/// Gram-Schmidt orthogonalized against the normal, with the bitangent's sign in <c>w</c> (glTF's convention: the
/// bitangent <c>cross(normal, tangent) * w</c> points up the image, as for a normal map whose green is up). Vertices are taken as the
/// file welded them: for a mesh with split UV seams (every glTF exporter's output) the result matches MikkTSpace's
/// basis to within its float noise; it doesn't re-split vertices MikkTSpace would split.
/// </summary>
internal static class MeshTangents
{
    /// <summary>
    /// Tangents (xyzw per vertex) for <paramref name="mesh"/>, or null when it lacks positions, normals or texture
    /// coordinates. Degenerate UVs fall back to any vector perpendicular to the normal (w = 1).
    /// </summary>
    public static float[]? Generate(MeshData mesh)
    {
        var p = mesh.Vertices;
        var n = mesh.Normals;
        var uv = mesh.TexCoords;
        var count = mesh.VertexCount;
        if (p == null || n == null || uv == null || count <= 0 || p.Length < count * 3 || n.Length < count * 3 || uv.Length < count * 2) return null;
        var tan = new Vector3[count];
        var bit = new Vector3[count];
        var triangles = mesh.Indices != null ? mesh.Indices.Length / 3 : count / 3;
        for (var t = 0; t < triangles; t++)
        {
            int i0, i1, i2;
            if (mesh.Indices != null)
            {
                i0 = mesh.Indices[t * 3];
                i1 = mesh.Indices[t * 3 + 1];
                i2 = mesh.Indices[t * 3 + 2];
            }
            else
            {
                i0 = t * 3;
                i1 = i0 + 1;
                i2 = i0 + 2;
            }
            if (i0 >= count || i1 >= count || i2 >= count) continue;
            Vector3 p0 = P(p, i0), p1 = P(p, i1), p2 = P(p, i2);
            Vector2 w0 = T(uv, i0), w1 = T(uv, i1), w2 = T(uv, i2);
            Vector3 e1 = p1 - p0, e2 = p2 - p0;
            Vector2 d1 = w1 - w0, d2 = w2 - w0;
            var det = d1.X * d2.Y - d2.X * d1.Y;
            if (MathF.Abs(det) < 1e-12f) continue;
            var r = 1f / det;
            var sdir = (e1 * d2.Y - e2 * d1.Y) * r;
            var tdir = (e2 * d1.X - e1 * d2.X) * r;
            Accumulate(tan, bit, i0, sdir, tdir, Angle(p1 - p0, p2 - p0));
            Accumulate(tan, bit, i1, sdir, tdir, Angle(p2 - p1, p0 - p1));
            Accumulate(tan, bit, i2, sdir, tdir, Angle(p0 - p2, p1 - p2));
        }
        var result = new float[count * 4];
        for (var v = 0; v < count; v++)
        {
            var normal = P(n, v);
            normal = normal.LengthSquared() > 1e-20f ? Vector3.Normalize(normal) : Vector3.UnitY;
            var t = tan[v] - normal * Vector3.Dot(normal, tan[v]);
            if (t.LengthSquared() < 1e-20f) t = Perpendicular(normal);
            t = Vector3.Normalize(t);
            // glTF's convention (UVs from the image's top-left, normal maps +Y up the image): the bitangent
            // cross(n, t) * w points up the image, against increasing v.
            var w = Vector3.Dot(Vector3.Cross(normal, t), bit[v]) > 0f ? -1f : 1f;
            result[v * 4] = t.X;
            result[v * 4 + 1] = t.Y;
            result[v * 4 + 2] = t.Z;
            result[v * 4 + 3] = w;
        }
        return result;
    }

    /// <summary>
    /// Gives every mesh of <paramref name="model"/> that draws with a normal map (material map 2 with a texture other
    /// than <paramref name="white"/>) and has no tangents generated ones. Returns how many meshes got them.
    /// </summary>
    public static int Ensure(ModelData model, GpuTexture white = default)
    {
        var made = 0;
        for (var m = 0; m < model.Meshes.Length; m++)
        {
            var mesh = model.Meshes[m];
            if (mesh.Tangents != null) continue;
            var index = m < model.MeshMaterial.Length ? model.MeshMaterial[m] : 0;
            if ((uint)index >= (uint)model.Materials.Length) continue;
            var normalMap = model.Materials[index].Maps[2].Texture;
            if (normalMap.IsNull || normalMap == white) continue;
            if (Generate(mesh) is { } tangents)
            {
                mesh.Tangents = tangents;
                made++;
            }
        }
        return made;
    }

    private static void Accumulate(Vector3[] tan, Vector3[] bit, int v, Vector3 s, Vector3 t, float weight)
    {
        tan[v] += s * weight;
        bit[v] += t * weight;
    }

    /// <summary>The angle between two edges at a corner (0 for a degenerate one).</summary>
    private static float Angle(Vector3 a, Vector3 b)
    {
        var la = a.Length();
        var lb = b.Length();
        if (la < 1e-12f || lb < 1e-12f) return 0f;
        return MathF.Acos(Math.Clamp(Vector3.Dot(a, b) / (la * lb), -1f, 1f));
    }

    private static Vector3 Perpendicular(Vector3 n) =>
        MathF.Abs(n.X) < 0.9f ? Vector3.Cross(n, Vector3.UnitX) : Vector3.Cross(n, Vector3.UnitY);

    private static Vector3 P(float[] a, int i) => new(a[i * 3], a[i * 3 + 1], a[i * 3 + 2]);

    private static Vector2 T(float[] a, int i) => new(a[i * 2], a[i * 2 + 1]);
}

using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Yeti;
using Yeti.Assets;
using Yeti.Graphics;

namespace Wildwood.Client;

/// <summary>
/// One material's geometry in a plant file: its mesh per level of detail and its material, so the plant draws as meshes
/// with materials (foliage translucency and wind, which scatter and foliage give mesh levels but not a glTF model's own
/// materials).
/// </summary>
internal sealed class PlantPart(string group, Mesh[] levels, Material material)
{
    /// <summary>The part: <c>trunk</c>, <c>branches</c> or <c>foliage</c>.</summary>
    public string Group { get; } = group;

    /// <summary>The meshes, most detailed first.</summary>
    public Mesh[] Levels { get; } = levels;

    /// <summary>The material the file gives (textures, two-sided); the dressing adds translucency and wind.</summary>
    public Material Material { get; } = material;
}

/// <summary>
/// Reads the sample's plant files (<c>models/trees/*.gltf</c>, <c>models/plants/*.gltf</c>, made from Poly Haven scans,
/// CREDITS.md): plain glTF with one mesh per part and level, named <c>group.level</c>, float positions, normals and UVs,
/// 32-bit indices and PNG textures. Not a general glTF reader; the engine's model importer reads everything else.
/// </summary>
internal static class Plants
{
    public static PlantPart[] Load(AssetServer assets, Meshes meshes, Textures textures, string path)
    {
        // Through the asset server's files, not File.*: a published game keeps its assets in a pack.
        var file = assets.ResolvePath(path);
        var folder = Path.GetDirectoryName(path)!.Replace('\\', '/');
        using var json = JsonDocument.Parse(assets.Files.ReadAllBytes(file));
        var root = json.RootElement;
        var blob = assets.Files.ReadAllBytes(Path.Combine(Path.GetDirectoryName(file)!, root.GetProperty("buffers")[0].GetProperty("uri").GetString()!));
        var accessors = root.GetProperty("accessors");
        var views = root.GetProperty("bufferViews");

        ReadOnlySpan<byte> Bytes(int accessor)
        {
            var view = views[accessors[accessor].GetProperty("bufferView").GetInt32()];
            return blob.AsSpan(view.GetProperty("byteOffset").GetInt32(), view.GetProperty("byteLength").GetInt32());
        }

        Texture Map(JsonElement material, string slot)
        {
            var holder = slot == "normalTexture" ? material : material.GetProperty("pbrMetallicRoughness");
            if (!holder.TryGetProperty(slot, out var reference)) return default;
            var image = root.GetProperty("textures")[reference.GetProperty("index").GetInt32()].GetProperty("source").GetInt32();
            // Plants of a kind share maps through "../" (the pine's bark is the fir's).
            var uri = root.GetProperty("images")[image].GetProperty("uri").GetString()!;
            var dir = folder;
            for (; uri.StartsWith("../", StringComparison.Ordinal); uri = uri[3..]) dir = dir[..Math.Max(0, dir.LastIndexOf('/'))];
            return textures.Load($"{dir}/{uri}");
        }

        var parts = new Dictionary<int, List<(int Level, Mesh Mesh)>>();
        foreach (var mesh in root.GetProperty("meshes").EnumerateArray())
        {
            var name = mesh.GetProperty("name").GetString() ?? "";
            var dot = name.LastIndexOf('.');
            var level = dot > 0 && int.TryParse(name.AsSpan(dot + 1), out var l) ? l : 0;
            var primitive = mesh.GetProperty("primitives")[0];
            var attributes = primitive.GetProperty("attributes");
            var created = meshes.Create(
                MemoryMarshal.Cast<byte, Vector3>(Bytes(attributes.GetProperty("POSITION").GetInt32())),
                MemoryMarshal.Cast<byte, Vector3>(Bytes(attributes.GetProperty("NORMAL").GetInt32())),
                MemoryMarshal.Cast<byte, Vector2>(Bytes(attributes.GetProperty("TEXCOORD_0").GetInt32())),
                MemoryMarshal.Cast<byte, int>(Bytes(primitive.GetProperty("indices").GetInt32())));
            var material = primitive.GetProperty("material").GetInt32();
            if (!parts.TryGetValue(material, out var list)) parts[material] = list = [];
            list.Add((level, created));
        }

        var result = new List<PlantPart>();
        foreach (var (index, levels) in parts)
        {
            var source = root.GetProperty("materials")[index];
            var arm = Map(source, "metallicRoughnessTexture");
            var material = new Material(Color.White, Map(source, "baseColorTexture"))
            {
                NormalMap = Map(source, "normalTexture"),
                MetallicRoughnessMap = arm,
                OcclusionMap = arm, // Poly Haven's ARM maps: occlusion in red, roughness in green, metalness in blue
                Metallic = 0f,
                Roughness = 1f,
                TwoSided = source.TryGetProperty("doubleSided", out var twoSided) && twoSided.GetBoolean(),
                AlphaCutoff = source.TryGetProperty("alphaMode", out var mode) && mode.GetString() == "MASK"
                    ? source.TryGetProperty("alphaCutoff", out var cutoff) ? cutoff.GetSingle() : 0.5f : 0f,
            };
            var name = source.GetProperty("name").GetString() ?? "";
            var group = name[(name.LastIndexOf('_') + 1)..];
            levels.Sort((a, b) => a.Level.CompareTo(b.Level));
            result.Add(new PlantPart(group, [.. levels.Select(x => x.Mesh)], material));
        }
        return [.. result];
    }
}

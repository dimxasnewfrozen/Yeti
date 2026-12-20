using System.Numerics;
using System.Reflection;
using System.Text.Json.Nodes;
using Yeti.Assets;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M22 S2: glTF material values reach the materials on the SDL3 importer (every factor, with or without its texture,
/// glTF's defaults where the file leaves them out), and normal-mapped meshes without tangents get generated ones.
/// </summary>
public class PbrImportTests
{
    private static readonly string Root = ImportSnapshot.RepoRoot(AppContext.BaseDirectory);
    private const string Fixture = "tests/Yeti.Backend.Sdl3.Tests/Fixtures/fixture.gltf";

    [Fact]
    public void Gltf_factors_flow_into_the_materials()
    {
        var model = Sdl3Importers.LoadModel(Context(Fixture), null).Model;
        Assert.False(model.Materials[0].Pbr.FromFile); // the importer's default material
        var textured = model.Materials[1].Pbr;
        Assert.True(textured.FromFile);
        Assert.Equal((0.25f, 0.75f, 1f, 1f), (textured.Metallic, textured.Roughness, textured.NormalScale, textured.OcclusionStrength));
        Assert.Equal(new Vector3(1f, 0.5f, 0.25f), textured.Emissive);

        // Factors without textures: raylib's loader would drop them; the file's values (and glTF's roughness 1) arrive.
        var factors = model.Materials[2].Pbr;
        Assert.Equal((0.5f, 1f), (factors.Metallic, factors.Roughness));
        Assert.Equal(new Vector3(0.3f), factors.Emissive);

        // No pbrMetallicRoughness: glTF's defaults, metallic and roughness 1.
        var none = model.Materials[3].Pbr;
        Assert.Equal((true, 1f, 1f), (none.FromFile, none.Metallic, none.Roughness));
    }

    [Fact]
    public void The_maps_keep_raylibs_layout_metalness_normal_roughness_occlusion_emission()
    {
        var device = new RecordingDevice();
        var model = Sdl3Importers.Instance.ImportModel(Context(Fixture), null, device);
        var maps = model.Materials[1].Maps;
        for (var map = 1; map <= 5; map++) Assert.False(maps[map].Texture.IsNull, $"map {map}");
        Assert.True(model.Materials[2].Maps[2].Texture.IsNull); // no normal map: no tangents needed
    }

    [Fact]
    public void Normal_mapped_meshes_without_tangents_get_generated_ones_and_file_tangents_are_kept()
    {
        var withTangents = Sdl3Importers.Instance.ImportModel(Context(Fixture), null, new RecordingDevice());
        var fileTangents = withTangents.Meshes.Select(m => m.Tangents?.ToArray()).ToArray();

        var dir = Directory.CreateTempSubdirectory("yeti-tangents-").FullName;
        try
        {
            // The fixture without its TANGENT attributes.
            var json = JsonNode.Parse(File.ReadAllText(Path.Combine(Root, Fixture)))!;
            foreach (var mesh in json["meshes"]!.AsArray())
                foreach (var primitive in mesh!["primitives"]!.AsArray())
                    primitive!["attributes"]!.AsObject().Remove("TANGENT");
            File.WriteAllText(Path.Combine(dir, "fixture.gltf"), json.ToJsonString());
            File.Copy(Path.Combine(Root, "tests/Yeti.Backend.Sdl3.Tests/Fixtures/fixture_mr.png"), Path.Combine(dir, "fixture_mr.png"));
            var model = Sdl3Importers.Instance.ImportModel(Context(Path.Combine(dir, "fixture.gltf")), null, new RecordingDevice());
            var generated = 0;
            for (var m = 0; m < model.MeshCount; m++)
            {
                var material = model.Materials[model.MeshMaterial[m]];
                var normalMapped = !material.Maps[2].Texture.IsNull;
                var mesh = model.Meshes[m];
                if (!normalMapped || mesh.TexCoords == null || mesh.Normals == null)
                {
                    Assert.Null(mesh.Tangents);
                    continue;
                }
                Assert.NotNull(mesh.Tangents);
                Assert.Equal(mesh.VertexCount * 4, mesh.Tangents!.Length);
                generated++;
            }
            Assert.True(generated > 0);
            // With the file's tangents, they are kept as they were.
            for (var m = 0; m < withTangents.MeshCount; m++) Assert.Equal(fileTangents[m], withTangents.Meshes[m].Tangents);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>An asset load context for a file on disk (its constructor is internal to Yeti.Core).</summary>
    private static AssetLoadContext Context(string path)
    {
        var full = Path.GetFullPath(path, Root);
        return (AssetLoadContext)Activator.CreateInstance(typeof(AssetLoadContext), BindingFlags.NonPublic | BindingFlags.Instance, null,
            [full, false, null, null], null)!;
    }
}

using System.Numerics;
using System.Text;

namespace Yeti.Backend.Raylib.Tests;

/// <summary>
/// M22 S2: the raylib importer's glTF material values. raylib's loader keeps the metallic, roughness and emissive
/// factors only with their textures; the importer reads every factor from the file (.gltf and .glb) afterwards, glTF
/// material i landing on raylib's material i + 1. No window needed.
/// </summary>
public class PbrFactorTests
{
    private static readonly string Root = ImportSnapshot.RepoRoot(AppContext.BaseDirectory);

    [Fact]
    public void Gltf_factors_land_on_raylibs_materials()
    {
        var file = File.ReadAllBytes(Path.Combine(Root, "tests/Yeti.Backend.Sdl3.Tests/Fixtures/fixture.gltf"));
        var model = new ModelData { Materials = new MaterialData[4] };
        RaylibImporters.ApplyGltfFactors(model, file);
        Assert.False(model.Materials[0].Pbr.FromFile);
        Assert.Equal((0.25f, 0.75f), (model.Materials[1].Pbr.Metallic, model.Materials[1].Pbr.Roughness));
        Assert.Equal(new Vector3(1f, 0.5f, 0.25f), model.Materials[1].Pbr.Emissive);
        Assert.Equal((0.5f, 1f), (model.Materials[2].Pbr.Metallic, model.Materials[2].Pbr.Roughness)); // no texture: still the factors
        Assert.Equal(new Vector3(0.3f), model.Materials[2].Pbr.Emissive);
        Assert.Equal((1f, 1f), (model.Materials[3].Pbr.Metallic, model.Materials[3].Pbr.Roughness)); // glTF's defaults
    }

    [Fact]
    public void Glb_files_are_read_from_their_json_chunk()
    {
        var file = File.ReadAllBytes(Path.Combine(Root, "samples/Sandbox3D.Client/assets/robot.glb"));
        var factors = GltfMaterials.Read(file);
        Assert.Equal(3, factors.Length);
        Assert.All(factors, f => Assert.Equal((true, 0f, 0.5f), (f.FromFile, f.Metallic, f.Roughness)));
    }

    [Fact]
    public void Normal_scale_occlusion_strength_and_emissive_strength_are_read_and_bad_input_gives_none()
    {
        const string json = """
            {"materials":[{"normalTexture":{"index":0,"scale":0.5},"occlusionTexture":{"index":0,"strength":0.25},
              "emissiveFactor":[1,1,0],"extensions":{"KHR_materials_emissive_strength":{"emissiveStrength":4}},
              "pbrMetallicRoughness":{"metallicFactor":2,"roughnessFactor":-1}}]}
            """;
        var f = Assert.Single(GltfMaterials.Read(Encoding.UTF8.GetBytes(json)));
        Assert.Equal((0.5f, 0.25f), (f.NormalScale, f.OcclusionStrength));
        Assert.Equal(new Vector3(4f, 4f, 0f), f.Emissive);
        Assert.Equal((1f, 0f), (f.Metallic, f.Roughness)); // clamped to 0..1
        Assert.Empty(GltfMaterials.Read("not json"u8));
        Assert.Empty(GltfMaterials.Read("{\"materials\": [ }"u8));
        Assert.Empty(GltfMaterials.Read([]));
    }
}

using System.Numerics;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Testing;
using Yeti.Transforms;
using RenderTexture2D = Raylib_cs.RenderTexture2D;
using RlTexture = Raylib_cs.Texture2D;

namespace Yeti.Client.Tests;

/// <summary>
/// M16: lit and fogged particle math (<see cref="ParticleShading"/>), render-target assets
/// (<c>.rendertarget.data.json</c>: loading, sizes, hot reload, scene references from cameras, materials and post-effect
/// uniforms) and <see cref="PostProcess.Effects"/> saved in scenes. The GPU side of render targets is replaced by fakes.
/// </summary>
public sealed class RenderFxSceneTests
{
    // ---------------------------------------------------------------- particle lighting

    [Fact]
    public void A_particle_facing_a_directional_light_gets_it_all_and_one_facing_away_none()
    {
        var down = new Vector3(0, -1, 0); // the light travels down
        var white = Vector3.One;
        var ambient = new Vector3(0.1f);
        var up = ParticleShading.Light(Vector3.Zero, Vector3.UnitY, ambient, [down], [white], [], [], [], []);
        Assert.Equal(new Vector3(1.1f), up);
        var away = ParticleShading.Light(Vector3.Zero, -Vector3.UnitY, ambient, [down], [white], [], [], [], []);
        Assert.Equal(ambient, away);
        var edge = ParticleShading.Light(Vector3.Zero, Vector3.UnitX, Vector3.Zero, [down], [white], [], [], [], []);
        Assert.Equal(new Vector3(0.5f), edge); // half-Lambert: edge-on gets half
    }

    [Fact]
    public void Point_and_spot_lights_fall_off_like_surfaces_and_only_selected_ones_count()
    {
        LightData[] points = [new() { Position = new Vector3(0, 2, 0), Color = new Vector3(1, 0, 0), Range = 4, Intensity = 1 }];
        var near = ParticleShading.Light(Vector3.Zero, Vector3.UnitY, Vector3.Zero, [], [], points, [0], [], []);
        Assert.Equal(0.5625f, near.X, 1e-5f); // x = 0.5: (1 - 0.25)² = 0.5625, facing it
        Assert.Equal(0f, near.Y);
        Assert.Equal(Vector3.Zero, ParticleShading.Light(new Vector3(0, 10, 0), Vector3.UnitY, Vector3.Zero, [], [], points, [0], [], [])); // out of range
        Assert.Equal(Vector3.Zero, ParticleShading.Light(Vector3.Zero, Vector3.UnitY, Vector3.Zero, [], [], points, [], [], [])); // not selected

        LightData[] spots = [new() { Position = new Vector3(0, 2, 0), Direction = -Vector3.UnitY, Color = Vector3.One, Range = 4, Intensity = 1, Cone = LightSelection.SpotCone(20, 30) }];
        Assert.Equal(0.5625f, ParticleShading.Light(Vector3.Zero, Vector3.UnitY, Vector3.Zero, [], [], [], [], spots, [0]).X, 1e-5f); // in the cone
        Assert.Equal(0f, ParticleShading.Light(new Vector3(3, 2, 0), Vector3.UnitY, Vector3.Zero, [], [], [], [], spots, [0]).X); // beside it
    }

    [Fact]
    public void Lights_are_picked_by_reach_and_strength_per_emitter()
    {
        LightData[] all =
        [
            new() { Position = new Vector3(100, 0, 0), Range = 5, Intensity = 10 }, // too far
            new() { Position = new Vector3(3, 0, 0), Range = 5, Intensity = 1 },
            new() { Position = new Vector3(0, 3, 0), Range = 5, Intensity = 4 },
        ];
        Span<int> picked = stackalloc int[2];
        Span<float> scores = stackalloc float[2];
        Assert.Equal(2, ParticleShading.Select(all, Vector3.Zero, 1f, picked, scores));
        Assert.Equal([2, 1], picked.ToArray());
        Assert.Equal(1, ParticleShading.Select(all, Vector3.Zero, 1f, picked[..1], scores));
        Assert.Equal(2, picked[0]);
    }

    [Fact]
    public void Fog_matches_the_lit_shader_and_fades_additive_particles_instead_of_tinting()
    {
        Assert.Equal(1f, ParticleShading.Visibility(5, 10, 20));
        Assert.Equal(0.5f, ParticleShading.Visibility(15, 10, 20));
        Assert.Equal(0f, ParticleShading.Visibility(25, 10, 20));
        var fog = new Vector3(0.5f, 0.6f, 0.7f);
        var color = new Vector4(1, 0, 0, 0.8f);
        Assert.Equal(new Vector4(0.75f, 0.3f, 0.35f, 0.8f), ParticleShading.ApplyFog(color, 0.5f, fog, additive: false));
        Assert.Equal(new Vector4(0.5f, 0, 0, 0.8f), ParticleShading.ApplyFog(color, 0.5f, fog, additive: true));
        Assert.Equal(ParticleLighting.Unlit, new ParticleEmitter().Lighting); // the default stays unlit
    }

    // ---------------------------------------------------------------- render-target assets

    private sealed class Gpu
    {
        public uint Next = 10;
        public readonly List<uint> Freed = [];
    }

    /// <summary>A test app with Textures and RenderTargets on fake GPU calls, and a stand-in shader loader.</summary>
    private static (TestApp Test, Textures Textures, RenderTargets Targets, Gpu Gpu) NewApp()
    {
        var test = TestApp.Create();
        var window = new Window("t", 64, 64);
        var textures = new Textures(window, test.Assets);
        var gpu = new Gpu();
        var targets = new RenderTargets(window, textures)
        {
            AllocateNative = (w, h, _) =>
            {
                var id = gpu.Next++;
                return new RenderTexture2D { Id = id, Texture = new RlTexture { Id = id, Width = w, Height = h } };
            },
            FreeNative = native => gpu.Freed.Add(native.Id),
            IsWindowOpen = () => true,
        };
        test.Assets.Register(new FakeShaderLoader());
        test.Files.Write("screen.rendertarget.data.json", Settings(128, 64));
        test.Files.Write("crt.frag", "void main() {}");
        return (test, textures, targets, gpu);
    }

    private static string Settings(int w, int h) =>
        $$"""{ "type": "yeti.render-target", "version": 1, "data": { "Width": {{w}}, "Height": {{h}}, "Filter": "Point" } }""";

    private sealed class FakeShaderLoader : IAssetLoader<ShaderAsset>
    {
        public IReadOnlyList<string> Extensions => [".frag"];
        public ShaderAsset LoadOnWorker(AssetLoadContext context) => new();
        public bool FinishOnMainThread(ShaderAsset asset, AssetLoadContext context) => true;
        public void Unload(ShaderAsset asset) { }
    }

    [Fact]
    public void A_render_target_asset_loads_as_a_target_and_a_texture_and_hot_reloads_at_its_new_size()
    {
        var (test, textures, targets, gpu) = NewApp();
        using var _ = test;
        var rt = targets.Load("screen.rendertarget.data.json");
        Assert.True(rt.Id < 0);
        Assert.Equal(rt.AssetId, rt.Texture.Id); // the texture view is the same asset, so texture fields save its path
        Assert.Equal(new Vector2(128, 64), targets.Size(rt));
        Assert.Equal(new Vector2(128, 64), textures.Size(rt.Texture));
        Assert.Equal(LoadState.Loaded, targets.GetState(rt));
        Assert.Equal(rt, targets.Load("screen.rendertarget.data.json"));
        Assert.Equal(1, targets.Count);

        test.Files.Write("screen.rendertarget.data.json", Settings(32, 16));
        test.WaitForAssets();
        test.Step(3);
        Assert.Equal(new Vector2(32, 16), targets.Size(rt)); // same handle, new framebuffer
        Assert.Single(gpu.Freed);
        Assert.Equal(1, targets.Count);

        targets.Resize(rt, 8, 8);
        Assert.Equal(new Vector2(8, 8), textures.Size(rt.Texture));

        Assert.Throws<ArgumentException>(() => targets.Load("screen.png"));
        test.Files.Write("bad.rendertarget.data.json", Settings(0, 16));
        Assert.ThrowsAny<Exception>(() => targets.Load("bad.rendertarget.data.json"));
        targets.Release(rt);
        targets.Release(rt);
        test.Step(2);
        Assert.False(targets.IsLoaded(rt));
    }

    [Fact]
    public void Cameras_materials_and_post_effects_save_render_target_and_shader_references_and_load_them_back()
    {
        var (test, _, targets, _) = NewApp();
        using var __ = test;
        var rt = targets.Load("screen.rendertarget.data.json");
        var made = targets.Create(16, 16); // code-made: saves as none
        var shader = Shader.FromAssetId(test.Assets.LoadNow<ShaderAsset>("crt.frag"));
        var effect = new PostEffect(shader);
        effect.Set("strength", 0.5f);
        effect.Set("screen", rt.Texture);
        Entity[] originals =
        [
            test.World.CreateEntity(new Name("security cam"), new Transform3D(), new Camera3D { Target = rt },
                new PostProcess { Effects = [effect, new PostEffect(shader) { Enabled = false }] }),
            test.World.CreateEntity(new Name("screen"), new Transform3D(), new MeshRenderer(default, new Material(Color.White, rt))),
            test.World.CreateEntity(new Name("minimap"), new Transform3D(), new Camera3D { Target = made }),
        ];

        var json = test.SceneJson();
        Assert.Contains("\"screen.rendertarget.data.json\"", json);
        Assert.Contains("\"crt.frag\"", json);
        Assert.Contains("strength", json);

        foreach (var e in originals) e.Delete();
        test.SpawnAll(test.LoadScene("security.scene.json", json));
        test.WaitForAssets();

        var cam = test.Find("security cam");
        Assert.Equal(rt, cam.Get<Camera3D>().Target); // the same asset, so the same handle
        Assert.Equal(new Vector2(128, 64), targets.Size(cam.Get<Camera3D>().Target));
        var effects = cam.Get<PostProcess>().Effects!;
        Assert.Equal(2, effects.Length);
        Assert.Equal((shader, true, "strength", 0.5f), (effects[0].Shader, effects[0].Enabled, effects[0].Uniforms[0].Name, effects[0].Uniforms[0].Value.X));
        Assert.Equal(rt.AssetId, effects[0].Uniforms[1].Texture.Id);
        Assert.False(effects[1].Enabled);
        Assert.Equal(rt.AssetId, test.Find("screen").Get<MeshRenderer>().Material.Texture.Id);
        Assert.False(test.Find("minimap").Get<Camera3D>().Target.IsValid);
    }
}

using System.Numerics;
using System.Text;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Scenes;
using Yeti.Testing;

namespace Yeti.Client.Tests;

/// <summary>A scene's look: applied when set, given back when unset or unloaded, and always under the tier's and the player's limits.</summary>
public class SceneLookTests
{
    private readonly App _app;
    private readonly Lighting _lighting;

    public SceneLookTests()
    {
        _app = new App(new AppConfig { SaveStorage = new MemorySaveStorage() });
        _app.AddPlugin(new ClientPlugin(new WindowConfig { Backend = new NullBackend() }));
        _lighting = _app.Resources.Get<Lighting>();
    }

    private void Frame() => _app.RunPhase(Phase.First, 1 / 60f);

    [Fact]
    public void Set_values_apply_and_unset_ones_leave_the_games_alone()
    {
        _lighting.Shadows = new ShadowSettings { Resolution = 1024, Cascades = 2 };
        var wind = _app.Resources.Get<Wind>();
        var e = _app.World.CreateEntity(new SceneLook
        {
            ShadowCascades = 4,
            GroundAmbient = new AmbientLight(Color.Red, 0.5f),
            WindStrength = 2f,
            WindDirection = new Vector2(0, 1),
            ContactShadows = new ContactShadows(),
            AntiAliasCutouts = false,
        });
        Frame();
        Assert.Equal((1024, 4), (_lighting.Shadows.Resolution, _lighting.Shadows.Cascades));
        Assert.Equal(0.5f, _lighting.GroundAmbient!.Value.Intensity);
        Assert.Equal((2f, new Vector2(0, 1), 40f), (wind.Strength, wind.Direction, wind.GustScale));
        Assert.Equal(new Vector2(0, 1), _app.Resources.Get<FoliageSettings>().WindDirection);
        Assert.True(_lighting.ContactShadows.Enabled);
        Assert.False(_lighting.AntiAliasCutouts);

        e.Get<SceneLook>().ShadowCascades = null; // one value back to the game's
        Frame();
        Assert.Equal(2, _lighting.Shadows.Cascades);
        Assert.Equal(2f, wind.Strength);

        e.DeleteTree(); // the scene is gone: everything is back
        Frame();
        Assert.Null(_lighting.GroundAmbient);
        Assert.Equal((1f, new Vector2(1f, 0.35f)), (wind.Strength, wind.Direction));
        Assert.False(_lighting.ContactShadows.Enabled);
        Assert.True(_lighting.AntiAliasCutouts);
    }

    [Fact]
    public void Code_wins_until_the_scenes_own_value_changes()
    {
        var e = _app.World.CreateEntity(new SceneLook { ShadowSoftness = 2, WindStrength = 1.5f });
        Frame();
        var wind = _app.Resources.Get<Wind>();
        wind.Strength = 3f; // a storm, from a script
        e.Get<SceneLook>().ShadowSoftness = 0; // an unrelated edit
        Frame();
        Assert.Equal((3f, 0), (wind.Strength, _lighting.Shadows.Softness));
        e.Get<SceneLook>().WindStrength = 0.5f;
        Frame();
        Assert.Equal(0.5f, wind.Strength);
    }

    [Fact]
    public void Values_out_of_range_dont_throw()
    {
        _app.World.CreateEntity(new SceneLook { WindStrength = -1, GustSize = 0, FoliageBend = float.NaN, ShadingAggressiveness = 9 });
        Frame();
        Assert.Equal(0f, _app.Resources.Get<Wind>().Strength);
        Assert.Equal(1f, _app.Resources.Get<VariableRateShading>().Aggressiveness);
    }

    [Fact]
    public void A_scene_asks_for_effects_but_the_tier_and_the_player_decide()
    {
        _app.World.CreateEntity(new SceneLook
        {
            RayTracing = true,
            RayTracedReflections = true,
            VariableRateShading = true,
            VolumetricFog = new VolumetricFog { Mode = VolumetricFogMode.On },
        });
        Frame();
        var rays = _app.Resources.Get<RayTracing>();
        Assert.Equal((RayTracingMode.Auto, RayTracedEffectMode.Auto), (rays.Mode, rays.Reflections.Mode));
        Assert.Equal(VariableRateShadingMode.Auto, _app.Resources.Get<VariableRateShading>().Mode); // the tier may still refuse
        Assert.Equal(VolumetricFogMode.Auto, _lighting.VolumetricFog.Mode);
        Assert.True(rays.Enabled);
        _app.Resources.Get<RenderQuality>().RayTracing = false;
        Assert.False(rays.Enabled);
    }

    [Fact]
    public void The_players_ray_tracing_switch_survives_a_tier_change()
    {
        var quality = new RenderQuality();
        var tiers = new QualityTiers();
        tiers.Attach(_app, quality);
        tiers.RayTracingOverride = false;
        tiers.Set("Ultra");
        Assert.False(quality.RayTracing);
        tiers.RayTracingOverride = null;
        tiers.Set("Ultra");
        Assert.True(quality.RayTracing);
    }

    [Fact]
    public void Cameras_without_post_processing_use_the_scenes()
    {
        var look = _app.Resources.Get<ActiveSceneLook>();
        var bare = new CameraView { Is3D = true, Entity = _app.World.CreateEntity(new Camera3D()) };
        var own = new CameraView { Is3D = true, Entity = _app.World.CreateEntity(new Camera3D(), new PostProcess { Enabled = false }) };
        var editor = new CameraView { Is3D = true }; // the edit view has no entity
        var flat = new CameraView { Entity = _app.World.CreateEntity(new Camera2D()) };
        Frame();
        Assert.False(look.TryGetPostProcess(bare, out _));

        var scene = _app.World.CreateEntity(new SceneLook(), new PostProcess { ToneMapping = new ToneMapping { Exposure = 2f } });
        Frame();
        Assert.True(look.TryGetPostProcess(bare, out var post) && post.ToneMapping.Exposure == 2f);
        Assert.True(look.TryGetPostProcess(editor, out _));
        Assert.True(look.TryGetPostProcess(own, out post) && !post.Enabled);
        Assert.False(look.TryGetPostProcess(flat, out _));
        scene.Get<SceneLook>().PostProcess2DCameras = true;
        Frame();
        Assert.True(look.TryGetPostProcess(flat, out _));
    }

    [Fact]
    public void Only_set_values_are_saved_and_they_load_again()
    {
        var scenes = _app.Resources.Get<Scenes.Scenes>();
        _app.World.CreateEntity(new Authored { Id = 1 }, new SceneLook { ShadowCascades = 3, RayTracing = false });
        using var stream = new MemoryStream();
        scenes.Save(_app.World, stream);
        var json = Encoding.UTF8.GetString(stream.ToArray());
        Assert.Contains("ShadowCascades", json);
        Assert.Contains("RayTracing", json);
        Assert.DoesNotContain("WindStrength", json);
        Assert.DoesNotContain("SurfaceShader", json);

        stream.Position = 0;
        var world = new World();
        scenes.SpawnAll(scenes.Load(stream, "look"), world, new Entity[1], default, SpawnOptions.None);
        var count = 0;
        foreach (var chunk in world.Query<SceneLook>().Chunks)
        {
            var loaded = chunk.Span1[0];
            Assert.Equal((3, false, (float?)null), (loaded.ShadowCascades, loaded.RayTracing, loaded.WindStrength));
            count += chunk.Length;
        }
        Assert.Equal(1, count);
    }

    [Fact]
    public void An_edited_shadow_distance_is_noticed()
    {
        var e = _app.World.CreateEntity(new SceneSettings { ShadowDistance = 50 });
        Frame();
        e.Get<SceneSettings>().ShadowDistance = 90; // in place, as the editor does
        Frame();
        Assert.Equal(90f, _lighting.Shadows.Distance);
    }

    /// <summary>The example in docs/guides/rendering-and-shadows.md, "Which setting wins".</summary>
    [Fact]
    public void The_guides_example()
    {
        var app = _app;
        app.World.CreateEntity(new Name("Look"),
            new SceneSettings { ShadowDistance = 90 },
            new SceneLook { ShadowCascades = 4, ContactShadows = new ContactShadows(), WindStrength = 1.5f },
            new PostProcess { ToneMapping = new ToneMapping { Mode = ToneMapper.AgX } });
        Frame();
        app.Resources.Get<Wind>().Strength = 3f;
        Frame();
        Assert.Equal((90f, 4, 3f), (_lighting.Shadows.Distance, _lighting.Shadows.Cascades, app.Resources.Get<Wind>().Strength));
    }
}

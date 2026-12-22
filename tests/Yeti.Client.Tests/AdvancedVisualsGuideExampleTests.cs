using System.Numerics;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Scatter;
using Yeti.Transforms;

namespace Yeti.Client.Tests;

/// <summary>
/// The M22 examples from docs/guides/rendering-and-shadows.md (PBR materials, image-based lighting, probes, clustered
/// lighting, the post stack, motion vectors, the frame-time probe), sky-and-atmosphere.md (volumetric fog, ambient
/// occlusion) and gpu-effects.md (GPU particles, foliage layers), compiled so the guides stay correct, and run headlessly
/// (null backend) where they need no GPU.
/// </summary>
public class AdvancedVisualsGuideExampleTests
{
    private static App NewApp()
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        app.AddPlugin(new ClientPlugin(new WindowConfig { Width = 320, Height = 180, Backend = new NullBackend() }));
        return app;
    }

    [Fact]
    public void Rendering_guide_lighting_examples_run()
    {
        var app = NewApp();
        Texture tileAlbedo = default, tileNormals = default, tileMetalRough = default, tileOcclusion = default;

        // rendering-and-shadows.md: the lighting model.
        app.Resources.Get<Lighting>().Model = LightingModel.Classic;
        Assert.Equal(LightingModel.Classic, app.Resources.Get<Lighting>().Model);
        app.Resources.Get<Lighting>().Model = LightingModel.Pbr;

        // rendering-and-shadows.md: PBR materials.
        var brass = new Material(new Color(225, 190, 120)) { Metallic = 1f, Roughness = 0.35f };
        var tiles = new Material(Color.White, tileAlbedo)
        {
            NormalMap = tileNormals,
            MetallicRoughnessMap = tileMetalRough,
            OcclusionMap = tileOcclusion,
        };
        var lantern = new Material(new Color(40, 30, 20)) { EmissiveColor = new Color(255, 180, 90), EmissiveIntensity = 4f };
        Assert.Equal(Material.DefaultRoughness, tiles.Roughness);
        Assert.Equal(1f, brass.Metallic);
        Assert.Equal(4f, lantern.EmissiveIntensity);
        Assert.Equal(0f, default(Material).Roughness);

        // rendering-and-shadows.md: foliage shading (M24).
        {
            Texture leafTexture = default;
            Mesh grass = default;
            var leaves = new Material(new Color(70, 110, 45), leafTexture)
            {
                AlphaCutoff = 0.5f,
                TwoSided = true,
                Translucency = 0.6f,                            // the sun shines through
                TranslucencyColor = new Color(255, 236, 150),   // warm
                Thickness = 0.2f,
            };
            var prototype = new FoliagePrototype(ScatterPrototype.ForMesh(grass, leaves, "grass")) { BladeWidth = 0.05f, RootOcclusion = 0.5f };
            Assert.Equal(0.6f, leaves.Translucency);
            Assert.Equal(0.05f, prototype.BladeWidth);
            Assert.True(app.Resources.Get<Lighting>().AntiAliasCutouts);
        }

        // rendering-and-shadows.md: wind (M24).
        {
            Model oak = default;
            Texture barkTexture = default;
            ScatterPrototype crownPrototype = default;
            var world = app.World;
            var at = new Vector3(4f, 0f, 2f);
            world.CreateEntity(new Transform3D(at), new ModelRenderer(oak) { Wind = new WindResponse(trunk: 0.25f, branch: 0.1f, flutter: 0.03f) });
            var bark = new Material(Color.White, barkTexture) { Wind = new WindResponse(0.25f, 0.12f, 0.03f) { VertexColors = true } };
            var crown = new FoliagePrototype(crownPrototype) { Stiffness = 12f, Wind = new WindResponse(0f, branch: 0.12f, flutter: 0.04f) };
            app.Resources.Get<Wind>().Strength = 1.6f; // a storm
            Assert.True(bark.Wind.VertexColors);
            Assert.Equal(0.04f, crown.Wind.Flutter);
            Assert.Equal(1.6f, app.Resources.Get<Wind>().Strength);
        }

        // rendering-and-shadows.md: image-based lighting.
        {
            var lighting = app.Resources.Get<Lighting>();
            var ibl = lighting.Ibl;
            ibl.SpecularIntensity = 0.8f;   // dim the sky's reflections a little
            ibl.MatchAmbient = false;       // light at the sky's own brightness
            lighting.Ibl = ibl;
            Assert.False(lighting.Ibl.MatchAmbient);
            Assert.True(lighting.Ibl.Enabled);
        }

        // rendering-and-shadows.md: clustered lighting.
        {
            var lighting = app.Resources.Get<Lighting>();
            lighting.Clustered = new ClusteredLighting
            {
                Mode = ClusteredLightingMode.On,
                MaxLightsPerCluster = 64,
                DebugHeatmap = true,       // tint surfaces by their cluster's light count
            };
            Assert.Equal(16, lighting.Clustered.TilesX);
            Assert.Equal(ClusteredLightingMode.Auto, new ClusteredLighting().Mode);
        }

        // rendering-and-shadows.md: reflection probes.
        Entity hall = default;
        app.OnStartup(a =>
        {
            hall = a.World.CreateEntity(new Transform3D(new Vector3(0, 2.5f, 0)),
                new ReflectionProbe { Size = new Vector3(12, 5, 20), BlendDistance = 1.5f });
            a.Resources.Get<ReflectionProbes>().BakeAll();   // after the scene is built
        });

        // sky-and-atmosphere.md: volumetric fog.
        Mist.Add(app);

        app.Startup();
        app.Update(1 / 60.0);
        Assert.True(hall.Get<ReflectionProbe>().Enabled);
        Assert.Equal(VolumetricFogMode.Auto, app.Resources.Get<Lighting>().VolumetricFog.Mode);
        Assert.Equal(VolumetricFogMode.Off, new Lighting().VolumetricFog.Mode);
    }

    [Fact]
    public void Rendering_guide_post_stack_examples_compile_and_run()
    {
        var app = NewApp();
        var spawnPoint = new Vector3(5, 0, 5);
        Entity camera = default, player = default;
        app.OnStartup(a =>
        {
            // rendering-and-shadows.md: a typical modern setup.
            camera = a.World.CreateEntity(new Transform3D(new Vector3(0, 3, 8)), new Camera3D(), new Sky(), new PostProcess
            {
                AmbientOcclusion = new AmbientOcclusion { Enabled = true },                          // GTAO
                AutoExposure = new AutoExposure { Enabled = true, Metering = MeteringMode.CentreWeighted },
                Bloom = new Bloom { Enabled = true, EnergyConserving = true, Threshold = 0f, Intensity = 0.04f },
                ToneMapping = new ToneMapping { Mode = ToneMapper.AgX },
                TemporalAntiAliasing = new TemporalAntiAliasing { Enabled = true },                  // SDL3
            });

            // rendering-and-shadows.md: the screen shader example, with AgX.
            var scanlines = new PostEffect(default(Shader));   // the guide loads "scanlines.frag"; an unloaded shader skips the effect
            scanlines.Set("strength", 0.35f);
            a.World.CreateEntity(new Transform3D(new Vector3(0, 3, 8)), new Camera3D(), new PostProcess
            {
                Bloom = new Bloom { Enabled = true },
                ToneMapping = new ToneMapping { Mode = ToneMapper.AgX },   // ToneMapper.Aces still works
                Effects = [scanlines],
            });
            player = a.World.CreateEntity(new Transform3D());
        });
        app.Startup();
        app.Update(1 / 60.0);

        // rendering-and-shadows.md: motion vectors and teleports.
        {
            var a = app;
            var motion = a.Resources.Get<MotionVectors>();
            player.Teleport(new Transform3D(spawnPoint));
            motion.Teleported(player);          // its next frame draws without motion of its own
            motion.ResetHistory(camera);        // a camera cut the camera's own motion doesn't show
            Assert.Equal(4f, motion.TeleportDistance);
        }

        // sky-and-atmosphere.md: ambient occlusion.
        var post = Occlusion.WithOcclusion();
        Assert.Equal(AmbientOcclusionMethod.Gtao, post.AmbientOcclusion.Method);
        Assert.Equal(0.8f, post.AmbientOcclusion.Radius);
        // The deprecated Ssao field's port: the same SSAO with the old 0.5 m radius and otherwise the same defaults.
        var ported = OlderSsao.Ported();
        Assert.Equal(AmbientOcclusionMethod.Ssao, ported.Method);
#pragma warning disable CS0618 // comparing against the deprecated struct's defaults
        var legacy = new Ssao();
#pragma warning restore CS0618
        Assert.Equal((legacy.Radius, legacy.Intensity, legacy.Samples, legacy.Bias, legacy.HalfResolution, legacy.Blur, legacy.BlurSharpness),
            (ported.Radius, ported.Intensity, ported.Samples, ported.Bias, ported.HalfResolution, ported.Blur, ported.BlurSharpness));
        Assert.True(camera.Get<PostProcess>().TemporalAntiAliasing.Enabled);
    }

    [Fact]
    public void Rendering_guide_frame_time_probe_example_runs()
    {
        var app = NewApp();
        app.AddPlugin(new FrameTimeProbePlugin());   // after ClientPlugin: it steps the probe each frame
        Entity camera = default;
        app.OnStartup(a => camera = a.World.CreateEntity(new Transform3D(), new Camera3D(), new PostProcess
        {
            ScreenSpaceReflections = new ScreenSpaceReflections { Enabled = true },
        }));
        app.Startup();

        // Later, with the camera held still (from a debug key, say):
        var probe = new FrameTimeProbe("ssr",
            isOn: () => camera.Get<PostProcess>().ScreenSpaceReflections.Enabled,
            setOn: on => camera.Get<PostProcess>().ScreenSpaceReflections.Enabled = on)
        {
            Passes = ["ssr *"],   // its graph passes: GPU time where they're timed
        };
        app.Resources.Get<FrameTimeProbes>().Start(probe);
        Assert.True(probe.Running);
        Assert.Equal(FrameTimeProbeMode.FrameTime, probe.Mode); // no GPU here: the frame time delta

        // M23b B6: the pass timings resource (FrameTimeProbePlugin added it), unsupported without a GPU.
        var timings = app.Resources.Get<GpuPassTimings>();
        if (timings.Supported)                                    // the native full tier
        {
            var fog = timings.Median(["fog *"]);                  // rolling median, ms; NaN when the passes didn't run
            var frame = timings.FrameMilliseconds;                // every timed pass: the "GPU frame"
            Assert.False(double.IsNegative(fog + frame));
        }
        Assert.True(double.IsNaN(timings.FrameMilliseconds));
        Assert.Equal(120 + 2 * 6 * (8 + 60), probe.Settings.TotalFrames);

        // The probe is pure logic: drive it with made-up frame times (SSR costs 1 ms here).
        var on = true;
        var test = new FrameTimeProbe("ssr", () => on, v => on = v,
            new FrameTimeProbeSettings { SettleFrames = 2, WindowFrames = 3, DiscardFrames = 1, Pairs = 2 });
        test.Start();
        for (var i = 0; i < test.Settings.TotalFrames + 1 && test.Running; i++) test.Step(on ? 6.0 : 5.0);
        Assert.Equal(FrameTimeProbeStage.Done, test.Stage);
        Assert.True(on);
        Assert.Equal(1.0, test.Result!.Value.DeltaMilliseconds, 3);
        Assert.Contains("frame time delta +1.00 ms", test.Result.Value.ToString(), StringComparison.Ordinal);
        app.Resources.Get<FrameTimeProbes>().Cancel();
        Assert.True(camera.Get<PostProcess>().ScreenSpaceReflections.Enabled);
    }

    [Fact]
    public void Gpu_effects_guide_examples_compile_and_run()
    {
        var app = NewApp();
        Entity layer = default, rain = default;
        app.OnStartup(a =>
        {
            var terrain = a.World.CreateEntity(new Transform3D());
            var player = a.World.CreateEntity(new Transform3D());
            Meadow.Add(a, terrain, default, player, new Vector3(10, 0, 10)); // no window here, so no mesh
            rain = Weather.Rain(a.World, default);
            a.World.CreateEntity(new Transform3D(), Weather.Embers());
            layer = terrain.Children[0];
        });
        app.Startup();

        // gpu-effects.md: a density map.
        var paths = new FoliageDensityMap(256, 256, min: new Vector2(-256, -256), size: new Vector2(512, 512));
        paths.Fill((x, z) => Math.Abs(x - 128) < 3 ? 0f : 1f);    // texels: a bare track down the middle
        layer.Get<FoliageLayer>().DensityMap = paths;               // the layer entity from above
        app.Update(1 / 60.0);

        Assert.Equal(0f, paths.Get(128, 10));
        Assert.Equal(FoliagePlacement.Auto, layer.Get<FoliageLayer>().Placement);
        Assert.Equal(ParticleCollision.Kill, rain.Get<ParticleEmitter>().Collision);
        Assert.False(app.Resources.Get<Particles>().GpuStats.Active); // the null backend has no compute: CPU, quietly
        Assert.False(app.Resources.Get<FoliageSettings>().LastFrame.GpuAvailable);
        Assert.Equal(GpuParticleSettings.DefaultCapacity, app.Resources.Get<Particles>().Gpu.Capacity);
    }

    [Fact]
    public void Default_tiers_match_the_settings_guide_table()
    {
        var t = QualityTiers.Defaults;
        Assert.Equal([false, true, true, true], [.. t.Select(x => x.Gtao)]);
        Assert.Equal([false, false, true, true], [.. t.Select(x => x.ExposureHistogram)]);
        Assert.Equal([false, false, false, true], [.. t.Select(x => x.DepthOfField)]);
        Assert.Equal([false, true, true, true], [.. t.Select(x => x.Taa)]);
        Assert.Equal([false, false, true, true], [.. t.Select(x => x.Ssr)]);
        Assert.Equal([false, false, false, true], [.. t.Select(x => x.SsrFullResolution)]);
        Assert.Equal([true, true, true, true], [.. t.Select(x => x.Ibl)]);
        Assert.Equal([false, true, true, true], [.. t.Select(x => x.IblSpecular)]);
        Assert.Equal([false, true, true, true], [.. t.Select(x => x.ReflectionProbes)]);
        Assert.Equal([false, false, true, true], [.. t.Select(x => x.ClusteredLighting)]);
        Assert.Equal([false, false, true, true], [.. t.Select(x => x.VolumetricFog)]);
        Assert.Equal([false, false, false, true], [.. t.Select(x => x.VolumetricFogFullResolution)]);
        Assert.Equal([0, 0, 1_000_000, 2_000_000], [.. t.Select(x => x.GpuParticleCapacity)]);
        Assert.Equal([0, 0, 524_288, 1_048_576], [.. t.Select(x => x.GpuFoliageInstances)]);
        Assert.Equal([0.4f, 0.7f, 1f, 1.25f], [.. t.Select(x => x.FoliageDensity)]);
        Assert.Equal([0.6f, 0.8f, 1f, 1.25f], [.. t.Select(x => x.FoliageDistance)]);
        Assert.Equal([false, false, true, true], [.. t.Select(x => x.Ssao)]);
    }

    // ---- sky-and-atmosphere.md

    private static class Mist
    {
        public static void Add(App app) => app.OnStartup(a =>
        {
            a.Resources.Get<Lighting>().VolumetricFog = new VolumetricFog
            {
                Mode = VolumetricFogMode.Auto,   // SDL3, High and Ultra tiers
                Density = 0.03f,                 // per meter at and below BaseHeight
                HeightFalloff = 0.15f,           // thins above it
                BaseHeight = 0f,
                Anisotropy = 0.7f,               // strong forward scattering: bright towards the sun
            };

            // A thicker, faintly glowing patch over a swamp: a 30 x 4 x 30 m box.
            a.World.CreateEntity(
                new Transform3D(new Vector3(40, 1, -20), Quaternion.Identity, new Vector3(30, 4, 30)),
                new FogVolume { Density = 0.25f, Albedo = new Color(200, 220, 190), Emission = new Color(40, 60, 30) });
        });
    }

    private static class Occlusion
    {
        public static PostProcess WithOcclusion() => new()
        {
            AmbientOcclusion = new AmbientOcclusion { Enabled = true, Radius = 0.8f, Intensity = 1.2f },
            ToneMapping = new ToneMapping { Mode = ToneMapper.AgX },
        };
    }

    private static class OlderSsao
    {
        // Was: post.Ssao = new Ssao { Enabled = true };
        public static AmbientOcclusion Ported() => new()
        {
            Enabled = true,
            Method = AmbientOcclusionMethod.Ssao,
            Radius = 0.5f, // the old Ssao default; the other defaults (intensity, samples, bias, blur) are the same
        };
    }

    // ---- gpu-effects.md

    private static class Weather
    {
        public static Entity Rain(World world, Texture streak) => world.CreateEntity(new Transform3D(new Vector3(0, 20, 0)), new ParticleEmitter
        {
            Simulation = ParticleSimulation.Auto,     // GPU on SDL3, CPU elsewhere
            Rate = 6000f,
            MaxParticles = 16_000,
            Shape = ParticleShape.Box,
            BoxSize = new Vector3(44f, 1f, 44f),
            Direction = -Vector3.UnitY,
            ConeAngle = 0f,
            Lifetime = new ParticleRange(1.6f),
            Speed = new ParticleRange(13f, 16f),
            Texture = streak,
            Tint = new Color(200, 210, 225, 120),
            Collision = ParticleCollision.Kill,       // drops die on the ground, the roofs, the player
            Lighting = ParticleLighting.Fog,
        });

        public static ParticleEmitter Embers() => new()
        {
            Simulation = ParticleSimulation.Auto,
            Rate = 30f,
            Shape = ParticleShape.Cone,
            Gravity = new Vector3(0, 0.3f, 0),
            Turbulence = 3f,                          // curl-noise swirl, units per second²
            TurbulenceFrequency = 0.8f,
            Blend = ParticleBlend.Additive,
        };
    }

    private static class Meadow
    {
        public static void Add(App app, Entity terrain, Mesh blades, Entity player, Vector3 hut)
        {
            var grass = ScatterPrototype.ForMesh(blades, new Material(new Color(98, 138, 56)) { TwoSided = true, Roughness = 0.9f }, "grass");
            grass.DrawDistance = 55f;
            grass.FadeDistance = 12f;
            grass.CastShadows = false;

            var rules = new ScatterBrushSettings { Density = 36f, SlopeMax = 32f, ScaleMin = 0.7f, ScaleMax = 1.3f, AlignToNormal = 0.5f };
            var layer = app.World.CreateEntity(new Transform3D(), new FoliageLayer(rules, new FoliagePrototype(grass))
            {
                Seed = 11,
                TileSize = 6f,
                TerrainLayer = 0,                         // only where the terrain's layer 0 (grass) is painted
                Placement = FoliagePlacement.Auto,        // GPU on SDL3, CPU elsewhere
            });
            terrain.AddChild(layer);

            player.Add(new FoliageInteractor { Radius = 0.8f });                   // grass bends away from the player
            app.World.CreateEntity(new Transform3D(hut), new FoliageExclusion(4f)); // and stays out of the hut
        }
    }
}

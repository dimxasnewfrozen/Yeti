using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Backend;
using Yeti.Client.Input;
using Yeti.Graphics;
using Yeti.UI;

namespace Yeti.Client;

/// <summary>
/// Opens the game window and drives the app from it, and sets up rendering and input. Do not add this plugin to
/// dedicated-server builds.
/// </summary>
/// <remarks>
/// <para>Adds the resources <see cref="WindowConfig"/>, <see cref="Window"/>, <see cref="Cameras"/>, <see cref="Draw"/>,
/// <see cref="Textures"/>, <see cref="Fonts"/>, <see cref="SpriteAnimations"/>, <see cref="Meshes"/>, <see cref="Models"/>,
/// <see cref="Lighting"/> (which the active scene's <see cref="SceneLook"/> can set), <see cref="TerrainRendering"/>, <see cref="RenderTargets"/>, <see cref="Shaders"/>, <see cref="RenderPipeline"/> and <see cref="Decals"/>, and the optional
/// features chosen by <see cref="WindowConfig.Features"/> (all by default): the keyboard/mouse/gamepad/touch backend
/// (<see cref="InputBackendPlugin"/>, which reads whichever backend <see cref="WindowConfig.Backend"/> picks), audio (<c>AudioPlayer</c>, <c>Sounds</c>, <c>Musics</c>), game UI
/// (<see cref="UiPlugin"/>), <see cref="Particles"/> and <see cref="Animators"/>. Leaving one out doesn't affect the rest
/// (see <see cref="ClientFeatures"/>). Tile layers spawned with Yeti.Tiled's <c>TileMaps</c> are drawn automatically.</para>
/// <para>Rendering systems are appended at startup, so they run after every system added while building: sprite
/// animation is last in <see cref="Phase.Update"/>, the camera
/// pass (2D and 3D cameras in one order, each drawing its renderables plus world-space <see cref="Draw"/>) is last in
/// <see cref="Phase.Render"/>, and
/// <see cref="Draw.Screen"/> is replayed last in <see cref="Phase.RenderUI"/>, before overlays that are also appended
/// at startup by plugins added later (such as the editor's).</para>
/// </remarks>
public sealed class ClientPlugin(WindowConfig? window = null) : IPlugin
{
    /// <summary>Creates the plugin with default window settings.</summary>
    public ClientPlugin() : this(null) { }

    /// <summary>
    /// What <see cref="Build"/> calls when <see cref="WindowConfig.Backend"/> is null (tests inject a fake probe's
    /// choice); by default <see cref="Client.DefaultBackend.Create(ILogger)"/>.
    /// </summary>
    internal Func<ILogger, ClientBackend>? DefaultBackendFactory { get; init; }

    /// <inheritdoc />
    public void Build(App app)
    {
        var config = window ?? new WindowConfig();
        ProjectPackages.BuildEarly(app);
        // The player's saved graphics settings (GraphicsSettingsPlugin, added first) shape the window and backend.
        app.Resources.TryGet<GraphicsSettingsState>(out var graphicsSettings);
        if (graphicsSettings != null) config = graphicsSettings.Prepare(config);
        var features = config.Features;
        app.Resources.Insert(config);
        // The backend's platform services (window, input, clipboard). Created now, opened by the runner.
        // An explicit backend (the game's, or the player's through the settings) is used as is and fails loudly; only the
        // default probes and falls back (native Vulkan, then SDL3, then raylib).
        var backend = config.Backend ?? (DefaultBackendFactory ?? DefaultBackend)(app.CreateLogger<ClientPlugin>());
        graphicsSettings?.Launched(config, backend.Name);
        var quality = app.Resources.GetOrInsert(() => new RenderQuality()); // quality caps the renderers read
        var platform = app.Resources.Insert(backend.CreatePlatform());
        // Key names in the player's keyboard layout, where the backend knows it (native Vulkan and SDL3), unless the game set its own.
        if (app.Resources.TryGet<Yeti.Input.InputNames>(out var inputNames)) inputNames.KeyNames ??= platform.KeyName;
        if (backend.CreateImporters() is { } importers) GpuInterop.Importers = importers; // images, fonts, models: the backend's decoders
        var win = app.Resources.Insert(new Window(config.Title ?? app.Config.Name, config.Width, config.Height));
        var assets = app.Resources.Require<AssetServer>("ClientPlugin",
            "It comes from Core's AssetsPlugin: keep DefaultPlugins.Assets in AppConfig.DefaultPlugins, or add your own AssetsPlugin through AppConfig.EarlyPlugins.");
        var textures = app.Resources.Insert(new Textures(win, assets));
        // Off until the game, the quality tier or the player turns it on.
        var streaming = app.Resources.Insert(new TextureStreaming(assets, assets.Log) { Quality = quality }); // the budget follows the tier
        streaming.ApplySwitch(Environment.GetEnvironmentVariable(TextureStreaming.Variable)); // an A/B switch
        textures.Streaming = streaming;
        app.AddSystem(Phase.First, new TextureStreamingSystem(streaming), SystemOrder.Late);
        app.AddSystem(Phase.First, new AnisotropySystem(quality, textures), SystemOrder.Late); // texture anisotropy follows the tier and the settings, live
        var fonts = app.Resources.Insert(new Fonts(win, assets));
        if (config.DefaultFont.Length > 0)
            app.OnStartup(a =>
            {
                if (!assets.Files.Exists(Path.Combine(assets.Root, config.DefaultFont))) return;
                try { fonts.Default = fonts.Load(config.DefaultFont, new FontOptions { Size = 64, Glyphs = [UnicodeRanges.Ascii, UnicodeRanges.Latin1, UnicodeRanges.Punctuation] }); }
                catch (Exception e) when (e is IOException or InvalidDataException) { a.Log.LogWarning("The default font {Path} can't be used: {Reason}", config.DefaultFont, e.Message); }
            });
        var animations = app.Resources.Insert(new SpriteAnimations());
        var batch2D = app.Resources.Insert(new Batch2D()); // 2D drawing on the device (internal)
        var batch3D = app.Resources.Insert(new Batch3D(batch2D)); // billboards, ribbons, the sky and 3D debug shapes (internal)
        var draw = app.Resources.Insert(new Draw(fonts, textures, batch2D));
        app.Resources.Insert(draw.Markup); // RichText: icons, colors and font variants for inline markup
        var targets = app.Resources.Insert(new RenderTargets(win, textures));
        var lighting = app.Resources.Insert(new Lighting());
        var shaders = app.Resources.Insert(new Shaders(win, assets, lighting));
        app.Resources.TryGet<Scenes.ActiveSceneSettings>(out var sceneSettings); // absent when the game leaves out ScenesPlugin
        var cameras = app.Resources.Insert(new Cameras(app.World, win, sceneSettings, targets));
        var meshes = app.Resources.Insert(new Meshes(win, assets));
        var models = app.Resources.Insert(new Models(win, assets) { Streaming = streaming });
        var materials = app.Resources.Insert(new Materials(assets, app.Resources.GetOrInsert(() => new DataAssets(assets, app.CreateLogger<DataAssets>()))));
        var pass = new RenderPass(textures, fonts, meshes, models, shaders, app.Time);
        var pipeline = app.Resources.Insert(new RenderPipeline(pass, app.CreateLogger<RenderPipeline>()));
        var instancing = app.Resources.Insert(new Instancing());
        // GPU-driven meshlets on the native full tier; the meshlet buffers are made as meshes upload.
        var meshlets = app.Resources.GetOrInsert(() => new MeshletRendering());
        if (Environment.GetEnvironmentVariable(MeshletRendering.StatisticsVariable) == "1") meshlets.CpuStatistics = meshlets.GpuStatistics = true; // a profiling switch
        if (Environment.GetEnvironmentVariable(MeshletRendering.EnableVariable) == "1") meshlets.Mode = MeshletRenderingMode.Auto; // an A/B switch
        GpuInterop.Meshlets = meshlets;
        var renderStats = app.Resources.Insert(new RenderStats());
        var lit = new LitShader(lighting, shaders, textures, app.Time, instancing, renderStats) { Materials = materials };
        // Level of detail, billboard impostors and scatter (dense instances).
        app.Resources.Insert(new Lods());
        var impostors = app.Resources.Insert(new Impostors());
        impostors.Renderer = new ImpostorRenderer(impostors, lighting, models, meshes, textures, app.CreateLogger<Impostors>(), assets);
        pass.SetLit(lit);
        pass.SetBatch(batch2D);
        pass.SetBatch3D(batch3D);
        var motion = app.Resources.Insert(new MotionVectors()); // the motion vectors of TAA and SSR
        lit.Motion = motion;
        var post = new PostProcessor(shaders, textures, app.Time, batch2D, lighting) { Quality = quality, Motion = motion }; // the fog fades SSAO
        var shaderLog = app.CreateLogger<Shaders>();
        shaders.Warning = message => shaderLog.LogWarning("{Message}", message);
        shaders.Unloaded = program => lit.Forget(program);
        app.Runner = new ClientRunner(config, win, draw, platform);
        if (sceneSettings != null)
            app.AddSystem(Phase.First, new SceneSettingsClientSystem(sceneSettings, win, lighting, config.ClearColor), SystemOrder.Engine + 200);
        if ((features & ClientFeatures.Input) != 0) app.AddPlugin(new InputBackendPlugin());
        if ((features & ClientFeatures.Audio) != 0) app.AddPlugin(new Yeti.Audio.AudioPlugin()); // Audio, Sounds, Musics

        // Registration order is the draw order between kinds at equal layer and order: tile layers lowest, text on top.
        // Game kinds (RenderPipeline.Add) come after these.
        var tileLayers = new TileLayerKind();
        var tileMaps = new TileMap2DKind(); // Yeti-native maps (Yeti.Tilemaps)
        List<RenderableKind> kinds = [tileLayers, tileMaps, new RectKind(), new CircleKind(), new SpriteKind()];
        List<RenderableKind3D> kinds3D = [new MeshRendererKind(), new ModelRendererKind { SkipAnimated = (features & ClientFeatures.Animation) != 0 }];
        // Heightfield terrains (Yeti.Terrains), their own kind and surface shader; settings in the TerrainRendering resource.
        var terrains = new TerrainKind { Settings = app.Resources.Insert(new TerrainRendering()) };
        kinds3D.Add(terrains);
        kinds3D.Add(new LodRendererKind());
        kinds3D.Add(new ScatterKind());
        // Procedural foliage layers, placed on the CPU or, where they opt in and the device has compute, the GPU.
        var foliageSettings = app.Resources.Insert(new FoliageSettings());
        var foliageLog = app.CreateLogger<FoliageSettings>();
        Action<string> foliageWarning = message => foliageLog.LogWarning("{Message}", message);
        var foliage = new FoliageKind3D(foliageSettings)
        {
            Quality = quality, Warning = foliageWarning,
            Gpu = new GpuFoliage(foliageSettings) { Quality = quality, Warning = foliageWarning },
        };
        kinds3D.Add(foliage);
        // Camera rigs, shake and occluder fades (PostUpdate, right after propagation), and trails.
        var rigs = app.Resources.Insert(new CameraRigs());
        var occluders = app.Resources.Insert(new CameraOccluders());
        app.AddSystem(Phase.PostUpdate, new CameraRigSystem(rigs, occluders), SystemOrder.Engine + 50);
        app.AddSystem(Phase.PostUpdate, new CameraShakeSystem(), SystemOrder.Engine + 60);
        app.AddSystem(Phase.PostUpdate, new CameraOccluderSystem(occluders, meshes, models), SystemOrder.Engine + 70);
        var trails = app.Resources.Insert(new Trails());
        var trailKind = new TrailKind3D();
        kinds3D.Add(trailKind);
        app.AddSystem(Phase.PostUpdate, new TrailSystem(trails), SystemOrder.Late + 10); // after animation posing and IK (Late)
        Particles? particles = null;
        ParticleKind3D? particles3D = null;
        GpuParticleKind3D? gpuParticles3D = null;
        GpuParticles? gpuParticles = null;
        if ((features & ClientFeatures.Particles) != 0)
        {
            particles = app.Resources.Insert(new Particles { Quality = quality });
            // GPU simulation for emitters that opt in, on devices with compute.
            var particleLog = app.CreateLogger<Particles>();
            Action<string> particleWarning = message => particleLog.LogWarning("{Message}", message);
            gpuParticles = new GpuParticles(particles.Gpu) { Quality = quality, Warning = particleWarning };
            particles.GpuSim = gpuParticles;
            particles.Warning = particleWarning;
            var particleRenderer = new ParticleRenderer();
            app.OnStartup(_ => particleRenderer.CreateLooks(textures)); // load time, before the first frame
            kinds.Add(new ParticleKind2D(particleRenderer));
            kinds3D.Add(particles3D = new ParticleKind3D(particleRenderer));
            kinds3D.Add(gpuParticles3D = new GpuParticleKind3D(particleRenderer));
            kinds3D.Add(new MeshParticleKind3D()); // ParticleEmitter.Mesh, instanced
            // Particles simulate after transforms propagate.
            app.AddSystem(Phase.PostUpdate, new ParticleSystem(particles), SystemOrder.Late);
        }
        kinds.Add(new TextKind());
        Animators? animators = null;
        if ((features & ClientFeatures.Animation) != 0)
        {
            animators = app.Resources.Insert(new Animators(models));
            trails.Animators = animators; // Trail.Bone
            var skinLog = app.CreateLogger<Animators>();
            animators.Gpu = new GpuSkinning(lit) // skinning in the vertex shader, CPU as the fallback
            {
                Motion = motion, // last frame's bones for the motion vectors, where they can be drawn
                Full = capacity => skinLog.LogWarning("The GPU skinning bone texture is full ({Capacity} bones this frame); further animated entities draw in their bind pose.", capacity),
            };
            kinds3D.Insert(2, new AnimatedModelKind());
            app.AddSystem(Phase.Update, new AnimatorSystem(animators), SystemOrder.Late); // poses after gameplay, before PostUpdate
            // IK and skinning after propagation (Engine) and network smoothing (Engine + 1): IK reads RenderMatrix.
            app.AddSystem(Phase.PostUpdate, new AnimatorSkinSystem(animators), SystemOrder.Late);
            // The bone texture and CPU-skinned vertices go up first thing in Render, before any pass.
            app.AddSystem(Phase.Render, new SkinUploadSystem(animators), SystemOrder.Engine);
            // Skeleton poses for headless readers and drivers (ragdolls), root motion moving transforms in fixed
            // steps, and animation events toggling named hitboxes (when the game adds CombatPlugin).
            var poses = app.Resources.GetOrInsert(() => new Animation.SkeletonPoses());
            poses.Source = animators;
            animators.Poses = poses;
            app.AddSystem(Phase.FixedUpdate, new Animation.RootMotionTransformSystem(), SystemOrder.BeforePhysics);
            app.AddSystem(Phase.Update, new AnimationHitboxSystem(animators, app.Resources), SystemOrder.Late + 5);
        }
        var renderer3D = new Renderer3D(lighting, lit, pipeline, kinds3D) { Quality = quality, Streaming = streaming };
        // The world wind for surfaces with a WindResponse (native Vulkan's v2 draws).
        renderer3D.Wind = app.Resources.GetOrInsert(() => new Wind());
        renderer3D.Clock = app.Time;
        // The ray-tracing scene (off by default; native Vulkan with ray queries).
        var rayTracing = app.Resources.GetOrInsert(() => new RayTracing());
        if (Environment.GetEnvironmentVariable(RayTracing.EnableVariable) == "1") rayTracing.Mode = RayTracingMode.Auto; // an A/B switch
        var rayTracingLog = app.CreateLogger<RayTracing>();
        renderer3D.RayTracing = new RayTracingScene(rayTracing)
        {
            Warning = message => rayTracingLog.LogWarning("{Message}", message),
            Report = message => rayTracingLog.LogInformation("{Message}", message),
        };
        if (RayTracing.DebugView) renderer3D.RayTracingDebug = new RayTracingDebugView { Log = rayTracingLog };
        // Ray-traced shadows, occlusion and reflections (each falls back to its screen-space or shadow-map version where it can't run).
        rayTracing.ApplyEffectsSwitch(Environment.GetEnvironmentVariable(RayTracing.EffectsVariable)); // an A/B switch
        var rayTraced = new RayTracedFrame(rayTracing, renderer3D.RayTracing) { Quality = quality, Log = rayTracingLog };
        renderer3D.RayTraced = rayTraced;
        post.RayTraced = rayTraced;
        post.HitLighting = renderer3D.ReflectionLighting;
        lit.MeshDraw.Log = rayTracingLog;
        // Variable-rate shading (off by default; native Vulkan with VK_KHR_fragment_shading_rate).
        var variableRate = app.Resources.GetOrInsert(() => new VariableRateShading());
        variableRate.ApplySwitch(Environment.GetEnvironmentVariable(VariableRateShading.EnableVariable)); // an A/B switch
        renderer3D.VariableRate = new ShadingRateImages(variableRate) { Quality = quality, Log = app.CreateLogger<VariableRateShading>() };
        // The scene's own look over those settings (SceneLook); a measurement's debug switch wins over it.
        rayTracing.Quality = quality;
        var look = app.Resources.Insert(new ActiveSceneLook(app.World, sceneSettings, lighting, renderer3D.Wind, foliageSettings, rayTracing, variableRate,
            keepRayTracing: IsSet(RayTracing.EnableVariable) || IsSet(RayTracing.EffectsVariable), keepShadingRate: IsSet(VariableRateShading.EnableVariable)));
        renderer3D.Look = look;
        if (sceneSettings != null) app.AddSystem(Phase.First, new SceneLookSystem(look), SystemOrder.Engine + 201);
        // Clustered lighting on devices with compute and storage buffers; the uniform arrays elsewhere.
        var lightingLog = app.CreateLogger<Lighting>();
        Action<string> lightingWarning = message => lightingLog.LogWarning("{Message}", message);
        renderer3D.Clusters = new ClusteredLights { Warning = lightingWarning };
        renderer3D.ClusterWarning = lightingWarning;
        // Volumetric fog on devices with compute and 3D storage textures; the distance fog elsewhere.
        var clock = app.Time;
        renderer3D.Fog = new FroxelFog { Warning = lightingWarning, Clock = () => clock.Elapsed };
        renderer3D.FogWarning = lightingWarning;
        if (particles3D != null) particles3D.Lights = renderer3D; // lit particles read the gathered lights
        if (gpuParticles3D != null) gpuParticles3D.Lights = renderer3D;
        renderer3D.ParticlesWantDepth = () => (gpuParticles?.WantsDepth ?? false) || foliage.WantsDepth; // foliage Hi-Z too
        trailKind.Lights = renderer3D;
        var renderProfiler = new RenderProfiler(app.Profiler);
        // The sky behind each camera, decals between the opaque passes, and the time of day that drives them.
        var decals = app.Resources.Insert(new Decals());
        var sky = new SkyRenderer(textures);
        var decalRenderer = new DecalRenderer(decals, lighting, lit);
        renderer3D.Sky = sky;
        var ibl = new IblRenderer(); // image-based lighting and reflection probes
        renderer3D.Ibl = ibl;
        renderer3D.Probes = app.Resources.Insert(new ReflectionProbes());
        renderer3D.Batch3D = batch3D;
        impostors.Renderer.Draws = lit.MeshDraw; // bakes through device passes
        renderer3D.Decals = decalRenderer;
        renderer3D.DecalReceivers = () => decals.ReceiverLayers;
        app.AddSystem(Phase.Update, new DecalAgingSystem(decals), SystemOrder.Late);
        app.AddSystem(Phase.Update, new TimeOfDaySystem(lighting), SystemOrder.Late + 100);
        app.AddSystem(Phase.Update, new SkyEnvironmentSystem(lighting), SystemOrder.Late + 101);
        // The engine's output passes run last in their phases. They use SystemOrder.Final and are
        // still added at startup, so they also come after any game or plugin system added at Final while building.
        app.OnStartup(a =>
        {
            a.AddSystem(Phase.Update, new SpriteAnimationSystem(animations), SystemOrder.Final);
            // The built-in shaders and the renderers need the GPU. A backend without one (the null backend for tests)
            // never runs Phase.Render, so the camera pass isn't added there.
            if (win.IsOpen)
            {
                post.Load(a.Log);
                rayTracing.Supported = RayTracedFrame.DeviceSupports(GpuInterop.HasDevice ? GpuInterop.Device : null);
                variableRate.Supported = ShadingRateImages.DeviceSupports(GpuInterop.HasDevice ? GpuInterop.Device : null);
                sky.Load(a.Log);
                ibl.Load(a.Log);
                decalRenderer.Attach(a, a.Log);
                a.AddSystem(Phase.Render, new RenderSystem(cameras, draw, kinds, renderer3D, win, config, targets, post, pipeline, renderProfiler, batch2D) { Look = look }, SystemOrder.Final);
            }
            a.AddSystem(Phase.RenderUI, new ScreenDrawSystem(draw, batch2D, win), SystemOrder.Final);
        });
        // After the startup callback above: UI draws after Draw.Screen, below editor overlays.
        if ((features & ClientFeatures.UI) != 0) app.AddPlugin(new UiPlugin());
        // Registered here, so it runs after the shutdown callbacks of plugins added later (they may still hold handles),
        // and before AssetsPlugin's (added earlier) disposes the server. The runner closes the window after all of them,
        // so every GPU asset is freed while the context still exists. AssetServer.Dispose unloads nothing.
        app.OnShutdown(_ =>
        {
            if (!win.IsOpen) return; // nothing reached the GPU (a backend without one)
            terrains.Shutdown();
            renderProfiler.Unload(); // GPU timer queries
            renderer3D.Unload();
            gpuParticles?.Unload();
            foliage.Unload();
            impostors.Renderer?.Unload();
            animators?.UnloadAll(); // before models: instances share their data
            post.Unload();
            targets.UnloadAll();
            shaders.UnloadAll();
            tileLayers.Shutdown();
            tileMaps.Shutdown();
            models.UnloadAll();
            meshes.UnloadAll();
            fonts.UnloadAll();
            textures.UnloadAll();
        });
    }

    private static bool IsSet(string variable) => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable));

    /// <summary>
    /// The default backend (<see cref="Client.DefaultBackend"/>: native Vulkan, else SDL3, else raylib, as this machine
    /// allows), logged once. A separate method that is never inlined, so an app that picks another backend never loads
    /// the default's assemblies.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ClientBackend DefaultBackend(ILogger log) => Client.DefaultBackend.Create(log);
}

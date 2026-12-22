using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Assets;
using Yeti.Atmosphere;
using Yeti.Audio;
using Yeti.Graphics;
using Yeti.Physics3D;
using Yeti.Scatter;
using Yeti.Scenes;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Wildwood.Client;

/// <summary>
/// <c>--build-world &lt;assets dir&gt;</c>: Wildwood's code tool, the one place that knows coordinates. It lays out a first
/// version of the level (the terrain with its trail and clearing, the woods, the trail's tracks, the stag's route), bakes
/// the old trees into glTF models, makes the sounds and the hoofprint and leaf textures, writes the prefabs and the data
/// assets, and exits. Everything it writes is committed; from then on the files belong to the editor, and the game finds
/// everything by component.
/// </summary>
internal static class WorldBuilder
{
    public const string HunterPrefab = "hunter.prefab.json", StagPrefab = "stag.prefab.json", ArrowPrefab = "arrow.prefab.json",
        HoofprintsPrefab = "hoofprints.prefab.json", BranchPrefab = "broken-branch.prefab.json";
    public const string TerrainPath = "wildwood.terrain", WoodsPath = "wildwood.scatter", HuntAsset = "hunt.data.json", DressingAsset = "dressing.data.json",
        HunterGraph = "hunter.animgraph.data.json", StagGraph = "stag.animgraph.data.json";
    private const string HunterModel = "models/quaternius/hunter.glb", StagModel = "models/quaternius/stag.glb",
        BowModel = "models/quaternius/bow.glb", ArrowModel = "models/quaternius/arrow.glb";

    // The layout (the tool's only): a 256 m square, a trail winding north-east to a clearing.
    private const float Size = 256f, HeightScale = 40f;
    private static readonly Vector3 Corner = new(-128f, 0f, -128f);
    private static readonly Vector2 Clearing = new(30f, 52f);
    private static readonly Vector2[] TrailControl =
        [new(-82, -84), new(-60, -58), new(-30, -70), new(-8, -48), new(-28, -20), new(-44, 8), new(-22, 30), new(4, 22), new(18, 40), Clearing];
    private const float ClearingRadius = 17f;

    public static void Build(App app, string target)
    {
        var log = app.Log;
        var assets = app.Resources.Get<AssetServer>();
        var root = assets.Root;
        var written = new List<string>();
        void Wrote(string path) => written.Add(path);
        var trail = Trail();

        // 1. Terrain: rolling ground, hills at the rim, the trail painted in dirt, the clearing flat and mossy.
        var terrain = TerrainShape(trail);
        TerrainFile.Save(terrain, Path.Combine(root, TerrainPath));
        Wrote(TerrainPath);
        float Ground(Vector2 p) => Corner.Y + terrain.SampleHeight(p.X - Corner.X, p.Y - Corner.Z);

        // 2. The texture the tool makes: the hoofprint decal (the trees and plants are scans, CREDITS.md).
        Png.Write(Path.Combine(root, "textures/hoofprint.png"), 128, 128, Hoofprint());
        Wrote("textures/hoofprint.png");

        // 3. The woods: trees, mossy rocks, stumps and logs, off the trail and out of the clearing.
        var woods = Woods(terrain, trail);
        woods.Save(Path.Combine(root, WoodsPath));
        Wrote(WoodsPath);
        log.LogInformation("build-world: terrain {X}x{Z}, {Count} woods instances", terrain.SamplesX, terrain.SamplesZ, woods.Count);

        // 4. Sounds (generated, CC0).
        Directory.CreateDirectory(Path.Combine(root, "sounds"));
        foreach (var (name, samples) in GeneratedSounds.All())
        {
            GeneratedSounds.Write(Path.Combine(root, "sounds", name), samples);
            Wrote("sounds/" + name);
        }

        // 5. Data assets: the hunt's tuning, the forest's dressing, the animation graphs.
        var data = app.Resources.Get<DataAssets>();
        DataAsset<T> Asset<T>(string path, string type, T value)
        {
            File.WriteAllText(Path.Combine(root, path), $"{{ \"type\": \"{type}\", \"version\": 1, \"data\": {{}} }}");
            var handle = data.LoadNow<T>(path);
            data.Set(handle, value);
            data.Save(handle);
            Wrote(path);
            return handle;
        }
        var tuning = Asset(HuntAsset, "wildwood.hunt-tuning", new HuntTuning());
        var dressing = Asset(DressingAsset, "wildwood.forest-dressing", Dressing());
        File.WriteAllText(Path.Combine(root, HunterGraph), HunterGraphJson);
        File.WriteAllText(Path.Combine(root, StagGraph), StagGraphJson);
        Wrote(HunterGraph);
        Wrote(StagGraph);

        // 6. Prefabs, each saved from entities built here, then deleted.
        var world = app.World;
        var scenes = app.Resources.Get<Scenes>();
        var models = app.Resources.Get<Models>();
        void Save(string path, Entity prefabRoot)
        {
            scenes.Save(world, Path.Combine(root, path), [prefabRoot]);
            prefabRoot.DeleteTree();
            Wrote(path);
        }
        Save(HunterPrefab, Hunter(app, tuning));
        Save(StagPrefab, Stag(app));
        Save(ArrowPrefab, world.CreateEntity(new Transform3D(), new ModelRenderer(models.Load(ArrowModel)), new Arrow(), new Name("Arrow")));
        Save(HoofprintsPrefab, Hoofprints(app));
        Save(BranchPrefab, world.CreateEntity(new Transform3D(Vector3.Zero, Quaternion.Identity, new Vector3(1.2f)),
            new ModelRenderer(models.Load("models/dry_branches_medium_01/dry_branches_medium_01.gltf")), new Name("Broken branch")));

        // 7. The level.
        var roots = new List<Entity>();
        var sun = world.CreateEntity(new Transform3D(new Vector3(0, 40, 0)), new DirectionalLight(new Color(255, 240, 214), 1f, castShadows: true), new Name("Sun"));
        roots.Add(sun);
        roots.Add(world.CreateEntity(new TimeOfDay(8.25f) { Sun = sun }, new Name("Clock")));
        roots.Add(world.CreateEntity(new ForestLook
        {
            Mist = new VolumetricFog
            {
                // Clear air: a thin mist low down, so the sun's shafts show without a veil over the woods (B1c).
                Mode = VolumetricFogMode.On, Distance = 140f, BaseHeight = 2f, HeightFalloff = 0.12f, Density = 0.0025f,
                Albedo = new Color(236, 240, 232), Anisotropy = 0.8f, DirectIntensity = 0.45f, NoiseScale = 0.07f, NoiseStrength = 0.4f,
                Wind = new Vector3(0.5f, 0.04f, 0.3f), Shadows = true,
            },
            HazeColor = new Color(168, 188, 208), HazeStart = 140f, HazeEnd = 700f, // aerial perspective only far off
            Shadows = new ShadowSettings { Enabled = true, Distance = 60f, Cascades = 3, Resolution = 2048, Strength = 1f, Softness = 2, CascadeSplitLambda = 0.75f, CascadeBlend = 0.1f, DepthBias = 0.0005f, NormalBias = 0.02f },
            ContactShadows = new ContactShadows { Steps = 8 }, // no visible difference from 12 in the ferns
            TerrainLodDistance = 3f,
        }, new Name("Look")));
        var camera = world.CreateEntity(new Transform3D(new Vector3(-80, 8, -100)), new Camera3D { Far = 700f, FieldOfView = 55f },
            new Sky
            {
                Mode = SkyMode.Panorama, Panorama = app.Resources.Get<Textures>().Load("textures/kloofendal_28d_misty_2k.png"),
                Rotation = -35.6f, Exposure = 0.85f, SunSize = 2.4f, SunGlow = 0.7f, FollowTimeOfDay = true, // the HDRI's sun (28.7°, u 0.6) on the clock's
            },
            new PostProcess
            {
                TemporalAntiAliasing = new TemporalAntiAliasing { Enabled = true },
                AmbientOcclusion = new AmbientOcclusion { Enabled = true, Radius = 0.9f, Intensity = 1.2f },
                AutoExposure = new AutoExposure { Enabled = true, MinEv = -1.5f, MaxEv = 3f, SpeedUp = 1.2f, SpeedDown = 0.8f, Metering = MeteringMode.CentreWeighted },
                Bloom = new Bloom { Enabled = true, EnergyConserving = true, Threshold = 1.2f, Intensity = 0.04f, Radius = 1.1f }, // only what is bright
                ToneMapping = new ToneMapping { Mode = ToneMapper.AcesFitted }, // deeper shade and clearer sunlit colour than AgX's flat curve
                ColorGrading = new ColorGrading { Enabled = true, Contrast = 1.05f, Saturation = 1.05f, Vignette = 0.2f },
            },
            new HuntCamera
            {
                Distance = 4.2f, TargetHeight = 1.6f, Shoulder = 0.35f, AimDistance = 2.1f, AimTargetHeight = 1.6f, AimShoulder = 0.6f,
                FieldOfView = 55f, AimFieldOfView = 38f, MouseSensitivity = 0.18f, LookUp = 50f, LookDown = 60f, EndDistance = 4.5f, EndOrbitSpeed = 9f,
            },
            new Name("Camera"));
        roots.Add(camera);
        roots.Add(world.CreateEntity(new Transform3D(Corner), new Terrain(TerrainAsset.LoadNow(assets, TerrainPath)), new Name("Terrain")));
        var colliders = new ScatterColliders(ScatterAsset.LoadNow(assets, WoodsPath),
            Collider3D.Capsule(0.55f, 9f, new Vector3(0, 4.5f, 0)) with { Category = HuntPlugin.TreeCategory },
            Collider3D.Capsule(0.55f, 9f, new Vector3(0, 4.5f, 0)) with { Category = HuntPlugin.TreeCategory },
            Collider3D.Capsule(0.55f, 9f, new Vector3(0, 4.5f, 0)) with { Category = HuntPlugin.TreeCategory },
            Collider3D.Box(new Vector3(8.5f, 1.6f, 5.5f), new Vector3(0, 0.3f, -0.3f)) with { Category = HuntPlugin.TreeCategory },
            Collider3D.Capsule(0.7f, 0.8f, new Vector3(0, 0.4f, 0)) with { Category = HuntPlugin.TreeCategory },
            Collider3D.Box(new Vector3(3f, 0.6f, 0.5f), new Vector3(0, 0.2f, 0)) with { Category = HuntPlugin.TreeCategory })
        { Radius = 45f };
        roots.Add(world.CreateEntity(new Transform3D(), colliders, new Dressing { Set = dressing }, new Name("Woods")));
        var sounds = app.Resources.Get<Sounds>();
        roots.Add(world.CreateEntity(new Transform3D(new Vector3(0, 20, 0)), new AmbienceZone
        {
            Size = new Vector3(Size, 120f, Size),
            BlendDistance = 20f,
            Loop = sounds.Load("sounds/forest-wind.wav"),
            Volume = 0.4f,
            Sprinkles = AmbienceSounds.Of(sounds.Load("sounds/bird-a.wav"), sounds.Load("sounds/bird-b.wav"), sounds.Load("sounds/bird-c.wav")),
            SprinkleMinInterval = 1.5f,
            SprinkleMaxInterval = 5f,
            Seed = 77,
        }, new Name("Forest ambience")));

        // The trail: points every 5 m (the autopilot follows them) that keep ferns and shrubs off it (exclusion group 1); the
        // clearing is kept clear too, so its grass shows.
        var trailParent = world.CreateEntity(new Transform3D(), new Name("Trail"));
        roots.Add(trailParent);
        var order = 0;
        for (var d = 0f; d < trail.Length; d += 5f)
        {
            var p = trail.At(d);
            trailParent.AddChild(world.CreateEntity(new Transform3D(new Vector3(p.X, Ground(p), p.Y)), new FoliageExclusion(2.6f) { Mask = 1u << 1 },
                new TrailPoint { Order = order++ }, new Name("Trail point")));
        }
        trailParent.AddChild(world.CreateEntity(new Transform3D(new Vector3(Clearing.X, Ground(Clearing), Clearing.Y)),
            new FoliageExclusion(ClearingRadius - 3f) { Mask = 1u << 1 }, new Name("Clearing clear")));
        // Morning mist pooled in the clearing.
        for (var i = 0; i < 3; i++)
        {
            var p = Clearing + new Vector2(MathF.Cos(i * 2.1f), MathF.Sin(i * 2.1f)) * 6f;
            trailParent.AddChild(world.CreateEntity(new Transform3D(new Vector3(p.X, Ground(p) + 0.8f, p.Y)) { Scale = new Vector3(16f, 3f, 14f) },
                new FogVolume { Shape = FogVolumeShape.Sphere, Density = 0.0015f, EdgeFalloff = 0.8f, Albedo = new Color(236, 240, 236) }, new Name("Clearing mist")));
        }

        // The stag's route: a loop of grazing stops on the far side of the clearing.
        var route = world.CreateEntity(new Transform3D(), new Name("Stag route"));
        roots.Add(route);
        var stops = new Entity[4];
        for (var i = 0; i < stops.Length; i++)
        {
            var a = 0.6f + i * 0.55f;
            var p = Clearing + new Vector2(MathF.Cos(a), MathF.Sin(a)) * 8f;
            stops[i] = world.CreateEntity(new Transform3D(new Vector3(p.X, Ground(p), p.Y)), new Name($"Stop {i + 1}"));
            route.AddChild(stops[i]);
        }
        for (var i = 0; i < stops.Length; i++)
            stops[i].Add(new RoutePoint { Next = stops[(i + 1) % stops.Length], Wait = 7f + 3f * (i % 2), Graze = i != 2 });

        Entity Place(string prefab, string name, Vector2 at, float yaw)
        {
            var instance = scenes.Spawn(scenes.Load(prefab), world, default, SpawnOptions.Linked);
            instance.Get<Transform3D>() = new Transform3D(new Vector3(at.X, Ground(at), at.Y), Quaternion.CreateFromYawPitchRoll(yaw, 0, 0));
            instance.Add(new Name(name));
            roots.Add(instance);
            return instance;
        }
        var start = trail.At(0f);
        var ahead = trail.At(6f) - start;
        Place(HunterPrefab, "Hunter", start, MathF.Atan2(ahead.X, ahead.Y));
        var stagAt = stops[0].Get<Transform3D>().Position;
        Place(StagPrefab, "Stag", new Vector2(stagAt.X, stagAt.Z), 2.5f).Add(new CreatureRoute { Start = stops[1] });

        // The tracks along the trail, in order: the link root carries each one's order and hint.
        var tracks = new (float Along, TrackKind Kind, string Hint)[]
        {
            (0.10f, TrackKind.Hoofprints, "Hoofprints in the soft ground, heading north-east. Fresh."),
            (0.27f, TrackKind.BrokenBranch, "A branch snapped at shoulder height. Something tall pushed through here."),
            (0.45f, TrackKind.Hoofprints, "The prints are closer together. It was walking, unhurried."),
            (0.60f, TrackKind.Call, "A deep call, somewhere ahead. Close now."),
            (0.76f, TrackKind.BrokenBranch, "Bark scraped from a sapling. Antlers did that."),
        };
        for (var i = 0; i < tracks.Length; i++)
        {
            var (along, kind, hint) = tracks[i];
            var d = along * trail.Length;
            var p = trail.At(d);
            var dir = trail.At(d + 1f) - p;
            var side = new Vector2(dir.Y, -dir.X) * (kind == TrackKind.BrokenBranch ? 1.6f : 0f);
            var track = new Track { Order = i + 1, Kind = kind, Radius = 4.5f, Hint = hint };
            if (kind == TrackKind.Call)
            {
                var call = world.CreateEntity(new Transform3D(new Vector3(p.X, Ground(p), p.Y)), track, new Name($"Track {i + 1}: call"));
                roots.Add(call);
                continue;
            }
            Place(kind == TrackKind.Hoofprints ? HoofprintsPrefab : BranchPrefab, $"Track {i + 1}: {kind}", p + side, MathF.Atan2(dir.X, dir.Y)).Add(track);
        }
        var edge = trail.At(trail.Length - ClearingRadius + 3f);
        roots.Add(world.CreateEntity(new Transform3D(new Vector3(edge.X, Ground(edge), edge.Y)),
            new Track { Order = tracks.Length + 1, Kind = TrackKind.Clearing, Radius = 5f, Hint = "The clearing. Walk now, and keep downwind." }, new Name("Track 6: the clearing")));

        scenes.Save(world, Path.Combine(root, HuntPlugin.MainScene), System.Runtime.InteropServices.CollectionsMarshal.AsSpan(roots));
        Wrote(HuntPlugin.MainScene);
        foreach (var e in roots) e.DeleteTree();

        foreach (var path in written)
        {
            var to = Path.Combine(target, path);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(Path.Combine(root, path), to, overwrite: true);
        }
        log.LogInformation("build-world: wrote {Count} files to {Target}", written.Count, Path.GetFullPath(target));
    }

    // ---------------------------------------------------------------- prefabs

    private static Entity Hunter(App app, DataAsset<HuntTuning> tuning)
    {
        var models = app.Resources.Get<Models>();
        var data = app.Resources.Get<DataAssets>();
        var e = app.World.CreateEntity(new Transform3D(), new Name("Hunter"),
            CharacterController3D.Capsule(0.35f, 1.8f) with { Offset = new Vector3(0, 0.9f, 0), Category = HuntPlugin.CharacterCategory },
            new Hunter { Tuning = tuning }, new HunterInput(), new Yeti.Animation.AnimationParameters());
        e.Add(new ModelRenderer(models.Load(HunterModel)));
        e.Add(new Animator(models.LoadAnimations(HunterModel)) { CrossFade = 0.2f });
        e.Add(new AnimationGraphPlayer(data.Load<AnimationGraph>(HunterGraph)));
        e.Add(new FoliageInteractor { Radius = 0.7f, Strength = 0.5f });
        e.AddTag<ScatterFocus>();
        e.EnableInterpolation();
        var bow = app.World.CreateEntity(new Transform3D(Vector3.Zero, Quaternion.Identity, new Vector3(0.75f)), new Name("Bow"),
            new ModelRenderer(models.Load(BowModel)), new HeldItem { Bone = "Wrist.R", Offset = new Vector3(0f, 0.08f, 0f), Rotation = new Vector3(0f, 0f, 90f) });
        e.AddChild(bow);
        return e;
    }

    private static Entity Stag(App app)
    {
        var models = app.Resources.Get<Models>();
        var e = app.World.CreateEntity(new Transform3D(Vector3.Zero, Quaternion.Identity, new Vector3(0.55f)), new Name("Stag"),
            new Creature
            {
                WalkSpeed = 1.1f, GallopSpeed = 7.5f, TurnRate = 3f, HearingDistance = 26f, NoticeDistance = 9f, AlertSeconds = 2.5f, FleeSeconds = 6f,
                BodyHeight = 1.4f, BodyLength = 2f, BodyRadius = 0.6f,
            },
            new Health { Current = 100f, Max = 100f }, new Yeti.Animation.AnimationParameters());
        e.Add(new ModelRenderer(models.Load(StagModel)));
        e.Add(new Animator(models.LoadAnimations(StagModel)) { CrossFade = 0.3f });
        e.Add(new AnimationGraphPlayer(app.Resources.Get<DataAssets>().Load<AnimationGraph>(StagGraph)));
        e.Add(new FoliageInteractor { Radius = 1f, Strength = 0.6f });
        e.EnableInterpolation();
        return e;
    }

    private static Entity Hoofprints(App app)
    {
        var print = app.Resources.Get<Textures>().Load("textures/hoofprint.png");
        var root = app.World.CreateEntity(new Transform3D(), new Name("Hoofprints"));
        for (var i = 0; i < 6; i++)
        {
            var side = (i % 2 == 0 ? -0.18f : 0.18f);
            var decal = app.World.CreateEntity(new Transform3D(new Vector3(side, 0.3f, -1.5f + i * 0.62f), Quaternion.CreateFromYawPitchRoll(side * 0.6f, 0, 0), new Vector3(0.16f, 0.8f, 0.2f)),
                new Decal(print) { Tint = new Color(70, 52, 38) }, new Name($"Print {i + 1}"));
            root.AddChild(decal);
        }
        return root;
    }

    private static ForestDressing Dressing() => new()
    {
        Woods =
        [
            Tree("models/trees/fir/fir.gltf", 19f),
            Tree("models/trees/pine/pine.gltf", 20f),
            Tree("models/trees/broadleaf/broadleaf.gltf", 12f),
            new WoodsKind { Model = "models/rock_moss_set_01/rock_moss_set_01.gltf", DrawDistance = 140f, FadeDistance = 20f, CastShadows = true },
            new WoodsKind { Model = "models/tree_stump_01/tree_stump_01.gltf", DrawDistance = 90f, FadeDistance = 15f, CastShadows = true },
            new WoodsKind { Model = "models/dead_tree_trunk/dead_tree_trunk.gltf", DrawDistance = 90f, FadeDistance = 15f, CastShadows = true },
        ],
        Undergrowth =
        [
            new UndergrowthKind
            {
                Name = "Ferns", Model = "models/plants/fern.gltf", Seed = 3, DrawDistance = 32f, FadeDistance = 8f, TileSize = 8f, TerrainLayer = -1, ExclusionGroup = 1,
                Rules = new ScatterBrushSettings { Density = 0.18f, SlopeMax = 35f, ScaleMin = 1.4f, ScaleMax = 2.6f, RandomYaw = 360f, AlignToNormal = 0.6f, Offset = -0.05f },
                Stiffness = 3f, RootOcclusion = 0.4f, Translucency = 0.8f, Thickness = 0.2f, Wind = new WindResponse(0f, 0.03f, 0.012f),
            },
            new UndergrowthKind
            {
                Name = "Shrubs", Model = "models/plants/shrub.gltf", Seed = 5, DrawDistance = 45f, FadeDistance = 12f, TileSize = 12f, TerrainLayer = -1, ExclusionGroup = 1,
                Rules = new ScatterBrushSettings { Density = 0.035f, SlopeMax = 30f, ScaleMin = 3.5f, ScaleMax = 6f, RandomYaw = 360f, AlignToNormal = 0.3f },
                CastShadows = true, ShadowDistance = 25f, Stiffness = 6f, RootOcclusion = 0.3f, Translucency = 0.7f, Thickness = 0.3f, Wind = new WindResponse(0f, 0.05f, 0.015f),
            },
            new UndergrowthKind
            {
                Name = "Clearing grass", Model = null, Seed = 9, DrawDistance = 35f, FadeDistance = 10f, TileSize = 6f, TerrainLayer = 1, ExclusionGroup = 0,
                AreaMin = new Vector2(-90f), AreaSize = new Vector2(180f), // the woods, not the rim hills (whose grass is the same layer)
                Rules = new ScatterBrushSettings { Density = 20f, SlopeMax = 32f, ScaleMin = 0.8f, ScaleMax = 1.5f, RandomYaw = 360f, AlignToNormal = 0.5f },
                Stiffness = 1f, BladeWidth = 0.02f, RootOcclusion = 0.6f, Tint = new Color(104, 128, 58), Translucency = 0.8f, Thickness = 0.1f,
            },
            WoodsGrass(),
            Sapling("Fir saplings", "models/trees/fir/sapling_fir.gltf", 13, 0.016f),
            Sapling("Pine saplings", "models/trees/pine/sapling_pine.gltf", 17, 0.01f),
        ],
    };

    /// <summary>A layer of scanned grass clumps (a plant file) anywhere in the woods.</summary>
    private static UndergrowthKind WoodsGrass() => new()
    {
        Name = "Woods grass", Model = "models/plants/grass.gltf", Seed = 11, DrawDistance = 35f, FadeDistance = 8f, TileSize = 8f, TerrainLayer = -1, ExclusionGroup = 1,
        Rules = new ScatterBrushSettings { Density = 0.25f, SlopeMax = 32f, ScaleMin = 1f, ScaleMax = 2f, RandomYaw = 360f, AlignToNormal = 0.5f },
        Stiffness = 1f, RootOcclusion = 0.6f, Translucency = 0.9f, Thickness = 0.1f, Wind = new WindResponse(0f, 0.02f, 0.01f),
    };

    /// <summary>Young firs and pines (plant files, 3 to 5 m) between the trees: the woods at eye level, with levels of detail.</summary>
    private static UndergrowthKind Sapling(string name, string model, uint seed, float density) => new()
    {
        Name = name, Model = model, Seed = seed, DrawDistance = 60f, FadeDistance = 12f, TileSize = 12f, TerrainLayer = -1, ExclusionGroup = 1,
        Rules = new ScatterBrushSettings { Density = density, SlopeMax = 30f, ScaleMin = 2.2f, ScaleMax = 4f, RandomYaw = 360f, AlignToNormal = 0.1f, Offset = -0.05f },
        DetailDistance = 7f, MidDistance = 20f, BendHeight = 1.3f, CastShadows = true, ShadowDistance = 25f, Stiffness = 5f, RootOcclusion = 0.3f, Translucency = 0.8f, Thickness = 0.3f,
        Wind = new WindResponse(0f, 0.04f, 0.012f),
    };

    /// <summary>A scanned tree (a plant file): full detail near, a lighter level, then an impostor; sunlit leaves, wind.</summary>
    private static WoodsKind Tree(string model, float height) => new()
    {
        Model = model, Plant = true, DetailDistance = 14f, MidDistance = 32f, FarDistance = 65f, Impostor = true, DrawDistance = 260f, FadeDistance = 30f,
        CastShadows = true, Translucency = 1.2f, Thickness = 0.25f, TranslucencyColor = new Color(255, 240, 170),
        Wind = new WindResponse(0.18f, 0.1f, 0.025f) { Height = height },
    };

    // ---------------------------------------------------------------- terrain and woods

    /// <summary>A polyline through the trail's control points (Catmull-Rom), measured along its length.</summary>
    private sealed class TrailPath(Vector2[] points, float[] at)
    {
        public float Length => at[^1];

        public Vector2 At(float distance)
        {
            distance = Math.Clamp(distance, 0f, Length);
            var i = Array.BinarySearch(at, distance);
            if (i >= 0) return points[i];
            i = ~i;
            if (i <= 0) return points[0];
            var t = (distance - at[i - 1]) / (at[i] - at[i - 1]);
            return Vector2.Lerp(points[i - 1], points[i], t);
        }

        public float Distance(Vector2 p)
        {
            var best = float.MaxValue;
            for (var i = 1; i < points.Length; i++)
            {
                var a = points[i - 1];
                var ab = points[i] - a;
                var t = Math.Clamp(Vector2.Dot(p - a, ab) / ab.LengthSquared(), 0f, 1f);
                best = MathF.Min(best, Vector2.Distance(p, a + ab * t));
            }
            return best;
        }
    }

    private static TrailPath Trail()
    {
        var c = TrailControl;
        var points = new List<Vector2>();
        for (var i = 0; i < c.Length - 1; i++)
        {
            Vector2 p0 = c[Math.Max(0, i - 1)], p1 = c[i], p2 = c[i + 1], p3 = c[Math.Min(c.Length - 1, i + 2)];
            for (var s = 0; s < 12; s++)
            {
                float t = s / 12f, t2 = t * t, t3 = t2 * t;
                points.Add(0.5f * (2f * p1 + (-p0 + p2) * t + (2f * p0 - 5f * p1 + 4f * p2 - p3) * t2 + (-p0 + 3f * p1 - 3f * p2 + p3) * t3));
            }
        }
        points.Add(c[^1]);
        var at = new float[points.Count];
        for (var i = 1; i < at.Length; i++) at[i] = at[i - 1] + Vector2.Distance(points[i - 1], points[i]);
        return new TrailPath([.. points], at);
    }

    private static float Smooth(float edge0, float edge1, float x)
    {
        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float BaseHeight(Vector2 p) =>
        8f + 2.6f * MathF.Sin(p.X * 0.031f + 1.3f) * MathF.Cos(p.Y * 0.027f) + 1.4f * MathF.Sin((p.X + p.Y) * 0.053f) + 0.6f * MathF.Sin(p.X * 0.11f) * MathF.Sin(p.Y * 0.13f);

    private static TerrainData TerrainShape(TrailPath trail)
    {
        var data = new TerrainData(257, 257, new Vector2(Size), HeightScale)
        {
            Layers =
            [
                new TerrainLayer("textures/forest_leaves_04_diff_2k.png", 3f) { NormalMap = "textures/forest_leaves_04_nor_gl_1k.png", Tint = new Color(150, 148, 124) },
                new TerrainLayer("textures/forrest_ground_01_diff_1k.png", 4f) { NormalMap = "textures/forrest_ground_01_nor_gl_1k.png", Tint = new Color(88, 132, 52) },
                new TerrainLayer("textures/dirt_floor_diff_1k.png", 3f) { NormalMap = "textures/dirt_floor_nor_gl_1k.png" },
                new TerrainLayer("textures/mossy_rock_diff_1k.png", 6f) { NormalMap = "textures/mossy_rock_nor_gl_1k.png", Triplanar = true, Tint = new Color(150, 158, 128) },
            ],
            BlendSharpness = 0.25f,
        };
        var clearingHeight = BaseHeight(Clearing);
        for (var z = 0; z < data.SamplesZ; z++)
            for (var x = 0; x < data.SamplesX; x++)
            {
                var p = new Vector2(Corner.X + x * data.CellSize.X, Corner.Z + z * data.CellSize.Y);
                var h = BaseHeight(p);
                var rim = MathF.Max(MathF.Abs(p.X), MathF.Abs(p.Y));
                h += 16f * Smooth(92f, 128f, rim);
                h -= 0.25f * Smooth(2.5f, 0.5f, trail.Distance(p)); // the trail is worn a little into the ground
                h = float.Lerp(h, clearingHeight, Smooth(ClearingRadius + 10f, ClearingRadius - 2f, Vector2.Distance(p, Clearing)));
                data.SetHeight(x, z, h);
                // Splat: the trail's dirt, the clearing's moss and stone (grass grows on it), leaf litter elsewhere with mossy patches.
                var dirt = Smooth(2.4f, 0.9f, trail.Distance(p));
                var moss = MathF.Max(Smooth(ClearingRadius + 2f, ClearingRadius - 4f, Vector2.Distance(p, Clearing)),
                    0.5f * Smooth(0.55f, 0.95f, 0.5f + 0.5f * MathF.Sin(p.X * 0.07f + 2f) * MathF.Cos(p.Y * 0.06f)));
                moss *= 1f - dirt;
                var leaves = MathF.Max(0f, 1f - dirt - moss);
                // Beyond the woods: the rim hills, with a wavy edge (split into grass, litter and rock below).
                var far = Smooth(84f, 104f, rim + 6f * MathF.Sin(p.X * 0.05f) * MathF.Cos(p.Y * 0.045f));
                data.SetWeight(x, z, 0, (byte)(255 * leaves * (1f - far)));
                data.SetWeight(x, z, 1, (byte)(255 * moss * (1f - far)));
                data.SetWeight(x, z, 2, (byte)(255 * dirt * (1f - far)));
                data.SetWeight(x, z, 3, (byte)(255 * far));
            }
        // The rim hills: grass with patches of litter, mossy rock on the steeper slopes (needs the finished heights).
        for (var z = 0; z < data.SamplesZ; z++)
            for (var x = 0; x < data.SamplesX; x++)
            {
                var far = data.GetWeight(x, z, 3) / 255f;
                if (far <= 0f) continue;
                var p = new Vector2(Corner.X + x * data.CellSize.X, Corner.Z + z * data.CellSize.Y);
                var (litter, grass, rock) = HillLayers(p, 1f - data.GridNormal(x, z).Y);
                data.SetWeight(x, z, 0, Weight(data.GetWeight(x, z, 0) / 255f + far * litter));
                data.SetWeight(x, z, 1, Weight(data.GetWeight(x, z, 1) / 255f + far * grass));
                data.SetWeight(x, z, 3, Weight(far * rock));
            }
        data.MarkHeightsChanged();
        data.MarkSplatChanged();
        return data;
    }

    private static byte Weight(float w) => (byte)Math.Clamp(MathF.Round(255 * w), 0f, 255f);

    /// <summary>A rim hill's ground at <paramref name="p"/>: shares of leaf litter, grass and rock (by slope, 1 - normal.y).</summary>
    private static (float Litter, float Grass, float Rock) HillLayers(Vector2 p, float slope)
    {
        var n = 0.5f * MathF.Sin(p.X * 0.13f + 0.7f) * MathF.Cos(p.Y * 0.11f - 1.1f) + 0.5f * MathF.Sin((p.X - p.Y) * 0.071f + 2.3f);
        var rock = Smooth(0.2f + 0.06f * n, 0.32f + 0.06f * n, slope); // the steeper slopes, with a ragged edge
        var litter = 0.4f * Smooth(0.35f, 0.75f, 0.5f + 0.5f * MathF.Sin(p.X * 0.045f - 0.4f) * MathF.Sin(p.Y * 0.052f + 0.8f));
        return ((1f - rock) * litter, (1f - rock) * (1f - litter), rock);
    }

    private static ScatterData Woods(TerrainData terrain, TrailPath trail)
    {
        var data = new ScatterData(32f);
        var random = new Random(4242);
        const float cell = 6.5f;
        for (var cz = -Size / 2 + 3; cz < Size / 2 - 3; cz += cell)
            for (var cx = -Size / 2 + 3; cx < Size / 2 - 3; cx += cell)
            {
                var p = new Vector2(cx + random.NextSingle() * cell, cz + random.NextSingle() * cell);
                var onTrail = trail.Distance(p);
                var fromClearing = Vector2.Distance(p, Clearing);
                var roll = random.NextSingle();
                int prototype;
                float scale, sink;
                if (roll < 0.06f && onTrail > 6f && fromClearing > ClearingRadius + 4f) (prototype, scale, sink) = (3, 0.6f + 0.4f * random.NextSingle(), 0.25f);
                else if (roll < 0.10f && onTrail > 3f && fromClearing > ClearingRadius) (prototype, scale, sink) = (4, 0.9f + 0.4f * random.NextSingle(), 0.05f);
                else if (roll < 0.13f && onTrail > 5f && fromClearing > ClearingRadius + 2f) (prototype, scale, sink) = (5, 1.4f + 0.5f * random.NextSingle(), 0.05f);
                else if (roll < 0.88f && onTrail > 4f && fromClearing > ClearingRadius + 3f) (prototype, scale, sink) = (random.Next(3), 0.85f + 0.4f * random.NextSingle(), 0.15f);
                else continue;
                var y = Corner.Y + terrain.SampleHeight(p.X - Corner.X, p.Y - Corner.Z) - sink;
                var rotation = Quaternion.CreateFromYawPitchRoll(random.NextSingle() * MathF.Tau, 0, 0);
                data.Add(new ScatterInstance(new Vector3(p.X, y, p.Y), rotation, scale, prototype));
            }
        return data;
    }

    // ---------------------------------------------------------------- generated textures

    /// <summary>A cloven hoofprint (128²): two dark crescents with soft edges, on transparent ground.</summary>
    private static byte[] Hoofprint()
    {
        const int n = 128;
        var rgba = new byte[n * n * 4];
        for (var y = 0; y < n; y++)
            for (var x = 0; x < n; x++)
            {
                var a = 0f;
                foreach (var side in (float[])[-1f, 1f])
                {
                    // Each half: a teardrop, rounder at the heel (bottom), pointed at the toe.
                    var u = (x - (64f + side * 17f)) / 16f;
                    var v = (y - 66f) / 46f;
                    var width = 1f - 0.55f * MathF.Max(0f, -v);
                    var d = MathF.Sqrt(u * u / (width * width) + v * v);
                    a = MathF.Max(a, Smooth(1f, 0.75f, d));
                }
                Put(rgba, n, x, y, 40, 30, 22, (byte)(230 * a));
            }
        return rgba;
    }

    private static void Put(byte[] rgba, int width, int x, int y, byte r, byte g, byte b, byte a)
    {
        var i = (y * width + x) * 4;
        (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]) = (r, g, b, a);
    }

    // ---------------------------------------------------------------- animation graphs

    private const string HunterGraphJson = """
        {
          "type": "yeti.animation-graph",
          "version": 1,
          "data": {
            "Layers": [
              {
                "Name": "Base",
                "Entry": "Locomotion",
                "States": [
                  { "Name": "Locomotion", "Tree": "Move" },
                  { "Name": "Aim", "Clip": "CharacterArmature|Idle_Gun_Pointing" },
                  { "Name": "Loose", "Clip": "CharacterArmature|Gun_Shoot", "Loop": false }
                ],
                "Transitions": [
                  { "From": "*", "To": "Loose", "Conditions": [ { "Parameter": "shoot", "Op": "True" } ], "Duration": 0.05 },
                  { "From": "Loose", "To": "Aim", "Conditions": [ { "Parameter": "aim", "Op": "True" } ], "ExitTime": 0.7, "Duration": 0.15 },
                  { "From": "Loose", "To": "Locomotion", "ExitTime": 0.9, "Duration": 0.2 },
                  { "From": "Locomotion", "To": "Aim", "Conditions": [ { "Parameter": "aim", "Op": "True" } ], "Duration": 0.15 },
                  { "From": "Aim", "To": "Locomotion", "Conditions": [ { "Parameter": "aim", "Op": "False" } ], "Duration": 0.2 }
                ]
              }
            ],
            "BlendTrees": [
              {
                "Name": "Move",
                "Kind": "Simple1D",
                "ParameterX": "speed",
                "Children": [
                  { "Clip": "CharacterArmature|Idle", "Threshold": 0 },
                  { "Clip": "CharacterArmature|Walk", "Threshold": 1.7 },
                  { "Clip": "CharacterArmature|Run", "Threshold": 4.2 }
                ]
              }
            ]
          }
        }
        """;

    private const string StagGraphJson = """
        {
          "type": "yeti.animation-graph",
          "version": 1,
          "data": {
            "Layers": [
              {
                "Name": "Base",
                "Entry": "Locomotion",
                "States": [
                  { "Name": "Locomotion", "Tree": "Move" },
                  { "Name": "Graze", "Clip": "AnimalArmature|Eating" },
                  { "Name": "Alert", "Clip": "AnimalArmature|Idle_2" },
                  { "Name": "Down", "Clip": "AnimalArmature|Death", "Loop": false }
                ],
                "Transitions": [
                  { "From": "*", "To": "Down", "Conditions": [ { "Parameter": "down", "Op": "True" } ], "Duration": 0.15 },
                  { "From": "Locomotion", "To": "Alert", "Conditions": [ { "Parameter": "alert", "Op": "True" } ], "Duration": 0.25 },
                  { "From": "Graze", "To": "Alert", "Conditions": [ { "Parameter": "alert", "Op": "True" } ], "Duration": 0.25 },
                  { "From": "Alert", "To": "Locomotion", "Conditions": [ { "Parameter": "alert", "Op": "False" } ], "Duration": 0.3 },
                  { "From": "Locomotion", "To": "Graze", "Conditions": [ { "Parameter": "graze", "Op": "True" } ], "Duration": 0.5 },
                  { "From": "Graze", "To": "Locomotion", "Conditions": [ { "Parameter": "graze", "Op": "False" } ], "Duration": 0.5 }
                ]
              }
            ],
            "BlendTrees": [
              {
                "Name": "Move",
                "Kind": "Simple1D",
                "ParameterX": "speed",
                "Children": [
                  { "Clip": "AnimalArmature|Idle", "Threshold": 0 },
                  { "Clip": "AnimalArmature|Walk", "Threshold": 1.1 },
                  { "Clip": "AnimalArmature|Gallop", "Threshold": 7.5 }
                ]
              }
            ]
          }
        }
        """;
}

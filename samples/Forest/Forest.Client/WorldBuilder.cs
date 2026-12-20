using System.Numerics;
using Forest;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.AI;
using Yeti.Animation;
using Yeti.Assets;
using Yeti.Atmosphere;
using Yeti.Audio;
using Yeti.Combat;
using Yeti.Graphics;
using Yeti.Interaction;
using Yeti.Navigation;
using Yeti.Physics3D;
using Yeti.Scatter;
using Yeti.Scenes;
using Yeti.Surfaces;
using Yeti.Terrains;
using Yeti.Transforms;

/// <summary>
/// <c>--build-world &lt;assets dir&gt;</c>: the slice's code tool. Generates the terrain and the forest's scatter set (Forest.Shared's
/// deterministic generators), the ambience and footstep sounds, the prefabs (player, NPC, enemy, hut, campfire, gear)
/// and the level that places them as linked instances, writes them into the asset folder and exits. Everything it
/// writes is committed; after that the editor owns the files (open them with <c>--editor</c>).
/// </summary>
internal static class WorldBuilder
{
    public const string PlayerPrefab = "player.prefab.json", NpcPrefab = "npc.prefab.json", EnemyPrefab = "enemy.prefab.json",
        HutPrefab = "hut.prefab.json", CampfirePrefab = "campfire.prefab.json", GearPrefab = "gear.prefab.json";

    public static void Build(App app, string target)
    {
        var log = app.Log;
        var assets = app.Resources.Get<AssetServer>();
        var root = assets.Root;
        Directory.CreateDirectory(target);
        var written = new List<string>();

        // 1. Terrain and forest (headless data).
        var terrain = ForestTerrain.Generate();
        TerrainFile.Save(terrain, Path.Combine(root, ForestTerrain.Asset));
        written.Add(ForestTerrain.Asset);
        var forest = ForestScatter.Generate(terrain, ForestLayout.TerrainCorner);
        forest.Save(Path.Combine(root, ForestScatter.Asset));
        written.Add(ForestScatter.Asset);
        log.LogInformation("build-world: terrain {X}x{Z}, {Count} scatter instances", terrain.SamplesX, terrain.SamplesZ, forest.Count);

        // 2. Sounds (CC0: generated here).
        Directory.CreateDirectory(Path.Combine(root, "sounds"));
        foreach (var (name, samples) in GeneratedSounds.All())
        {
            GeneratedSounds.Write(Path.Combine(root, "sounds", name), samples);
            written.Add("sounds/" + name);
        }

        // 3. Prefabs, each saved from entities built here, then deleted.
        var world = app.World;
        var scenes = app.Resources.Get<Scenes>();
        void Save(string path, Entity prefabRoot)
        {
            scenes.Save(world, Path.Combine(root, path), [prefabRoot]);
            prefabRoot.DeleteTree();
            written.Add(path);
        }
        Save(PlayerPrefab, Player(app));
        Save(EnemyPrefab, Enemy(app));
        Save(NpcPrefab, Npc(app));
        Save(HutPrefab, Hut(app));
        Save(CampfirePrefab, Campfire(app));
        Save(GearPrefab, Gear(app));

        // 4. The level: the sun, the clock, the terrain, the woods, the forest's ambience, and the prefabs as linked instances.
        float Ground(Vector2 xz) => ForestLayout.TerrainCorner.Y + terrain.SampleHeight(xz.X - ForestLayout.TerrainCorner.X, xz.Y - ForestLayout.TerrainCorner.Z);
        var roots = new List<Entity>();
        var sun = world.CreateEntity(new Transform3D(new Vector3(0, 30, 0), Quaternion.CreateFromYawPitchRoll(-0.8f, -0.9f, 0)),
            new DirectionalLight(new Color(255, 244, 225), 1f, castShadows: true), new Name("Sun"));
        roots.Add(sun);
        roots.Add(world.CreateEntity(new TimeOfDay(10.5f) { Profile = app.Resources.Get<DataAssets>().Load<DayCycleProfile>("daycycle.data.json"), Sun = sun }, new Name("Clock")));
        roots.Add(world.CreateEntity(new Transform3D(ForestLayout.TerrainCorner), new Terrain(TerrainAsset.LoadNow(assets, ForestTerrain.Asset)), new Name("Terrain")));
        var colliders = new ScatterColliders(ScatterAsset.LoadNow(assets, ForestScatter.Asset),
            Collider3D.Capsule(0.3f, 7f, new Vector3(0, 3.5f, 0)) with { Category = ForestPlugin.TreeCategory },
            Collider3D.Sphere(0.8f, new Vector3(0, 0.1f, 0)) with { Category = ForestPlugin.TreeCategory });
        colliders.Radius = 40f;
        var woods = world.CreateEntity(new Transform3D(), colliders, new Name("Woods"));
        woods.AddTag<Woods>();
        roots.Add(woods);
        var sounds = app.Resources.Get<Sounds>();
        roots.Add(world.CreateEntity(new Transform3D(new Vector3(0, 20, 0)), new AmbienceZone
        {
            Size = new Vector3(ForestLayout.TerrainSize, 120f, ForestLayout.TerrainSize),
            BlendDistance = 20f,
            Loop = sounds.Load("sounds/wind.wav"),
            Volume = 0.45f,
            Sprinkles = AmbienceSounds.Of(sounds.Load("sounds/bird-a.wav"), sounds.Load("sounds/bird-b.wav"), sounds.Load("sounds/bird-c.wav")),
            SprinkleMinInterval = 1.2f,
            SprinkleMaxInterval = 4f,
            Seed = 1234,
        }, new Name("Forest ambience")));

        Entity Place(string prefab, string name, Vector3 at, float yaw)
        {
            var instance = scenes.Spawn(scenes.Load(prefab), world, default, SpawnOptions.Linked);
            instance.Get<Transform3D>() = new Transform3D(at, Quaternion.CreateFromYawPitchRoll(yaw, 0, 0));
            instance.Add(new Name(name));
            roots.Add(instance);
            return instance;
        }
        Place(HutPrefab, "Hut", ForestLayout.HutCenter, 0f);
        Place(CampfirePrefab, "Campfire", ForestLayout.Campfire, 0f);
        Place(NpcPrefab, "R-7", ForestLayout.NpcSpot, 0.35f);
        Place(PlayerPrefab, "Player", ForestLayout.PlayerSpawn, MathF.PI);
        for (var r = 0; r < ForestLayout.PatrolRoutes.Length; r++)
        {
            var p = ForestLayout.PatrolRoutes[r][0];
            Place(EnemyPrefab, r == 0 ? "Enemy A" : "Enemy B", new Vector3(p.X, Ground(p), p.Y), r * 2f)
                .Add(new Forest.PatrolRoute { Index = r }); // a per-instance value: on the link root, saved per instance
        }
        Place(GearPrefab, "Golden gear", new Vector3(ForestLayout.GearSpot.X, Ground(ForestLayout.GearSpot), ForestLayout.GearSpot.Y), 0f);
        scenes.Save(world, Path.Combine(root, ForestPlugin.MainScene), System.Runtime.InteropServices.CollectionsMarshal.AsSpan(roots));
        written.Add(ForestPlugin.MainScene);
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

    private static (Model Model, ModelAnimations Clips, DataAsset<AnimationGraph> Graph) Robot(App app)
    {
        var models = app.Resources.Get<Models>();
        return (models.Load(ForestPlugin.RobotModel), models.LoadAnimations(ForestPlugin.RobotModel),
            app.Resources.Get<DataAssets>().Load<AnimationGraph>(ForestClient.GraphPath));
    }

    /// <summary>The player: controller, health, hurtbox, a fist hitbox (a child), the robot and its graph. Scaled 0.5: local offsets are in model units.</summary>
    private static Entity Player(App app)
    {
        const float s = ForestPlugin.PlayerScale;
        var (model, clips, graph) = Robot(app);
        var e = app.World.CreateEntity(new Transform3D(Vector3.Zero, Quaternion.Identity, new Vector3(s)), new Name("Player"),
            CharacterController3D.Capsule(0.4f, 1.8f) with { Offset = new Vector3(0, 0.9f, 0), Category = ForestPlugin.CharacterCategory },
            new JumpAssist3D(), new AnimationParameters());
        e.Add(new Forest.Player());
        e.Add(new PlayerInput());
        e.Add(new Health(100f));
        e.Add(new AttackClock());
        e.Add(new Hurtbox(CombatShape.Capsule(0.4f / s, 1.8f / s, new Vector3(0, 0.9f / s, 0))) { Team = ForestPlugin.PlayerTeam });
        e.Add(new PerceptionSource(ForestPlugin.PlayerTeam, new Vector3(0, 1.2f / s, 0)));
        e.Add(new ModelRenderer(model));
        e.Add(new Animator(clips) { CrossFade = 0.2f });
        e.Add(new AnimationGraphPlayer(graph));
        e.AddTag<Yeti.Physics3D.ScatterFocus>();
        e.EnableInterpolation();
        Fist(app.World, e, s, ForestPlugin.PlayerTeam, 1);
        return e;
    }

    /// <summary>An enemy: controller, navigation agent, behaviour tree, perception, health, hurtbox, fist. A rusty red robot, 2 m tall.</summary>
    private static Entity Enemy(App app)
    {
        const float s = ForestPlugin.EnemyScale;
        var (model, clips, graph) = Robot(app);
        var e = app.World.CreateEntity(new Transform3D(Vector3.Zero, Quaternion.Identity, new Vector3(s)), new Name("Enemy"),
            CharacterController3D.Capsule(0.4f, 2f) with { Offset = new Vector3(0, 1f, 0), Category = ForestPlugin.CharacterCategory },
            new AnimationParameters());
        e.Add(new Forest.Enemy { Damage = 9f });
        e.Add(new Health(80f));
        e.Add(new AttackClock());
        e.Add(new NavAgent { Speed = 1.5f, Acceleration = 12f, Radius = 0.45f, Height = 2f, StoppingDistance = 0.3f });
        e.Add(new BehaviourTreeRunner(app.Resources.Get<DataAssets>().Load<BehaviourTree>(ForestPlugin.EnemyTree)) { TickRate = 20 });
        e.Add(new Perception
        {
            SightRange = 16f, SightAngle = 120f, EyeOffset = new Vector3(0, 1.6f / s, 0), HearingRadius = 9f,
            Team = ForestPlugin.EnemyTeam, MemorySeconds = 6f,
        });
        e.Add(new Hurtbox(CombatShape.Capsule(0.45f / s, 2f / s, new Vector3(0, 1f / s, 0))) { Team = ForestPlugin.EnemyTeam });
        e.Add(new ModelRenderer(model, new Color(205, 110, 80)));
        e.Add(new Animator(clips) { CrossFade = 0.2f });
        e.Add(new AnimationGraphPlayer(graph));
        e.EnableInterpolation();
        Fist(app.World, e, s, ForestPlugin.EnemyTeam, 2);
        return e;
    }

    /// <summary>A fist hitbox in front of the chest: a child of the character, off until the punch clip's events turn it on.</summary>
    private static void Fist(World world, Entity owner, float scale, int team, int id)
    {
        var fist = world.CreateEntity(new Transform3D(new Vector3(0, 1.15f / scale, 0.7f / scale)), new Name("Fist"),
            new Hitbox(CombatShape.Sphere(0.5f / scale), owner, PlayerSystem.Fist) { Team = team, Id = id });
        owner.AddChild(fist);
    }

    /// <summary>R-7: a static robot with a talk prompt, a light blue tint and the same animation graph (it waves).</summary>
    private static Entity Npc(App app)
    {
        const float s = ForestPlugin.PlayerScale;
        var (model, clips, graph) = Robot(app);
        var e = app.World.CreateEntity(new Transform3D(Vector3.Zero, Quaternion.Identity, new Vector3(s)), new Name("R-7"),
            RigidBody3D.Static, Collider3D.Capsule(0.35f, 1.8f, new Vector3(0, 0.9f, 0)) with { Category = ForestPlugin.CharacterCategory },
            new AnimationParameters());
        e.Add(new Npc { Dialogue = ForestClient.DialoguePath });
        e.Add(new Interactable("prompt.talk", radius: 2.8f, priority: 1) { Offset = new Vector3(0, 1.3f / s, 0) });
        e.Add(new ModelRenderer(model, new Color(150, 205, 255)));
        e.Add(new Animator(clips) { CrossFade = 0.2f });
        e.Add(new AnimationGraphPlayer(graph));
        return e;
    }

    /// <summary>
    /// The hut: thin wooden walls (they fade when they hide the player), a door in the +Z wall, a roof in cutaway group 1
    /// (cut away while the player is inside), a wooden floor, a quiet room-tone ambience and a small-room reverb inside.
    /// </summary>
    private static Entity Hut(App app)
    {
        var world = app.World;
        var meshes = app.Resources.Get<Meshes>();
        var cube = meshes.Cube(1f);
        var wall = new Material(new Color(160, 118, 80));
        var roofMaterial = new Material(new Color(120, 60, 45));
        var hut = world.CreateEntity(new Transform3D(), new Name("Hut"));
        var (w, h, d) = (ForestLayout.HutSize.X, ForestLayout.HutSize.Y, ForestLayout.HutSize.Z);
        const float t = 0.2f;
        Entity Box(string name, Material material, Vector3 at, Vector3 size, bool occluder = true)
        {
            var e = world.CreateEntity(new Transform3D(at, Quaternion.Identity, size), new Name(name), new MeshRenderer(cube, material),
                RigidBody3D.Static, Collider3D.Box(size) with { Category = ForestPlugin.HutCategory });
            e.Add(new ColliderSurface(ForestSurfaces.Wood));
            if (occluder) e.Add(new CameraOccluder { BoundsSize = Vector3.One });
            hut.AddChild(e);
            return e;
        }
        Box("Wall back", wall, new Vector3(0, h / 2, -d / 2), new Vector3(w, h, t));
        Box("Wall left", wall, new Vector3(-w / 2, h / 2, 0), new Vector3(t, h, d));
        Box("Wall right", wall, new Vector3(w / 2, h / 2, 0), new Vector3(t, h, d));
        // A 1.8 m doorway: wide enough for the navmesh (eroded by the agent's radius on both sides) to pass through it.
        Box("Wall front left", wall, new Vector3(-1.7f, h / 2, d / 2), new Vector3(1.6f, h, t));
        Box("Wall front right", wall, new Vector3(1.7f, h / 2, d / 2), new Vector3(1.6f, h, t));
        Box("Lintel", wall, new Vector3(0, h - 0.3f, d / 2), new Vector3(1.8f, 0.6f, t));
        Box("Floor", new Material(new Color(110, 82, 56)), new Vector3(0, 0.03f, 0), new Vector3(w, 0.06f, d), occluder: false);
        Box("Table", new Material(new Color(130, 95, 62)), new Vector3(-1.2f, 0.4f, -1.2f), new Vector3(1.2f, 0.8f, 0.8f), occluder: false);
        var roof = Box("Roof", roofMaterial, new Vector3(0, h + t / 2, 0), new Vector3(w + 0.8f, t, d + 0.8f));
        roof.Get<CameraOccluder>() = new CameraOccluder { FadeWhenBlocking = false, Group = 1, BoundsSize = Vector3.One };
        var ridge = Box("Ridge", roofMaterial, new Vector3(0, h + 0.55f, 0), new Vector3(w + 0.8f, 0.7f, 1.2f));
        ridge.Get<CameraOccluder>() = new CameraOccluder { FadeWhenBlocking = false, Group = 1, BoundsSize = Vector3.One };

        // Inside: the roof's cutaway volume, a lamp, the room's sound.
        var sounds = app.Resources.Get<Sounds>();
        var inside = new Vector3(0, h / 2, 0);
        var interior = new Vector3(w - 0.3f, h, d - 0.3f);
        var volume = world.CreateEntity(new Transform3D(inside, Quaternion.Identity, interior), new OccluderVolume(1), new Name("Roof cutaway"));
        var lamp = world.CreateEntity(new Transform3D(new Vector3(-1.2f, 1.6f, -1.2f)), new PointLight(new Color(255, 200, 140), 0.8f, 5f), new Name("Lamp"));
        var room = world.CreateEntity(new Transform3D(inside), new AmbienceZone
        {
            Size = interior, BlendDistance = 1.5f, Priority = 1, Loop = sounds.Load("sounds/room.wav"), Volume = 0.25f,
        }, new ReverbZone
        {
            Size = interior, BlendDistance = 1.5f, Settings = new ReverbSettings { RoomSize = 0.35f, Damping = 0.6f, Wet = 0.35f },
        }, new Name("Room"));
        hut.AddChild(volume);
        hut.AddChild(lamp);
        hut.AddChild(room);
        return hut;
    }

    /// <summary>The campfire: logs and stones, fire and ember particles (additive), lit smoke, a flickering shadow-casting light, a crackle.</summary>
    private static Entity Campfire(App app)
    {
        var world = app.World;
        var meshes = app.Resources.Get<Meshes>();
        var fire = world.CreateEntity(new Transform3D(), new Name("Campfire"), RigidBody3D.Static, Collider3D.Sphere(0.55f, new Vector3(0, 0.2f, 0)));
        for (var i = 0; i < 4; i++)
        {
            var log = world.CreateEntity(new Transform3D(new Vector3(0, 0.12f, 0),
                    Quaternion.CreateFromYawPitchRoll(i * MathF.PI / 4, 0, 0) * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2 - 0.25f)),
                new MeshRenderer(meshes.Cylinder(0.08f, 1f, 8), new Material(new Color(90, 60, 38))), new Name("Log"));
            fire.AddChild(log);
        }
        for (var i = 0; i < 9; i++)
        {
            var a = MathF.Tau * i / 9;
            var stone = world.CreateEntity(new Transform3D(new Vector3(MathF.Cos(a) * 0.65f, 0.05f, MathF.Sin(a) * 0.65f), Quaternion.Identity, new Vector3(1.2f, 0.8f, 1f)),
                new MeshRenderer(meshes.Sphere(0.14f, 6, 8), new Material(new Color(115, 110, 104))), new Name("Stone"));
            fire.AddChild(stone);
        }
        var flames = world.CreateEntity(new Transform3D(new Vector3(0, 0.15f, 0)), new ParticleEmitter
        {
            Rate = 45, Prewarm = true, MaxParticles = 200, Shape = ParticleShape.Cone, ConeAngle = 14, Radius = 0.25f,
            Speed = new ParticleRange(0.6f, 1.4f), Lifetime = new ParticleRange(0.45f, 0.85f), Size = new ParticleRange(0.3f, 0.5f),
            Gravity = new Vector3(0, 1.5f, 0), AngularVelocity = new ParticleRange(-120, 120),
            ColorOverLifetime = ColorGradient.Three(new Color(255, 240, 160), new Color(255, 130, 30), 0.45f, new Color(200, 30, 10, 0)),
            SizeOverLifetime = ParticleCurve.Linear(1f, 0.25f), Look = ParticleLook.Soft, Blend = ParticleBlend.Additive,
            Seed = 101, // explicit seeds: the pattern doesn't shift when other entities are created first
        }, new Name("Flames"));
        var embers = world.CreateEntity(new Transform3D(new Vector3(0, 0.3f, 0)), new ParticleEmitter
        {
            Rate = 10, Prewarm = true, MaxParticles = 60, Shape = ParticleShape.Sphere, Radius = 0.2f,
            Speed = new ParticleRange(0.8f, 2f), Lifetime = new ParticleRange(1f, 2f), Size = new ParticleRange(0.03f, 0.06f),
            Gravity = new Vector3(0, 1.2f, 0), Drag = 0.5f,
            ColorOverLifetime = ColorGradient.Linear(new Color(255, 200, 90), new Color(255, 80, 20, 0)),
            Look = ParticleLook.Soft, Blend = ParticleBlend.Additive, Seed = 102,
        }, new Name("Embers"));
        // Smoke is lit by the sun, the ambient light and the fire's own light, and fogged with distance.
        var smoke = world.CreateEntity(new Transform3D(new Vector3(0, 0.9f, 0)), new ParticleEmitter
        {
            Rate = 8, Prewarm = true, MaxParticles = 80, Shape = ParticleShape.Cone, ConeAngle = 10, Radius = 0.2f,
            Speed = new ParticleRange(0.5f, 0.9f), Lifetime = new ParticleRange(3f, 4.5f), Size = new ParticleRange(0.5f, 0.8f),
            Gravity = new Vector3(0.15f, 0.25f, 0), Drag = 0.3f, AngularVelocity = new ParticleRange(-30, 30), Tint = new Color(120, 118, 115),
            AlphaOverLifetime = ParticleCurve.Linear(0.45f, 0f), SizeOverLifetime = ParticleCurve.Linear(0.6f, 2.4f),
            Look = ParticleLook.Soft, Lighting = ParticleLighting.Lit | ParticleLighting.Fog, Seed = 103,
        }, new Name("Smoke"));
        var light = world.CreateEntity(new Transform3D(new Vector3(0, 0.8f, 0)), new PointLight(new Color(255, 150, 70), 2.2f, 10f, castShadows: true),
            new Forest.Campfire { Intensity = 2.2f }, new Name("Fire light"));
        var crackle = world.CreateEntity(new Transform3D(new Vector3(0, 0.5f, 0)), new AmbienceZone
        {
            Shape = AudioZoneShape.Sphere, Radius = 2.5f, BlendDistance = 7f, Loop = app.Resources.Get<Sounds>().Load("sounds/fire.wav"), Volume = 0.5f,
        }, new Name("Crackle"));
        foreach (var child in new[] { flames, embers, smoke, light, crackle }) fire.AddChild(child);
        return fire;
    }

    /// <summary>The golden gear: a glowing gold wheel with teeth, a pick-up prompt, a small light. The client spins it.</summary>
    private static Entity Gear(App app)
    {
        var world = app.World;
        var meshes = app.Resources.Get<Meshes>();
        var gold = new Material(new Color(255, 196, 60)) { Emissive = 0.35f };
        var gear = world.CreateEntity(new Transform3D(), new Name("Golden gear"), new GearPickup { Item = Quest.GearItem },
            new Interactable("prompt.pickup", radius: 2.4f) { Offset = new Vector3(0, 0.7f, 0) });
        var wheel = world.CreateEntity(new Transform3D(new Vector3(0, 0.75f, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2)),
            new MeshRenderer(meshes.Cylinder(0.32f, 0.1f, 20), gold), new Name("Wheel"));
        for (var i = 0; i < 8; i++)
        {
            var a = MathF.Tau * i / 8;
            var tooth = world.CreateEntity(new Transform3D(new Vector3(MathF.Cos(a) * 0.38f, 0, MathF.Sin(a) * 0.38f),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitY, -a), new Vector3(0.14f, 0.1f, 0.12f)),
                new MeshRenderer(meshes.Cube(1f), gold), new Name("Tooth"));
            wheel.AddChild(tooth);
        }
        var glow = world.CreateEntity(new Transform3D(new Vector3(0, 1.1f, 0)), new PointLight(new Color(255, 200, 90), 1.2f, 4f), new Name("Glow"));
        gear.AddChild(wheel);
        gear.AddChild(glow);
        return gear;
    }
}

/// <summary>Small generated sounds (16-bit mono WAV, CC0), so the slice needs no audio files from elsewhere.</summary>
internal static class GeneratedSounds
{
    private const int Rate = 22050;

    public static IEnumerable<(string Name, short[] Samples)> All()
    {
        yield return ("wind.wav", Noise(3f, 0.02f, 9000f, 5));
        yield return ("fire.wav", Crackle(2f));
        yield return ("room.wav", Hum(1f));
        yield return ("bird-a.wav", Chirp(2600f, 3400f, 0.18f));
        yield return ("bird-b.wav", Chirp(3800f, 2900f, 0.12f));
        yield return ("bird-c.wav", Chirp(3000f, 4200f, 0.09f));
        yield return ("step-grass.wav", Step(0.08f, 0.35f, 2200f, 1));
        yield return ("step-dirt.wav", Step(0.07f, 0.12f, 160f, 2));
        yield return ("step-rock.wav", Step(0.05f, 0.05f, 900f, 3));
        yield return ("step-snow.wav", Step(0.12f, 0.6f, 1200f, 4));
        yield return ("step-wood.wav", Step(0.09f, 0.08f, 420f, 5));
        yield return ("hit.wav", Step(0.12f, 0.2f, 110f, 6));
        yield return ("swing.wav", Noise(0.18f, 0.25f, 5000f, 7, swell: true));
    }

    public static void Write(string path, short[] samples)
    {
        using var file = File.Create(path);
        using var w = new BinaryWriter(file);
        w.Write("RIFF"u8);
        w.Write(36 + samples.Length * 2);
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(Rate);
        w.Write(Rate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(samples.Length * 2);
        foreach (var s in samples) w.Write(s);
    }

    /// <summary>Filtered noise; with <paramref name="swell"/> a single whoosh, otherwise a loop whose ends match.</summary>
    private static short[] Noise(float seconds, float smoothing, float gain, int seed, bool swell = false)
    {
        var n = (int)(seconds * Rate);
        var samples = new short[n];
        var rng = new Random(seed);
        var low = 0f;
        for (var i = 0; i < n; i++)
        {
            low += ((float)rng.NextDouble() * 2f - 1f - low) * smoothing;
            var shape = swell ? MathF.Sin(MathF.PI * i / n) : 0.6f + 0.4f * MathF.Sin(i * MathF.Tau / n);
            var fade = MathF.Min(1f, MathF.Min(i, n - i) / (Rate * 0.02f));
            samples[i] = (short)Math.Clamp(low * shape * fade * gain, short.MinValue, short.MaxValue);
        }
        return samples;
    }

    private static short[] Crackle(float seconds)
    {
        var n = (int)(seconds * Rate);
        var samples = new short[n];
        var rng = new Random(11);
        var low = 0f;
        var pop = 0f;
        for (var i = 0; i < n; i++)
        {
            low += ((float)rng.NextDouble() * 2f - 1f - low) * 0.05f;
            if (rng.NextDouble() < 0.0009) pop = 1f;
            pop *= 0.992f;
            var fade = MathF.Min(1f, MathF.Min(i, n - i) / (Rate * 0.02f));
            samples[i] = (short)((low * 2500f + ((float)rng.NextDouble() * 2f - 1f) * pop * 9000f) * fade);
        }
        return samples;
    }

    private static short[] Chirp(float from, float to, float seconds)
    {
        var n = (int)(seconds * Rate);
        var samples = new short[n];
        var phase = 0f;
        for (var i = 0; i < n; i++)
        {
            var t = i / (float)n;
            phase += MathF.Tau * (from + (to - from) * t) / Rate;
            samples[i] = (short)(MathF.Sin(phase) * MathF.Sin(MathF.PI * t) * 6000f);
        }
        return samples;
    }

    /// <summary>A short footstep: a damped tone at <paramref name="pitch"/> mixed with <paramref name="noise"/> of hiss.</summary>
    private static short[] Step(float seconds, float noise, float pitch, int seed)
    {
        var n = (int)(seconds * Rate);
        var samples = new short[n];
        var rng = new Random(seed);
        for (var i = 0; i < n; i++)
        {
            var t = i / (float)Rate;
            var envelope = MathF.Exp(-t * (6f / seconds));
            samples[i] = (short)((MathF.Sin(MathF.Tau * pitch * t) * (1f - noise) + ((float)rng.NextDouble() * 2f - 1f) * noise) * envelope * 9000f);
        }
        return samples;
    }

    private static short[] Hum(float seconds)
    {
        var n = (int)(seconds * Rate);
        var samples = new short[n];
        for (var i = 0; i < n; i++)
        {
            var t = i / (float)Rate;
            samples[i] = (short)((MathF.Sin(MathF.Tau * 110f * t) * 0.6f + MathF.Sin(MathF.Tau * 220f * t) * 0.2f) * 2200f);
        }
        return samples;
    }
}

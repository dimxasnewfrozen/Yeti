using System.Globalization;
using System.Numerics;
using Yeti.AI;
using Yeti.Assets;
using Yeti.Atmosphere;
using Yeti.Combat;
using Yeti.Editor;
using Yeti.Gameplay;
using Yeti.Graphics;
using Yeti.Navigation;
using Yeti.Physics2D;
using Yeti.Physics3D;
using Yeti.Scenes;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Yeti.EditorApp;

/// <summary>
/// The Create menu: working objects made of ready-made behaviours and simple shapes, to change into your own. In a 2D view they
/// are the 2D kind, in pixels; in a 3D view the 3D kind, in meters.
/// </summary>
internal static class StartingPoints
{
    private static readonly Color Blue = new(77, 140, 255), Red = new(224, 82, 74), Gold = new(255, 200, 60), Grey = new(150, 156, 168), Wood = new(150, 104, 62), Green = new(90, 200, 130), Dark = new(36, 40, 50);

    /// <summary>The player's team and the enemies'.</summary>
    private const int Players = 1, Enemies = 2;

    public static void Register(EditorExtensions extensions)
    {
        Add("Player", Player, "A character you control: it walks, runs, jumps, attacks and carries items. The scene's camera follows it.");
        Add("Enemy", static (c, at) => Enemy(c, at, patrols: false), "A character that stands guard, chases players it sees or hears, and attacks them.", brains: true);
        Add("Enemy with a Patrol Route", static (c, at) => Enemy(c, at, patrols: true), "An enemy that walks between the points of a route.", brains: true);
        Add("Pickup", Pickup, "A coin that players collect by touching it.");
        Add("Door", Door, "A door that opens when a player comes near.");
        Add("Lift", static (c, at) => Platform(c, at, lift: true), "A platform that goes up when somebody steps on it.");
        Add("Moving Platform", static (c, at) => Platform(c, at, lift: false), "A platform that goes back and forth.");
        Add("Hazard", Hazard, "A patch of ground that hurts whoever touches it.");
        Add("Checkpoint", Checkpoint, "Players who touched it come back here after they died.");
        Add("Spawner", Spawner, "Makes copies of a prefab over time, at its two points.");
        Add("Route", static (c, at) => MakeRoute(c, at), "Points to walk or move along, for enemies and platforms.");
        Add("Character to Talk To", Talker, "Somebody with something to say: players talk to it with the interact button. You write the conversation in the Dialogue panel.", talks: true);
        Add("Day and Night", DayAndNight, "Lets time pass: the sun goes round, and the sky, the light and the fog change with it.", only3D: true);
        Add("Effects/Fire", Fire, "Flames, embers, smoke and a flickering light.", only3D: true);
        Add("Solid/Box", static (c, at) => Solid(c, at, "Box", new Vector3(1, 1, 1), new Vector2(64, 64), Grey), "A box that things stand on and bump into.");
        Add("Solid/Floor", static (c, at) => Solid(c, at, "Floor", new Vector3(20, 0.5f, 20), new Vector2(1200, 40), Green, under: true), "A large flat floor.");

        void Add(string name, Func<EditorContext, Vector3, Entity> create, string tooltip, bool brains = false, bool only3D = false, bool talks = false) =>
            extensions.AddCreateItem(name, only3D ? (c, at) => In3D(c, at, create) : create, tooltip, is3D =>
            [
                .. name.StartsWith("Solid/", StringComparison.Ordinal) ? Array.Empty<string>() : ["gameplay"],
                .. only3D ? Array.Empty<string>() : [is3D ? "physics3d" : "physics2d"],
                .. brains ? ["ai", "navigation"] : Array.Empty<string>(),
                .. talks ? ["dialogue"] : Array.Empty<string>(),
            ]);
        UiStartingPoints.Register(extensions);
        extensions.AddEntityIcon<Talk>("\uf075"); // a speech bubble
    }

    // ---------------------------------------------------------------- characters

    private static Entity Player(EditorContext context, Vector3 at)
    {
        var is3D = context.Viewport.Is3D;
        var entity = Character(context, at, "Player", Blue, new CharacterMover3D(), new CharacterMover2D(), facing: MathF.PI);
        entity.Add(new PlayerControl { Directions = is3D ? MoveDirections.All : MoveDirections.LeftRight });
        entity.Add(new Health { AfterDeath = AfterDeath.Respawn });
        entity.Add(new Team(Players));
        entity.Add(new Inventory());
        if (is3D) entity.AddTag<ScatterFocus>(); // trees and rocks are solid near it
        entity.Add(is3D ? new MeleeAttack() : new MeleeAttack { Shape = CombatShape.Sphere(28f, new Vector3(36, 0, 0)), Push = 250f });
        FollowWithCamera(context, is3D, at);
        return entity;
    }

    private static Entity Enemy(EditorContext context, Vector3 at, bool patrols)
    {
        var is3D = context.Viewport.Is3D;
        var entity = Character(context, at, "Enemy", Red, new CharacterMover3D { WalkSpeed = 1.5f, RunSpeed = 3.6f },
            new CharacterMover2D { WalkSpeed = 80f, RunSpeed = 170f, Runs = RunsWhen.Held }, facing: 0f);
        entity.Add(new Health(60f));
        entity.Add(new Team(Enemies));
        entity.Add(is3D ? new MeleeAttack { Damage = 10f, WindUp = 0.3f, Duration = 0.8f }
            : new MeleeAttack { Damage = 10f, WindUp = 0.3f, Duration = 0.8f, Shape = CombatShape.Sphere(28f, new Vector3(36, 0, 0)), Push = 250f });
        entity.Add(is3D ? new Perception { EyeOffset = new Vector3(0, 1.6f, 0) } : new Perception { Forward = Vector3.UnitX, SightRange = 400f, HearingRadius = 300f });
        entity.Add(is3D ? new NavAgent { Radius = 0.4f, Height = 1.8f } : new NavAgent(200f, 16f) { StoppingDistance = 4f });
        var brain = is3D ? new PatrolChase() : new PatrolChase { AttackDistance = 56f };
        if (patrols)
        {
            var route = MakeRoute(context, at);
            Mark(context, route);
            brain.Route = route;
        }
        entity.Add(brain);
        entity.Add(new CombatEffects());
        entity.Add(is3D ? new HealthBar() : new HealthBar { Height = 50f });
        // Players are heard when they run.
        foreach (var player in Find<PlayerControl>(context.App.World))
            if (!player.Has<NoisySteps>()) context.SetComponent(player, is3D ? new NoisySteps() : new NoisySteps { FromSpeed = 150f });
        return entity;
    }

    private static Entity Talker(EditorContext context, Vector3 at)
    {
        var world = context.App.World;
        // Players see what the button does; the ones made before this don't have it.
        foreach (var player in Find<PlayerControl>(world))
            if (!player.Has<InteractPrompt>()) context.SetComponent(player, new InteractPrompt());
        if (!context.Viewport.Is3D)
            return world.CreateEntity(new Name("Talker"), new Transform2D(new Vector2(at.X, at.Y - 33f)), new RectShape(new Vector2(32, 64), Green), new Talk { Reach = 80f });
        var talker = world.CreateEntity(new Name("Talker"), new Transform3D(at), new Talk(),
            RigidBody3D.Static, Collider3D.Capsule(0.4f, 1.8f, new Vector3(0, 0.9f, 0)));
        talker.AddChild(Look(context, "Body", new Vector3(0, 0.9f, 0), Vector3.One, context.App.Resources.Get<Meshes>().Capsule(0.4f, 1.8f), Green));
        talker.AddChild(Look(context, "Visor", new Vector3(0, 1.45f, 0.32f), new Vector3(0.5f, 0.16f, 0.25f), context.App.Resources.Get<Meshes>().Cube(), Dark));
        return talker;
    }

    private static Entity Look(EditorContext context, string name, Vector3 at, Vector3 scale, Mesh mesh, Color color) =>
        context.App.World.CreateEntity(new Name(name), new Transform3D(at, null, scale), new MeshRenderer(mesh, new Material { Albedo = color, Roughness = 0.6f }));

    /// <summary>A body that walks: its position is at its feet in 3D, and in its middle in 2D.</summary>
    private static Entity Character(EditorContext context, Vector3 at, string name, Color color, CharacterMover3D mover3D, CharacterMover2D mover2D, float facing)
    {
        var world = context.App.World;
        if (!context.Viewport.Is3D)
        {
            var flat = world.CreateEntity(new Name(name), new Transform2D(new Vector2(at.X, at.Y - 33f)), new RectShape(new Vector2(32, 64), color));
            flat.Add(new CharacterController2D { Size = new Vector2(32, 64) });
            flat.Add(mover2D);
            var eye = world.CreateEntity(new Name("Eye"), new Transform2D(new Vector2(9, -18)), new RectShape(new Vector2(8, 8), Dark), new DrawOrder(0, 1));
            flat.AddChild(eye);
            return flat.EnableInterpolation();
        }
        MakeGroundSolid(context, at);
        var meshes = context.App.Resources.Get<Meshes>();
        var entity = world.CreateEntity(new Name(name), new Transform3D(at + new Vector3(0, 0.02f, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, facing)));
        entity.Add(new CharacterController3D { Radius = 0.4f, Height = 1.8f, Offset = new Vector3(0, 0.9f, 0) });
        entity.Add(mover3D);
        // The look: replace these two with a model.
        entity.AddChild(world.CreateEntity(new Name("Body"), new Transform3D(new Vector3(0, 0.9f, 0)), new MeshRenderer(meshes.Capsule(0.4f, 1.8f), new Material { Albedo = color, Roughness = 0.6f })));
        entity.AddChild(world.CreateEntity(new Name("Visor"), new Transform3D(new Vector3(0, 1.45f, 0.32f), null, new Vector3(0.5f, 0.16f, 0.25f)), new MeshRenderer(meshes.Cube(), new Material { Albedo = Dark, Roughness = 0.3f })));
        return entity.EnableInterpolation();
    }

    /// <summary>Makes the scene's camera follow the player, unless one does already or follows something else.</summary>
    private static void FollowWithCamera(EditorContext context, bool is3D, Vector3 at)
    {
        var world = context.App.World;
        if (Find<FollowCamera>(world).Exists(c => is3D ? c.Has<Camera3D>() : c.Has<Camera2D>())) return;
        var cameras = (is3D ? Find<Camera3D>(world) : Find<Camera2D>(world)).FindAll(static c => c.Has<Authored>() && !c.Has<CameraRig>());
        var follow = is3D ? new FollowCamera() : new FollowCamera { Height = 40f };
        if (cameras.Count > 0)
        {
            context.SetComponent(cameras[0], follow);
            context.SetStatus($"Created Player. {context.Label(cameras[0])} follows it now.");
            return;
        }
        if (Find<CameraRig>(world).Count > 0) return; // the game has its own
        var camera = is3D ? world.CreateEntity(new Name("Camera"), new Transform3D(at + new Vector3(0, 3, 6)), new Camera3D(), follow)
            : world.CreateEntity(new Name("Camera"), new Transform2D(new Vector2(at.X, at.Y)), new Camera2D(), follow);
        Mark(context, camera);
    }

    // ---------------------------------------------------------------- things

    private static Entity Pickup(EditorContext context, Vector3 at)
    {
        var world = context.App.World;
        if (!context.Viewport.Is3D)
            return world.CreateEntity(new Name("Coin"), new Transform2D(new Vector2(at.X, at.Y)), new CircleShape(10, Gold), new Pickup { Radius = 14f });
        var coin = world.CreateEntity(new Name("Coin"), new Transform3D(at), new Pickup { Radius = 0.9f });
        coin.AddChild(world.CreateEntity(new Name("Body"), new Transform3D(new Vector3(0, 0.6f, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2)),
            new MeshRenderer(context.App.Resources.Get<Meshes>().Cylinder(0.28f, 0.08f, 32), new Material { Albedo = Gold, Roughness = 0.35f, EmissiveColor = Gold, EmissiveIntensity = 0.25f })));
        return coin;
    }

    private static Entity Door(EditorContext context, Vector3 at)
    {
        var door = Block(context, at, "Door", new Vector3(1.8f, 2.4f, 0.2f), new Vector2(20, 100), Wood, moves: true);
        door.Add(context.Viewport.Is3D ? new Door { Slide = new Vector3(0, 2.3f, 0) } : new Door { Slide = new Vector3(0, -96, 0), Radius = 110f });
        return door;
    }

    private static Entity Platform(EditorContext context, Vector3 at, bool lift)
    {
        var platform = Block(context, at, lift ? "Lift" : "Moving Platform", new Vector3(3, 0.3f, 3), new Vector2(130, 18), Grey, moves: true);
        var travel = context.Viewport.Is3D ? lift ? new Vector3(0, 3, 0) : new Vector3(6, 0, 0) : lift ? new Vector3(0, -160, 0) : new Vector3(260, 0, 0);
        platform.Add(new MovingPlatform { Moves = lift ? PlatformMoves.WhenSteppedOn : PlatformMoves.Always, Travel = travel, Speed = context.Viewport.Is3D ? 2f : 90f });
        return platform;
    }

    private static Entity Hazard(EditorContext context, Vector3 at)
    {
        var world = context.App.World;
        if (!context.Viewport.Is3D)
            return world.CreateEntity(new Name("Hazard"), new Transform2D(new Vector2(at.X, at.Y)), new RectShape(new Vector2(96, 16), Red),
                new ContactDamage { Shape = CombatShape.Box(new Vector3(96, 24, 1)), Push = 350f });
        var hazard = world.CreateEntity(new Name("Hazard"), new Transform3D(at), new ContactDamage { Shape = CombatShape.Box(new Vector3(2, 0.5f, 2), new Vector3(0, 0.25f, 0)) });
        hazard.AddChild(world.CreateEntity(new Name("Body"), new Transform3D(new Vector3(0, 0.03f, 0), null, new Vector3(2, 0.06f, 2)),
            new MeshRenderer(context.App.Resources.Get<Meshes>().Cube(), new Material { Albedo = Red, EmissiveColor = Red, EmissiveIntensity = 0.6f })));
        return hazard;
    }

    /// <summary>Things that make sense in 3D only: in a 2D view there is a message instead.</summary>
    private static Entity In3D(EditorContext context, Vector3 at, Func<EditorContext, Vector3, Entity> create)
    {
        if (context.Viewport.Is3D) return create(context, at);
        context.SetStatus("That is for 3D scenes. Switch the view to 3D (the 2D button in the toolbar) to make one.");
        return default;
    }

    private static Entity DayAndNight(EditorContext context, Vector3 at)
    {
        var world = context.App.World;
        var clocks = Find<TimeOfDay>(world);
        if (clocks.Count > 0)
        {
            context.SetStatus($"The scene has a time of day already: {context.Label(clocks[0])}");
            return default;
        }
        var suns = Find<DirectionalLight>(world);
        return world.CreateEntity(new Name("Day and Night"), new TimeOfDay(10f) { Sun = suns.Count > 0 ? suns[0] : default }, new DayClock());
    }

    /// <summary>A campfire's worth of fire, standing on a point.</summary>
    private static Entity Fire(EditorContext context, Vector3 at)
    {
        var world = context.App.World;
        var fire = world.CreateEntity(new Name("Fire"), new Transform3D(at));
        fire.AddChild(world.CreateEntity(new Name("Flames"), new Transform3D(new Vector3(0, 0.15f, 0)), new ParticleEmitter
        {
            Rate = 45, Prewarm = true, MaxParticles = 200, Shape = ParticleShape.Cone, ConeAngle = 14, Radius = 0.25f,
            Speed = new ParticleRange(0.6f, 1.4f), Lifetime = new ParticleRange(0.45f, 0.85f), Size = new ParticleRange(0.3f, 0.5f),
            Gravity = new Vector3(0, 1.5f, 0), AngularVelocity = new ParticleRange(-120, 120),
            ColorOverLifetime = ColorGradient.Three(new Color(255, 240, 160), new Color(255, 130, 30), 0.45f, new Color(200, 30, 10, 0)),
            SizeOverLifetime = ParticleCurve.Linear(1f, 0.25f), Look = ParticleLook.Soft, Blend = ParticleBlend.Additive,
        }));
        fire.AddChild(world.CreateEntity(new Name("Embers"), new Transform3D(new Vector3(0, 0.3f, 0)), new ParticleEmitter
        {
            Rate = 10, Prewarm = true, MaxParticles = 60, Shape = ParticleShape.Sphere, Radius = 0.2f,
            Speed = new ParticleRange(0.8f, 2f), Lifetime = new ParticleRange(1f, 2f), Size = new ParticleRange(0.03f, 0.06f),
            Gravity = new Vector3(0, 1.2f, 0), Drag = 0.5f,
            ColorOverLifetime = ColorGradient.Linear(new Color(255, 200, 90), new Color(255, 80, 20, 0)),
            Look = ParticleLook.Soft, Blend = ParticleBlend.Additive,
        }));
        fire.AddChild(world.CreateEntity(new Name("Smoke"), new Transform3D(new Vector3(0, 0.9f, 0)), new ParticleEmitter
        {
            Rate = 8, Prewarm = true, MaxParticles = 80, Shape = ParticleShape.Cone, ConeAngle = 10, Radius = 0.2f,
            Speed = new ParticleRange(0.5f, 0.9f), Lifetime = new ParticleRange(3f, 4.5f), Size = new ParticleRange(0.5f, 0.8f),
            Gravity = new Vector3(0.15f, 0.25f, 0), Drag = 0.3f, AngularVelocity = new ParticleRange(-30, 30), Tint = new Color(120, 118, 115),
            AlphaOverLifetime = ParticleCurve.Linear(0.45f, 0f), SizeOverLifetime = ParticleCurve.Linear(0.6f, 2.4f),
            Look = ParticleLook.Soft, Lighting = ParticleLighting.Lit | ParticleLighting.Fog,
        }));
        fire.AddChild(world.CreateEntity(new Name("Light"), new Transform3D(new Vector3(0, 0.8f, 0)), new PointLight(new Color(255, 150, 70), 2.2f, 12f, castShadows: true), new LightFlicker()));
        return fire;
    }

    private static Entity Checkpoint(EditorContext context, Vector3 at)
    {
        var world = context.App.World;
        if (!context.Viewport.Is3D)
            return world.CreateEntity(new Name("Checkpoint"), new Transform2D(new Vector2(at.X, at.Y - 33)), new RectShape(new Vector2(6, 64), Green), new RespawnPoint { Checkpoint = true, Radius = 40f });
        var point = world.CreateEntity(new Name("Checkpoint"), new Transform3D(at), new RespawnPoint { Checkpoint = true });
        point.AddChild(world.CreateEntity(new Name("Body"), new Transform3D(new Vector3(0, 0.03f, 0)),
            new MeshRenderer(context.App.Resources.Get<Meshes>().Cylinder(1f, 0.06f, 40), new Material { Albedo = Green, EmissiveColor = Green, EmissiveIntensity = 0.6f })));
        return point;
    }

    private static Entity Spawner(EditorContext context, Vector3 at)
    {
        var is3D = context.Viewport.Is3D;
        var spawner = Point(context, "Spawner", at);
        spawner.Add(is3D ? new Spawner() : new Spawner { Radius = 500f });
        var step = is3D ? 2f : 80f;
        spawner.AddChild(Point(context, "Point 1", new Vector3(-step, 0, 0)));
        spawner.AddChild(Point(context, "Point 2", new Vector3(step, 0, 0)));
        context.SetStatus("Created Spawner. Choose what it makes: put a prefab in its Prefab field.");
        return spawner;
    }

    private static Entity MakeRoute(EditorContext context, Vector3 at)
    {
        var is3D = context.Viewport.Is3D;
        var route = Point(context, "Route", at);
        route.Add(new Route { Loops = is3D });
        ReadOnlySpan<Vector3> points = is3D ? [new(-3, 0, -3), new(3, 0, -3), new(3, 0, 3), new(-3, 0, 3)] : [new(-160, 0, 0), new(160, 0, 0)];
        for (var i = 0; i < points.Length; i++) route.AddChild(Point(context, $"Point {i + 1}", points[i]));
        return route;
    }

    private static Entity Solid(EditorContext context, Vector3 at, string name, Vector3 size, Vector2 size2D, Color color, bool under = false) =>
        Block(context, under ? at - (context.Viewport.Is3D ? new Vector3(0, size.Y, 0) : new Vector3(0, -size2D.Y, 0)) : at, name, size, size2D, color, moves: false);

    /// <summary>A solid box standing on a point; one that moves pushes and carries what it touches.</summary>
    private static Entity Block(EditorContext context, Vector3 at, string name, Vector3 size, Vector2 size2D, Color color, bool moves)
    {
        var world = context.App.World;
        Entity block;
        if (context.Viewport.Is3D)
        {
            block = world.CreateEntity(new Name(name), new Transform3D(at + new Vector3(0, size.Y * 0.5f, 0), null, size), // colliders ignore the scale: they get the size
                new MeshRenderer(context.App.Resources.Get<Meshes>().Cube(), new Material { Albedo = color, Roughness = 0.8f }),
                moves ? RigidBody3D.Kinematic : RigidBody3D.Static, Collider3D.Box(size));
        }
        else
        {
            block = world.CreateEntity(new Name(name), new Transform2D(new Vector2(at.X, at.Y - size2D.Y * 0.5f)), new RectShape(size2D, color),
                moves ? RigidBody2D.Kinematic : RigidBody2D.Static, Collider2D.Box(size2D));
        }
        return moves ? block.EnableInterpolation() : block;
    }

    private static Entity Point(EditorContext context, string name, Vector3 at) => context.Viewport.Is3D
        ? context.App.World.CreateEntity(new Name(name), new Transform3D(at))
        : context.App.World.CreateEntity(new Name(name), new Transform2D(new Vector2(at.X, at.Y)));

    // ---------------------------------------------------------------- helpers

    /// <summary>Makes another object beside the one that is created part of the scene and of the undo step.</summary>
    private static void Mark(EditorContext context, Entity entity)
    {
        Authoring.MarkNew(entity);
        context.RecordCreated(entity);
    }

    internal static List<Entity> Find<T>(World world) where T : struct, IComponent
    {
        var found = new List<Entity>();
        foreach (var chunk in world.Query<T>().Chunks)
            foreach (var entity in chunk.Entities) found.Add(entity);
        return found;
    }

    /// <summary>
    /// Gives the mesh or model under a point a collider when it has none, so a character put on it doesn't fall through: the floor
    /// of a new project is only a picture of one.
    /// </summary>
    private static void MakeGroundSolid(EditorContext context, Vector3 at)
    {
        if (context.State.Ui is not { } ui || !ui.Picking.SurfaceEntity(at + new Vector3(0, 0.5f, 0), -Vector3.UnitY, 1f, out var ground)) return;
        for (var e = ground; e.IsAlive; e = e.Parent)
            if (e.Has<CharacterController3D>()) return; // on somebody's head: a body in their own body would throw them about
        if (!ground.Has<Authored>() || Authoring.IsLinkedContent(ground) || ground.Has<Collider3D>() || ground.Has<RigidBody3D>() || ground.Has<Terrain>()) return;
        if (ColliderOf(context.App, ground) is not { } collider) return;
        context.SetComponent(ground, collider);
        context.SetComponent(ground, RigidBody3D.Static);
        context.App.Log.Log(Microsoft.Extensions.Logging.LogLevel.Information, default, $"Editor: {context.Label(ground)} had nothing to stand on: it has a collider now", null, static (s, _) => s);
    }

    /// <summary>A collider like the entity's built-in shape or model, or null when it has neither.</summary>
    internal static Collider3D? ColliderOf(App app, Entity entity)
    {
        var assets = app.Resources.Get<AssetServer>();
        var scale = Matrix4x4.Decompose(entity.ComputeWorldMatrix(), out var s, out _, out _) ? s : Vector3.One;
        if (entity.TryGet<ModelRenderer>(out var model) && assets.GetPath(model.Model.Id) is { } file)
        {
            try { return Collider3D.TriangleMesh(CollisionMesh.LoadNow(assets, file), scale); }
            catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException) { return null; }
        }
        if (!entity.TryGet<MeshRenderer>(out var mesh) || assets.GetPath(mesh.Mesh.Id) is not { } path || !path.StartsWith("yeti:mesh/", StringComparison.Ordinal)) return null;
        var query = path.IndexOf('?');
        var shape = path["yeti:mesh/".Length..(query < 0 ? path.Length : query)];
        var values = query < 0 ? [] : path[(query + 1)..].Split('&').Select(static p => p.Split('=')).Where(static p => p.Length == 2)
            .ToDictionary(static p => p[0], static p => float.Parse(p[1], CultureInfo.InvariantCulture));
        float Value(string name, float usual) => values.GetValueOrDefault(name, usual);
        var widest = MathF.Max(scale.X, scale.Z);
        return shape switch
        {
            "cube" => Collider3D.Box(Value("size", 1f) * scale),
            // Flat: a slab under it, so nothing falls through.
            "plane" => Collider3D.Box(new Vector3(Value("width", 1f) * scale.X, 0.5f, Value("depth", 1f) * scale.Z), new Vector3(0, -0.25f, 0)),
            "sphere" => Collider3D.Sphere(Value("radius", 0.5f) * MathF.Max(widest, scale.Y)),
            "capsule" => Collider3D.Capsule(Value("radius", 0.5f) * widest, Value("height", 2f) * scale.Y),
            "cylinder" => Collider3D.Box(new Vector3(Value("radius", 0.5f) * 2f * scale.X, Value("height", 1f) * scale.Y, Value("radius", 0.5f) * 2f * scale.Z)),
            _ => null,
        };
    }
}

/// <summary>Draws what can't be seen otherwise: routes with their points, spawn points and respawn points.</summary>
internal sealed class GameplayGizmo : IEditorGizmo
{
    private static readonly Color RouteColor = new(120, 200, 255), SpawnColor = new(255, 170, 80), RespawnColor = new(110, 220, 150);

    private Query<Route>? _routes;
    private Query<Spawner>? _spawners;
    private Query<RespawnPoint>? _respawns;

    public void Draw(EditorContext context)
    {
        var world = context.App.World;
        _routes ??= world.Query<Route>();
        _spawners ??= world.Query<Spawner>();
        _respawns ??= world.Query<RespawnPoint>();
        foreach (var chunk in _routes.Chunks)
            for (var i = 0; i < chunk.Length; i++) DrawRoute(context, chunk.Entities[i], chunk.Span1[i].Loops);
        foreach (var chunk in _spawners.Chunks)
            foreach (var entity in chunk.Entities)
            {
                if (entity.ChildCount == 0) Dot(context, entity.WorldPosition(), SpawnColor);
                foreach (var point in entity.Children) Dot(context, point.WorldPosition(), SpawnColor);
            }
        foreach (var chunk in _respawns.Chunks)
            foreach (var entity in chunk.Entities) Dot(context, entity.WorldPosition(), RespawnColor);
    }

    private static void DrawRoute(EditorContext context, Entity route, bool loops)
    {
        var points = Route.CountOf(route);
        for (var i = 0; i < points; i++)
        {
            var from = Route.PointOf(route, i);
            Dot(context, from, RouteColor);
            if (i + 1 == points && !loops) break;
            if (context.Viewport.TryWorldToScreen(from, out var a) && context.Viewport.TryWorldToScreen(Route.PointOf(route, (i + 1) % points), out var b)) context.Gui.DrawLine(a, b, RouteColor, 2f);
        }
    }

    private static void Dot(EditorContext context, Vector3 at, Color color)
    {
        if (context.Viewport.TryWorldToScreen(at, out var screen)) context.Gui.DrawCircleFilled(screen, 5f, color);
    }
}

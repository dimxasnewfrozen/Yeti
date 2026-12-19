using System.Numerics;
using Yeti;
using Yeti.Input;
using Yeti.Navigation;
using Yeti.Navigation.Physics3D;
using Yeti.Physics3D;
using Yeti.Scenes;
using Yeti.Scripting;
using Yeti.Streaming;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Sandbox3D;

/// <summary>A dynamic body the sandbox owns: deleted on reset, respawned when it falls off. Palette picks its color.</summary>
public struct Prop : IComponent
{
    /// <summary>The color index, below <see cref="SandboxPlugin.PaletteSize"/>.</summary>
    public int Palette;
}

/// <summary>Marks the goal zone (the static trigger box in <c>goal-zone.scene.json</c>).</summary>
public struct GoalZone : ITag;

/// <summary>Marks the sandbox's flat ground box. With the terrain on, clients don't draw it (the terrain's clearing is the ground).</summary>
public struct SandboxGround : ITag;

/// <summary>How many bodies are inside the goal zone. A resource kept up to date from trigger events.</summary>
public sealed class GoalCount
{
    /// <summary>The number of bodies in the zone.</summary>
    public int Value;
}

/// <summary>Prefabs loaded at startup. A resource; on a server the render components in them are skipped.</summary>
public sealed class Prefabs
{
    /// <summary>The ball prefab.</summary>
    public SceneHandle Ball;
}

/// <summary>
/// The 3D physics sandbox: a ground box, a 30-box pyramid, a few spheres and capsules, and a goal zone that counts
/// what lands in it. Press R ("reset") to rebuild, F5 ("save") to save the props and F9 ("load") to load them back.
/// M17: an obstacle course with a moving platform (<see cref="Course"/>), a hero on a character controller
/// (<see cref="HeroSystem"/>), and walking robots on a navmesh baked at startup from the static colliders
/// (<see cref="Walkers"/>). Identical on client and server.
/// </summary>
public sealed class SandboxPlugin : IPlugin
{
    /// <summary>The seed of the sandbox's random generators (rule 9), and the number of prop colors.</summary>
    public const int Seed = 1234, PaletteSize = 5;

    /// <summary>The collision category of the hero and walkers (foot placement's rays skip it).</summary>
    public const uint CharacterCategory = 2;

    /// <summary>The robot model's scale for the hero (1.8 m) and the walkers (1.5 m).</summary>
    public const float HeroScale = 0.5f, WalkerScale = 0.4f;

    /// <summary>The navmesh shipped as an asset (<c>assets/sandbox.navmesh</c>), used with <see cref="PrebakedNavMesh"/>.</summary>
    public const string NavMeshAsset = "sandbox.navmesh";

    /// <summary>
    /// Load <see cref="NavMeshAsset"/> instead of baking at startup (client and server <c>--prebaked-navmesh</c>). The
    /// server's <c>--save-navmesh &lt;file&gt;</c> writes that file.
    /// </summary>
    public bool PrebakedNavMesh { get; init; }

    /// <summary>M18: spawn the terrain around the sandbox (<c>--terrain</c>; see <see cref="SandboxTerrain"/>). Off by default, so the scene stays as it was.</summary>
    public bool Terrain { get; init; }
    /// <summary>
    /// M18 (<c>--stream</c>): a ring of streamed 16 m cells around the sandbox (<see cref="StreamingWorldAsset"/>), loaded
    /// and unloaded around the hero by the engine's <see cref="WorldStreamer"/>.
    /// </summary>
    public bool Stream { get; init; }

    /// <summary>With <see cref="Stream"/>: load every cell regardless of distance (the server does: it simulates them all).</summary>
    public bool StreamLoadAll { get; init; }

    /// <summary>The streamed world: cells around the sandbox, each a copy of <c>streamcell.scene.json</c> placed at its cell.</summary>
    public const string StreamingWorldAsset = "stream.streaming.data.json";
    /// <summary>Prop sizes in meters, and the height below which a fallen body respawns.</summary>
    public const float BoxSize = 1f, SphereRadius = 0.5f, CapsuleRadius = 0.3f, CapsuleHeight = 1.4f, KillY = -20f;
    /// <summary>The goal zone's center and size.</summary>
    public static readonly Vector3 GoalCenter = new(7f, 1f, 0f), GoalSize = new(4f, 2f, 4f);
    /// <summary>The ground box's size.</summary>
    public static readonly Vector3 GroundSize = new(30f, 1f, 30f);

    /// <summary>The ball prefab, relative to <c>AssetServer.Root</c> (<c>&lt;bin&gt;/assets</c>).</summary>
    public const string BallPrefab = "ball.scene.json";

    /// <summary>The goal zone prefab: a static trigger box with a <see cref="GoalZoneCounter"/> script.</summary>
    public const string GoalZonePrefab = "goal-zone.scene.json";

    /// <summary>Where F5 saves the props: the working directory, not the asset root, so saving never triggers a hot reload.</summary>
    public static string SavePath => Path.GetFullPath("sandbox-save.scene.json");

    /// <inheritdoc/>
    public void Build(App app)
    {
        var actions = app.Resources.Get<InputActions>();
        var reset = actions.Button("reset").Bind(Key.R);
        var save = actions.Button("save").Bind(Key.F5);
        var load = actions.Button("load").Bind(Key.F9);
        var prefabs = app.Resources.Insert(new Prefabs());
        var scenes = app.Resources.Get<Scenes>();
        app.Resources.Insert(new GoalCount()); // kept by the goal zone prefab's GoalZoneCounter script
        app.AddPlugin(new Physics3DPlugin());
        app.AddPlugin(new ChainPlugin()); // M11: a ball-socket chain, C spawns more (Chain.cs)
        // M17: navigation, baked from the static colliders through the physics bridge. The agent size matches the walkers.
        app.AddPlugin(new NavigationPlugin(new NavigationConfig
        {
            NavMesh = new NavMeshSettings { AgentRadius = Walkers.Radius, AgentHeight = Walkers.Height, AgentMaxClimb = 0.3f },
        }));
        app.AddPlugin(new NavigationPhysics3DPlugin()); // its startup adds the collider source before ours bakes
        if (Stream) app.AddPlugin(new WorldStreamingPlugin()); // M18
        if (Stream && Terrain) app.AddSystem(Phase.Update, new CellsOnTerrainSystem()); // M18: streamed cells follow the hills
        var physics = app.Resources.Get<PhysicsWorld3D>();
        var navMesh = app.Resources.Get<NavMesh3D>();
        var rng = new Random(Seed);

        app.AddSystem(Phase.FixedUpdate, new ResetSystem(reset, rng), SystemOrder.BeforePhysics);
        app.AddSystem(Phase.FixedUpdate, new SaveLoadSystem(save, load, scenes), SystemOrder.BeforePhysics);
        app.AddSystem(Phase.FixedUpdate, new FallRespawnSystem(physics, rng));
        // M17: platforms set their velocity before the step; the walkers' brains pick destinations before the navigation
        // system plans (NavigationConfig.AgentSystemOrder, BeforePhysics - 100); characters move after the step, so they
        // ride platforms where this step put them.
        app.AddSystem(Phase.FixedUpdate, new PlatformSystem(physics), SystemOrder.BeforePhysics);
        app.AddSystem(Phase.FixedUpdate, new WalkerBrainSystem(navMesh, new Random(Seed + 1)), SystemOrder.BeforePhysics - 200);
        app.AddSystem(Phase.FixedUpdate, new HeroSystem(physics));
        app.AddSystem(Phase.FixedUpdate, new WalkerMoveSystem(physics));
        app.OnStartup(a =>
        {
            // The ground's top sits 1 cm below y = 0, so a client's grid on the XZ plane doesn't z-fight with it.
            a.World.CreateEntity(new Transform3D(new Vector3(0, -GroundSize.Y / 2 - 0.01f, 0)), RigidBody3D.Static, Collider3D.Box(GroundSize)).AddTag<SandboxGround>();
            // The goal zone is a prefab placed as a linked instance; its script keeps GoalCount. The handle stays loaded,
            // like the ball's, since a linked instance follows its source scene.
            var zone = scenes.Spawn(scenes.Load(GoalZonePrefab), a.World, default, SpawnOptions.Linked);
            zone.Get<Transform3D>().Position = GoalCenter;
            SpawnProps(a.World, rng);
            Course.Spawn(a.World);
            var hero = HeroSystem.Spawn(a.World);
            if (Stream)
            {
                // M18: the hero keeps the cells around it loaded; the world's layout is a data asset.
                hero.AddTag<StreamingSource>();
                var data = a.Resources.Get<Yeti.Assets.DataAssets>();
                var streamer = a.Resources.Get<WorldStreamer>();
                streamer.LoadAll = StreamLoadAll;
                streamer.Use(data.Get(data.LoadNow<StreamingWorld>(StreamingWorldAsset)));
            }
            Walkers.Spawn(a.World);
            SpawnNavigationExtras(a.World);
            if (Terrain) SandboxTerrain.Spawn(a.World, a.Resources.Get<Yeti.Assets.AssetServer>()); // before the bake, which includes it
            if (PrebakedNavMesh)
            {
                // The second path: a navmesh baked earlier and saved (Sandbox3D.Server --save-navmesh), loaded as an asset.
                // The handle is kept for the whole run; Use follows its hot reloads.
                var assets = a.Resources.Get<Yeti.Assets.AssetServer>();
                navMesh.Use(Yeti.Navigation.NavMeshAsset.Load(assets, NavMeshAsset), assets);
            }
            else
            {
                // Bake on a background thread: collecting the colliders happens now, the bake doesn't hold up a frame,
                // and the result is swapped in at the start of the frame after it finishes. Walkers start patrolling on a
                // fixed step regardless (Walkers.PatrolStartTick), so the bake's timing can't change their choices.
                navMesh.BakeAsync();
            }
            // Kept loaded for the whole run: the client spawns one per shot, and the loaded prefab is what holds the
            // ball's assets (its mesh) while balls exist (D-022).
            prefabs.Ball = scenes.Load(BallPrefab);
        });
    }

    /// <summary>
    /// What the navmesh needs beyond the static colliders: carved holes where the dynamic pyramid and the goal zone
    /// stand (so walkers go around them instead of through), and a one-way drop off the deck's far side.
    /// </summary>
    public static void SpawnNavigationExtras(World world)
    {
        world.CreateEntity(new Transform3D(Vector3.Zero), NavObstacle.Box(new Vector3(4.4f, 4.4f, 4.4f)) with { Offset = new Vector3(0, 2.2f, 0) });
        world.CreateEntity(new Transform3D(GoalCenter with { Y = 0 }), NavObstacle.Box(GoalSize) with { Offset = new Vector3(0, GoalSize.Y / 2, 0) });
        var deckEdge = new Vector3(Course.DeckCenter.X - Course.DeckSize.X / 2, Course.DeckHeight, Course.DeckCenter.Z);
        world.CreateEntity(new Transform3D(deckEdge), new NavOffMeshLink(new Vector3(0.3f, 0, 0), new Vector3(-1.4f, -Course.DeckHeight, 0), bidirectional: false));
    }

    /// <summary>Spawns the pyramid, spheres and capsules. The layout is fixed; the seeded generator only picks colors and jitter.</summary>
    public static void SpawnProps(World world, Random rng)
    {
        const float gap = 0.04f;
        // A square pyramid 4 boxes wide: 16 + 9 + 4 + 1 = 30 boxes.
        for (var level = 0; level < 4; level++)
        {
            var n = 4 - level;
            for (var i = 0; i < n; i++)
                for (var k = 0; k < n; k++)
                {
                    var p = new Vector3(i - (n - 1) / 2f, 0, k - (n - 1) / 2f) * (BoxSize + gap);
                    p.Y = BoxSize / 2 + level * BoxSize;
                    Spawn(world, p, Quaternion.Identity, Collider3D.Box(new Vector3(BoxSize)), rng.Next(PaletteSize));
                }
        }
        // Spheres and a capsule drop into the goal; two more capsules tumble beside the pyramid.
        for (var i = 0; i < 4; i++)
            Spawn(world, GoalCenter + new Vector3(i % 2 * 1.8f - 0.9f, 2 + Jitter(rng, 0.5f), i / 2 * 1.8f - 0.9f), Quaternion.Identity,
                Collider3D.Sphere(SphereRadius) with { Restitution = 0.2f }, rng.Next(PaletteSize))
                .Get<RigidBody3D>().AngularDamping = 3f; // spheres would otherwise roll away forever
        for (var i = 0; i < 3; i++)
        {
            var at = i == 0 ? GoalCenter + new Vector3(0, 8, 0) : new Vector3(-4, 2 + 2 * i, -2 + 4 * (i - 1));
            Spawn(world, at, Quaternion.CreateFromYawPitchRoll(Jitter(rng, 1.5f), 0.4f, 0.8f),
                Collider3D.Capsule(CapsuleRadius, CapsuleHeight), rng.Next(PaletteSize));
        }
    }

    /// <summary>Spawns one dynamic prop with interpolation, so it renders smoothly between fixed steps.</summary>
    public static Entity Spawn(World world, Vector3 position, Quaternion rotation, Collider3D collider, int palette) =>
        world.CreateEntity(new Transform3D(position, rotation), RigidBody3D.Dynamic, collider, new Prop { Palette = palette })
            .EnableInterpolation();

    internal static float Jitter(Random rng, float range) => (rng.NextSingle() * 2 - 1) * range;
}

/// <summary>On "reset", deletes every prop (and anything hung under it) and spawns the layout again.</summary>
public sealed class ResetSystem(InputAction reset, Random rng) : QuerySystem<Prop>
{
    private CommandBuffer _commands = null!;

    /// <inheritdoc/>
    protected override void OnAttach() => _commands = World.CreateCommandBuffer();

    /// <inheritdoc/>
    protected override void OnUpdate()
    {
        if (!reset.WasPressedFixed) return;
        foreach (var chunk in Query.Chunks)
            foreach (var id in chunk.Entities.Ids)
                _commands.DeleteTree(id);
        _commands.Playback();
        SandboxPlugin.SpawnProps(World, rng);
    }
}

/// <summary>
/// F5 saves every <see cref="Prop"/> (with its subtree) to <see cref="SandboxPlugin.SavePath"/>; F9 deletes the props
/// and spawns that file. Velocities live in the physics engine, not in components, so loaded props start at rest.
/// </summary>
public sealed class SaveLoadSystem(InputAction save, InputAction load, Scenes scenes) : GameSystem
{
    private CommandBuffer _commands = null!;

    /// <inheritdoc/>
    protected override void OnAttach() => _commands = World.CreateCommandBuffer();

    /// <inheritdoc/>
    protected override void OnUpdate()
    {
        if (save.WasPressedFixed) Save(World, scenes);
        if (load.WasPressedFixed) Load(World, scenes, _commands);
    }

    /// <summary>Saves the props; returns how many.</summary>
    public static int Save(World world, Scenes scenes)
    {
        var props = new List<Entity>();
        foreach (var chunk in world.Query<Prop>().Chunks)
            for (var i = 0; i < chunk.Length; i++)
                props.Add(chunk.Entities[i]);
        scenes.Save(world, SandboxPlugin.SavePath, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(props));
        return props.Count;
    }

    /// <summary>Replaces the props with the saved ones; returns false if nothing was saved yet.</summary>
    public static bool Load(World world, Scenes scenes, CommandBuffer commands)
    {
        if (!File.Exists(SandboxPlugin.SavePath)) return false;
        foreach (var chunk in world.Query<Prop>().Chunks)
            foreach (var id in chunk.Entities.Ids)
                commands.DeleteTree(id);
        commands.Playback();

        var scene = scenes.Load(SandboxPlugin.SavePath);
        // SpawnAll keeps the props top-level instead of wrapping several of them in a new root.
        var roots = new Entity[scenes.Get(scene).RootCount];
        scenes.SpawnAll(scene, world, roots);
        // Released right away, which D-022 allows only because everything the file names is held elsewhere for the whole
        // run: prop meshes by the client's Meshes cache (the same yeti:mesh/... paths AttachVisualsSystem creates), and
        // the shot balls' mesh by the ball prefab in Prefabs, which is never released. The file has no other assets.
        // Releasing matters here: the file is outside the asset root (no hot reload), so a cached copy would go stale
        // after the next F5. If props ever reference assets nobody else holds (e.g. a loaded texture), keep this handle
        // until the next load instead.
        scenes.Release(scene);
        return true;
    }
}

/// <summary>
/// On the goal zone prefab: counts bodies entering and leaving it. Physics raises the trigger events on the zone's
/// scripts right after each step. Deleted bodies still report their exit. Each zone keeps its own share of the count
/// and takes it back when its script is destroyed, so a zone recreated by a prefab reload (whose new trigger reports
/// enters for the bodies already inside) doesn't count them twice.
/// </summary>
public sealed class GoalZoneCounter : Script, IScriptHandler<TriggerEnter3D>, IScriptHandler<TriggerExit3D>
{
    // The props inside, by entity id: only props count (M17: the hero and walkers have kinematic bodies too).
    private readonly HashSet<int> _inside = [];

    /// <inheritdoc/>
    public void OnEvent(in TriggerEnter3D e)
    {
        if (!e.SelfIsTrigger || !e.Other.IsAlive || !e.Other.Has<Prop>() || !_inside.Add(e.Other.Id)) return;
        GetResource<GoalCount>().Value++;
    }

    /// <inheritdoc/>
    public void OnEvent(in TriggerExit3D e)
    {
        if (!e.SelfIsTrigger || !_inside.Remove(e.Other.Id)) return; // deleted bodies still report their exit
        GetResource<GoalCount>().Value--;
    }

    /// <inheritdoc/>
    public override void OnDestroy()
    {
        GetResource<GoalCount>().Value -= _inside.Count;
        _inside.Clear();
    }
}

/// <summary>A prop that falls below <see cref="SandboxPlugin.KillY"/> drops back in above the pyramid, at rest.</summary>
public sealed class FallRespawnSystem(PhysicsWorld3D physics, Random rng) : QuerySystem<Transform3D, Prop>
{
    /// <inheritdoc/>
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var t = ref chunk.Span1[i];
                if (t.Position.Y > SandboxPlugin.KillY) continue;
                var entity = chunk.Entities[i];
                var at = new Vector3(SandboxPlugin.Jitter(rng, 1f), 9f, SandboxPlugin.Jitter(rng, 1f));
                entity.Teleport(t with { Position = at, Rotation = Quaternion.Identity }); // keeps the scale
                physics.SetVelocity(entity, Vector3.Zero);
                physics.SetAngularVelocity(entity, Vector3.Zero);
            }
    }
}

/// <summary>
/// M18, with <c>--stream</c> and <c>--terrain</c> together: the streamed cells were made for flat ground, so as each one
/// loads, its flat tile is dropped (the terrain is the ground there) and everything else is lifted onto the terrain
/// under it (<see cref="TerrainQueries"/>). Runs on clients and servers alike, so both agree.
/// </summary>
public sealed class CellsOnTerrainSystem : GameSystem
{
    private Query<SceneMember, Transform3D> _members = null!;
    private CommandBuffer _commands = null!;

    /// <inheritdoc />
    protected override void OnAttach()
    {
        _members = World.Query<SceneMember, Transform3D>();
        _commands = World.CreateCommandBuffer();
    }

    /// <inheritdoc />
    protected override void OnUpdate()
    {
        var streamer = App.Resources.Get<WorldStreamer>();
        var terrains = App.Resources.Get<TerrainQueries>();
        foreach (ref readonly var e in streamer.Events)
        {
            if (e.Kind != StreamingEventKind.Loaded) continue;
            var instance = e.Instance.Id;
            foreach (var chunk in _members.Chunks)
                for (var i = 0; i < chunk.Length; i++)
                {
                    if (chunk.Span1[i].Instance != instance) continue;
                    var entity = chunk.Entities[i];
                    if (entity.TryGet<Name>(out var name) && name.Value == "Tile")
                    {
                        _commands.DeleteEntity(entity.Id);
                        continue;
                    }
                    var t = chunk.Span2[i];
                    if (terrains.SampleHeight(t.Position, out var ground)) entity.Teleport(t with { Position = t.Position + new Vector3(0, ground, 0) });
                }
        }
        _commands.Playback();
    }
}

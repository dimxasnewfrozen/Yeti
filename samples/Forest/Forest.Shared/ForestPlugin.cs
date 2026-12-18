using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.AI;
using Yeti.AI.Navigation;
using Yeti.Assets;
using Yeti.Atmosphere;
using Yeti.Combat;
using Yeti.Dialogue;
using Yeti.Interaction;
using Yeti.Localization;
using Yeti.Navigation;
using Yeti.Navigation.Physics3D;
using Yeti.Physics3D;
using Yeti.Scatter;
using Yeti.Scenes;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Forest;

/// <summary>The slice's settings: what differs between the client, the server and the editor.</summary>
public sealed class ForestConfig
{
    /// <summary>Load <see cref="ForestPlugin.MainScene"/> at startup (off when the editor opens it instead).</summary>
    public bool LoadScene { get; init; } = true;

    /// <summary>
    /// Run attack windows from the robot's clip timing (<see cref="AnimationTiming"/>) instead of animation events: a
    /// server, which doesn't animate, turns the same hitboxes on and off on the same ticks.
    /// </summary>
    public bool TimedAttacks { get; init; }

    /// <summary>Real seconds the game freezes when the player lands a hit (0: no hit-stop, e.g. on a server).</summary>
    public float HitStopSeconds { get; init; } = 0.07f;

    /// <summary>The locale to start in (<c>null</c>: English).</summary>
    public string? Locale { get; init; }

    /// <summary>Load <see cref="ForestPlugin.NavMeshAsset"/> instead of baking at startup (falls back to baking if it's missing).</summary>
    public bool PrebakedNavMesh { get; init; }
}

/// <summary>
/// The Forest vertical slice's gameplay: a third-person action RPG in a forest, on Yeti's engine packages only. Adds
/// physics, navigation, AI, combat, interaction, dialogue and localization, and the game's own systems (the player,
/// the enemies' behaviours, damage, the quest, the day clock, saves). Headless: the client, the server and the editor
/// all add it.
/// </summary>
public sealed class ForestPlugin(ForestConfig? config) : IPlugin
{
    /// <summary>The level, relative to the asset root.</summary>
    public const string MainScene = "forest.scene.json";

    /// <summary>The enemies' behaviour tree.</summary>
    public const string EnemyTree = "enemy.bt.data.json";

    /// <summary>The navmesh baked ahead of time (<c>Forest.Server --save-navmesh</c>), for <see cref="ForestConfig.PrebakedNavMesh"/>.</summary>
    public const string NavMeshAsset = "forest.navmesh";

    /// <summary>The robot model and its clips (the server reads only the clips' timing).</summary>
    public const string RobotModel = "robot.glb";

    /// <summary>Collision categories (bit flags): characters, the hut (its walls fade instead of blocking the camera), trees.</summary>
    public const uint CharacterCategory = 1u << 1, HutCategory = 1u << 4, TreeCategory = 1u << 5;

    /// <summary>Combat teams: hitboxes don't hit their own team.</summary>
    public const int PlayerTeam = 1, EnemyTeam = 2;

    /// <summary>The robots' size: the model is 3.6 units tall, the player and NPC are drawn at 1.8 m, the enemies at 2 m.</summary>
    public const float PlayerScale = 0.5f, EnemyScale = 0.55f;

    /// <summary>The navmesh's agent: as wide as the enemies' capsules, climbing what their controllers climb.</summary>
    public static NavMeshSettings NavMeshSettings => new()
    {
        AgentRadius = 0.4f, AgentHeight = 1.8f, AgentMaxClimb = 0.35f, AgentMaxSlope = 40f, CellSize = 0.3f, CellHeight = 0.15f,
    };

    /// <summary>The default settings (the editor creates the plugin this way).</summary>
    public ForestPlugin() : this(null) { }

    /// <summary>The settings in use.</summary>
    public ForestConfig Config { get; } = config ?? new ForestConfig();

    /// <inheritdoc />
    public void Build(App app)
    {
        app.AddPlugin(new Physics3DPlugin());
        app.AddPlugin(new NavigationPlugin(new NavigationConfig { NavMesh = NavMeshSettings }));
        app.AddPlugin(new NavigationPhysics3DPlugin()); // also bakes every scattered tree's collider (ScatterNavGeometrySource)
        app.AddPlugin(new AIPlugin(new AIConfig { TreeTickRate = 20 }));
        app.AddPlugin(new AINavigationPlugin());
        app.AddPlugin(new CombatPlugin());
        app.AddPlugin(new InteractionPlugin());
        app.AddPlugin(new LocalizationPlugin(new LocalizationConfig { Locale = Config.Locale }));
        app.AddPlugin(new DialoguePlugin());

        var game = app.Resources.Insert(new ForestGame());
        var feed = app.Resources.Insert(new CombatFeed());
        var clock = app.Resources.Insert(new DayClock());
        var physics = app.Resources.Get<PhysicsWorld3D>();

        // Behaviours are game code; the tree asset arranges them.
        var behaviours = app.Resources.Get<BehaviourRegistry>();
        behaviours.RegisterAction<NextWaypoint>("NextWaypoint");
        behaviours.RegisterAction<Punch>("Punch");

        // Sight and interaction both look through the level (terrain, hut, trees), not through characters.
        LineOfSightTest sight = (from, to, target) =>
            !physics.Raycast(from, to - from, Vector3.Distance(from, to), ~CharacterCategory, out _);
        app.Resources.Get<AIPerception>().LineOfSight = sight;
        var finder = app.Resources.Get<InteractionFinder>();
        finder.EyeOffset = new Vector3(0, 1.4f / PlayerScale, 0); // the player's space is scaled
        finder.FacingAngle = 100f;
        finder.AngleWeight = 0.5f;
        finder.LineOfSight = sight;
        finder.RequireLineOfSight = true;

        var assets = app.Resources.Get<AssetServer>();
        var timing = Config.TimedAttacks ? new AttackTiming() : null;
        if (timing != null) app.Resources.Insert(timing);

        app.AddSystem(Phase.FixedUpdate, new SaveLoadSystem(game), SystemOrder.BeforePhysics - 500);
        app.AddSystem(Phase.FixedUpdate, new WorldSetupSystem(game, Config), SystemOrder.BeforePhysics - 400);
        app.AddSystem(Phase.FixedUpdate, new InteractSystem(game, finder), SystemOrder.BeforePhysics - 50);
        app.AddSystem(Phase.FixedUpdate, new PlayerSystem(game, physics, app.Resources.Get<AIPerception>(), app.Resources.Get<Hitboxes>()));
        app.AddSystem(Phase.FixedUpdate, new EnemyMoveSystem(physics, app.Resources.Get<Hitboxes>()));
        if (timing != null) app.AddSystem(Phase.FixedUpdate, new AttackTimingSystem(timing, app.Resources.Get<Hitboxes>()), SystemOrder.Late - 10);
        app.AddSystem(Phase.FixedUpdate, new DamageSystem(game, feed, app.Resources.Get<Hitboxes>(), app.Resources.Get<HitStop>(), Config), SystemOrder.Late + 10);
        app.AddSystem(Phase.FixedUpdate, new DayClockSystem(clock));
        // Dialogue events are per frame (cleared in First), so the quest reacts to them in Update.
        app.AddSystem(Phase.Update, new QuestSystem(game));

        app.OnStartup(a =>
        {
            if (timing != null) timing.Load(assets, a.Log);
            if (!Config.LoadScene) return;
            var scenes = a.Resources.Get<Scenes>();
            try
            {
                game.Scene = scenes.Load(MainScene);
            }
            catch (Exception e) when (e is FileNotFoundException or InvalidDataException)
            {
                a.Log.LogError("Forest: no level ({Message}); run Forest.Client --build-world to make it", e.Message);
                return;
            }
            var roots = new Entity[scenes.Get(game.Scene).RootCount];
            scenes.SpawnAll(game.Scene, a.World, roots);
            game.LevelRoots.AddRange(roots);
            game.Generation++;
            WorldSetupSystem.Prepare(a.World, game);
        });
    }
}

/// <summary>
/// The game's state that isn't in components: the entities it keeps finding, the conversation in progress, the
/// inventory. A resource; <see cref="ForestSaves"/> writes and reads it.
/// </summary>
public sealed class ForestGame
{
    /// <summary>The loaded level (kept loaded: it holds the prefabs' assets).</summary>
    public SceneHandle Scene;

    /// <summary>The player, the quest-giver and the gear (found by <see cref="WorldSetupSystem"/>; not alive until then).</summary>
    public Entity Player, Npc, Gear;

    /// <summary>The conversation in progress, if any (the player stands still meanwhile).</summary>
    public DialogueSession? Talk;

    /// <summary>The conversation's asset, loaded once.</summary>
    public DataAsset<DialogueAsset> Dialogue;

    /// <summary>The player's items, by id (the client shows them in a grid).</summary>
    public readonly List<string> Inventory = [];

    /// <summary>Grows whenever <see cref="Inventory"/> changes.</summary>
    public int InventoryVersion;


    /// <summary>The level's top-level entities (what <see cref="SaveLoadSystem"/> deletes before spawning it again).</summary>
    public readonly List<Entity> LevelRoots = [];

    /// <summary>Grows each time the level is (re)spawned, so the client knows to re-attach its cameras and goals.</summary>
    public int Generation;

    /// <summary>A save to apply on the next fixed step (<see cref="ForestSaves.Load"/>).</summary>
    public ForestSaveData? PendingLoad;

    /// <summary>Whether the navmesh has been requested (baked or loaded).</summary>
    public bool NavMeshRequested;

    /// <summary>How many enemies were defeated this session (the smoke flow checks it).</summary>
    public int Defeats;

    /// <summary>Adds an item.</summary>
    public void Give(string item)
    {
        Inventory.Add(item);
        InventoryVersion++;
    }

    /// <summary>Removes an item; false if the player doesn't have it.</summary>
    public bool Take(string item)
    {
        if (!Inventory.Remove(item)) return false;
        InventoryVersion++;
        return true;
    }
}

/// <summary>Quest flags: globals in the dialogue variables, so the conversation and the game read the same values (and saves keep them).</summary>
public static class Quest
{
    /// <summary>The player agreed to look for the gear.</summary>
    public const string Accepted = "gear_quest";

    /// <summary>The player picked the gear up.</summary>
    public const string Found = "gear_found";

    /// <summary>The player gave it back.</summary>
    public const string Returned = "gear_returned";

    /// <summary>The gear's inventory id, and the reward's.</summary>
    public const string GearItem = "golden_gear", RewardItem = "bolts";

    /// <summary>Where the quest stands: 0 not started, 1 looking, 2 found, 3 done.</summary>
    public static int Stage(DialogueVariables vars) =>
        vars.GetGlobal(Returned).AsBool ? 3 : vars.GetGlobal(Found).AsBool ? 2 : vars.GetGlobal(Accepted).AsBool ? 1 : 0;
}

/// <summary>The game's day clock (the engine never advances <see cref="TimeOfDay"/>): a game hour every 30 s, faster on request.</summary>
public sealed class DayClock
{
    /// <summary>Game hours per real second at normal speed.</summary>
    public float HoursPerSecond { get; set; } = 1f / 30f;

    /// <summary>How much faster while <see cref="Fast"/> is on (the client's T key holds it).</summary>
    public float FastFactor { get; set; } = 40f;

    /// <summary>Speed the day up.</summary>
    public bool Fast { get; set; }
}

/// <summary>Advances every <see cref="TimeOfDay"/> in the fixed step (so it pauses with the game).</summary>
public sealed class DayClockSystem(DayClock clock) : QuerySystem<TimeOfDay>
{
    /// <inheritdoc />
    protected override void OnUpdate()
    {
        var hours = Delta * clock.HoursPerSecond * (clock.Fast ? clock.FastFactor : 1f);
        foreach (var chunk in Query.Chunks)
            foreach (ref var t in chunk.Span1)
                t.Hours = (t.Hours + hours) % 24f;
    }
}

/// <summary>
/// Once the level is in: takes the characters out of their linked prefab instances (a character controller must be a
/// root entity, and a linked instance's content sits under its link), gives each enemy its patrol route, finds the
/// player, the NPC and the gear, and bakes the navmesh from the terrain, the hut and every scattered tree. Runs each
/// fixed step but only acts on what is new, so it also handles a level the editor opened before Play.
/// </summary>
public sealed class WorldSetupSystem(ForestGame game, ForestConfig config) : GameSystem
{
    /// <inheritdoc />
    protected override void OnUpdate()
    {
        Prepare(World, game);
        if (game.NavMeshRequested || !game.Player.IsAlive || World.Query<Terrain>().Count == 0) return;

        // The navmesh: terrain, static colliders (the hut) and the forest's trees and rocks, baked in the background.
        var navMesh = Resources.Get<NavMesh3D>();
        game.NavMeshRequested = true;
        if (config.PrebakedNavMesh)
        {
            // The shipped navmesh (Forest.Server --save-navmesh); Use follows its hot reloads.
            var assets = Resources.Get<AssetServer>();
            try
            {
                navMesh.Use(NavMeshAsset.Load(assets, ForestPlugin.NavMeshAsset), assets);
                App.Log.LogInformation("Forest: navmesh loaded from {Path}", ForestPlugin.NavMeshAsset);
                return;
            }
            catch (Exception e) when (e is FileNotFoundException or InvalidDataException)
            {
                App.Log.LogWarning("Forest: no prebaked navmesh ({Message}); baking", e.Message);
            }
        }
        navMesh.BakeAsync();
        App.Log.LogInformation("Forest: navmesh baking in the background");
    }

    /// <summary>Takes new characters out of their links and finds the player, the NPC and the gear. Structural changes: not inside a query loop.</summary>
    public static void Prepare(World world, ForestGame game)
    {
        List<Entity>? detach = null;
        foreach (var chunk in world.Query<Transform3D, CharacterController3D>().WithTag<SceneLinkContent>().Chunks)
            for (var i = 0; i < chunk.Length; i++) (detach ??= []).Add(chunk.Entities[i]);
        if (detach != null)
            foreach (var e in detach) Detach(e);
        if (!game.Player.IsAlive) game.Player = First<Player>(world);
        if (!game.Npc.IsAlive) game.Npc = First<Npc>(world);
        if (!game.Gear.IsAlive) game.Gear = First<GearPickup>(world);
    }

    private static Entity First<T>(World world) where T : struct, IComponent
    {
        foreach (var chunk in world.Query<T>().Chunks)
            if (chunk.Length > 0) return chunk.Entities[0];
        return default;
    }

    private static void Detach(Entity e)
    {
        var link = e.Parent;
        Matrix4x4.Decompose(e.ComputeWorldMatrix(), out var scale, out var rotation, out var position);
        var name = link.IsAlive && link.TryGet<Name>(out var n) ? n.Value : null;
        if (link.IsAlive) link.RemoveChild(e);
        e.RemoveTag<SceneLinkContent>();
        e.Teleport(new Transform3D(position, rotation, scale));
        e.Add(new SpawnedFrom { Name = name });
        if (link.IsAlive && link.Has<SceneLink>()) link.DeleteTree();
        if (!e.TryGet<Enemy>(out var enemy)) return;
        // The route whose first point is nearest to where the enemy was placed.
        var at = new Vector2(position.X, position.Z);
        var best = float.MaxValue;
        for (var r = 0; r < ForestLayout.PatrolRoutes.Length; r++)
        {
            var d = Vector2.DistanceSquared(at, ForestLayout.PatrolRoutes[r][0]);
            if (d < best) (best, enemy.Route) = (d, r);
        }
        e.Get<Enemy>() = enemy;
    }
}
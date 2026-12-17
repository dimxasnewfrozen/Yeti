using Microsoft.Extensions.Logging;
using System.Numerics;
using Yeti;
using Yeti.Input;
using Yeti.Physics2D;
using Yeti.Scenes;
using Yeti.Tiled;
using Yeti.Transforms;

namespace Platformer;

/// <summary>
/// Builds a level whenever a level scene switches in (Tiled map, colliders, coins, goal, player) and runs the platforming
/// rules at the fixed rate. Identical on client and server; which scene loads when is up to the game (the client's menus,
/// or the server's startup).
/// </summary>
public sealed class PlatformerPlugin : IPlugin
{
    /// <summary>Asset paths, relative to <c>AssetServer.Root</c> (<c>&lt;bin&gt;/assets</c>).</summary>
    public const string Level1 = "level1.scene.json", CoinPrefab = "coin.scene.json";

    /// <summary>The wobbly plank's size in pixels; it bridges a 3-tile pit with a little room to tip.</summary>
    public static readonly Vector2 PlankSize = new(44, 8);

    public void Build(App app)
    {
        var actions = app.Resources.Get<InputActions>();
        var move = actions.Axis("move").BindKeys(Key.A, Key.D).BindKeys(Key.Left, Key.Right).Bind(GamepadAxis.LeftX);
        var jump = actions.Button("jump").Bind(Key.Space).Bind(Key.W).Bind(Key.Up).Bind(GamepadButton.RightFaceDown);
        var level = app.Resources.Insert(new Level());
        var score = app.Resources.Insert(new Score());
        var events = app.Resources.Insert(new GameEvents());

        app.AddPlugin(new TiledPlugin());
        app.AddPlugin(new Physics2DPlugin(new Physics2DConfig { Gravity = new Vector2(0, 1400), PixelsPerMeter = 16 }));
        var physics = app.Resources.Get<PhysicsWorld2D>();
        var collisions = app.Resources.Get<CollisionEvents2D>();
        // The builder reacts to SceneManager.Events, which the manager fills in First.
        app.AddSystem(Phase.PreUpdate, new LevelBuilderSystem(app, level, score, events));
        // Movement feeds the physics step; pickups, the goal and respawn run after it and see its collision events.
        app.AddSystem(Phase.FixedUpdate, new PlayerMovementSystem(move, jump, physics, level, events), SystemOrder.BeforePhysics);
        app.AddSystem(Phase.FixedUpdate, new CoinPickupSystem(score, collisions, events));
        app.AddSystem(Phase.FixedUpdate, new GoalSystem(level, collisions, events));
        app.AddSystem(Phase.FixedUpdate, new FallRespawnSystem(level, physics));
    }
}

/// <summary>Builds the level for each level scene the scene manager switches in, and resets <see cref="Level"/> for others.</summary>
public sealed class LevelBuilderSystem(App app, Level level, Score score, GameEvents events) : GameSystem
{
    private SceneManager _manager = null!;
    private Scenes _scenes = null!;
    private TileMaps _maps = null!;
    private SceneHandle _coin;
    private Query<LevelDef, SceneMember> _defs = null!;
    private readonly List<Entity> _coinSpots = [];

    protected override void OnAttach()
    {
        _manager = app.Resources.Get<SceneManager>();
        _scenes = app.Resources.Get<Scenes>();
        _maps = app.Resources.Get<TileMaps>();
        _defs = World.Query<LevelDef, SceneMember>();
    }

    protected override void OnUpdate()
    {
        foreach (var ev in _manager.Events)
        {
            if (ev.Kind != SceneEventKind.Loaded || ev.Instance != _manager.Active) continue;
            var def = default(LevelDef);
            var found = false;
            foreach (var chunk in _defs.Chunks)
                for (var i = 0; i < chunk.Length; i++)
                    if (chunk.Span2[i].Instance == ev.Instance.Id) { def = chunk.Span1[i]; found = true; }
            if (found) Build(def, ev.Path);
            else level.Active = false; // the menu, or any other non-level scene
        }
    }

    private void Build(in LevelDef def, string path)
    {
        var world = World;
        if (!_maps.TryGet(def.Map, out var map))
        {
            // A missing or broken .tmx: nothing to build. Report it so the client can go back to the menu.
            var reason = $"its map didn't load ({_maps.GetState(def.Map)})";
            app.Log.LogError("Level {Number} ({Scene}) can't start: {Reason}", def.Number, path, reason);
            level.Active = false;
            events.RaiseLevelFailed(path, reason);
            return;
        }
        level.Active = true;
        level.Completed = false;
        level.Number = def.Number;
        level.ScenePath = path;
        level.Next = def.Next ?? "";
        level.Sky = def.Sky;
        level.Map = _maps.Spawn(world, def.Map, Vector2.Zero);
        level.Size = map.PixelSize;
        var objects = map.ObjectLayers[map.FindObjectLayer("objects")];
        level.Spawn = objects.FindByName("spawn")!.Position;

        // Solid tiles become a few merged static boxes. Everything built here is a root (or under the map root), so the
        // next Single scene load deletes it again (D-028).
        foreach (var rect in map.BuildCollisionRects(map.FindTileLayer("solid")))
            world.CreateEntity(new Transform2D(rect.Center), RigidBody2D.Static, Collider2D.Box(rect.Size));

        // Each Tiled object of class "coin" gets a copy of the coin prefab as its child. The prefab holds the Coin tag and
        // a static trigger; a client's visual child in it (CircleShape, CoinBob) is skipped on the server.
        _coinSpots.Clear();
        world.Query<TiledObjectRef>().ForEach((ref TiledObjectRef obj, Entity e) =>
        {
            if (_maps.GetObject(obj).Class == "coin") _coinSpots.Add(e);
        });
        // Loaded on first use and kept, never released: a loaded prefab is what holds the assets its instances use (D-022).
        if (!_coin.IsValid) _coin = _scenes.Load(PlatformerPlugin.CoinPrefab);
        foreach (var spot in _coinSpots)
            _scenes.Spawn(_coin, world, parent: spot);
        score.LevelCollected = 0;
        score.LevelTotal = _coinSpots.Count;

        // Each Tiled object of class "plank" becomes a wobbly plank over a pit: a board hinged to the world at its center,
        // free to tip a little either way under the player's weight and sprung back to level.
        foreach (var obj in objects.Objects)
        {
            if (obj.Class != "plank") continue;
            var plank = world.CreateEntity(new Transform2D(obj.Position), RigidBody2D.Dynamic,
                    Collider2D.Box(PlatformerPlugin.PlankSize) with { Density = 2f },
                    Joint2D.Revolute(default, Vector2.Zero, obj.Position) with
                    {
                        EnableLimit = true, Lower = -0.35f, Upper = 0.35f,
                        EnableSpring = true, Frequency = 1.5f, DampingRatio = 0.4f,
                    });
            plank.AddTag<Plank>();
            plank.EnableInterpolation();
        }

        if (objects.FindByName("goal") is { } goal)
            world.CreateEntity(new Transform2D(goal.Position), RigidBody2D.Static, Collider2D.Box(new Vector2(12, 32)) with { IsTrigger = true })
                .AddTag<Goal>();

        level.Player = world.CreateEntity(
            new Transform2D(level.Spawn),
            new RigidBody2D(BodyType2D.Dynamic) { FixedRotation = true },
            Collider2D.Box(new Vector2(10, 16)) with { Friction = 0 }, // no friction: walls don't grab the player
            new Player { Facing = 1 });
        level.Player.EnableInterpolation();
        events.RaiseLevelStarted(level);
    }
}

/// <summary>Runs, jumps (with coyote time, jump buffering and variable height) by setting the body's velocity.</summary>
public sealed class PlayerMovementSystem(InputAction move, InputAction jump, PhysicsWorld2D physics, Level level, GameEvents events)
    : QuerySystem<Transform2D, Player>
{
    public const float RunSpeed = 120f, GroundAccel = 1400f, AirAccel = 800f;
    public const float JumpSpeed = 450f, JumpCutSpeed = 160f, CoyoteTime = 0.1f, JumpBufferTime = 0.12f;
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
        {
            var ts = chunk.Span1; var ps = chunk.Span2;
            for (var i = 0; i < ts.Length; i++)
            {
                var entity = chunk.Entities[i];
                ref var p = ref ps[i];
                var v = physics.GetVelocity(entity);

                // Grounded: a short ray down from each bottom corner hits something, and we aren't moving up.
                var feet = ts[i].Position;
                var wasGrounded = p.Grounded;
                p.Grounded = v.Y >= -1f && (Probe(physics, feet + new Vector2(-4, 0)) || Probe(physics, feet + new Vector2(4, 0)));
                if (p.Grounded && !wasGrounded) events.RaiseLanded();
                p.Coyote = p.Grounded ? CoyoteTime : p.Coyote - Delta;
                p.JumpBuffer = jump.WasPressedFixed ? JumpBufferTime : p.JumpBuffer - Delta;

                var input = level.Completed ? 0f : move.Value; // at the goal: let go of the controls
                if (input != 0) p.Facing = MathF.Sign(input);
                var maxChange = (p.Grounded ? GroundAccel : AirAccel) * Delta;
                v.X += Math.Clamp(input * RunSpeed - v.X, -maxChange, maxChange);

                if (p.JumpBuffer > 0 && p.Coyote > 0)
                {
                    v.Y = -JumpSpeed;
                    p.JumpBuffer = p.Coyote = 0;
                    p.Grounded = false;
                    events.RaiseJumped();
                }
                else if (!jump.IsDown && v.Y < -JumpCutSpeed)
                    v.Y = -JumpCutSpeed; // released early: cut the jump short

                physics.SetVelocity(entity, v);
            }
        }
    }

    // The player box is 16 px tall, so its feet are 8 px below the center; look 2 px further.
    private static bool Probe(PhysicsWorld2D physics, Vector2 origin) => physics.Raycast(origin, Vector2.UnitY, 10f, out _);
}

/// <summary>Collects coins the player touched this step (trigger events are valid after the physics step).</summary>
public sealed class CoinPickupSystem(Score score, CollisionEvents2D collisions, GameEvents events) : GameSystem
{
    protected override void OnUpdate()
    {
        foreach (var ev in collisions.TriggerEnter)
        {
            if (!ev.Trigger.IsAlive || !ev.Trigger.HasTag<Coin>() || !ev.Other.Has<Player>()) continue;
            var at = ev.Trigger.Get<WorldMatrix>().Translation;
            ev.Trigger.DeleteTree(); // clients may hang visuals under the coin
            score.Collected++;
            score.LevelCollected++;
            events.RaiseCoinCollected(new Vector2(at.X, at.Y));
        }
    }
}

/// <summary>Touching the goal completes the level once; what happens next is up to the game (the client loads the next level).</summary>
public sealed class GoalSystem(Level level, CollisionEvents2D collisions, GameEvents events) : GameSystem
{
    protected override void OnUpdate()
    {
        foreach (var ev in collisions.TriggerEnter)
        {
            if (level.Completed || !ev.Trigger.IsAlive || !ev.Trigger.HasTag<Goal>() || !ev.Other.Has<Player>()) continue;
            level.Completed = true;
            events.RaiseGoalReached();
        }
    }
}

/// <summary>Falling below the map puts the player back at the spawn point, without interpolation smear.</summary>
public sealed class FallRespawnSystem(Level level, PhysicsWorld2D physics) : QuerySystem<Transform2D, Player>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                if (chunk.Span1[i].Position.Y < level.Size.Y + 32) continue;
                var entity = chunk.Entities[i];
                entity.Teleport(new Transform2D(level.Spawn));
                physics.SetVelocity(entity, Vector2.Zero);
            }
    }
}

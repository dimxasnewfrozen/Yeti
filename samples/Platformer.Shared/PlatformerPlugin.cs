using System.Numerics;
using Yeti;
using Yeti.Input;
using Yeti.Physics2D;
using Yeti.Scenes;
using Yeti.Tiled;
using Yeti.Transforms;

namespace Platformer;

/// <summary>
/// Loads the Tiled level, builds its colliders, spawns the player and runs the platforming rules at the fixed rate.
/// Identical on client and server.
/// </summary>
public sealed class PlatformerPlugin : IPlugin
{
    /// <summary>Asset paths, relative to <c>AssetServer.Root</c> (<c>&lt;bin&gt;/assets</c>).</summary>
    public const string MapPath = "level.tmj", CoinPrefab = "coin.scene.json";

    public void Build(App app)
    {
        var actions = app.Resources.Get<InputActions>();
        var move = actions.Axis("move").BindKeys(Key.A, Key.D).BindKeys(Key.Left, Key.Right).Bind(GamepadAxis.LeftX);
        var jump = actions.Button("jump").Bind(Key.Space).Bind(Key.W).Bind(Key.Up).Bind(GamepadButton.RightFaceDown);
        var level = app.Resources.Insert(new Level());
        var score = app.Resources.Insert(new Score());

        app.AddPlugin(new TiledPlugin());
        app.AddPlugin(new Physics2DPlugin(new Physics2DConfig { Gravity = new Vector2(0, 1400), PixelsPerMeter = 16 }));
        var physics = app.Resources.Get<PhysicsWorld2D>();
        var events = app.Resources.Get<CollisionEvents2D>();
        // Movement feeds the physics step; pickups and respawn run after it and see its collision events.
        app.AddSystem(Phase.FixedUpdate, new PlayerMovementSystem(move, jump, physics), SystemOrder.BeforePhysics);
        app.AddSystem(Phase.FixedUpdate, new CoinPickupSystem(score, events));
        app.AddSystem(Phase.FixedUpdate, new FallRespawnSystem(level, physics));
        app.OnStartup(a => LoadLevel(a, level, score));
    }

    private static void LoadLevel(App app, Level level, Score score)
    {
        var world = app.World;
        var maps = app.Resources.Get<TileMaps>();
        var handle = maps.Load(MapPath);
        var map = maps.Get(handle);
        level.Map = maps.Spawn(world, handle, Vector2.Zero);
        level.Size = map.PixelSize;
        level.Spawn = map.ObjectLayers[map.FindObjectLayer("objects")].FindByName("spawn")!.Position;

        // Solid tiles become a few merged static boxes.
        foreach (var rect in map.BuildCollisionRects(map.FindTileLayer("solid")))
            world.CreateEntity(new Transform2D(rect.Center), RigidBody2D.Static, Collider2D.Box(rect.Size));

        // Each Tiled object of class "coin" gets a copy of the coin prefab as its child. The prefab holds the Coin tag and
        // a static trigger; a client's visual child in it (CircleShape, CoinBob) is skipped on the server.
        var coins = new List<Entity>();
        world.Query<TiledObjectRef>().ForEach((ref TiledObjectRef obj, Entity e) =>
        {
            if (maps.GetObject(obj).Class == "coin") coins.Add(e);
        });
        var scenes = app.Resources.Get<Scenes>();
        // Kept loaded, never released: the coins live as long as the level, and a loaded prefab is what holds the assets
        // its instances use (D-022). Instances hold no references of their own.
        var coin = scenes.Load(CoinPrefab);
        foreach (var spot in coins)
            scenes.Spawn(coin, world, parent: spot);
        score.Total = coins.Count;

        level.Player = world.CreateEntity(
            new Transform2D(level.Spawn),
            new RigidBody2D(BodyType2D.Dynamic) { FixedRotation = true },
            Collider2D.Box(new Vector2(10, 16)) with { Friction = 0 }, // no friction: walls don't grab the player
            new Player { Facing = 1 });
        level.Player.EnableInterpolation();
    }
}

/// <summary>Runs, jumps (with coyote time, jump buffering and variable height) by setting the body's velocity.</summary>
public sealed class PlayerMovementSystem(InputAction move, InputAction jump, PhysicsWorld2D physics) : QuerySystem<Transform2D, Player>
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
                p.Grounded = v.Y >= -1f && (Probe(physics, feet + new Vector2(-4, 0)) || Probe(physics, feet + new Vector2(4, 0)));
                p.Coyote = p.Grounded ? CoyoteTime : p.Coyote - Delta;
                p.JumpBuffer = jump.WasPressedFixed ? JumpBufferTime : p.JumpBuffer - Delta;

                var input = move.Value;
                if (input != 0) p.Facing = MathF.Sign(input);
                var maxChange = (p.Grounded ? GroundAccel : AirAccel) * Delta;
                v.X += Math.Clamp(input * RunSpeed - v.X, -maxChange, maxChange);

                if (p.JumpBuffer > 0 && p.Coyote > 0)
                {
                    v.Y = -JumpSpeed;
                    p.JumpBuffer = p.Coyote = 0;
                    p.Grounded = false;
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
public sealed class CoinPickupSystem(Score score, CollisionEvents2D events) : GameSystem
{
    protected override void OnUpdate()
    {
        foreach (var ev in events.TriggerEnter)
        {
            if (!ev.Trigger.IsAlive || !ev.Trigger.HasTag<Coin>() || !ev.Other.Has<Player>()) continue;
            ev.Trigger.DeleteTree(); // clients may hang visuals under the coin
            score.Collected++;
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

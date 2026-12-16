using System.Numerics;
using Yeti;
using Yeti.Input;
using Yeti.Physics2D;
using Yeti.Tiled;
using Yeti.Transforms;

namespace Platformer;

/// <summary>
/// Loads the Tiled level, builds its colliders, spawns the player and runs the platforming rules at the fixed rate.
/// Identical on client and server.
/// </summary>
public sealed class PlatformerPlugin : IPlugin
{
    public const string MapPath = "assets/level.tmj";

    public void Build(App app)
    {
        var actions = app.Resources.Get<InputActions>();
        var move = actions.Axis("move").BindKeys(Key.A, Key.D).BindKeys(Key.Left, Key.Right).Bind(GamepadAxis.LeftX);
        var jump = actions.Button("jump").Bind(Key.Space).Bind(Key.W).Bind(Key.Up).Bind(GamepadButton.RightFaceDown);
        var level = app.Resources.Insert(new Level());
        var score = app.Resources.Insert(new Score());

        app.AddPlugin(new TiledPlugin());
        // Fixed systems added before the physics plugin run before its step, the ones after it see its results.
        app.AddSystem(Phase.FixedUpdate, new PlayerMovementSystem(move, jump));
        app.AddPlugin(new Physics2DPlugin(new Physics2DConfig { Gravity = new Vector2(0, 1400), PixelsPerMeter = 16 }));
        app.AddSystem(Phase.FixedUpdate, new CoinPickupSystem(score));
        app.AddSystem(Phase.FixedUpdate, new FallRespawnSystem(level));
        app.OnStartup(a => LoadLevel(a, level, score));
    }

    private static void LoadLevel(App app, Level level, Score score)
    {
        var world = app.World;
        var maps = app.Resources.Get<TileMaps>();
        var handle = maps.Load(Path.Combine(AppContext.BaseDirectory, MapPath));
        var map = maps.Get(handle);
        maps.Spawn(world, handle, Vector2.Zero);
        level.Size = map.PixelSize;
        level.Spawn = map.ObjectLayers[map.FindObjectLayer("objects")].FindByName("spawn")!.Position;

        // Solid tiles become a few merged static boxes.
        foreach (var rect in map.BuildCollisionRects(map.FindTileLayer("solid")))
            world.CreateEntity(new Transform2D(rect.Center), RigidBody2D.Static, Collider2D.Box(rect.Size));

        // Tiled objects of class "coin" (spawned as children of the map root) become trigger colliders.
        var coins = new List<Entity>();
        world.Query<TiledObjectRef>().ForEach((ref TiledObjectRef obj, Entity e) =>
        {
            if (maps.GetObject(obj).Class == "coin") coins.Add(e);
        });
        foreach (var coin in coins)
        {
            coin.AddTag<Coin>();
            coin.Add(RigidBody2D.Static);
            coin.Add(Collider2D.Circle(6) with { IsTrigger = true });
        }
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
public sealed class PlayerMovementSystem(InputAction move, InputAction jump) : QuerySystem<Transform2D, Player>
{
    public const float RunSpeed = 120f, GroundAccel = 1400f, AirAccel = 800f;
    public const float JumpSpeed = 450f, JumpCutSpeed = 160f, CoyoteTime = 0.1f, JumpBufferTime = 0.12f;
    private PhysicsWorld2D? _physics;

    protected override void OnUpdate()
    {
        var physics = _physics ??= Resources.Get<PhysicsWorld2D>(); // inserted by the physics plugin, after this system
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
public sealed class CoinPickupSystem(Score score) : GameSystem
{
    private CollisionEvents2D? _events;

    protected override void OnUpdate()
    {
        var events = _events ??= Resources.Get<CollisionEvents2D>();
        foreach (var ev in events.TriggerEnter)
        {
            if (!ev.Trigger.IsAlive || !ev.Trigger.HasTag<Coin>() || !ev.Other.Has<Player>()) continue;
            DeleteWithChildren(ev.Trigger); // clients may hang visuals under the coin
            score.Collected++;
        }
    }

    private static void DeleteWithChildren(Entity entity)
    {
        while (entity.ChildCount > 0) DeleteWithChildren(entity.Children[0]);
        entity.Delete();
    }
}

/// <summary>Falling below the map puts the player back at the spawn point, without interpolation smear.</summary>
public sealed class FallRespawnSystem(Level level) : QuerySystem<Transform2D, Player>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                if (chunk.Span1[i].Position.Y < level.Size.Y + 32) continue;
                var entity = chunk.Entities[i];
                entity.Teleport(new Transform2D(level.Spawn));
                Resources.Get<PhysicsWorld2D>().SetVelocity(entity, Vector2.Zero);
            }
    }
}

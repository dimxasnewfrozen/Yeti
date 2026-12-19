using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Assets;
using Yeti.Input;
using Yeti.Physics2D;
using Yeti.Scenes;
using Yeti.Tilemaps;
using Yeti.Transforms;

namespace Platformer;

/// <summary>
/// The platforming rules, identical on client and server. Levels are editor-authored scenes (<c>level1.scene.json</c>,
/// ...): a <see cref="TileMap2D"/> with a collision layer and the <see cref="LevelDef"/>, plus linked prefab instances
/// (player, coins, goal, plank, torch). Nothing is built in code: when a level scene switches in,
/// <see cref="LevelStartSystem"/> only reads it. Coins and the goal are scripts in their prefabs
/// (<see cref="CoinPickup"/>, <see cref="GoalTrigger"/>); the plank is only data, a <see cref="Yeti.Physics2D.Joint2D"/>
/// hinged where the instance is placed (<see cref="Yeti.Physics2D.AnchorSpace2D.Local"/>); player movement stays a fixed-step
/// system. Which scene loads when is up to the game (the client's menus, or the server's startup).
/// </summary>
public sealed class PlatformerPlugin : IPlugin
{
    /// <summary>The first level's scene, relative to <c>AssetServer.Root</c> (<c>&lt;bin&gt;/assets</c>).</summary>
    public const string Level1 = "level1.scene.json";

    /// <inheritdoc/>
    public void Build(App app)
    {
        var actions = app.Resources.Get<InputActions>();
        var move = actions.Axis("move").BindKeys(Key.A, Key.D).BindKeys(Key.Left, Key.Right).Bind(GamepadAxis.LeftX);
        var jump = actions.Button("jump").Bind(Key.Space).Bind(Key.W).Bind(Key.Up).Bind(GamepadButton.RightFaceDown);
        var level = app.Resources.Insert(new Level());
        var score = app.Resources.Insert(new Score());
        var events = app.Resources.Insert(new GameEvents());

        app.AddPlugin(new Physics2DPlugin(new Physics2DConfig { Gravity = new Vector2(0, 1400), PixelsPerMeter = 16 }));
        var physics = app.Resources.Get<PhysicsWorld2D>();
        // Reacts to SceneManager.Events, which the manager fills in First.
        app.AddSystem(Phase.PreUpdate, new LevelStartSystem(app, level, score, events));
        app.AddSystem(Phase.PreUpdate, new PlayerTrackSystem(level));
        // Movement feeds the physics step. Coin and goal scripts get their trigger events inside the step; respawn runs after it.
        app.AddSystem(Phase.FixedUpdate, new PlayerMovementSystem(move, jump, physics, level, events), SystemOrder.BeforePhysics);
        app.AddSystem(Phase.FixedUpdate, new FallRespawnSystem(level, physics));
    }
}

/// <summary>
/// When the scene manager switches in a scene with a <see cref="LevelDef"/>, fills <see cref="Level"/> and
/// <see cref="Score"/> from it (number, sky, bounds from its tile map, the player and its spawn point, the coin count)
/// and raises <see cref="GameEvents.LevelStarted"/>; any other scene resets <see cref="Level.Active"/>.
/// </summary>
public sealed class LevelStartSystem(App app, Level level, Score score, GameEvents events) : GameSystem
{
    private SceneManager _manager = null!;
    private Query<LevelDef, SceneMember> _defs = null!;
    private Query<Player> _players = null!;
    private Query<Transform2D> _coins = null!;

    /// <inheritdoc/>
    protected override void OnAttach()
    {
        _manager = app.Resources.Get<SceneManager>();
        _defs = World.Query<LevelDef, SceneMember>();
        _players = World.Query<Player>();
        _coins = World.Query<Transform2D>().WithTag<Coin>();
    }

    /// <inheritdoc/>
    protected override void OnUpdate()
    {
        foreach (var ev in _manager.Events)
        {
            if (ev.Kind != SceneEventKind.Loaded || ev.Instance != _manager.Active) continue;
            var root = default(Entity);
            foreach (var chunk in _defs.Chunks)
                for (var i = 0; i < chunk.Length; i++)
                    if (chunk.Span2[i].Instance == ev.Instance.Id) root = chunk.Entities[i];
            if (root.IsAlive) Start(root, ev.Path);
            else level.Active = false; // the menu, or any other non-level scene
        }
    }

    private void Start(Entity root, string path)
    {
        var def = root.Get<LevelDef>();
        var player = default(Entity);
        foreach (var chunk in _players.Chunks)
            if (chunk.Length > 0) player = chunk.Entities[0];
        if (!player.IsAlive)
        {
            // A level without a player instance can't be played. Report it so the client can go back to the menu.
            const string reason = "it has no Player";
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
        level.Map = root;
        level.Size = root.TryGet<TileMap2D>(out var map) ? MapSize(map, app.Resources.TryGet<DataAssets>(out var data) && data.TryGet(map.TileSet, out var set) ? set : null) : Vector2.Zero;
        level.Player = player;
        level.Spawn = player.WorldPosition2D(); // where the player instance was placed

        var coins = 0;
        foreach (var chunk in _coins.Chunks) coins += chunk.Length;
        score.LevelCollected = 0;
        score.LevelTotal = coins;
        events.RaiseLevelStarted(level);
    }

    /// <summary>
    /// The map's extent in pixels from its origin: the far corner of its painted cells over all layers. The cell size is
    /// the map's, or the tileset's tile size when the map leaves it 0.
    /// </summary>
    private static Vector2 MapSize(in TileMap2D map, TileSet? set)
    {
        var size = Vector2.Zero;
        if (!map.TryGetCellSize(set, out var cell)) return size;
        foreach (var layer in map.Layers ?? [])
        {
            if (layer.Tiles is not { } grid || !grid.TryGetUsedBounds(out _, out var max)) continue;
            var corner = layer.Offset + new Vector2((max.X + 1) * cell.X, (max.Y + 1) * cell.Y);
            size = Vector2.Max(size, corner);
        }
        return size;
    }
}

/// <summary>
/// Keeps <see cref="Level.Player"/> pointing at the live player: a hot reload of the linked player prefab (or the
/// editor's Stop) recreates its entity, so look it up again by query when the stored one is gone.
/// </summary>
public sealed class PlayerTrackSystem(Level level) : QuerySystem<Player>
{
    /// <inheritdoc/>
    protected override void OnUpdate()
    {
        if (!level.Active || level.Player.IsAlive) return;
        foreach (var chunk in Query.Chunks)
            if (chunk.Length > 0)
            {
                level.Player = chunk.Entities[0];
                return;
            }
    }
}

/// <summary>Runs, jumps (with coyote time, jump buffering and variable height) by setting the body's velocity.</summary>
public sealed class PlayerMovementSystem(InputAction move, InputAction jump, PhysicsWorld2D physics, Level level, GameEvents events)
    : QuerySystem<Transform2D, Player>
{
    /// <summary>Top run speed (pixels per second) and the acceleration toward it on the ground and in the air.</summary>
    public const float RunSpeed = 120f, GroundAccel = 1400f, AirAccel = 800f;
    /// <summary>Jump launch speed, the upward speed a released jump is cut to (pixels per second), and the coyote and jump-buffer windows (seconds).</summary>
    public const float JumpSpeed = 450f, JumpCutSpeed = 160f, CoyoteTime = 0.1f, JumpBufferTime = 0.12f;
    /// <inheritdoc/>
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
        {
            var ps = chunk.Span2;
            for (var i = 0; i < ps.Length; i++)
            {
                var entity = chunk.Entities[i];
                ref var p = ref ps[i];
                var v = physics.GetVelocity(entity);

                // Grounded: a short ray down from each bottom corner hits something, and we aren't moving up. The player
                // sits under its prefab instance's root, so its world position is what the rays need.
                var feet = entity.WorldPosition2D();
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

/// <summary>Falling below the map puts the player back at the spawn point, without interpolation smear.</summary>
public sealed class FallRespawnSystem(Level level, PhysicsWorld2D physics) : QuerySystem<Transform2D, Player>
{
    /// <inheritdoc/>
    protected override void OnUpdate()
    {
        if (!level.Active) return; // e.g. a level opened in the editor and played there: no bounds known
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                if (entity.WorldPosition2D().Y < level.Size.Y + 32) continue;
                entity.TeleportToWorld(level.Spawn);
                physics.SetVelocity(entity, Vector2.Zero);
            }
    }
}

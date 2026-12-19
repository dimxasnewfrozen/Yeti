using System.Numerics;
using Microsoft.Extensions.Logging;
using Platformer;
using Yeti;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Physics2D;
using Yeti.Timing;
using Yeti.Transforms;

internal sealed class PlayerArt
{
    public SpriteSheet Sheet;
    public SpriteClip Idle, Run, Jump;
}

/// <summary>
/// A coin's visual child (in coin.prefab.json) bobs up and down; the coin itself (a static trigger) never moves.
/// The phase comes from the entity id, so prefab copies don't bob in step.
/// </summary>
internal struct CoinBob : IComponent;

/// <summary>A torch flame (in torch.prefab.json) flickers by changing its radius.</summary>
internal struct Flicker : IComponent
{
#pragma warning disable CS0649 // set from the prefab file
    public float Radius;
#pragma warning restore CS0649
}

/// <summary>
/// Client-only reactions to the level: the camera's sky and start position when a level starts, and the coin pop when
/// one is collected. Everything a level shows (tiles, the player's sprite, coins, the goal flag, the plank's board, the
/// torches with their looping spatial sound) comes from the level scene and its prefabs.
/// </summary>
internal sealed class LevelDressing
{
    public LevelDressing(App app, Entity camera)
    {
        var world = app.World;
        var tweens = app.Resources.Get<Tweens>();
        var events = app.Resources.Get<GameEvents>();

        events.LevelStarted += level =>
        {
            camera.Get<Camera2D>().ClearColor = level.Sky;
            camera.Get<Transform2D>().Position = level.Spawn; // start on the player, under the fade-in
        };

        // A collected coin pops up and shrinks away (the trigger itself was deleted by its CoinPickup script).
        events.CoinCollected += at =>
        {
            var pop = world.CreateEntity(new Transform2D(at), new CircleShape(4.5f, Color.Gold), new DrawOrder(3));
            tweens.MoveTo(pop, at - new Vector2(0, 20), 0.4f, Ease.QuadOut);
            tweens.ScaleTo(pop, Vector2.Zero, 0.4f, Ease.BackIn).OnComplete(() => pop.Delete());
        };
    }
}

/// <summary>
/// Starts the player's animation: the player prefab has its <see cref="Sprite"/>, but a <see cref="SpriteAnimator"/>
/// isn't saved in scenes (clips are registered in code), so it is added here.
/// </summary>
internal sealed class AttachVisualsSystem(PlayerArt art) : GameSystem
{
    private Query<Player, Sprite> _players = null!;
    private CommandBuffer _commands = null!;

    protected override void OnAttach()
    {
        _players = World.Query<Player, Sprite>().Without<SpriteAnimator>();
        _commands = World.CreateCommandBuffer();
    }

    protected override void OnUpdate()
    {
        foreach (var chunk in _players.Chunks)
            foreach (var id in chunk.Entities.Ids)
                _commands.Add(id, new SpriteAnimator(art.Idle));
        _commands.Playback();
    }
}

/// <summary>Idle, run or jump depending on the shared movement state; flips to face the way the player moves.</summary>
internal sealed class PlayerAnimationSystem(PlayerArt art, PhysicsWorld2D physics) : QuerySystem<Player, Sprite, SpriteAnimator>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var p = ref chunk.Span1[i];
                var vx = physics.GetVelocity(chunk.Entities[i]).X;
                chunk.Span2[i].FlipX = p.Facing < 0;
                chunk.Span3[i].Play(!p.Grounded ? art.Jump : MathF.Abs(vx) > 10 ? art.Run : art.Idle);
            }
    }
}

internal sealed class CoinBobSystem(Time time) : QuerySystem<Transform2D, CoinBob>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                chunk.Span1[i].Position.Y = 2f * MathF.Sin((float)time.Elapsed * 4f + chunk.Entities[i].Id * 0.9f);
    }
}

internal sealed class FlickerSystem(Time time) : QuerySystem<CircleShape, Flicker>
{
    protected override void OnUpdate()
    {
        var t = (float)time.Elapsed;
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                chunk.Span1[i].Radius = chunk.Span2[i].Radius * (1f + 0.15f * MathF.Sin(t * 23f) * MathF.Sin(t * 7f + i));
    }
}

/// <summary>
/// Logs hot reloads (Debug builds): edit tiles.png or player.png in the output's assets folder while the game runs and
/// the new pixels swap in under the same handle.
/// </summary>
internal sealed class HotReloadLogSystem(AssetServer assets, ILogger log) : GameSystem
{
    protected override void OnUpdate()
    {
        foreach (var ev in assets.Events)
            if (ev.Kind == AssetEventKind.Reloaded)
                log.LogInformation("Hot reloaded {Path} ({Type})", assets.GetPath(ev.Id), ev.AssetType.Name);
    }
}

/// <summary>
/// Eases the camera towards the player's interpolated position, keeping the view inside the map. Without a level (the
/// menu) it settles on the origin, where the menu scene's backdrop is.
/// </summary>
/// <remarks>Finds the player by query, not <c>Level.Player</c>, so it keeps following after the editor's Stop recreates the entities.</remarks>
internal sealed class CameraFollowSystem(Level level, Window window) : QuerySystem<Transform2D, Camera2D>
{
    public static readonly Color MenuSky = new(40, 52, 84);

    private Query<Player, RenderMatrix> _player = null!;

    protected override void OnAttach() => _player = World.Query<Player, RenderMatrix>();

    protected override void OnUpdate()
    {
        var target = (Vector2?)null;
        foreach (var chunk in _player.Chunks)
            if (chunk.Length > 0) target = new Vector2(chunk.Span2[0].Value.M41, chunk.Span2[0].Value.M42);
        if (!level.Active) target = Vector2.Zero;
        if (target == null) return; // first frame: matrices not computed yet
        var ease = level.Active ? 1f - MathF.Exp(-8f * Delta) : 1f;
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var pos = ref chunk.Span1[i].Position;
                pos = Vector2.Lerp(pos, target.Value, ease);
                if (!level.Active)
                {
                    chunk.Span2[i].ClearColor = MenuSky;
                    continue;
                }
                var half = window.Size / (2f * chunk.Span2[i].Zoom);
                pos.X = level.Size.X > 2 * half.X ? Math.Clamp(pos.X, half.X, level.Size.X - half.X) : level.Size.X / 2;
                pos.Y = level.Size.Y > 2 * half.Y ? Math.Clamp(pos.Y, half.Y, level.Size.Y - half.Y) : level.Size.Y / 2;
            }
    }
}

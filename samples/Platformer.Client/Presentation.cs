using System.Numerics;
using Microsoft.Extensions.Logging;
using Platformer;
using Yeti;
using Yeti.Assets;
using Yeti.Audio;
using Yeti.Graphics;
using Yeti.Physics2D;
using Yeti.Tiled;
using Yeti.Timing;
using Yeti.Transforms;

sealed class PlayerArt
{
    public SpriteSheet Sheet;
    public SpriteClip Idle, Run, Jump;
}

/// <summary>
/// A coin's visual child (in coin.scene.json) bobs up and down; the coin itself (a static trigger) never moves.
/// The phase comes from the entity id, so prefab copies don't bob in step.
/// </summary>
struct CoinBob : IComponent;

/// <summary>A torch flame flickers by changing its radius.</summary>
struct Flicker : IComponent
{
    public float Radius;
}

struct HasVisuals : ITag;

/// <summary>
/// Client-only dressing for each level as it starts: the foreground layer over the player, a flag on the goal, and a
/// flame with a looping, spatial <see cref="AudioSource"/> on each Tiled object of class <c>torch</c> (walk past it to
/// hear it pan and fade). Also the coin pop when one is collected, and the camera's sky color.
/// </summary>
sealed class LevelDressing
{
    private readonly List<Entity> _torches = [];

    public LevelDressing(App app, GameAudio audio, Entity camera)
    {
        var world = app.World;
        var maps = app.Resources.Get<TileMaps>();
        var tweens = app.Resources.Get<Tweens>();
        var events = app.Resources.Get<GameEvents>();

        events.LevelStarted += level =>
        {
            camera.Get<Camera2D>().ClearColor = level.Sky;
            camera.Get<Transform2D>().Position = level.Spawn; // start on the player, under the fade-in
            maps.FindLayerEntity(level.Map, "foreground").Add(new DrawOrder(2));
            world.Query<Transform2D>().WithTag<Goal>().ForEach((ref Transform2D _, Entity goal) => _torches.Add(goal));
            foreach (var goal in _torches)
            {
                Attach(goal, new Vector2(0, 0), new RectShape(new Vector2(2, 32), new Color(230, 230, 230)));
                Attach(goal, new Vector2(7, -11), new RectShape(new Vector2(12, 8), Color.Red));
            }
            _torches.Clear();

            world.Query<Transform2D>().WithTag<Plank>().ForEach((ref Transform2D _, Entity plank) => _torches.Add(plank));
            foreach (var plank in _torches)
                Attach(plank, Vector2.Zero, new RectShape(PlatformerPlugin.PlankSize, new Color(150, 105, 60)));
            _torches.Clear();

            world.Query<TiledObjectRef>().ForEach((ref TiledObjectRef obj, Entity e) =>
            {
                if (maps.GetObject(obj).Class == "torch") _torches.Add(e);
            });
            foreach (var torch in _torches)
            {
                Attach(torch, new Vector2(0, 6), new RectShape(new Vector2(3, 12), new Color(120, 80, 40)));
                var flame = Attach(torch, new Vector2(0, -2), new CircleShape(4, Color.Orange));
                flame.Add(new Flicker { Radius = 4 });
                torch.Add(new AudioSource(audio.Torch) { Loop = true, Spatial = true, MinDistance = 24, MaxDistance = 220 });
            }
            _torches.Clear();
        };

        // A collected coin pops up and shrinks away (the trigger itself was deleted by the shared pickup system).
        events.CoinCollected += at =>
        {
            var pop = world.CreateEntity(new Transform2D(at), new CircleShape(4.5f, Color.Gold), new DrawOrder(3));
            tweens.MoveTo(pop, at - new Vector2(0, 20), 0.4f, Ease.QuadOut);
            tweens.ScaleTo(pop, Vector2.Zero, 0.4f, Ease.BackIn).OnComplete(() => pop.Delete());
        };
    }

    private static Entity Attach<T>(Entity parent, Vector2 offset, in T shape) where T : struct, IComponent
    {
        var e = parent.World.CreateEntity(new Transform2D(offset), shape, new DrawOrder(1));
        parent.AddChild(e);
        return e;
    }
}

/// <summary>Gives the player its sprite, once per level. Coins bring their own visual from the prefab.</summary>
sealed class AttachVisualsSystem(PlayerArt art) : GameSystem
{
    private Query<Player> _players = null!;
    private CommandBuffer _commands = null!;

    protected override void OnAttach()
    {
        _players = World.Query<Player>().WithoutTag<HasVisuals>();
        _commands = World.CreateCommandBuffer();
    }

    protected override void OnUpdate()
    {
        foreach (var chunk in _players.Chunks)
            foreach (var id in chunk.Entities.Ids)
            {
                _commands.Add(id, art.Sheet.Sprite(0));
                _commands.Add(id, new SpriteAnimator(art.Idle));
                _commands.Add(id, new DrawOrder(1));
                _commands.AddTag<HasVisuals>(id);
            }
        _commands.Playback();
    }
}

/// <summary>Idle, run or jump depending on the shared movement state; flips to face the way the player moves.</summary>
sealed class PlayerAnimationSystem(PlayerArt art, PhysicsWorld2D physics) : QuerySystem<Player, Sprite, SpriteAnimator>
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

sealed class CoinBobSystem(Time time) : QuerySystem<Transform2D, CoinBob>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                chunk.Span1[i].Position.Y = 2f * MathF.Sin((float)time.Elapsed * 4f + chunk.Entities[i].Id * 0.9f);
    }
}

sealed class FlickerSystem(Time time) : QuerySystem<CircleShape, Flicker>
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
sealed class HotReloadLogSystem(AssetServer assets, ILogger log) : GameSystem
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
sealed class CameraFollowSystem(Level level, Window window) : QuerySystem<Transform2D, Camera2D>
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

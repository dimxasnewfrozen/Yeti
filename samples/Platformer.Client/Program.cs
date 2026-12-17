using System.Globalization;
using System.Numerics;
using Platformer;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Assets;
using Yeti.Client;
using Yeti.Graphics;
using Yeti.Physics2D;
using Yeti.Tiled;
using Yeti.Transforms;

var app = new App(new AppConfig { Name = "Platformer" })
    .AddPlugin(new ClientPlugin(new WindowConfig { Width = 1280, Height = 720 }))
#if DEBUG
    .AddPlugin<Yeti.Editor.EditorPlugin>() // F2: edit mode; --editor starts in it
#endif
    .AddPlugin<PlatformerPlugin>();

var level = app.Resources.Get<Level>();
var window = app.Resources.Get<Window>();
var art = new PlayerArt();

// Runs after PlatformerPlugin's startup, so the map and player exist.
app.OnStartup(a =>
{
    var sheet = new SpriteSheet(a.Resources.Get<Textures>().Load("player.png"), 16, 16);
    var clips = a.Resources.Get<SpriteAnimations>();
    art.Sheet = sheet;
    art.Idle = clips.Add(sheet, first: 0, count: 2, fps: 2);
    art.Run = clips.Add(sheet, first: 2, count: 4, fps: 12);
    art.Jump = clips.Add(sheet, first: 6, count: 1, fps: 1);

    a.World.CreateEntity(new Transform2D(level.Spawn), new Camera2D { Zoom = 3, ClearColor = new Color(124, 192, 235) });

    // The "foreground" tile layer draws over the player (layer 1); the others stay on layer 0.
    a.Resources.Get<TileMaps>().FindLayerEntity(level.Map, "foreground").Add(new DrawOrder(2));
#if DEBUG
    a.Resources.Get<Yeti.Editor.EditorState>().Selected = level.Player; // the inspector opens on the player
#endif
});

app.AddSystem(Phase.Update, new AttachVisualsSystem(art));
app.AddSystem(Phase.Update, new HotReloadLogSystem(app.Resources.Get<AssetServer>(), app.Log));
app.AddSystem(Phase.Update, new PlayerAnimationSystem(art, app.Resources.Get<PhysicsWorld2D>()));
app.AddSystem(Phase.Update, new CoinBobSystem(app.Time));
app.AddSystem(Phase.Update, new CameraFollowSystem(level, window), SystemOrder.Late);
app.AddSystem(Phase.RenderUI, new HudSystem(app.Resources.Get<Score>(), app.Resources.Get<Draw>(), window));

// --smoke <seconds>: save platformer-smoke.png and exit (CI / quick checks).
var smokeAt = Array.IndexOf(args, "--smoke");
if (smokeAt >= 0 && smokeAt + 1 < args.Length)
{
    var after = double.Parse(args[smokeAt + 1], CultureInfo.InvariantCulture);
    app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
    {
        if (app.Time.RealElapsed < after) return;
        window.Screenshot("platformer-smoke.png");
        app.RequestExit();
    }));
}

app.Run();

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

struct HasVisuals : ITag;

/// <summary>Gives the player its sprite, once. Coins bring their own visual from the prefab.</summary>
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

/// <summary>Eases the camera towards the player's interpolated position, keeping the view inside the map.</summary>
/// <remarks>Finds the player by query, not <c>Level.Player</c>, so it keeps following after the editor's Stop recreates the entities.</remarks>
sealed class CameraFollowSystem(Level level, Window window) : QuerySystem<Transform2D, Camera2D>
{
    private Query<Player, RenderMatrix> _player = null!;

    protected override void OnAttach() => _player = World.Query<Player, RenderMatrix>();

    protected override void OnUpdate()
    {
        var target = (Vector2?)null;
        foreach (var chunk in _player.Chunks)
            if (chunk.Length > 0) target = new Vector2(chunk.Span2[0].Value.M41, chunk.Span2[0].Value.M42);
        if (target == null) return; // first frame: matrices not computed yet
        var ease = 1f - MathF.Exp(-8f * Delta);
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var pos = ref chunk.Span1[i].Position;
                var half = window.Size / (2f * chunk.Span2[i].Zoom);
                pos = Vector2.Lerp(pos, target.Value, ease);
                pos.X = level.Size.X > 2 * half.X ? Math.Clamp(pos.X, half.X, level.Size.X - half.X) : level.Size.X / 2;
                pos.Y = level.Size.Y > 2 * half.Y ? Math.Clamp(pos.Y, half.Y, level.Size.Y - half.Y) : level.Size.Y / 2;
            }
    }
}

/// <summary>Coin counter top-right, controls bottom-left, in screen pixels.</summary>
sealed class HudSystem(Score score, Draw draw, Window window) : GameSystem
{
    private const string Help = "A/D or arrows: run   Space/W/Up: jump (hold for higher)   gamepad: stick + A";
    private static readonly Color Panel = Color.Black.WithAlpha((byte)150);
    private int _shown = -1;
    private string _text = "";

    protected override void OnUpdate()
    {
        if (score.Collected != _shown) { _shown = score.Collected; _text = $"Coins {score.Collected}/{score.Total}"; }
        var screen = draw.Screen;
        var width = draw.MeasureText(_text, 32).X;
        screen.Rect(new Vector2(window.Width - width - 36, 12), new Vector2(width + 24, 44), Panel);
        screen.Text(_text, new Vector2(window.Width - width - 24, 18), 32, Color.Gold);
        screen.Rect(new Vector2(0, window.Height - 40), new Vector2(draw.MeasureText(Help, 20).X + 20, 40), Panel);
        screen.Text(Help, new Vector2(10, window.Height - 30), 20, Color.OffWhite);
    }
}

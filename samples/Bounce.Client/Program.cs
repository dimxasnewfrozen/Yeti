using System.Globalization;
using Bounce;
using System.Numerics;
using Yeti;
using Yeti.Client;
using Yeti.Graphics;
using Yeti.Input;

var app = new App(new AppConfig { Name = "Bounce" })
    .AddPlugin(new ClientPlugin(new WindowConfig { Width = 1280, Height = 720 }))
#if DEBUG
    .AddPlugin<Yeti.Editor.DebugOverlayPlugin>()
#endif
    .AddPlugin<BouncePlugin>();

// Client-only controls: time is a client concern here (no netcode yet), so these stay out of Shared.
var actions = app.Resources.Get<InputActions>();
var controls = new Controls(
    Pause: actions.Button("pause").Bind(Key.P).Bind(GamepadButton.MiddleRight),
    Slower: actions.Button("slower").Bind(Key.LeftBracket).Bind(Key.Minus),
    Faster: actions.Button("faster").Bind(Key.RightBracket).Bind(Key.Equal),
    Step: actions.Button("step").Bind(Key.Period),
    Spawn: actions.Button("spawn").Bind(MouseButton.Left));

var window = app.Resources.Get<Window>();
app.AddSystem(Phase.Update, new FitArenaToWindowSystem(app.Resources.Get<Arena>(), window));
app.AddSystem(Phase.Update, new ControlsSystem(controls, app));
app.AddSystem(Phase.Update, new BallVisualsSystem());
app.AddSystem(Phase.RenderUI, new HudSystem(app.Time, app.Resources.Get<Draw>(), window));

// --smoke <seconds>: save bounce-smoke.png and exit (CI / quick checks).
// --smoke-pause: also pause at 1 s, to check that paused rendering holds still and the HUD says so.
var smokeAt = args.ToList().IndexOf("--smoke");
if (smokeAt >= 0 && smokeAt + 1 < args.Length)
{
    var after = double.Parse(args[smokeAt + 1], CultureInfo.InvariantCulture);
    var pauseAtOne = args.Contains("--smoke-pause");
    app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
    {
        var t = app.Time.RealElapsed; // real time: scaled time stops while paused
        if (pauseAtOne && t >= 1.0) app.Time.Paused = true;
        if (t < after) return;
        window.Screenshot("bounce-smoke.png"); // captured at the end of this frame, HUD and overlay included
        app.RequestExit();
    }));
}

app.Run();

record Controls(InputAction Pause, InputAction Slower, InputAction Faster, InputAction Step, InputAction Spawn);

/// <summary>
/// Pause, single-step, time scale and click-to-spawn. Buttons go through input actions (so ImGui capture
/// applies); the spawn point is the cursor mapped into the world by <see cref="Cameras"/>.
/// </summary>
sealed class ControlsSystem(Controls c, App app) : GameSystem
{
    private readonly Random _rng = new(42);
    private readonly InputDevices _devices = app.Resources.Get<InputDevices>();
    private readonly Cameras _cameras = app.Resources.Get<Cameras>();

    protected override void OnUpdate()
    {
        var time = app.Time;
        if (c.Pause.WasPressed) time.Paused = !time.Paused;
        if (c.Step.WasPressed && time.Paused) time.StepOnce();
        if (c.Slower.WasPressed) time.Scale = Math.Max(0.125, time.Scale / 2);
        if (c.Faster.WasPressed) time.Scale = Math.Min(4, time.Scale * 2);
        if (c.Spawn.WasPressed)
            BouncePlugin.SpawnBall(app.World, _cameras.ScreenToWorld(_devices.Mouse.Position), _rng, moons: _rng.Next(3));
    }
}

/// <summary>Keeps the playfield the size of the window. With no camera entity, world units are screen pixels.</summary>
sealed class FitArenaToWindowSystem(Arena arena, Window window) : GameSystem
{
    protected override void OnUpdate()
    {
        arena.Width = window.Width;
        arena.Height = window.Height;
    }
}

/// <summary>
/// Gives each new <see cref="Ball"/> its look: a <see cref="CircleShape"/>, with moons drawn above balls. The engine's
/// renderer draws it from <c>RenderMatrix</c>, so interpolated motion stays smooth at any FPS.
/// </summary>
sealed class BallVisualsSystem : QuerySystem<Ball>
{
    private CommandBuffer _commands = null!;

    protected override void OnAttach()
    {
        Query.Without<CircleShape>();
        _commands = World.CreateCommandBuffer();
    }

    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
        {
            var balls = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < balls.Length; i++)
            {
                var id = entities.Ids[i];
                var isMoon = !entities[i].Has<Velocity2D>();
                _commands.Add(id, new CircleShape(balls[i].Radius, balls[i].Color));
                _commands.Add(id, new DrawOrder(0, isMoon ? 1 : 0));
            }
        }
        _commands.Playback();
    }
}

/// <summary>Controls hint plus pause / time-scale status, bottom-left.</summary>
sealed class HudSystem(Time time, Draw draw, Window window) : GameSystem
{
    private const string Help = "WASD/arrows/stick: push   P: pause   .: step   [ ]: speed   click: spawn";
    private static readonly Color Panel = Color.Black.WithAlpha((byte)170);
    private double _shownScale = -1;
    private string _scaleText = "";

    protected override void OnUpdate()
    {
        var screen = draw.Screen;
        var y = window.Height - 30f;
        screen.Rect(new Vector2(0, y - 36), new Vector2(draw.MeasureText(Help, 20).X + 20, 66), Panel);
        screen.Text(Help, new Vector2(10, y), 20, Color.OffWhite);
        var x = 10f;
        if (time.Paused) { screen.Text("PAUSED", new Vector2(x, y - 28), 20, Color.Gold); x += 100; }
        if (time.Scale != 1)
        {
            if (time.Scale != _shownScale) { _shownScale = time.Scale; _scaleText = $"x{time.Scale:0.###}"; }
            screen.Text(_scaleText, new Vector2(x, y - 28), 20, Color.SkyBlue);
        }
    }
}

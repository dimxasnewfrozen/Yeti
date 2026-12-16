using System.Globalization;
using Bounce;
using Friflo.Engine.ECS.Systems;
using Raylib_cs;
using Yeti;
using Yeti.Client;
using Yeti.Input;
using Yeti.Transforms;
using GamepadButton = Yeti.Input.GamepadButton; // raylib has types with the same names
using MouseButton = Yeti.Input.MouseButton;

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

app.AddSystem(Phase.Update, new FitArenaToWindowSystem(app.Resources.Get<Arena>()));
app.AddSystem(Phase.Update, new ControlsSystem(controls, app));
app.AddSystem(Phase.Render, new BallRenderSystem());
app.AddSystem(Phase.RenderUI, new HudSystem(app.Time));

// --smoke <seconds>: save bounce-smoke.png and exit (CI / quick checks).
// --smoke-pause: also pause at 1 s, to check that paused rendering holds still and the HUD says so.
var smokeAt = args.ToList().IndexOf("--smoke");
if (smokeAt >= 0 && smokeAt + 1 < args.Length)
{
    var after = double.Parse(args[smokeAt + 1], CultureInfo.InvariantCulture);
    var pauseAtOne = args.Contains("--smoke-pause");
    app.AddSystem(Phase.RenderUI, new Yeti.Systems.ActionSystem(() =>
    {
        var t = app.Time.RealElapsed; // real time: scaled time stops while paused
        if (pauseAtOne && t >= 1.0) app.Time.Paused = true;
        if (t < after) return;
        Rlgl.DrawRenderBatchActive(); // flush batched draws (e.g. the HUD) so the screenshot includes them
        Raylib.TakeScreenshot("bounce-smoke.png");
        app.RequestExit();
    }));
}

app.Run();

record Controls(InputAction Pause, InputAction Slower, InputAction Faster, InputAction Step, InputAction Spawn);

/// <summary>
/// Pause, single-step, time scale and click-to-spawn. Buttons go through input actions (so ImGui capture
/// applies); the spawn point is the raw cursor location from <see cref="InputDevices.Mouse"/>.
/// </summary>
sealed class ControlsSystem(Controls c, App app) : BaseSystem
{
    private readonly Random _rng = new(42);
    private readonly InputDevices _devices = app.Resources.Get<InputDevices>();

    protected override void OnUpdateGroup()
    {
        var time = app.Time;
        if (c.Pause.WasPressed) time.Paused = !time.Paused;
        if (c.Step.WasPressed && time.Paused) time.StepOnce();
        if (c.Slower.WasPressed) time.Scale = Math.Max(0.125, time.Scale / 2);
        if (c.Faster.WasPressed) time.Scale = Math.Min(4, time.Scale * 2);
        if (c.Spawn.WasPressed) // no camera yet, so screen space is world space
            BouncePlugin.SpawnBall(app.World, _devices.Mouse.Position, _rng, moons: _rng.Next(3));
    }
}

/// <summary>Keeps the playfield the size of the window.</summary>
sealed class FitArenaToWindowSystem(Arena arena) : BaseSystem
{
    protected override void OnUpdateGroup()
    {
        arena.Width = Raylib.GetScreenWidth();
        arena.Height = Raylib.GetScreenHeight();
    }
}

/// <summary>
/// Draws balls and moons from <see cref="RenderMatrix"/>, which the engine interpolates between fixed
/// steps for interpolated entities (and propagates to children), so motion is smooth at any FPS.
/// </summary>
sealed class BallRenderSystem : QuerySystem<RenderMatrix, Ball>
{
    protected override void OnUpdate()
    {
        foreach (var (matrices, balls, _) in Query.Chunks)
        {
            var ms = matrices.Span; var bs = balls.Span;
            for (var i = 0; i < ms.Length; i++)
            {
                var p = ms[i].Value.Translation;
                var c = bs[i].Rgba;
                Raylib.DrawCircleV(new(p.X, p.Y), bs[i].Radius, new Color((byte)(c >> 16), (byte)(c >> 8), (byte)c, (byte)(c >> 24)));
            }
        }
    }
}

/// <summary>Controls hint plus pause / time-scale status, bottom-left.</summary>
sealed class HudSystem(Time time) : BaseSystem
{
    private const string Help = "WASD/arrows/stick: push   P: pause   .: step   [ ]: speed   click: spawn";
    private double _shownScale = -1;
    private string _scaleText = "";

    protected override void OnUpdateGroup()
    {
        var y = Raylib.GetScreenHeight() - 30;
        Raylib.DrawRectangle(0, y - 36, Raylib.MeasureText(Help, 20) + 20, 66, new Color(0, 0, 0, 170));
        Raylib.DrawText(Help, 10, y, 20, Color.RayWhite);
        var x = 10;
        if (time.Paused) { Raylib.DrawText("PAUSED", x, y - 28, 20, Color.Gold); x += 100; }
        if (time.Scale != 1)
        {
            if (time.Scale != _shownScale) { _shownScale = time.Scale; _scaleText = $"x{time.Scale:0.###}"; }
            Raylib.DrawText(_scaleText, x, y - 28, 20, Color.SkyBlue);
        }
    }
}

using System.Globalization;
using System.Net.Http.Json;
using System.Numerics;
using Bounce;
using Yeti;
using Yeti.Client;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Net;

// Default: offline, simulating locally. --connect host[:port]: a networked client of Bounce.Server, which runs no
// simulation and only mirrors what the server replicates (see Networked.cs). --login URL --user U --password P: sign
// in at the login service (samples/LoginService) and connect with its connect token instead, for a server started
// with --key (D-024). --latency ms / --loss 0..1 simulate a bad network on the client's receive side.
// The player's own ball is predicted (D-033), so it responds at once even with --latency; --no-predict turns that
// off to compare (the ball then lags by the round trip plus the interpolation delay). --bot steers the ball in a circle.
// --host [--port P] [--relevance R]: a listen server. This app runs the server (as Bounce.Server does) and plays too,
// as its local player; other clients --connect to it. --relevance R: see Bounce.Server.
var connect = Arg("--connect");
var hosting = args.Contains("--host");
var login = Arg("--login");
ConnectToken? token = null;
if (login is not null)
{
    // Before the window opens: a sign-in failure is a plain error message.
    if (Uri.TryCreate(login, UriKind.Absolute, out var loginUri) && loginUri.Scheme == Uri.UriSchemeHttp && !loginUri.IsLoopback)
        Console.Error.WriteLine($"Warning: {login} is plain http to another machine: the password and the connect token (with its session keys) travel unencrypted. Use https.");
    token = await SignIn(login, Arg("--user") ?? "demo", Arg("--password") ?? "demo");
    connect = token.ServerAddresses[0];
}
var app = new App(new AppConfig { Name = "Bounce" })
    .AddPlugin(new ClientPlugin(Yeti.Samples.WindowArgs.Apply(new WindowConfig { Width = 1280, Height = 720 }, args))) // --window WxH, --backend raylib|sdl3
#if DEBUG
    .AddPlugin(new Yeti.Editor.DebugOverlayPlugin(new Yeti.Editor.DebugOverlayConfig { StartVisible = true })) // the stats up from the start (F1 hides them)
#endif
    ;

var window = app.Resources.Get<Window>();
var draw = app.Resources.Get<Draw>();
var actions = app.Resources.Get<InputActions>();
NetClient? client = null;
NetServer? hostServer = null;
if (hosting)
{
    // Host mode: the dedicated server's plugins plus the local player's input, highlight and HUD. Gameplay is the
    // server's own (BounceServerPlugin); the local player is one more connection, steered by this app's input.
    app.AddPlugin(new NetServerPlugin(new NetServerConfig
    {
        GameId = BounceNet.GameId,
        ProtocolVersion = BounceNet.ProtocolVersion,
        Port = int.Parse(Arg("--port") ?? BounceNet.DefaultPort.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture),
        LocalPlayer = true,
    }));
    app.AddPlugin(new BouncePlugin(globalPush: false)); // keys steer the host's player ball, not every ball
    app.AddPlugin(new BounceServerPlugin(float.Parse(Arg("--relevance") ?? "0", CultureInfo.InvariantCulture)));
    hostServer = app.Resources.Get<NetServer>();
    app.AddSystem(Phase.FixedUpdate, new SendInputSystem(
        BounceControls.Push(actions), BounceControls.Brake(actions), app.Resources.Get<NetInput<BounceInput>>(), args.Contains("--bot")),
        SystemOrder.BeforePhysics - 10); // before the server's PlayerControlSystem reads it, so there's no added tick
    app.AddSystem(Phase.PostUpdate, new HighlightOwnBallSystem(draw), SystemOrder.Late);
    app.AddSystem(Phase.RenderUI, new HostHudSystem(hostServer, app.Time, draw, window));
}
else if (connect is null)
{
    // Offline controls: time is local here, so pause and time scale exist only offline.
    app.AddPlugin<BouncePlugin>();
    var controls = new Controls(
        Pause: actions.Button("pause").Bind(Key.P).Bind(GamepadButton.MiddleRight),
        Slower: actions.Button("slower").Bind(Key.LeftBracket).Bind(Key.Minus),
        Faster: actions.Button("faster").Bind(Key.RightBracket).Bind(Key.Equal),
        Step: actions.Button("step").Bind(Key.Period),
        Spawn: actions.Button("spawn").Bind(MouseButton.Left));
    app.AddSystem(Phase.Update, new FitArenaToWindowSystem(app.Resources.Get<Arena>(), window));
    app.AddSystem(Phase.Update, new ControlsSystem(controls, app));
    app.AddSystem(Phase.RenderUI, new HudSystem(app.Time, draw, window));
}
else
{
    var predict = !args.Contains("--no-predict");
    var colon = connect.LastIndexOf(':');
    var host = colon > 0 ? connect[..colon] : connect;
    var port = colon > 0 ? int.Parse(connect[(colon + 1)..], CultureInfo.InvariantCulture) : BounceNet.DefaultPort;
    app.AddPlugin(new NetClientPlugin(new NetClientConfig
    {
        GameId = BounceNet.GameId,
        ProtocolVersion = BounceNet.ProtocolVersion,
        Address = token is null ? host : null, // with a token, Connect(token) below picks the servers
        Port = port,
        SimulateLatencyMs = int.Parse(Arg("--latency") ?? "0", CultureInfo.InvariantCulture),
        SimulatePacketLoss = double.Parse(Arg("--loss") ?? "0", CultureInfo.InvariantCulture),
        PredictOwned = predict,
        SnapDistance = 200, // respawns and wall clamps beyond this snap instead of sliding
    }));
    client = app.Resources.Get<NetClient>();
    BounceNet.Configure(client);
    if (predict) BounceNet.AddPrediction(app, client);
    if (token is not null) client.Connect(token);
    app.AddSystem(Phase.FixedUpdate, new SendInputSystem(
        BounceControls.Push(actions), BounceControls.Brake(actions), app.Resources.Get<NetInput<BounceInput>>(), args.Contains("--bot")),
        SystemOrder.BeforePhysics);
    app.AddSystem(Phase.PostUpdate, new HighlightOwnBallSystem(draw), SystemOrder.Late); // after propagation and smoothing
    app.AddSystem(Phase.RenderUI, new NetHudSystem(client, app.Time, draw, window));
}
app.AddSystem(Phase.Update, new BallVisualsSystem());

// --smoke <seconds>: save bounce-smoke.png (networked: bounce-smoke-<client id>.png) and exit (CI / quick checks).
// --smoke-pause (offline): also pause at 1 s, to check that paused rendering holds still and the HUD says so.
var smoke = Arg("--smoke");
if (smoke is not null)
{
    var after = double.Parse(smoke, CultureInfo.InvariantCulture);
    var pauseAtOne = args.Contains("--smoke-pause") && client is null && hostServer is null;
    app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
    {
        var t = app.Time.RealElapsed; // real time: scaled time stops while paused
        if (pauseAtOne && t >= 1.0) app.Time.Paused = true;
        if (t < after) return;
        window.Screenshot(hostServer is not null ? "bounce-smoke-host.png"
            : client is null ? "bounce-smoke.png" : $"bounce-smoke-{client.ConnectionId.Value}.png"); // end of this frame, HUD included
        app.RequestExit();
    }));
}

// --smoke-frames N: a golden screenshot, bounce-smoke.png at frame N with a fixed frame time (samples/Shared/SmokeFrames.cs).
Yeti.Samples.SmokeFrames.Add(app, args, hostServer is not null ? "bounce-smoke-host.png"
    : client is null ? "bounce-smoke.png" : "bounce-smoke-client.png");

app.Run();

static async Task<ConnectToken> SignIn(string loginUrl, string user, string password)
{
    using var http = new HttpClient { BaseAddress = new Uri(loginUrl), Timeout = TimeSpan.FromSeconds(10) };
    using var response = await http.PostAsJsonAsync("/token", new { username = user, password });
    if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        throw new InvalidOperationException($"The login service at {loginUrl} rejected user '{user}'.");
    response.EnsureSuccessStatusCode();
    var body = await response.Content.ReadFromJsonAsync<TokenResponse>()
        ?? throw new InvalidOperationException("The login service returned no token.");
    return ConnectToken.FromBase64(body.Token);
}

string? Arg(string name)
{
    var at = Array.IndexOf(args, name);
    return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
}

internal sealed record TokenResponse(string Token);

internal sealed record Controls(InputAction Pause, InputAction Slower, InputAction Faster, InputAction Step, InputAction Spawn);

/// <summary>
/// Pause, single-step, time scale and click-to-spawn. Buttons go through input actions (so ImGui capture
/// applies); the spawn point is the cursor mapped into the world by <see cref="Cameras"/>.
/// </summary>
internal sealed class ControlsSystem(Controls c, App app) : GameSystem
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
internal sealed class FitArenaToWindowSystem(Arena arena, Window window) : GameSystem
{
    protected override void OnUpdate()
    {
        arena.Width = window.Width;
        arena.Height = window.Height;
    }
}

/// <summary>
/// Gives each new <see cref="Ball"/> its look: a <see cref="CircleShape"/>, with moons and player balls drawn above
/// balls. Works the same on local balls and on mirrors the network client creates. The engine's
/// renderer draws it from <c>RenderMatrix</c>, so interpolated motion stays smooth at any FPS.
/// </summary>
internal sealed class BallVisualsSystem : QuerySystem<Ball>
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
                var entity = entities[i];
                var layer = entity.Has<NetOwner>() ? 2 : entity.Parent.IsAlive ? 1 : 0; // players, then moons, on top
                _commands.Add(id, new CircleShape(balls[i].Radius, balls[i].Color));
                _commands.Add(id, new DrawOrder(0, layer));
            }
        }
        _commands.Playback();
    }
}

/// <summary>Offline: controls hint plus pause / time-scale status, bottom-left.</summary>
internal sealed class HudSystem(Time time, Draw draw, Window window) : GameSystem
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

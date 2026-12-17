using System.Globalization;
using System.Numerics;
using Yeti;
using Yeti.Client;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Net;
using Yeti.Transforms;
using YetiGame;

// The game window, a client of YetiGame.Server. It runs no simulation: it sends its input each fixed tick and draws
// what the server replicates (no prediction). --connect host[:port] (default localhost:7777).
// --smoke <seconds>: save yetigame-smoke-<client id>.png in the working folder and exit (quick checks).
// Debug builds: F2 opens the editor (inspection only while networked), F1 the stats overlay.
var connect = Arg("--connect") ?? "localhost";
var colon = connect.LastIndexOf(':');
var host = colon > 0 ? connect[..colon] : connect;
var port = colon > 0 ? int.Parse(connect[(colon + 1)..], CultureInfo.InvariantCulture) : GameNet.DefaultPort;

var app = new App(new AppConfig { Name = "YetiGame" })
    .AddPlugin(new ClientPlugin(new WindowConfig { Width = 1280, Height = 720 }))
    .AddPlugin(new NetClientPlugin(new NetClientConfig
    {
        GameId = GameNet.GameId,
        ProtocolVersion = GameNet.ProtocolVersion,
        Address = host,
        Port = port,
        PredictOwned = false, // server-authoritative: the own ball moves when the server says so
    }))
#if DEBUG
    .AddPlugin<Yeti.Editor.EditorPlugin>()
#endif
    ;
var client = app.Resources.Get<NetClient>();
GameNet.Configure(client);
var move = app.Resources.Get<InputActions>().Vector2("move")
    .BindKeys(Key.A, Key.D, Key.W, Key.S)
    .BindKeys(Key.Left, Key.Right, Key.Up, Key.Down)
    .BindStick(GamepadStick.Left);
app.AddSystem(Phase.FixedUpdate, new SendInputSystem(move, app.Resources.Get<NetInput<PlayerInput>>()));
app.AddSystem(Phase.Update, new BallVisualsSystem());
app.OnStartup(a => a.World.CreateEntity(new Transform2D(Vector2.Zero), new Camera2D())); // the arena is centred on 0

var smoke = Arg("--smoke");
if (smoke != null)
{
    var after = double.Parse(smoke, CultureInfo.InvariantCulture);
    var window = app.Resources.Get<Window>();
    app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
    {
        if (app.Time.RealElapsed < after) return;
        window.Screenshot($"yetigame-smoke-{client.ConnectionId.Value}.png");
        app.RequestExit();
    }));
}

app.Run();

string? Arg(string name)
{
    var at = Array.IndexOf(args, name);
    return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
}

/// <summary>Writes this tick's input; the engine sends it to the server at the end of the fixed step.</summary>
sealed class SendInputSystem(InputAction move, NetInput<PlayerInput> input) : GameSystem
{
    protected override void OnUpdate() => input.Current.Move = move.Vector;
}

/// <summary>Gives each replicated ball a circle to draw; the own ball (LocallyOwned) draws on top with a white ring.</summary>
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
                var own = entities[i].HasTag<LocallyOwned>();
                _commands.Add(id, new CircleShape(balls[i].Radius, own ? Color.White : balls[i].Color));
                _commands.Add(id, new DrawOrder(0, own ? 1 : 0));
            }
        }
        _commands.Playback();
    }
}

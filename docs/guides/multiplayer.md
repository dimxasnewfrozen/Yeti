# Multiplayer

Yeti's networking (`Yeti.Net`) is **server-authoritative**: the server runs the simulation, clients send their input and draw what the server tells them. The same gameplay code runs on both sides, and a dedicated server is just your game without a window, running on Windows or Linux.

The quickest way in is the **Networked** template (`yeti-net`): a server and clients where each player steers a ball around a shared arena. The Bounce sample (`samples/Bounce.*`) is the full version, with prediction, host mode, connect tokens and relevance.

To add networking to a game you already have, open **Packages** in YetiEditor and add **Networking** ([Packages](editor.md#packages)). The server then listens and the client connects to `localhost`; ports, addresses and rates are in the form there. What is sent between them, below, is always your code. There, call `app.AddPlugin<NetServerPlugin>()` (on the client, `NetClientPlugin`) before you ask for `NetServer` or `NetClient`.

The panel's port and address are fixed in the build. When players or the command line choose them, add the plugins in code as shown here; code wins over the panel.

## The project layout

| Project | References | Contains |
|---|---|---|
| `<Game>.Shared` | Yeti.Core, Yeti.Net (+ physics) | Components, the simulation, the network contract, server gameplay |
| `<Game>.Server` | Shared only | `Program.cs`: `NetServerPlugin` and your plugins. Headless. |
| `<Game>.Client` | Shared, Yeti.Client | `Program.cs`: `NetClientPlugin`, input, drawing, UI, sound |

The rule that keeps this working: **Shared never references graphics.** The server build has no graphics library at all, and publishing a server fails if one reaches the output.

## The network contract

Both sides must register the same things in the same order. Put that in one shared method and call it from each side:

```csharp
using System.Numerics;
using Yeti;
using Yeti.Net;
using Yeti.Transforms;

/// <summary>One fixed tick of a player's input. Must be unmanaged: plain numbers, no strings or arrays.</summary>
public struct PlayerInput
{
    public Vector2 Move;
}

public static class GameNet
{
    public const string GameId = "mygame";      // the handshake rejects a different game
    public const int ProtocolVersion = 1;       // bump when anything below changes

    public static void Configure(NetEndpoint net)
    {
        net.Replicate<Transform2D>(NetPrecision.Transform);  // quantized: 1 cm steps, packed angles
        net.Replicate<Ball>();                               // exact
        net.RegisterInput<PlayerInput>();
    }
}
```

`NetServer` and `NetClient` both derive from `NetEndpoint`. The handshake checks the engine's wire version, the game id, the protocol version, the fixed tick rate and a hash of everything registered, and rejects a mismatch with a readable reason. A client and server built against Yeti versions with different wire versions can't connect, so update both together.

## The server

```csharp
var app = new App(new AppConfig { Name = "MyGame.Server" })
    .AddPlugin(new NetServerPlugin(new NetServerConfig { GameId = GameNet.GameId, ProtocolVersion = GameNet.ProtocolVersion, Port = 7777 }))
    .AddPlugin<MyGamePlugin>()       // the simulation
    .AddPlugin<GameServerPlugin>();  // players, input, replication
app.Run();
```

The server plugin registers the contract, spawns a player for each connection and applies its input:

```csharp
public sealed class GameServerPlugin : IPlugin
{
    public void Build(App app)
    {
        var server = app.Resources.Get<NetServer>();
        GameNet.Configure(server);
        app.AddSystem(Phase.PreUpdate, new PlayerLifecycleSystem(server.Events));
        app.AddSystem(Phase.FixedUpdate, new PlayerControlSystem(server), SystemOrder.BeforePhysics);
    }
}
```

- **Connections:** `server.Events.Connected` and `.Disconnected` list this frame's events. Give each player an entity with `NetOwner(e.Connection)`, so its owner's client knows which one is theirs.
- **Input:** in a fixed system, `server.TryGetCommand<PlayerInput>(entity, out var input)` gives that entity's owner's input for this tick. If a packet is late, it repeats the last one.
- **Replication:** tag an entity `Replicated` and the server sends it to every client: the components you registered with `Replicate<T>()`, plus its parent and its `NetOwner`. Asset handles go as paths, and entity references are remapped. Clients that join late get the full state.

The template's `PlayerLifecycleSystem`, `PlayerControlSystem` and `ReplicateBallsSystem` are short, complete examples of each.

## The client

```csharp
var app = new App(new AppConfig { Name = "MyGame" })
    .AddPlugin(new ClientPlugin(new WindowConfig { Width = 1280, Height = 720 }))
    .AddPlugin(new NetClientPlugin(new NetClientConfig
    {
        GameId = GameNet.GameId,
        ProtocolVersion = GameNet.ProtocolVersion,
        Address = "localhost",
        Port = 7777,
    }));
var client = app.Resources.Get<NetClient>();
GameNet.Configure(client);

var move = app.Resources.Get<InputActions>().Vector2("move").BindKeys(Key.A, Key.D, Key.W, Key.S);
app.AddSystem(Phase.FixedUpdate, new SendInputSystem(move, app.Resources.Get<NetInput<PlayerInput>>()));
app.Run();

sealed class SendInputSystem(InputAction move, NetInput<PlayerInput> input) : GameSystem
{
    protected override void OnUpdate() => input.Current.Move = move.Vector; // sent at the end of the fixed step
}
```

Replicated entities appear on the client with the registered components. They don't come with your visuals, so a client system adds them: the template's `BallVisualsSystem` gives every new `Ball` a `CircleShape`. Your own entities are tagged `LocallyOwned`.

The client draws other entities slightly in the past (`InterpolationDelay`, 0.1 s by default), interpolating between snapshots, so movement looks smooth despite packet timing.

### Timeouts

- **Connecting:** a connection attempt that hasn't been welcomed within `NetClientConfig.ConnectTimeout` (10 s by default; `double.PositiveInfinity` waits forever) gives up with `DisconnectCause.Timeout`. With a connect token that lists several servers, it moves on to the next one.
- **Connected:** a client that hears nothing from the server for `DisconnectTimeout` (5 s) disconnects.

### Messages

For one-off events (chat, "match started", "play a sound"), register a message type on both sides and send it:

```csharp
public struct ScoreChanged { public int Score; }   // unmanaged, or register with a writer and reader

net.RegisterMessage<ScoreChanged>();                                  // in Configure, on both sides
server.Broadcast(new ScoreChanged { Score = 3 }, Delivery.ReliableOrdered);  // or server.Send(connection, ...)
foreach (var m in client.Received<ScoreChanged>()) { /* m.Message.Score */ }
```

## Prediction

Without prediction, your own character responds a full round trip after you press a key. With it, the client runs the same gameplay for your entity immediately, and corrects itself when the server disagrees.

1. Set `NetClientConfig.PredictOwned = true`. Your own entities are tagged `Predicted`.
2. Register the gameplay that moves them as **predicted systems**, on both sides, instead of with `app.AddSystem`:

```csharp
// Server: runs for every entity, as normal.
server.AddPredictedSystem(new PlayerControlSystem(server), SystemOrder.BeforePhysics);

// Client: runs for Predicted entities only, and is replayed after a correction.
client.AddPredictedSystem(new PlayerControlSystem(client), SystemOrder.BeforePhysics + 10);
client.AddPredictedSystem(new MovementSystem(arena));
```

Read input with `TryGetCommand<T>` on the `NetEndpoint` you were given, never from input actions directly, so a replay sees the input of the tick it's replaying. When a correction arrives, the client rewinds, replays its unacknowledged inputs and smooths the visible difference (`PredictionSmoothing`).

Predicted code must be deterministic: fixed step only, no wall-clock time, explicitly seeded randomness. The Bounce sample's `BounceNet.AddPrediction` is a working example; try `Bounce.Client --connect localhost --latency 150` with and without `--no-predict`.

### Predicted character controllers

A [character controller](physics.md#character-controllers) is a good fit for a predicted player: it moves only when your code calls `Move`, and the result depends only on its input and the world. Three things make it replay correctly:

1. **Replicate what a move starts from:** the transform and the controller's state. Replicate your own motion component too, if it carries velocity between steps:

```csharp
net.Replicate<Transform3D>(NetPrecision.Transform);
net.Replicate<CharacterControllerState3D>();   // grounded, platform pose: what the next move starts from
net.Replicate<PlayerMotion>();                 // your velocity, if it carries over between steps
net.Replicate<JumpAssist3D>();                 // if you use it: its timers are state too
```

2. **Move from the command, inside a predicted system**, as with any predicted gameplay.
3. **Don't touch the world twice.** During a replay, pass `sideEffects: false`. The move and its state come out the same, but dynamic bodies aren't pushed again and `ControllerHit3D` isn't raised again:

```csharp
public sealed class PlayerMoveSystem(NetEndpoint net, PhysicsWorld3D physics) : QuerySystem<PlayerMotion>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                if (!net.TryGetCommand<PlayerInput>(entity, out var input)) continue;
                ref var motion = ref chunk.Span1[i];
                motion.Velocity = new Vector3(input.Move.X, 0, input.Move.Y) * 5f;
                physics.Move(entity, motion.Velocity * Delta, sideEffects: !net.IsReplaying);
            }
    }
}
```

Only predicted entities re-simulate. Platforms, other players and pushed props aren't rewound, so a replay rides a platform where it is now. Corrections near moving platforms are therefore usually small, but not zero.

### Replicating animation parameters

Animation graphs are client-only, but what drives them isn't. `AnimationParameters` is a plain Core component that shared gameplay sets (`speed`, `grounded`, a `jump` trigger), so the server sets it too and replicates it like any other component:

```csharp
net.Replicate<AnimationParameters>();
```

Every client's graph then plays the same states for remote players. A predicted client's own player animates from the values its own prediction writes.

**Triggers** are counters, so they survive replication: each client's graph remembers how many it has consumed. A trigger fires exactly once per `SetTrigger`, a snapshot can't re-fire a consumed one, and a client that joins late doesn't replay old triggers. The graph never writes back, so nothing flows from client to server. [Animation](animation.md#parameters-shared-gameplay) has the details.

## Host mode (listen server)

One player hosts and plays, and others connect to them. Add the *server* plugin to the client app with `LocalPlayer = true`:

```csharp
app.AddPlugin(new NetServerPlugin(new NetServerConfig { GameId = GameNet.GameId, Port = 7777, LocalPlayer = true }));
```

The host's player is an ordinary connection to its own in-process server, with no socket and no delay, so the server gameplay treats everyone the same. Try it with `Bounce.Client --host`, then `Bounce.Client --connect localhost` in a second terminal.

## Security: connect tokens

By default (`NetSecurity.None`) anyone who can reach the port can join, and the server logs an error at startup to remind you. That's fine on a LAN or in tests. For a public server, use **connect tokens**:

1. Players sign in to **your login service** (a web service you run), which checks their account and issues a token with `ConnectTokenIssuer.Create(...)`. The token is sealed with a secret key, names the servers it's valid for, and expires within 5 minutes.
2. The client connects with it: `client.Connect(ConnectToken.FromBase64(text))`.
3. The server, started with `NetSecurity.Tokens(key, publicAddresses)`, checks the token before allocating anything, then encrypts every packet. `server.GetUser(connection)` tells your gameplay who the player is.

The session keys come from the token, mixed with 16 random bytes (a **salt**) the server picks for each connection. So even a recorded, replayed connection to a restarted server gets fresh keys and can't decrypt or inject anything. The client accepts a salt only once a message really opens under it, so a forged salt can't break a session. This is automatic; there's nothing to configure.

```csharp
var key = NetSecurityKey.Load("env:YETI_NET_KEY");   // or file:<path>, or base64
var security = NetSecurity.Tokens(key, ["203.0.113.10:7777"]);
app.AddPlugin(new NetServerPlugin(new NetServerConfig { GameId = GameNet.GameId, Security = security }));
```

`samples/LoginService` is a minimal login service (ASP.NET Core) that issues tokens, and the Bounce README shows the whole flow locally. A real login service must use HTTPS, rate-limit sign-ins and check a real user database or platform ticket.

## Run Server + Clients from the editor

In YetiEditor, **Game > Run Server + Clients...** (or its button in the toolbar) asks for the number of clients, the port and any extra client arguments. It builds both projects, starts the headless server with `--port P`, then starts N clients with `--connect localhost:P`. Their output appears in the Output panel. **Game > Stop Running Games** stops them all, and they're also stopped if the editor exits, reloads or crashes.

It needs `serverProject` and `clientProject` in `yeti.project.json`, and your server and client must accept `--port` and `--connect host:port`, as the `yeti-net` template's do.

Inside the editor itself, Play runs the scene offline with your game plugin, without networking.

## More

- **Relevance:** `server.Relevance = new MyFilter()` (an `IRelevanceFilter`) chooses which entities each client receives. Bounce's `NearPlayerRelevance` sends only balls near each player.
- **Custom transports:** `NetServerConfig.Transport` / `NetClientConfig.Transport` take a factory for your own `INetTransport` (a relay, a platform's networking). UDP through LiteNetLib is the default, and `LoopbackNetwork` runs in-process for tests.
- **Testing on a bad network:** `NetClientConfig.SimulateLatencyMs` and `SimulatePacketLoss`. For automated tests, run a server and clients in one process over a `LoopbackNetwork` ([Testing your game](testing.md#networked-gameplay)).
- **Very large entities:** a snapshot message is capped at `MaxReliableMessageBytes` (64 KiB by default, on both configs). A single replicated entity bigger than that can't be sent: the server leaves it out of snapshots and logs one warning, and everything else keeps replicating. Split huge state across entities, or send it as messages.
- **Deploying:** `deploy/` has a Dockerfile for any `*.Server` project, and `deploy/README.md` explains running servers on Linux.

**Limits:** no lag compensation (rewinding the world for hit checks), choosing message channels, and matchmaking or lobbies (that's your login service's job, or a platform's). Protection against volumetric (DDoS) attacks needs a host or a relay in front of the server.

## See also

- [Add a second player over the network](how-to/second-player.md): the short version, from the template.
- API: [NetServer](xref:Yeti.Net.NetServer), [NetClient](xref:Yeti.Net.NetClient), [NetEndpoint](xref:Yeti.Net.NetEndpoint), [NetSecurity](xref:Yeti.Net.NetSecurity).
- [Design](../DESIGN.md), "Networking", for the wire-level details.

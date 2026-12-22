# Add a second player over the network

**You'll have:** a server with two players in it, each steering their own ball, and a dash that both of them see. Then the same with a friend's computer.

The networked template already does the first half: its server gives every client a player. This guide runs it, then adds something of your own.

## 1. Two players

Make a project from the **Networked** template in YetiEditor, named `NetGame`, or:

```sh
dotnet new yeti-net -n NetGame --YetiSource /path/to/Yeti/src
```

In YetiEditor choose **Game > Run Server + Clients...**, set 2 clients and start. Or use three terminals:

```sh
dotnet run --project NetGame.Server
dotnet run --project NetGame.Client -- --connect localhost      # twice
```

Each window steers one ball with WASD. The server decides everything: clients send what they press and draw what comes back.

## 2. Add a dash

An action needs three things: an **input** the client sends, a **component** the server replicates, and a **system** on the server that turns one into the other. Create `NetGame.Shared/Dash.cs`:

```csharp
using System.Numerics;
using Yeti;
using Yeti.Net;

namespace NetGame;

/// <summary>What the client sends each tick, besides the template's PlayerInput.</summary>
public struct DashInput
{
    public bool Pressed;
}

/// <summary>A ball that is dashing. Replicated, so every player sees it.</summary>
public struct Dash : IComponent
{
    public float Left; // seconds; 0 when not dashing
}

/// <summary>The part of the network contract this file adds. Both sides call it, after GameNet.Configure.</summary>
public static class DashNet
{
    public static void Configure(NetEndpoint net)
    {
        net.Replicate<Dash>();
        net.RegisterInput<DashInput>();
    }
}

/// <summary>Server: a dash triples a ball's speed for a moment. The client only asks; the server decides.</summary>
public sealed class DashSystem(NetEndpoint net) : QuerySystem<Velocity2D, Dash>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var dash = ref chunk.Span2[i];
                dash.Left = MathF.Max(0f, dash.Left - Delta);
                if (dash.Left > 0f || !net.TryGetCommand<DashInput>(chunk.Entities[i], out var input) || !input.Pressed) continue;
                ref var velocity = ref chunk.Span1[i].Value;
                if (velocity == Vector2.Zero) continue;
                velocity *= 3f;
                dash.Left = 0.5f;
            }
    }
}
```

In `NetGame.Shared/NetGamePlugin.cs`, use it on the server. In `GameServerPlugin.Build`, right after `GameNet.Configure(server);`:

```text
DashNet.Configure(server);
app.AddSystem(Phase.FixedUpdate, new DashSystem(server));
```

and in `PlayerLifecycleSystem`, give each new ball a `new Dash()` next to its `new NetOwner(e.Connection)`.

On the client, create `NetGame.Client/DashClient.cs`:

```csharp
using Yeti;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Net;

namespace NetGame;

/// <summary>Sends the dash key, and draws dashing balls bigger.</summary>
public sealed class DashClientPlugin : IPlugin
{
    public void Build(App app)
    {
        DashNet.Configure(app.Resources.Get<NetClient>());
        var key = app.Resources.Get<InputActions>().Button("dash").Bind(Key.Space).Bind(GamepadButton.RightFaceDown);
        app.AddSystem(Phase.FixedUpdate, new SendDashSystem(key, app.Resources.Get<NetInput<DashInput>>()));
        app.AddSystem(Phase.Update, new DashVisualsSystem());
    }
}

public sealed class SendDashSystem(InputAction key, NetInput<DashInput> input) : GameSystem
{
    protected override void OnUpdate() => input.Current.Pressed = key.IsDown;
}

public sealed class DashVisualsSystem : QuerySystem<Dash, Ball, CircleShape>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                chunk.Span3[i].Radius = chunk.Span2[i].Radius * (chunk.Span1[i].Left > 0f ? 1.4f : 1f);
    }
}
```

In `NetGame.Client/Program.cs`, right after `GameNet.Configure(client);`:

```text
app.AddPlugin<DashClientPlugin>();
```

Raise `GameNet.ProtocolVersion` to 2, so an old client gets a clear message instead of nonsense. Run the server and two clients again: Space makes a ball leap forward, and both windows show it swell.

## 3. A friend's computer

1. Start the server on your machine. It listens on **UDP** port 7777 (`--port` changes it).
2. Allow that UDP port in your firewall. Over the internet, also forward it in your router.
3. Your friend runs the client with `--connect <your address>:7777`.

Anyone who can reach the port can join, and the log warns about it. Before you open a server to the public, turn on [connect tokens](../multiplayer.md#security-connect-tokens).

## Common mistakes

- **"Rejected" on connect.** Both sides must register the same types in the same order, with the same game id and protocol version. Rebuild both.
- **The component never arrives.** Register it with `Replicate<T>()` on both sides, and put it on an entity tagged `Replicated` (the template tags every ball).
- **Movement lags behind the keys.** That's the round trip to the server. [Prediction](../multiplayer.md#prediction) hides it.
- **Trusting the client.** Send "dash pressed", never "I am here now". The server checks and decides.

## Next

- Let one player host without a separate server: [Host mode](../multiplayer.md#host-mode-listen-server).
- Test it without windows: [Networked gameplay](../testing.md#networked-gameplay).
- Run it on a Linux box: [Publish a build](publish-a-build.md) and `deploy/README.md` in the repository.

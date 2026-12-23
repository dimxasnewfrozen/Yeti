# Testing your game

Gameplay code can be tested without the editor, a window or a GPU. The `Yeti.Testing` package gives you a `TestApp`: a headless `App` with deterministic time, in-memory assets and saves, simulated input, and helpers to load scenes, find entities and assert. It works with any test framework (xUnit, NUnit, MSTest); failed checks throw a plain `TestAssertionException`.

The engine's own tests use it too.

## Set up a test project

In YetiEditor, **Game > Add Tests** makes one, with a first test that runs the first scene, and **Game > Run Tests** runs them. The rest of this section does it by hand.

Add a test project next to your gameplay library (`<Game>.Shared`), for example `MyGame.Tests/MyGame.Tests.csproj`. In a game made from a Yeti template, `YetiReference` picks the package or the engine source the same way the other projects do:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../MyGame.Shared/MyGame.Shared.csproj" />
    <YetiReference Include="Yeti.Testing" />
    <PackageReference Include="xunit.v3" Version="4.0.4" />
  </ItemGroup>
</Project>
```

Run the tests with `dotnet run --project MyGame.Tests`. xunit v3 test projects are programs, so that works with no extra setup. To use `dotnet test` on the .NET 10 SDK, add a `global.json` next to your solution that selects the new test platform, as the Yeti repository does:

```json
{ "test": { "runner": "Microsoft.Testing.Platform" } }
```

Outside a template game, reference the `Yeti.Testing` package (or the project) directly. `Yeti.Testing` depends only on `Yeti.Core`, so tests run on a build server with no display, like a dedicated server does. It can't test client-only code (rendering, audio, UI, animation), which needs a window.

## A first test

Say the game has a poison system and a plugin that adds it, together with a "cure" input action:

```csharp
public struct Health : IComponent { public int Value; }
public struct Poisoned : IComponent { public int DamagePerStep; }

public sealed class PoisonSystem : QuerySystem<Health, Poisoned>
{
    private readonly List<Entity> _dead = [];

    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
        {
            var health = chunk.Span1;
            var poison = chunk.Span2;
            for (var i = 0; i < chunk.Length; i++)
            {
                health[i].Value -= poison[i].DamagePerStep;
                if (health[i].Value <= 0) _dead.Add(chunk.Entities[i]);
            }
        }
        foreach (var e in _dead) e.Delete();
        _dead.Clear();
    }
}

public sealed class PoisonPlugin : IPlugin
{
    public void Build(App app)
    {
        app.AddSystem(Phase.FixedUpdate, new PoisonSystem());
        // ... plus a system that removes Poisoned when the "cure" action is pressed
    }
}
```

The test creates an app with the plugin, adds an entity, steps time and checks the result:

```csharp
using Yeti.Testing;

public class PoisonTests
{
    [Fact]
    public void Poison_kills_after_enough_steps()
    {
        using var test = TestApp.Create(app => app.AddPlugin<PoisonPlugin>());
        test.World.CreateEntity(new Name("Hero"), new Health { Value = 10 }, new Poisoned { DamagePerStep = 3 });

        test.StepFixed(3);
        Assert.Equal(1, test.Find("Hero").Get<Health>().Value);

        test.StepFixed(1);
        test.AssertNone<Health>();
    }
}
```

`TestApp.Create` builds the app with every built-in plugin, runs your `configure` callback (add your plugins and systems there), and starts it. Dispose it at the end of the test to shut the app down.

## Time

Nothing in a `TestApp` reads the real clock. Time moves only when you step it, so a test gives the same result on every run and every machine.

| Call | What it runs |
|---|---|
| `Step(n)` | `n` frames, each one fixed step long: one `FixedUpdate` per frame at normal speed |
| `StepFixed(n)` | exactly `n` fixed steps, whatever `Time.Scale` is; while paused, each is a `Time.StepOnce` frame |
| `StepSeconds(s)` | `s` seconds of game time in fixed-step-sized frames (the last one shorter) |
| `Frame(dt)` | one frame of `dt` real seconds, e.g. a long frame to test catch-up |

The fixed rate is `TestAppOptions.FixedHz` (60 by default). `test.Random` is a `System.Random` seeded with `TestAppOptions.Seed`; it is also the app's `Random` resource, so systems that take their randomness from there replay identically.

## Input

`test.Input` simulates a device backend. A change takes effect in the next frame, exactly as real input would, so `WasPressed` and `WasPressedFixed` fire as in the game:

```csharp
test.Input.Tap("cure");          // press an action for one frame, without knowing its keys
test.Input.Press(Key.Space);     // held until Release
test.Input.Hold(Key.D, 30);      // held for 30 frames, then released
test.Input.SetVector("move", new Vector2(1, 0));
test.Input.Touch(0, new Vector2(100, 200)); // finger 0 down (or moved); Lift(0) ends it
test.Step();
```

Actions are driven through an `IInputSource` that `TestInput` binds to the action the first time you use it, so its value combines with the action's own bindings as usual.

## Scenes, assets and saves

Asset files live in memory, in `test.Files`. Write a file there and load it as usual:

```csharp
test.Files.Write("stats/slime.data.json", """{ "type": "game.enemy-stats", "version": 1, "data": { "Health": 2 } }""");
var level = test.LoadScene("level1.scene.json", json); // writes it and loads it
var root = test.Spawn(level);

var slime = test.Find("Slime");         // by Name; fails unless exactly one matches
test.AssertCount<Health>(3);
var all = test.All<Poisoned>();         // ordered by entity id
```

To test your real content, point `TestAppOptions.AssetDirectory` at the game's `assets` folder. In-memory files still override files on disk.

- **Hot reload is deterministic.** Writing a file in `test.Files` reloads every asset built from it at the next frame. Background loads run on the thread pool; `test.WaitForAssets()` runs zero-length frames until they are done, without moving game time.
- **Saving scenes.** `test.SaveScene(path, options)` writes the world into the in-memory files, and `test.SceneJson(options)` returns it as a string. The engine's own `Scenes.Save(world, path)` and `DataAssets.Save` always write to disk.
- **The real game, somewhere else.** With the environment variable `YETI_DATA` set to a folder, a game keeps its saves, settings and crash reports there instead of in the player's data folder.
- **Saves and settings.** `SaveGames` and `Settings<T>` write to `test.Saves`, a `MemorySaveStorage`, never to the player's data folder. Set `FailWrites` on it to test a full disk.

## Networked gameplay

Server and client are both ordinary apps, so a test can run one of each in the same process. A `LoopbackNetwork` connects them through memory, with no sockets. Give both configs its `CreateTransport`, and step both apps in turn:

```csharp
using Yeti.Net;
using Yeti.Testing;

[Fact]
public void Client_connects_and_gets_a_player()
{
    var network = new LoopbackNetwork();
    using var server = TestApp.Create(app =>
    {
        app.AddPlugin(new NetServerPlugin(new NetServerConfig { GameId = GameNet.GameId, Port = 1, Transport = network.CreateTransport }));
        app.AddPlugin<GameServerPlugin>();
    });
    using var client = TestApp.Create(app =>
    {
        app.AddPlugin(new NetClientPlugin(new NetClientConfig
        {
            GameId = GameNet.GameId, Address = "loopback", Port = 1, Transport = network.CreateTransport,
        }));
        GameNet.Configure(app.Resources.Get<NetClient>());
    });

    var net = client.Get<NetClient>();
    for (var i = 0; i < 300 && net.State != NetClientState.Connected; i++)
    {
        server.Step();
        client.Step();
    }
    Assert.Equal(NetClientState.Connected, net.State);
}
```

The game state steps deterministically, but the network endpoints keep their own clock for pings and timeouts, which reads real time. Keep networked tests to "does it connect, replicate, apply input" checks with generous step counts, and leave timing-sensitive checks to the engine. (The engine's own networking tests use a fully simulated clock, latency and loss, `SimNet` in `tests/Yeti.Net.Tests`; it relies on engine internals and isn't public.)

## Logs

Log messages are collected in `test.Log` instead of being printed: check `Warnings` and `Errors`, or call `test.Log.AssertNoErrors()` at the end of a test. Set `TestAppOptions.EchoLog` to print them as well.

## Options

`TestApp.Create(new TestAppOptions { ... }, configure)` takes the fixed rate, seed, the built-in plugins (`DefaultPlugins`), plugins to add before the built-ins (`EarlyPlugins`), a real asset folder, pre-filled `Files` and `Saves`, and a last `Config` hook for any other `AppConfig` setting.

## Many Apps in one process

Test runners run tests in parallel, so many `TestApp`s live in one process at once, each on its own thread. That's supported: each App has its own world, resources, physics and navigation. A few things are process-wide by design and are safe to use from any thread:

- **Type registries:** scene names of components (`[SceneName]`), `GameTypes`, scene value converters, and replication codecs. Register converters (`SceneValueConverters.Register`) once at startup, before any App saves or loads the type.
- **Limits on file contents:** `TileGrid.MaxCells` and `SpriteClip.MaxNames`. They apply to every App in the process. A test that changes one should restore it, and run in a collection with `DisableParallelization = true`.
- **`GameTypes.Resolver`:** a host-level hook (the editor sets it for game reloads).
- **The audio device and its reverb (clients):** raylib opens one audio device per process with a single hook on the final mix, so every App's `AudioReverb` shares one reverb. The hook is reference-counted (one App detaching doesn't remove another's), and the settings applied last win. Headless test Apps don't open the device, so this only matters for several client Apps playing sound at once.

`tests/Yeti.Stress.Tests` runs 12 Apps at once through scenes, converters, data assets, scripts, 2D and 3D physics with controllers, navigation and animation parameters, and checks that every App gets the same, correct results. It does this in-process, and in fresh processes, where first-time registrations race.

## Without a TestApp

The helpers in `WorldAssert` (`Count<T>`, `All<T>`, `Named`, `AssertExists<T>`, `AssertCount<T>`, `AssertNamed`) work on any `World`, and `MemoryFileProvider` and `MemorySaveStorage` plug into any `AppConfig` (`Assets.Files`, `SaveStorage`).

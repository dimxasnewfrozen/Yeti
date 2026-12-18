# Testing your game

Gameplay code can be tested without the editor, a window or a GPU. The `Yeti.Testing` package gives you a `TestApp`: a headless `App` with deterministic time, in-memory assets and saves, simulated input, and helpers to load scenes, find entities and assert. It works with any test framework (xUnit, NUnit, MSTest); failed checks throw a plain `TestAssertionException`.

The engine's own tests use it too.

## Set up a test project

Add a test project next to your gameplay library (`<Game>.Shared`) and reference both:

```xml
<ItemGroup>
  <ProjectReference Include="../MyGame.Shared/MyGame.Shared.csproj" />
  <PackageReference Include="Yeti.Testing" />
  <PackageReference Include="xunit.v3" />
</ItemGroup>
```

`Yeti.Testing` depends only on `Yeti.Core`, so tests run on a build server with no display, like a dedicated server does.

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
- **Saves and settings.** `SaveGames` and `Settings<T>` write to `test.Saves`, a `MemorySaveStorage`, never to the player's data folder. Set `FailWrites` on it to test a full disk.

## Logs

Log messages are collected in `test.Log` instead of being printed: check `Warnings` and `Errors`, or call `test.Log.AssertNoErrors()` at the end of a test. Set `TestAppOptions.EchoLog` to print them as well.

## Options

`TestApp.Create(new TestAppOptions { ... }, configure)` takes the fixed rate, seed, the built-in plugins (`DefaultPlugins`), plugins to add before the built-ins (`EarlyPlugins`), a real asset folder, pre-filled `Files` and `Saves`, and a last `Config` hook for any other `AppConfig` setting.

## Without a TestApp

The helpers in `WorldAssert` (`Count<T>`, `All<T>`, `Named`, `AssertExists<T>`, `AssertCount<T>`, `AssertNamed`) work on any `World`, and `MemoryFileProvider` and `MemorySaveStorage` plug into any `AppConfig` (`Assets.Files`, `SaveStorage`).

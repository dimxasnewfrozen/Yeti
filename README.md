# Yeti

Yeti is a 2D and 3D game engine for C#/.NET 10 that uses an entity component system (ECS). It's an SDK: games use only `Yeti.*` APIs, while [Friflo.Engine.ECS](https://github.com/friflo/Friflo.Engine.ECS) and [raylib](https://www.raylib.com/) do the work underneath. It supports headless dedicated servers on Windows and Linux.

See [docs/DESIGN.md](docs/DESIGN.md) for the architecture and roadmap.

## Packages

| Package | What | Servers? |
|---|---|---|
| `Yeti.Core` | ECS world, app loop, phases, fixed timestep, plugins | ✅ |
| `Yeti.Physics2D` | 2D rigid bodies, colliders, contacts, raycasts | ✅ |
| `Yeti.Tiled` | Tiled (.tmx/.tmj) maps: data, spawning, collision rects | ✅ |
| `Yeti.Client` | window, cameras, shapes, sprites, animation, text, tilemaps, input | ❌ |
| `Yeti.Editor` | debug overlay and tooling (Debug builds) | ❌ |

## Hello Yeti

```csharp
using Yeti;
using Yeti.Client;

var app = new App(new AppConfig { Name = "My Game" })
    .AddPlugin(new ClientPlugin(new WindowConfig { Width = 1280, Height = 720 }))
    .AddPlugin<MyGamePlugin>();
app.Run();

class MyGamePlugin : IPlugin
{
    public void Build(App app)
    {
        app.AddSystem(Phase.FixedUpdate, new MovementSystem());   // a Yeti QuerySystem<...>
        app.OnStartup(a => a.World.CreateEntity(new Transform2D(new(100, 100))));
    }
}
```

To run the same game as a dedicated server, leave out `ClientPlugin`. The app then runs headless.

## Build and run

```sh
dotnet build
dotnet test
dotnet run --project samples/Bounce.Client               # windowed; F1 toggles the debug overlay
dotnet run --project samples/Bounce.Server               # headless server; Ctrl+C to stop
dotnet run --project samples/Platformer.Client           # 2D platformer: Tiled map, physics, sprites, camera
dotnet pack -c Release                                   # -> artifacts/packages/*.nupkg
```

The .NET 10 SDK or newer is required.

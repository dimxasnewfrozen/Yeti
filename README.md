<p align="center">
  <img src="docs/images/yeti.png" width="200" alt="Yeti's mascot: a laughing yeti with orange goggles">
</p>

<h1 align="center">Yeti</h1>

Yeti is a 2D and 3D game engine for C# and .NET 10. You write your game as an ordinary .NET program, build its levels in the Yeti editor, and publish it for Windows and Linux with one command. The same game code also runs without a window, as a dedicated server.

![A hunter with a bow on a path through a sunlit forest, from the Wildwood sample](docs/images/wildwood.jpg)

*[Wildwood](samples/Wildwood/README.md), one of the samples: a short, playable forest hunt.*

**Yeti is in preview.** The packages aren't on NuGet yet, so you use it from this repository, and the API can still change.

## Make a game

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) or newer, on Windows or Linux.

```sh
git clone https://github.com/dimxasnewfrozen/Yeti.git
cd Yeti
dotnet run --project src/Yeti.EditorApp
```

That builds and opens **YetiEditor**. Under **New project** pick a name, a folder and the 2D, 3D or Networked template, then press **Create**. Press **Play** to run the game in the editor.

A system in Yeti looks like this. It turns everything that has a `Spin`:

```csharp
public struct Spin : IComponent { public float Speed; }

public sealed class SpinSystem : QuerySystem<Transform2D, Spin>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                chunk.Span1[i].Rotation += chunk.Span2[i].Speed * Delta;
    }
}
```

## Where to go next

The documentation is at **https://dimxasnewfrozen.github.io/Yeti/**, or in [docs/guides](docs/guides/index.md):

- [Getting started](docs/guides/getting-started.md), then [Your first 2D game](docs/guides/first-2d-game.md) or [Your first 3D scene](docs/guides/first-3d-scene.md)
- [Build Forest, step by step](docs/guides/build-forest/index.md): make a 3D game in the editor, click by click, from an empty project
- [How-to guides](docs/guides/how-to/index.md): a character, an enemy, menus, saving, a forest, multiplayer and more, with the full code
- [Coming from Unity, Godot or Unreal](docs/guides/coming-from-unity-godot-unreal.md)
- [Release notes](docs/RELEASE-NOTES.md)

## What's in it

| Area | |
|---|---|
| **Editor** | Scenes, linked prefabs, inspector, tile maps, terrain, animation graphs, a profiler, Play and Stop, code reload that keeps your scene |
| **Gameplay** | Entity component system, C# scripts, input with rebinding, 2D and 3D physics, character controllers, navigation, behaviour trees, dialogue, saves |
| **Rendering** | 2D sprites and tile maps; 3D with physically based materials, shadows, terrain, foliage, skeletal animation and post-processing. Runs on Vulkan, with SDL3 and OpenGL fallbacks ([requirements](docs/guides/backends.md)) |
| **Multiplayer** | Authoritative servers, replication, client-side prediction, hosting from the game, encrypted connections |
| **Shipping** | One-command publish, asset packs, Docker images for servers, crash reports, Steam, localization |

Everything is an opt-in package. [Design](docs/DESIGN.md#packages) lists them, and the open-source libraries underneath.

## Samples

```sh
dotnet run --project samples/Wildwood/Wildwood.Client
```

| Sample | Shows |
|---|---|
| [Wildwood](samples/Wildwood/README.md) | A forest hunt with scanned trees, dense grass, wind and mist, and a panel (F1) that switches each effect |
| [Forest](samples/Forest/README.md) | A small action RPG: a quest, dialogue, enemies, day and night, saves, English and German |
| [Platformer](samples/Platformer.Client/README.md) | A small complete 2D game: menus, two levels made in the editor, music, saves |
| [Sandbox3D](samples/Sandbox3D.Client/README.md) | 3D features one by one, each behind a key or a flag |
| [Bounce](samples/Bounce.Client/README.md) | The basics, and multiplayer: a server, clients, prediction, hosting |
| [LoginService](samples/LoginService/README.md) | A login service for secured servers |

## Working on Yeti itself

```sh
dotnet build Yeti.slnx
dotnet test
```

[Working on Yeti](docs/CONTRIBUTING.md) covers the checks, CI and the documentation site. [AGENTS.md](AGENTS.md) has the engine rules, [docs/ROADMAP.md](docs/ROADMAP.md) the plans and [docs/DECISIONS.md](docs/DECISIONS.md) the reasons. To run servers in Docker or on Linux, see [deploy/README.md](deploy/README.md).

## Licence

Yeti is [MIT licensed](LICENSE): free to use, change and sell with, and there are no royalties on games made with it. The libraries, fonts and sample art it includes keep their own licences.

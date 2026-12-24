<p align="center">
  <img src="docs/images/yeti.png" width="180" alt="Yeti's mascot: a laughing yeti with orange goggles">
</p>

<h1 align="center">Yeti</h1>

<p align="center">
  <b>The open source game engine where your game is a normal C# project.</b><br>
  2D, 3D and online games, with a full editor and its own Vulkan renderer.
</p>

<p align="center">
  <a href="https://github.com/dimxasnewfrozen/Yeti/actions/workflows/ci.yml"><img src="https://github.com/dimxasnewfrozen/Yeti/actions/workflows/ci.yml/badge.svg?branch=main" alt="CI status"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/licence-MIT-blue" alt="MIT licence"></a>
  <img src="https://img.shields.io/badge/.NET-10-512BD4" alt=".NET 10">
  <img src="https://img.shields.io/badge/platforms-Windows%20%7C%20Linux-2ea44f" alt="Windows and Linux">
</p>

<p align="center">
  <a href="docs/guides/getting-started.md"><b>Get started</b></a> ·
  <a href="https://dimxasnewfrozen.github.io/Yeti/">Website</a> ·
  <a href="https://dimxasnewfrozen.github.io/Yeti/guides/index.html">Documentation</a> ·
  <a href="#play-a-sample">Samples</a> ·
  <a href="docs/ROADMAP.md">Roadmap</a>
</p>

![A hunter with a bow on a path through a sunlit forest](docs/images/wildwood.jpg)

<p align="center"><i>A real frame from <a href="samples/Wildwood/README.md">Wildwood</a>, a playable sample in this repository.</i></p>

## Try it

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) and Windows or Linux.

```sh
git clone https://github.com/dimxasnewfrozen/Yeti.git
cd Yeti
dotnet run --project src/Yeti.EditorApp
```

The editor opens. Pick a 2D, 3D or Networked template, press **Create**, then press **Play**.

## Why Yeti

- **It's just C#.** Your game is an ordinary .NET solution. Use your own IDE, debugger, NuGet packages and `dotnet test`. No custom build system, and no second language to learn.
- **Click it together, then take over in code.** Add a player, a camera, enemies, health or a menu from the editor, already working. Change a value, swap one rule, or replace the whole thing with your own.
- **Your server is your game.** The same gameplay code runs without a window as a dedicated Linux server. Prediction, replication and encrypted connections are built in.
- **Modern rendering.** Our own Vulkan 1.3 renderer: ray-traced shadows, reflections and global light, GPU-driven grass, volumetric fog and temporal upscaling. It falls back on older machines.
- **Files you can read.** Scenes and prefabs are JSON with stable ids, so a diff shows what changed and merges work.
- **Yours to keep.** MIT licensed. No fees, no royalties, no accounts.

## The editor

![The Yeti editor with a hunter selected in a forest: the scene tree on the left, its properties on the right](docs/images/editor.jpg)

| | |
|:---:|:---:|
| ![Material editor with metal, rock and bark spheres](docs/images/editor-materials.jpg)<br>**Materials** with a live preview | ![Terrain brush in a valley ringed by mountains](docs/images/editor-terrain.jpg)<br>**Terrain** you sculpt and paint |
| ![A conversation as connected boxes](docs/images/editor-dialogue.jpg)<br>**Dialogue** with choices and conditions | ![An animation graph linking move, jump, punch and dead](docs/images/editor-animation.jpg)<br>**Animation graphs** and blend trees |

Also inside: linked prefabs with overrides, tile maps, behaviour trees, scatter brushes, a profiler, multi-object editing, and code reload that keeps your scene.

## What the code looks like

Attach a script to an object. Its public fields appear in the inspector:

```csharp
public sealed class Bob : Script
{
    public float Height = 0.25f;
    public float Speed = 0.5f;

    private float _baseY, _time;

    public override void OnStart() => _baseY = Entity.Get<Transform3D>().Position.Y;

    public override void OnFixedUpdate()
    {
        _time += Delta;
        Entity.Get<Transform3D>().Position.Y = _baseY + Height * MathF.Sin(_time * Speed * MathF.Tau);
    }
}
```

Or, for thousands of things at once, write a system over plain data:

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

## What's in the box

| | |
|---|---|
| **Gameplay** | Entity component system, scripts, scenes and prefabs, input with rebinding, saves, timers and tweens, localization |
| **Worlds** | Terrain, forests that move in the wind, day and night, tile maps, streaming for large maps |
| **Characters** | Animation graphs, inverse kinematics, root motion, ragdolls, character controllers |
| **Physics** | 2D and 3D bodies, joints, raycasts and triggers, on clients and servers |
| **AI and story** | Behaviour trees, sight and hearing, navmeshes, branching dialogue, quests |
| **Rendering** | Physically based materials, ray tracing, global light, clustered lights, volumetric fog, decals, post-processing, custom shaders |
| **Online** | Authoritative servers, client-side prediction, interest management, encrypted connections, Docker images |
| **Shipping** | One-command builds for Windows and Linux, asset packs, player settings, crash reports, Steam |

Every part is an opt-in package. [Design](docs/DESIGN.md#packages) lists them.

## Play a sample

```sh
dotnet run --project samples/Wildwood/Wildwood.Client
```

| | | |
|:---:|:---:|:---:|
| ![A stag in tall grass](docs/images/wildwood-clearing.jpg) | ![A campfire at night among fireflies](docs/images/wildwood-night.jpg) | ![Two robots fighting in a forest](docs/images/forest-fight.jpg) |
| **[Wildwood](samples/Wildwood/README.md)**<br>A short forest hunt | **The same clearing at night**<br>Fire, fog and fireflies | **[Forest](samples/Forest/README.md)**<br>A small action RPG |

There's also a complete 2D [Platformer](samples/Platformer.Client/README.md), a [3D sandbox](samples/Sandbox3D.Client/README.md) with every feature behind a key, [Bounce](samples/Bounce.Client/README.md) for multiplayer basics, and a [login service](samples/LoginService/README.md) for secured servers.

## Learn it

- **[Getting started](docs/guides/getting-started.md):** from nothing to a running game in about ten minutes.
- **[Build Forest, step by step](docs/guides/build-forest/index.md):** make a whole 3D game in the editor, click by click.
- **[How-to guides](docs/guides/how-to/index.md):** a character, an enemy, menus, saving, multiplayer and more, with the full code.
- **[Coming from Unity, Godot or Unreal](docs/guides/coming-from-unity-godot-unreal.md):** what you know, in Yeti's terms, and what Yeti doesn't have.
- **[API reference](https://dimxasnewfrozen.github.io/Yeti/api/index.html):** every public type.

## Is it ready?

Yeti is a **public preview**. You can build and publish Windows and Linux games with it today, and more than 2,800 automated tests check the engine on every change.

Before you commit a project to it, know that:

- you run Yeti from this repository; there are no NuGet packages or installers
- public API can change between versions, and the [release notes](docs/RELEASE-NOTES.md) list every break
- there are no console, phone or web builds, and macOS builds are experimental
- no commercial game has shipped with it

The [roadmap](docs/ROADMAP.md) has what's next and the known issues.

## How it's made

Yeti is built by a team of AI agents, directed by a person. One agent plans, six specialists write the code (core, graphics, physics, networking, tools and testing), and one reviews. A person sets the goals, tries the results and approves every merge. The agents' [rules](AGENTS.md), every [design decision](docs/DECISIONS.md) and the [milestones](docs/MILESTONES.md) are all in this repository.

It stands on excellent open source work: [Friflo](https://github.com/friflo/Friflo.Engine.ECS) (ECS), [Box2D.NET](https://github.com/ikpil/Box2D.NET) and [BepuPhysics](https://github.com/bepu/bepuphysics2) (physics), [LiteNetLib](https://github.com/RevenantX/LiteNetLib) (networking), [DotRecast](https://github.com/ikpil/DotRecast) (navigation), [SDL](https://www.libsdl.org/) and [raylib](https://www.raylib.com/) (windows, input and sound), [Vortice](https://github.com/amerkoleci/Vortice.Vulkan) (Vulkan) and [Dear ImGui](https://github.com/ocornut/imgui) (the editor's panels).

## Take part

[Report a bug or suggest something](https://github.com/dimxasnewfrozen/Yeti/issues), or read [Working on Yeti](docs/CONTRIBUTING.md) to build and test the engine:

```sh
dotnet build Yeti.slnx
dotnet test
```

## Licence

[MIT](LICENSE). Use Yeti, change it, and sell what you make. The libraries, fonts and sample art it includes keep their own licences.

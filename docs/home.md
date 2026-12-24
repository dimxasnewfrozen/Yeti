---
_layout: landing
---

<img src="images/yeti.png" width="180" alt="Yeti's mascot: a laughing yeti with orange goggles">

# Yeti documentation

Yeti is a 2D and 3D game engine for C# and .NET 10, built on an entity component system. It's an SDK: your game is an ordinary .NET program that uses `Yeti.*` packages, and proven open-source libraries do the work underneath. The same game code runs in a window or as a headless dedicated server, on Windows and Linux.

![A hunter with a bow on a path through a sunlit forest, from the Wildwood sample](images/wildwood.jpg)

## Where to start

- **New to Yeti?** [Getting started](guides/getting-started.md) installs everything and walks you through the editor.
- **Want to build something?** [Your first 2D game](guides/first-2d-game.md) or [Your first 3D scene](guides/first-3d-scene.md).
- **Need one thing?** The [how-to guides](guides/how-to/index.md) go from a new project to a working character, enemy, menu, forest and more, with the full code.
- **Coming from another engine?** [Coming from Unity, Godot or Unreal](guides/coming-from-unity-godot-unreal.md).
- **Looking something up?** The [API reference](api/index.md) covers every public type.

The [guides overview](guides/index.md) lists every page.

## Project documents

- [Design](DESIGN.md): the architecture, package by package.
- [Decisions](DECISIONS.md): every settled design choice and why.
- [Roadmap](ROADMAP.md): what works today, what's next, and the known issues.
- [Milestones](MILESTONES.md): what was built, in order.
- [Publishing](PUBLISHING.md): building a game for release.
- [Release notes](RELEASE-NOTES.md): what changed.
- [Working on Yeti](CONTRIBUTING.md): building, testing and documenting the engine.

## Packages

| Package | What | On servers? |
|---|---|---|
| [Yeti.Core](xref:Yeti) | ECS, app loop and phases, transforms, input actions, assets, scenes and prefabs, scripts, data assets, tile map data, timers, tweens and coroutines, saves | Yes |
| [Yeti.Physics2D](xref:Yeti.Physics2D) | 2D rigid bodies, colliders, triggers, raycasts, joints, character controllers | Yes |
| [Yeti.Physics3D](xref:Yeti.Physics3D) | 3D rigid bodies, primitive, convex-hull and mesh colliders, triggers, raycasts, joints, character controllers | Yes |
| [Yeti.Navigation](xref:Yeti.Navigation) | Navmeshes, a 2D grid, steering agents | Yes |
| [Yeti.AI](xref:Yeti.AI) | Behaviour trees, utility brains, perception | Yes |
| [Yeti.Dialogue](xref:Yeti.Dialogue) | Branching conversations | Yes |
| [Yeti.Tiled](xref:Yeti.Tiled) | Tiled map loading and import | Yes |
| [Yeti.Net](xref:Yeti.Net) | Server and client, replication, prediction, host mode, connect tokens | Yes |
| [Yeti.Client](xref:Yeti.Client) | Window, 2D and 3D rendering, animation, particles, audio, game UI, input devices | No |
| [Yeti.Editor](xref:Yeti.Editor) | The editor panels and their extension API | No |
| [Yeti.Testing](xref:Yeti.Testing) | Headless test helpers: `TestApp`, simulated time and input, in-memory assets and saves | Tests |
| [Yeti.Steam](xref:Yeti.Steam) | Achievements, stats, rich presence, cloud saves | Optional |
| Yeti.Build | Build-time publishing: `YetiPublish`, asset packs, server Dockerfiles ([Publishing](PUBLISHING.md)) | Build only |

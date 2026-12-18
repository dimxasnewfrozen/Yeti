---
_layout: landing
---

# Yeti

Yeti is a 2D and 3D game engine for C# and .NET 10, built on an entity component system. It's an SDK: your game is an ordinary .NET program that uses `Yeti.*` packages, and proven open-source libraries do the work underneath. The same game code runs in a window or as a headless dedicated server, on Windows and Linux.

## Where to start

- **New to Yeti?** [Getting started](guides/getting-started.md) installs everything and walks you through the editor.
- **Want to build something?** [Your first 2D game](guides/first-2d-game.md) or [Your first 3D scene](guides/first-3d-scene.md).
- **Coming from another engine?** [Coming from Unity, Godot or Unreal](guides/coming-from-unity-godot-unreal.md).
- **Looking something up?** The [API reference](api/index.md) covers every public type.

## All guides

- [Getting started](guides/getting-started.md)
- [Your first 2D game](guides/first-2d-game.md)
- [Your first 3D scene](guides/first-3d-scene.md)
- [ECS basics](guides/ecs-basics.md)
- [Scripts and data assets](guides/scripts-and-data-assets.md)
- [Scenes and prefabs](guides/scenes-and-prefabs.md)
- [The editor](guides/editor.md)
- [Rendering and shadows](guides/rendering-and-shadows.md)
- [Animation](guides/animation.md)
- [Physics](guides/physics.md)
- [Multiplayer](guides/multiplayer.md)
- [Extending Yeti](guides/extending-yeti.md)
- [Testing your game](guides/testing.md)
- [Coming from Unity, Godot or Unreal](guides/coming-from-unity-godot-unreal.md)

## Project documents

- [Design](DESIGN.md): the architecture, package by package.
- [Decisions](DECISIONS.md): every settled design choice and why.
- [Roadmap](ROADMAP.md): milestones, done and planned.
- [Publishing](PUBLISHING.md): building a game for release.

## Packages

| Package | What | On servers? |
|---|---|---|
| [Yeti.Core](xref:Yeti) | ECS, app loop and phases, transforms, input actions, assets, scenes and prefabs, scripts, data assets, tile map data, timers, tweens and coroutines, saves | Yes |
| [Yeti.Physics2D](xref:Yeti.Physics2D) | 2D rigid bodies, colliders, triggers, raycasts, joints | Yes |
| [Yeti.Physics3D](xref:Yeti.Physics3D) | 3D rigid bodies, primitive, convex-hull and mesh colliders, triggers, raycasts, joints | Yes |
| [Yeti.Tiled](xref:Yeti.Tiled) | Tiled map loading and import | Yes |
| [Yeti.Net](xref:Yeti.Net) | Server and client, replication, prediction, host mode, connect tokens | Yes |
| [Yeti.Client](xref:Yeti.Client) | Window, rendering (2D and 3D, shadows for every light, instancing, post-processing), GPU-skinned animation, particles, audio, game UI, input devices | No |
| [Yeti.Editor](xref:Yeti.Editor) | The editor panels and their extension API | No |
| [Yeti.Testing](xref:Yeti.Testing) | Headless test helpers: `TestApp`, simulated time and input, in-memory assets and saves | Tests |
| Yeti.Build | Build-time publishing: `YetiPublish`, asset packs, server Dockerfiles ([Publishing](PUBLISHING.md)) | Build only |

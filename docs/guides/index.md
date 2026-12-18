# Guides

These guides walk you through making games with Yeti. Start at the top if you're new; the later ones go deeper.

## Start here

| Guide | What you'll learn |
|---|---|
| [Getting started](getting-started.md) | Install .NET, open YetiEditor, make a 2D project, tour the editor and run the game |
| [Your first 2D game](first-2d-game.md) | A tiny platformer end to end: tile map, player prefab, movement system, coin script, scene switch |
| [Your first 3D scene](first-3d-scene.md) | Camera, lights, meshes and models, materials and shaders, shadows, physics |
| [Coming from Unity, Godot or Unreal](coming-from-unity-godot-unreal.md) | How the concepts you know map to Yeti, and what Yeti doesn't have yet |

## Core concepts

| Guide | What you'll learn |
|---|---|
| [ECS basics](ecs-basics.md) | World, entities, components, systems, queries, phases, the fixed timestep, resources and plugins |
| [Scripts and data assets](scripts-and-data-assets.md) | Per-entity C# scripts and typed data files, and when to use them |
| [Scenes and prefabs](scenes-and-prefabs.md) | Scene files, authored vs runtime entities, linked scenes, Make Local, safe renames |
| [The editor](editor.md) | Shortcuts, Play/Stop, keeping play-mode changes, Ctrl+R reload, extending the editor |

## Going further

| Guide | What you'll learn |
|---|---|
| [Multiplayer](multiplayer.md) | Server/client/shared projects, replication, prediction, host mode, connect tokens, Run Server + Clients |
| [Extending Yeti](extending-yeti.md) | Replacing built-in plugins, file providers, asset loaders, custom rendering |
| [Testing your game](testing.md) | Headless gameplay tests with `Yeti.Testing`: stepping time, simulated input, in-memory scenes and saves |

## Reference

- [API reference](../api/index.md): every public type in the engine packages.
- [Design](../DESIGN.md): how the engine is built, package by package.
- [Decisions](../DECISIONS.md): the settled choices and why they were made.
- [Roadmap](../ROADMAP.md): what's done and what's next.
- [Publishing](../PUBLISHING.md): building a game for release.

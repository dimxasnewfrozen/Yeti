# Guides

New to Yeti? Read [Getting started](getting-started.md) and one of the first-project guides. After that, pick a [how-to guide](how-to/index.md) for the thing you want to build, and come back to the reference pages when you need the details.

## Start here

| Guide | What you'll learn |
|---|---|
| [Getting started](getting-started.md) | Install .NET, open YetiEditor, make a 2D project, tour the editor and run the game |
| [Your first 2D game](first-2d-game.md) | A tiny platformer: tile map, player prefab, movement, coins, a second level |
| [Your first 3D scene](first-3d-scene.md) | Camera, lights and shadows, meshes and models, materials, physics |
| [Coming from Unity, Godot or Unreal](coming-from-unity-godot-unreal.md) | How the concepts you know map to Yeti, and what Yeti doesn't have yet |

## Build Forest, step by step

[A whole game in the editor](build-forest/index.md), click by click, from an empty project: [the world](build-forest/1-world.md), with a sculpted and painted valley, trees, sky and light, [the player](build-forest/2-player.md), [a camp](build-forest/3-camp.md) with day and night, [enemies](build-forest/4-enemies.md), [a quest](build-forest/5-quest.md), [menus and saved games](build-forest/6-menus.md), and [your own rules, a test and a build](build-forest/7-yours.md) to give away.

## How-to guides

[Start-to-finish recipes](how-to/index.md) with the full code: [a third-person character](how-to/third-person-character.md), [an enemy that chases](how-to/patrolling-enemy.md), [health and damage](how-to/health-and-damage.md), [items and a HUD](how-to/pick-up-items.md), [menus](how-to/menus.md), [saving](how-to/save-and-load.md), [an animated model](how-to/animated-model.md), [a small forest](how-to/small-forest.md), [day and night](how-to/day-and-night.md), [a slow scene](how-to/slow-scene.md), [a second player](how-to/second-player.md) and [publishing](how-to/publish-a-build.md).

## Core concepts

| Guide | What you'll learn |
|---|---|
| [ECS basics](ecs-basics.md) | Entities, components, systems, queries, phases, the fixed timestep, resources and plugins |
| [Scripts and data assets](scripts-and-data-assets.md) | Per-entity C# scripts and typed data files, and when to use them |
| [Scenes and prefabs](scenes-and-prefabs.md) | Scene files, linked prefabs, values per instance, safe renames |
| [The editor](editor.md) | The window, shortcuts, Play and Stop, reloading code, the profiler, your own panels |
| [Painting tools](painting-tools.md) | The tile map, terrain and scatter brushes side by side |

## Features

| Guide | What you'll learn |
|---|---|
| [Ready-made behaviours](gameplay.md) | Players, cameras, health, attacks, pickups, doors, spawners and enemies set up in the inspector, and how to change them in code |
| [Rendering and shadows](rendering-and-shadows.md) | Lights, materials, light from the sky, reflection probes, shadows, instancing, render targets |
| [Post-processing](post-processing.md) | Anti-aliasing, upscaling, reflections, exposure, tone mapping, bloom, depth of field, screen shaders |
| [Particles and trails](particles-and-trails.md) | Lit, fogged and mesh particles, sword and projectile trails |
| [Foliage and wind](foliage-and-wind.md) | Leaves the sun shines through, smooth cut-out edges, wind |
| [GPU particles and foliage](gpu-effects.md) | Rain, embers and meadows on the GPU, and the table of what runs on which backend |
| [Large scenes](large-scenes.md) | Level of detail, impostors, cut-out materials, scatter sets and their brush |
| [Terrain](terrain.md) | Heightfields: sculpting, painting, queries, collision |
| [Sky and atmosphere](sky-and-atmosphere.md) | Skies, time of day, volumetric fog, ambient occlusion, decals |
| [Ray tracing](ray-tracing.md) | Ray-traced shadows, occlusion, reflections and global light on native Vulkan |
| [World streaming and scale](world-streaming.md) | Loading a big world around the player, draw distances, float precision |
| [Tile maps](tile-maps.md) | Tilesets, layers, collision, Tiled import, painting from code |
| [Animation](animation.md) | Clips, graphs, events, IK, root motion, ragdolls, sprite animation |
| [Cameras](cameras.md) | Rigs that follow, collision, objects that fade, shake |
| [Audio](audio.md) | Sounds, music and buses, ambience zones, reverb, surface materials |
| [Physics](physics.md) | Bodies, colliders, raycasts, triggers, joints, character controllers |
| [Combat and interaction](combat-and-interaction.md) | Hitboxes, attack windows, hit-stop, using doors and chests |
| [Navigation](navigation.md) | Navmeshes, the 2D grid, agents |
| [AI](ai.md) | Behaviour trees, utility brains, sight and hearing |
| [Game UI](ui.md) | Layout and widgets, nameplates, damage numbers, rich text, inventories |
| [Localization](localization.md) | String tables, plurals, fonts |
| [Settings and rebinding](settings-and-rebinding.md) | Graphics, audio and key bindings the player can change, quality tiers |
| [Dialogue](dialogue.md) | Branching conversations as data, their editor, the dialogue box |

## Going further

| Guide | What you'll learn |
|---|---|
| [Multiplayer](multiplayer.md) | Servers and clients, replication, prediction, hosting, connect tokens |
| [Testing your game](testing.md) | Gameplay tests without a window |
| [Measuring rendering cost](rendering-performance.md) | GPU times per feature, the A/B probe, variable-rate shading |
| [Custom shaders](custom-shaders.md) | Surface shaders, the engine's includes, texture units |
| [Migrating your shaders](shader-migration.md) | From GLSL 330 to shader interface v2 |
| [Extending Yeti](extending-yeti.md) | Replacing plugins, asset loaders, your own rendering |
| [Choosing a backend](backends.md) | Native Vulkan, SDL3 or raylib: requirements, fallback, differences |
| [Textures and import](textures-and-import.md) | Compression, streaming, filtering |
| [FBX](fbx.md) | Converting FBX models |
| [Crash reports](crash-reports.md) | What a crash leaves behind, and how to collect it |
| [Steam](steam.md) | Achievements, stats, cloud saves |
| [Publishing](../PUBLISHING.md) | Every option of a release build |

## Reference

- [API reference](../api/index.md): every public type in the engine packages.
- [Design](../DESIGN.md): how the engine is built, package by package.
- [Release notes](../RELEASE-NOTES.md): what changed.

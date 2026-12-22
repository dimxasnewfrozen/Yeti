# Guides

These guides walk you through making games with Yeti. Start at the top if you're new; the later ones go deeper.

## Start here

| Guide | What you'll learn |
|---|---|
| [Getting started](getting-started.md) | Install .NET, open YetiEditor, make a 2D project, tour the editor and run the game |
| [Your first 2D game](first-2d-game.md) | A tiny platformer end to end: tile map, player prefab, movement system, coin script, scene switch |
| [Your first 3D scene](first-3d-scene.md) | Camera, lights and shadows, meshes and animated models, instancing, materials and shaders, physics |
| [Coming from Unity, Godot or Unreal](coming-from-unity-godot-unreal.md) | How the concepts you know (character controllers, animator state machines, navmesh agents included) map to Yeti, and what Yeti doesn't have yet |

## Core concepts

| Guide | What you'll learn |
|---|---|
| [ECS basics](ecs-basics.md) | World, entities, components, systems, queries, phases, the fixed timestep, resources and plugins |
| [Scripts and data assets](scripts-and-data-assets.md) | Per-entity C# scripts and typed data files, and when to use them |
| [Scenes and prefabs](scenes-and-prefabs.md) | Scene files, authored vs runtime entities, linked scenes, Make Local, safe renames |
| [The editor](editor.md) | Shortcuts, Play/Stop, keeping play-mode changes, Ctrl+R reload (with undo and selection), close prompts, the profiler, extending the editor |
| [Painting tools](painting-tools.md) | The tile map, terrain and scatter brushes side by side: what each paints, how to open it, its keys, undo and saving |

## Features

| Guide | What you'll learn |
|---|---|
| [Rendering and shadows](rendering-and-shadows.md) | Lights, PBR materials (and the Classic model), image-based lighting, reflection probes, clustered lighting, the four kinds of shadow, cascades and their debug view, budgets and limits, texture units, instancing, custom surface shaders and the includes, render targets, the post stack (GTAO, auto-exposure, AgX, bloom, depth of field, TAA, SSR), the frame-time probe, lit particles, mesh particles, trails, the camera-occluder fade |
| [Tile maps](tile-maps.md) | `TileMap2D` and tilesets, the Tile Map panel (palette, paint, erase, rectangle, fill, pick), layers, per-tile solidity, class and animation, merged and chunked collision, Tiled import, the scene format, painting from code |
| [Large scenes](large-scenes.md) | Level of detail with crossfades, billboard impostors, alpha-cutout materials, scatter sets of thousands of instances, the scatter brush, streamed scatter colliders and navigation |
| [GPU particles and foliage](gpu-effects.md) | What runs on which backend (the M22 capability table), GPU-simulated particles with turbulence and depth collisions, procedural foliage layers placed and culled on the GPU, wind and interaction, the Wildwood sample |
| [Animation](animation.md) | Models and clips, crossfades, GPU and CPU skinning, bone attachments, animation events, animation graphs (state machines, blend trees, layers), parameters from shared code, IK and foot placement, sprite animation and frame events |
| [Cameras](cameras.md) | Camera rigs (third person and top-down presets, springs, look-ahead, dead zone), collision through a physics sphere cast, occluders that fade or get cut away, trauma camera shake |
| [Audio](audio.md) | Ambience zones with priorities, crossfades and seeded one-shot sprinkles, reverb areas, surface materials on colliders and terrain layers for footsteps |
| [Physics](physics.md) | Bodies and colliders, sleeping and parenting, convex-hull and mesh colliders, raycasts and triggers, joints and anchors in prefabs, character controllers (slopes, steps, platforms, jump assist, prediction) |
| [Navigation](navigation.md) | Navmeshes baked at runtime or saved as assets, path queries, area costs, off-mesh links, obstacles, the 2D grid, agents driven through character controllers, the physics bridge, servers |
| [AI](ai.md) | Behaviour trees and utility brains as hot-reloaded data assets, typed blackboards, perception (sight, hearing, memory), MoveTo through navigation, writing your own actions, the Behaviour Tree editor and live debugging |
| [Terrain](terrain.md) | Heightfield terrains: the data asset, height and raycast queries, splat layers, chunked LOD rendering with shadows, collision, navmesh bakes, brushes in code and the editor's sculpt and paint tools |
| [Sky and atmosphere](sky-and-atmosphere.md) | Procedural, panorama and cubemap skies, fog and hemispheric ambient from the sky, time of day driven by a data asset, volumetric fog and god rays, ambient occlusion (GTAO, SSAO), projected decals |
| [World streaming and scale](world-streaming.md) | Streaming grid cells of scenes around the player (budgets, events, servers), per-layer cull distances, float precision and why there's no origin shift |
| [Game UI](ui.md) | Canvases, layout and widgets; world-space nameplates and health bars, floating damage numbers, rich text with icons and links, inventory slot grids with mouse and gamepad drag and drop, tooltips |
| [Localization](localization.md) | String tables per locale, fallbacks, placeholders and plurals, hot reload, UI text that follows the locale, fonts with exactly the glyphs a language needs, what's out of scope (right-to-left) |
| [Dialogue](dialogue.md) | Branching conversations as data assets: lines, choices, branches and events; a safe expression language; variables saved with the game; the runner and its events; the dialogue box and speech bubbles; localized lines; the Dialogue panel with validation and preview; running dialogue on a server |

## Going further

| Guide | What you'll learn |
|---|---|
| [Multiplayer](multiplayer.md) | Server/client/shared projects, replication, prediction (predicted character controllers too), animation parameters, host mode, connect tokens and session salts, timeouts, Run Server + Clients |
| [Extending Yeti](extending-yeti.md) | Replacing built-in plugins, file providers, asset loaders and their containment, scene value converters, custom rendering, shader includes and texture units |
| [Testing your game](testing.md) | Headless gameplay tests with `Yeti.Testing`: stepping time, simulated input, in-memory scenes and saves, networked tests over a loopback network |
| [Choosing a backend](backends.md) | raylib (OpenGL 3.3), SDL3 (Vulkan, Metal) or native Vulkan (opt-in): switching, requirements and fallback, shaders on SDL3 and native, the shader cache, packaging, macOS, which advanced visuals need SDL3, debug switches and validation |
| [Migrating your shaders](shader-migration.md) | GLSL 330 custom shaders are deprecated (M23b, removed no earlier than M24): shader interface v2 (`#version 460`, `YETI_UNIFORM`, `YETI_TEXTURE`, `yetiClip`), before and after examples for surface, vertex and screen shaders, what each backend does with them |

## Reference

- [API reference](../api/index.md): every public type in the engine packages.
- [Design](../DESIGN.md): how the engine is built, package by package.
- [Decisions](../DECISIONS.md): the settled choices and why they were made.
- [Roadmap](../ROADMAP.md): what's done and what's next.
- [Publishing](../PUBLISHING.md): building a game for release.

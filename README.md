# Yeti

Yeti is a 2D and 3D game engine for C# and .NET 10, built on an entity component system (ECS). It's an **SDK**: games use only `Yeti.*` APIs, while proven open-source libraries do the work underneath:
- [Friflo.Engine.ECS](https://github.com/friflo/Friflo.Engine.ECS) for the ECS
- [raylib](https://www.raylib.com/) for the window, input, audio and the OpenGL context, behind Yeti's own backend layer (Yeti's renderers draw through a GPU device abstraction, D-073); or, opt in, [SDL3](https://libsdl.org/) with its GPU API on Vulkan (D-074), or the native Vulkan backend on [Vortice.Vulkan](https://github.com/amerkoleci/Vortice.Vulkan) with a render graph, bindless resources and GPU timestamps (D-077; see [Choosing a backend](docs/guides/backends.md))
- [Box2D.NET](https://github.com/ikpil/Box2D.NET) and [BepuPhysics v2](https://github.com/bepu/bepuphysics2) for physics
- [DotTiled](https://github.com/dcronqvist/DotTiled) for Tiled maps
- [LiteNetLib](https://github.com/RevenantX/LiteNetLib) for networking

The same game code runs in a window or as a **headless dedicated server** on Windows and Linux.

**Documentation: https://dimxasnewfrozen.github.io/Yeti/** (the guides and the full API reference).

- **Guides:** [docs/guides](docs/guides/index.md). Start with [Getting started](docs/guides/getting-started.md), then [Your first 2D game](docs/guides/first-2d-game.md). Coming from another engine? See [Coming from Unity, Godot or Unreal](docs/guides/coming-from-unity-godot-unreal.md).
- Testing your game: [docs/guides/testing.md](docs/guides/testing.md). Publishing it: [docs/PUBLISHING.md](docs/PUBLISHING.md).
- Architecture: [docs/DESIGN.md](docs/DESIGN.md)
- Roadmap: [docs/ROADMAP.md](docs/ROADMAP.md)
- Decisions: [docs/DECISIONS.md](docs/DECISIONS.md)
- Contributor and agent rules: [AGENTS.md](AGENTS.md)

## Packages

| Package | What | Servers? |
|---|---|---|
| `Yeti.Core` | ECS (`World`, `Entity`, queries, systems), app loop and phases, fixed timestep, transforms and hierarchy, input actions, asset server (async, refcounted, hot reload, disk or zip file providers), scenes and prefabs (JSON), scene manager with transitions, timers/tweens/coroutines, save games and settings (pluggable storage); every built-in plugin can be left out or replaced | ✅ |
| `Yeti.Physics2D` | 2D rigid bodies, colliders, triggers, contacts, raycasts, joints, **kinematic character controller** (slopes, steps, moving platforms, coyote time and jump buffering) (pixels, y-down) | ✅ |
| `Yeti.Physics3D` | 3D rigid bodies, colliders (primitives, plus convex-hull and triangle-mesh colliders from model files), triggers, contacts, raycasts, joints, **kinematic character controller** (capsule or box: slopes, steps, ground snapping, moving and turning platforms, pushing, prediction-safe moves) (meters, y-up) | ✅ |
| `Yeti.Navigation` | **navigation** (on DotRecast): 3D navmeshes baked at runtime in the background or saved as `.navmesh` assets, path and raycast queries, area costs, off-mesh links, carving obstacles; 2D grid A* (from tile maps or your own costs); steering agents with local avoidance | ✅ |
| `Yeti.Navigation.Physics3D` | optional bridge: bakes navmeshes from `Yeti.Physics3D` colliders | ✅ |
| `Yeti.Tiled` | Tiled (.tmx/.tmj) maps: data, spawning, collision rects | ✅ |
| `Yeti.Net` | authoritative server and client: messages, input commands, delta snapshot replication with optional quantization, interpolation, opt-in **client-side prediction**, **host mode** (listen server), per-client relevance, pluggable transports (UDP default, in-process loopback for tests); optional **secure connections** (connect tokens, encrypted sessions with a per-connection server salt) | ✅ |
| `Yeti.Client` | window and display settings; 2D and 3D cameras; shapes, sprites, sprite animation with frame events, text, tilemaps; meshes, models, lighting (directional, point, spot) with **shadows for every light type** (cascaded directional, spot, point); **PBR materials** (metallic-roughness, normal, occlusion and emission maps) with **image-based lighting** from the sky and **reflection probes**; automatic and explicit **instancing**; custom surface shaders (engine includes, shadow variants) and render passes; render targets (also as assets) and post-processing (GTAO, auto-exposure, AgX and ACES tone mapping, energy-conserving bloom with lens dirt, depth of field, color grading, saved shader effects); lit and fogged particles; on the SDL3 backend (M22): **clustered lighting** for about a thousand lights, **TAA**, **screen-space reflections**, **volumetric fog** with god rays, **GPU particles** and **GPU foliage** with Hi-Z culling ([what runs where](docs/guides/gpu-effects.md#what-runs-where)); an A/B frame-time probe; skeletal animation (glTF) with **GPU skinning**, crossfades, bone attachment and **animation events**; **animation graphs** (state machines, 1D/2D blend trees, masked and additive layers, driven by headless `AnimationParameters`) and **IK** (two-bone with foot placement, look-at); debug `Draw`; **game UI** (layout, widgets, gamepad navigation, on-screen keyboard); **audio** (sounds, music, buses, spatial sources); keyboard, mouse, gamepad and text input | ❌ |
| `Yeti.Backend` | the client backend contracts (GPU device, platform, asset importers; internal) and the opaque `ClientBackend` that `WindowConfig.Backend` takes; a recording backend for render tests | ❌ |
| `Yeti.Backend.Raylib` | the raylib backend (frozen, on request): raylib window, input and audio, the OpenGL 3.3 device, raylib's image, font, model and animation importers; `RaylibBackend.Create()`. Comes with `Yeti.Client` (its audio and decoders serve every backend) | ❌ |
| `Yeti.Backend.Sdl3` | the opt-in SDL3 backend (M20): SDL3 window and input, SDL's GPU API on Vulkan (Windows, Linux; Metal on macOS, experimental), GLSL compiled to SPIR-V at run time with a cache, compute shaders and indirect draws for the M22 advanced visuals, glTF and OBJ in C#; audio and decoding stay on raylib. The default on macOS, and native Vulkan's fallback below its baseline; comes with `Yeti.Client`. `WindowConfig.Backend = Sdl3Backend.Create()` (a direct reference) picks it everywhere; the samples take `--backend sdl3` ([Choosing a backend](docs/guides/backends.md)) | ❌ |
| `Yeti.Backend.Vulkan` | the native Vulkan backend (M23), **the default on Windows and Linux** since M23b (`WindowConfig.Backend` left null; comes with `Yeti.Client`): SDL3's window and input with Yeti's own Vulkan 1.3 device, a render graph that derives barriers, a bindless heap, GPU timestamps per pass, and mesh-shader meshlets (opt-in). Needs Vulkan 1.3 with descriptor indexing, buffer device addresses and `drawIndirectCount`, and falls back to SDL3 below that; Windows and Linux. `WindowConfig.Backend = VulkanBackend.Create()`; the samples and `YetiEditor` take `--backend vulkan` ([Choosing a backend](docs/guides/backends.md#the-native-vulkan-backend)) | ❌ |
| `Yeti.Editor` | editor panels used by `YetiEditor` and the in-game editor (Debug builds, **F2**): tile map painting, scripts, data assets, linked prefabs, add-component menu, asset previews, hierarchy, inspector, gizmos, grid snapping, prefab placement, multi-select, copy/paste, align, UI layout editing, scene settings, lighting panel, joint debug view, undo/redo, play/stop, scene open/save, asset browser; extension API for game panels, inspectors, menus and gizmos | ❌ |
| `Yeti.Testing` | headless test helpers for games and the engine: `TestApp` with deterministic time, simulated input, in-memory assets and saves, scene helpers and assertions; works with any test framework | tests |
| `Yeti.Build` | build time only: the one-command `YetiPublish` target (self-contained clients per OS, headless servers with a Dockerfile, optional asset packs and zips); ships nothing in the game | build |

## Hello Yeti

```csharp
using Yeti;
using Yeti.Client;
using Yeti.Graphics;
using Yeti.Transforms;

var app = new App(new AppConfig { Name = "My Game" })
    .AddPlugin(new ClientPlugin(new WindowConfig { Width = 1280, Height = 720 }))
    .AddPlugin<MyGamePlugin>();
app.Run();

class MyGamePlugin : IPlugin
{
    public void Build(App app)
    {
        app.AddSystem(Phase.FixedUpdate, new SpinSystem());
        app.OnStartup(a => a.World.CreateEntity(
            new Transform2D(new(640, 360)),
            new RectShape(new(80, 80), Color.SkyBlue)));
    }
}

class SpinSystem : QuerySystem<Transform2D>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            foreach (ref var t in chunk.Span1) t.Rotation += 2f * Delta;
    }
}
```

To run the same gameplay as a dedicated server, leave out `ClientPlugin` (and any rendering components). The app then runs headless.

## Samples

| Sample | Shows |
|---|---|
| `samples/Bounce.*` | ECS basics, hierarchy (orbiting moons), input actions, pause, time scale and step; **networked mode**: a dedicated server plus clients that each steer a predicted player ball (`--connect host`, `--latency ms`), or host and play in one app (`--host`) |
| `samples/Platformer.*` | **a small complete game**: main menu, two levels with fade transitions, music and sound effects, pause and settings menus, save/continue, **editor-authored levels** (tile maps, linked prefabs, scripts), 2D physics, sprites, particles, tweens and coroutines |
| `samples/LoginService` | sample login service that issues connect tokens for secured servers (`Bounce.Server --key`, `Bounce.Client --login`) |
| `samples/Sandbox3D.*` | 3D rendering, lighting with cascaded, spot and point shadows (F7, F10 tints the cascades), bloom and tone mapping (F6), a render-target-asset minimap, lit particles, an animated glTF robot with footstep events (F8), a field of 5,000 instanced blocks (F3/F4), a GPU-skinned robot crowd (G, K switches CPU/GPU), BepuPhysics, orbit camera, shooting, scene save (F5) / load (F9); **a controllable hero** on a character controller (ramp, steps, a moving platform) with an animation graph, an upper-body wave layer, look-at and foot IK and a follow camera (V); **click-to-walk robots** (Ctrl+click) on a navmesh baked at startup |
| `samples/Forest/` | **the M18 vertical slice**: a third-person/top-down action RPG in a 512 m forest. A sculpted, painted terrain with surface materials; a scattered fir forest with LOD, impostors and cutout leaves; a procedural sky with a day cycle, fog and SSAO; a hut whose roof cuts away and a campfire that lights the night; ambience zones, reverb and footsteps by surface; the robot player with an animation graph, foot IK, look-at, a camera rig, punches with hitboxes, trails, hit-stop and damage numbers; a quest-giving NPC (`Yeti.Dialogue`, English and German); enemies with behaviour trees, perception and ragdolls (`Yeti.AI`); HUD, inventory, pause menu and save/continue. `--smoke-flow` plays it end to end. See [its README](samples/Forest/README.md) |
| `samples/Showcase` | **the M22 advanced visuals** ("Valley"), on SDL3 by default: a procedural valley from night to dawn with lantern-lit huts, a campfire of GPU particles, dense GPU grass and trees that bend as you walk, about 700 clustered point lights, rain, volumetric mist and god rays, TAA, screen-space reflections on the stream, PBR spheres under a reflection probe; a panel with a toggle and an A/B "frame time delta" for every feature. `--tour` flies the demo path, `--golden night\|dawn\|rain` saves a golden shot, `--measure <feature>` logs one feature's cost. CC0 assets. See [its README](samples/Showcase/README.md) |

Each sample has a `.Shared` gameplay project, a `.Client` and a headless `.Server` (Forest keeps them, with its `assets/`, in a folder of its own, like a game made from a template; Showcase is a client-only single project).

## Make a game

```sh
dotnet run --project src/Yeti.EditorApp     # YetiEditor: New Project -> 2D, 3D or networked template
# or, from the command line:
dotnet new install templates/               # once
dotnet new yeti-2d -n MyGame                # also yeti-3d, yeti-net
```

See [templates/README.md](templates/README.md) and [src/Yeti.EditorApp/README.md](src/Yeti.EditorApp/README.md).

## Build and run

```sh
dotnet build
dotnet test
dotnet run --project samples/Platformer.Client           # windowed; F1 stats overlay, F2 editor (or --editor)
dotnet run --project samples/Platformer.Server           # same game, headless; Ctrl+C to stop
dotnet run --project samples/Sandbox3D.Client
dotnet run --project samples/Forest/Forest.Client           # the vertical slice; --smoke-flow plays it through
dotnet run --project samples/Showcase                    # the M22 advanced visuals (SDL3); --tour, --golden dawn, --measure taa
dotnet run --project samples/Showcase -- --backend vulkan # the same on the native Vulkan backend (opt-in)
dotnet run --project samples/Bounce.Server               # then, in two terminals:
dotnet run --project samples/Bounce.Client -- --connect localhost
dotnet pack -c Release                                   # -> artifacts/packages/*.nupkg
```

This needs the .NET 10 SDK or newer.

## Continuous integration

`.github/workflows/ci.yml` runs on pushes to `main` and on pull requests; a newer push to the same branch cancels the
older run. Every job has a timeout, NuGet packages are cached per job, and test results (`.trx`) are uploaded when a test
fails. On `main` the test suites run twice, to catch flaky tests.

| Job | What |
|---|---|
| `build` (Windows, Ubuntu) | Release build, headless and SDK-boundary checks, all tests, server smokes, packages (Ubuntu), sample publishes |
| `editor` (Ubuntu) | `tests/Yeti.Editor.Tests` with `YETI_GUI_TESTS=1` under `xvfb-run` and Mesa llvmpipe: the editor self-checks in both samples and the YetiEditor smokes |
| `package-e2e` (Ubuntu) | `.github/scripts/package-e2e.sh`: a game generated from the packed templates and engine, published, its server and client run |
| `publish-windows` | `.github/scripts/publish-windows.ps1`: a generated game's `publish.cmd` under Windows PowerShell 5.1 |
| `docker` (Ubuntu) | `.github/scripts/docker-e2e.sh`: the published and the from-source server images run as non-root and stop cleanly |
| `docs` | builds the documentation site |

The GUI tests run locally too (they open windows): `YETI_GUI_TESTS=1 dotnet test --project tests/Yeti.Editor.Tests`.
Without that variable they are skipped.

## Documentation site

The guides and the API reference (generated from the XML doc comments) build into a static site with [DocFX](https://dotnet.github.io/docfx/), pinned as a local tool in `.config/dotnet-tools.json`. Build it with the script, which restores the tool and runs its net10.0 build (a plain `dotnet docfx` picks the tool's net11.0 build, which fails on a machine whose newest .NET is a preview):

```sh
bash docs/build-docs.sh                 # -> artifacts/docs/index.html (Windows: powershell -ExecutionPolicy Bypass -File docs/build-docs.ps1)
bash docs/build-docs.sh --serve         # the same, then serves it at http://localhost:8080
```

The DocFX project is `docs/docfx.json`: the guides in `docs/guides/`, DESIGN, DECISIONS and ROADMAP as pages, and the API of every engine package. CI builds the site in its `docs` job and uploads it as the `docs` artifact.

The site is published at **https://dimxasnewfrozen.github.io/Yeti/** by `.github/workflows/docs-pages.yml` on every push to `main` (or by hand: Actions > docs-pages > Run workflow). One-time setup, by a repository admin: **Settings > Pages > Build and deployment > Source: GitHub Actions**. Until then the workflow's deploy step fails. To run servers in Docker or on Linux, see [deploy/README.md](deploy/README.md).

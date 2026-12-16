# Yeti engine design

Yeti is a 2D and 3D game engine for C# that uses an entity component system (ECS). Games consume it as a library of NuGet packages. Two goals shape the design:

1. **The engine is a library, not a framework.** The game owns `Main`. Engine modules and games use the same `IPlugin` API, so the engine can't take shortcuts that games can't take.
2. **Dedicated servers are first-class.** Simulation code never depends on graphics. A server is the same app with the same gameplay plugins, running headless on Windows or Linux.

We build on standard open-source libraries wherever one fits, and only write engine code where nothing does.

## Packages

```
Yeti.Core        ECS world, App, phases, fixed timestep, plugins, resources, logging   (no graphics)
  ├── Yeti.Client      raylib window, rendering, input, audio                       (client only)
  │     └── Yeti.Editor   Dear ImGui tooling and debug overlay                      (Debug builds only)
  ├── Yeti.Net         LiteNetLib transport, replication              (planned; client + server)
  ├── Yeti.Physics2D   Box2D.NET bridge                               (planned; client + server)
  └── Yeti.Physics3D   BepuPhysics v2 bridge                          (planned; client + server)
```

**Rule:** only `Yeti.Client` and `Yeti.Editor` may reference raylib. Anything a server needs, including physics, networking and scenes, depends only on `Yeti.Core`.

A game is usually split into three projects, as in the `samples/Bounce.*` sample:

| Project | References | Contains |
|---|---|---|
| `Game.Shared` | Yeti.Core (+ physics, net) | Components, simulation systems, gameplay plugins |
| `Game.Client` | Shared + Yeti.Client (+ Yeti.Editor in Debug) | Rendering, input, UI, audio |
| `Game.Server` | Shared only | Headless entry point and server-only logic |

## Open-source stack

| Concern | Library | License | Used by |
|---|---|---|---|
| ECS | [Friflo.Engine.ECS](https://github.com/friflo/Friflo.Engine.ECS) | MIT | Core |
| Math | System.Numerics | MIT | Core |
| Logging | Microsoft.Extensions.Logging | MIT | Core |
| Serialization | System.Text.Json (source-generated) | MIT | Core *(M4)* |
| Window, rendering, input, audio | [Raylib-cs](https://github.com/ChrisDill/Raylib-cs) | zlib | Client |
| Editor UI | ImGui.NET + [rlImGui-cs](https://github.com/raylib-extras/rlImGui-cs) | MIT / zlib | Editor |
| Networking | [LiteNetLib](https://github.com/RevenantX/LiteNetLib) | MIT | Net *(planned)* |
| 2D physics | [Box2D.NET](https://github.com/ikpil/Box2D.NET) | MIT | Physics2D *(planned)* |
| 3D physics | [BepuPhysics v2](https://github.com/bepu/bepuphysics2) | Apache-2.0 | Physics3D *(planned)* |
| Tilemaps | [DotTiled](https://github.com/dcronqvist/DotTiled) | MIT | *(planned)* |
| Navigation | [DotRecast](https://github.com/ikpil/DotRecast) | zlib | *(planned)* |
| Tests | xUnit v3 on Microsoft.Testing.Platform | Apache-2.0 | tests |

Versions are pinned centrally in `Directory.Packages.props`. The target is .NET 10 (LTS).

## App and frame loop

`App` holds one Friflo `EntityStore` (the world), a `SystemRoot` for each phase, a typed `Resources` container and an `IAppRunner`.

```
Run() → runner: Startup() → loop { Update(dt); [Render()] } → Shutdown()

Update(dt):  First → PreUpdate → FixedUpdate ×N → Update → PostUpdate
Render():    Render → RenderUI                       (only rendering runners call this)
```

- **The fixed timestep** is `AppConfig.FixedHz` (60 by default). Frame time builds up in an accumulator, and `FixedUpdate` runs once for each whole step, at most `MaxFixedStepsPerFrame` times per frame. Leftover time is dropped with a warning so a slow frame can't snowball. `Time.FixedTick` counts the steps and is also the network tick.
- **Interpolation:** `Time.FixedAlpha` (0..1) says how far the frame is between two fixed steps. Renderers blend the previous and current simulation state with it, so motion stays smooth at any frame rate.
- **Runners:**
  - `HeadlessRunner` is the default. It ticks at `HeadlessTickHz`, paced by deadlines because Windows sleeps in about 15 ms steps, and Ctrl+C exits cleanly.
  - `RaylibRunner` replaces it when `ClientPlugin` is added. It creates the window before `Startup()`, so startup callbacks can already load GPU resources.
- **Systems** are Friflo systems (`QuerySystem<...>` or `BaseSystem`). Systems in a phase run in the order they were added. Fixed systems get `FixedDelta` as `Tick.deltaTime`, and the other phases get the frame delta.

## ECS conventions

- Components are `struct`s implementing `IComponent`. They hold plain data, with no references to engine services and no graphics types in shared code. For example, a color is a packed `uint`, not `Raylib_cs.Color`.
- Systems hold the logic. They get the resources they need through their constructor.
- Resources are app-wide singletons (`Time`, `EntityStore`, config objects, asset caches), keyed by type.
- **Naming:** Friflo includes its own `Position`, `Rotation`, `Scale3` and `Transform` (3D) components. Yeti's own types are named so they can't clash, e.g. `Transform2D` and `Transform3D`.

## Planned designs

### Transforms and hierarchy (M1)
- **2D:** `Transform2D` holds a position (`Vector2`), a rotation in radians, a scale (`Vector2`) and a z-order.
- **3D:** `Transform3D` holds a position (`Vector3`), a rotation (`Quaternion`) and a scale (`Vector3`).
- **World matrix:** a `PostUpdate` system computes `WorldMatrix` (`Matrix4x4`) from either transform. It follows Friflo's built-in parent/child tree.
- **Rendering** only reads `WorldMatrix`, so 2D and 3D content can share a scene.
- **Open question:** whether `Transform3D` should reuse Friflo's built-in `Position`/`Rotation`/`Scale3`. Decided in M1.

### Rendering (client)
- **Cameras** are entities with a `Camera` component: 2D or 3D, a viewport, a layer mask and an optional render target.
- **Per camera**, the renderer:
  1. calls `BeginMode2D` or `BeginMode3D`, plus `BeginTextureMode` when the camera has a render target;
  2. queries the visible renderables, sorted by layer and then by texture or material;
  3. issues raylib draw calls.
- **Extra 3D features** like shadows, PBR and post-processing come later, as our own shaders on top of `rlgl`.

### Networking (`Yeti.Net`)
- **Model:** authoritative server, over LiteNetLib UDP.
- **Ticks:** the server and clients share `FixedHz`. Messages are stamped with `Time.FixedTick`.
- **Replication:** a `Replicated` component marks an entity for sync. The server sends snapshots of selected components, either in full or as deltas. Clients interpolate other players' entities. Prediction and reconciliation for the local player come later.
- **Phases:**
  - receive in `First`
  - apply in `PreUpdate`
  - simulate in `FixedUpdate`
  - send in `PostUpdate`

### Physics
- **Structure:** physics components hold plain data (`RigidBody2D`, `Collider2D`, `RigidBody3D`, `Collider3D`). Bridge systems keep the Box2D or Bepu bodies in sync with them, and step the physics world in `FixedUpdate`.
- **Events:** collisions come back into the ECS as events.
- **Servers:** both libraries are pure C#, so they work there too.

### Assets
- Assets are typed handles (`Handle<Texture>`, `Handle<Model>`) into reference-counted caches.
- Debug builds hot-reload assets when files change.
- The engine's own assets (default font, missing-texture image) are embedded resources inside the packages.
- Servers only load data assets (scenes, tilemaps, collision), never GPU assets.

### Scenes
- Scenes and prefabs are saved as JSON, using Friflo's serializer and System.Text.Json source generation.
- The editor's inspector is generated from the component types.

## Distribution

- **Repo:** private Git repo. `dotnet pack` writes packages to `artifacts/packages`.
- **Sharing packages:** to start, a local folder feed or GitHub Packages (private).
- **Versioning:** SemVer. Once the API settles, the public surface is tracked with `Microsoft.CodeAnalysis.PublicApiAnalyzers`.
- **While the engine is under active development**, games can use a `ProjectReference` to the engine source instead of the package.

## Roadmap

| Milestone | Scope | Status |
|---|---|---|
| **M0** | Solution, Core/Client/Editor packages, phases, fixed timestep, headless + raylib runners, ImGui overlay, client/server sample, tests, CI | ✅ |
| **M1** | Transform2D/3D, hierarchy, WorldMatrix propagation, input actions, time scale and pause | |
| **M2** | 2D: cameras, sprites, atlases, text, Tiled maps, Yeti.Physics2D | |
| **M3** | 3D: models, materials, lighting, Yeti.Physics3D | |
| **M4** | Assets (handles, async loading, hot reload), scene and prefab serialization | |
| **M5** | Yeti.Net: transport, replication, interpolation; Linux server container | |
| **M6** | Editor: hierarchy, inspector, gizmos, play/stop | |
| **M7+** | Shadows and post-processing, animation, audio mixing, navigation, `dotnet new` template | |

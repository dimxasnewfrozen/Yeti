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
| Benchmarks | [BenchmarkDotNet](https://github.com/dotnet/BenchmarkDotNet) | MIT | benchmarks (dev only) |

Versions are pinned centrally in `Directory.Packages.props`. The target is .NET 10 (LTS).

## App and frame loop

`App` holds one `World` (Yeti's ECS facade over a Friflo `EntityStore`), an ordered list of `GameSystem`s for each phase, a typed `Resources` container and an `IAppRunner`.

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
- **Systems** derive from Yeti's `GameSystem` or `QuerySystem<...>` (D-013). Fixed systems get `FixedDelta` as `Delta`, and the other phases get the frame delta.
- **System order (D-017):** `AddSystem(phase, system, order = SystemOrder.Default)`. Within a phase, systems are sorted stably by order, then by the order they were added. The anchors are 1000 apart so games can slot between them (e.g. `SystemOrder.Physics + 10`):
  - `Engine` (−3000): built-ins such as the transform snapshot and propagation, and input
  - `BeforePhysics` (−2000): forces and velocities that feed the step
  - `Physics` (−1000): the physics step
  - `Default` (0): games; this runs after physics, so collision events are visible
  - `Late` (1000): e.g. cameras following what gameplay moved
  - `Final` (2000): the engine's output passes. `ClientPlugin` adds sprite animation, the render pass and the screen-draw replay at `Final` during startup, so they run after everything added while building (D-014); editor overlays follow.

  Plugins insert their resources in `Build`, so systems take them through their constructors whatever order the plugins were added in.

## ECS conventions

- Components are `struct`s implementing `IComponent`. They hold plain data, with no references to engine services and no graphics types in shared code. For example, a color is a packed `uint`, not `Raylib_cs.Color`.
- Systems hold the logic. They get the resources they need through their constructor.
- Resources are app-wide singletons (`Time`, `World`, config objects, asset caches), keyed by type.
- **Naming:** Friflo includes its own `Position`, `Rotation`, `Scale3` and `Transform` (3D) components. Yeti's own types are named so they can't clash, e.g. `Transform2D` and `Transform3D`.

## Planned designs

### Transforms and hierarchy (built in M1, `Yeti.Transforms`)
- **Components:**
  - `Transform2D`: position, rotation (radians, about +Z), scale. **y-down**, matching raylib's Camera2D.
  - `Transform3D`: position, quaternion rotation, scale.
  - These are Yeti's own types and don't reuse Friflo's `Position`/`Rotation`/`Scale3` (D-007). Draw order (z) will belong to render components in M2, not to the transform.
- **Matrices:** `TransformPlugin` (built in) adds `WorldMatrix` and `RenderMatrix` to every transformed entity automatically, and removes them when the transform goes away.
  - **Propagation** runs first in `PostUpdate` and follows Friflo's parent/child tree: `world = local × parentWorld`.
  - An entity without a transform passes its parent's matrices through.
  - Transform3D wins if an entity has both.
- **Interpolation** is opt-in: `entity.EnableInterpolation()` adds `PreviousTransform2D/3D`.
  - A snapshot system, first in `FixedUpdate`, copies current → previous before each step.
  - `RenderMatrix` blends previous and current local transforms with `Time.FixedAlpha` (lerp, shortest-angle lerp, slerp), multiplied by the parent's `RenderMatrix`.
  - `Teleport()` moves an entity without a smear. A reparented interpolated entity snaps automatically for one frame, using Friflo's `OnChildEntitiesChanged`.
- **Who reads which matrix:** `WorldMatrix` is the current simulation state, for gameplay, physics and servers. `RenderMatrix` is for drawing only.

### Time (built in M1)
- `Time.Scale` scales the frame delta and the fixed accumulator.
- `Time.Paused` stops fixed steps (it is also checked between steps) and sets `Delta` to 0, while the variable phases keep running for UI.
- `Time.StepOnce()` runs exactly one fixed step while paused.
- `RealDelta`/`RealElapsed` are unscaled.

### Input (built in M1, `Yeti.Input`)
- **Raw state:** `InputDevices` is a headless resource holding keyboard, mouse and 4-pad state, with previous-frame edges. Its enums have raylib-equal values.
  - Backends write it in `First`, after the built-in `BeginFrame`. `RaylibInputPlugin` is added automatically by `ClientPlugin`.
  - Triggers are 0..1 (0 at rest). Sticks and `Vector2` actions are y-down (up = -1).
- **Actions:** `InputActions` defines named Button/Axis/Vector2 actions with bindings to keys, mouse buttons, pad buttons, axes and sticks (any pad or a specific one), with deadzones. They are evaluated in `PreUpdate`.
- **Fixed-step edges:** `WasPressedFixed`/`WasReleasedFixed` hold an edge until the next fixed step consumes it, so a fixed system never misses a press or sees it twice. Edges that happen while paused are dropped, except on a `StepOnce` frame (D-010).
- **UI capture:** UI sets `InputDevices.MouseCapturedByUI`/`KeyboardCapturedByUI`, and actions then ignore that device. The ImGui overlay sets them from `WantCaptureMouse`/`WantCaptureKeyboard`.
- **Servers:** nothing writes the devices, so every action stays neutral. Networked input (commands per player and tick) comes with `Yeti.Net`.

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

See [ROADMAP.md](ROADMAP.md). Settled choices are recorded in [DECISIONS.md](DECISIONS.md).

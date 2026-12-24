# Yeti engine design

Yeti is a 2D and 3D game engine for C# that uses an entity component system (ECS). Games consume it as a library of NuGet packages. Two goals shape the design:

1. **The engine is a library, not a framework.** The game owns `Main`. Engine modules and games use the same `IPlugin` API, so the engine can't take shortcuts that games can't take.
2. **Dedicated servers are first-class.** Simulation code never depends on graphics. A server is the same app with the same gameplay plugins, running headless on Windows or Linux.

We build on standard open-source libraries wherever one fits, and only write engine code where nothing does.

## Principles (D-043)
Yeti is not a Unity clone. It takes what Unity, Unreal, Godot and Stride do well, fixes their best-known pain points, and stays a small C# SDK.
- **Borrowed:**
  - **Godot:** scenes as nested building blocks, a light editor, readable text scenes, a built-in tilemap editor.
  - **Unity:** an inspector-first workflow, script fields that show in the inspector, Play mode.
  - **Unreal:** typed data assets, play-in-editor with a server and several clients, a real build pipeline.
  - **Stride:** C# scripts on top of the ECS.
- **Pain points we fix:**
  - **Slow iteration:** the editor reloads only the game DLL, and world state survives the reload.
  - **Play-mode edits lost on Stop:** a "keep changes" action.
  - **Scene files that merge badly:** diff-friendly JSON with stable ids and no meta files.
  - **Renames that break references:** renaming updates every reference.
  - **Second-class C#:** C# is the only language.
  - **Painful multiplayer testing and dedicated servers:** one-click server plus clients, and servers are an ordinary build target.
  - **Editor-only behaviour:** the editor and the game run the same runtime code.
  - **Heavy engine:** small, opt-in packages.
  - **Complex packaging:** one-command publish.
  - **Gameplay tests that need the editor:** headless test helpers.
- **Out of scope:** node-based visual scripting.
- **Always:** mechanism, not policy (AGENTS.md rule 10). The SDK boundary holds (rule 2), and servers stay headless (rule 1).

## Packages

```
Yeti.Core        ECS facade (World, Entity, queries, systems), App, phases, SystemOrder,
                 transforms, time, input actions, AssetServer, scenes/prefabs,
                 Color/Rect, resources, logging                                       (no graphics)
  ├── Yeti.Tiled       Tiled maps: headless map data, spawning, collision rects  (client + server)
  ├── Yeti.Physics2D   2D rigid bodies, colliders, events, queries               (client + server)
  ├── Yeti.Backend     client backend contracts: GPU device, platform, CPU importers;
  │     │              the recording/null backends; the public opaque ClientBackend (D-073)
  │     ├── Yeti.Backend.Raylib   on request: raylib window/input/audio, the OpenGL 3.3 device,
  │     │                         raylib's importers (the only Raylib-cs user; frozen)
  │     ├── Yeti.Backend.Sdl3     SDL3 window/input, SDL_gpu device (Vulkan; Metal on macOS); the macOS default
  │     └── Yeti.Backend.Vulkan   the native Vulkan device on Sdl3's platform; the Windows/Linux default
  │                               (references Yeti.Backend.Sdl3; M23, D-077; default since M23b B0a)
  ├── Yeti.Client      window, 2D/3D cameras, shapes, sprites, animation, text, tile
  │     │              rendering, meshes/models/lighting, Draw API, GPU asset loaders,
  │     │              input  (client only; references Yeti.Tiled, Yeti.Backend and the three
  │     │              backends, compile-private: Vulkan/SDL3 as the defaults, raylib on request)
  │     └── Yeti.Editor   in-game editor: hierarchy, inspector, gizmos, undo,
  │                       play/stop, asset browser, stats overlay             (Debug builds only)
  ├── Yeti.Net         authoritative server/client, messages, input commands,
  │                    snapshot replication, interpolation (LiteNetLib)  (client + server)
  ├── Yeti.Physics3D   3D physics on BepuPhysics v2                    (client + server)
  ├── Yeti.Navigation  navmeshes, 2D grid A*, steering agents (DotRecast) (client + server)
  ├── Yeti.Navigation.Physics3D   bridge: bake navmeshes from Physics3D colliders
  │                               (references Navigation + Physics3D; client + server)
  ├── Yeti.AI          behaviour trees, utility brains, perception       (client + server)
  │     ├── Yeti.AI.Navigation    bridge: MoveTo drives NavAgents
  │     └── Yeti.AI.Editor        the Behaviour Tree panel               (Debug builds only)
  ├── Yeti.Dialogue    branching conversations as data assets            (client + server)
  │     ├── Yeti.Dialogue.Client  the dialogue box and speech bubbles
  │     └── Yeti.Dialogue.Editor  the Dialogue panel                     (Debug builds only)
  ├── Yeti.Steam       achievements, stats, cloud saves (Valve's library comes from the game developer)
  └── Yeti.Testing     TestApp: headless gameplay tests with simulated time and input

Build time only, never in a published game:
  Yeti.Build           the YetiPublish target, asset packs, server Dockerfiles
  Yeti.Import          textures to KTX2, meshlets; Yeti.Import.Fbx: FBX to GLB (a game may opt into it at
                       run time); Yeti.Import.Tool: the yeti-import program a publish runs

Apps, not packaged:
  Yeti.EditorApp       YetiEditor: the project hub and the standalone editor
```

**Rules:**
- Only `Yeti.Backend.Raylib` may reference raylib (D-073, since M19); `Yeti.Client` and `Yeti.Editor` reach it only through the backend contracts. Anything a server needs, including physics, maps, networking and scenes, depends only on `Yeti.Core`, and no server references a client backend (`tools/check-headless.ps1`).
- **Yeti is an SDK (D-012, D-013).** Every backend library (Friflo, raylib, ImGui, Box2D.NET, DotTiled, ...) is hidden behind Yeti types. Backends are referenced with `PrivateAssets="compile"`, and CI enforces the boundary: a reflection test over the public API, plus `tools/check-sdk-boundary.ps1` over the samples and over every project's Raylib-cs reference.

A game is usually split into three projects, as in the `samples/Bounce.*` sample:

| Project | References | Contains |
|---|---|---|
| `Game.Shared` | Yeti.Core (+ physics, navigation, net) | Components, simulation systems, gameplay plugins |
| `Game.Client` | Shared + Yeti.Client (+ Yeti.Editor in Debug) | Rendering, input, UI, audio |
| `Game.Server` | Shared only | Headless entry point and server-only logic |

## Open-source stack

| Concern | Library | License | Used by |
|---|---|---|---|
| ECS | [Friflo.Engine.ECS](https://github.com/friflo/Friflo.Engine.ECS) | MIT | Core |
| Math | System.Numerics | MIT | Core |
| Logging | Microsoft.Extensions.Logging | MIT | Core |
| Serialization | System.Text.Json | MIT | Core (scenes, D-022) |
| Window, GL context, input, audio, image/font/model decoding | [Raylib-cs](https://github.com/ChrisDill/Raylib-cs) | zlib | Backend.Raylib (the OpenGL client backend, D-073; on request since M23b, and its audio and decoders serve SDL3 and Vulkan) |
| JPEG decoding | [StbImageSharp](https://github.com/StbSharp/StbImageSharp)'s JPEG file, vendored in `src/Yeti.Backend/Import/StbImage` | Public domain or MIT | Backend (every backend's textures, and the importer; raylib's build has JPEG off) |
| Window, input, GPU (Vulkan, Metal) | [SDL3](https://github.com/libsdl-org/SDL) through SDL3-CS (approved 2026-12-19) | zlib / MIT | Backend.Sdl3 (M20, D-074); its window and input serve Backend.Vulkan too |
| GLSL to SPIR-V | [glslang](https://github.com/KhronosGroup/glslang) (approved 2026-12-19) | BSD-3 | Backend.Sdl3 build and runtime shader compile (M20) |
| SPIR-V reflection, and MSL for macOS | [SPIRV-Cross](https://github.com/KhronosGroup/SPIRV-Cross) (approved 2026-12-19) | Apache-2.0 | Backend.Sdl3 (M20) |
| glTF import | [SharpGLTF](https://github.com/vpenades/SharpGLTF) (approved 2026-12-19) | MIT | Backend.Sdl3 importers (M20) |
| Vulkan binding | [Vortice.Vulkan](https://github.com/amerkoleci/Vortice.Vulkan) 3.4.0 (approved 2026-12-20; managed only, the loader comes with the GPU driver) | MIT | Backend.Vulkan, the native Vulkan backend (M23, D-077) |
| Meshlet building (build time only) | [meshoptimizer](https://github.com/zeux/meshoptimizer) v1.3, vendored in `native/meshoptimizer` and built by Yeti's CI behind its own `yeti_meshopt` C wrapper (approved 2026-12-21) | MIT | Import (M23, D-077 A7); never in a published game |
| GPU memory allocation | [VulkanMemoryAllocator](https://github.com/GPUOpen-LibrariesAndSDKs/VulkanMemoryAllocator) 3.4.0 through Vortice.VulkanMemoryAllocator 1.9.0 (approved 2026-12-20; natives for win-x64 and linux-x64) | MIT | Backend.Vulkan (M23, D-077) |
| Editor UI | ImGui.NET, drawn by Yeti's own `ImGuiRenderer`/`ImGuiPlatform` on the GPU device (D-073); Inter text and Font Awesome icons (SIL OFL 1.1) | MIT / OFL | Editor |
| Networking | [LiteNetLib](https://github.com/RevenantX/LiteNetLib) | MIT | Net (D-023) |
| 2D physics | [Box2D.NET](https://github.com/ikpil/Box2D.NET) | MIT | Physics2D (D-015) |
| 3D physics | [BepuPhysics v2](https://github.com/bepu/bepuphysics2) | Apache-2.0 | Physics3D (D-020) |
| Tilemaps | [DotTiled](https://github.com/dcronqvist/DotTiled) | MIT | Tiled |
| Navigation | [DotRecast](https://github.com/ikpil/DotRecast) | zlib | Navigation (M17, D-057) |
| Texture encoding (BC1-BC7, build time only) | [BCnEncoder.Net](https://github.com/Nominom/BCnEncoder.NET) 2.3.0 + CommunityToolkit.HighPerformance 8.4.0 | MIT or Unlicense / MIT | Import (M21, D-075 A1); never in a published game |
| FBX import | [ufbx](https://github.com/ufbx/ufbx) v0.23.2, vendored in `native/ufbx` and built by Yeti's CI behind its own `yeti_fbx` C wrapper | MIT or Unlicense | Import.Fbx (M21, D-075 A3); ships only with games that opt into runtime FBX |
| Steamworks | Valve's `steam_api` redistributable, through Yeti's own P/Invoke (no third-party binding) | Proprietary: rule-8 exception, D-075 | Steam (M21). Supplied by the game developer from their own SDK; never in Yeti's repo, packages or CI artifacts |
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

- **The fixed timestep** is `AppConfig.FixedHz` (60 by default). Frame time builds up in an accumulator, and `FixedUpdate` runs once for each whole step, at most `MaxFixedStepsPerFrame` times per frame. Leftover time is dropped with a warning so a slow frame can't snowball. Startup isn't a hitch: frames up to the first one that runs fixed steps, plus `AppConfig.StartupGraceFrames` (default 1) after it, drop their backlog silently. `Time.FixedTick` counts the steps and is also the network tick.
- **Interpolation:** `Time.FixedAlpha` (0..1) says how far the frame is between two fixed steps. Renderers blend the previous and current simulation state with it, so motion stays smooth at any frame rate.
- **Runners:**
  - `HeadlessRunner` is the default. It ticks at `HeadlessTickHz`, paced by deadlines because Windows sleeps in about 15 ms steps, and Ctrl+C exits cleanly.
  - `ClientRunner` replaces it when `ClientPlugin` is added. It drives the backend's platform (window, input, audio) and GPU device, and creates the window before `Startup()`, so startup callbacks can already load GPU resources. Each frame: events, `Update`, the window's frame start, a clear as the device's first pass, `Render`, present.
- **Built-in plugins (M11, D-038):** Transform, Input, Assets, Scenes, Timing and Persistence are all on by default.
  - `AppConfig.DefaultPlugins` flags leave any of them out.
  - `AppConfig.EarlyPlugins` are added before the built-ins, so a game can put its own replacement in place. `AddPlugin` keeps the first instance of each plugin type.
  - On the client, `WindowConfig.Features` (Input, Audio, UI, Particles, Animation) does the same.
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

- Components are `struct`s implementing `IComponent`. They hold plain data, with no references to engine services and no graphics types in shared code. Use Yeti's own types (`Yeti.Color`, `Yeti.Rect`, asset handles), never a backend library's (D-012).
- Systems hold the logic. They get the resources they need through their constructor.
- Resources are app-wide singletons (`Time`, `World`, config objects, asset caches), keyed by type.
- **Naming:** Friflo includes its own `Position`, `Rotation`, `Scale3` and `Transform` (3D) components. Yeti's own types are named so they can't clash, e.g. `Transform2D` and `Transform3D`.

## Feature designs

Each section says which milestone built it. Plans are in [ROADMAP.md](ROADMAP.md).

### Transforms and hierarchy (built in M1, `Yeti.Transforms`)
- **Components:**
  - `Transform2D`: position, rotation (radians, about +Z), scale. **y-down**, matching raylib's Camera2D.
  - `Transform3D`: position, quaternion rotation, scale.
  - These are Yeti's own types and don't reuse Friflo's `Position`/`Rotation`/`Scale3` (D-007). Draw order belongs to render components (`DrawOrder`), not to the transform.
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
- **Raw state:** `InputDevices` is a headless resource holding keyboard, mouse, gamepad (`GamepadCount`, 4 by default, up to 16) and touch-point state, with previous-frame edges. Its enums have raylib-equal values. `InputAction.Bind(IInputSource)` or `Bind(Func<float>)` binds game-supplied sources such as virtual controls (M11).
  - Backends write it in `First`, after the built-in `BeginFrame`. `ClientPlugin` adds the input plugin automatically (`InputBackendPlugin`, on every backend).
  - Triggers are 0..1 (0 at rest). Sticks and `Vector2` actions are y-down (up = -1).
- **Actions:** `InputActions` defines named Button/Axis/Vector2 actions with bindings to keys, mouse buttons, pad buttons, axes and sticks (any pad or a specific one), with deadzones. They are evaluated in `PreUpdate`.
- **Fixed-step edges:** `WasPressedFixed`/`WasReleasedFixed` hold an edge until the next fixed step consumes it, so a fixed system never misses a press or sees it twice. Edges that happen while paused are dropped, except on a `StepOnce` frame (D-010).
- **UI capture:** UI sets `InputDevices.MouseCapturedByUI`/`KeyboardCapturedByUI`, and actions then ignore that device. The ImGui overlay sets them from `WantCaptureMouse`/`WantCaptureKeyboard`.
- **Servers:** nothing writes the devices, so every action stays neutral. Networked input (commands per player and tick) is `Yeti.Net`'s.

### Rendering (client)
(2D built in M2, `Yeti.Graphics`)
- **Resources:** `Window`, `Cameras` (screen/world conversion), `Textures` (`Load` and `Create` from pixels), `Fonts`, `SpriteAnimations`, and `Draw`/`Draw.Screen`. `Draw` is a buffered immediate API for debug drawing and the HUD, callable from any phase.
- **Cameras:**
  - **`Camera2D`** goes on an entity together with a `Transform2D`. It has a zoom, an offset, an order, a layer mask, a normalized viewport and an optional clear color.
  - If there is no camera entity, a default screen-space camera is used.
- **Renderables:** `CircleShape`, `RectShape`, `Sprite` (+ `SpriteAnimator` and `SpriteSheet`), `Text2D`, and Tiled layers (automatic). An optional `DrawOrder` sets the layer (0–31, which is also the camera mask bit) and the order.
- **The pipeline**, for each camera: gather through `RenderMatrix`, cull against the view bounds, sort by layer, then order, then kind and texture (a stable sort with no allocations), draw runs, then replay the world-space `Draw` commands. `Draw.Screen` runs in `RenderUI`, then the editor overlay, then any queued screenshot (D-014).
- **Custom rendering (M11, D-041):**
  - `RenderPipeline.Add(Renderable2D/3D)` adds a game's own drawable kinds. They are sorted, culled and shadowed like the built-ins.
  - `AddPass(RenderStage, ...)` adds hooks per camera, before or after the scene and before or after post-processing.
  - Both draw through `RenderPass`, an immediate API that uses only Yeti types.
- **Fonts (M11):** `FontOptions`, or the asset key `?size=&glyphs=&filter=`, chooses the glyph ranges: Latin-1, Cyrillic, Greek, kana, custom codepoints, or the characters of a given text. Text is drawn left to right, with no shaping.
- **3D (built in M3, D-019):**
  - `Camera3D` (perspective or orthographic) sits on a `Transform3D` entity and looks down its local -Z. 2D and 3D cameras sort together by `Order`, and each 3D camera clears depth inside its viewport.
  - Renderables: `MeshRenderer` (a `Mesh` from the `Meshes` primitives or `Create`, plus a `Material` with albedo, texture, emissive and an unlit flag) and `ModelRenderer` (glTF, GLB or OBJ through `Models`).
  - The default lit shader is PBR since M22 (metallic-roughness, GGX, image-based lighting; `Lighting.Model = Classic` keeps the pre-M22 Lambert plus Blinn-Phong). It handles `DirectionalLight`s, the strongest visible `PointLight`s and `SpotLight`s (limits `Lighting.Max*`, 4/8/4 by default, or every light of the pixel's cluster with clustered lighting), an `AmbientLight` and `Fog` on the `Lighting` resource.
  - **Custom shaders (M11, D-041):**
    - `Shaders.LoadSurface` loads a fragment shader (with an optional `.vert`) for `Material.Shader` or `ModelRenderer.Shader`, with 4 `MaterialUniforms` slots.
    - `Lighting.Shader` replaces the default.
    - The `Lighting` docs list the uniforms and attributes the engine provides.
    - **Shader interface v2 for user shaders (M23b B5c, D-077 Q5):** a file with `#version 460` declares its parameters with `YETI_UNIFORM`/`YETI_UNIFORM_ARRAY`/`YETI_TEXTURE` and writes clip positions through `yetiClip`; it compiles natively on the full tier and as GLSL 330 on SDL3 and raylib. GLSL 330 user shaders are deprecated (a warning once per file) and rewritten into the same form on the full tier. `docs/guides/shader-migration.md` is the guide.
  - Frustum culling uses exact bounding spheres. Opaque items are sorted by batch; transparent ones (albedo alpha below 255) back to front.
  - `Draw` has 3D debug commands (lines, boxes, spheres, grid, rays), replayed per 3D camera.
  - `Cameras.ScreenRay` and `WorldToScreen` use the renderer's own matrices.
  - Instancing and GPU skinning: see the M16 bullets below (D-054, D-056).
- **Render targets (M9, D-030):**
  - `RenderTargets.Create(w, h)` returns a `RenderTarget` handle.
  - Setting `Camera2D.Target` or `Camera3D.Target` makes that camera draw into the target instead of the window. Target cameras render first.
  - A target converts implicitly to `Texture`, so sprites, materials, `UiImage` and `Draw.Texture` can all show it.
  - Off-screen rendering flips Y, so target textures draw upright everywhere.
- **Post-processing (M9, D-030):** a `PostProcess` component on a camera has these parts:
  - `Bloom`: threshold, intensity, radius, knee
  - `ToneMapping`: None, Reinhard, ACES, fitted ACES or AgX, plus exposure
  - `ColorGrading`: contrast, saturation, brightness, tint, vignette
  - `Effects`: an ordered list of user `PostEffect`s, which are fragment shaders loaded as `Shader` assets, with typed uniforms

  The camera renders into a pooled RGBA16F buffer; with nothing enabled, this costs nothing. M22 adds `AmbientOcclusion` (GTAO, or the older SSAO), `AutoExposure`, `DepthOfField`, `TemporalAntiAliasing` and `ScreenSpaceReflections` (native Vulkan and SDL3), the `AcesFitted` and `AgX` tone mappers and energy-conserving bloom with lens dirt; PBR 3D cameras run the stack in linear light.
- **Advanced visuals (M22, D-076; design in `docs/design/advanced-visuals.md`):** split by what each feature needs. Fragment-only work runs on every backend: PBR materials (glTF factors and maps, generated tangents), image-based lighting from the sky (octahedral maps in one RGBA16F atlas on unit 12), box `ReflectionProbe`s baked on demand, GTAO, auto-exposure (a compute histogram on native Vulkan and SDL3), the filmic tone maps, bloom and depth of field. Features that need compute, storage buffers or indirect draws run on native Vulkan and SDL3 and fall back quietly on raylib (one warning when forced on): clustered lighting (a 16×9×24 grid built in compute, light lists in storage buffers 13–15), TAA and SSR (motion vectors and a small G-buffer only while a camera uses them; motion data on units 9–10, reflections on 11), volumetric fog (a froxel volume, read through storage buffer and texture 12), GPU particles (`ParticleSimulation`) and GPU foliage (`FoliageLayer`, ring placement with frustum and Hi-Z culling, drawn indirect). Every feature has a `QualityTier` flag; the defaults turn the compute ones on from High (TAA from Medium). `GpuPassTimings` reports each pass's GPU time on native Vulkan; the A/B `FrameTimeProbe` works on every backend (a frame time delta where there are no GPU timestamps, as on SDL3). The `samples/Wildwood` sample shows most of it.
- **Native Vulkan only (M23b, M24; D-077, D-078):** ray-traced shadows, occlusion, reflections and probe-based global illumination (`RayTracing`, off by default), variable-rate shading (`VariableRateShading`, off), meshlets with two-pass Hi-Z occlusion (`MeshletRendering`, off), screen-space contact shadows (`Lighting.ContactShadows`, off), hierarchical wind on meshes, models and foliage (`Wind`, `WindResponse`), anti-aliased cut-out edges and blade widening, and PNG, terrain and model texture streaming (`TextureStreaming`, off; KTX2 streams on every backend). Translucent foliage and temporal upscaling (`TemporalAntiAliasing.RenderScale`) also run on SDL3.
- **Shadows (M9, D-030):**
  - Set `DirectionalLight.CastShadows` on one light to make it cast.
  - **Material files (M25):** `Material.Shared` points at a `.material.json` data asset, and `Material.Overrides` names the fields an object keeps for itself. Renderers resolve it as they gather, so files change live, batching compares the resolved values, and nothing is copied or allocated per object.
  - `Lighting.Shadows` holds distance, resolution, strength, biases and PCF softness. Scenes can override distance and strength through `SceneSettings`, and the rest through `SceneLook`.
  - `MeshRenderer`/`ModelRenderer` have `CastShadows`/`ReceiveShadows`.
  - Each window 3D camera renders its own shadow maps, fitted to its view frustum. `Camera3D.Shadows` is `Auto`, which skips them for render-target cameras; set it to `On` to include them.
  - **M16 (D-054):** the directional light can use 1–4 cascades in one atlas. Spot lights and point lights (as six cube faces) cast shadows into a second atlas. Custom vertex shaders get a `SHADOW_PASS` variant.
- **Instancing (M16, D-054):** `MeshRenderer`s with the same mesh and material batch automatically into instanced draws, in both the lit and shadow passes. `RenderPass.MeshInstanced` and `MeshInstances` draw thousands of objects explicitly.
- **Particles (M9, D-031):**
  - `ParticleEmitter` is plain data: rate, bursts, shape, ranges, gravity and drag, size/alpha curves and a colour gradient, sprite-sheet frames, blend mode, and local or world space.
  - The `Particles` resource provides Play, Stop, Clear and Emit.
  - 2D particles sort by `DrawOrder`. 3D particles are billboards drawn after opaque geometry, unlit by default (`Lit` and `Fog` since M16).
  - Simulation runs client-only in PostUpdate (Late), from pooled arrays per entity.
  - Particles can be `Lit` and `Fog` (M16, D-055).
  - 3D billboard emitters can simulate in compute on native Vulkan and SDL3 (M22, `ParticleEmitter.Simulation`): a shared GPU pool, curl-noise turbulence, depth-buffer collision, bitonic sorting for alpha, indirect draws, estimated counts (no readback).
- **Skeletal animation (M9, D-031):**
  - `Models.LoadAnimations` loads a glTF/GLB file's clips as a `ModelAnimations` asset.
  - An `Animator` component next to a `ModelRenderer` plays a clip by name, with speed, looping and crossfade.
  - The `Animators` resource provides Play and bone lookup, and returns bone matrices for attaching objects.
  - Skinning runs on the GPU (M16, D-056): animated entities share the model's buffers, the bone matrices go in a per-frame bone texture, and crowds draw instanced, shadows included. CPU skinning is kept as a fallback.
  - Events (M16, D-055) fire from clips and sprite frames. They come from code, a `.anim.data.json` sidecar or glTF extras, and reach systems and scripts.
  - **Graphs (M17, D-057):** an `AnimationGraph` data asset (`.animgraph.data.json`) holds layers of state machines whose states play clips or blend trees (1D, 2D directional, 2D cartesian), with masks, override and additive layers and mirroring. An `AnimationGraphPlayer` next to the `Animator` runs it from the entity's `AnimationParameters`, a headless Core component (16 named slots; triggers are counters, so they replicate safely). Shared gameplay and servers set parameters; only clients pose.
  - **IK (M17):** `TwoBoneIK` (pole, weight, foot placement through a game-supplied `Animators.Raycast`; optional `MidBone`/`RootBone` for rigs whose feet hang off the root) and `LookAtIK` (angle limit, shared over a chain) are goal entities, solved after posing and before skinning.

### Networking (built in M5, `Yeti.Net`, D-023)
- **Model:** an authoritative server, hidden behind Yeti types. An app runs either `NetServerPlugin` or `NetClientPlugin`. A dedicated server is `HeadlessRunner` + `NetServerPlugin`. With `NetServerConfig.LocalPlayer`, the server app also plays as a socketless local connection (host mode, M10).
- **Connections:**
  - The handshake checks `GameId`, `ProtocolVersion`, `FixedHz` and a hash of the registered message, input and replicated types. A mismatch is rejected with a reason the client can read.
  - `ConnectionId`s are never reused. `NetEvents` reports Connected/Disconnected per frame.
- **Messages:** registered struct types, either unmanaged (memory copy) or with a `NetWriter`/`NetReader` serializer. Each has a `Delivery` mode, and they're received as a per-frame span. Reliable messages are capped at `MaxReliableMessageBytes`.
- **Ticks:** both sides share `FixedHz`, and `Time.FixedTick` is the network tick. The client keeps a smooth `ServerTick` estimate from ping/pong that never goes backwards.
- **Input:** `RegisterInput<T>()`. Clients write `NetInput<T>.Current` each fixed tick, and it's sent redundantly. The server reads `ServerInputs<T>` (oldest unapplied first, repeating the last when one is missing).
- **Replication:**
  - The `Replicated` tag marks an entity, and the server assigns its `NetId`. Component types opt in with `Replicate<T>()`. `NetOwner` is always replicated, and the client tags its own entities `LocallyOwned`.
  - Snapshots go out at `SnapshotHz` as deltas against each client's last ack, split into parts by NetId range. They carry entity references (as NetIds), asset paths (through a string table) and parent links.
  - Late joiners get the full state. A client that stops acking is dropped after `AckTimeout`.
- **Interpolation:** the client renders replicated transforms at `RenderTick = ServerTick − (Rtt/2 + InterpolationDelay)`, with bounded extrapolation and `SnapDistance`.
- **Security (built in M5.5, D-024):**
  - With `NetSecurity.Tokens(key, addresses)`, clients connect with a **connect token** from your login service (`ConnectTokenIssuer`). The token is sealed with ChaCha20-Poly1305 and carries the user id, the allowed servers, an expiry of at most 5 minutes, and session keys.
  - Before allocating anything, the server checks the token's seal, expiry, server address, its replay cache and a per-IP rate limit. The client only sees "Invalid or expired connect token."; the log records why.
  - Every later packet is encrypted and authenticated with per-server keys derived by HKDF, plus a replay window.
  - `NetServer.GetUser(ConnectionId)` gives gameplay the authenticated user.
  - `NetSecurity.None` (the default, for LAN and tests) logs an Error at startup.
  - `samples/LoginService` is a sample login service (ASP.NET minimal API).
- **Prediction (built in M10, D-033):**
  - Opt in per entity with the `Predicted` tag (or `NetClientConfig.PredictOwned`).
  - Gameplay registered with `NetEndpoint.AddPredictedSystem` runs on the server and, for predicted entities only, on the client. It reads input with `TryGetCommand<T>`.
  - On a mismatch the client rewinds and replays its unacknowledged commands. The visible correction is smoothed (`PredictionSmoothing`); the simulation state is not.
- **Quantization (built in M10, D-033):** `Replicate<T>(NetPrecision)`, exact by default. `NetPrecision.Transform` is a ready-made preset. Changed components are sent as per-field deltas.
- **Transports (M10, D-035):** `INetTransport` is public. `UdpTransport` (LiteNetLib) is the default, and `LoopbackNetwork` runs in-process. Relays, Steam or WebSockets can be written as transports.
  - The engine always validates connect tokens.
  - A transport that doesn't secure sessions itself gets an engine message seal (ChaCha20-Poly1305 with a replay window).
- **Relevance (M10, D-035):**
  - `NetServer.Relevance` takes an `IRelevanceFilter` that decides, per client, which entities that client receives. By default every client receives everything.
  - An entity that stops being relevant despawns on that client; when it becomes relevant again it spawns with full state.
- **Custom codecs (M10, D-035):** `Replicate<T>(writer, reader)` is for components the reflection codec can't express.
- **Not supported:**
  - lag compensation
  - choosing message channels
- **Phases:**
  - client: apply snapshots and interpolate in `PreUpdate` at `Engine`; send inputs in `FixedUpdate` at `Final`
  - server: apply inputs in `FixedUpdate` at `Engine`; gather snapshots in `PostUpdate` at `Final − 100`
  - both: poll in `First` and flush in `PostUpdate` at `Final`
- **Deployment:** `deploy/` has a multi-stage Dockerfile (any `*.Server` project), a compose file and run scripts. `HeadlessRunner` exits cleanly on SIGINT and SIGTERM.

### Physics
- **2D (built in M2, `Yeti.Physics2D`):**
  - Components: `RigidBody2D` (Static, Kinematic or Dynamic) and `Collider2D` (box, circle or capsule; trigger flag; category and mask).
  - **Game API:** the `PhysicsWorld2D` resource (velocity, impulses and forces, raycast, overlap queries, gravity) and the `CollisionEvents2D` resource (Begin/End contacts, trigger enter/exit).
  - **Units:** pixels and y-down in the API, converted to meters internally (`PixelsPerMeter`).
  - **The step** runs at `SystemOrder.Physics` in `FixedUpdate`. Game systems at `Default` run after it and see that step's events; `BeforePhysics` runs before it.
  - **Parenting:** dynamic bodies should be root entities. Static and kinematic children follow their parent's current world pose.
- **3D (M3, D-020):** the same pattern on BepuPhysics v2, in meters, y-up. Triggers and contact events are built from Bepu narrow-phase callbacks.
- **Joints (M11, D-039):** `Joint2D` (revolute, distance/rope/spring, prismatic, wheel, weld, target) and `Joint3D` (ball-socket, hinge, distance, weld, slider, swing-twist, target).
  - A joint is a plain component that names bodies A and B by `Entity`. A null A means the joint's own entity; a null B means the world.
  - Angles, motors and limits describe A relative to B. Motors and limits can be changed at runtime.
  - A joint can break at a `BreakForce`/`BreakTorque`, and reports `JointBroken`. It survives restores and saves in scenes.
- **Contact policy (M11):** a `ContactFilter` callback per world, and friction/restitution combine modes. Solver and contact tuning are config settings.
- **Character controllers (M17, D-057):** `CharacterController2D`/`3D` are kinematic capsules or boxes moved by `PhysicsWorld2D/3D.Move(entity, delta)` with shape casts: slide along walls, walk slopes up to `SlopeLimit`, climb `StepHeight`, snap to the ground, ride (and turn with) moving bodies, push dynamic bodies. The result is `CharacterControllerState2D/3D` (ground, normals, platform velocity, flags) plus `ControllerHit2D/3D` events. Gravity, jumping and speeds are game code; `JumpAssist2D/3D` is optional coyote time and buffering. `sideEffects: false` replays a predicted step without touching the world.
- **Servers:** both libraries are pure C#, so physics runs headless.

### Navigation (built in M17, `Yeti.Navigation`, D-057)
- **3D:** the `NavMesh3D` resource bakes tiled Recast navmeshes from `INavGeometrySource`s (`BakeAsync`, on a background thread, applied in `First`), or uses a saved `.navmesh` asset (`NavMeshData`, `NavMeshAsset`). Queries: `FindPath`, `Raycast`, `SamplePosition`, `ClosestPoint`, with `NavQueryFilter` area costs and flags. `NavOffMeshLink` components bake jumps and ladders; `NavObstacle` components carve tiles at runtime from the saved source geometry.
- **2D:** the `NavGrid2D` resource is a cost grid with A*, filled from a tile map (`NavGridSource2D`) or by the game.
- **Agents:** a `NavAgent` component plans (budgeted per step), follows corners and avoids other agents in `FixedUpdate`, writing `DesiredVelocity` and `Facing`; the game applies them (a controller, a body) or sets `MovesTransform`. AI decisions stay in game code.
- **Physics bridge:** `Yeti.Navigation.Physics3D` adds a geometry source that reads `Collider3D`s (static by default), so neither package references the other.
- **Servers:** pure C# and headless.

### Outdoor worlds (built in M18 phase A, D-063/D-064/D-065)
- **Terrain (`Yeti.Terrains`, D-063):** `TerrainData` is a headless heightfield with splat layers, saved as `.terrain`, on a `Terrain` entity. `TerrainQueries` samples heights and normals and raycasts; Physics3D collides with chunk meshes, Navigation bakes it, the client draws chunks with stitched LOD (`TerrainRendering`), and the editor sculpts and paints.
- **Dense instances (D-064):** `LodGroup` levels with an optional runtime-baked impostor, alpha-cutout and two-sided materials, and `ScatterData` sets (`Yeti.Scatter`, headless `.scatter` files) drawn by `ScatterRenderer` per chunk and instance. `ScatterPlacement` (with `OnTerrain`) and the editor's scatter brush place them; `ScatterColliders` and `ScatterNavGeometrySource` give them collision and navigation.
- **World scale (D-065):** `WorldStreamer` streams cell scenes around `StreamingSource`s; `Camera3D.LayerCullDistances` culls per layer (terrain chunks and scatter instances included).
- **Sky and atmosphere (D-065):** `Sky` on a camera, `TimeOfDay` with a `DayCycleProfile`, hemispheric ambient (`Lighting.GroundAmbient`), `PostProcess.Ssao`, and projected `Decal`s / `Decals`. In `Renderer3D.DrawView` each camera draws the sky, then decal receivers, the decals, the other opaque items and the transparent ones.

### Tile maps (built in M12, `Yeti.Tilemaps`, D-046)
- **Data:** `TileMap2D` is plain data in Core. It holds a `DataAsset<TileSet>`, a cell size and `TileMapLayer[]`.
  - Each layer's `TileGrid` grows as you paint, allows negative coordinates and keeps a change counter.
  - Scenes store each grid row as run-length text.
- **Drawing:** `TileMap2DKind` uses Tiled's placement rules, so an imported map draws pixel-identical.
- **Collision:** Physics2D builds one static body per map from the layers flagged `Collision`, merging tiles into boxes.
  - Tiles count as solid according to the `TileSet` rules.
  - The body is runtime-only, never saved, and rebuilt when the map changes.
  - `TileCollider2D` is optional and sets material and filtering; `Physics2DConfig.TileCollision` turns the whole mechanism off.
- **Editor:** the Tile Map panel has paint, erase, rect, fill and pick tools, multi-tile stamps and layer management. Each stroke is one undo step, and the keys are set in `EditorConfig.Tiles`.
- **Objects:** there is no object layer. Objects are ordinary entities and prefabs.
- **Tiled:** `TiledImport` converts a Tiled map into `TileMap2D` entities and tileset data assets. The read-only Tiled loader still works.

### Scripts and data assets (built in M12, `Yeti.Scripting`, D-037/D-044)
- **Scripts:** a game class derived from `Script` (`OnStart`, `OnUpdate`, `OnFixedUpdate`, `OnDestroy`, coroutines), attached through the plain-data `Scripts` component.
  - The `ScriptRunner` resource holds the live instances.
  - Public and `[SerializeField]` fields are saved in scenes and shown in the inspector.
  - Physics delivers collision, trigger and joint-broken events through `IScriptHandler<T>`, inside the physics step.
  - Scripts cost nothing when no entity has any. Servers run them too.
- **Data assets:** `[DataAsset]` types stored in `<name>.data.json` and loaded as `DataAsset<T>`, with hot reload. They are edited in the inspector.

### Tiled maps (built in M2, `Yeti.Tiled`)
- **Loading:** `TileMaps.Load` reads .tmx and .tmj files, with external .tsx/.tsj tilesets, into immutable data: `TileMap`, `TileLayer` (decoded `TileRef`s with flip flags), `Tileset`, `ObjectLayer`/`TiledObject` and `TiledProperties`.
- **Spawning:** `Spawn` creates a root entity with one child per tile layer and one per object. `FindLayerEntity`/`FindObjectEntity` look them up.
- **Collision:** `BuildCollisionRects` merges solid tiles into rectangles, which games turn into colliders.
- **Limits:** only orthogonal, finite maps are supported.

### Assets (built in M4, `Yeti.Assets`, D-021)
- **Handles:** games use typed handle structs (`Texture`, `Font`, `Model`, `Mesh`, `TileMapHandle`, `SceneHandle`), each implementing `IAssetHandle<T>`. Behind them is one `AssetServer`, a built-in resource.
- **Paths** are relative to `AssetConfig.Root` (default `<bin>/assets`). Virtual `yeti:` paths, e.g. `yeti:mesh/cube?size=1`, are built from the path itself rather than a file.
- **Loading** has two stages: `LoadOnWorker` decodes on the thread pool, then `FinishOnMainThread` runs in `First` under a per-frame budget for GPU uploads. `Load` is async and `LoadNow` synchronous; both add a reference. `Release`/`Pin` control unloading, and ids are never reused.
- **Events:** a per-frame `AssetServer.Events` span reports Loaded/Failed/Reloaded.
- **Files (M11, D-038):** loaders read only through `AssetLoadContext`, backed by an `IFileProvider` (`AssetConfig.Files`). The providers are `DiskFileProvider` (the default), `ZipFileProvider` and `LayeredFileProvider`. `AssetServer.Register(loader, replace: true)` swaps a loader.
- **Hot reload** (on in Debug): the provider's watcher reloads a changed asset and anything that depends on it, and swaps the result in under the same id. A failed reload keeps the old version.
- **Missing assets:** a missing or loading texture draws as a magenta checker.
- **Servers:** they register only data loaders (maps, scenes), never GPU loaders.

### Scenes and prefabs (built in M4, `Yeti.Scenes`, D-022)
- **Format:** versioned JSON (`*.scene.json`), loaded through `AssetServer`. A scene works as a prefab: `Spawn` copies a template that was parsed once, and `SpawnAll` spawns without a wrapping root.
- **What's saved:** all components and tags, named by `[SceneName]` or the full type name; `[Transient]` excludes a type. Asset handles are saved as paths, and `Entity` fields as scene-local ids that are remapped on spawn.
- **Unknown names** are skipped, so a server can load a client's scene.
- **Lifetime:** a loaded scene holds its assets. Keep it loaded while its instances live. Spawned instances don't track their scene.
- **Collections and converters (M11):** components can hold arrays and `List<T>` of supported types, deep-copied per spawn. `SceneValueConverters` handle other types. `Scenes.Save`/`Load` also take a `Stream`.
- **Limit:** two scenes that refer to each other keep each other loaded.
- **Authored entities (M12, D-044):** `Authored{Id}` marks entities placed in the editor. Editor saves keep only those, with stable ids; code-created entities are skipped.
- **Linked scenes (M12, D-043/D-044):** `SpawnOptions.Linked` places a scene as a `SceneLink` root.
  - Saving writes a reference to the source scene.
  - When the source changes, the content refreshes in place.
  - `MakeLocal` unlinks an instance, and cycles are errors.
  - **Overrides (M25, `docs/design/prefab-overrides.md`):** an instance can differ from its source in values, components, tags and scripts. `SceneOverrides` on its root lists only the differences, keyed by file id, and is applied whenever the content spawns. The editor records them by comparing with a clean spawn after each edit.
- **File layout (M12):** one component per line, sorted. Re-saving an unchanged scene gives identical bytes.
- **Renames (M12):** `AssetReferences.Rewrite` updates the references in files, and `AssetServer.Rename` re-keys loaded assets.

### Scene management (built in M7, `Yeti.Scenes`, D-027/D-028)
- **Loading:** `SceneManager.Load(path, Single|Additive, SceneTransition.Fade(s))` loads asynchronously. It waits for the scene's assets, including those of scenes it references, then switches at a frame boundary.
- **Single mode** deletes every root that isn't tagged `Persistent`. Spawned roots carry `SceneMember`, so `Unload(instance)` removes exactly that scene's entities.
- **Transitions:** fade-out, then the switch, then fade-in, on real time. The client draws them through `ScreenFade`.
- **Events:** Loaded, Unloaded and Failed (including "Cancelled"). A failed load keeps the current scene.
- **Editor Play/Stop** captures and restores the manager's state.

### Timing (built in M7, `Yeti.Timing`)
- **What's there:** `Timers` (`After`/`Every`, with a catch-up cap), `Tweens` (floats plus `Transform2D/3D` move, rotate and scale; delays, loops, ping-pong, completion callbacks; the `Ease` set) and `Coroutines` (C# iterators with `Wait.Seconds/Frames/Until`, optionally tied to an entity).
- **When they run:** in `Update` at `SystemOrder.Default - 100`, on scaled time by default, with an unscaled option. Ticking allocates nothing.

### Persistence (built in M7, `Yeti.Persistence`)
- **Save games:** `SaveGames` stores typed JSON slots under `<DataDirectory>/saves`, in a versioned envelope with a migration hook. Writes are atomic and slot names are validated.
- **Settings:** `Settings<T>` (`app.AddSettings<T>()`) persists `settings.json` and falls back to defaults when the file is missing or corrupt.
- **Storage (M11):** both go through an `ISaveStorage` (`AppConfig.SaveStorage`; atomic local files by default), so games can plug in cloud, encrypted or console storage.

### Client architecture and backends (M19, D-073; SDL3 in M20, D-074; native Vulkan in M23, D-077)
- **Layers** (all internal; design in `docs/design/backend-abstraction.md`):
  - **GPU device** (`IGpuDevice`/`ICommandList`, shaped like SDL3 GPU): generational handles with deferred destruction, immutable pipelines cached by value, explicit render passes with load/store ops and a scissored `ClearRect`, one uniform block per program pushed per draw, a per-frame transient ring, uploads only outside passes, asynchronous readback and timestamps. M22 (D-076) adds storage and indirect buffers, storage and 3D textures, compute shaders (GLSL 450, ShaderAbi 4) in compute passes that declare their writes, dispatch and dispatch-indirect, loops of indirect draws, storage bindings in graphics stages, and the `GpuCaps` flags `Compute`, `StorageBuffers`, `IndirectDraws`, `Textures3D` and `StorageTextures3D` (none on GL 3.3).
  - **Platform** (`IPlatform`, `IWindowSurface`): window and surface (frame start and present), input, audio, clipboard, cursor shape and visibility, the IME text input area, time.
  - **CPU importers** (`IAssetImporters`): images, fonts (and the built-in font), glTF/OBJ models, animations, primitive meshes. The client uploads what they return.
  - **Above the device**, in `Yeti.Client`: `Batch2D`/`TextRenderer` (raylib's rlgl batch and text, ported), `Batch3D` (rmodels shapes), `MeshDraw` (raylib's `DrawMesh` uniforms, bit for bit), the shadow atlases, post-processing and render targets as device passes. In `Yeti.Editor`: `ImGuiRenderer`/`ImGuiPlatform`.
- **Contract v2 and the render graph (M23, D-077; design in `docs/design/native-vulkan.md`):**
  - **Contract v2** (`IGpuDevice2`/`ICommandEncoder`, `GpuCaps2`, in `Yeti.Backend/Gpu2`, internal) is shaped by modern Vulkan: a global bindless heap (descriptor indexing) for textures, samplers, storage images and buffers, buffer device addresses, one pipeline layout with 128 B of push constants, per-draw data as uniform records in the frame ring, direct recording, a timeline semaphore with 2 frames in flight, synchronization2, dynamic rendering and timestamps. Shaders use a generated per-tier `yeti.glsl` (GLSL 460, SPIR-V 1.6 on the full tier).
  - **Tiers:** the native device is the **full** tier. SDL3 and GL implement only v1; one generic adapter (`PortableGpuDevice`) runs v2's **portable** tier on them (push constants as uniform-block members, heap reads mapped to units), so the frozen backends get no new code.
  - **Render graph** (`Yeti.Backend/Graph`): passes declare reads and writes; the graph folds clears into load ops, culls unread passes, pools transients across frames, derives sync2 barriers on the full tier, splits dependent dispatches on the portable tier, and times every pass. `FrameRecorder` turns each frame's recorded device work into one graph on every backend; on the portable tier every pass is an island and the command stream is unchanged.
  - **What draws on the full tier:** v2 programs only. Engine shaders have v2 twins, and user shaders get one when they load (`UserShaders2`: GLSL 330 rewritten, shader interface v2 compiled directly). v1 programs are still compiled there, for the reflection the twins copy their records from; one without a twin (an untranslatable user shader, or an engine twin that failed to compile) is reported once and its draws are skipped. Depth is reverse-Z, with an infinite far plane for perspective cameras. `yeti_platform.glsl` (`yetiFragCoord`, `yetiDepth`) hides the conventions from user shaders.
- **Backends:** `WindowConfig.Backend` picks one (`ClientBackend`, opaque); the samples and `YetiEditor` take `--backend raylib|sdl3|vulkan`. The tests use a recording device (`RecordingDevice`, whose `Validate` enforces the replay rules) and a null platform.
  - **The default** (`WindowConfig.Backend` null, M23b B0a, D-077 Q4): a chain decided once before the window opens: native Vulkan when a GPU meets the baseline, else SDL3 when SDL's own device check passes (below the baseline; macOS with Metal), else raylib (no Vulkan driver), with one log line saying which and why; `Yeti.Client`'s internal `DefaultBackend` is the one factory `ClientPlugin`, `GpuInterop.Importers` and `ClientBackends` (which registers `vulkan`, `sdl3` and `raylib` by default) go through.
  - **raylib** (on request, `RaylibBackend.Create()`): GLFW, an OpenGL 3.3 device on rlgl's context, raudio, raylib's decoders.
  - **SDL3** (`Sdl3Backend.Create()`, `Yeti.Backend.Sdl3`, M20): SDL3 window and input; `Sdl3GpuDevice` on SDL_gpu over Vulkan (Windows, Linux), which records the frame and replays it at `EndFrame` (uploads and the transient ring hoisted into one leading copy pass; copies, mipmaps and readbacks in place) and keeps GL's framebuffer layout (clip Y negated, front face inverted, a flipped blit to the swapchain), so C# and `yeti_platform.glsl` are unchanged; shaders compiled by glslang to SPIR-V and reflected by SPIRV-Cross, from an embedded seed or a per-user cache (`WindowConfig.ShaderCacheDirectory`); glTF through SharpGLTF and OBJ in C#. Audio and image and font decoding stay on raylib's CPU code, so raylib's library ships with SDL3 games too (Linux: needs `libX11`). No timestamps ("GPU n/a").
  - **Native libraries:** `Yeti.Backend.Sdl3`'s `buildTransitive` target keeps only win-x64, linux-x64 and macOS natives in `bin/` (`YetiSdl3PruneNatives`, `YetiSdl3NativeRids`); in-repo project references import it by hand.
  - **The upload rule in practice:** nothing uploads inside a render pass. Resources the first pass needs are made at load time (the 2D batch's quad indices when the device is attached, the particle looks at startup); `RecordingDevice` flags in-pass uploads, including a buffer created with data while a pass is open.
  - **Native Vulkan** (`VulkanBackend.Create()`, `Yeti.Backend.Vulkan`, M23; the default on Windows and Linux since M23b B0a): SDL3's platform and importers with Yeti's own Vulkan 1.3 device (Vortice.Vulkan, VMA) on SDL's surface. Baseline: Vulkan 1.3 with descriptor indexing (update-after-bind, update-unused-while-pending, non-uniform storage indexing), buffer device addresses and `drawIndirectCount`; mesh shaders (meshlets), ray queries (ray tracing) and VRS are optional caps. Below the baseline or without a loader it logs why and falls back to `Sdl3GpuDevice` on the same window. Windows and Linux x64; macOS stays on SDL3/Metal. GPU timestamps per graph pass (`WindowConfig.GpuTimestampsPerFrame`), heap sizes as `WindowConfig.GpuHeap*`, a persistent pipeline cache next to the shader cache, a native shader seed. The v2 programs' per-draw data are uniform records (set 2, a dynamic offset into the frame ring; task, mesh and compute stages follow the record's device address), textures are combined image-sampler heap slots, and shadow taps are texel fetches.
  - **raylib is frozen** (D-077): it keeps working and keeps its M22 paths, but new features have no GL or SDL3 path and fall back to the M22 behaviour there.
- **Shaders** (portable tier) stay GLSL 330 with a preprocessor: explicit attribute locations, logical texture units (`TextureUnits`), `main` wrapping, `yeti_platform.glsl` for the Y and depth conventions (`yetiFragCoord()`, `yetiNdcToUv()`), variant keys.
- **Proof:** golden screenshots compared exactly before and after every step, the Forest `--smoke-flow`, benches within 5 %, and command-stream snapshots in git (`tests/Yeti.Client.Tests/Snapshots`). Across backends (M20): the same scenes on SDL3 against raylib on one machine with `compare-shots --tolerance` (at most 0.5 % of pixels over 3 LSB, mean at most 0.5 LSB, no 8×8 block over 25 %), and CI's `vulkan-lavapipe` job (software Vulkan with the validation layers, compared run to run; `sdl3-lavapipe` before M23).

### Audio (built in M7, `Yeti.Audio`, client)
- **Assets and playback:** `Sound`/`Music` asset handles with hot reload. The **`AudioPlayer`** resource plays voices (pooled aliases, a voice limit with stealing), runs a bus tree (Master, Music, Sfx, UI, plus custom buses with volume and mute; Sfx pauses with the game) and plays music on two decks with fades and crossfades.
- **Sources:** `AudioSource` and `AudioListener` give 2D/3D attenuation and panning.
- **No audio device:** loads become silent assets and one warning is logged. `YETI_DEBUG_NO_AUDIO=1` simulates this.

### Game UI (built in M7, `Yeti.UI`, client)
- **Built on entities**, so it's saveable in scenes:
  - layout: `UiCanvas` (reference resolution, scale mode), `UiRect` (anchors, offsets, pivot, presets), `UiStack`/`UiLayoutElement`
  - widgets: `UiPanel` (9-slice), `UiImage`, `UiText`, `UiButton`, `UiToggle`, `UiSlider`, `UiTextField`
  - `UiMask`, `UiHidden`, `UiDisabled` (which applies to children)
- **Interaction:** the pointer hits the topmost element, and UI under the pointer captures the mouse. Focus navigation works by keyboard and gamepad (`ui.navigate/submit/cancel`, spatial or explicit `UiNavigation`, scoped to the top canvas). `UiEvents` reports Clicked, ValueChanged and Submitted.
- **Draw order:** after `Draw.Screen`, then the focus outline, then `ScreenFade`, then the editor.
- **Text input:** `InputDevices.Text`, which also feeds the editor's ImGui.

### Scene settings (built in M8, D-029)
- **`SceneSettings`:** one component per scene, with nullable gravity 2D/3D, clear colour, ambient light, fog and a default camera.
- **`ActiveSceneSettings`** resolves the effective settings each frame: the active Single scene's, otherwise the only one present. Physics and the client apply each value only when it changes and restore the previous value when it's unset.
- **`SceneLook`** (client, M25) is the rest of a scene's look beside it: ground ambient, shadow settings, contact shadows, volumetric fog, wind, and switches for ray tracing and variable-rate shading, all nullable. `ActiveSceneLook` finds it by the same rule and writes each value to its resource when that value changes. A `PostProcess` on the same entity is the default of cameras without their own. Quality tiers and player settings stay limits on top.

### Window
- **Settings:** `Window` has `SetSize`, `Fullscreen` (borderless or exclusive), `VSync`, `TargetFps`, `Monitors` and `MonitorIndex`, all applied at the next frame.
- **VSync fallback:** with VSync on and no target FPS, frames are capped at the monitor's refresh rate, because some drivers ignore vsync.
- **Display scaling (D-042):** `Window.ContentScale` is the operating system's display scale, e.g. 1.5 at 150%. It updates when the window moves to another monitor.
  - With `WindowConfig.ScaleWithDpi` on (the default), `Width`/`Height` are logical sizes: 1280×720 opens at 1920×1080 at 150%, clamped to the monitor's work area.
  - Rendering, input and all sizes stay in physical pixels.
  - `WindowConfig.Maximized` opens the window maximized.

### Editor (built in M6, `Yeti.Editor`, D-025)
- **What it is:** an in-game editor for Debug builds. Add `EditorPlugin` in Debug; **F2** toggles edit mode, and `--editor` starts in it.
- **Panels:** Dear ImGui docking, with one toolbar row (the File, Edit, View and Window menus, gizmo mode, World/Local, pivot, snapping, 3D/2D, Play/Stop/Pause/Step, the open scene and Save), Hierarchy, Inspector and Assets, plus Profiler, Lighting, Animation Graph, Tile Map, Terrain, Scatter and Navigation panels. One theme covers every panel, extensions included (D-079).
- **Hierarchy:** create, child, duplicate, delete, drag to reparent (keeps the world transform; Alt keeps the local one) and search. It's virtualised for large worlds.
- **Inspector:** reflection-driven through the scene schema. It edits every scene-supported field type (including Euler-degree rotations, colours, asset paths and entity references), adds and removes components and tags, and shows transient components read-only. Field names read as words, with the code name in the tooltip.
- **Editing the scene:** an editor camera (2D pan and zoom; 3D orbit, pan and zoom; F frames the selection), click-picking, and move/rotate/scale gizmos with Ctrl snapping. Undo/redo covers every edit.
- **Level editing (M8, D-029):**
  - **Grid:** a visible grid with absolute snapping (Ctrl while dragging toggles snapping).
  - **Placement:** drag `.scene.json`/`.prefab.json` files into the viewport. In 3D they land on the surface under the cursor (mesh-triangle raycast); in 2D you can also drop a texture to make a sprite.
  - **Selection:** multi-select (Ctrl/Shift-click, box drag) with group gizmos around a Centre or Active pivot, copy/cut/paste through the system clipboard as scene JSON, and align/distribute.
  - **Scene Settings panel**, and UI layout editing: click UI to select it, move and resize handles, anchor presets.
  - **Hide HUD** hides the game's `Draw.Screen` while editing.
- **Play/Stop:** Play snapshots the world in memory, and Stop restores it.
- **Extending the editor (M11, D-040):** the `EditorExtensions` resource lets a game add panels, component and field inspector drawers, menu items, toolbar buttons, viewport gizmos and per-frame hooks.
  - Extensions draw through `EditorGui`, a Yeti facade with no ImGui types, and edit through `EditorContext` so changes go into undo.
  - The built-in Scene Settings panel is built on this same API.
  - Inspector support covers arrays and lists.
- **UI scaling (D-042):** ImGui text and sizes follow `ContentScale × EditorConfig.UiScale × zoom`.
  - The font atlas is rebuilt at the real pixel size, so text stays sharp.
  - Zoom with the View menu or Ctrl+= / Ctrl+- / Ctrl+0. The zoom level is saved in `yeti-editor.json`.
  - Gizmos, handles and pick radii scale too.
- **Configuration (M11):** `EditorConfig` holds all keys (including F2 and W/E/R), colours, grid, gizmo and camera defaults, and the undo and clipboard limits. `DebugOverlayConfig` holds the F1 key and whether the overlay starts visible.
- **Self-checks:** they live in `tools/Yeti.Editor.Checks`.
- **Input:** game input (keyboard, mouse, gamepad) is captured while editing.
- **Release builds:** they don't reference the editor.

### Editor app (built in M12, `YetiEditor`, D-036/D-045)
- **What it is:** `YetiEditor.exe` opens to a project hub: New Project from the `yeti-2d`, `yeti-3d` or `yeti-net` template, Open, and Recent.
  - A project is `<Game>.Shared/.Client/.Server` plus `yeti.project.json` and `assets/`.
- **Editing:** it builds the gameplay project, then runs the same `Yeti.Editor` panels against the project's source `assets/`, so saves land in source.
- **Reload (Ctrl+R):** build, save a session snapshot, then restart the editor process (about 3.7 s). This works around Friflo's static schema (D-045).
- **Running the game:** Build & Run launches the game's client. Run Server + N Clients starts a headless server plus connected clients.
- **Authoring (M12):**
  - searchable Add Component, Tag and Script menus
  - a section per script in the inspector
  - data asset editing
  - material and post-processing editors
  - asset previews
  - linked prefab placement (Alt places a plain copy)
  - safe rename and move
  - Play-mode "keep changes"
  - unsaved-changes prompts
- **Note:** opening a project builds and runs its code, so treat projects like any code you run.

## Distribution

- **Repo:** https://github.com/dimxasnewfrozen/Yeti. Milestone branches `m<n>-<slug>` merge to `main` after the maintainer approves.
- **CI:** GitHub Actions on Windows, Ubuntu and macOS, for pushes to `main` and for pull requests. [Working on Yeti](CONTRIBUTING.md#continuous-integration) lists the jobs.
- **Packages:** `dotnet pack` writes them to `artifacts/packages`, and CI uploads them as artifacts. To share them: a local folder feed, or GitHub Packages.
- **Versioning:** SemVer. Once the API settles, the public surface is tracked with `Microsoft.CodeAnalysis.PublicApiAnalyzers`.
- **While the engine is under active development**, games can use a `ProjectReference` to the engine source instead of the package.
- **Publishing games (M13, D-049):** the `Yeti.Build` MSBuild package provides a `YetiPublish` target. `publish.ps1`/`.sh` and YetiEditor's Game → Publish… all run it.
  - It produces self-contained ReadyToRun clients per OS and headless servers in `dist/`.
  - The servers get a generated Dockerfile, and the build fails if graphics libraries reach the output.
  - An optional `assets.yetipak` zip is auto-detected at runtime.
  - Hot reload is off in published builds.
  - Every default is an MSBuild property. See [PUBLISHING.md](PUBLISHING.md).
- **Docs site (M13, D-048):** DocFX builds the API reference plus `docs/guides/`. CI builds the site, and `docs-pages.yml` publishes it to GitHub Pages on every push to `main`.

## Roadmap

See [ROADMAP.md](ROADMAP.md) for what's next and [MILESTONES.md](MILESTONES.md) for what was built. Settled choices are recorded in [DECISIONS.md](DECISIONS.md).

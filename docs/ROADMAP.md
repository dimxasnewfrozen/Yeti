# Roadmap

The orchestrator keeps this file up to date: it ticks items off and adds the owner and decision references. Each milestone runs on its own branch, `m<n>-<slug>`, and merges to `main` only after the human approves.

## M0: Skeleton ✅
- [x] Solution, central package management, Core/Client/Editor packages
- [x] App, phases, fixed timestep + interpolation alpha, plugins, resources, logging
- [x] HeadlessRunner (servers) and RaylibRunner (client); rlImGui debug overlay
- [x] Bounce sample: shared gameplay used by a client and a headless server
- [x] Tests, CI for Windows and Linux, design doc
- [x] Agent team: orchestrator plus 6 specialists (AGENTS.md, `.claude/agents/`)

## M1: Transforms, hierarchy, input ✅ (merged 2026-12-16)
- [x] `Transform2D`, `Transform3D`, `WorldMatrix`; parent/child propagation in `PostUpdate`; automatic snap on reparent (core, D-007)
- [x] Opt-in interpolation through `PreviousTransform*` and `RenderMatrix`; `Teleport` (core)
- [x] Device-agnostic input actions in Core, fixed-step-safe edges, UI capture; raylib keyboard/mouse/gamepad backend in Client (core → client, D-010)
- [x] Time scale, pause (also mid-frame) and single-step (core, D-009)
- [x] Bounce sample moved to Transform2D, a hierarchy demo (moons), input actions and time controls; ImGui captures input (tools)
- [x] Benchmarks (transforms, input) and a headless dependency check in CI (qa, D-011)

**M1 follow-ups (not blocking):**
- [x] Human check: the client works (2026-12-16)
- [ ] Propagation: iterate chunk spans for flat roots, and avoid the per-child ancestor walk (N4; currently about 0.5 ms per 10k entities)
- [ ] Check that Friflo `CommandBuffer.AddChild` playback, and parent deletion, fire `OnChildEntitiesChanged`, so the reparent snap covers those paths
- [ ] Text (character) input through `GetCharPressed`
- [ ] Debug overlay: build its text without per-frame string allocations
- [ ] First CI run on GitHub (Linux `pwsh` headless check), once a remote exists

## M2: SDK boundary + 2D
**Part A: SDK boundary (D-012, D-013)**
- [ ] ECS facade over Friflo: `Yeti.World`, `Entity`, `IComponent`, queries, systems, hierarchy, command buffers; engine and samples migrated (core)
- [ ] Graphics SDK: `Color`, `Window`, `Camera2D`, shape and sprite renderables, draw order, `Draw` debug/HUD API, screenshots; raylib hidden with `PrivateAssets="compile"` (client)
- [ ] ImGui hidden behind Yeti.Editor (tools)
- [ ] Boundary enforcement: a test fails if any public Yeti signature exposes a third-party type, and a CI check fails if samples use backend namespaces (qa)

**Part B: 2D**
- [ ] Textures, sprite atlases and animation frames, fonts and text (client)
- [ ] Tiled maps via DotTiled: headless map data (core) + tile rendering (client)
- [ ] Yeti.Physics2D on Box2D.NET, with Box2D hidden (physics)
- [ ] Bounce rewritten on Yeti-only APIs; 2D platformer sample (tools)

## M3: 3D
- [ ] 3D cameras, models, materials, basic lighting (client)
- [ ] Yeti.Physics3D on BepuPhysics v2 (physics)
- [ ] 3D physics sandbox sample (tools)

## M4: Assets and scenes
- [ ] Asset handles, reference-counted caches, async loading, hot reload in Debug (core + client loaders)
- [ ] Scene and prefab JSON serialization (core)

## M5: Networking
- [ ] Yeti.Net: LiteNetLib transport, handshake and protocol version, tick sync (net)
- [ ] Snapshot replication + interpolation (net)
- [ ] Linux server container and run scripts (net)
- [ ] Networked Bounce sample (tools)

## M6: Editor
- [ ] Entity hierarchy, component inspector, gizmos, play/stop (tools)

## M7+: Later
- Shadows and post-processing, skeletal animation, audio mixing, DotRecast navigation, `dotnet new` template, client prediction

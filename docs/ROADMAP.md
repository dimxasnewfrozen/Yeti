# Roadmap

The orchestrator keeps this file up to date: it ticks items off and adds the owner and decision references. Each milestone runs on its own branch, `m<n>-<slug>`, and merges to `main` only after the human approves.

## M0: Skeleton ✅
- [x] Solution, central package management, Core/Client/Editor packages
- [x] App, phases, fixed timestep + interpolation alpha, plugins, resources, logging
- [x] HeadlessRunner (servers) and RaylibRunner (client); rlImGui debug overlay
- [x] Bounce sample: shared gameplay used by a client and a headless server
- [x] Tests, CI for Windows and Linux, design doc
- [x] Agent team: orchestrator plus 6 specialists (AGENTS.md, `.claude/agents/`)

## M1: Transforms, hierarchy, input ✅ (branch `m1-transforms-input`, awaiting merge approval)
- [x] `Transform2D`, `Transform3D`, `WorldMatrix`; parent/child propagation in `PostUpdate`; automatic snap on reparent (core, D-007)
- [x] Opt-in interpolation through `PreviousTransform*` and `RenderMatrix`; `Teleport` (core)
- [x] Device-agnostic input actions in Core, fixed-step-safe edges, UI capture; raylib keyboard/mouse/gamepad backend in Client (core → client, D-010)
- [x] Time scale, pause (also mid-frame) and single-step (core, D-009)
- [x] Bounce sample moved to Transform2D, a hierarchy demo (moons), input actions and time controls; ImGui captures input (tools)
- [x] Benchmarks (transforms, input) and a headless dependency check in CI (qa, D-011)

**M1 follow-ups (not blocking):**
- [ ] Human check with real devices: keyboard, mouse and gamepad controls in Bounce; clicking the ImGui window must not spawn balls; trigger rest value on real pads
- [ ] Propagation: iterate chunk spans for flat roots, and avoid the per-child ancestor walk (N4; currently about 0.5 ms per 10k entities)
- [ ] Check that Friflo `CommandBuffer.AddChild` playback, and parent deletion, fire `OnChildEntitiesChanged`, so the reparent snap covers those paths
- [ ] Text (character) input through `GetCharPressed`
- [ ] Debug overlay: build its text without per-frame string allocations
- [ ] First CI run on GitHub (Linux `pwsh` headless check), once a remote exists

## M2: 2D
- [ ] Camera entities (2D), sprites, texture atlases, text, draw-order sorting (client)
- [ ] Tiled map loading via DotTiled (core data + client drawing)
- [ ] Yeti.Physics2D on Box2D.NET (physics)
- [ ] 2D platformer sample (tools)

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

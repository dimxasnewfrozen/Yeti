# Roadmap

The orchestrator keeps this file up to date: it ticks items off and adds the owner and decision references. Each milestone runs on its own branch, `m<n>-<slug>`, and merges to `main` only after the human approves.

## M0: Skeleton ✅
- [x] Solution, central package management, Core/Client/Editor packages
- [x] App, phases, fixed timestep + interpolation alpha, plugins, resources, logging
- [x] HeadlessRunner (servers) and RaylibRunner (client); rlImGui debug overlay
- [x] Bounce sample: shared gameplay used by a client and a headless server
- [x] Tests, CI for Windows and Linux, design doc
- [x] Agent team: orchestrator plus 6 specialists (AGENTS.md, `.claude/agents/`)

## M1: Transforms, hierarchy, input
- [ ] `Transform2D`, `Transform3D`, `WorldMatrix`; parent/child propagation in `PostUpdate` (core)
- [ ] Previous-state storage so renderers can interpolate (core)
- [ ] Device-agnostic input actions and bindings in Core; raylib keyboard/mouse/gamepad backend in Client (core → client)
- [ ] Time scale and pause (core)
- [ ] Bounce sample moved onto Transform2D and input actions (tools)
- [ ] Benchmarks for transform propagation (qa)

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

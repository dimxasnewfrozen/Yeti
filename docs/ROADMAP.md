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
- [x] Propagation: iterate chunk spans for flat roots, and avoid the per-child ancestor walk (N4; currently about 0.5 ms per 10k entities) (M15)
- [x] Check that Friflo `CommandBuffer.AddChild` playback, and parent deletion, fire `OnChildEntitiesChanged`, so the reparent snap covers those paths (M15)
- [ ] Text (character) input through `GetCharPressed`
- [x] Debug overlay: build its text without per-frame string allocations (M15)
- [x] First CI run on GitHub (Linux `pwsh` headless check), once a remote exists (M2+)

## M2: SDK boundary + 2D ✅ (branch `m2-sdk-2d`, awaiting merge approval)
**Part A: SDK boundary (D-012, D-013)**
- [x] ECS facade over Friflo: `World`, `Entity`, `IComponent`/`ITag`, queries with chunks, `GameSystem`/`QuerySystem`, `CommandBuffer`, `DeleteTree`, `SystemOrder` (core; D-017)
- [x] Graphics SDK: `Color`, `Rect`, `Window`, `Camera2D`, shapes, `DrawOrder`, `Draw`/`Draw.Screen`, screenshots; raylib hidden (client; D-014)
- [x] ImGui, Box2D and DotTiled hidden; boundary enforced by a reflection test and `tools/check-sdk-boundary.ps1` in CI (qa)

**Part B: 2D**
- [x] Textures, sprite sheets, sprite animation, fonts and `Text2D` (client)
- [x] Tiled maps: headless data, spawning and collision rects (core) + tile rendering with flips, opacity and animation (client; D-016)
- [x] Yeti.Physics2D on Box2D.NET (physics; D-015)
- [x] Bounce on Yeti-only APIs; Platformer sample (tools)

**M2 follow-ups (not blocking):**
- [ ] Human check: play the Platformer (jump feel, coyote time and buffering, animation flips, coin pickup, respawn)
- [x] Tile layers ignore their entity's rotation (documented) (M15)
- [x] A static or kinematic child of a body that physics moves trails it by one step (M15)
- [ ] Check that string fields in components (`Text2D`) survive Friflo serialization (relevant for M4 scenes)
- [x] Older M1 follow-ups still open: N4 propagation perf, text input, overlay allocations, first GitHub CI run (tracked in M15)

## M3: 3D ✅ (branch `m3-3d`, awaiting merge approval)
- [x] 3D rendering: `Camera3D`, primitive meshes, glTF/OBJ models, lit materials (ambient, directional and point lights, fog), 3D `Draw` debug shapes; 2D and 3D cameras coexist (client; D-019)
- [x] Yeti.Physics3D on BepuPhysics v2, mirroring the Physics2D API, plus `IsAwake`; verified on Linux (physics; D-020, which replaced Box3D/D-018 because of its glibc 2.43 requirement)
- [x] 3D physics sandbox sample: shared, client and server (tools)
- [x] One qa pass: 42 tests, Physics3D boundary checks, a Sandbox3D server smoke test in CI, review fixes (qa)

**M3 follow-ups (not blocking):**
- [ ] Human check: play Sandbox3D (orbit/pan/zoom, click to shoot, R to reset)
- [x] Shadows (the hook is in `Renderer3D.DrawView`/`lit.frag`), instancing, model animation, per-material model overrides (shadows and animation M9, materials M11; instancing in M16)
- [x] ConvexHull and Mesh colliders (Bepu supports both; they need a mesh asset handle) (M15)
- [x] 3D `Draw` commands should respect `Camera3D.LayerMask`; compute the frustum once per camera (M15)
- [x] Move point-light selection into a pure helper so it can be tested (M15)
- [x] Physics3D: a body sleeping on a static whose mask changes so they no longer collide reports End but stays asleep (wake the bodies overlapping it) (M15)
- [x] The Sandbox3D client spawns shots in `Update`; netcode samples must use fixed-step commands (M15)

## M4: Assets and scenes ✅ (branch `m4-assets-scenes`, awaiting merge approval)
- [x] `AssetServer`: async two-stage loading, refcounts and pins, events, Debug hot reload with dependencies, virtual `yeti:` paths; Tiled on it (core; D-021)
- [x] Client textures, fonts, models and meshes on it; missing-texture checker; hot reload of PNG and glTF (client)
- [x] Scenes and prefabs as JSON: asset references stored as paths, entity references remapped, unknown names skipped, `Spawn`/`SpawnAll` (core; D-022)
- [x] Samples: Platformer coin prefab and relative asset paths; Sandbox3D save (F5) / load (F9) and ball prefab (tools)
- [x] One qa pass: 66 tests, plus review fixes (self-referencing scenes, the asset-lifetime rule, `InvalidDataException`, tile texture leak, canonical mesh paths) (qa)

**M4 follow-ups (not blocking):**
- [ ] Human check: edit `player.png` or `tiles.png` while the Platformer runs (Debug) and watch it swap in; press F5/F9 in Sandbox3D
- [x] Save sprite clips by name in scenes, so `SpriteAnimator` can be saved (M15)
- [x] Arrays/lists in scene components (M11)
- [x] Hot reload watches `<bin>/assets`; add a dev-time Root override pointing at the source folder (M12: YetiEditor uses the source assets/)
- [x] A map that is released without being reloaded keeps its tile-texture references until shutdown (M15)

## M5: Networking ✅ (merged 2026-12-16)
- [x] Yeti.Net transport on LiteNetLib: handshake (game id, protocol, tick rate, message hash), messages, server-tick sync, events, latency and loss simulation (net; D-023)
- [x] Input commands, delta snapshot replication (NetId, owners, entity references, asset paths, parents, late join), client interpolation (net)
- [x] `deploy/`: Dockerfile, compose file, run scripts; `HeadlessRunner` handles SIGTERM (net, core)
- [x] Networked Bounce: a dedicated server, and clients that each steer a player ball (tools)
- [x] One qa pass: 66 networking tests including hostile clients, plus fixes (memory when a client never acks, reliable message size cap, pooled snapshots, monotonic ticks) (qa)

**M5 follow-ups (not blocking):**
- [ ] Human check: run `Bounce.Server` and two `Bounce.Client --connect localhost` clients; try `--latency 150 --loss 0.05`
- [x] Build and run the Docker image (the engine wasn't running during M5) (M14 CI docker job)
- [x] Client-side prediction and reconciliation for owned entities (right now the local ball reacts after a full round trip) (M10)
- [x] Bandwidth: quantize transforms and use per-field deltas (Bounce's 540 moving balls use about 265 KB/s per client) (M10)
- [x] A single replicated entity bigger than `MaxReliableMessageBytes` throws during snapshot send; it should be logged and skipped instead (M15)
- [x] Linux CI run of the networking tests (first run happens on merge) (M14)

## M5.5: Secure connections ✅ (merged 2026-12-16)
- [x] Connect tokens (the netcode.io pattern), validated before the server allocates anything: seal, expiry, server address, replay cache, lifetime cap, per-IP rate limit (net; D-024)
- [x] Every packet encrypted and authenticated (ChaCha20-Poly1305) with per-server HKDF keys and a replay window (net)
- [x] `NetServer.GetUser`; dev mode `None` (logged at Error); `ConnectTokenIssuer` (net)
- [x] Sample login service; Bounce `--key` / `--login` (tools)
- [x] One qa pass: 37 security tests plus a review that found a nonce-reuse blocker and a spoofed-kick bug, both fixed (qa)

**M5.5 follow-ups:**
- [x] A random salt from the server, mixed into the session keys at accept time, so a replay to a restarted server can't reuse keys and sequence numbers (D-024 known limit) (M15)
- [x] A LoginService HTTP test: deferred to the final testing milestone (M14: token logic tested without HTTP, D-051)
- [ ] Human check: run LoginService + `Bounce.Server --key env:YETI_NET_KEY` + `Bounce.Client --login http://localhost:5000 --user demo --password demo`

## M6: Editor ✅ (merged 2026-12-16)
- [x] Editor shell (ImGui docking), hierarchy (`Name`), reflection-driven inspector, add/remove components and tags, play/stop with an in-memory world snapshot, scene open/save (tools; D-025)
- [x] Editor cameras, click picking, 2D/3D move/rotate/scale gizmos with snapping, undo/redo, asset browser with drag-to-field (tools)
- [x] Review pass and fixes: entity-reference remapping, play guard, networked-app guard, asset refs in undo, gamepad capture, virtualised hierarchy (qa → tools)

**M6 follow-ups (not blocking):**
- [ ] Human check: F2 in Platformer and Sandbox3D; select, gizmo-drag, undo, Play/Stop, save and open a scene
- [x] Gizmo snapping in absolute values; mirrored-parent rotation; precise 3D picking (mesh triangles or physics raycast) (M8)
- [x] Rebuild physics bodies immediately on Stop (M8)
- [x] Flaky test `ServerTickTests.ServerTick_converges_and_never_goes_backwards`: CI runner stalls dropped simulated time; the test now measures only on-time frame windows (skips if the machine is too busy)

## M7: Game essentials ✅ (merged 2026-12-16)
- [x] Scene manager: async single and additive loads, fade transitions, `Persistent`, unload, events; waits for scene assets; editor Play/Stop aware (core; D-027/D-028)
- [x] Timers, tweens with easing, coroutines; save games with migration; settings (core)
- [x] Audio (`AudioPlayer`, sounds and music, buses, spatial sources, crossfade, silent fallback); window settings; VSync fallback cap (client)
- [x] Game UI (layout, widgets, focus navigation, scaling, capture), text input, `ScreenFade` (client)
- [x] Platformer as a complete game: menu, two levels, transitions, music and sound effects, pause and settings, save/continue (tools)
- [x] Review pass and fixes: editor text input, no-audio crash, Play/Stop vs scenes, save migration errors, UI navigation scoping (qa → owners)

**M7 follow-ups (not blocking):**
- [ ] Human check: play the Platformer end to end with sound; try the gamepad in menus
- [x] Measure text in UI layout (auto-sized labels) (M15)
- [x] Gamepad text entry (an on-screen keyboard) and an option to focus without showing the outline (M15)
- [x] Coroutines waiting on tweens (`Wait.ForTween`) (M15)
- [ ] Check your NVIDIA "Vertical sync" setting (the driver ignores vsync on the dev machine; Yeti now caps at the refresh rate)

## M8: Level editing ✅ (merged)
- [x] `SceneSettings` applied by the engine (gravity, clear colour, ambient light and fog, default camera), each value re-applied only when it changes (core, physics, client; D-029)
- [x] Grid with absolute snapping, prefab placement (surface hit in 3D), multi-select with box select and group gizmos, copy/paste through the clipboard, align/distribute (tools)
- [x] Scene Settings panel, UI layout editing (rect gizmo, anchor presets), hide HUD, mesh-triangle 3D picking, `App.WorldRestored` physics sync (tools, core, physics)
- [x] Review pass and fixes: multi-root undo references, paste lifetime, remapping references from outside the restored set, clipboard caps (qa → tools)

**M8 follow-ups (not blocking):**
- [ ] Human check: F2 in Sandbox3D (drag `ball.scene.json` in, box-select, Ctrl+C/V, Align) and in Platformer (select and resize a menu button, anchor presets)
- [x] A window-size flag for the samples, to try UI editing at a non-unit `ScaleWithScreen` scale (M15)
- [x] Moving UI elements inside a `UiStack` has no effect (the stack controls their position); show a hint (M15)
- [x] Physics2D: changing gravity doesn't wake sleeping Box2D bodies (M15)

## M9: Rendering and effects ✅ (merged)
- [x] Render targets and camera targets, per-camera post-processing (bloom, tone mapping, color grading, user shader effects), directional shadow maps with PCF (client; D-030)
- [x] 2D and 3D particle emitters, glTF skeletal animation with CPU skinning, crossfade and bone attachment (client; D-031)
- [x] Samples: Sandbox3D shadows, bloom, minimap, impact sparks, animated robot (F6/F7/F8); Platformer dust and coin bursts
- [x] Review pass and fixes (qa → client)

**M9 follow-ups (not blocking):**
- [ ] Human check: Sandbox3D F6 post-processing, F7 shadows, F8 robot clips (crossfade), shoot to see impact sparks; Platformer jump dust and coin bursts
- [x] GPU skinning in the lit shader (CPU skinning suits dozens of characters, not thousands) (moved to M16)
- [x] Cascaded shadow maps, point/spot light shadows, mesh instancing (moved to M16)
- [ ] Lit and fogged particles, animation events
- [ ] Render targets and `PostProcess.Effects` are not saved in scenes

## M10: Netcode ✅ (merged)
- [x] Client-side prediction and reconciliation (opt-in `Predicted`, game-chosen replay systems), quantized replication (opt-in `NetPrecision`), wire v4 (D-033)
- [x] Host mode (server + local client in one app, listen-server co-op), pluggable `INetTransport` (LiteNetLib default), per-client relevance / interest management, custom replication codecs (audit D-034, built D-035)
- [x] Review pass (3 important, 4 medium, all fixed)

## M11: Extensibility ✅ (merged; D-034)
- [x] Fonts: any codepoints/ranges (localization)
- [x] Custom shaders/materials for meshes (and a swappable lit shader); spot lights; configurable light limits
- [x] Public custom renderable kinds and per-camera render pass hooks
- [x] Physics joints (2D and 3D)
- [x] Opt-out of built-in plugins (audio, UI, particles, animation, scenes, timing, persistence)
- [x] Replaceable asset loaders and a pluggable file provider (packed assets); scene value converters, collections, stream save/load
- [x] `ISaveStorage` for saves (cloud, encryption, consoles)
- [x] Custom input sources (touch, virtual controls)
- [x] Public editor panel / inspector extension
- [x] Settings for hard-coded values: debug/editor keys, overlay visibility, gamepad count, MSAA samples, particle burst and total limits
- [x] Move editor self-check flags (`--editor-*test`) out of `src/`
- [x] Review pass (2 important, 8 medium, 8 nits, all fixed)

**M11 follow-ups (not blocking):**
- [ ] Human check: Sandbox3D (toon sphere, spot light, orbit ring, C spawns a chain), Platformer level 1 hinged plank, the editor Window menu
- [ ] Shadows for spot and point lights, and a shadow pass that honours custom vertex shaders
- [x] Joint debug drawing; raycasts that can include triggers (M15)
- [x] Removing editor extensions (needed for M12 hot reload) and a public host constructor (not needed: D-045 restart model)

## M12: Editor app and templates ✅ (merged; D-036, D-037, D-043..D-047)
Build order follows D-043 (borrow the best, fix pain points):
- [x] **Project hub:** `YetiEditor.exe` (Windows and Linux) with New project (**2D**, **3D** or **networked** template), Open and Recent; also available as `dotnet new yeti-2d/3d/net`
- [x] **Game project layout:** a gameplay library (`<Game>.Shared`) plus thin `.Client`/`.Server` runners and a `yeti.project.json`
- [x] **Fast iteration:** Ctrl+R builds the gameplay project and restarts the editor process (about 3.7 s), keeping world state; build errors show in the editor and stop the restart (D-045)
- [x] **Authored vs runtime entities:** only authored entities are saved. Entities created by code are marked and skipped.
- [x] **Scripts** (Stride-style, D-037): `Script` classes with `OnStart`, `OnUpdate`, `OnFixedUpdate`, `OnDestroy`, collision callbacks and coroutines. Their fields show in the inspector and are saved, and they survive reloads.
- [x] **Typed data assets** (Unreal/Unity-style): game-defined data types stored as JSON assets, edited in the inspector and referenced by handle
- [x] **Linked nested scenes** (Godot-style, D-043): an instance of a scene updates when its source changes. There are no per-instance overrides; "make local copy" unlinks one.
- [x] **Authoring:** a searchable add-component menu (engine and game components), material and shader assignment, post-process editing, asset preview
- [x] **Tilemap painting** in the editor (tile layers, a solid layer, object placement), with Tiled import kept
- [x] **Safe asset renames:** renaming or moving an asset in the asset browser rewrites references in scenes, prefabs and data assets
- [x] **Play mode:** "keep changes" on a selected entity or component when stopping
- [x] **Multiplayer play:** one click starts a headless server plus N clients from the editor
- [x] **Diff-friendly scenes:** stable entity ids, stable key order, one component per line
- [x] **Samples reworked to be editor-authored:** Platformer's player, goal, planks and torches become prefabs placed in scenes, proving the workflow
- [x] Review pass (4 important, 10 medium, 9 nits, all fixed)

**M12 follow-ups (not blocking):**
- [ ] Human check: YetiEditor New Project (2D/3D/net), Ctrl+R reload, Run Server + Clients, Platformer `--editor --open level1.scene.json` (move a coin, paint tiles, save)
- [x] Linux run of the EditorApp (child cleanup, private relaunch folder, DPI) (M14: unit tests on Linux and the xvfb editor job in CI)
- [x] Joint anchors relative to a prefab's placement, and a world-position or teleport helper for linked content (M15)
- [x] Editor Open clears the game's persistent roots (camera, UI) (M15)
- [x] Undo history and selection across Ctrl+R (M15)

## M13: Shipping ✅ (merged; D-048..D-050)
- [x] One-command publish of client and server builds per OS (`Yeti.Build`, `publish.ps1/.sh`, YetiEditor Game → Publish…), optional zip asset packs, a Docker server image (D-049)
- [x] DocFX site with the API reference and 10 guides (getting started, first 2D game, first 3D scene, ECS, scripts and data, scenes and prefabs, editor, multiplayer, extending, coming from Unity/Godot/Unreal) (D-048)
- [x] NuGet packages built as CI artifacts; publishing to a feed is deferred by the human (D-048)
- [x] Review pass (2 important, 5 medium, nits, all fixed), plus New Scene, Save as Prefab and game editor plugins in YetiEditor (D-050)

**M13 follow-ups (not blocking):**
- [ ] Human check: `samples\publish.cmd Platformer --pack-assets --zip`, run the exe from `dist/`; YetiEditor Game → Publish…
- [x] Docker image build and run (no Docker daemon on the dev machine) (M14 CI docker job)
- [x] The window close button (X) skips the unsaved and publish prompts (needs a client hook on `WindowShouldClose`) (M15)
- [x] Save as Prefab doesn't retarget outside references or keep sibling order (M15)
- [ ] macOS: signing, `.app` bundle, untested

## M14: Testing ✅ (merged; D-051, D-052)
- [x] 996 tests (from 440), 3 clean full runs; `Yeti.Testing` package; deterministic net harness; editor and EditorApp tests under xvfb in CI; publish e2e, Windows PS 5.1 and Docker CI jobs; GitHub Pages workflow; 13 bugs found and fixed
- The full test pass deferred since M5.5: coverage for every milestone, flaky-test fixes, a LoginService HTTP test, CI hardening
- Public headless test helpers for games (create an App, step frames, assert), used by the engine's own tests
- **M13 priorities:**
  1. **Package-mode end to end:** generate a game from the CI nupkgs, then publish it.
  2. **Run what was published:** the client smoke reads from the pack, the server ticks, and the Docker image builds, runs and stops cleanly in CI.
  3. **Windows PowerShell 5.1 script paths, and editor Publish:** cancel, running alongside a build or reload, bad output folders.
- **M12 priorities:**
  1. **Session reload round trip:** linked instances, Make Local, Save, script entity and asset fields.
  2. **Renames:** folders, case-only renames, conflicts, a failed move after a rewrite, references in data assets and script fields.
  3. **Links with undo and snapshots:** nested refresh, cycles through async loads.
  4. **Script lifecycle under structural change:** physics handlers deleting bodies, `DisableOnException`.
  5. **EditorApp supervision:** crashes with server and clients running, a killed supervisor, a failed build, relaunch handoff.
- **M11 priorities:**
  1. A joint whose body is destroyed, rebuilt or restored.
  2. End-to-end zip loading of every asset type, including corrupt entries.
  3. Layered hot reload, with overrides created, changed and deleted.
  4. Collections in scenes, undo and paste.
  5. Each opt-out flag on its own, which should throw a clear error.
- **M10 priorities.** None of these paths has tests yet:
  1. **Reconciliation:** mixed acked ticks in one frame, an entity activated partway through the history, history wrap, owner changes, several input types.
  2. **Quantized per-field deltas:** angle wrap, nested structs, strings, more than 64 fields, clamping, smallest-three edge cases.
  3. **Relevance:** leaving and re-entering with lost parts, an acked seq whose view was overwritten, parts that only contain despawns.
  4. **`MessageSeal` over `LoopbackNetwork`:** tampering, replay, reordering, gaps beyond the replay window, reconnecting.
  5. **Host mode:** disconnect then reconnect, `MaxClients` accounting, `LocallyOwned` tagging, local message order.

## M15: Polish ✅ (merged; D-053)
Open follow-ups from M1–M13, gathered (D-053):
- [x] **Core and runtime:**
  - transform propagation performance (N4)
  - the reparent snap through `CommandBuffer` and parent deletion
  - debug overlay text without per-frame allocations
  - sprite clips saved by name in scenes
  - releasing tile textures when a Tiled map is released
  - `Wait.ForTween`
  - script data-asset fields loaded synchronously on synchronous spawns
- [x] **Physics:**
  - wake sleeping bodies when 2D gravity or a 3D collision mask changes
  - static and kinematic children of physics-moved bodies no longer one step behind
  - ConvexHull and Mesh colliders (3D)
  - raycasts that can include triggers
  - joint debug drawing
  - joint anchors relative to a prefab's placement
- [x] **Networking:**
  - an oversized replicated entity is logged and skipped
  - a random server salt in the session keys (D-024 limit)
  - a connect timeout on `LoopbackNetwork`
- [x] **Rendering and UI:**
  - 3D `Draw` respects `Camera3D.LayerMask`, with the frustum computed once per camera
  - point-light selection as a pure, testable helper
  - tile layers honour entity rotation
  - text measured for auto-sized UI labels
  - a gamepad on-screen keyboard
  - a hint when moving elements inside a `UiStack`
- [x] **Editor:**
  - the window close button asks about unsaved changes and running publishes
  - Save as Prefab retargets outside references and keeps sibling order
  - Open keeps the game's persistent roots
  - undo history and selection survive Ctrl+R
  - a world-position and teleport helper for linked content
- [x] **Samples:**
  - Sandbox3D spawns shots through fixed-step commands
  - a window-size flag
- [x] Review pass (2 important, 6 medium, 5 nits, all fixed)

## M16: Rendering 2 ✅ (merged; D-054..D-056)
- [x] GPU skinning (300 robots: 3.6 ms vs 173 ms on CPU), instanced skinned crowds
- [x] Cascaded directional shadows, spot and point light shadows, shadow pass for custom vertex shaders
- [x] Mesh instancing (5,000 objects: 2.9 ms vs 33 ms)
- [x] Lit and fogged particles, animation events (clips and sprite frames)
- [x] Render targets and `PostProcess.Effects` saved in scenes
- [x] Review pass (1 important, 1 medium, 7 nits, all fixed)

## M17: Gameplay toolkit ✅ (merged; D-057..D-060, D-062)
- [x] **Character controllers:** kinematic 2D (Box2D) and 3D (Bepu) controllers with ground detection, slopes, steps, moving platforms, coyote/snap helpers, and collision callbacks
- [x] **Animation state machines:** a state machine data asset, blend trees (1D and 2D), transitions on parameters, triggers and exit times, layers with masks, IK basics (two-bone, look-at). Parameters live in a headless Core component, so shared gameplay can drive them.
- [x] **`Yeti.Navigation` (opt-in package):** DotRecast navmesh baking from colliders and meshes (editor bake and runtime), path queries, nav agents with steering and simple avoidance, off-mesh links; grid A* for 2D tile maps. Headless, so it works on servers.
- [x] **Editor:** a state machine editor panel, a navmesh bake button and debug view, character controller gizmos
- [x] **Samples:** Sandbox3D gets a controllable character (controller, state machine, IK look-at) and robots that walk to a clicked point; Platformer gets the 2D controller if it simplifies the sample
- [x] Docs, review pass and fixes (3 important, 6 medium, nits)
- [x] Thread-safety audit of all static and global state, plus a multi-App parallel stress test. The human asked for this after two races (the `SceneSchema` registration and the Box2D world table) showed up as flaky tests.

## M18: Outdoor worlds and action toolkit ✅ (merged; D-061..D-071)
Engine mechanisms and optional packages for big outdoor 3D games such as a third-person or top-down action RPG. Game rules and content (combat, quests, inventory, stats, NPC behaviour, specific plants) stay in game code (rule 10).

**Phase A: Outdoor world** (done: terrain, instances and world tracks merged and integrated; D-063, D-064, D-065)
- [x] **Heightfield terrain:** chunked rendering, collision as mesh-collider chunks, editor sculpting (raise, lower, smooth, flatten) and texture painting (splat layers), saved as an asset
- [x] **Dense-instance rendering:** a model LOD system (per-mesh LOD levels with distance and screen-size switching), billboard impostors for far objects, alpha-cutout materials (cutout shadows included). The deformation hook (`yetiDeform`) already covers wind.
- [x] **Scatter brush in the editor:** paint instances of any prefab or mesh onto surfaces, with density, random rotation and scale, slope and height rules, and erase. The result is stored as instanced data, not one entity per instance.
- [x] **World scale:**
  - a chunk streaming helper on top of linked scenes (load and unload by distance, async, with budgets)
  - distance culling per layer (occluders left out: out of scope, see the world-streaming guide)
  - guidance on float precision (no origin-shift helper: not cheap across physics, navigation and networking)
- [x] **Sky and atmosphere:** skybox or procedural sky, time-of-day support (sun direction, colours and fog driven by one value; the cycle itself is game policy), ambient occlusion (SSAO), and decals (projected textures)

**Phase B: Action toolkit (engine mechanisms)**
- [x] **Camera rigs:** a generic follow camera (offset, smoothing, collision pull-in, look-ahead) and an occluder fade/cutaway mechanism for top-down games (roofs, trees, walls between the camera and the target)
- [x] **Animation:** root motion (to transforms or a character controller), retargeting between humanoid rigs, a ragdoll builder from the skeleton and joints, and additive hit-reaction layers on top of M17 graphs
- [x] **Combat building blocks:**
  - hitbox and hurtbox components with overlap events
  - attack windows driven by animation events
  - hit-stop via time scale (already exists, so documented)
- [x] **Interaction helper:** the nearest interactable in range, plus a prompt hook
- [x] **UI:** world-space UI anchored to entities (nameplates, health bars, damage numbers), rich text (colours, inline icons), drag-and-drop grid widgets (inventory-style), and localization string tables
- [x] **VFX:** a ribbon and trail renderer, and mesh particles
- [x] **Audio:** ambience zones, reverb areas, and physics material tags (footstep surfaces)
- [x] **Frame profiler:** per-phase and per-system timings, GPU pass timings where possible, and an editor panel

**Phase C: Optional packages (opt-in, like `Yeti.Navigation`)**
- [x] **`Yeti.AI`:** a behaviour tree and utility AI runtime (tree assets, blackboard, an editor panel), plus perception queries (sight cones, hearing radius, line of sight)
- [x] **`Yeti.Dialogue`:** a dialogue graph data asset (lines, choices, conditions, events), a runner, and an editor panel. Writing and UI look stay with the game.

**Proof and docs**
- [x] **New `samples/Forest`:** a small vertical slice (not a game). Terrain with a scattered forest, a third-person and a top-down camera, a controllable character, one NPC with dialogue, one enemy with a simple behaviour tree, interaction, world-space health bars, day/night.
- [x] Guides: terrain and foliage, world streaming, cameras, combat building blocks, AI, dialogue. Review pass, then a PR merged only on green CI.

## M19: Render backend abstraction ✅ (merged 2026-12-19 via PR #8; D-073)
Groundwork for a modern GPU backend (SDL3 GPU over Vulkan, D3D12 and Metal) without forking the engine. Games see no API change and nothing looks different: today's raylib/OpenGL code moves behind interfaces and keeps working.

- [x] **Design spike:** the abstraction's shape (a GPU device layer shaped like modern APIs, plus platform services for window, input, audio and asset decoding), the package split, the shader strategy, and the test strategy. Reviewed and recorded as D-073 before code moves.
- [x] **Package split:** a backend-agnostic `Yeti.Client` (renderers, sprites, models, UI, particles) and `Yeti.Backend.Raylib` (today's code). A game picks its backend with `WindowConfig.Backend`; raylib stays the default.
- [x] **Renderer port:** every feature (2D, 3D lighting and shadows, instancing, skinning, LOD and impostors, terrain, scatter, particles, trails, decals, sky, SSAO, post-processing, render targets, GPU timers) draws through the abstraction.
- [x] **Editor:** `Yeti.Editor` and its ImGui renderer go through the same layer, so the editor runs on any backend.
- [x] **Proof:** a headless recording backend with command-stream snapshots; goldens identical to the pre-M19 baseline (apart from a documented 1-LSB driver flicker); Forest smoke flow; benches level with the baseline; docs and guides updated; `pr-reviewer` pass; merged on green CI.

## M20: SDL3 GPU backend ✅ (merged 2026-12-20 via PR #9; D-074)
`Yeti.Backend.Sdl3`: a second backend on the M19 contracts, using SDL3's window, input and GPU API over **Vulkan on Windows and Linux**. Games opt in with `WindowConfig.Backend`, and raylib stays the default until the new backend matches it.

- [x] **Design spike** (`docs/design/sdl3-backend.md`): pin the exact libraries and versions, and work out how the native binaries ship (Windows and Linux) and how shaders build (GLSL to SPIR-V at build time, user shaders at load). Map each D-073 convention (Y flip, depth range, bindings, `UByte4`, timestamps), and order the steps.
- [x] **Platform** (P1): SDL3 window, DPI, input, gamepads, clipboard and cursor behind `IPlatform`. Audio stays on raylib's raudio (D-074).
- [x] **GPU device** (G1): `Sdl3GpuDevice` implementing `IGpuDevice`: buffers, textures, samplers, pipelines, render passes, the transient ring as transfer buffers, readback, and a copy pass for load-time uploads.
- [x] **Shaders** (S1): GLSL to SPIR-V with glslang and SPIRV-Cross reflection, compiled at run time with a per-user cache, plus a checked-in, CI-verified seed of the engine's default programs (instead of a build step, D-074); GL's conventions kept, so `yeti_platform.glsl` is unchanged.
- [x] **Importers** (I1): glTF via SharpGLTF, OBJ in C#, images and fonts on raylib's CPU decoders, and C# ports of the default font and primitive meshes.
- [ ] **Proof** (E1, Q1):
  - [x] every sample runs on `--backend sdl3` (the samples' shared flag; `YetiEditor --backend sdl3` too)
  - [x] goldens compared with the raylib backend within a documented tolerance (the human accepted the result after the parity and Forest fixes): compared (`compare-shots --tolerance`, `capture-goldens.ps1 -Backend sdl3`); after the parity pass 12 of 14 scenes meet the rule on the RTX 4060 (2D identical); Forest's spawn and overview exceed the 8×8-block limit in a few blocks of foliage, from rasterization ties in the flipped framebuffer (see the guide's Known differences). Raylib stays the default
  - [x] the editor runs on SDL3 (IME area, cursors, clipboard through `IPlatform`)
  - [x] CI builds both backends, and a validation-layer run where available (the `sdl3-lavapipe` job)
  - [x] docs and guides updated ([Choosing a backend](guides/backends.md))
  - [x] review and a PR merged on green CI

## M21: Hardening, polish and shipping essentials ✅ (D-075; PR #10, merged 2026-12-20)
The human set this scope on 2026-12-19: finish hardening M20, fix the known rough edges, and add what any released game needs. Steps needing a new library start with a design spike that names the options for approval (AGENTS rule 8).

**M20 hardening**
- [x] The `sdl3-lavapipe` CI job is green on GitHub, with validation layers and no validation errors. Linux natives load, and the shader seed verifies on Linux.
- [x] Profile and close SDL3's overhead (Forest overview: 1.51 vs 1.19 ms on raylib). Suspects are the record-and-replay step, the back-buffer blit, and pipeline or descriptor churn.
- [ ] Write a human-check list for SDL3 (DPI at 100 % and 150 %, wheel, touch, fullscreen mouse delta, the editor on SDL3, gamepads) and record the results.

**Rough edges**
- [x] Forest startup no longer logs "fell behind": the first fixed steps get the first-frame exemption.
- [x] The save/load reload timing gap is closed: linked enemy prefabs spawning a frame after the load are now covered by "delete defeated".
- [x] A character controller can live inside a linked prefab.
- [x] Scatter supports distance fade.
- [x] `CreateEntity` is no longer capped at 5 components.
- [x] The F1 debug overlay is off by default.
- [x] Reverb zones affect only the sounds in them, not the whole mix.
- [x] Tileset Inspector edits bump `Revision`.
- [x] Fix the stale `TileMap2D` rotation doc and the unused `WorldStreamer` `log` parameter.
- [x] The GPU device collects destroyed objects while minimised.

**Shipping essentials**
- [x] **Settings and rebinding:** a runtime settings model and an optional default UI. It covers graphics (resolution, window mode, vsync, MSAA, quality tiers, backend), audio buses, and key and gamepad rebinding saved per player. It is mechanism, not policy: the game owns the look.
- [x] **Crash reporting:** unhandled-exception capture, a log ring buffer, system info and a minidump, written to a crash folder. Optional upload is left to the game. No new library.
- [x] **Compressed textures:** BC7/BC5 on desktop, chosen at publish time by `Yeti.Build`, plus texture streaming (mip residency by distance and budget). Library choice (e.g. Basis Universal, bc7enc) needs approval.
- [x] **FBX import:** library choice (e.g. ufbx, Assimp) needs approval.
- [x] **Steamworks:** an optional `Yeti.Steam` package (achievements, cloud saves, overlay, rich presence). Valve's SDK is proprietary, so it needs an explicit exception to rule 8.
- [x] **macOS (experimental):** Metal through SDL3, MSL from SPIRV-Cross, `.app` bundles and signing, and a CI build. A human check on a real Mac is still to do.
- [x] Review, then a PR merged on green CI (PR #10). The first macOS run needed fixes: ad-hoc signing strips existing signatures first, Arm64 maths tolerances, and the import tool restored at publish.

## M22: Advanced visuals ✅ (D-076; PR #11, merged 2026-12-20)
This is the AAA lighting and effects pass on the SDL3 backend, prioritised for a dense outdoor forest. A design spike first decides what the raylib/GL 3.3 backend gets: fallbacks, or basic visuals only.

1. [x] **Compute in the device layer:** compute passes, storage buffers and textures, indirect draws, recording-device validation, and the GL path if kept. Done in S1 (913ffde); GL reports no compute caps (D-076).
2. [x] **PBR materials:** metallic-roughness and normal maps, image-based lighting from the sky (irradiance and prefiltered specular), and reflection probes. Done in S2: PBR on both backends, octahedral IBL atlas, box probes, Showcase skeleton.
3. [x] **TAA:** jitter, motion vectors and history, which fixes foliage shimmer. Done in S4, with motion vectors (SDL3 only).
4. [x] **Volumetric fog and god rays**, using froxels in compute. Done in S8: `Lighting.VolumetricFog` (off by default), `FogVolume`, clustered lights scatter (SDL3).
5. [x] **GPU grass and foliage:** compute culling, indirect draws, wind, and interaction such as grass bending around the player. Done in S7: `FoliageLayer` (procedural ring placement), Hi-Z culling, wind, `FoliageInteractor`; CPU on GL.
6. [x] **Clustered lighting:** hundreds of lights. Done in S5: `Lighting.Clustered`, 16×9×24, 1,024 lights (SDL3; GL keeps 8 point lights).
7. [x] **GPU particles:** compute simulation, depth collision, and large counts. Done in S6: opt-in per emitter (`ParticleEmitter.Simulation`), CPU on GL.
8. [x] **Post-processing:** auto-exposure, a filmic tone map, GTAO, depth of field, screen-space reflections and better bloom. Done in S3 (exposure, AgX/ACES, GTAO, bloom, DoF) and S4 (SSR, SDL3 only).
9. [x] **Showcase sample** (approved 2026-12-20), built alongside items 1–8 so each feature lands with a scene that uses it:
   - a night-to-dawn valley whose time-of-day slider drives the PBR/IBL lighting and the sky
   - volumetric fog with light shafts through the trees
   - hundreds of thousands of grass blades and trees, placed and culled on the GPU
   - about a million compute particles: fireflies, embers and rain
   - hundreds of clustered lights, such as lanterns and campfire sparks
   - TAA and the post stack
   - an on-screen panel that toggles each feature and shows its GPU cost

   It doubles as the pitch demo and the deck's video. The design spike decides whether it also runs on raylib/GL, with fallbacks.
10. [x] Docs, goldens, review, then a PR merged on green CI (PR #11, `[look-change]`).

**Out of scope (M23):** hardware ray tracing, mesh shaders, bindless resources and variable-rate shading. SDL_gpu doesn't expose them.

## M23a: Renderer v2 on native Vulkan ✅ (D-077; PR #12, merged 2026-12-21)
Native Vulkan becomes the primary backend on Windows and Linux. It uses a device contract designed for modern Vulkan: bindless resources, a render graph, timeline sync and GPU timestamps. raylib/GL is frozen, and SDL3 is the portable path for macOS. Design: `docs/design/native-vulkan.md`.

0. [x] **Tech-debt cleanup:** dead code, deprecated shims and stale docs from earlier pivots.
1. [x] Design spike (D-077; Vortice.Vulkan and its VMA binding approved).
2. [x] **A1:** pins and the `Yeti.Backend.Vulkan` skeleton.
3. [x] **A2:** native device core (instance, device, VMA, queues, timeline semaphore, swapchain, timestamps).
4. [x] **A3:** the v1 shim at parity: goldens, self-test and validation on lavapipe.
5. [x] **A4:** contract v2, the render graph and the portable adapter.
6. [x] **A5:** bindless and shader interface v2.
7. [x] **A6:** the frame runs as one render graph on every backend (`FrameRecorder`); reverse-Z for v1 programs in v2 passes; heap-size settings; the native seed.
7b. [x] **A6b (chain switch):** on native, the whole chain (shadows, scene, post, the window) runs as upright graph passes: a top-row-first window that is part of the graph, reverse-Z for every v1 program (custom user shaders unchanged), `yetiDepth` and `YETI_V2_TARGET` in the shader platform layer, and the native seed covers all engine programs.
7c. [x] **A6c:** per-draw storage (a per-frame buffer carved from the frame ring, with its heap index and draw offset in push constants), and the mesh/lit path (instancing, skinned, IBL/probes, clustered lights, G-buffer outputs) and the shadow atlas on v2 programs. This closes the CPU gap from per-draw descriptor writes.
7d. [x] **A6d:** sky and IBL bake, terrain, 2D batch/text/UI and the post core on v2 programs; these features' SDL_gpu workarounds are deleted on the full tier.
8. [x] **A7:** meshoptimizer v1.3 is vendored and runs only at import. Meshlets go into the GLB (`YETI_meshlets` v1); meshes without them get meshlets built at load on native. The mesh-shader path does frustum and cone culling in the task shader and gives pixels identical to the classic path. `MeshletRendering` is opt-in (`Off` by default) because it measured slower on dense scenes without Hi-Z. Hi-Z occlusion and the compute + `drawIndexedIndirectCount` fallback move to M23b.
8b. [x] **A7b:** validation fixes (explicit layout on local arrays rewritten by `SpirvLayout.Fix`; per-attachment-count fragment modules; lavapipe's push-constant quirk; CI now catches the native backend's `Vulkan Validation:` messages), plus a performance investigation. Native is GPU-bound on the v2 twins' fragment cost (Forest about 16 % slower; on par with v2 off), so **native stays opt-in at M23a's merge** (the human's rule: flip only at parity; the default stays raylib).
9. [x] **A8:** docs, goldens (native re-baseline after the human looks), review, then a PR merged on green CI. Native Vulkan is available with `--backend vulkan`; the default backend stays as it is (raylib).

## M23b: Ray tracing and the rest of the migration ✅ (D-077; PR #13, merged 2026-12-22)
0a. [x] **B0a: v2 fragment path:** per-draw records as uniform blocks (set 2, 256-byte aligned; task, mesh and compute read them by address), combined image-sampler heap slots, texel-fetch shadow taps. Native now matches or beats SDL3 (Forest 1.55 vs 1.61 ms, 1080p 2.52 vs 2.73 ms; Showcase 11.84 vs 12.25 ms), so **native Vulkan is the default on Windows/Linux** (SDL3 below the baseline and on macOS; raylib on request).
0. [x] **B0: meshlet tuning:** two-pass Hi-Z occlusion per camera (no popping), a compute + `drawIndexedIndirectCount` fallback for GPUs without mesh shaders, a cofactor normal matrix on v2. Re-measured: 66 % of meshlets occluded in the Showcase meadow, but no scene clearly faster (meadow +0.4 ms, huts about -1 ms with overlapping ranges, Forest on par), so `MeshletRendering.Mode` **stays `Off`**. Debug runs keep load-time meshlets: import runs only at publish, and most measured meshes are generated in code.
1. [x] **B1:** acceleration structures in contract v2 and the graph. Per-mesh bottom levels are built within a per-frame triangle budget and compacted; the top level is refitted or rebuilt each frame from the render queue, with 64-byte instance records. The `RayTracing` resource is off by default. Ray queries reach the top level by its address in push constants, and there is a debug view. Measured: build 1.2–1.6 ms once at load, about 0.03 ms refit per frame, memory −60 % after compaction. Skinned meshes are excluded for now.
2. [x] **B2:** ray-query shadows (soft sun with blue noise and a 2×2 quad filter; point and spot lights as small spheres; faded occluders still cast), RT AO (replaces GTAO; history with cut reset), RT reflections (replace SSR; simplified hit shading), `RayTracing.Shadows/AmbientOcclusion/Reflections` (Off/Auto/On, by tier), the 16-bit index-buffer fix, Showcase `--rt` and toggles, the [Ray tracing guide](guides/ray-tracing.md). Costs and goldens in D-077's B2 addendum.
   - **Open look questions (the human):** RT AO misses grass (meadows brighter than GTAO; maybe combine with screen-space AO); AO blobs under culled or faded objects; scratchy alpha-tested tree shadows. **Proposals:** a depth prepass for a real shadow denoiser; skip sun cascades when every receiver traces.
3. [x] **B3a:** ray-traced GI, the mechanism: a camera-centred DDGI-style probe volume that scrolls in whole cells (`RayTracing.GlobalIllumination`, Off/Auto/On, Ultra in Auto), rays per probe per frame against the top level with simplified hit shading and multi-bounce feedback, octahedral irradiance and distance atlases with hysteresis, sampled by the lit and terrain shaders' `YETI_RT_GI` variant (trilinear, backface and Chebyshev weights) in place of the image-based diffuse ambient, Showcase `--rt gi` and toggle. Costs in D-077's B3a addendum.
3. [x] **B3b:** ray-traced GI, quality and cost: probe relocation and classification from fixed rays (a new probe-states pass), subset updates (`UpdatePeriod`, default 1), emission at probe-ray hits, a cheaper blend (no per-workgroup survey, no pow, off probes skipped); GI passes 1.07 → 0.43 ms, whole GI +0.95 ms GPU in the Showcase, no added flicker. Costs and the look in D-077's B3b addendum.
   - [ ] The human's look at the Showcase and Forest with GI (`m23b-b3b-gi`).
4. [x] **B4:** variable-rate shading: shading-rate images in contract v2 and on the native device (VRS caps, per-draw rates, a self-test), a per-camera rate image from contrast, motion, fog, the screen edges and a `ShadingRateSource` hook, the sky and particles at 2×2, off by default (Auto at Low and Medium); camera pass −0.73 ms in the Showcase. Details in D-077's B4 addendum.
5. [x] **B5:** the rest of the migration. The SDL_gpu workarounds go away on the native path, the v1 shim is removed, and GLSL 330 custom shaders are deprecated with a migration guide. Split by the survey in `docs/design/native-vulkan.md`, "B5 migration status":
   - [x] **B5a:** GPU and CPU foliage (culling kernels and the foliage programs), the Hi-Z kernels (foliage, SSR, meshlet occlusion), GPU particles (simulation, sort and draw; CPU particles and trails are already v2), volumetric fog, as v2 twins on the full tier; foliage draws from one instance buffer with `firstInstance`. Showcase GPU total 14.0 → 12.0 ms; goldens within tolerance. Details in D-077's B5a addendum.
   - [x] **B5b:** light clusters, decals, impostors (and the impostor levels of scatter, LOD and foliage), the editor's ImGui and asset-preview programs, as v2 twins on the full tier. Afterwards only user GLSL 330 shaders use the shim (`YETI_DEBUG_SHIM_USERS=1` logs them). Native goldens identical but for known noise. Details in D-077's B5b addendum.
   - [x] **B5c:** user GLSL 330 shaders through a compatibility prelude, their deprecation and migration guide, then the shim's deletion (and the infinite far plane).
     - [x] **B5c part 1:** user shaders (screen, surface, own vertex, shadow and skinned variants) draw through v2 twins on the full tier: GLSL 330 through a compatibility rewrite, and shader interface v2 for users (`#version 460`, `YETI_UNIFORM`, `YETI_TEXTURE`, `yetiClip`) compiled directly; GLSL 330 deprecated (a warning once per file), with `docs/guides/shader-migration.md`. Bit-exact against the shim on the device tests. Details in D-077's B5c addendum.
     - [x] **B5c part 2:** the shim's v1 drawing path deleted (v1 programs compile for their reflection only; a v1 draw on native is skipped and reported), the `YETI_DEBUG_NO_V2*` switches and `YETI_DEBUG_SHIM_USERS` removed, the native self-test's v1 sections on v2 twins, and the device tests' v1 references drawn on SDL3's device (bit for bit). Untranslatable user shaders fail on native naming the migration guide. Native goldens unchanged. Details in D-077's B5c part-2 addendum.
     - [x] **B5c part 3:** the infinite far plane: perspective cameras on the native full tier draw with an infinite-far projection (depth stores near / distance, nothing clipped beyond `Camera3D.Far`, which stays the draw distance for culling, cascades, clusters and fog). Every depth consumer decodes through the projection as drawn; depth unprojections clamp w for the sky. SDL3 and raylib unchanged (SDL3 seed byte-identical). Details in D-077's B5c part-3 addendum.
6. [x] **B6:** Showcase: each feature toggles live and shows its GPU time. `GpuPassTimings` and `FrameTimeProbe`'s GPU-time mode (D9); the panel shows each feature's GPU time beside its toggle (both numbers against a fallback; "in camera pass" where the cost can't be timed by pass) and the GPU frame; meshlets now switch live (`MeshletRendering.BuildWhileOff`), and a GPU/CPU particles toggle. The design row's pitch-deck update is skipped: no deck exists in the repo. Details in D-077's B6 addendum.
7. [ ] **B7:** docs, review, then a PR merged on green CI. Human check on the RTX 4060. **Before the PR:** the Forest woods with GI look too dark and muddy (the robot loses its form; `yeti-goldens/m23b-b3b-gi/forest-woods-*`). Check the probes' sky term and how much the solid trees block before the human look. **Done (B7a, D-077 addendum):** the darkening is physically right (the probes match the IBL in the open within 3 % and a brute-force reference under the trees; the alpha-tested canopy blocks the sky); fixed a leak from probes under the terrain and the sky blurred twice, and added `SpecularOcclusion` against the grey sheen, so the woods get darker, not lighter (`yeti-goldens/m23b-b7a-gi`); white terrain in the ray-tracing scene is a follow-up.

## M24: Foliage, characters and a playable forest hunt ✅ (D-078; PR #14, merged 2026-12-22; its macOS CI job never got a runner)
Close the technical gap to an AAA forest shot (the human's reference: a sunlit forest with ferns, light shafts and a hunter with a bow), then prove it with a short playable demo. Most of the look is content and art direction; these are the engine pieces that are actually missing. Native Vulkan first; each falls back quietly elsewhere (D-077).
- [x] **Foliage shading (c73188c):** leaf and grass translucency (sun through thin leaves, two-sided lighting with a thickness term); alpha-to-coverage and distance-aware blade width so cut-out foliage stops shimmering; specular occlusion on foliage.
- [x] **Wind (0dc8a0d, native only):** hierarchical wind (trunk sway, branch bend, leaf flutter) from vertex colours or baked pivots, with gusts; the grass keeps its interaction.
- [x] **Contact shadows (b3cbcda, native only, off by default):** short screen-space shadow rays for the sun where neither cascades nor ray tracing resolve small contacts.
- [x] **Temporal upscaling (a169c05, native size by default):** Yeti's own TAAU (the human, 2026-12-22, D-078) as a render-resolution option on SDL3 and native, built on TAA's jitter, motion vectors and history; FSR and DLSS stay out (rule 8).
- [x] **Texture streaming (cfa06c5, native only, off by default):** mip streaming within a GPU memory budget, so large sets of high-detail textures fit.
- [x] **The demo replaces the Showcase sample (the human, 2026-12-21; working title "Wildwood"):** a short (2–5 minute), playable, third-person forest hunt in that style, fully original (no characters, creatures, names or art from an existing game). A hunter with a bow tracks a creature through a dense, set-dressed sunlit forest (ferns, old trees, light shafts, a clearing), takes it down, and the scene ends. Built the studio way (levels and tuning in the editor, see the Forest rework), with CC0 scanned assets (Poly Haven, ambientCG, Quaternius characters and animations) credited, at most 150 MB with 2k textures (the human, 2026-12-22, D-078). It becomes the pitch video. The Showcase's test-bench tools carry over into the demo as a developer panel (F1): the per-feature toggles, the A/B and GPU-time measurements, `--rt`/`--meshlets` and the fixed golden shots (re-shot in the new scene, re-baselined once with the human's look). Order: after M23b (the human, 2026-12-21).
- [x] **Wildwood with ray tracing on (0cce173):** the black patches are fixed. Open: thin branch shadows nearly disappear with ray-traced shadows.
- [ ] **A panorama sky ignores the time of day,** so Wildwood at night keeps a bright sky unless the look overrides it.
- [x] Docs, goldens for the demo's fixed shots, a review, and a PR merged on green CI with the human's look.

## Editor restyle: Graphite ✅ (D-079; PR #15, merged 2026-12-22, with the docs and code passes)
- [x] One theme, Inter, a regrouped toolbar, icons in the hierarchy, a sectioned inspector, asset tiles (0b07e97).
- [x] The human tried it and liked it.
- [ ] Rough edges: letter spacing at 100 %, labels and help text that overflow in the animation graph.
- [ ] Asset thumbnails.
- Avalonia is on hold (the human, 2026-12-22).

## M25: Build it in the editor (approved by the human, 2026-12-22; D-080)
A developer should be able to build most of a game by configuring it in the editor, with little code and no hard maths, and override any part in code. In progress on `m25-editor`. Evidence: Forest writes about 200 lines for player movement and 170 for its camera.
- [x] **1. Settings that stick (b9c8556..8dd1e6d):** lighting, wind, post effects and quality saved with the scene (today the Lighting panel's edits are lost on restart). Ranges, units and tooltips on component and script fields (today three fields have a range, hard-coded in `FieldEditor.DegreeFields`). Edit several selected objects at once.
- [x] **2. Reusable pieces (4fa0cd1..3dd65dc; left out: adding, deleting or moving a prefab's child objects per instance, and undo for material edits):** material assets shared by many objects; per-instance overrides on linked prefabs, with revert and apply to the prefab.
- [x] **Editor fixes from the human's first real use (4a4fc1c..321d88c):** dragging an asset onto a field (pressing on it switches the inspector away); "Import..." wherever an asset or script is chosen, copying the file into the project; "Create script..." in Add Script, writing a starter file into `Scripts/` and attaching it.
- [x] **Models straight into a scene (the human hit this, 2026-12-22):** drag a `.glb` from Assets into the 3D view to place it, as prefabs do; drop files from Windows Explorer onto Assets to copy them into the project. Today it takes an empty entity, a `ModelRenderer` and a drag onto its field.
- [x] **3a (df88d90..1c7372c). Packages panel (the human, 2026-12-22):** add, set up and remove Yeti's optional packages from the editor (physics, navigation, AI, dialogue, networking, Tiled, `Yeti.Gameplay`). Adding one references it in the right projects, registers its plugin and reloads; its settings are a form saved with the project. Today that takes a `YetiReference` line and an `AddPlugin` call. A game that adds plugins in code keeps working, and code wins over the panel.
- [x] **3b (952dd9e..c208a67). Ready-made behaviours,** in a new optional package, `Yeti.Gameplay` (rule 10: Core stays neutral): player mover, follow camera, health and damage, pickups, doors, spawners, patrol and chase. An input panel for actions and bindings, saved as an asset.
- **New order (the human, 2026-12-22): the Forest guide comes first.** Steps 6 and 7 are done together, chapter by chapter: write how to build the chapter in the editor, build Forest that way, then hand the chapter to the human to try. Steps 4 and 5 are no longer steps of their own: build event lists, paths or anything else only when a chapter needs it and a short script would be worse. Some scripts are fine.
  1. ✅ The world: terrain, trees and rocks, sky, light, fog (72e3737; the human tries it next).
  2. ✅ The player: model, movement, camera, animations.
  - Gaps left: enemies fall with an animation, not as ragdolls; surfaces are numbers, not names; animation events have no timeline to edit them; the navigation map is baked at each Play.
  3. ✅ The camp (d4b5ec0): hut, campfire, sounds, day and night.
  4. ✅ Enemies: patrol, chase, fight, health.
  5. ✅ The quest (c881d18): R-7, dialogue, the golden gear.
  6. ✅ Menus, HUD and saving.
  7. ✅ Override it in code, and publish.
  - Left: the dialogue box covers part of the health bar and item slots; patrol routes draw over menus in the edit view; the navmesh is baked again on New Game and Continue unless baked in the panel.
  - **Open, the human decides:** when the guide's game (409 lines of C#) replaces the old Forest sample (3,682). Only the old one has the 13-step smoke flow, ragdolls and foot IK, German, the top-down switch, an inventory screen and the golden and bench flags.
- [ ] Loose ends of 3b: state components such as `DoorState` show in Add Component; the new components have generic icons.
- [ ] **4. Event lists:** "when this happens, do that" on an object (triggers, UI, health, pickups), picked from menus; scripts can add their own events and actions. No node-graph visual scripting.
- [ ] **5. Paths and curves** drawn in the viewport and the inspector: patrol routes, doors and platforms, fades.
- [ ] **6. The proof: Forest, rebuilt mostly without code (the human, 2026-12-22).** The Forest sample becomes the demo project for this milestone instead of a new sample. Its level, player, camera, enemies, combat, pickups, quest, dialogue, menus, HUD, day cycle, look and saves are configured in the editor with the tools above. Code stays only where a real game would want it, each piece small and explained. Whatever else forces code is the next gap to close.
  - Its art made in code (trees, rocks, hut) becomes asset files; the level generator goes.
  - Its existing 13-step playthrough (`--smoke-flow`) must still pass, finding things by component instead of by coordinates.
  - The headless server and co-op keep working.
  - Record its lines of game code before and after (today about 3,700 with tests' tools).
- [ ] **7. The guide: "Build Forest, step by step" (the human, 2026-12-22):** from the empty `yeti-3d` template to the finished game, in chapters that each end with something playable, with pictures and a downloadable starting point per chapter. It ends with "now override it in code": change a value from a script, replace the jump, and swap a behaviour for your own.

## M26: Vulkan only (the human's idea, 2026-12-22; after M25)
One renderer instead of three, for less code and simpler checks. Until then, M25 builds rendering features for native Vulkan and does no extra work for the other backends.
- [ ] **1. Sound on SDL3:** raylib is the only thing that plays sound today (`RaylibAudio`). Replace it first: mixing, 3D sound, reverb and send buses, streaming, and the current file formats. A decoder library needs the human's approval (rule 8).
- [ ] **2. Remove raylib:** the backend, its importers and tests, the OpenGL paths in the client, and GLSL 330 user shaders with their translator. `yeti-import` uses it too.
- [ ] **3. Remove SDL3's drawing (to confirm with the human):** SDL3 stays for windows, input and sound. This ends experimental macOS support and PCs below native Vulkan's baseline, so a game needs a clear message when Vulkan 1.3 is missing. MoltenVK might bring macOS back later; untested.
- [ ] **Leftovers the code pass found (2026-12-22), to remove here:** the old single-shadow-map uniforms, C# copies of shader maths that only their own tests use, and render-graph features nothing uses (transient `CreateBuffer`, `DepthReadOnly`, `IndependentDispatches`).
- [ ] **4. Simplify what the fallbacks needed:** portable tiers, second shader seeds, per-backend goldens and CI jobs, and the backend guides.

## M27: Ready to ship (queued by the human, 2026-12-22)
- [ ] **Game icon** for the executable and window, set in the project settings.
- [ ] **Licence notices:** publishing collects the licence text of every library and asset pack the game uses. Box2D.NET, DotRecast and ImGui.NET name no licence in their packages: confirm each at its source. (Yeti itself is MIT, the human, 2026-12-22; `LICENSE` is in the repository.)
- [ ] **Steam moves out of the engine (the human, 2026-12-22):** `Yeti.Steam` and its publish step (`YetiSteamSdk` in Yeti.Build) become a separate add-on that a developer installs. It is the first package built only on the public extension points, so it proves them. The engine keeps the store-neutral parts: `IAchievements`, `IRichPresence` and `ISaveStorage`. Testing against the real client and the SteamPipe upload script belong to the add-on. Until it moves, `Yeti.Steam` stays as it is, with no new work and no place in the editor.
- [ ] **Publish hooks for add-ons:** a package can add files and steps to a publish, which the Steam add-on needs.
- [ ] **Controller button pictures** that follow the player's device, and a pass at Steam Deck size (a human check on a real Deck).
- [ ] **Third-party packages in the Packages panel:** search NuGet for packages that declare Yeti support, showing author, licence, version and compatibility. Installing one runs its code, so it needs explicit consent. Also: publish Yeti's own packages, which this depends on.
- [ ] **Guide:** "Ship your game" (store-neutral). The Steam steps go in the add-on's own docs.
- Not planned: lobbies and Workshop, until a game needs them.

## Human testing
- 2026-12-18: the human did a manual pass after M16 and reported that everything looked good. The per-milestone "Human check" items above stay open until each one has been tried.

## M24 follow-ups
- [ ] **Steam stats are lost when a send fails:** `SteamStats.Flush` clears its pending changes even when `StoreStats()` returns false. Fix before Steam moves out.
- [ ] **JPG, TGA and HDR images:** the texture loader, asset browser and placement accept files Yeti can't decode. Add JPG support in M25 (most free textures use it) and refuse the rest clearly.
- [ ] **A flaky allocation test:** `Raising_events_allocates_nothing_with_or_without_scripts` (Physics2D) failed once with 1,120 bytes.
- [x] **glTF interpolation is kept per bone, not per channel:** a bone with a LINEAR rotation and a STEP scale plays its rotation as STEP.
- [x] **`Renderer3D`'s draw sorts box their struct comparers** (`Span.Sort`), a small allocation per frame.

## M23b follow-ups
- [ ] **Rare crash on exit (NVIDIA):** about 2 in 80 sample runs on 2026-12-22 ended with an access violation in `nvoglv64.dll_unloaded` (NVIDIA's GL/Vulkan driver), after the frame and screenshot were done. Both crashes were in Sandbox3D, at the same offset. A driver thread outlives the driver DLL.
  - **Likely cause, fixed (M23b review, D-077 "M23b review fixes"):** the default backend's probe destroyed its Vulkan instance before the device created its own, so the driver was unloaded and loaded again. The probe now hands its instance over.
  - **Unconfirmed:** 0 of 40 default-backend exits crashed before the fix and 0 of 40 after, which is too few to tell at about 2 %.
  - **If it recurs:** pin the driver module until the process exits.
- [ ] **SDL3 shader validation error from before M23b:** `particles_prefix.comp`'s `shared uint sums[256]` hits `VUID-StandaloneSpirv-None-10684` on SDL3. `SpirvLayout.Fix` runs only on the native compile path, not on the SDL3 seed.
- [ ] **GI look under canopy:** the Forest woods are darker with GI because the trees block about half the sky (D-077 B7a). Needs scene tuning, e.g. auto-exposure or a character fill light. The terrain is white to probe rays (needs per-layer average colours).
- [ ] **D32F camera depth:** reverse-Z with the infinite far plane gains no precision while depth stays 24-bit (D-077 B5c part 3).
- [x] **SPIRV-Cross crash (CI, 2026-12-22):** Vortice's string helper read past the end of a name and crashed at an unmapped page. Yeti now reads those names itself (`SpirvReflector.Text`), with a guard-page test. Vortice's last-error string, used only when a shader already failed, still has the problem.

## M22 follow-ups
- [ ] **Grass shimmer:** thin blades alias in motion, and TAA only partly resolves them (found in the Showcase tour recording, 2026-12-20).
  - **GTAO part fixed (2026-12-21):** most of the flicker on a still camera was the occlusion, which was recomputed after TAA from each frame's jittered depth. It is now averaged over `AmbientOcclusion.TemporalFrames` (default 8) along the motion vectors (D-076 GTAO flicker addendum). In the Showcase's dawn meadow, the pixels changing by more than 20 luma between still frames went from 3.15 % to 0.09 %.
  - **Remaining:** the blades' own geometric aliasing in motion (not re-checked in the tour). Fade blades to coverage with distance (alpha-to-coverage or blade-width LOD), and give TAA a stronger history for foliage.
- [ ] **Intel iGPU on OpenGL (found 2026-12-21):** with raylib on Intel UHD (Raptor Lake, driver 31.0.101.5187) every 3D scene is black (2D is fine), and the GL render-graph self-test's timestamps arrive too late. Not caused by M23b (B1's code too). Windows picked the iGPU for GL after a restart; the B2 checks used a temporary per-app GPU preference.
- [x] **Showcase `--record DIR`:** saves the tour as a frame sequence for the pitch video.

## Later
- [ ] **A download instead of a clone (on the back burner, the human, 2026-12-22):** versioned zips of YetiEditor for Windows and Linux on GitHub Releases, with the engine packages inside, samples separate, and an update notice in the hub. For now, people clone the repository and run it.
- [ ] **Character shading (parked by the human, 2026-12-22):** hair, skin scattering, eyes and cloth, until there is a realistic character to use it on. The unfinished work is on the local branch `parked/character-shading`, based on f075f5f.

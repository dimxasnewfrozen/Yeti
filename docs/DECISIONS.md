# Decisions

Every settled choice about Yeti's design, and why. The newest is at the bottom. An entry isn't rewritten when a choice changes: a new entry supersedes it, and the old one says so. What's planned is in the [Roadmap](ROADMAP.md).

**Replaced decisions**, for readers who jump in:

| Decision | Replaced by |
|---|---|
| D-005: ImGui drawn through rlImGui-cs | D-073: Yeti's own ImGui renderer |
| D-018: Box3D for 3D physics | D-020: BepuPhysics v2 |
| D-031: a skinned mesh copy per entity | D-056: GPU skinning |
| D-032: no pathfinding | D-060: the navigation package |
| D-036: reload into a collectible load context | D-045: restart the editor process |
| D-043: no overrides on linked scenes | D-083: overrides per instance |
| D-043: no marketplace | D-086: an ecosystem as a long-term goal |
| D-075: experimental macOS support | D-088: not supported |
| D-073 to D-076: raylib, then SDL3, as the default renderer | D-077: native Vulkan |

## D-001: C# / .NET 10 LTS with standard open-source libraries (2026-12-16)
The maintainer chose C# with raylib over a C++ engine. Stack: Raylib-cs, System.Numerics, Microsoft.Extensions.Logging.

## D-002: Friflo.Engine.ECS for the ECS (2026-12-16)
The maintainer chose Friflo over Arch or a custom ECS, because it has a built-in hierarchy, serialization and systems. Yeti builds on Friflo's systems and queries rather than wrapping them.

## D-003: The engine ships as importable NuGet packages (2026-12-16)
The engine is a library: the game owns `Main`, and both engine features and games use `IPlugin`. Packages: Yeti.Core, Yeti.Client, Yeti.Editor (plus planned physics and net packages). Distribution is private to start.

## D-004: Windows + Linux, with dedicated headless servers (2026-12-16)
Because of the server requirement, `Yeti.Core` (and physics, net and game `*.Shared` projects) must never depend on raylib. Servers use `HeadlessRunner`.

## D-005: Raylib-cs 8.1 with rlImGui-cs 3.2 (2026-12-16)
rlImGui-cs declares a dependency on Raylib-cs 7.0.1. Running it on 8.1 was verified by a client smoke run with the overlay rendering. If an incompatibility shows up, fall back to Raylib-cs 7.0.2. (M1 note: Raylib-cs 8.1.0 bundles raylib **6.0**. Its `GetGamepadAxisMovement` applies no deadzone of its own; raylib 5.0 did. Recheck this whenever the Raylib-cs version changes.)
*Superseded (rlImGui-cs) by D-073's S10 addendum: the editor draws ImGui with Yeti's own renderer, and rlImGui-cs was removed.*

## D-006: Agent team (2026-12-16)
The work is done by an orchestrator, which runs as the main session, plus six specialists: core, client, physics, netcode, tools and qa. Their ownership is set in AGENTS.md. Agents running in parallel each use a git worktree. Milestone branches merge to `main` only after the maintainer approves.

## D-007: Yeti's own transform components; interpolation is opt-in (2026-12-16, M1)
Yeti uses `Transform2D` (y-down, radians) and `Transform3D`, not Friflo's built-in `Position`/`Rotation`/`Scale3`. `WorldMatrix` is the current state, for simulation. `RenderMatrix` is interpolated, for drawing. Interpolation is turned on per entity by `PreviousTransform*` (`EnableInterpolation()`). Draw order (z) belongs to render components, not transforms. `WorldMatrix`/`RenderMatrix` exist only on entities that have a transform: the plugin adds them and removes them.

## D-008: Built-in plugins are registered in `App`'s constructor (2026-12-16, M1)
`TransformPlugin` is registered first, then `InputPlugin`. Their systems therefore run before any game system in each phase: transform snapshot, then input latch, at the start of FixedUpdate; propagation first in PostUpdate.

## D-009: Pause and time scale semantics (2026-12-16, M1)
Pause stops fixed steps, including the remaining steps of the current frame, freezes the accumulator and `FixedAlpha`, and keeps the variable phases running with `Delta = 0`. `StepOnce()` runs one step while paused.

## D-010: Input edges for fixed steps (2026-12-16, M1)
Fixed systems read `WasPressedFixed`/`WasReleasedFixed`. These hold an edge until the next fixed step and are dropped if the game is paused at the start of the frame and no step runs. So a key pressed in a pause menu never reaches gameplay. Raw devices are read only in variable phases.

## D-011: BenchmarkDotNet for performance tracking (2026-12-16, M1)
BenchmarkDotNet is a dev-only tool, MIT-licensed. Benchmarks are in `benchmarks/` and don't run in CI. `tools/check-headless.ps1` runs in CI and fails if a server-side project pulls in raylib, ImGui or the client or editor packages.

## D-012: Yeti is an SDK; third-party libraries are hidden (2026-12-16)
The maintainer decided this after M1. Game code uses only `Yeti.*` APIs, plus System.Numerics and the BCL. No public Yeti signature may expose a raylib, ImGui, Box2D, Bepu, LiteNetLib or DotTiled type. Engine packages reference those libraries with `PrivateAssets="compile"`: the native and runtime assets still reach games, but their types don't compile in game code.

## D-013: Yeti's ECS is a facade over Friflo (2026-12-16)
The maintainer chose this. Games write `Yeti.IComponent`, `Yeti.World`, `Yeti.Entity` and Yeti system and query types. Friflo stays the storage engine underneath. `Yeti.IComponent` derives from Friflo's interface, so the assembly is still a transitive reference, but Friflo names never appear in game code, docs or public signatures. The wrappers must be zero-cost. Engine packages reach Friflo internally through `InternalsVisibleTo`.

## D-014: Engine render systems run after game systems (2026-12-16, M2)
`ClientPlugin` appends the camera pass as the last `Render` system, and the `Draw.Screen` replay as the last `RenderUI` system, both at startup. Editor overlays append after those. At the end of the frame: flush, then any queued screenshot, then present.

## D-015: Box2D's internal per-step allocations are accepted (2026-12-16, M2)
Yeti's physics sync allocates nothing. Box2D.NET's `b2World_Step` allocates about 0.3–1.4 KB per step while bodies are awake, and about 0 once they sleep. This is accepted and documented, and we'll recheck it on Box2D.NET upgrades. The resource is named `PhysicsWorld2D`, because a class named `Physics2D` inside the `Yeti.Physics2D` namespace is ambiguous.

## D-016: Yeti.Client references Yeti.Tiled (2026-12-16, M2)
Tile layers render automatically once `TiledPlugin` is added and a map is spawned. Yeti.Tiled stays headless, and servers never reference Yeti.Client, so the headless guarantee still holds. Each tile layer is one sort item: put foreground layers on a higher `DrawOrder` layer.

## D-017: Recursive delete and system ordering (2026-12-16, M2 review)
- `Entity.Delete()` keeps its current behaviour: children are detached and become roots. `Entity.DeleteTree()` and `CommandBuffer.DeleteTree(id)` delete the entity and all its descendants.
- `App.AddSystem(phase, system, order = SystemOrder.Default)` takes an optional order. Systems are sorted stably by order, then by the order they were added. The named anchors are:
  - `SystemOrder.Engine` (built-ins: transform snapshot, input)
  - `SystemOrder.BeforePhysics`
  - `SystemOrder.Physics` (the physics step)
  - `SystemOrder.Default` (games; runs after physics, so collision events are visible)
  - `SystemOrder.Late`
  - `SystemOrder.Final` (engine render, UI and overlay systems, appended at startup so they always run last)

  Plugins insert their resources in `Build`. A game system can therefore take them through its constructor, whatever order the plugins were added in.

## D-018: Box3D for 3D physics, replacing the BepuPhysics plan (2026-12-16)
The maintainer chose Box3D: Erin Catto's 3D engine, a fork of Box2D (MIT, C17), through the `Box3D` NuGet bindings by Happypig375. Those target net10.0, track upstream closely, and ship natives for win/linux/osx on x64 and arm64. Concepts and API style match Box2D, which Yeti.Physics2D already uses.
- **Risk:** Box3D is young (0.1.x) and its API may churn. It is hidden behind `Yeti.Physics3D` (`PrivateAssets="compile"`), so a later swap doesn't affect games.
- **Native library:** unlike Box2D.NET it isn't pure C#. The Linux server container must have the linux-x64 native (shipped in the package's runtimes folder).
- **3D conventions:** right-handed, **y-up**, meters. Gravity (0, -9.81, 0). A camera looks down its local -Z.
*Superseded by D-020 (BepuPhysics v2); the 3D conventions still apply.*

## D-019: 3D rendering conventions (2026-12-16, M3)
- 3D cameras use Yeti's own OpenGL-style view and projection matrices, overriding raylib's, so that picking (`ScreenRay`, `WorldToScreen`) matches what's drawn exactly.
- 2D and 3D cameras sort together by `Order`.
- Primitive meshes are centered on the origin. `OrthoSize` is the full visible height.
- Record `Draw` world and 3D commands in `Update`; `RenderUI` is too late for them.
- Box3D's Debug builds load the asserting native library (`box3dd`). *Superseded by D-020: Box3D is gone, so this no longer applies.*

## D-020: BepuPhysics v2 for 3D physics, superseding D-018 (2026-12-16, M3)
Box3D's Linux native needs glibc 2.43, newer than the standard .NET Linux images, Ubuntu 24.04 and the CI runners, so it breaks D-004 (Linux servers). The maintainer chose **BepuPhysics v2** (`2.5.0-beta.33`, Apache-2.0), following Stride's pattern.
- It's pure C# with no native libraries, so it runs anywhere .NET runs, uses SIMD, and keeps its own pools, so the GC sees nothing per step.
- The public `Yeti.Physics3D` API stays as built on Box3D. Only the internals are rewritten.
- The 3D conventions from D-018 still apply: right-handed, y-up, meters, gravity (0, -9.81, 0).
- Bepu has no built-in triggers or contact events, so Yeti builds them from narrow-phase callbacks.
- **Restitution** is approximated with an underdamped contact spring, so bounces run a little high.
- **Contact Begin/End** use hysteresis: a pair begins within 5 mm and ends past 50 mm. Events arrive one step after the impact.
- **Verified on Linux:** the Sandbox3D server ran under Ubuntu 22.04 (glibc 2.35).

## D-021: Assets: typed handles over one AssetServer (2026-12-16, M4)
- Games keep using typed handle structs per asset kind (`Texture`, `Font`, `Model`, `Mesh`, `TileMapHandle`). There is no generic `Handle<T>`.
- All of them go through Core's `AssetServer`: paths relative to the asset root, a two-stage loader (decode on a worker, then finish on the main thread for GPU uploads), load states, refcounts and pins, a per-frame event span, and Debug hot reload. The asset swaps in under the same id, and dependencies are tracked.
- **Lifetime:** `Load` and `LoadNow` each add a reference. Ids are never reused. `Dispose` doesn't unload assets.
- **Scenes:** handles implement `IAssetHandle<TSelf>`, so scenes save them as paths. Procedural built-ins use virtual `yeti:` paths, e.g. `yeti:mesh/cube?size=1`.

## D-022: Scenes and prefabs (2026-12-16, M4)
- **Format:** versioned JSON (`*.scene.json`), loaded through `AssetServer`, so scenes get caching, refcounts and hot reload. Spawning copies a template parsed once, so every scene works as a prefab.
- **What's saved:** all `IComponent`s and `ITag`s, named by `[SceneName]` or the full type name; `[Transient]` excludes a type. Asset handles are saved as paths relative to the asset root, and `Entity` fields as scene-local ids that are remapped on spawn.
- **Unknown names** are skipped and logged once, so servers can load scenes saved by clients.
- **Spawned instances don't track their scene:** a hot reload only affects later spawns.
- **Not saved:** `WorldMatrix` and `RenderMatrix` are transient. `PreviousTransform*` is saved as a marker and reset on spawn. `SpriteAnimator` is transient, because clip ids exist only at runtime; saving clips by name is a follow-up.
- **Asset lifetime (M4 review):** a loaded scene holds references to its assets. Instances don't. Keep a prefab or scene loaded (don't `Release` it) for as long as its instances exist, the way Unity and Godot hold prefab assets. `SpawnAll` spawns a multi-root scene without a wrapping root. Two scenes that refer to each other keep each other loaded; that cycle isn't detected.

## D-023: The networking model (2026-12-16, M5)
- **Package:** `Yeti.Net` is headless and used by both sides. It's built on LiteNetLib (UDP, MIT), hidden with `PrivateAssets="compile"`.
- **Authority:** an authoritative server. The same `App` runs either `NetServerPlugin(NetServerConfig)` or `NetClientPlugin(NetClientConfig)`, never both. A dedicated server is `HeadlessRunner` + `NetServerPlugin`.
- **Handshake:** the client sends `GameId` (a string) and a `ProtocolVersion` (an int). A mismatch is rejected with a reason that both sides can read. The server assigns each client a `ConnectionId` (an int, never reused).
- **Ticks:**
  - The server and clients run the same `FixedHz`, and `Time.FixedTick` is the network tick.
  - The client estimates the server's tick from snapshots and the round-trip time.
  - Phases: receive in `First`, apply in `PreUpdate`, simulate in `FixedUpdate`, send in `PostUpdate`.
- **Input:**
  - Clients send **input commands** each fixed tick: the values of their `InputActions`, or a game-defined command struct, stamped with the tick.
  - The server applies them to the player's entity (marked by the `NetOwner { ConnectionId }` component).
  - Commands are sent redundantly (the last N) over an unreliable channel.
- **Replication:**
  - Entities with `Replicated` get a server-assigned `NetId`.
  - Component types are opted in with `net.Replicate<T>()`, reusing the scene field rules for which field types are supported, but in binary.
  - The server sends snapshots at `SnapshotHz` (default 20), delta-compressed against each client's last acknowledged snapshot, with spawns and despawns included.
  - Clients mirror the replicated entities, and **interpolate** the `Transform2D`/`3D` of entities they don't own, about 100 ms behind.
- **Messages:** custom reliable or unreliable messages are registered struct types, for events and RPC-like calls.
- **Out of scope for M5:** client-side prediction and reconciliation for owned entities (planned next), lag compensation, relays and NAT punch-through, encryption. Owned entities render at the server's position, slightly delayed, until prediction lands.
- **Phase 1 notes:**
  - `FixedHz` and a hash of the registered message types are part of the handshake.
  - Message type ids come from registration order, which must match on both sides.
  - Wire ids below 32 are reserved for the engine.
  - LiteNetLib runs in manual mode on the game thread.
  - Latency and packet-loss simulation is Yeti-side, because LiteNetLib's is compiled out of its release package.
  - `HeadlessRunner` exits cleanly on SIGTERM as well as Ctrl+C.
- **Phase 2 notes:**
  - Unreliable snapshots are split into parts by NetId range, and each part applies on its own; a part too big for one packet goes reliably.
  - Snapshots are deltas against each client's last acknowledged snapshot, with 32 kept as history.
  - Interpolation renders at `ServerTick − (Rtt/2 + InterpolationDelay)·FixedHz`, slew-limited; the delay counts from when the state arrives. It extrapolates for at most `MaxExtrapolation`, then holds.
  - The server applies the oldest unapplied input command each tick, repeating the last one when nothing new has arrived and skipping when more than `MaxBuffered` are waiting.
- **Review notes:**
  - Reliable messages are capped at `MaxReliableMessageBytes` (64 KiB default), which also bounds LiteNetLib's fragment buffering.
  - A client that stays a full history behind on acks is dropped after `AckTimeout`.
  - `ServerTick` and `RenderTick` never go backwards.
  - The client releases its asset references on despawn and on disconnect.
- **Deployment:** a `deploy/` Dockerfile based on the official .NET runtime image, publishing `linux-x64`, plus a compose file and run scripts.

## D-024: Secure connections with connect tokens (2026-12-16, M5.5)
The maintainer asked that only authorized clients can connect and that traffic is protected. The design follows the netcode.io pattern:
- **Login:** players authenticate outside the game server, with a login service over HTTPS (custom accounts, or platform tickets from Steam, Epic or similar). Game servers never handle credentials.
- **Connect tokens:** the login service issues a **connect token**, sealed with AEAD under a private key shared only by the login service and the game servers. It holds the protocol and game id, the user id (plus optional user data), the allowed server addresses, creation and expiry times (about 30–60 s), a token id (nonce), and random client-to-server and server-to-client session keys. The client also gets the keys and a timeout, outside the sealed part.
- **Validation:** the server validates the token **before allocating any per-connection state**: it decrypts and checks the AEAD tag, checks expiry, checks that its own address is in the allowed list, and checks the token id against a replay cache kept until expiry. A token can only be used once.
- **Encryption:** after the handshake, every packet is encrypted and authenticated with the session keys (ChaCha20-Poly1305 from System.Security.Cryptography, inside LiteNetLib's packet layer), with a per-packet sequence nonce and a replay window. There are no new dependencies.
- **Identity:** `NetServer.GetUser(ConnectionId)` exposes the authenticated user id and user data.
- **Dev mode:** with `Security = None`, plain connections work (LAN, tests and samples by default) and the server logs a loud warning. Production servers must set a key.
- **Implementation:**
  - **Packets:** `[0xFF][seq u64][ciphertext][16 B tag]`, 25 B of overhead; LiteNetLib's MTU shrinks by that much.
  - **Nonces:** a direction prefix plus the sequence number, and separate keys per direction. The replay window covers 256 sequence numbers and only moves after the tag checks out.
  - **Handshake:** only the connect request travels in plain text, and it carries the sealed token. The server registers the session before accepting, so the accept packet is already sealed.
  - **Rejections:** token rejections use `RejectForce`, which allocates nothing for the peer. The client is told only "Invalid or expired connect token."; the server log, rate-limited, records the exact reason.
  - **Replay cache:** 16,384 token ids, kept until each expires.
  - **Clients:** a client only adds the encryption layer for token connections. `Wire.Version` was 3 (4 since M10, D-033).
  - **Review fixes:**
    - **Per-server session keys:** derived with HKDF-SHA256 from the token keys. The info is "yeti-net v1" + direction + the canonical server address, and the client sends the index of the address it chose.
    - **One use per token:** a token accepted once can't be reused by the client, and the client doesn't fall back to another server after one has accepted.
    - **Spoofed requests:** the server drops plain connect requests from endpoints that already have a session, so a spoofed request can't kick a player.
    - **Rate limit:** connect requests are limited per source IP (5/s, burst 10, a bounded table) before any crypto.
    - **Lifetime cap:** `MaxTokenLifetime` defaults to 5 minutes; the issuer allows at most 10.
    - **User id 0** means anonymous (`None` mode); the issuer and validator reject it.
    - **Dev-mode notice:** `None` mode logs at Error level.
  - **Known limits:**
    - A server that restarts loses its replay cache. Within a token's lifetime (≤ 5 min), replaying a captured connect request to the restarted server makes it reuse that token's server-to-client keys and sequence numbers. The planned fix is a random salt from the server, mixed into the keys at accept time.
    - The AEAD tag-mismatch exception is still thrown, but it sits behind the rate limit.
    - Volumetric DDoS protection belongs to the host or a relay.
- **Out of scope:** anti-cheat (handled by server authority and input validation), volumetric DDoS (host or relay level), and integration with specific platform auth SDKs (the login service decides).

## D-025: Editor model (2026-12-16, M6)
- **Where it lives:** the editor is in `Yeti.Editor`, which uses ImGui and is Debug-only, as an `EditorPlugin` the game adds in Debug builds. It runs **inside the game process**, like Godot and Bevy's in-game inspectors, rather than as a separate application.
- **Edit and play modes:**
  - **Edit mode** pauses the simulation (`Time.Paused`). Rendering, the editor UI and editor cameras keep running.
  - **Play** saves the world to an in-memory scene (D-022) and resumes. **Stop** restores that scene, so changes made during play are thrown away, as in Unity.
- **Inspector:** built from the same reflection metadata as scenes (`SceneSchema`), so any component a scene can save can also be edited. `Yeti.Name` gives entities readable names.
- **Saving:** the editor opens and saves `*.scene.json` through `Scenes`.
- **Play/Stop implementation:** Play/Stop uses an **in-memory copy** of every root entity and its subtree (`WorldSnapshot`), not a JSON scene round trip. A round trip would save code-made asset handles as empty and drop `[Transient]` runtime state, such as `SpriteAnimator`. The copy keeps all components including transient ones, tags, the hierarchy and remapped entity references. It doesn't restore resources, physics velocities or contacts, or audio. Restored entities get new ids, so games should find entities by query or `Name`, not by stored ids.
- **Leaving edit mode:** F2 starts Play if nothing is playing, so Stop always returns to the edited world.
- **Review notes:**
  - Entity references are remapped by handle (id and revision) on Stop and on undo-delete.
  - Pause, Resume and Step only apply after Play; Step before Play takes the snapshot first.
  - No undo history is recorded during play.
  - **Networked apps** (with a `NetClient` or `NetServer`): Play/Stop is disabled, replicated entities are read-only, and edit mode doesn't pause, so the connection keeps running.
  - Edit view captures keyboard, mouse **and gamepads** (`InputDevices.GamepadCapturedByUI`).
  - Asset-field undo commands hold their own references until they leave the stack.
- **Known limits:** 2D rotation is mirrored under a mirrored parent; editor labels allocate. (Fixed in M8: snapping is absolute, D-029; 3D picking hits mesh triangles; physics bodies are rebuilt at once on Stop and undo through `App.NotifyWorldRestored`.) `DockBuilder` reads an ImGui internal at a fixed offset; recheck it whenever ImGui.NET is upgraded.
- **Not in scope:** a standalone editor executable, prefab overrides (the maintainer declined those), and asset import pipelines.

## D-026: Roadmap reprioritised for making games (2026-12-16)
After M6, the maintainer approved putting the game-making essentials first: M7 game essentials (scenes, audio, UI, timers, saves), M8 level editing, M9 rendering and effects, M10 gameplay systems, M11 shipping, M12 testing.

## D-027: M7 game-essentials contracts (2026-12-16)
- **Scene manager** (Core, `Yeti.Scenes`):
  - The `SceneManager` resource has `Load(string path, SceneLoadMode mode = Single, SceneTransition? transition = null)`, which returns a `SceneInstance` id, plus `Unload(SceneInstance)`, `Active`, `IsTransitioning` and per-frame `Events` (Loaded/Unloaded).
  - **Loading:** asynchronous through `Scenes`/`AssetServer`. The switch happens at a frame boundary.
  - **Single mode** deletes every root entity that isn't `Persistent` (an `ITag`), and also unloads additive scenes. Entities spawned by a scene carry `SceneMember { int Instance }` (transient), so `Unload` removes exactly that scene's entities.
  - **Transitions** are headless data: `SceneTransition { float FadeOut; float FadeIn; Color Color; }`. The manager runs FadingOut → Loading → Switch → FadingIn and exposes `TransitionAlpha` (0..1) and `TransitionColor`. The **client draws the fade** as a full-screen overlay, above game UI and below the editor. Servers just wait out the timings.
- **Timers, tweens, coroutines** (Core, `Yeti.Timing`):
  - `Timers` with `After`/`Every`, returning a cancellable handle.
  - `Tweens` animating a float over time with an `Ease` function, plus helpers for `Transform2D`/`Transform3D` position, rotation and scale.
  - `Coroutines` running C# iterators that `yield return` waits for seconds, frames or a condition.
  - All of them run on scaled time by default, with an option for unscaled. Creating one may allocate; running them doesn't.
- **Save games and settings** (Core, `Yeti.Persistence`):
  - `SaveGames` saves and loads typed JSON objects in named slots under the per-user app-data folder (`AppConfig.Name`). Writes are atomic (temp file + rename), slots carry a version, and slots can be listed and deleted. Entity state can be saved through `Scenes`.
  - `Settings` is a typed settings object persisted as JSON. The client applies window and audio settings from it.
- **Audio** (Client, `Yeti.Audio`):
  - `Sound` (fully loaded) and `Music` (streamed) are asset handles through `AssetServer`, supporting wav, ogg, mp3 and flac.
  - The `Audio` resource plays a sound with volume, pitch, pan and bus, returning a voice. It manages buses (Master, Music, Sfx, UI, plus custom) with volume and mute, and music with loop, fade and crossfade.
  - `AudioSource` components support 2D/3D attenuation and panning relative to an `AudioListener` (the main camera by default). A voice limit and sound aliases give polyphony.
- **Game UI** (Client, `Yeti.UI`):
  - **Retained and built on entities**, like Unity's UGUI or Godot's Control nodes. That makes UI saveable in scenes and editable in the editor.
  - `UiRect` (anchors, offsets, pivot, size) with parent/child layout, and `UiStack` (vertical or horizontal, spacing, padding).
  - Widgets: `UiPanel` (colour, or a sprite with 9-slice), `UiImage`, `UiText`, `UiButton`, `UiToggle`, `UiSlider`, `UiTextField`.
  - Interaction states and focus navigation by mouse, keyboard and gamepad (UI actions: Navigate, Submit, Cancel). Per-frame `UiEvents` report Clicked/Changed/Submitted.
  - While the pointer is over UI, game mouse actions are captured. A reference resolution plus scale mode keep layouts consistent across window sizes.
  - **Text input:** `InputDevices.Text`, a per-frame span of typed characters plus backspace and enter, filled by the raylib backend.

## D-028: M7 implementation notes (2026-12-16)
- **Scene manager:**
  - Single loads delete every root that isn't `Persistent`, including entities created in code, as Unity does.
  - Single loads and transitions share one queue, and a new Single load replaces anything queued.
  - Additive loads without a transition load in parallel.
  - Fades run on real (unscaled) time.
  - A `Persistent` entity spawned by a scene outlives that scene's asset references, so hold its assets elsewhere.
- **Timing:** timers, tweens and coroutines run in `Update` at `SystemOrder.Default - 100`, on scaled time by default; unscaled ones use `RealDelta`.
- **Persistence:**
  - Saves live in `<DataDirectory>/saves/<slot>.json`, and settings in `<DataDirectory>/settings.json`.
  - The settings file has no version envelope, so players can edit it by hand.
  - `AppConfig.DataDirectory` defaults to ApplicationData/<sanitised Name>.
- **Audio:**
  - The resource is named **`AudioPlayer`**, because a class named `Audio` inside the `Yeti.Audio` namespace is ambiguous, the same issue as `PhysicsWorld2D`.
  - `default(AudioBus)` is Sfx.
  - Custom bus ids follow the order buses are created in.
  - Sfx pauses with the game; Music and UI don't.
  - A stolen looping source retries after 0.5 s.
  - Inverse attenuation is clamped OpenAL-style and never reaches silence.
  - FLAC depends on the raylib build.
- **UI:**
  - Retained UI draws after the `Draw.Screen` replay. Then come the focus outline and the `ScreenFade` (driven by `SceneManager` transitions), and the editor last.
  - UI input capture is ORed with the editor's.
  - Text isn't measured for layout yet, so stack children need explicit sizes.
- **Review notes:**
  - **Editor and scenes:** editor Play/Stop captures and restores `SceneManager` state; Play is disabled during a transition, and Stop raises no Loaded/Unloaded events.
  - **Audio:** with no audio device, loads finish as silent assets (`YETI_DEBUG_NO_AUDIO=1` simulates this).
  - **VSync:** frames are capped at the monitor's refresh rate as a fallback. On the dev machine the driver ignores vsync, as a bare-raylib test with no Yeti code confirmed.
  - **Timers:** `Every` fires at most 4 times per frame when catching up.
  - **Cancellation:** a cancelled scene load raises `Failed` with "Cancelled".

## D-029: Scene settings and level-editing model (2026-12-16, M8)
- **`SceneSettings`** (Core, `Yeti.Scenes`) is one plain-data component per scene. Its nullable fields cover gravity 2D/3D, clear colour, ambient light, fog and a default camera. Engine plugins apply whichever values are set when the scene becomes active (the active Single scene wins), and unset values leave current settings alone. Physics and the client each apply their own part.
- **Placing prefabs:** dropping a `.scene.json`/`.prefab.json` from the asset browser into the viewport spawns it with `Scenes.Spawn`. The placement point is the cursor's world position in 2D. In 3D it's where the camera ray hits mesh or model triangles, or the y=0 plane otherwise. Placement snaps to the grid when snapping is on. These are flat copies, with no prefab links (the maintainer declined links and overrides).
- **Copy/paste:** copies go onto the system clipboard as scene JSON, through the same writer and reader as scenes, so they work between scenes and editor sessions.
- **Grid snapping** is absolute: positions snap to multiples of the step, not by the step relative to where the drag started.
- **Controls** (edit view):

  | Input | Action |
  |---|---|
  | Click | Select the entity under the cursor (game UI first, then the world); clicking a member of a multi-selection makes it active |
  | Ctrl-click | Toggle the entity in the selection |
  | Shift-click | Add the entity to the selection |
  | Box drag (press on empty space) | Select every entity inside; with Ctrl or Shift, add to the selection |
  | Ctrl while dragging (gizmo, UI rect, placement) | Flip snapping for that drag |
  | Ctrl+C / Ctrl+X / Ctrl+V | Copy / cut / paste through the system clipboard (paste offsets the originals by one grid step) |
  | Ctrl+Shift+V | Paste centred on the cursor |
  | Ctrl+D | Duplicate |
  | Delete | Delete the selection |
- **Review notes (M8):**
  - **Settings application:** `ActiveSceneSettings` picks the active scene's settings; each setting is re-applied only when its own value changes, so values a game set at runtime aren't overwritten by unrelated edits.
  - **Placing and pasting:** placed and pasted `SceneSettings` are stripped. Paste is capped at 4 MB of text and 20,000 entities.
  - **Undo across roots:** multi-root paste, delete and duplicate are single commands, so references between roots survive undo and redo. References from outside a restored set are remapped too.
  - **Physics sync:** `App.WorldRestored` / `NotifyWorldRestored()` lets physics rebuild bodies without stepping. The editor fires it after Stop, undo, redo and each recorded edit.
  - **Scaling a multi-selection** uses the group's axes, approximated with rotation and scale where an exact result would need shear.

## D-030: Render targets, post-processing and shadows (2026-12-17, M9)
- **Render targets:** a `RenderTarget` is a handle from `RenderTargets` (RGBA8 color plus a depth renderbuffer), not an asset. Its texture view is an external entry in `Textures`, so every texture consumer accepts it.
  - Targets and the camera `Target` fields are not saved in scenes (`[Transient]`).
  - All off-screen rendering flips the projection's Y, so row 0 is the top of the image. To keep facing correct under the flip, 2D draws off-screen without culling, 3D culls front faces, and `lit.frag` takes a `flipFacing` uniform.
  - Cameras render in this order: target cameras first, then by `Order`.
- **Post-processing:** configured per camera with a `PostProcess` component (Unity/Godot style).
  - The camera renders into a pooled RGBA16F buffer, or RGBA8 if float targets aren't available.
  - Passes, in order: dual-filter bloom, then one composite pass (exposure, tone mapping, grading, vignette), then the user `PostEffect`s, ping-ponged in order.
  - User effects are GLSL 330 fragment shaders loaded as `Shader` assets, so they hot reload.
  - A camera with no effects enabled costs nothing extra.
- **Directional shadows:** one casting light and one shadow map per 3D camera; there are no cascades.
  - The light camera is fitted to a texel-snapped bounding sphere around the view frustum, out to the shadow distance.
  - Biases are given in texels. Filtering is PCF up to 5×5, and shadows fade out at the edge of the shadow distance.
  - The map is sampled from texture unit 14, above raylib's material maps.
  - Scenes can override shadow distance and strength through `SceneSettings`.

## D-031: Particles and skeletal animation (2026-12-17, M9, client only)
- **Particles:** `ParticleEmitter` is plain data. Its particles live in pooled arrays per entity, owned by the `Particles` resource and recycled when the entity or the component goes away.
  - The simulation runs on the client in PostUpdate (Late) with the frame delta, after transform propagation, so new particles spawn at the emitter's current position. Servers never simulate particles.
  - 2D emitters are a `RenderableKind` sorted by `DrawOrder`.
  - 3D emitters are a transparent kind: unlit billboards, depth test on, depth write off, sorted back to front when alpha-blended. They cast no shadows.
- **Skeletal animation:** uses raylib 6.0's model animations with CPU skinning, because the bundled native build has GPU skinning off.
  - `ModelAnimations` is a separate asset type loaded from the same glTF/GLB, refcounted and hot-reloaded.
  - Each animated entity owns a skinned copy of the model: its own mesh structs, dynamic buffers, pose and bone matrices. Static data, materials and the skeleton stay shared. The copy is re-skinned only when the pose changes, and the entity casts shadows with it.
  - Crossfade uses raylib's two-clip blend.
  - The bone API returns bone matrices both relative to the entity and in world space.
  - This suits dozens of characters, not thousands.
- **Follow-ups:** GPU skinning in the lit shader, animation events, lit and fogged particles.
- **Review notes (M9):**
  - **Recycled entity ids:** particle pools and animator state remember the full entity, not just its id. If a new entity reuses an id, it starts with fresh state instead of inheriting the old entity's particles or pose. This also holds after editor Stop.
  - **Brand-new emitters:** `Emit` and `Play` on an emitter created this frame fall back to `WorldMatrix`, then to the entity's own transform (`Transform2D`/`Transform3D`), so they spawn at the right place, and prewarm still runs.
  - **Shadows on target cameras:** `Camera3D.Shadows` is `CameraShadows { Auto, On, Off }`. `Auto` gives shadows to window cameras only, so minimaps and mirrors don't re-render the shadow map.
  - **Post-processing buffers:** if creating the buffer fails, it is retried when the size changes, instead of turning post-processing off for good.
  - **Target sizes:** `RenderTarget.Texture` keeps the size it had when created. `RenderTargets.CurrentTexture` gives the size after a resize.
  - **Freeing skinned copies:** they are freed through raylib's `UnloadMesh` with only the buffers the copy owns, so the number of vertex buffers in the native build doesn't matter.
  - **Shadow depth range:** shadow casters outside the light's footprint no longer stretch it.

## D-032: Pathfinding is deferred (2026-12-17, M10 planning)
- Navigation is not part of M10. M10 covers netcode only: client-side prediction and reconciliation, and quantized replication.
- **Why:** how characters use paths (AI behaviour) is game logic, and many games never need pathfinding. The maintainer chose to defer it rather than ship it now.
- **If it comes back:** an opt-in `Yeti.Navigation` package, like physics. It would bake navmeshes with DotRecast for 3D, offer grid A* for 2D, and answer path queries. AI behaviour would stay in game code.
*Superseded by D-057 and D-060: `Yeti.Navigation` shipped in M17.*

## D-033: Client-side prediction and quantized replication (2026-12-17, M10)
- **Prediction is opt-in per entity**, through the `Predicted` tag or `NetClientConfig.PredictOwned`.
  - The game chooses what re-simulates. Systems added with `NetEndpoint.AddPredictedSystem` run normally on the server. On the client they are restricted to `Predicted` entities (through an internal `GameSystem.RequireTag` hook) and re-run in fixed-update order during replay.
  - Shared gameplay reads input with `TryGetCommand<T>(entity)`.
- **Reconciliation:**
  - Each snapshot part carries the client tick of the newest command the server has applied.
  - The client keeps `PredictionHistory` ticks of commands, plus each predicted entity's replicated component values.
  - Server state is compared with the client's record for the same tick, field by field, within `PredictionTolerance` plus the field's quantization step.
  - On a mismatch, every predicted entity rewinds and the commands since then are replayed in the same frame. When replay is impossible (no command applied yet, or the gap is too far back), the server state is taken as is.
- **Smoothing:** a position offset decays with time constant `PredictionSmoothing` and is applied only to the rendered matrix, never to the simulation state. Corrections beyond `SnapDistance` snap.
- **Limits:**
  - Only predicted entities re-simulate: there is no rollback of other entities or physics unless the game adds it.
  - Rotation isn't smoothed.
  - Replay depth is bounded by `PredictionHistory`.
- **Quantization:** `Replicate<T>(NetPrecision)`, exact by default.
  - Floats and vectors are fixed point at a configurable `Step`.
  - 2D angles use `AngleBits`; quaternions use smallest-three at `QuaternionBits`.
  - `Fields` overrides precision per field.
  - Precision is part of the handshake hash.
- **Wire version 4:**
  - Entry headers are varints that include a delta-coded net id.
  - A changed flat component is sent as a per-field delta: a changed-field mask, raw bytes or zigzag differences.
  - Both sides rebuild identical canonical bytes, so the baseline history matches the server's.
- **Result:** Bounce snapshots went from 13.8 KB to 4.3 KB.

## D-034: General-purpose audit (2026-12-17)
- The maintainer asked that Yeti stay general-purpose and not make decisions that belong to games. This is now AGENTS.md rule 10: "mechanism, not policy."
- A read-only audit found these gaps:
  - **Blockers:** text beyond ASCII, custom mesh shaders, custom renderables or render passes, host-and-play in one app, physics joints, and pluggable transports.
  - **Awkward:** plugins that can't be opted out, unreplaceable asset loaders, scene collections, save storage, interest management, input sources, lighting limits, and editor extension.
  - **Hard-coded values:** debug keys, gamepad count, MSAA, particle limits.
- **Plan:** the networking items go into M10. Everything else becomes a new milestone, M11 Extensibility. Shipping moves to M12 and Testing to M13.

## D-035: Host mode, pluggable transports, interest management, custom codecs (2026-12-17, M10)
- **Host mode:** `NetServerConfig.LocalPlayer` gives the server a socketless local connection (`LocalConnection`) instead of running a second world.
  - Its commands are the app's own `NetInput<T>`, read live through `TryGetCommand`.
  - The server tags the local player's entities `LocallyOwned`.
  - Messages go through a local inbox (`ReceivedByLocalPlayer`, `SendFromLocalPlayer`) and are delivered the next frame.
  - It counts as a client in `Connections`, events and `MaxClients`, and it receives no snapshots.
- **Transport:** `INetTransport` is public and uses only Yeti types. It covers connect, accept or reject, sending by delivery mode and channel, poll, flush, disconnect, sizes, RTT and statistics.
  - `UdpTransport` (LiteNetLib) is the default, and `LoopbackNetwork` runs in-process.
  - The handshake and token validation stay in the engine.
  - Session protection belongs to the transport when it sets `SecuresSessions`. For UDP that is the D-024 packet layer, the rate limit and the session-address rules.
  - Otherwise the engine seals every message with ChaCha20-Poly1305 and a 1024-entry replay window per delivery mode.
  - `Wire.Version` stays at 4.
- **Interest management:** `NetServer.Relevance` takes an `IRelevanceFilter`; by default every entity is relevant to every client.
  - The server keeps, per client and per history slot, a record of which entities that client was sent.
  - It compares the client's view of the current snapshot with its view of the acknowledged baseline. Leaving the view is a despawn, and re-entering is a full spawn, so deltas stay exact.
- **Custom codecs:** `Replicate<T>(NetComponentWriter<T>, NetComponentReader<T>)`.
  - Writers must be canonical: the same value always writes the same bytes.
  - Values are sent whole, and prediction compares them by bytes.

- **Review notes (M10):**
  - **Predicted systems:** they must be `QuerySystem`s, otherwise `AddPredictedSystem` throws. `IsReplaying` and `ReplayTick` let them skip side effects, such as sounds or particles, while a replay runs.
  - **Prediction tolerance:** `NetPrecision.Tolerance` can set it per component or per field. It falls back to `PredictionTolerance`.
  - **Replay hold:** when an entity's server state belongs to a later tick than the replay start, the replay holds that state until it reaches the entity's own tick.
  - **Acknowledged input tick:** the tick a snapshot acknowledges is the minimum across input types.
  - **Rate limit:** transports that don't secure sessions themselves get the engine-level connect rate limit (`ConnectRateLimit`, default 5/s, burst 10).
  - **Reused peer ids:** a connect request whose peer id is still in use is rejected.
  - **Seal window:** the seal's replay window for `ReliableUnordered` delivery is 65536.
  - **Own entities:** `NetServer.OwnerAlwaysRelevant` is on by default, so the relevance filter can't hide a client's own entities.
  - **Host player:** counts toward `MaxClients` and is covered by `DuplicateUserPolicy`.

## D-036: Standalone editor that loads the game's code (2026-12-17)
- The maintainer wants a separate Yeti editor executable that developers use to start games from a 2D or 3D template, as with Godot or Unity.
- **Chosen model:** `YetiEditor.exe` builds the game's gameplay library and loads it into a collectible `AssemblyLoadContext`. After a code change it rebuilds and reloads the library without restarting. Game projects keep the samples' Shared/Client/Server layout.
- **Rejected:** a hub that only launches each game in its in-game editor. That would be simpler, but the editor would stay inside each game's window.
- **Kept:** the in-game editor plugin (F2) remains, for debugging a running game.
- **Order:** the editor and templates come after M11 (extensibility), which they depend on, as M12. Shipping moves to M13 and Testing to M14.
*The reload plan is superseded by D-045: the editor restarts its process instead.*

## D-037: Entity scripts on top of the ECS (2026-12-17, M12)
- The maintainer wants entities to be scriptable, as in Unity, while following Yeti's standards.
- **Design, following Stride's `SyncScript`/`AsyncScript`:**
  - A script is a game class derived from `Yeti.Script`, attached to an entity.
  - The entity's `Scripts` component stays plain data: script type names and serialized field values. The live script instances are held by a `ScriptRunner` resource, so components never hold references (rule 5).
  - Ordinary systems drive the script callbacks in the normal phases: Update, FixedUpdate and so on.
- **Scripts are opt-in.** They add per-entity virtual calls, so they suit gameplay glue. ECS systems remain the recommended path for anything numerous.
- **Field rules:** the same serialization rules as scenes. Scripts work in the editor's inspector and in hot reload through the game's `AssemblyLoadContext` (D-036).
- **Servers:** server builds can run scripts too. They must not touch client-only types.

## D-038: Core extensibility (2026-12-17, M11)
- **Built-in plugins:**
  - `AppConfig.DefaultPlugins` flags choose them (default `All`). `AppConfig.EarlyPlugins` are added before the built-ins, so a game can put replacements in place.
  - `AddPlugin` keeps the first instance of each type.
  - Scenes needs an `AssetServer`; without one it throws an error that explains the fix.
- **Assets:**
  - Files are read through `IFileProvider` (`AssetConfig.Files`). The providers are disk (the default), zip (`System.IO.Compression`) and layered.
  - Loaders read only through `AssetLoadContext`, and hot reload uses the provider's `Watch`.
  - `Register(loader, replace: true)` swaps a loader. `TryGetLoader` returns the current one, so a game can wrap it.
- **Scenes:**
  - Fields can be one-dimensional arrays and `List<T>` of supported types, deep-copied for every spawn. Entity and asset references inside them are supported.
  - Other types use process-wide `SceneValueConverters`, registered before first use. Converted values are opaque, so references inside them aren't remapped.
  - Scenes save to and load from streams.
  - The network field codec rejects array, list and converted fields; those components use custom codecs (D-035).
- **Saves and settings** go through `ISaveStorage` (`AppConfig.SaveStorage`, atomic files by default). Versioning and migration stay in `SaveGames`.
- **Input:**
  - Actions accept `IInputSource` or delegates.
  - `InputDevices` carries touch points, written by the client backend.
  - The gamepad count is a setting: 4 by default, up to 16.

## D-039: Physics joints and contact policy (2026-12-17, M11)
- **Joints:** `Joint2D`/`Joint3D` are plain components on any entity.
  - Bodies are referenced by `Entity`: a null A means the joint's own entity, and a null B means the world.
  - A is the moving part and B its base. Angles, motors and limits describe A relative to B, the opposite of the backends' native convention, so the roles are swapped internally.
  - Joints are built after bodies each step, and survive world restores and body rebuilds.
  - When a body goes away, the joint reports `JointBroken(BodyRemoved)`. Break thresholds raise `JointBroken` and set `Broken`, which the game can clear.
- **Backends:**
  - 2D maps to Box2D joints. The target joint uses Box2D's motor joint, because this Box2D.NET version has no mouse joint.
  - 3D maps to sets of Bepu constraints, with shapeless kinematic anchors standing in for static bodies and the world.
  - Jointed bodies don't collide unless `CollideConnected` is set.
- **Contact policy:** a `ContactFilter` delegate and combine modes.
  - The 2D filter is asked once per new pair and the answer is cached.
  - The 3D filter can run every step on worker threads, so it must be thread-safe.
  - Contact and solver tuning moved into config, with the previous values as defaults.

## D-040: Editor extensibility and settings (2026-12-17, M11)
- **Extensions:** games extend the editor through the `EditorExtensions` resource: panels, component and field inspector drawers, menu items with shortcuts, toolbar buttons, viewport gizmos and per-frame hooks.
  - Extensions draw only through `EditorGui`, a Yeti facade with no public ImGui types. It includes an inspector-style `Fields<T>`.
  - They edit through `EditorContext` (undo, merging, asset references) and map world to screen with `EditorViewport`.
  - The same extensions will run in the M12 standalone editor (D-036).
  - Built-in panels use the same API; Scene Settings is the first.
- **Settings:** all editor keys, colours and grid, gizmo and camera defaults, plus the undo and clipboard limits, are `EditorConfig` settings. The overlay's key, start visibility, theme and layout file are `DebugOverlayConfig` settings.
- **Collections:** collection fields are edited by replacing the whole collection. Undo and snapshots deep-copy values, and entity references are remapped inside collections.
- **Self-checks** moved out of the engine into `tools/Yeti.Editor.Checks`; M14 turns them into tests.

## D-041: Client extensibility (2026-12-17, M11)
- **Loaders:**
  - Client loaders read only through `AssetLoadContext`.
  - Model loads route raylib's file callbacks to the provider for the length of the call, on the main thread.
  - An OBJ loaded from a provider other than disk is staged in a temp folder, because raylib opens `.mtl` files itself.
- **Surface shaders:**
  - A surface shader is a GLSL 330 fragment shader (`Shaders.LoadSurface`, key `?surface`) with an optional sibling `.vert`.
  - Light limits are injected as `MAX_*` defines and fixed once the renderer starts.
  - Materials carry 4 fixed uniform slots, so components stay plain data.
- **Spot lights** are picked per camera, like point lights. They cast no shadows; there is still one directional shadow map (D-030).
- **Custom rendering:** a public `RenderPipeline` with `Renderable2D/3D` and 4 stages per camera. `RenderPass` is the immediate API used inside them, with Yeti types only.
- **Feature flags:** `WindowConfig.Features` mirrors `AppConfig.DefaultPlugins`. MSAA sample count is a setting.
- **Fonts:** font options live in the asset key, so scenes keep them.
- **Touch:** touch input is off on desktop, because raylib reports the mouse as touch point 0 there.
- **Review notes (M11):**
  - **Breaking changes:**
    - `WindowConfig.Msaa` (bool) is replaced by `MsaaSamples`. An `[Obsolete]` shim maps true to 4 samples and false to 0.
    - `InputDevices.MaxGamepads` is now the pad index limit (16). `GamepadCount` (default 4) is the old meaning.
    - `AssetLoadContext.Path` is a provider path; loaders must read through the context, never `File.*`.
    - Bodies joined by a 3D joint don't collide unless `CollideConnected` is set.
    - Editor shortcuts need their exact modifiers.
  - **Light uniform budget:** directional, point and spot lights cost 2, 3 and 5 vec4 slots. The combined limits must fit `Lighting.LightUniformBudget` (160 slots, within the 256 guaranteed by GL 3.3). The defaults 4/8/4 use 52. Limits freeze on the first lit-shader or surface-shader compile.
  - **Missing dependencies:** a plugin whose dependency was left out throws `InvalidOperationException` that names the fix, via `Resources.Require<T>`. UI needs Input.
  - **Robustness:**
    - raylib file callbacks never let exceptions escape.
    - OBJ staging cleans up after itself and never writes outside its temp folder.
    - `LayeredFileProvider` disposes its layers.
    - Zip entries with unsafe names are ignored.
    - The disk watcher reports deletes.
    - Converter registration is atomic with scene parsing.
    - A render hook that throws is logged, and the frame continues.
    - 3D joints report `BodyRemoved` exactly once and stay silent on rebuilds.
  - **Editor self-checks** live in `tools/Yeti.Editor.Checks`. CI also builds Debug, so the samples' Debug-only references are compiled.

## D-042: Display scaling (high DPI) (2026-12-17)
- **Problem:** the maintainer's 2560×1440 monitor at 150% scaling showed a small window and tiny editor text after maximizing.
- **Decision:** Yeti stays in physical pixels, and raylib's `FLAG_WINDOW_HIGHDPI` stays off, because it has coordinate and size quirks on Windows.
- **Where the scale comes from:** the OS (`GetDpiForWindow` on Windows, GLFW's window content scale on Linux), exposed as `Window.ContentScale`. Without HIGHDPI mode, raylib's `GetWindowScaleDPI` reports 1 on Windows.
- **Window size:** `WindowConfig.ScaleWithDpi` (on by default) treats the configured size as logical.
- **Editor and overlay:**
  - They scale ImGui by content scale × `UiScale` × the user's zoom.
  - The style is reset to a saved base, then `ScaleAllSizes` is applied, so scales never compound.
  - The font atlas is rebuilt at the scaled pixel size.
- **Game UI:** it already scales through `UiCanvas`. Sample HUDs drawn with `Draw.Screen` scale by `ContentScale` themselves.
- **Follow-ups:**
  - Keep the logical window size when moving between monitors with different scales.
  - An optional TTF editor font, because ProggyClean looks blocky when large.
  - Verify on Linux.

## D-043: Principles: best of Unity, Unreal, Godot and Stride, minus their pain points (2026-12-17)
- **Direction from the maintainer:** don't recreate Unity. Combine what Unity, Unreal and Godot do well, and fix their common pain points within the milestones' scope. The list is in DESIGN.md, under "Principles".
- **Nested scenes are linked, Godot-style.** An instance of a scene updates when its source changes. There are no per-instance overrides; "make local copy" unlinks an instance. This reverses the M7/D-029 choice of flat copies only: the maintainer accepted linked nesting as part of this direction.
- **M12 scope**, in build order:
  1. Project hub and templates (2D, 3D, networked)
  2. DLL-only hot reload
  3. Authored vs runtime entities
  4. Scripts
  5. Typed data assets
  6. Linked nested scenes
  7. Authoring UI
  8. Tilemap painting
  9. Safe renames
  10. Play-mode "keep changes"
  11. One-click server and clients
  12. Diff-friendly scenes
  13. Editor-authored samples
- **M13 and M14:** M13 adds one-command publishing. M14 adds public headless test helpers.
*Superseded in part: linked scenes have per-instance overrides since D-083, and D-086 makes an ecosystem a long-term goal.*

## D-044: Authoring runtime: scripts, data assets, authored entities, linked scenes (2026-12-17, M12)
- **Scripts:**
  - Each entity's scripts live in a plain-data `Scripts` component (type names and serialized fields), plus a `ScriptRunner` resource; `ScriptsPlugin` is on by default.
  - Scripts cost nothing when there are none and don't allocate per frame. Servers run them too.
  - Plugins deliver events to scripts through `Raise` / `IScriptHandler<T>`. Type names resolve through `GameTypes.Resolver`.
  - A script that throws is disabled (`ScriptsConfig.DisableOnException`).
- **Data assets:** `[DataAsset]` types stored as `<name>.data.json` (type, version, data), loaded as `DataAsset<T>` through `AssetServer` loader providers, with hot reload.
- **Authored entities:**
  - An authored entity carries `Authored{Id}`.
  - Editor saves (`SceneSaveOptions.Editor`) keep only authored entities, with stable ids.
  - Session snapshots (`SceneSaveOptions.Session`) keep the whole world, including those marks.
  - Components that game code adds to an authored entity at runtime are saved, unless they are `[Transient]` or filtered out.
- **Linked nested scenes (D-043):**
  - A `SceneLink` root holds content tagged `SceneLinkContent`. Saving writes the root as a reference to the source scene.
  - When the source reloads, the content is refreshed in place: the root's transform, parent and identity are kept, and runtime state inside the content is lost.
  - `MakeLocal` unlinks an instance. A scene that would contain itself is an error.
- **Scene JSON:** one component per line, sorted, with stable ids. Re-saving an unchanged scene gives identical bytes, and the format stays version 1.
- **Renames:** `AssetReferences.Rewrite` is schema-aware: it parses the file, rewrites only real references and keeps the layout.
- **Load order:** component types must be loaded before the first World (Friflo's schema). Types from a later assembly are skipped, with an error that names the assembly.

## D-045: Editor reload by process restart, not a collectible ALC (2026-12-17, M12; replaces D-036's reload plan)
- **Why not in-process reload:** Friflo.Engine.ECS builds its component schema once per process, from the assemblies loaded when the first `EntityStore` is created.
  - Types from an assembly loaded later throw in `StructInfo<T>`/`TagInfo<T>`.
  - Registered types pin their load context, so it can never be unloaded.
  - So a game DLL can be loaded only once per process.
- **What `YetiEditor` does instead:** it is a small supervisor that runs the editor as a child process. Rebuild & Reload (Ctrl+R):
  1. Builds the gameplay project inside the running editor. Errors stay visible, and nothing restarts if the build fails.
  2. Saves a session snapshot and the editor view to `.yeti/`.
  3. Restarts the child process. It loads the engine and game assemblies from memory, before the first world, and restores the snapshot.
- **Cost:** about 3.7 s on the 2D template.
- **Consequences:**
  - The game and the editor must use the same Yeti version.
  - Undo history and the selection don't survive a reload.
  - In-process reload would need a Friflo schema-reset API upstream.

## D-046: Built-in tile maps with Tiled import (2026-12-17, M12)
- **Data:** `TileMap2D` and the `TileSet` data asset are headless plain data in Core (`Yeti.Tilemaps`).
  - Core is the only place both Physics2D and Client can use them without adding a package dependency.
  - Layers are `TileGrid`s with change counters that grow as you paint. Scenes save them as run-length rows through a built-in converter.
- **Drawing:** the client draws them with Tiled's placement rules, so imported maps are pixel-identical.
- **Collision:** Physics2D builds one runtime-only static body per map from `Collision` layers, made of merged boxes, and rebuilds it on change.
- **Tiled:** `Yeti.Tiled` keeps its read-only loader and adds a one-way `TiledImport`.
- **Objects** are entities and prefabs; there is no object layer.

## D-047: Physics events reach scripts inside the step; samples are editor-authored (2026-12-17, M12)
- **Events:** Physics2D and Physics3D deliver `CollisionEnter/Exit`, `TriggerEnter/Exit` and joint-broken events to scripts through `ScriptRunner.Raise`.
  - Both entities in a pair receive the event.
  - Delivery happens inside the physics step system, right after `CollisionEvents2D/3D` are filled, so before fixed systems at `Default`.
  - It costs nothing without scripts.
- **Platformer:** levels are `TileMap2D` scenes with linked prefabs (player, coin, goal, plank, torch), and per-entity behaviour lives in scripts.
  - The `.tmj` files are kept as an import source: `--import-tiled` regenerates the scenes and overwrites any editor changes to them.
  - The code that built level entities went from 101 lines to 0.
- **Editor save with nothing authored:** the editor saves the whole world, with a warning. That's the in-game F2 case on a scene the game loaded itself.
- **Review notes (M12):**
  - **Linked content:** spawns authored whenever its root is, and Make Local marks the content authored. Linked instances whose source changed since a snapshot (`AssetServer.GetRevision`) are refreshed after the restore. Make Local undo remaps the old entities to the new ones, so later edits still redo.
  - **Renames:** conflicts are checked before any rewrite. `AssetServer.Rename` evicts an unused or failed asset at the target path. Files that contain JSON comments are skipped, with a warning.
  - **Scripts:** `ScriptRunner.Sync` changes scripts only after it has finished iterating.
  - **Tile maps:** `TileGrid` grows with slack, up to `TileGrid.MaxCells` (64M). Tile collision rebuilds only the 16×16 chunks that changed, so bodies elsewhere keep their contacts.
  - **EditorApp:**
    - **Child processes:** Windows Job Objects tie the editor and its game processes to the supervisor. On Linux, `.yeti/children.json` and `PR_SET_PDEATHSIG` serve the same purpose.
    - **Restarts:** the relaunch file lives in a per-user private folder. If a reload never came back, the next open offers to restore its session.
    - **`dotnet`:** always run by absolute path.
    - **Project files:** paths in `yeti.project.json` must stay inside the project.
    - **Templates:** the hub creates projects from a private template hive, and template parameters are escaped for XML and MSBuild.
    - **Trust prompt:** the first time a project path is opened, the hub warns that opening it builds and runs its code. Projects the hub creates are trusted automatically.

## D-048: Package feed and API docs (2026-12-17, M13)
- **No feed for now.** NuGet packages are only built as CI artifacts; nothing is published to GitHub Packages or nuget.org yet (the maintainer's choice).
- **API docs use DocFX.** It is a build-time tool pinned in `.config/dotnet-tools.json`, and it isn't shipped with Yeti.
- **The docs site stays private.** CI builds it as an artifact only. There is no GitHub Pages deploy, because the repo is private.

## D-049: One-command publishing via Yeti.Build (2026-12-17, M13)
- **Where it lives:** publishing is an MSBuild package, `Yeti.Build`. It is used only at build time and is marked as a development dependency, so none of it ships in a game. Its one-command `YetiPublish` target needs only the .NET SDK on any OS. `publish.ps1`/`.sh` and YetiEditor's Game → Publish… just call it.
- **Publish defaults:**
  - Publishing for a target platform is self-contained and ReadyToRun.
  - Trimming stays off, because the ECS schema, scenes and scripts by type name, and the net codec all rely on reflection.
- **Asset pack:** optional, a zip named `assets.yetipak` next to the executable.
  - The runtime detects it automatically when `AssetConfig.Files` isn't set.
  - In Debug, loose files are layered over it.
  - `AssetConfig.PackFile = ""` opts out.
  - Hot reload is off in published builds, through a runtime switch.
- **Servers:** server projects declare `YetiHeadless`.
  - Their publish fails if graphics libraries reach the output.
  - A Linux publish gets a generated `runtime-deps` Dockerfile that runs as a non-root user.
  - `--docker` builds the image only when a Docker daemon answers.
- **Settings:** every default is an MSBuild property (rule 10).
- **No feed:** nothing is published to a package feed (D-048). CI uploads `dist/` as an artifact.
- **Size:** about 85–95 MB per published folder, of which about 70 MB is the .NET runtime.
- **Review notes (M13):**
  - **Versions:** `YetiAppVersion` overrides the project's `<Version>`.
  - **Inner publishes:** properties given on the command line are forwarded to each inner publish.
  - **Reproducible asset packs and zips:** entries in sorted order, a fixed timestamp (`SOURCE_DATE_EPOCH`, otherwise 1980-01-01), and already-compressed types stored as is. A pack rebuilds only when assets change.
  - **Scripts:** both accept `--prop`, and PowerShell's `-p:` splitting is handled. `--version` must contain a dot, and errors exit with code 2. `publish.cmd` gets around the Windows execution policy.
  - **Docker:** an `APP_UID` fallback, Alpine for musl RIDs, a `.dockerignore`, and a `name:version-<rid>` tag for each image.
  - **YetiEditor:** Publish and build, run and reload block each other. Cancelling kills the whole process tree. The output folder is validated.
  - **Docs:** they are built with `docs/build-docs.ps1/.sh`, which run DocFX's net10.0 build so a newer default SDK doesn't break them.

## D-050: Scene files and game editor extensions in YetiEditor (2026-12-17, M13)
- **Scene files:** both editors have File → New Scene and Save Scene As.
- **Save as Prefab:** writes the selected subtree to a `.prefab.json`, with its root at the origin, and replaces the selection with a linked instance in the same place, as one undoable step.
- **Game editor extensions:** `yeti.project.json` can list `editorPlugins { project, types }`.
  - This is a separate `<Game>.Editor` class library that references `Yeti.Editor` and the game's Shared project.
  - YetiEditor builds it and loads it from bytes before the first world (D-045). It adds those plugins after `EditorPlugin`, and they survive Rebuild & Reload.
  - Game panels written with D-040 now work in YetiEditor as well as in the in-game editor.
- **Configurable keys:** Ctrl+S and Ctrl+R are `EditorConfig.Keys` settings.

## D-051: Public docs on GitHub Pages; LoginService tested without an HTTP host (2026-12-17, M14)
- **Docs:** the maintainer chose a public docs site on GitHub Pages. The repo itself turned out to be public. A `docs-pages` workflow builds the DocFX site and deploys it on every push to `main`. This supersedes D-048's "no Pages deploy".
- **LoginService:** the maintainer declined `Microsoft.AspNetCore.Mvc.Testing`. The token-issuing logic is tested directly, with no in-memory HTTP host.
- **M14 lifts the "no new tests" rule.** The test pass is split across four parallel tracks:
  1. Core, plus a public `Yeti.Testing` helper package
  2. Networking, using a deterministic loopback harness
  3. Physics, tiles and the client's headless logic
  4. CI hardening, editor and EditorApp tests under xvfb, publish end-to-end runs, and Docker

## D-052: M14 test pass results (2026-12-17)
- **Coverage:** the suite grew from 440 to 996 tests. Three consecutive full runs passed with 0 failures. 19 tests are skipped by design: GUI tests that run only under CI's xvfb, plus Unix-only and symlink-privilege tests.
- **`Yeti.Testing`** is a public, headless test-helper package for games and the engine: `TestApp`, simulated time and input, in-memory assets and saves, scene helpers, assertions. See the "Testing your game" guide.
- **Determinism:**
  - Networking timing tests run on `SimNet`, which simulates the clock, latency, jitter and loss with a seeded RNG over `LoopbackNetwork`. The known flaky `ServerTick` and interpolation tests are now deterministic.
  - The hot-reload delay is a setting (`AssetConfig.HotReloadDelayMs`).
- **Editor and EditorApp tests:**
  - The editor self-checks report PASS/FAIL and exit non-zero on failure.
  - CI runs them, plus the YetiEditor smokes, on Ubuntu under xvfb with Mesa llvmpipe. GitHub's Windows runners have no OpenGL 3.3, so the GUI tests are Linux-only in CI.
- **New CI jobs:**
  - a package-mode end-to-end run: generate a game from packages, publish it, run the server and client from the asset pack
  - Windows PowerShell 5.1 publish checks
  - Docker build, run and clean stop as a non-root user
  - the docs build, and a Pages deploy
- **Bugs the tests exposed (all fixed):**
  - **Scenes:** a self-containing Single scene load wiped the world.
  - **Error contracts:** three exception types didn't match their docs: save permissions, zip path, and settings without persistence.
  - **Publishing:** package mode was broken. Template engine-mode conditions were resolved when the project was generated, so a game couldn't switch modes. Relaunch arguments containing line breaks were split.
  - **Physics:** a Box2D world-creation race across threads, the 2D contact filter wrongly applied to triggers, and a 3D bounce that used each collider's own restitution instead of the combined value.
  - **Networking:**
    - Reconciliation with mixed acked ticks: an entity whose server state is for a later tick than the replay start now always holds that state. This clarifies D-035.
    - Host mode: local messages leaked to the next local player, and an invalid `Delivery` to the local player wasn't rejected.
- **Accepted exception to rule 7:** Box2D.NET itself allocates about 350 B per world step, even for an empty world. It's third-party code, so Yeti's own 2D paths stay allocation-free and are tested that way. Report it upstream if it matters.
- **Testability refactors** split out internal-only seams, with no behaviour change: `AnimatorTiming`, `ShadowFit`, render-target native seams, tile placement helpers, and `NetEndpoint.Clock`.

## D-053: M15 polish (2026-12-18)
- **Server salt (closes a known D-024 limit):**
  - At accept time, the server mixes 16 random bytes per session into the session keys through HKDF-SHA256.
  - The salt travels in the clear. Over UDP it is prefixed to sealed packets until the client's first sealed packet verifies; over the engine seal it is the first message.
  - The client commits a salt only once a sealed message opens under it, so a forged salt can't break the session. Engine seal: up to 4 candidate salts (keys derived once per distinct salt); sealed messages that overtake the salt are kept (`NetClientConfig.EarlySealedMessages` 64, `EarlySealedBytes` 256 KiB) and opened in arrival order after the commit. UDP: the keys of the last 4 failed salts are kept, so a repeated forged salt costs an AEAD check, not two HKDF runs.
  - A replay to a restarted server therefore gets new keys and opens nothing.
  - `Wire.Version` is 5.
  - Remaining limits: the AEAD tag-mismatch exception, which sits behind the rate limit, and volumetric DDoS, which needs a host or relay.
- **Networking limits:**
  - A replicated entity bigger than about `MaxReliableMessageBytes` is left out of snapshots with one warning, so baselines stay exact.
  - `NetClientConfig.ConnectTimeout` defaults to 10 s.
- **Transforms:** flat roots go through chunk spans, and hierarchies through one traversal per top-level entity. That is 2–4× faster at 10k entities. Deleting a parent snaps its children's interpolation. `WorldTransforms` provides world-position and teleport helpers for linked content.
- **Physics:**
  - Sleeping bodies wake when 2D gravity or a 3D collider mask changes.
  - Static and kinematic children follow bodies moved by physics in the same step.
  - The headless `CollisionMesh` asset (vertex positions from OBJ, glTF or GLB) feeds ConvexHull and Mesh colliders. Mesh colliders are static or kinematic only and one-sided, and two mesh colliders never collide with each other.
  - The loader checks accessor ranges and counts before allocating, refuses non-finite vertices and out-of-range indices, and is budgeted by `Physics3DConfig.CollisionMeshMaxVertices`/`MaxTriangles` (2²² each) and `CollisionMeshMaxNodeVisits` (65,536; shared glTF nodes count per instance). Buffer URIs must be relative.
  - Raycasts can opt in to triggers.
  - Joints can use `AnchorSpace.Local`, so an anchor inside a prefab is relative to its placement.
  - Joint debug geometry is exposed as Yeti types, and the editor draws it (View → Physics → Joints).
- **Scenes:**
  - `[SceneValueConverter]` lets a type name its own converter.
  - `SpriteClip`s have process-wide ids keyed by name, so `SpriteAnimator` is saved in scenes.
  - `AssetEventKind.Unloaded` exists, and tile textures are released with their map.
  - `SpriteClip`'s name table is process-wide and only grows; it is capped at `SpriteClip.MaxNames` (65,536).
- **Assets:** `AssetLoadContext.Resolve` (so `Dependency`, `ReadAllBytes(path)`, `OpenRead(path)`, `Exists`) refuses paths outside `ContainmentRoot`: the asset root, or the folder of an asset loaded from outside it by absolute path. `../` that stays inside works; virtual paths resolve against the root. Every loader and provider gets it.
- **Client:** 3D `Draw` commands take a layer (0..31; outside throws) that cameras filter by `LayerMask`. Tile layers rotate with their entity. `UiText.SizeToText`. `UiOnScreenKeyboard` for gamepad users, driven by `ui.navigate`/`ui.submit`/`ui.cancel` and `ui.keyboard.delete`/`shift`/`done` (gamepad X/Y/Start by default); `InputAction.IgnoresGamepadCapture` lets the UI's actions read gamepads through its own capture. `Window.CloseRequested`: once any handler cancels, the close stays cancelled.
  - Close-request backend assumption: Raylib-cs 8.1.0 ships raylib 6.0.0 (win-x64 `raylib.dll` FileVersion 6.0.0) built with the desktop GLFW backend (both binaries log "Platform backend: DESKTOP (GLFW)"; GLFW 3.4.0 on Linux). In raylib 6.0's `rcore_desktop_glfw.c`, `PollInputEvents` copies `glfwWindowShouldClose` into `CORE.Window.shouldClose` and then calls `glfwSetWindowShouldClose(handle, GLFW_FALSE)`, so the flag lasts one frame. The SDL backend (and RGFW) latch it and raylib exposes no call to clear it (`glfwSetWindowShouldClose` isn't exported by the Windows DLL). The runner therefore asks on the flag's rise (`CloseEdge`): correct on GLFW, and no per-frame re-prompt on a latching backend, where the close button then stays silent after a cancel.
- **Editor:**
  - The close button asks about unsaved changes and running publishes.
  - Save as Prefab retargets outside references and keeps sibling order.
  - Open and New Scene keep the game's `Persistent` roots: those that aren't `Authored` (a scene file brings its own copy). Open while playing stops play (restores the snapshot) first.
  - Selection and undo history survive Ctrl+R (`.yeti/session.history.json`), keyed by `Authored` id. Component, tag and reparent edits carry over. Create, delete, paste, Make Local and script edits don't; the history stops at the first of those. This revises D-045's "undo is lost". The history file carries a session id also written beside `session.scene.json` (`.id`); a mismatched, malformed or failing history is dropped with a warning (the restored world stays), and the file is deleted after each restore.

## D-054: Shadows for every light type, and instancing (2026-12-18, M16; extends D-030)
- **Directional light:** cascaded shadow maps, 1–4 cascades (default 1), all in one atlas on texture unit 14.
  - Cascades are split with the practical scheme (`CascadeSplitLambda`), snapped to texels per cascade, and blended over a band (`CascadeBlend`).
  - `DebugCascades` tints each cascade a different colour.
- **Spot and point lights:** they cast shadows (`CastShadows`) into one shared atlas on unit 15.
  - A spot light gets one perspective tile.
  - A point light gets six cube-face tiles, each with a 3-texel border, because rlgl can't create depth cubemaps.
  - Shadowed lights come first in the light arrays. The defaults allow 2 shadowed spot lights and 1 shadowed point light.
- **Uniform budget:** a shadowed spot light costs +5 slots and a shadowed point light +1, within the 160-slot budget. Cascades cost a fixed 25 slots.
- **Custom vertex shaders:** a surface shader's `.vert` gets a `SHADOW_PASS` variant.
  - The engine provides two includes, `yeti_vertex.glsl` and `yeti_lighting.glsl`.
  - `yetiDeform` is the hook point for deforming vertices.
- **Instancing:**
  - `MeshRenderer`s that match on everything except albedo are batched automatically, in both the lit and the shadow passes.
  - The rlgl path uses a growable buffer, carries an RGBA8 tint per instance and allocates nothing per frame.
  - `RenderPass.MeshInstanced` and `MeshInstances` give an explicit API.
  - Transparent items are never batched.
- **Measured:** 5,000 objects with 11 shadow tiles take 2.9 ms per frame with instancing, against 33 ms without.

## D-055: Animation events, lit particles, render targets as assets, post effects in scenes (2026-12-18, M16; supersedes D-030's "targets aren't assets")
- **Events:** clips and sprite frames fire events over half-open spans that are unwrapped across loops.
  - Each animator fires at most `MaxEventsPerAnimator` events per frame.
  - During a crossfade, only the target clip fires.
  - Jumping the time directly fires nothing.
  - Events come from three sources: code, a `<model>.anim.data.json` sidecar file, and glTF `extras.events`.
  - Systems read them as a per-frame span, and scripts receive them through `ScriptRunner.Raise`.
- **Particles:** `ParticleEmitter.Lighting` can be `Unlit` (the default), `Lit` or `Fog`.
  - Shading is computed per particle on the CPU and baked into the vertex colour, with no shadows.
  - Because of that, lit particles clamp at 1 and can't trigger bloom.
- **Render targets:** `.rendertarget.data.json` files load as texture assets that own a framebuffer. Cameras, materials, sprites and UI save them by path, and hot reload resizes them.
- **Post effects:** `PostEffect` is a plain-data struct (a shader, an enabled flag, and a 4-slot uniform block), so `PostProcess.Effects` saves in scenes.

## D-056: GPU skinning (2026-12-18, M16; supersedes D-031's per-entity skinned mesh copies, which remain only in CPU mode)
- **Where it happens:** skinning runs in the vertex shader, through `yetiDeform` and `YETI_SKINNING` shader variants that are compiled on demand.
- **Bone data:** skin matrices live in one RGBA32F bone texture per frame, on unit 13, at 3 texels per bone. Uniforms couldn't hold them within GL 3.3 limits, and a texture also allows instancing.
- **Meshes:** bone ids and weights (vertex attributes 6–7) are uploaded once per shared mesh. Each entity keeps only its pose.
- **Instancing:** instanced skinned draws carry a per-instance bone offset (attribute 15), in every lit and shadow pass.
- **Limits:** a skeleton can have at most 256 bones (`Animators.MaxGpuBones`).
- **CPU fallback:** `Animators.Skinning = Cpu`, or chosen automatically when a skeleton is over the bone limit, the model brings its own shader, or a custom `.vert` doesn't call `yetiDeform`.
- **Free units for custom renderables:** texture units 5..12.
- **Measured:** 300 robots take 3.64 ms per frame on the GPU, against 172.9 ms on the CPU.
- **Review notes (M16):**
  - **Event timing:** each frame's event span is bounded by the times the clock actually stored, which removes double fires and skips caused by float rounding. An event at the very end of a looping clip fires only when playback reaches it, never on the first frame. Zero-length clips fire their events once.
  - **Shadow atlas:** if allocation fails, the tile size halves (down to 256 for cascades and 128 for local lights). The atlas is limited to `GL_MAX_TEXTURE_SIZE`, and a new requested size retries.
  - **Skinned poses** are keyed by the full entity, not just its id.
  - **Auto-batching** applies only to shaders whose `matView` and `matProjection` are active.
  - **`#include`** expands only on real directive lines.
  - **`PostEffect`** copy semantics are documented, and editor "+ Add" creates an enabled effect.

## D-057: M17 Gameplay toolkit (2026-12-18)
- **Scope:** the maintainer chose M17 to be a gameplay toolkit: character controllers, animation state machines and IK, and the navigation package deferred in D-032.
- **Navigation:** it is an opt-in package, `Yeti.Navigation`, and stays headless, as D-032 sketched. It uses DotRecast (zlib license) for navmeshes and grid A* for 2D, and it only answers path queries and steers agents. AI behaviour stays in game code, following rule 10.
  - **New dependency:** DotRecast. The maintainer approved it by choosing this scope.
- **Animation parameters:** they live in a headless Core component. Client animation graphs read them, so shared gameplay code (and servers) can drive animation without referencing Client.

## D-061: M18 Outdoor worlds and action toolkit (2026-12-18)
- **Why:** the maintainer wants a third-person or top-down action RPG set in a big forest, with NPCs. The gap analysis was split by rule 10: the engine provides mechanisms, and the game decides policy and content.
- **Engine (Phase A):** terrain, dense-instance rendering (LOD, impostors, alpha cutout), a scatter brush for any mesh, chunk streaming, and sky/atmosphere.
- **Engine (Phase B):** generic camera rigs with occluder cutaway, root motion, retargeting, ragdolls, hitbox/hurtbox events, an interaction helper, world-space UI, rich text, grid widgets, localization, trails and mesh particles, audio zones, material tags, and a profiler.
- **Optional packages (Phase C):** `Yeti.AI` (behaviour tree, utility AI and perception runtime) and `Yeti.Dialogue` (graph asset, runner and editor).
- **Stays in game code:** combat rules, quests, inventory and stats logic, NPC behaviours, and specific content.
- **"Foliage" means:** dense-instance rendering plus the scatter tool. It applies to any repeated mesh: trees, rocks, props or debris.
- **Open-world streaming:** D-043 ruled it out. This revises that to a lightweight chunk-streaming *helper* on top of linked scenes, not a full world-partition system.
- **Proof:** a new `samples/Forest` vertical slice.
- **Order:** M18 starts after M17 merges.

## D-058: Kinematic character controllers (2026-12-18, M17)
- **Moving a controller:** `CharacterController2D/3D` move only through an immediate call, `PhysicsWorld2D/3D.Move(entity, delta, sideEffects)`, which returns `CollisionFlags` the same tick.
  - Why immediate, not an intent the physics step consumes: prediction replay (D-033) re-runs predicted systems but never the physics step.
  - A replay needs only the transform position plus the transient `CharacterControllerState`. Pass `sideEffects: false` during replays to skip pushes and events.
- **One motor for both:** a single shared motor runs on each backend's shape casts: depenetrate, then move up, sideways (slide, slope, step) and down, then snap.
- **Collisions:** each controller gets a kinematic body, so raycasts, triggers and other bodies see it.
- **Hit events:** `ControllerHit` is raised inside `Move`. This is an exception to D-047, which raises collision events after the physics step.
- **Game logic:** gravity, jumping and speeds stay in game code. `JumpAssist` is optional.
- **Bepu workaround:** every 3D controller sweep covers at least 1 m and ignores hits past the asked-for distance, because Bepu's convex-versus-mesh sweeps miss triangles on very short sweeps.

## D-059: Animation graphs and IK (2026-12-18, M17)
- **Parameters:** `AnimationParameters` is a fixed 16-slot plain-data Core component. Fixed slots rather than an array let it replicate with the field codec.
  - Triggers are counters. Each client consumes them locally and never writes back.
  - Triggers already set when a graph starts count as consumed.
- **Graphs:** an `AnimationGraph` is a client data asset (`.animgraph.data.json`). It is compiled per graph and clip set into a shared plan, and the runtime state lives per entity.
  - Layers are override or additive, each with a mask, and blend in parent-relative space.
  - State machines support any-state, exit time, crossfades and interruption rules.
  - Blend trees: 1D, 2D directional and 2D cartesian, with synced time.
- **Pose pipeline:** the GPU and CPU skinning paths share one managed pose. CPU skinning receives it through a one-keyframe raylib clip.
- **Events:** within each layer, only the state being transitioned to fires events. Inside a blend tree, only the heaviest clip fires.
- **IK:** two-bone and look-at goals are separate entities that name the character. They run after posing and before skinning. Foot placement uses a raycast callback the game supplies.

## D-060: Navigation package (2026-12-18, M17; implements D-032/D-057)
- **Packaging:** `Yeti.Navigation` depends only on Core and uses DotRecast 2026.3.1 (zlib). Physics integration lives in a separate optional bridge, `Yeti.Navigation.Physics3D`, so neither Navigation nor Physics3D depends on the other.
- **3D navmesh:** tiled, baked in the background and applied in `First`.
  - `.navmesh` is a versioned Yeti binary format, validated before anything is allocated.
  - `NavObstacle` carves by rebuilding only the tiles it touches.
- **2D:** grid A* with a preallocated node pool, which can sync from a `TileMap2D`.
- **Agents:** they output `DesiredVelocity`; `MovesTransform` lets them move themselves (off by default). Path planning has a per-step budget.
  - Avoidance uses Detour's velocity-obstacle sampler with priorities. `DtCrowd` isn't used because it allocates every update and owns agent positions.
- **AI decisions** stay in game code (rule 10).

## D-062: M17 review fixes and the thread-safety audit (2026-12-18)
- **IK:** IK and skinning run in `PostUpdate` (`AnimatorSkinSystem`, at `SystemOrder.Late`), on render matrices. Feet and targets therefore agree with what is drawn.
  - The sampled pose is restored before IK, so IK never stacks frame on frame.
  - Non-finite IK inputs are ignored.
- **Blending:** graph crossfades and blend trees blend parent-relative, the same as layers.
- **Platforms:** the platform's carry is swept through the motor. A move beyond `MaxPlatformCarry` (1 m in 3D, 64 px in 2D) counts as a teleport, and the controller lets go.
- **Nested moves:** a `Move` called from inside a `ControllerHit` handler is allowed. Each move raises its hits from its own slice of the hit buffer.
- **Navigation:**
  - `Use`, `SetData` and `Clear` supersede a pending bake.
  - `.navmesh` loading checks that the tile grid matches the bounds, that tiles are unique and within the grid, and that every index is in range. Tile slots are allocated per stored tile.
  - Agents with avoidance turned off are still avoided by other agents.
- **Thread-safety audit:** about 170 static members were inventoried. The racy editor caches are now thread-safe. Settings that are intentionally process-wide are documented in the testing guide: `TileGrid.MaxCells`, `SpriteClip.MaxNames`, `GameTypes.Resolver` and `SceneValueConverters.Register`.
  - `tests/Yeti.Stress.Tests` runs 12 Apps in parallel, both in-process and in fresh host processes. With the `SceneSchema` fix reverted, it caught that race 3 times out of 3.
- **Allocation tests** measure several windows (`tests/Shared/Allocations.cs`), so one-off JIT tiering work doesn't make them flaky.
- **Test runs:** one full run takes about 75 s. Normal changes get 1 run locally, concurrency fixes get 3–5, and CI runs the suite twice on `main`.

## D-063: Heightfield terrain (2026-12-18, M18 phase A; implements D-061)
- **Data:** `TerrainData` is headless plain data in Core (`Yeti.Terrains`): heights, up to 8 splat layers and the chunking that rendering, collision and editing share. Saved as a versioned binary `.terrain` asset; the `Terrain` component's entity position is its corner (rotation and scale are ignored).
- **One set of triangles:** sampling, raycasts (`TerrainQueries`), Bepu collision (a static mesh per chunk, rebuilt only where edited) and navmesh bakes (`TerrainNavGeometrySource`, no physics needed) all use the same two triangles per cell, so what stands, walks and is drawn agree.
- **Rendering:** its own `TerrainKind`, one renderer item per chunk; heights in a float texture read by the vertex shader; distance LOD with stitched seams (`TerrainRendering.LodDistance`, `MaxLod`); the surface shader includes the engine's lighting, so terrains get every light, shadow, fog and the hemispheric ambient. Replaceable through `TerrainRendering.Shader`.
- **Integration:** a chunk is an ordinary item, so layer masks, `Camera3D.LayerCullDistances` and decal receiving (`RenderLayer` 0, in `Decals.ReceiverLayers` by default) apply per chunk. `EditorSurfaces` includes terrains (`IncludeTerrains`, on by default) and `ScatterPlacement.OnTerrain` places scatter on them.
- **Editor:** sculpt (raise, lower, smooth, flatten, set height) and paint brushes in a Terrain panel, one undo step per stroke; `TerrainBrushes` gives games the same operations.
- **Not done:** no caves or overhangs, no terrain streaming (several terrain entities side by side instead), no geomorphing between LOD levels.

## D-064: Dense instances and scatter (2026-12-18, M18 phase A; implements D-061's "foliage")
- **LOD:** a `LodGroup` (up to four mesh or model levels) next to a `MeshRenderer` or `ModelRenderer`; each camera picks a level by screen size (or distance), with hysteresis or a crossfade band, in the lit and shadow passes. `Lods` holds global switches (enable, bias, force a level).
- **Impostors:** an optional last level, a billboard card baked at runtime into an atlas (`Impostors`), never culled by size; impostor shadows are configurable.
- **Alpha cutout and two-sided:** `Material.AlphaCutoff` and `TwoSided`, cut out in the shadow pass too.
- **Scatter:** `ScatterData` (Core, `Yeti.Scatter`) holds instances (position, rotation, scale, prototype) in square chunks, in a versioned binary `.scatter` file, not one entity each. `ScatterRenderer` culls per chunk, then per instance (frustum, prototype `DrawDistance`, the camera's per-layer distance), picks LOD per instance and draws instanced.
- **Placement:** `ScatterPlacement.Place` is the brush's deterministic rule set (density, spacing, yaw, scale, slope, height, offset) with a surface probe; `OnTerrain` probes terrains. The editor's scatter brush paints and erases onto `EditorSurfaces` (meshes, models, terrains, game hooks).
- **Collision and navigation:** `ScatterColliders` (Physics3D) streams static colliders near `ScatterFocus` entities; `ScatterNavGeometrySource` bakes every instance's collider, streamed in or not.
- **Not done:** octahedral impostors, alpha-to-coverage, GPU culling, per-instance animation or tint.

## D-065: World streaming, sky and atmosphere (2026-12-18, M18 phase A; revises D-043 as D-061 planned)
- **Streaming:** `WorldStreamer` (Core, headless) loads and unloads the cell scenes of a `StreamingWorld` data asset by distance to `StreamingSource`s, through additive `SceneManager` loads, with hysteresis and per-frame budgets; `Events` reports loads, unloads and failures. Servers can `LoadAll`. Cells remember nothing: per-cell state is game policy.
- **Scale:** `Camera3D.LayerCullDistances` limits draw (and shadow-casting) distance per render layer, for every kind of renderable. No occlusion culling and no origin shift: the guide recommends staying within about 8 km of the origin.
- **Sky:** a `Sky` component on a camera draws a procedural, panorama or cubemap background first in `DrawView`, its sun from the shadow-casting light; it can drive fog and the new hemispheric ambient (`Lighting.GroundAmbient`, uniform `ambientGround` in `yeti_lighting.glsl`).
- **Time of day:** `TimeOfDay` (Core, one `Hours` value) plus a `DayCycleProfile` data asset drive the sun, ambient, fog and sky colours; how time advances is the game's choice.
- **SSAO:** a `PostProcess.Ssao` pass on the scene's depth texture (the post buffer now has a sampleable depth), half resolution and bilateral blur by default.
- **Decals:** forward depth-reconstruction box decals, as `Decal` components or a pooled, allocation-free `Decals.Spawn`. The opaque pass splits into receivers (`Decals.ReceiverLayers`), then decals, then non-receivers; while any decal exists, window cameras render through the post buffer for a depth texture.

## D-066: Animation and combat building blocks (2026-12-18, M18 phase B)
- **Root motion:** extracted on the client into Core's `RootMotion` component, then consumed once per fixed step, so total distance doesn't depend on frame rate.
  - Modes: expose only, move the transform, or move a `CharacterController3D`.
  - Servers extract none, so authoritative movement comes from gameplay code.
- **Retargeting:** rotation-based through `HumanoidRig` maps, with rest-pose correction and hip-height scaling. Plans are cached per clip set and rig pair.
- **Ragdolls:** built in Physics3D from the skeleton and an optional `RagdollProfile`.
  - The bodies drive the pose through Core's `SkeletonPoses`.
  - `Collider3D.Group` keeps a ragdoll's own limbs from colliding.
  - Get-up is game policy; `TryGetInfo` gives the hook to match a get-up animation.
- **Hit reactions:** `PlayOneShot` with an envelope on an additive layer.
- **Combat and interaction:** plain math in Core (`Yeti.Combat`, `Yeti.Interaction`), with no physics bodies.
  - Each victim gets one hit per hitbox window, delivered to systems and scripts.
  - Animation events such as `hitbox_on:x` and `hitbox_off:x` toggle hitboxes.
  - Servers use `AnimationTiming` and `ClipPlayhead`, which apply the client's event rule. `EventTiming` moved to Core for this.
  - Damage, line-of-sight policy and prompts are game code.

## D-067: UI building blocks (2026-12-18, M18 phase B)
- **World-space UI:** a `UiWorldAnchor` component on ordinary UI elements, projected at the end of PostUpdate through the main camera.
  - Occlusion is a hook the game wires to a raycast.
  - `FloatingText` is a pooled resource for floating damage numbers.
- **Rich text:** opt-in, parsed without allocation straight from the string. The tags are `<b> <i> <color> <size> <icon> <link>`, and `<<` escapes a literal `<`. Bold and italic are faked when no font variant is registered.
- **Slot grids:** `UiSlotGrid` only provides the mechanism. It pulls contents from `IUiSlotSource` and raises events; the game decides what moves.
- **Localization:** headless, in Core. There is one `.strings.json` table per locale, read through the `Localizer` resource, with a documented subset of CLDR plural rules. Right-to-left text and shaping are out of scope.

## D-068: Cameras, effects, audio zones and the profiler (2026-12-18, M18 phase B)
- **Camera rig:** `CameraRig` runs in PostUpdate after transform propagation and writes the camera's final matrices before UI anchors read them. Collision uses a cast hook the game supplies.
  - **Occluder fade:** objects between camera and target fade out through a dither in the lit shader. Cutaway groups use `OccluderVolume`. Shadows are kept.
- **Effects:** trails are CPU-built ribbons on the client. Mesh particles are drawn instanced.
- **Reverb:** raylib exposes no per-bus effect send, so reverb is Yeti's own DSP on the final mix and applies to everything, music included.
- **Surface materials:** headless `ushort` ids on colliders and terrain layers. The `.terrain` format is now version 2.
- **Profiler:** `FrameProfiler` lives in Core so servers can profile too. It times each system and costs nothing when off. GPU timer queries go through `rlGetProcAddress`. It exports Chrome trace files.

## D-069: AI runtime package (2026-12-18, M18 phase C)
- **Package shape:** `Yeti.AI` is opt-in, headless, and depends only on Core.
- **Behaviour code belongs to the game:** behaviours are game classes, registered by name or type name. Their parameters are typed public fields, filled from the asset.
- **Assets:** behaviour trees (`.bt.data.json`) and utility brains (`.utility.data.json`) are hot-reloaded data assets.
  - Each is compiled once per asset object and shared between agents. Each agent's state lives in `AIAgents`, and ticking allocates nothing once warm.
- **Aborts:** conditional aborts follow Unreal's model. Blackboard conditions re-check only when their key's version changes.
- **Perception:** sight cone, hearing and memory, over a spatial grid with a per-step budget. Line of sight is a game hook with the same delegate as `InteractionFinder`.
- **Movement:** goes through an `IMover` interface. The `Yeti.AI.Navigation` bridge provides `NavAgentMover`, following the same direction as D-060.
- **Determinism:** a seeded `AIRandom` per agent, and an AI clock that sums fixed steps.
- **Editor:** `Yeti.AI.Editor` adds a Behaviour Tree panel and a perception gizmo through `EditorExtensions`.

## D-070: Dialogue package (2026-12-18, M18 phase C)
- **Package shape:** `Yeti.Dialogue` is opt-in, headless and Core-only. Presentation (`Yeti.Dialogue.Client`: `DialogueBox` and `SpeechBubbles`) and the editor panel (`Yeti.Dialogue.Editor`) are optional, so games can replace the presentation.
- **Format:** a data asset with seven node kinds. The runtime compiles it per asset instance, and a hot reload continues by node id.
- **Expressions:** a hand-written, bounded language that can reach only dialogue variables and registered functions. It never runs arbitrary code.
- **Variables:** three scopes (conversation, speaker and global), saved as plain JSON through `SaveGames`. Quests stay in game code, reacting to Event nodes and flags.
- **Sessions:** deterministic (`random()` is seeded and nothing reads the clock). Several can run at once.
- **Events:** dialogue events go to `runner.Events` and to participants' scripts.
- **On servers:** the server owns the session, and the client mirrors it with `Resume`/`Apply`.
- **Editor:** the panel saves a diff-friendly layout with one node per line. Undoable edits from editor extensions go through `EditorContext.RecordAssetEdit`, now the single API for this (the AI and Dialogue packages were merged onto it).

## D-071: M18 review fixes (2026-12-18)
- **Rendering:**
  - Terrain GPU data is shared per `TerrainData`, while placement and settings are kept per entity.
  - Terrain and sky textures are sampled through GL sampler objects, so shared textures are never modified. Before GL 3.3, the old mutation is kept as a documented fallback.
  - Impostors are rebaked when the source asset's revision changes, and freed when it unloads. At most `Impostors.MaxBakesPerFrame` (default 2) are baked per frame; until then the last mesh LOD draws.
- **Occluder fades:**
  - They are per camera (each focus has a viewer bit). A camera can opt out with `Camera3D.IgnoreOccluderFades`.
  - `CutawayDistance` cuts away objects close to the lens instead of dithering them.
  - Scatter instances can fade too (`FadeAsOccluder`).
  - The dither uses interleaved gradient noise, decorrelated from the LOD crossfade's. The crossfade codes are exact complements, so no pixel is drawn twice.
- **Transparency rule:** an object is transparent when its alpha is below 255 and it has no alpha cutoff. Meshes, models, LOD and animated kinds all use the same rule.
- **Dialogue events:** read with a `DialogueEventCursor` through `ReadEvents`. Last frame's events stay readable, so each reader sees every event exactly once, whatever its phase.
- **Untrusted data:** the `.terrain` payload size is checked before any allocation (`AssetConfig.MaxTerrainSamples`, default 4097). Behaviour trees are capped at `MaxTreeDepth`, default 128. Localization format widths are capped too.
- **Streaming:** a frame with no streaming source changes nothing.
- **Controllers and nav agents:** they may be children, including inside linked prefabs. They work in world space and write back local transforms. If the parent moves, the child goes with it as an unswept teleport.
- **Scatter colliders:** they use hysteresis (`UnloadRadius`), a spawn budget per step, and follow when their field moves.
- **AI:** separate seeded random streams for each tree and brain.
- **Renames:** `DayCycleGradient` and `DayCycleCurve` (was `ColorGradient`/`FloatCurve`), and `CreateEntity` now takes up to 8 components.
- **Defaults changed:** the F1 overlay starts hidden. The reverb hook is reference-counted across Apps.
- **Per-instance values on linked prefabs:** these come from a component on the link root, not from overrides (D-043 stays).
- **Known follow-ups:**
  - Forest still logs one "simulation fell behind" at startup, caused by world setup and the physics build on the second frame. The engine's first-frame exemption doesn't cover the first fixed steps.
  - With decals present, window cameras still go through the post buffer (documented, can be overridden).

## D-072: Code standards (2026-12-18)
- **Why:** the maintainer asked that the code follow Microsoft's .NET coding standards, that every public member be documented, and that the code be formatted and readable.
- **Rules:** the `.editorconfig` is the authoritative rule set: formatting, `using` order, naming (PascalCase; `I` and `T` prefixes; `_camelCase` for private fields and private mutable statics; PascalCase for internal fields, static readonly fields and constants), `var`, expression bodies and pattern matching.
- **Analyzers:** the SDK's built-in analyzers run in every build, at `AnalysisLevel=latest-recommended` with `EnforceCodeStyleInBuild`, and warnings count as errors everywhere.
  - Rules that don't suit a game engine are turned off in `.editorconfig`, each with a one-line reason. For example: public fields on ECS components (CA1051), `ConfigureAwait` in a game loop (CA2007), and seeded game randomness (CA5394).
  - There are no third-party analyzer packages; adding one needs the maintainer's approval (rule 8).
- **Docs:** every public member in `src/` and `samples/` needs an XML doc comment (CS1591). By house style, parameters may be described in the summary's prose with `<paramref>` rather than separate `<param>` tags.
- **CI:** CI runs `dotnet format Yeti.slnx --verify-no-changes`. `AGENTS.md` has a "Code standards" section.
- **Proposed, not done:** renaming the public `Bt*` types in Yeti.AI to `BehaviourTree*`. It would break the public API, so it waits for the maintainer's decision.

## D-073: Render and platform backend abstraction (2026-12-19, M19)
Groundwork for SDL3 GPU in M20. Full design: `docs/design/backend-abstraction.md`. The maintainer accepted every recommended default (Q1–Q11) and allowed SIL OFL 1.1 for bundled fonts (the editor's Font Awesome icons) only.

- **Why:** to add a modern GPU backend (SDL3 GPU: Vulkan first, later D3D12/Metal) without forking the engine, and with no public API or visual change for games.
- **Layers** (all internal):
  - **GPU device:** `IGpuDevice` and `ICommandList`, shaped like SDL3 GPU.
    - handles with generations and deferred destruction
    - immutable `PipelineDesc` objects, cached by value
    - explicit render passes with load/store ops and a scissored `ClearRect`
    - one uniform block per program, written by member name and pushed per draw
    - a per-frame transient ring; uploads only outside passes
    - asynchronous readback and timestamps
  - **Platform services:** `IPlatform` (window and surface, input source, clipboard, cursor, time, audio).
  - **CPU importers:** image, font, model and animation importers, separate from GPU upload.
  - **Above the device:** Yeti's `Batch2D`, `Batch3D`, `TextRenderer` and `MeshDraw` replace raylib's immediate drawing and `DrawMesh`.
- **Recording:** the contract is record-then-submit. The GL backend executes each call immediately; SDL3 replays the frame with one leading copy pass. A region may be written at most once before it is read in a frame, and `RecordingDevice.Validate` enforces this in CI.
- **Conventions:** C# keeps OpenGL clip space and `RenderPass.Projection` is unchanged. `GpuConventions` covers the off-screen Y flip, the clip depth range and the `gl_FragCoord` origin. Shaders reach them through `yeti_platform.glsl`. SDL3 vertex shaders get a z fixup, so depth buffers hold the same values on both backends.
- **Shaders:** GLSL 330 stays the source language, for the engine and for users. M19 adds:
  - explicit attribute locations
  - a table of logical texture units (the documented unit numbers stay the contract)
  - `main` wrapping
  - variant keys

  M20 compiles to SPIR-V with glslang's relaxed Vulkan rules, with SPIRV-Cross for reflection (both pending approval). Varying locations come from a per-program name table, and engine shaders and published games are precompiled.
- **Packages:**
  - `Yeti.Backend`: the contracts, the recording/null backends, and the public opaque `ClientBackend`
  - `Yeti.Backend.Raylib`: raylib window/input/raudio, the rlgl/GL 3.3 device, the raylib importers
  - `Yeti.Client`: backend-agnostic; references the raylib backend as the default
  - `Yeti.Editor`: its own ImGui renderer and platform on the device; rlImGui-cs removed

  Only `Yeti.Backend.Raylib` references Raylib-cs, and CI checks this.
- **Selection:** `WindowConfig.Backend` (null means raylib). It is additive, so games, templates and samples don't change. `RaylibInputPlugin` stays public, on top of a new `InputBackendPlugin`.
- **Proof:** deterministic golden screenshots (fixed delta, `--smoke-frames`) compared before and after each step; Forest `--smoke-flow`; benches within 5 %; command-stream snapshots in git.
- **M20 scope:** SDL3 window, input and GPU (Vulkan), plus a C# glTF/OBJ importer. Audio and the image, font and animation decoders stay on raylib's CPU code. SDL3 has no timestamp queries, so the GPU profiler reports "n/a" there.
- **Addendum (S4):** resources can be created and uploaded at load time, outside a frame (`IGpuDevice.Upload*`). GL runs these immediately; SDL3 submits its own copy command buffer. Uploads during a frame still go through the command list before passes, and `RecordingDevice` flags load-time uploads made while a frame is open (`LoadUploadInsideFrame`). GPU work stays on the main thread; workers only decode and convert. Transitional: `GpuInterop` holds the device process-wide until S11.
- **Addendum (S5):** during the transition, uniforms are applied immediately and keep raylib's per-site binding behaviour (`SetShaderValue` vs `rlSetUniform`; this mattered at the 1-LSB level). Epoch rule: the device never trusts uniform or sampler state across a hand-back to raylib. Each material texture binds to the unit its sampler reads (1..4) from the `TextureUnits` table.
- **Addendum (S6/S7a):**
  - 2D is a port of raylib's rlgl batch (`Batch2D`, `TextRenderer`), pixel-identical, and `BlendState.Alpha` uses raylib's `BLEND_ALPHA` factors.
  - 3D cameras draw on the device in sections: render passes that keep the target's contents, where the first clears the viewport with a scissored `ClearRect`, and 2D in world-space stages draws inside the open section.
  - `MeshDraw` reproduces raylib's `DrawMesh` uniforms bit for bit, and instances come from the transient ring with `firstInstance`.
  - During the transition, the code that sets raylib up declares raylib's GL state (`RaylibGlState`), so the GL device never calls `glGet` within a frame (each call is a driver sync costing 200–300 µs); Debug devices check the declaration.
- **Addendum (S7b):** each shadow atlas is one depth-only pass, cleared by its load op, with tiles drawn as viewports. Atlases are never flipped: shaders read them through `yetiNdcToUv`, which the M20 SDL3 definitions must cover. Depth pipelines have no colour writes or blending. Kinds still on raylib re-declare raylib's state per tile through `RedeclareRaylibState`.
- **Addendum (S7c):** skinning data is uploaded in `Phase.Render` at `SystemOrder.Engine`, before any pass, once per frame. Bone indices and weights share one interleaved stream per mesh (locations 6/7, stride 20), because there are at most 8 vertex streams. The CPU fallback (`CpuSkinning`) is a C# port of raylib's `UpdateModelAnimation`, which the self-test checks bit for bit. For M20: `UByte4` needs a uint input or must be widened on upload.
- **Addendum (S10):** the editor draws ImGui on the device with its own `ImGuiRenderer` and `ImGuiPlatform`, and rlImGui-cs is removed. An `ImTextureID` is a `GpuTexture` handle value. Font Awesome 6 Free Solid is embedded under OFL and its licence ships in the package. One raylib site remains in the editor, the AssetInspector model preview, and it moves in S11.
- **Addendum (S7d):** `Batch3D` is the rlgl batch with 3D positions, with raylib's rmodels shapes ported. The decal depth copy is a `CopyTexture` between camera sections, and the impostor bake uses camera-style device passes with `SetView` per tile. All shadow casters (terrain, scatter, LOD and impostors, mesh particles, skinned) draw in the device atlas pass, and raylib keeps only fallbacks.
- **Addendum (S8/S9):**
  - Surfaces name their pass, and a first-use clear is a load op.
  - The post chain is device passes drawn with `Batch2D`.
  - Screenshots come back through `Readback` and are encoded in C# (`PngEncoder`).
  - GPU timers use `Timestamp`, and GL timestamps don't take the context from raylib.
  - `BeginRenderPass` always binds its framebuffer.
- **Addendum (S11, the cut-over):**
  - Only `Yeti.Backend.Raylib` (and its parity tests) references Raylib-cs; `tools/check-sdk-boundary.ps1` and a test check every project.
  - Render targets, the HDR scene buffer, shadow atlases, decal copies and impostor atlases are device textures (`DeviceTarget`). No raylib draw fallback is left: outside a camera or atlas on the device, nothing draws.
  - The GL device owns the context's state: no hand-offs or declared raylib state. It forgets its cache at each frame start and after a raylib load (`InvalidateState`). The window starts and presents frames (`IWindowSurface.BeginFrame`/`Present`); the window clear is the frame's first device pass.
  - CPU importers (`IAssetImporters`, from `ClientBackend.CreateImporters`): images, fonts and the built-in font (copied when the window opens), glTF/OBJ models (meshes copied out and uploaded by the client; textures adopted by the GL device), animations, primitive meshes. Picking is a C# port of raylib's ray-mesh test.
  - A uniform push between frames is kept in the program's block and goes out with its next push in a frame.
  - The raylib parity self-tests (DrawMesh uniforms, UpdateModelAnimation, the 2D batch, raylib's location table) are retired: they proved the ports during the transition, and the goldens and command-stream snapshots (`tests/Yeti.Client.Tests/Snapshots`) guard them now.

## D-074: SDL3 GPU backend (2026-12-19, M20)
- **What:** `Yeti.Backend.Sdl3` implements the M19 contracts (`IPlatform`, `IGpuDevice`, importers) on SDL3's window, input and GPU API. The target is **Vulkan on Windows and Linux** only. D3D12 would need the closed-source `dxil.dll`, and Metal can wait until macOS is a target.
- **Approved dependencies** (the maintainer, 2026-12-19, AGENTS rule 8):
  - SDL3 with C# bindings
  - glslang (GLSL to SPIR-V)
  - SPIRV-Cross (reflection)
  - SharpGLTF (glTF import)

  The design spike pins the exact NuGet packages and native-binary sourcing; any package that isn't covered by these four needs approval again.
- **Selection:** opt in with `WindowConfig.Backend = Sdl3Backend.Create()` (a direct `Yeti.Backend.Sdl3` reference). Raylib stays the default until the SDL3 backend matches the raylib goldens within a documented tolerance.
  - *Note (M23a): raylib stayed the default after M20 reached that parity, and stays the default at M23a's merge (native Vulkan is opt-in). D-077 defers the flip to native to M23b B0a, once native is at or below SDL3 (D-077's "Default backend, corrected" note).*
- **Carried from the D-073 addenda:**
  - SDL3 Y and depth conventions, through `yeti_platform.glsl` and a vertex z fix-up
  - atlases are never flipped, and `yetiNdcToUv` covers them
  - `UByte4` bone indices need a uint input or widening on upload
  - no timestamp queries ("GPU n/a")
  - a C# glTF/OBJ importer, and the backend's own default font
- **Addendum (M20 design spike; the maintainer accepted every recommendation 2026-12-19: the package set, with `Vortice.SPIRV` counted under SPIRV-Cross and Mesa lavapipe and the validation layers counted as CI tools; raylib kept for audio and image/font decoding on SDL3; Q4–Q6 and Q8–Q10).**

- **Packages:**
  - `SDL3-CS` 3.4.20 + `SDL3-CS.Windows`/`.Linux` 3.4.20 (stable SDL 3.4.20)
  - `Glslang.NET` 1.2.0
  - `Vortice.SpirvCross` 1.7.0 (+ `Vortice.SPIRV` 1.0.7)
  - `SharpGLTF.Core` 1.0.7
  - A `buildTransitive` target prunes natives to win-x64 and linux-x64.
- **Conventions (corrects the carried D-073 items):** SDL3 keeps GL's framebuffer layout.
  - Vertex shaders negate clip Y and get the z fix-up.
  - Pipelines invert the front face.
  - The window renders to a back buffer that is blitted to the swapchain with a vertical flip.
  - `GpuConventions` on SDL3 is `(OffscreenFlipY true, ClipDepthZeroToOne true, FragCoordOriginTopLeft false, FlipClipY true)`; `yeti_platform.glsl` is GL's; raw `gl_FragCoord` works.
- **Shaders:**
  - Both stages are linked in one glslang program (relaxed rules), giving one std140 block shared by both stages (vertex set 1 / fragment set 3, slot 0) and name-matched varyings.
  - Samplers bind by logical unit, ascending per stage; units shared by several samplers alias one binding; sampler arrays are split.
  - `UByte4`/`UShort4` inputs are `uvec4` with a widening macro.
  - Uniform blocks are capped at 16 KB.
  - Compiled at run time with a persistent cache, plus a checked-in, CI-verified seed of the engine's default programs.
- **Device:**
  - Commands are recorded and replayed at `EndFrame`: uploads and the transient ring in one leading copy pass; copies, mipmaps and readbacks in place.
  - Load-time uploads are batched into their own command buffer.
  - `ClearRect` is a clear-quad pipeline (colour in fragment slot 1), folded into the load op when it covers the target at the start of a pass.
  - Per-instance streams are offset by `firstInstance`, and SDL gets `first_instance = 0`, so `gl_InstanceID` matches GL.
  - No timestamps.
- **Platform and importers:**
  - SDL3 window and input.
  - Audio, images and fonts stay on raylib's CPU code through `Yeti.Backend.Raylib`.
  - glTF and animations through SharpGLTF, OBJ in C#.
  - The default font and primitive meshes are C# ports, shared in `Yeti.Backend`.
- **Proof:**
  - goldens on the same machine within: ≤ 0.5 % of pixels over 3 LSB, mean ≤ 0.5 LSB, no 8×8 block over 25 %
  - a Linux CI job on lavapipe with validation layers, compared run to run
- **Addendum (M20 S1):**
  - Varyings match by name only through Glslang.NET's GLSL I/O mapper (`MapIO(mapper, resolver)`); the plain `MapIO()` maps each stage on its own, in declaration order.
  - Reflection counts only the samplers and uniform bytes each stage actually uses.
  - Shaders come from the embedded seed (18 engine programs, `tools/sdl3-shader-seed --verify`) or the per-user disk cache, keyed by both sources, the options, the tool versions and `ShaderAbi`. Otherwise they compile at run time.
  - Editor shaders are left out of the seed, so they compile on first use.
- **Addendum (M20 I1):** the default font (`DefaultFont`) and primitive meshes (`MeshGen`, including par_shapes and the MSVC `qsort` it relies on) are byte-identical C# ports in `Yeti.Backend`, and both backends now use them, so neither reads back from GL. The SDL3 glTF importer ports raylib's `LoadGLTF`/`LoadModelAnimationsGLTF` and is bit-identical on every sample model. SharpGLTF is used only for the container (buffers, views, images), because its checks reject files cgltf accepts. OBJ is a C# port of tinyobj and raylib's `LoadOBJ`.
- **Addendum (M20 G1):**
  - `Sdl3GpuDevice` sits on `ISdlGpu`, a seam with one member per SDL call; the tests use a fake.
  - Load-time uploads go in their own command buffer, at most `DeviceOptions.LoadBatchBytes` (64 MB) per batch.
  - Pipelines are cached for each sample count.
  - A stale handle binds white, and an unbound unit reads 1×1 (0,0,0,1).
  - The vertex defaults stream has pitch 0, with white for `vertexColor`, as raylib's `DrawMesh` uses.
  - The clear quad pushes its colour to fragment uniform slot **0**, not slot 1 as the design said, and the next draw re-pushes its program's block.
  - The shader cache directory is public as `WindowConfig.ShaderCacheDirectory`: null means per-user, and "" turns it off.
  - `MaxTextureSize` is assumed to be 8192, because SDL 3.4 can't query it.
- **Addendum (M20 E1/Q1 and parity pass):**
  - **Backend choice:** `--backend raylib|sdl3` in the samples and YetiEditor (`YETI_EDITOR_BACKEND` carries it to child processes).
  - **New platform members:** `IPlatform.CursorVisible` and `SetTextInputArea`. `RaylibInputPlugin` is now `[Obsolete]`.
  - **No uploads inside a pass:** `RecordingDevice` also flags a buffer created with data mid-pass.
  - **MSAA resolve:** NVIDIA's OpenGL resolves the window's own multisample buffer in linear light, so the GL device renders into its own multisample back buffer and resolves it, giving the same plain average as Vulkan.
  - **Shared rendering fixes:**
    - Lines are drawn as one-pixel triangles on every backend.
    - The LOD and occluder dither is integer.
    - SSAO fades with fog visibility and where its radius is under a few pixels, and reads depth by whole texel. This fixed Forest's striped mountains.
    - With fog on, the sky below the horizon uses the fog colour; the new public `Sky.FogBelowHorizon` (default true) turns this off. This fixed the "bowls".
  - **Cross-backend result:** 12/14 goldens meet the tolerance rule, and 2D is identical. Forest's spawn and overview differ only by single-pixel ties on foliage and impostor edges, because of the flipped framebuffer layout. The maintainer accepted this. The raylib reference is now `yeti-goldens/baseline-m20`.
  - **Performance:** SDL3 runs Forest overview about 27 % slower than raylib; M21 profiles it.
- **Addendum (M20 review):** SDL 3.4's Vulkan backend binds only `MAX_UBO_SECTION_SIZE` = 4096 bytes of uniforms per stage (`SDL_gpu_vulkan.c`, release-3.4.20, lines 71, 5310 and 5429). This replaces the 16 KB cap above: each stage may read at most 4,096 bytes of its program's uniform block, and lit fits at every accepted `Lighting` setting (`LightUniformBudget`). Other review fixes:
  - **Shader disk cache:** entries carry a SHA-256 (format `YSC2`) and their contents are checked on read; an entry SDL rejects is recompiled once.
  - **SSAO:** depth reads are clamped to the texture. This changes the raylib output slightly at the screen edges, and the six affected `baseline-m20` scenes are refreshed.
  - **Native pruning:** it no longer touches raylib-cs, so macOS, win-x86 and browser keep their raylib natives.
  - **Importers:** they reject counts, indices and joints outside the file's data, cap clips at 600 s, and contain OBJ side files to their folder.
  - **Failed frames:** a failed SDL3 frame cancels or submits its command buffer and releases readbacks.

## D-075: M21 shipping essentials and rough edges (2026-12-20)
Design in `docs/design/shipping-essentials.md`.
- **Approvals given by the maintainer (2026-12-20, AGENTS rule 8):**
  - **Steamworks:** an exception for Valve's proprietary redistributable (`steam_api64.dll`, `libsteam_api.so`, `libsteam_api.dylib`). It is copied only from the developer's own Steamworks SDK folder into Steam builds' publish output, and is never stored in Yeti's repo, packages or CI artifacts. The binding is Yeti's own P/Invoke over Valve's C API, with no third-party binding. `Yeti.Steam` stays optional and safe on headless servers.
  - **macOS:** `SDL3-CS.MacOS` 3.4.20 (zlib), the macOS natives of the already-approved packages (Glslang.NET, Vortice.SpirvCross, Raylib-cs), and a `macos-latest` CI runner with Xcode tools. No Mac is available for a hands-on check, so macOS ships as **experimental**: CI builds it and checks its shaders, but nobody has seen it render.
  - **Textures and FBX (approved 2026-12-20):** BCnEncoder.Net 2.3.0 with CommunityToolkit.HighPerformance 8.4.0 (A1, build time only), a C# port of bcdec (A2, the CPU fallback for BC7) and ufbx v0.23.2 (A3, FBX to .glb at import; it ships only when a game opts into runtime FBX).
- **Rough edges:**
  - **Startup grace:** `AppConfig.StartupGraceFrames` (default 1) exempts startup catch-up from the "fell behind" warning.
  - **Scene ready:** `Scenes.LinksReady` lets saved state be applied after deferred linked content resolves.
  - **Scatter:** `ScatterPrototype.FadeDistance` fades instances out with the LOD dither.
  - **Entity builder:** `World.Build()` creates an entity with any number of components and tags.
  - **Change tracking:** `IChangeTracked` on `TileSet` bumps `Revision` after Inspector edits.
  - **Idle cleanup:** `IGpuDevice.CollectIdle()` frees destroyed objects while minimised. It is implemented for GL; SDL3 still needs its override. *Superseded: SDL3 implements it since M21 (the compressed-textures addendum below), and since M23a it has no default body, so every device must.*
- **Reverb send bus:** reverb zones now process only the sounds in them. Each voice sends by its own position, or by the listener's if it has none. `AudioPlayer.SetBusReverbSend` sets each bus's send: 1 for Master, Sfx and new buses, 0 for Music and UI. There is one shared reverb whose character follows the listener's zones. On raylib each sending voice gets a read-only tap (64 slots) feeding a sub-mix; past 64 sending voices, the extras stay dry.
- **Addendum to D-074 (M21 performance and CI):**
  - **Present mode:** without vsync, SDL3 uses mailbox, falling back to immediate. Windowed immediate cost about 0.3 ms per frame on NVIDIA/Windows.
  - **Window pass:** the last window pass resolves MSAA as it stores, and a clear-only window pass folds into the next one.
  - **Uniforms:** pushed only when their bytes change.
  - **Profiling:** `YETI_SDL3_PROFILE` is a diagnostic switch.
  - **Result:** Forest overview is now at or below raylib (medians 1.22 vs 1.36 ms per frame).
  - **Validation layers:** the lavapipe job's validation layers caught two cases of `VUID-…-Input-07904`. A mat4 input needs an attribute on each of its locations, and every declared vertex input needs one. Both are fixed: reflection now lists all declared inputs, and the shader ABI is 2.

- **Addendum (M21 crash reports):** `CrashReportPlugin` is on by default (`DefaultPlugins.CrashReports`) and configured through `AppConfig.CrashReports`. Where the build differs from design §2:
  - **Arming:** reporting arms on `App.Run` (`App.OnRun`), so tests that drive `Startup`/`Update` never install handlers.
  - **Report timing:** on .NET 10 the runner's `finally` (shutdown) runs before `AppDomain.UnhandledException`, so `App.Run` records the escaping exception with an exception filter and the report is written during shutdown, once.
  - **Session markers:** they are per process (`session-<pid>-<n>.lock` plus a memory-mapped `.ring`), so concurrent instances work.
  - **Folder:** `YETI_CRASH_DIR` overrides it, and the server Dockerfile sets it to `/data/crashes`.
  - **Upload hook:** `Action<CrashReports, CrashReport>`.

  Dumps are made by dbghelp on Windows and `createdump` on Linux; macOS writes none.
- **Addendum (M21 import, FBX and Steam):**
  - **`Yeti.Import`:** sidecar files (`.import.json`) and a SHA-256 import cache (`.yeti/import-cache`). Textures are encoded to KTX2 with BCnEncoder.Net:
    - BC7 for colour, BC5 for normals, BC4 for masks, BC1 where chosen
    - `_SRGB` formats when `srgb: true`
    - mips smallest first and aligned
  - **FBX:** `Yeti.Import.Fbx` converts FBX to `.glb` through a hardened C wrapper over the vendored ufbx v0.23.2. It writes the GLB itself; SharpGLTF is used only in tests. CI builds the natives from source (`build-natives.yml`) and none are committed yet. Runtime FBX is opt-in (`FbxRuntimeFiles`).
  - **Steam:**
    - **Platform interfaces:** `IAchievements` and `IRichPresence` are Core platform interfaces with no-op defaults.
    - **Binding:** `Yeti.Steam` is Yeti's own binding of 43 functions of Valve's flat C API. It is a graceful no-op without Steam unless `Required` is set.
    - **Cloud saves:** through `SteamCloudStorage : ISaveStorage`.
    - **Restart:** the restart path requests an exit at startup.
    - **Untested:** never run against the real Steam client. That is a human check (AppId 480, `YETI_STEAM_SDK`).
- **Addendum (M21 settings and rebinding):**
  - **Bindings:** they are public values (`InputBinding`/`InputControl`) with per-group conflicts (`ConflictGroup`; the UI's own actions are in `"ui"`). Rebinds save as changes from the defaults, per profile.
  - **Rebinding:** `InputRebinder` reports conflicts and the game resolves them; the default menu swaps.
  - **Graphics and audio settings:** they save only what the player changed and apply live, except MSAA and the backend, which wait for the next launch (`PendingRestart`).
  - **Quality tiers:** game-owned data feeding `RenderQuality`, whose defaults cap nothing.
  - **Backend crash guard:** a marker (`settings/backend-pending`) protects the backend choice. If a non-default backend never presents, the next launch falls back to the default. The internal `LaunchGuard.LastLaunchUnclean` is the seam for crash reports.
  - **Settings menu:** it binds named elements in the game's own layout (`SettingsMenuBinder`); `SettingsMenuLayout.Create` is the plain default. It has no scrolling, which is a UI limit.
  - **Forest:** its Esc menu demonstrates it.
- **Addendum (M21 compressed textures and streaming):**
  - **Formats:** BC1/BC4/BC5/BC7 on both devices, checked with `IGpuDevice.SupportsFormat`.
    - On GL, BC4/BC5 are core, BC7 needs BPTC or GL 4.2, and BC1 needs S3TC.
    - On SDL3, support comes from `SDL_GPUTextureSupportsFormat`.
    - Compressed textures are sampled only; `RecordingDevice` enforces this with `CompressedTexture` and `UnsupportedFormat`.
  - **KTX2:** a bounds-checked reader. When the device lacks a format, a byte-exact C# bcdec port (its licence ships in Yeti.Client) decodes to RGBA8 on the worker.
  - **sRGB:** sRGB variants upload as UNORM until M22.
  - **Redirects:** `ImportRedirects` lets a source asset load its import product under the source's key, from `assets/.yeti/imports.json` (`{version:1, redirects:{...}}`).
  - **Streaming:** `TextureStreaming` is off by default and works within a budget, re-creating textures with more or fewer mips on workers. A texture that no renderer reports is promoted to full detail, so 2D and UI are never blurred.
  - **Minimised windows:** SDL3's `CollectIdle` submits a fenced empty command buffer and never waits.
- **Addendum (M21 macOS, experimental):**
  - **Driver:** SDL's `metal` driver is used on macOS.
  - **Shaders:** SPIR-V is translated to MSL 2.1 by SPIRV-Cross at load, using SDL's Metal indices: texture and sampler i, uniforms in buffer 0, `stage_in` inputs and the `main0` entry point. The translator checks every index.
  - **Seed and cache:** the seed stays SPIR-V, with no MSL seed. The cache key includes the target language, and `ShaderAbi` is 3.
  - **Shared samplers:** samplers that share a binding become one Metal argument.
  - **Defaults stream:** it steps per instance on Metal, because Metal rejects a stride of 0.
  - **Packaging:** the osx-arm64 and osx-x64 natives are kept by default (`YetiSdl3NativeRids`).
  - **CI:** a `macos` job builds, tests the macOS natives, compiles all 23 programs' MSL with `xcrun metal`, and tries the self-test on Metal, marked skipped if the runner has no Metal device.
  - **Status:** experimental until a human check on a real Mac (MO4). MO3 (the `.app` bundle, signing and notarization) belongs to `Yeti.Build`.
- **Addendum (M21 publish pipeline):**
  - **`yeti-import`:** the tool ships in `Yeti.Import`'s `tools/` folder. `YetiImportAssets` runs before packing and writes `assets/.yeti/imports.json`. Templates default to `bc` compression for 3D and `none` for 2D and net.
  - **Decoders:** the texture decoders cover PNG and BMP only, because Raylib-cs builds raylib without JPG or TGA. Those files ship unchanged with a `YI004` warning.
  - **Steam:** `YetiSteamSdk` copies Valve's library into publish output only, and `steam_appid.txt` is excluded unless asked for. Headless servers reject `steam_api` unless `YetiSteamServer=true`.
  - **Backend guard:** it is linked to crash reports by process id and start time (`CrashReports.SessionEndedUncleanly`).
  - **Streaming budget:** it follows the quality tier (`QualityTiers.TextureBudgetBytes`).
  - **Device names:** devices report their real GPU name (`IGpuDevice.Description`).
  - **macOS:**
    - osx publishes produce `.app` bundles.
    - Signing is ad-hoc by default. Developer ID signing and notarization run with a hardened runtime, using the `allow-jit` and `allow-unsigned-executable-memory` entitlements.
    - Assets resolve to `Contents/Resources`, and the data folder is `~/Library/Application Support/<Name>`.

## D-076: M22 advanced visuals (2026-12-20)
Design in `docs/design/advanced-visuals.md`.
- **Human's answers (2026-12-20):**
  - **GL backend (D1):** features are split by what they need. Fragment-only features also run on raylib/GL 3.3: PBR, IBL, exposure, the filmic tone map, GTAO, bloom and depth of field. Features that need compute or storage buffers are SDL3 only: clustered lighting, GPU particles and foliage, volumetric fog, TAA and SSR. On GL those keep today's behaviour, and turning one on there logs one warning.
  - **Lighting (D2):** PBR (metallic-roughness, GGX) becomes the default 3D lighting. `Lighting.Model = Classic` keeps the pre-M22 look. The 3D goldens are re-captured once, after the maintainer looks at them.
  - **Showcase assets (D5):** CC0 only (Poly Haven, ambientCG), credited in `samples/Showcase/CREDITS.md`, at most 60 MB in the repo. Terrain, grass and particles are procedural.
- **Device contract (D3):** storage and indirect buffers, storage and 3D textures, compute shaders and pipelines (GLSL 450, ShaderAbi 4), compute passes that declare their writes, dispatch and dispatch-indirect, a loop of indirect draws, storage bindings in graphics stages, and the `GpuCaps` flags `Compute`, `StorageBuffers`, `IndirectDraws` and `Textures3D`. GL 3.3 reports none of these flags.
- **GPU cost without timestamps (D4):** SDL_gpu has no timestamp queries, so the showcase measures each feature with an A/B frame-time probe and labels it "frame time delta".
- **Out of scope:** ray tracing, mesh shaders, bindless resources and variable-rate shading belong to M23, a native Vulkan backend.
- **S1 addendum: SDL_gpu limits that later steps design around (commit 913ffde)**
  - **No texture is both sampled and storage-read in graphics stages.** `imageLoad` outside compute needs a Storage-only texture.
  - **A written buffer is ordered before one later use only.** SDL orders a compute write or upload before the buffer's first use, in this order: vertex, index, indirect, then graphics storage read. So:
    - indirect arguments live in their own `Indirect` buffer, never a transient slice;
    - a buffer has one consuming use in graphics, e.g. `Storage | Vertex` particle data read as instances.
  - **Storage buffers bind whole, with no offsets,** so there are no transient storage slices.
  - **Storage is read-only in graphics stages,** so there are no fragment atomics or per-pixel lists.
  - **Per-stage limits:** 8 storage buffers, 8 storage textures and 4 KB of uniforms.
  - **Indirect draws:** `firstInstance` is 0 and the draw count comes from the CPU.
  - **3D textures** can't be render targets, read back or copied.
  - The lavapipe job's `--device-selftest` runs the compute cases under validation layers.
- **S2/S6 addendum (merged e7b5a0b):**
  - **IBL:** octahedral 2D maps (the device has no cubemaps) in one Rgba16F atlas on texture unit 12, so custom renderables now have units 5–11. *Superseded by the S4/S5 addendum: units 9–11 carry the motion data, last frame's bones and SSR, so custom renderables have 5–8.*
  - **PBR defaults:** roughness 0.8, and `Ibl.MatchAmbient` on, which scales the sky's diffuse light to `Lighting.Ambient` so existing scenes keep their brightness. Lighting is done in linear space inside the lit shader.
  - **Probes:** each camera uses its 4 nearest probes.
  - **GPU particles:** opt-in per emitter (`ParticleSimulation.Cpu` by default, so existing scenes don't change). Each dependent dispatch runs in its own compute pass, because SDL doesn't order dispatches within a pass. Live counts are estimates, with no readback.
- **S3/S7 addendum:**
  - **Post stack:** for PBR 3D cameras, the post stack decodes the scene to linear light wherever it reads it (bloom, the exposure meter, DoF, the composite); the lit shader's encode stays. No-post, Classic and 2D cameras keep the pre-M22 path.
  - **Exposure:** metered in EV100, exposure = 0.18 / L · 2^compensation. A compute histogram on SDL3 from the High tier up; a fragment average on GL and lower tiers.
  - **Tone mapping:** `ToneMapper` gains AgX and an ACES fit. The default stays `None`.
  - **AO and DoF:** GTAO is `AmbientOcclusion`'s default method. DoF is capped to the Ultra tier.
  - **Post uniforms** are staged into the pass, because S1's recording device requires uniforms to be pushed inside a pass.
  - **Foliage:** `FoliageLayer` is a new procedural ring placement that reuses the scatter prototypes and brush rules. Painted `.scatter` data stays CPU-only. `FoliagePlacement` defaults to `Cpu`. Hi-Z culling uses last frame's depth, skips objects under 1 m, and is conservative at the screen edges.
- **S4/S5 addendum:**
  - **G-buffer-lite (SDL3, only when TAA or SSR is on):** two extra targets, motion (RG16F) and surface normal plus roughness (RGBA16F). Single-output shaders get zero writes to those targets injected, and `ClearRect` clears them to zero.
  - **Uniform budget:** per-frame motion data lives in a texture on unit 9, with last frame's bones on unit 10, because both stages share the 4 KB uniform block.
  - **SSR** feeds the lit specular one frame late through unit 11, rather than being composited in post.
  - **AA:** MSAA never applies to post-processed cameras, so TAA is compared against no anti-aliasing.
  - **Clustered lighting:** `ClusteredLightingMode` Off/Auto/On, Auto by default (on from the High tier). The cluster view lives in the storage header, not uniforms. The lit shaders read storage slots 13–15 on SDL3, so placeholders are always bound. Each cluster has fixed slots (128 by default).
- **S8/S9 addendum:**
  - **Volumetric fog:** off by default (`VolumetricFogMode.Off`, because fog is the game's look to choose). The volume reaches surfaces through storage buffer 12 (view header) and storage texture 12 (the integrated volume), filtered by hand, because every texture unit is already taken. `GpuCaps.StorageTextures3D` gates it, for Metal.
  - **Frame-time probe:** `FrameTimeProbe` is the public A/B probe (D4). It settles for 120 frames, then runs 6 alternating pairs of 60-frame windows, dropping 8 frames after each switch, and reports the median "frame time delta".
  - **Normal maps** rebuild Z from X and Y in the lit, terrain and decal shaders, so two-channel BC5 maps work.
  - **Showcase assets:** 20.1 MB of CC0 assets from ambientCG and Poly Haven. Textures are PNG because raylib rejects JPEG; publish compresses them to BC7 KTX2, 15.7 MB published. The `--golden night|dawn|rain` presets render at frame 120.
  - **SDL3 tests:** every SDL3 device test class runs in one non-parallel collection (`Sdl3DeviceCollection`).
- **S10 addendum (2026-12-20):**
  - **glTF colours:** `baseColorFactor` and vertex colours are linear in glTF. They are converted to display values once, at model load, because PBR decodes every tint, and the double decode turned amber robots orange.
  - **Goldens:** the maintainer approved the M22 re-baseline. The references are `m22-raylib`, `m22-sdl3` and `m22-showcase` in yeti-goldens. Cross-backend matches 13 of 14 scenes; `forest-overview` foliage shimmer is known noise.
  - **Look:** Forest and Sandbox3D switched from ACES to AgX, the maintainer's choice (ACES on linear light over-saturated browns). The engine default stays `ToneMapper.None`.
- **CI addendum (PR #11):** SDL_gpu's Vulkan backend binds read-only storage textures as sampled images. Lavapipe's validation layers caught VUID-07990, which NVIDIA's driver tolerates. The SDL3 toolchain now rewrites `readonly image*` declarations into `texture*` + `texelFetch`/`textureSize` (ShaderAbi 5), so shader sources keep the `imageLoad` convention. The device self-test now checks this path.
- **glTF colours under Classic (the maintainer's choice, 2026-12-20):** the glTF colour fix applies everywhere, PBR and `Classic`. glTF colours are now correct per the specification in both models. This is the one way `Classic` differs from the pre-M22 look: glTF models are lighter there. Documented in the rendering guide.
- **GTAO flicker addendum (2026-12-21, M23b):**
  - **Cause:** GTAO/SSAO ran after TAA from each frame's jittered depth with fixed per-pixel noise, so the occlusion on swaying grass and on every edge the jitter crosses changed frame to frame. In the Showcase's dawn meadow, 3.15 % of the lower half's pixels changed by more than 20 luma between still frames (native and SDL3 alike, since M22).
  - **Fix:** on cameras with motion vectors (TAA or SSR on), one more screen pass (`ao_temporal.frag`, after the blur) blends the occlusion with a per-camera history (RGBA16F at the occlusion's size: visibility, view depth, frames). The history is reprojected along the motion vectors and read with a bilateral 2x2 fetch, keeping only texels whose depth matches the surface in last frame's view. Where none match (a jittered edge or a disocclusion), it uses the plain bilinear history clamped to this frame's 3x3 occlusion. The history restarts on a cut, a reset, a resize or a gap. The flicker metric is now 0.09 %, below the ray-traced occlusion's 0.12 %. The pass costs 0.03 ms at 1600x900.
  - **Not chosen:** applying AO in TAA's input. It would also move the exposure meter, bloom, DoF and SSR inputs, and change what SSR and the history see.
  - **Setting:** `AmbientOcclusion.TemporalFrames`, default 8 (`DefaultTemporalFrames`). 1 is off, values ≤ 0 use the default (so a `default` struct accumulates) and values above 64 count as 64. Without motion vectors (GL, or TAA and SSR off) and under ray-traced occlusion nothing changes.
  - **Goldens:** only the Showcase moves (`m23b-gtao-showcase-{vulkan,sdl3}`, grass and contact shadows); no `capture-goldens.ps1` scene runs TAA or SSR.

## D-077: Renderer v2 on native Vulkan (2026-12-20, M23)
Design in `docs/design/native-vulkan.md`. The maintainer chose renderer v2 inside Yeti over a new Vulkan-first project: about 110k of the 165k engine lines don't depend on the GPU API.
- **Backends:**
  - **Native Vulkan** (`Yeti.Backend.Vulkan`) is primary on Windows and Linux, at contract v2's full tier.
  - **SDL3** is the portable path: macOS/Metal, and GPUs below the native baseline.
  - **raylib/GL 3.3 is frozen.** It keeps working and its M22 paths stay, but it gets no new features. New features have no GL or SDL3 path; they fall back to the M22 behaviour.
- **Contract v2 (internal):** Vulkan-native conventions with reverse-Z, a global bindless heap (classic descriptor indexing), buffer device addresses, one pipeline layout with 128 B of push constants, and per-draw data in storage. Graphics, compute, mesh and RT pipelines; direct recording; a timeline semaphore with 2 frames in flight, synchronization2 and dynamic rendering; GPU timestamps.
- **Render graph** in `Yeti.Backend`: passes declare reads and writes; barriers, transients, compute-pass splitting and timestamps are derived.
- **Migration:**
  - The native device first runs today's renderer through a temporary v1 shim, to reach parity.
  - A generic adapter runs v2's portable tier on the v1 devices.
  - Features move one at a time, and their SDL_gpu workarounds are deleted on the full tier.
  - The shim is removed at the end of M23b.
- **Approvals (2026-12-20):**
  - **Vortice.Vulkan 3.4.0** (MIT, managed only) and **Vortice.VulkanMemoryAllocator 1.9.0** (MIT, wraps VMA 3.4.0, small natives): the maintainer chose Vortice over Silk.NET.Vulkan 2.23 (no net10 build; 2.x in maintenance, 3.x has no Vulkan package yet).
  - **meshoptimizer v1.3:** not yet approved. It's needed at step A7, and asked for then.
- **The maintainer's answers:**
  - **Q1:** split into M23a (native device and render graph, bindless, core renderer, meshlets/mesh shaders) and M23b (RT shadows, reflections and AO, RT GI, VRS, the rest of the migration, the Showcase).
  - **Q4:** native Vulkan becomes the default on Windows/Linux from M23a's merge, once parity is proven. SDL3 is used on macOS and below the baseline; raylib only on request. (Deferred: native is opt-in at M23a's merge and the flip moves to M23b B0a; see "Default backend, corrected" below.)
  - **Q5:** GLSL 330 custom shaders keep working through M23, are deprecated in M23b with a migration guide, and are removed no earlier than M24.
- **Defaults taken (no objection):**
  - **Baseline:** Vulkan 1.3 + descriptor indexing + buffer device address + `drawIndirectCount`; mesh, RT and VRS optional.
  - **Goldens:** native goldens are re-baselined once, after the maintainer looks.
  - **Projects:** `Yeti.Backend.Vulkan` references `Yeti.Backend.Sdl3` (no split).
  - **CI:** pinned to `ubuntu-26.04` (Mesa 26.2.4 lavapipe: Vulkan 1.4, mesh, AS, ray query, RT pipeline; no VRS), with validation and synchronization validation.
  - **Tools:** lavapipe, the validation layers and the LunarG SDK are tools, not shipped dependencies.
- **First, a tech-debt cleanup** on the same branch: dead code, deprecated shims and stale docs from earlier pivots.
- **A3 addendum (v1 shim):**
  - **Conventions:** `VulkanGpuDevice` wraps the native device and implements v1 with SDL3's conventions and SPIR-V unchanged (flipped viewports, inverted front face, the back buffer blitted to the swapchain). Reverse-Z waits for v2.
  - **Binding:** SDL's set/binding layout, with texture units as per-draw sets and the uniform block in a dynamic-offset ring.
  - **Barriers:** conservative resting-layout sync2 barriers. The A4 render graph replaces them.
  - **Pipeline cache:** persistent, at `<shader cache>/vulkan-pipelines.bin`.
  - **Parity:** 14 of 14 goldens are identical to SDL3 (max 0). The Showcase shots differ only by GPU-foliage run-to-run noise, which SDL3 also shows against itself. Forest `--smoke-flow` passes natively.
  - **Performance:** the native backend is about 11 % slower than SDL3 on Forest overview (barriers and per-draw descriptor writes), with native GPU timestamps working.
- **A4 addendum (contract v2, render graph, adapter):**
  - **v2 contract and graph:** `IGpuDevice2`/`ICommandEncoder` and `GpuCaps2` (full and portable tiers) live in `Yeti.Backend/Gpu2`, the render graph in `Yeti.Backend/Graph`.
    - The graph folds a clear into the next pass's load op, culls passes nobody reads, and pools transients across frames, sharing one texture when lifetimes don't overlap (VMA memory aliasing is phase 2).
    - It derives sync2 barriers on the full tier, splits dependent dispatches on the portable tier, and records per-pass timestamps.
    - A steady frame's compile allocates nothing.
  - **Adapters:** `PortableGpuDevice` runs the portable tier on the SDL3, GL and shim v1 devices. Natively, the window's resolve and present run through the graph; the rest of the frame moves in A6.
  - **v1 islands:**
    - The graph imports textures in the shim's resting layout and returns them to it at island boundaries. Islands own whole targets, and a v2 load of an island-written target on the full tier is reported (`MixedRowOrder`).
    - v2 uploads reuse the shim's per-slot ring and pre buffer.
    - Timestamp capacity is the public `WindowConfig.GpuTimestampsPerFrame` (default 256).
  - **Interim:** v2 passes bind like v1 until A5. v1 programs keep standard depth until A6.
  - **Answers for A5:**
    - The bindless heap replaces per-draw sets in v2 passes; the shim keeps its sets for v1 islands until the shim is removed (B5).
    - `HeapIndex` comes from a device lookup, not from the handle.
    - The transitional v1 bindings stay on the encoder until A6 has moved the frame.
    - On the portable tier, push constants become members of the v1 uniform block (D4; ShaderAbi 6).
    - Acceleration-structure usages wait for B1.
- **A5 addendum (bindless, shader interface v2):**
  - **The heap:** one update-after-bind set 0 with sampled images, samplers, storage images and storage buffers; a texture uses the same slot in the sampled and storage arrays.
    - Freed slots are reused only after the timeline passes the frame that freed them; slot 0 of each array is a placeholder.
    - Defaults: 16,384 textures, 256 samplers, 4,096 buffers. When full, the device warns once and v2 shaders read slot 0.
    - `HeapIndexOf` is a device lookup, and storage buffers get device addresses.
  - **Shader interface v2:** a generated per-tier `yeti.glsl`.
    - Full tier: GLSL 460, SPIR-V 1.6, one layout (heap at set 0, frame constants at set 1, 128 B of push constants as 32 words with accessors), compiled by `NativeShaderCompiler`.
    - Portable tier: push and frame constants become uniform-block members, and heap reads map to units 0–7 and 4 storage slots per draw. ShaderAbi 6.
  - **Conventions:** `UseHeap` names resources by handle. Samplers are explicit heap indices. v2 pipelines invert the front face in Y-down passes, so `FrontCcw` keeps meaning counter-clockwise on screen.
  - **Native baseline** also requires `descriptorBindingUpdateUnusedWhilePending` and non-uniform storage indexing.
  - **Answers for A6:**
    1. **Reverse-Z for v1 programs in v2 passes:** the shim's upright variants use an inverted viewport depth range plus a flipped compare, so v1 depth becomes reverse-Z without shader changes, and v1 and v2 draws can share depth targets.
    2. **Per-draw data:** in storage, through a heap buffer index, on the full tier. On the portable tier (GL has no storage), the adapter writes per-draw data into the uniform block.
    3. **Depth textures sampled during a read-only depth pass** rest in `DEPTH_STENCIL_READ_ONLY_OPTIMAL`, which serves both sampling and a read-only attachment; one heap slot.
    4. **Settings and seed:** heap sizes become `WindowConfig` settings (rule 10). A native seed for full-tier engine programs arrives with A6 as engine shaders move to v2.
- **A6 addendum (frame on the graph):**
  - **Frame recorder:** `FrameRecorder` turns each frame's recorded device work into one render graph, declaring only resources written during the frame. On the full tier, off-screen and compute passes become real graph passes in v1 conventions, with barriers from the graph. On the portable tier every pass is an island, and the command stream is unchanged.
  - **Destruction:** handles destroyed while a frame records are freed after the graph runs.
  - **Settings:** heap sizes are public `WindowConfig` settings, and `native.shaderseed` holds the full-tier engine programs.
  - **Measured:** on GPU-bound scenes native is about 13 % faster than SDL3 (Showcase meadow 9.1 vs 10.5 ms). CPU-bound Forest is about 15 % slower, due to the shim's per-draw descriptor writes; A6b's per-draw storage and bindless remove those.
  - **Why A6b:** the core couldn't move feature by feature. Shared images (the shadow atlas, the IBL atlas, scene depth and HDR) would flip or break for v1 readers, so A6b switches a camera's whole chain at once.
  - **Answers for A6b:**
    1. The window and back buffer become graph resources, top-row-first on the full tier, presented without the flip.
    2. Per-draw records live in a per-frame storage buffer carved from the frame ring. Its heap buffer index and a draw offset go in push constants (A5 answer 2).
    3. v1 shaders that stay until B5 (foliage, particles, fog, decals, impostors and the rest) may get a small conventions define on the full tier (`YETI_V2_TARGET`: row order and reverse-Z), so they can read and write moved images.
- **A6b addendum (chain switch):**
  - **Native conventions:** v1 programs reach top-row-first memory through the renderer's flipped projection plus the shim's flipped viewport. v2 programs use upright viewports, and the shim picks per program, so both mix in one pass.
  - **Window and depth:** the window is a graph resource, presented and read back without a flip. Every v1 program is drawn reverse-Z by the shim, while C#, engine shaders and custom user shaders keep standard depth. `yetiDepth` decodes stored depth (identity on GL/SDL3), and `yetiFragCoord` keeps its GL meaning on the native window.
  - **Decided:**
    1. **Finite far plane:** while v1 islands share depth targets (until B5), v2 programs use the same finite-far reverse-Z projection as the shim's v1 mapping (stored = 1 − standard), not `GpuConventions2.Perspective`'s infinite far. Infinite far comes with B5.
    2. **Atlases:** shadow, IBL, probe and impostor atlases keep v1's unflipped layout and are read through `yetiNdcToUv`. When an atlas's writer moves to v2, `yetiNdcToUv` flips under `YETI_V2_TARGET` in the same commit.
    3. **Goldens:** the window-drawn native scenes (`bounce`, `sandbox3d-ui`, `forest-editor`) differ by MSAA and half-pixel ties on mirrored rows. They go into the one planned native re-baseline at A8, after the maintainer looks.
    4. **Timestamps:** the `WindowConfig.GpuTimestampsPerFrame` default rises from 256 to 512 (Showcase rain exceeded 256).
  - **Re-scoped:** A6 is split into A6b (chain switch, done), A6c (per-draw storage, mesh/lit and shadows on v2) and A6d (sky/IBL, terrain, 2D/text/UI, post core).
- **A6c addendum (mesh/lit and shadows on v2):**
  - **What moved:** on the native full tier, the built-in lit shader (static, instanced, GPU-skinned) and the shadow depth shaders (solid, cutout, skinned) are v2 programs. They read std430 per-draw records from a per-frame `RecordArena` (ring chunk heap index + record index in 2 push-constant words), with per-view lighting in set 1's std140 uniform block.
  - **Portable tier:** keeps the v1 path, so SDL3 and GL output is unchanged.
  - **Kept on v1:** custom user shaders, terrain, foliage, impostors and decals. `YETI_DEBUG_NO_V2_MESH=1` turns v2 off for A/B runs.
  - **Depth:** v2 draws in v1-convention passes take their depth from the pass and store exactly v1's finite-far reverse-Z (bit-exact, tested).
  - **Shader sources:** v1 compiles strip the `YETI_V2` branches, so v1 text and seeds are unchanged.
  - **Atlas layout** (refines A6b decision 2): an atlas flips only when all its writers have moved. `yetiNdcToUv` also maps camera images (SSAO, SSR), so the flip then uses a separate atlas-UV helper. The shadow atlas keeps v1's layout for now (terrain, foliage and impostors still write it).
  - **Measured:** Forest overview native 1.27 vs SDL3 1.18 ms (A6b: 1.51 vs 1.36). v2 replay saves 0.07 ms of CPU, but the v2 lit shader costs about 0.08 ms more GPU; tuning is left for later. Showcase is level (9.81 vs 9.76 ms).
- **meshoptimizer v1.3 approved (the maintainer, 2026-12-21, AGENTS rule 8):** MIT. Vendored C source built per RID by `build-natives.yml` (the ufbx route) and used at import time only, to build meshlets and cone bounds (A7).
- **A6d addendum (terrain, sky/IBL, post core, 2D on v2):**
  - **What moved:** on the native full tier, terrain (and its shadow casters), the camera sky, the IBL capture and filter, probe face resampling, the 13 post screen passes, the exposure and SSR kernels, and Batch2D's default shader (sprites, text, UI, shapes, lines) are v2 twins. The Hi-Z kernels stay v1 until B5 (shared with GPU foliage).
  - **Record families:** terrain, sky and IBL families extend the mesh record and use MeshDraw's writer. Batch families are generated from each program's v1 declarations.
  - **IBL atlas:** keeps v1's layout. All its writers are v2 twins, but they draw in v1-convention passes.
  - **Bit-exactness exceptions:** twins that read loop bounds or constants from storage may differ by one rounding step (one fp16 step in the IBL bake, ±1 LSB on blooming particles); tests allow 1 step on ≤0.1 %.
  - **A/B switches:** `YETI_DEBUG_NO_V2_{MESH,TERRAIN,SKY,POST,2D}`, or `YETI_DEBUG_NO_V2` for all.
  - **Compute passes:** each dependent dispatch keeps its own graph pass on the full tier, since the graph's barriers do the ordering.
  - **Measured:**
    - Goldens: SDL3 and raylib identical. Native within 1 LSB on 4 Forest scenes (embers, fireflies).
    - Forest overview: native about 0.1 ms slower on the CPU than A6c (batch v2 path, to tune later). SDL3 is 1.18 ms.
    - Showcase is level.
- **A7 addendum (meshlets):**
  - **meshoptimizer:** v1.3 (commit `9e1f07b`), vendored with SHA-256 pins behind a checking C wrapper (`yeti_meshopt`) and built per RID by `build-natives.yml`. It ships only in `Yeti.Import`.
  - **Import:** the meshlet stream is a GLB extension (`YETI_meshlets` v1, used but not required), with 64 vertices / 124 triangles, cone weight 0.25. FBX output carries it too (`FbxProcessor.Version` 2). Meshes without it get meshlets built at load on the native tier.
  - **Drawing:** the task shader does frustum and cone culling. The mesh stage mirrors the vertex shader and reuses the lit and shadow fragment shaders, bit-exact. Eligible draws are static, opaque, ≥ 256 triangles, single or instanced.
  - **Default:** `MeshletRendering.Mode` is `Off` (opt-in), a deviation from the design's `Auto`. On the Showcase meadow meshlets cost 0.3–1.9 ms of extra camera-pass GPU time without Hi-Z. The Showcase turns them on to compare.
  - **Deferred to M23b B0:** two-pass Hi-Z occlusion (to avoid popping), the compute + `drawIndexedIndirectCount` fallback for GPUs without mesh shaders, then reconsidering the default.
- **A7b addendum (validation and performance):**
  - **Validation fixes:**
    - Our glslang reuses a block's `ArrayStride`-decorated array type for local arrays of the same shape (`VUID-StandaloneSpirv-None-10684`). `SpirvLayout.Fix` moves those variables to undecorated copies (native compiler and module creation), and tests validate every native program.
    - Fragment programs with G-buffer outputs get one module per attachment count, with unused outputs made private.
    - lavapipe reads push constants as zero when no stage reads offset 0, so the self-test lays its words out to avoid that.
    - The CI step now matches `Vulkan Validation:` and `Validation Warning`. Before, the native backend's messages went unnoticed since A6.
  - **Measured** (interleaved, 720p, medians):
    - Forest: native 1.58–1.71 vs SDL3 1.33–1.47 ms.
    - Showcase meadow: on par within noise (9.77 vs 9.64 ms).
    - Native is GPU-bound. With v2 off it matches SDL3; at 320×180 it beats SDL3 (0.97 vs 1.10 ms).
    - The gap is the v2 twins' fragment stage: 77–88 storage-buffer loads per pixel where v1 reads uniforms, about +0.08 ms each for lit and terrain.
  - **The maintainer's rule applied:** native stays opt-in (`--backend vulkan`) at M23a's merge, and SDL3 stays the default. The fragment-path redesign (per-draw uniform data for the fragment stage, combined image-sampler heap slots, texel-fetch shadow taps) is M23b B0a. The default flips there, once native is at or below SDL3.
- **Default backend, corrected (2026-12-21):** the default is still **raylib**. `ClientPlugin.DefaultBackend()` never flipped after M20, and the D-074 note says raylib stayed the default. The A7b addendum's "SDL3 stays the default" should read "the default stays raylib". Native Vulkan is opt-in at M23a's merge. B0a revisits the default for Windows/Linux once native is at or below SDL3 (D-077 Q4: native default there; SDL3 on macOS and below the baseline). The settings menu now labels the two Vulkan paths "Vulkan (SDL3)" and "Vulkan (native)".
- **M23a merged (2026-12-21, PR #12):** the maintainer approved `yeti-goldens/m23a-vulkan` as the native golden reference. It differs from SDL3 only in edge ties in the three window-drawn scenes.
- **B0a addendum (v2 fragment path; default flip, 2026-12-21):**
  - **Draw records are uniform blocks** at set 2, binding 0, std430 (`uniformBufferStandardLayout`, now in the baseline), bound per draw at a 256-byte-aligned dynamic offset into the frame ring. They're at set 2, not set 1 binding 1, so each ring chunk's single uniform set serves frame constants and records even when they're in different chunks. Task, mesh and compute stages read the record through its buffer device address (push words 0–1).
  - **Combined image-sampler slots** at heap binding 4, fixed at 16,384 (glslang's I/O mapper rejects an unsized combined-sampler array), made per (texture, sampler) on first use.
  - **Texel-fetch shadow taps** on the native tier, bit-identical on the reference GPU.
  - **Measured** (interleaved medians, RTX 4060 laptop):
    - Forest overview: native 1.55 vs SDL3 1.61 ms at 1600×900; 2.52 vs 2.73 ms at 1080p.
    - Showcase meadow, meshlets off: 11.84 vs 12.25 ms.
    - Remaining v2 cost on Forest: about 0.07 ms GPU, resolution-independent.
  - **D-077 Q4 applied: native Vulkan is the default** on Windows/Linux when `WindowConfig.Backend` is null. SDL3 is used below the baseline, without a driver, and on macOS; raylib only on request.
    - One internal `DefaultBackend` factory serves `ClientPlugin`, importers and `ClientBackends`, which registers vulkan, sdl3 and raylib.
    - `Yeti.Client` references all three backends (compile-private), so games ship their natives. SDL3 still uses raylib for audio and decoding (audit E1).
    - Showcase meshlets are opt-in (`--meshlets on`) until B0's Hi-Z.
  - **Goldens:** the machine's display scaling changed after the M22/M23a references, which shifts the UI size in the 7 `sandbox3d-*`/`forest-editor` scenes on every backend. The unchanged pre-B0a build captured today matches B0a's captures, so `m23b-b0a-{raylib,sdl3,vulkan,showcase-vulkan}` are the references from here.
- **Default backend chain (B0a fix, 2026-12-21):** this replaces the B0a addendum's "SDL3 is used below the baseline, without a driver, and on macOS".
  - **The chain:** the default is decided once per process, before the window opens. Native Vulkan when a GPU meets the baseline; else SDL3 when SDL's own device check passes (below the baseline, and on macOS with Metal); else raylib (no Vulkan driver: VMs, remote desktop, old GPUs, CI's software GL). One log line says which and why.
  - **The checks are the gate:** native failing on the window still falls back to SDL3 on the same window; SDL3 failing after its check passed stops with SDL's error, since raylib needs its own window.
  - **Explicit backends are never switched.** A settings-menu choice goes through the crash-loop guard, which falls back to this chain. `ClientBackends.Default` names the chosen backend.
  - **Found by CI:** after the flip, GL-only runners crashed at startup.
- **B0 addendum (meshlet tuning, 2026-12-21):**
  - **Two-pass Hi-Z per camera:**
    - Each camera keeps a per-meshlet visibility history. The early pass draws what was visible last frame. A pyramid is built from depth (the foliage Hi-Z kernels, capped at 11 levels), then a late pass tests everything, draws the newly visible meshlets and updates the history.
    - First frames and camera cuts (10 m / 45°) draw everything early. The pyramid is skipped below `OcclusionMinMeshlets` (2048). Shadows, probe bakes and draws that don't write depth stay one-pass.
    - Render passes may now declare storage-buffer writes.
  - **Compute fallback** (`meshlet_cull.comp`, compiled at run time) culls into `drawIndexedIndirectCount` commands for full-tier GPUs without mesh shaders. Shadows keep the classic path.
  - **Cofactor normal matrix** on v2 only.
  - **Measured:**
    - Meadow 66 % occluded yet +0.4 ms GPU; huts about -1 ms with overlapping ranges; Forest on par.
    - The pyramid costs about 0.065 ms per camera; meshlet shadows about +0.04 ms.
    - `MeshletRendering.Mode` stays `Off` (opt-in).
  - **Follow-ups:**
    - Keep the classic path in shadow passes.
    - Measure the fallback on a GPU without mesh shaders.
    - An import-on-build target if Debug should use imported meshlets.
- **B1 addendum (acceleration structures, 2026-12-21):**
  - **Barriers:** structures are handles whose storage buffer is their graph identity, with global memory barriers. The device orders structure work the graph can't see (before a pass's first build, bottom level before top level, writes visible at the end of the pass).
  - **Ray queries** reach the top level by device address in push words (`yetiPushTlas`), with no descriptor.
  - **Compaction** never waits; a driver reporting no saving (lavapipe) counts as compacted.
  - **Materials:** one bottom level serves every material through per-instance `ForceOpaque`/`ForceNoOpaque`. Instance masks: 1 opaque, 2 alpha-tested, 4 transparent, 8 terrain.
  - **`RayTracing` defaults:** `Mode` Off, 250k triangles per frame build budget, compaction on, 65,536 max instances, a top-level rebuild every 30 refits, LOD 0, terrain step 1, foliage up to 0.05 per m² (trees, not grass).
  - **Not included:** skinned meshes (vertex-shader skinning leaves no buffer to build from; needs compute skinning and per-instance refits) and per-camera occluder fades.
  - **Measured** (RTX 4060):
    - Forest: 7 bottom levels, 134k triangles, 1.24 ms, first frame only.
    - Showcase: 22 bottom levels, 162k triangles, 1.58 ms.
    - Memory after compaction: 9.0 → 3.7 MB and 10.9 → 4.4 MB.
    - Top-level refit 0.02–0.05 ms per frame; rebuild 0.15–0.32 ms.
  - **Known issue:** a 16-bit index fetch reads whole words, so an odd index count reads 2 bytes past the buffer. Index buffers get rounded up to 4 bytes in B2.
- **B2 addendum (ray-traced shadows, occlusion and reflections, 2026-12-21):**
  - **Settings:** `RayTracing.Shadows`, `.AmbientOcclusion` and `.Reflections`, each with a mode (`Off`, `Auto`, `On`). `Auto` follows the quality tier: shadows and occlusion at High and Ultra, reflections at Ultra. Nothing traces unless `RayTracing.Mode` is `Auto`, and that defaults to `Off`. Each effect falls back to its M22 version with one log line where the device can't trace rays.
  - **Shadows** are a variant of the built-in lit and terrain shaders (`YETI_RT_SHADOWS`):
    - the sun is a disc and point and spot lights are spheres, sampled with blue noise that changes every frame;
    - the sun's visibility is shared across the 2×2 quad by fine derivatives;
    - cut-out pixels `demote` instead of `discard`, so the quad's derivatives stay defined (the device enables `shaderDemoteToHelperInvocation`; elsewhere `YETI_DISCARD` is `discard`);
    - the shadow maps still render for the shaders that keep them (custom shaders, grass, impostors, fog).
  - **Occlusion** replaces GTAO and SSAO in a compute pass at half resolution, with a 16-frame history that resets on camera cuts, then GTAO's bilateral blur.
  - **Reflections** replace SSR, also in compute. Hit shading is simplified: base colour, the sun with a shadow ray, and the ambient.
  - **Index buffers** are rounded up to whole words (the B1 known issue).
  - **Measured** (RTX 4060 Laptop, Showcase at dawn, 1600×900, one interleaved round of `YETI_DEBUG_GPU_PASSES=300`):
    - shadows: no measurable change in the camera pass;
    - occlusion: 0.12 ms, and GTAO no longer runs;
    - reflections: 0.09 ms, and SSR's 0.12 ms no longer runs;
    - all three: +0.6 ms frame total (13.82 → 14.42 ms).
  - **Goldens:** with ray tracing off, native captures match B1 (13/14 identical; `forest-editor` differs only in the FPS readout). `lit.frag`'s discards now go through `YETI_DISCARD`, so GL's shader text (and the preprocessing hash test) changed, but GL's captures are identical to B1's.
  - **Open look questions (for the maintainer):**
    - Ray-traced occlusion doesn't see grass, so meadows are brighter than with GTAO. Proposal: combine it with screen-space occlusion.
    - Culled or faded objects can leave occlusion blobs.
    - Alpha-tested tree shadows are scratchy without TAA.
    - Proposals: a depth prepass for a real shadow denoiser, and skipping sun cascades when every receiver traces.
  - **Found while checking (not B2):** after a restart, Windows ran raylib's OpenGL on the Intel UHD iGPU (driver 31.0.101.5187). There every 3D scene is black, with B1's code too, and GL timestamps are read too late for the graph self-test. The B2 checks set a temporary per-app GPU preference (removed afterwards). Logged as a follow-up.
- **B3a addendum (ray-traced global illumination, the mechanism, 2026-12-21):**
  - **Settings:** `RayTracing.GlobalIllumination` (`RayTracedGlobalIllumination`), mode `Off`/`Auto`/`On`; `Auto` runs at Ultra only (`RenderQuality.RayTracedGlobalIllumination`), and only while `RayTracing.Mode` is `Auto` (default `Off`). Defaults: probes 2 m apart, 32 × 8 × 32 of them (64 × 16 × 64 m), 64 rays per probe per frame, hysteresis 0.97, intensity 1, multi-bounce 1, normal bias 0.1 m, view bias 0.3 m, rays 100 m long, `Anchor` null (the first 3D camera drawn each frame). Ranges throw `ArgumentOutOfRangeException`. SDL3, raylib and GPUs without ray queries keep the image-based ambient, with one log line.
  - **Technique (DDGI-style):**
    - the volume is centred on the anchor in whole cells and stored toroidally (a world cell's slot is the cell mod the counts), so scrolling resets only the probes that wrap;
    - two compute passes once per frame, at the first 3D camera, outside any pass: the rays (spherical Fibonacci, rotated per frame), then a blend with one workgroup per probe;
    - hits are shaded like B2's reflections: base colour, the sun with a shadow ray, plus last frame's probe irradiance at the hit (multi-bounce through the feedback), faded to the sky outside the volume. Misses take the IBL sky light, matched to the ambient as the lit shaders match it, or a dome of the hemispheric ambient. A back face of a one-sided surface returns black and a negative distance;
    - atlases: Rgba16F octahedral irradiance tiles (6×6 plus a mirrored 1-texel border) and distance-moment tiles (14×14 plus a border; distances clamped to 1.5 cell diagonals), blended with the hysteresis. Border texels compute the value of the texel they mirror, so no extra pass is needed;
    - sampling is a variant of the built-in lit and terrain shaders (`YETI_RT_GI`, no ray queries needed; with ray-traced shadows it combines into a third variant). It takes the 8 surrounding probes with trilinear, wrapped-backface and Chebyshev weights (cubed, crushed below 0.2), after a normal and view bias. It replaces the diffuse indirect term of the PBR model and fades to it over the outermost cell. Specular, Classic shading, grass, impostors and custom shaders are unchanged.
  - **Measured** (RTX 4060 Laptop, Showcase at dawn, 1600×900, `YETI_DEBUG_GPU_PASSES=300`, one interleaved round):
    - probe rays 0.39 ms, probe update (blend) 0.68 ms;
    - camera pass 12.70 → 13.37 ms (the 8-probe lookup);
    - GPU total 13.84 → 15.65 ms; frame 14.44 → 15.94 ms (+1.5 ms).
  - **Look (B3a):** in the Showcase's huts view the change is subtle. The plinth's shaded front and the bottoms of the spheres get warm bounce light from the sunlit ground. The rough red sphere becomes more saturated, which is partly self-lighting from probes next to it (a DDGI leak). Huts change by under 1 %. The meadow is grass (foliage shader) and doesn't take GI. There is no visible noise or flicker in the still frame.
  - **Goldens:** none captured. GI is off by default, and with it off nothing changes: the variant is compiled only when a camera samples the volume, and the new `yetiGi*` view constants are zero. Changes outside the variant: the `YETI_RT_GI` blocks in yeti_lighting.glsl (GL's preprocessing hash updated; GL output unchanged), the seeds rebuilt, and `--rt on` in the Showcase now includes GI.
  - **Open questions (B3b):**
    - self-lighting and leaks near objects and thin walls: probe relocation or classification, and tuning the biases and the Chebyshev weights;
    - spatial denoising, and probes updating in subsets to cut cost;
    - the blend's cost (`pow` per ray and texel; one workgroup per probe);
    - emission, point lights and grass don't light the probes;
    - the look on the Showcase and Forest at dawn, for the maintainer;
    - validation layers aren't installed on this machine, so the B3a validation run had no layers (no errors logged).
- **B3b addendum (ray-traced GI, quality and cost, 2026-12-21):**
  - **Fixed rays:** a quarter of each probe's rays (16 of 64; at least 4, at most 32; none when both features are off) are an unrotated spherical Fibonacci set, traced only about a cell far (1.5 cell diagonals) and not shaded. They don't feed the probe's light; they drive relocation and classification, so a static scene gives a steady answer.
  - **Probe states:** a third compute pass (`rt_gi_probes.comp`, one invocation per probe, between the rays and the blend) writes a probe-data texture (Rgba16F, one texel per probe: the offset in meters, the state). Relocation and classification follow RTXGI's DDGI (Majercik et al. 2021): mostly back faces (over `BackfaceThreshold`, 0.25), it moves past the nearest one by half the clearance; a front face closer than `ProbeClearance` (0.25 of the spacing), it moves towards the farthest front face if that is the other way; otherwise it eases back; a move past `MaxProbeOffset` (0.45 of the spacing) is refused. Off: inside geometry, or no front face within its cell on each axis. States: 0 off (traces only its fixed rays, isn't blended, lights nothing), 0.25 waking (it turned on but was only partly traced), 0.5 on and starting again (blended without history), 1 on. `ProbeVolume.Relocate`/`Classify` are the tested C# mirror.
  - **Sampling** uses the relocated positions, skips probes that are off, adds DDGI's 0.001 floor on the trilinear weight, and falls back to the usual ambient when no probe around is on. The atlas sizes come from the counts (no texture size query per fetch) and the slots are dynamically uniform (no `nonuniformEXT`). Biases and the Chebyshev weight were checked, not changed: 0.1 m and 0.3 m are within DDGI's recommendation for a 2 m spacing (about 0.09 and 0.36), and no blotches or leaks showed.
  - **Cost:** the blend no longer surveys rays per workgroup (that serial part was about 0.2 ms), computes border texels once (from shared memory), weights visibility by squaring instead of `pow`, and stops at once for probes that are off. `UpdatePeriod` (1..8, default 1) updates an interleaved 1/N of the probes per frame; when the volume didn't move only that subset is dispatched, and probes that wrap always update at once. The hysteresis applies per update.
  - **Emission:** `RayTracingSurface.Emission` goes into the records' last two words as half floats (`RayTracingRecord.Emission0/1`, formerly padding); a probe ray's hit adds it (`Emission`, default true). From `Material.EmissiveColor × EmissiveIntensity` or a model's emissive factor; emission maps aren't read. Point and spot lights at hits: not done (no clusters in the kernels), noted in the guide.
  - **Measured** (RTX 4060 Laptop, Showcase at dawn, 1600×900, `YETI_DEBUG_GPU_PASSES=300`, one interleaved round, `--rt off` vs `--rt gi`): probe rays 0.18 ms, states 0.01 ms, update 0.24 ms (B3a: 0.39 + 0.68); camera pass 12.18 → 12.66 ms (+0.49, the 8-probe lookup); GPU total 13.35 → 14.31 ms (+0.95); frame 13.85 → 14.65 ms (+0.8). Exploratory, `UpdatePeriod` 2: rays 0.12, update 0.13 ms.
  - **Flicker** (Showcase `--rt off|gi --window 1280x720 --no-panel --smoke-frames 200` vs `201`, rows 400+): off 0.092 % of pixels change by more than 20 luma, mean 1.045; GI 0.092 %, mean 1.043. `UpdatePeriod` 2: 0.091 %, mean 1.043. GI adds none.
  - **Look** (`yeti-goldens/m23b-b3b-gi`): in the huts view GI changes 0.5 % of pixels by more than 8 (the dawn preset 0.3 %). The plinth's front gains about 9 % from the ground's bounce, its top 4 %; the huts don't change. The rough red sphere is still redder than with GI off (its red channel ×1.47, B3a ×1.49). A debug output of the probes' irradiance shows the same, untinted light on all five spheres (within about 3 % in hue): the sphere takes about 1.6–1.9× the image-based ambient because the sunlit plinth and ground bounce onto it, not because it lights itself; relocation and classification barely change it (no probe sits inside it). No leaks, blotches or noise. Forest in the woods (`YETI_DEBUG_RT_EFFECTS=gi --view forest --hour 7`): shaded ground and the skinned robot (which takes GI but doesn't block rays) are darker under the canopy, mean brightness −5 %; the overview shows no change (its camera is above the 16 m-tall box).
  - **Goldens:** none. GI is off by default; with it off the variant isn't compiled and the view constants' `yetiGi*` are zero. The seeds were rebuilt because `yeti_rt.glsl`'s record names changed (the records' layout didn't).
  - **Validation:** with the layers installed (`VK_ADD_LAYER_PATH`), a Debug Showcase `--rt on` run of 120 frames logged "validation on" and no messages.
  - **Not done:** a probe debug view (spheres shaded by irradiance) and spatial denoising (not needed: no noise measured).
  - **Fixed in passing:** the ray tracing guide's B3a section had Latin-1 `×` bytes; now UTF-8.
- **B4 addendum (variable-rate shading, 2026-12-21):**
  - **Contract v2:** `TextureFormat.R8Uint` and `TextureUsage.ShadingRate` (native only; GL and SDL3 report the format unsupported), `RenderPassDesc.ShadingRate` / `GraphPassBuilder.ShadingRate` (graph usage `ShadingRateAttachment`: its own layout `FRAGMENT_SHADING_RATE_ATTACHMENT_OPTIMAL`, stage and access, render passes only, R8Uint only, one per pass, an error without VRS, a conflict with any other use in the pass), `ICommandEncoder`/`ICommandListV2.SetShadingRate(rate, combiner)` (default no-op: the portable tier and the v1 shim ignore rates and images). Caps: `GpuCaps2.ShadingRateTexelSize` (16 clamped to the device's range, power of two; below 8 no VRS), `ShadingRates` (from `vkGetPhysicalDeviceFragmentShadingRatesKHR` at 1 sample), `ShadingRateMinMax`. The probe now also needs pipeline rates and R8_UINT with FSR-attachment, storage and sampled features.
  - **Native device:** with VRS every graphics pipeline has the dynamic fragment shading rate and the dynamic-rendering FSR-attachment flag. Each pass starts at 1×1 with combiners (KEEP, MAX); MIN/MAX fall back to REPLACE without non-trivial combiners, and everything is KEEP in a pass without an image.
  - **Driver quirk (found by the new self-test):** NVIDIA 560.94 on the RTX 4060 reads the image of a dynamic-rendering pass **without a depth attachment** as zeros and zeroes it; with depth it works. The device attaches an image only to passes with depth (every camera pass has one); the self-test's passes have depth. Validation (and synchronization validation) report nothing either way.
  - **Client:** `VariableRateShading` resource: `Mode` Off (default)/Auto (Low and Medium tiers, `RenderQuality.VariableRateShading`)/On; `Aggressiveness` 0.5; `MaxRate` 2×2; sources `Contrast`, `Motion`, `Fog` on, `ScreenEdges` off (`EdgeStart` 0.7); `SkyRate` and `ParticleRate` 2×2; `Source` (`ShadingRateSource` writes a ±2 bias per tile through `ShadingRateTiles`). One log line where it is wanted but can't run. A/B switch `YETI_DEBUG_VRS`, debug view `YETI_DEBUG_VRS_VIEW`.
  - **Rate image** (`vrs_rate.comp`, one 8×8 workgroup per tile, before the camera's scene pass, from last frame's colour, motion vectors and depth still in the camera's targets): contrast per axis (mean luminance step, or a quarter of the largest so one sharp edge keeps the tile fine, against 0.2–2 % of the tile's perceptual brightness, relaxed by motion; half rate's error ≈ half a step, quarter ≈ 2.13× that), motion (6–24 px/frame), fog transmittance at the tile centre (15–45 %, skipped for tiles with a sharp edge), the vignette, the bias; per axis the coarsest, clamped, then no axis more than one level coarser than the other. Off-screen 3D cameras only; the first frame of a camera (or after a resize) has no history. `ShadingRateMath` is the tested C# mirror.
  - **Full rate kept:** depth (rasterization is per pixel at any rate), `Draw`'s 3D commands (debug shapes, billboards, text: KEEP 1×1), and every pass after the scene pass (no image, 1×1). Motion vectors and the SSR surface repeat over coarse fragments: accepted, since the coarse tiles are the flat, fast or fogged ones.
  - **Measured** (RTX 4060 Laptop, Showcase at dawn in the mist, 1600×900, `YETI_DEBUG_GPU_PASSES=300 --frame-times 420`, one interleaved round, `--vrs off` vs `on`): rate image 0.087 ms; camera pass 12.18 → 11.46 ms; GPU total 13.36 → 12.72 ms; frame 13.63 → 13.15 ms. Panning 0.5 rad/s: camera 8.78 → 8.51 ms, total 9.94 → 9.76 ms, frame 10.10 → 9.87 ms.
  - **Look** (`yeti-goldens/m23b-b4-vrs`): 0.19 % of pixels change by more than 8 at frame 120 (0.04 % by more than 20); no visible blocks on the huts, spheres, grass or text; slightly softer shading on the fogged huts and the smooth spheres. Before the sharp-edge rule the rough copper sphere's silhouette showed 2×2 steps.
  - **Goldens:** none. `Mode` defaults to Off; with it off no rate pass runs, no image is attached, no rate is recorded, and pipelines differ only in a dynamic state set to 1×1/KEEP-equivalent, so the default pixels can't change.
- **B5a addendum (foliage, particles and fog on v2, 2026-12-21):**
  - **Survey and re-plan:** `docs/design/native-vulkan.md`, "B5 migration status", lists what still recorded through the v1 shim on native. B5 splits into B5a (this), B5b (light clusters, decals, impostors and the impostor levels of scatter, LOD and foliage, the editor's two programs) and B5c (user GLSL 330 shaders through a compatibility prelude, the deprecation guide, the shim's deletion and the infinite far plane). CPU particles and trails were already v2 (Batch2D's default twin, the lit twin).
  - **What moved (full tier only; SDL3 and raylib unchanged, their seed identical):** the fog's three kernels, GPU foliage's five kernels (with the Hi-Z pair, so the reflections' and meshlet occlusion's pyramids too) and its three programs, GPU particles' nine kernels and draw. Kernels are `KernelTwin`s (which now take include resolvers, extra push words, indirect dispatches and 16 storage slots); the foliage programs get a foliage record family (the mesh record plus wind and 32 interactors) and keep shadow maps (no ray-traced variant, as on v1); the particle draw gets a storage record family (clusters 0–2, fog header 3, particle buffers 4–7, the fog image) drawn through `MeshDraw.BindRawV2`.
  - **Workarounds dropped on native:** the read-only image rewrite (real storage images by heap index), the fog volume in storage slot 12 (heap indices), per-slot instance ranges: foliage draws bind one instance buffer and the args kernel writes each slot's `firstInstance` (new `GpuFeatures2.IndirectFirstInstance`, `drawIndirectFirstInstance`; without it foliage stays v1). Dependent dispatches keep one graph pass each (A6d). No system looped over single indirect draws of one pipeline (each foliage slot and particle emitter has its own mesh, material or texture), so nothing moved to `drawIndexedIndirectCount`.
  - **Bit-exactness:** device tests give the v1 results bit for bit for the fog (volume and header, with history), foliage culling (instance sets and args) and particles (state, counters); particle order may swap for equal sort keys (atomics, on v1 too). v2 programs that write `gl_Position` themselves must apply v1's 0..1 depth fix-up (`yetiClipPosition`'s): the particle draw first missed it (rain and embers wrongly occluded), caught by the Showcase goldens.
  - **A/B switches:** `YETI_DEBUG_NO_V2_FOG`, `_FOLIAGE`, `_PARTICLES` (and `YETI_DEBUG_NO_V2`).
  - **Measured** (RTX 4060 Laptop, one interleaved round, `YETI_DEBUG_GPU_PASSES=300`, 1600×900): Showcase `--rain` GPU total 14.02 → 12.00 ms (camera pass 12.80 → 10.61, which draws the grass and particles; frame 14.44 → 12.24 ms); the moved kernels cost a little more: fog 0.092 → 0.135 ms, foliage culling 0.157 → 0.197, particle simulation and sort 0.116 → 0.136, SSR pyramid 0.058 → 0.068 (records read through their address in compute; follow-up). Forest `--view forest` (none of the moved systems runs there): total 3.85 → 3.93 ms, noise.
  - **Goldens:** native only. `m23b-b5a-showcase-vulkan` vs `m23b-gtao-showcase-vulkan` 3/3 within the tolerance (night max 24 on 0.5 %: the known GPU-foliage order noise; the pre-B5a build shows the same). `m23b-b5a-vulkan` (4 scenes) identical (max 0) to the pre-B5a build; against `m23b-b2-vulkan` the two Sandbox3D scenes differ only in UI size (display scaling, as in B0a).
- **B5b addendum (light clusters, decals, impostors, the editor on v2, 2026-12-21):**
  - **What moved (full tier only; SDL3 and raylib unchanged, their seed identical):** the light clusters' build kernel (a `KernelTwin`; the lights, cells and indices by heap index); the decal program (a decal record family: the mesh record plus the box and the reconstruction values; normal map and depth copy at units 1 and 2); the impostors' lit, depth and bake programs (impostor and bake record families), so the impostor levels of LOD, scatter and GPU and CPU foliage; the editor's ImGui program (Batch2D's default twin, its text being the same; one record per texture) and the asset preview (a mesh-record twin through `MeshDraw`). `LitInterface2.AttachTwinSource` takes GLSL text; twins whose v1 program reads `matNormal` now get the normal matrix (the bake).
  - **Workarounds dropped on native:** texture units, the clusters at fixed storage slots 13–15 and the fog at slot 12 for these programs. The decals keep their depth copy: they draw inside the camera's pass, whose depth is attached for writing there; sampling it directly would need a read-only-depth section, a renderer change rather than a shim workaround. The copy is declared to the graph (`MeshDraw.UseHeapV2`). The impostor atlas keeps v1's layout (A6b decision 2: its writer and readers moved together).
  - **Discard semantics:** the impostor twin first differed on 3.8 % of the Forest overview's pixels (atlas samples after the fade and cutout discards in a 2×2 quad took another mip level): SPIR-V 1.6's `discard` terminates the invocation, while v1's SPIR-V 1.0 `OpKill` leaves helpers the driver still runs. The twin demotes instead (`GL_EXT_demote_to_helper_invocation`, core in 1.3) and matches bit for bit; a device test with a mipmapped atlas guards it. Other twins that sample after a discard match already (lit, decals).
  - **Remaining shim users:** the native device records every v1 program that draws or dispatches through the shim (`VulkanGpuDevice.ShimUsers`); `YETI_DEBUG_SHIM_USERS=1` logs each. Under validation: Showcase (`--rt on --vrs on`), Forest and the editor on Forest none; Sandbox3D (`--decals --trails`) only `toon.frag?surface`, its custom surface shader.
  - **A/B switches:** `YETI_DEBUG_NO_V2_CLUSTERS`, `_DECALS`, `_IMPOSTORS`, `_EDITOR` (and `YETI_DEBUG_NO_V2`).
  - **Measured** (RTX 4060 Laptop, one interleaved round, `YETI_DEBUG_GPU_PASSES=300`, 1600×900, pre-B5b vs B5b): Showcase (`--frame-times 420 --no-panel`) GPU total 12.05 → 11.69 ms (camera pass 10.72 → 10.40, shadow atlas 0.131 → 0.127, light clusters 0.055 → 0.058; the scene's views make it bimodal, p10 9.06 → 8.94, so within noise); its frame median 9.76 → 11.95 ms disagrees with its own GPU times and is noise of the round. Forest `--view overview` (impostors, scatter): GPU total 1.208 → 1.223 ms (camera 0.838 → 0.845, shadow atlas 0.056 → 0.056, light clusters 0.006 → 0.007), frame 2.17 → 2.16 ms.
  - **Goldens:** native only. `m23b-b5b-vulkan` (14 scenes) against the pre-B5b build (`m23b-b5a-pre-vulkan` for its two scenes, the pre-B5b commit captured once for the other twelve): 12 identical (max 0, decals and impostors included); `sandbox3d-dialogue` max 2 on the dialogue box, which the pre-B5b build also shows between two of its own runs (B5b's equals its second run); `forest-editor` only the FPS readout. `m23b-b5b-showcase-vulkan` vs `m23b-b5a-showcase-vulkan` (`--tolerance`) 3/3 (night max 12 on 0.46 %: the known GPU-foliage noise).
- **B5c addendum, part 1 (user shaders on v2; their deprecation, 2026-12-21):**
  - **What moved (full tier only; SDL3 and raylib compile a GLSL 330 file exactly as before, both seeds unchanged):** every user shader (`Shaders.Load` screen shaders for `PostEffect` and `RenderPass.BeginShader`; `Shaders.LoadSurface` surface shaders for materials, models, `Lighting.Shader`, terrain, foliage, LOD and scatter, with their own `.vert`, shadow and skinned variants) gets a v2 twin when it compiles (`UserShaders2`), so nothing a frame draws on native records through the shim (`YETI_DEBUG_SHIM_USERS=1`, under validation: none in Sandbox3D `--decals --trails`, which B5b found drawing toon.frag through the shim, nor in the editor on Forest; B5b had found none in the Showcase and Forest).
  - **The record:** every uniform a user stage declares is a member of its draw record, copied from the v1 block at each draw (v1's semantics exactly, since the engine keeps writing that block); names the mesh record carries and the engine's samplers keep their macros; a user sampler reads the combined slot of its v1 unit; the view constants' include leaves the user's names to the record (its block members renamed, offsets unchanged). Records gained `mat3`.
  - **GLSL 330 compatibility:** declarations removed, `discard` demotes (v1's `OpKill` kept the quad's helpers), an own vertex stage gets v1's 0..1 depth fix-up after its `main` and a `yeti_vertex.glsl` without it. Not supported natively (logged, the shader keeps the shim until part 2): sampler arrays, non-2D samplers, uniform blocks.
  - **Shader interface v2 for users (the migration target; mechanism only, no C# API change):** `#version 460`, `YETI_UNIFORM(type, name)`, `YETI_UNIFORM_ARRAY(type, name, count)`, `YETI_TEXTURE(name)`, `yetiClip(clip)`; compiled directly on the full tier, and as GLSL 330 on the portable tier (declarations written as uniforms, `yetiClip` the identity).
  - **Deprecation (Q5):** a GLSL 330 file logs one warning per path and process, on every backend, naming the removal (no earlier than M24) and `docs/guides/shader-migration.md`, whose before/after examples a test compiles on both toolchains and draws on native.
  - **Bit-exactness:** device tests draw toon.frag, grass.frag/.vert and its shadow variant, a GLSL 330 screen shader, and the guide's examples through their twins: the pixels and depth equal the v1 path's exactly, and the interface v2 versions equal the GLSL 330 ones.
  - **Measured** (RTX 4060 Laptop, one interleaved round, `YETI_DEBUG_GPU_PASSES=300 --frame-times 420 --window 1600x900 --no-panel`, pre-B5c `9771135` vs B5c part 1): Showcase (no user shaders) GPU total 11.644 → 11.635 ms, camera pass 10.342 → 10.329 ms, frame median 11.93 → 12.11 ms (noise).
  - **Goldens:** native only. `m23b-b5c-vulkan` vs `m23b-b5b-vulkan`: 12 of 14 identical (toon and grass scenes included); `sandbox3d-dialogue` and `forest-editor` the known noise. `m23b-b5c-showcase-vulkan` 3/3 within the tolerance.
  - **Open (part 2):** deleting the shim's v1 recording path (v1 `CreateShader` stays, for the reflection the twins copy from), the `YETI_DEBUG_NO_V2_*` switches that fall back to it, the native self-test's and device tests' v1 references; then the infinite far plane. `docs/design/native-vulkan.md`, "B5 migration status", lists what that takes.
- **B5c addendum, part 2 (the shim's drawing path deleted, 2026-12-21):**
  - **What went:** `VulkanGpuDevice`'s v1 drawing path: v1 shader modules and pipelines (one pipeline per sample count remains, v2's), `ShimLayouts` and the per-draw read and write sets with their per-slot descriptor pools, v1 uniform copies into the ring, texture-unit and storage-slot tables, the device's `yetiFragCoordFlip` fill, flipped viewports and v1 front faces, the reverse-Z compare flip for v1 pipelines, v1 compute dispatch, `SpirvLayout.Fix` (only SDL3's v1 kernels needed it), `ShimUsers` and `YETI_DEBUG_SHIM_USERS`, and the 14 `YETI_DEBUG_NO_V2*` switches (17 files). Backend: 868 lines deleted, 340 added; `V1Shim/` (3,359 lines) is gone, its kept part is `GpuDevice/` (2,838 lines).
  - **What stays (renamed, nothing called "shim"):** the v1 contract's resources, frames, passes, clears, uploads and readbacks (`NativeTexture`, `NativeBuffer`, `NativeProgram`, `NativePipeline`, `NativeCompute`, `NativeFormats`, `TextureBarriers` for the resting layouts), the frame ring with one uniform-set layout, the heap and `FragmentOutputs`. v1 `CreateShader`/`CreateComputeShader` compile for the reflection alone (the twins copy their records from the v1 block); `PushUniforms`, `BindTextures`, `BindStorage` are checked and ignored. A v1 program's draw or dispatch records nothing and is reported once by name (`SkippedPrograms`, a warning naming the migration guide), so a missing twin degrades instead of crashing. v2 programs in v1-convention passes keep storing standard depth reversed (upright viewport, inverted range): the finite-far mapping until part 3.
  - **Untranslatable user shaders (decided: fail, not translate):** sampler arrays, non-2D samplers, uniform blocks and other record-less types fail the variant on native like a compile error, with `UserShaders2.NoNativeForm` naming the shader and `docs/guides/shader-migration.md`; the game keeps running (draws skip, a shadow variant falls back to the built-in depth shader). Extending the translator would need new heap slot kinds and record members for forms the guide asks users to leave; SDL3 and raylib compile them as before.
  - **Self-tests:** the native `--device-selftest` runs `DeviceSelfTest` with v2 twins of its programs (push constants, heap indices: passes, clears, indexed transient draws, compressed textures, unfed inputs, MRT, readback); its v1 compute case is skipped there (v2 kernels dispatch in graph passes, which the graph and bindless self-tests cover). `GraphSelfTest` draws and dispatches v2 programs on every tier.
  - **Tests:** the device tests that drew a v1 program as a twin's reference (lit, terrain and its depth program, sky, IBL bake, post, 2D, exposure, fog, foliage, particles, clusters, impostors, user surface/shadow/screen shaders, the guide's examples) now run the same scene on SDL3's device on the same GPU (`NativeReference`): all bit for bit in colour, depth within one 24-bit step (the RTX 4060). Tests of deleted behaviour (SDL's set layouts, flipped viewports, v1 programs in v2 passes) are gone; new: v1 draws skipped and reported, an untranslatable shader's error, v2 draws in v1 passes storing standard depth reversed, `yetiFragCoord` through a twin on the window and a target, a v2 dispatch in the steady graph frame. Vulkan test namespace 142 → 137.
  - **No bench:** no draw path a frame takes changed (nothing drew through the deleted path).
  - **Goldens:** native only. `m23b-b5c2-vulkan` vs `m23b-b5c-vulkan`: 13 of 14 identical, `forest-editor` the FPS readout. `m23b-b5c2-showcase-vulkan` 3/3 within the tolerance (night max 12 on 0.48 %, the GPU-foliage noise).
  - **Open (part 3):** the infinite far plane.
- **B5c addendum, part 3 (the infinite far plane, 2026-12-21):**
  - **Decided: GL's infinite-far perspective through the passes as they are.** A perspective camera on the full tier gets `CameraView.GlPerspectiveInfinite` (clip z = w − 2·near), which the v2 programs' 0..1 fix-up and the camera passes' inverted depth range store as `near / distance`: reverse-Z, 0 only at infinity, never clipped. No shader's vertex path, viewport or pipeline changed; shadow maps, probe captures and orthographic cameras keep finite projections. SDL3 and raylib keep the finite projection (`CameraView.DeviceInfiniteFar` is the device's `ReverseZ`); their GL text and the SDL3 seed are byte-identical.
  - **Decided: `Camera3D.Far` is the draw distance on native.** `CameraView.Projection`/`ViewProjection` are what the GPU draws with (so `yetiDepth`, the inverse projections of AO, DOF, SSR, TAA, decals and particles, the Hi-Z pyramids, motion vectors, RT and VRS all decode the new depth with no change); `CullingProjection`/`CullingViewProjection` (the same x and y rows, far plane at `Far`) feed frustum culling (renderer, render pass, CPU and GPU foliage), cascade fitting, picking rays, and the light clusters' and fog's slicing, which unproject the far plane. Cascade splits read `Far` as before. `RenderPass.Projection` (public) is now infinite-far on native: documented (backends guide, migration guide, release notes).
  - **`yetiDepth` stays `1 − stored`**, now the drawn projection's standard depth (1 on the sky). The sky's direction is homogeneous on v2 (its far point has w = 0), and depth unprojections clamp w (1 / distance) at 1e-7 under `YETI_V2`: the sky decodes at 10,000 km instead of a NaN (an unclamped first build fogged-out the Showcase sky to dark, caught by the goldens).
  - **Precision:** depth stays Depth24 (X8_D24), whose unorm steps are uniform, so reverse-Z gains no precision here and the infinite far costs a factor (f − n)/f. One step is ~0.1 % of the distance at 2 km with near 0.1. A D32F camera depth would bring reverse-Z's real gain; that is a separate decision (memory and bandwidth).
  - **Tests:** the infinite projection (near stores 1, 1e6 m stores (0, 1e-6), never clipped), decode round trips (`near / stored` and the inverse projection), culling and picking keep `Far`, and a native device test drawing a quad 20× beyond `Far` through the lit twin: absent with the finite projection, stored at `near / distance` within four 24-bit steps with the infinite one.
  - **No bench:** no pass changed beyond the matrix and two clamps.
  - **Goldens (native only):** `m23b-b5c3-vulkan` 14/14 within the tolerance of `m23b-b5c2-vulkan` (2D scenes identical; 3D scenes one-LSB depth-rounding speckle and flipped ties of coplanar grid lines, worst max 140 on 4.4 %); `m23b-b5c3-showcase-vulkan` 3/3 (sky banding and horizon edges, max 54); `--rt gi` passes; `--rt on` fails the tolerance (1.96 % over 3 LSB, mean 0.37, identical to the eye), bisected to the ray-traced AO re-rolling its rays as the depth quantization moved (unbiased: signed mean −0.10 LSB). `yeti-goldens/README.md` has the details.
- **B6 addendum (each Showcase feature's GPU time, 2026-12-21):**
  - **D9's GPU mode, built.** `GpuPassTimings` (public, with `GpuPassTimingsPlugin`, opt-in; `FrameTimeProbePlugin` adds it) reads the graph's pass times of each completed frame in `Phase.First` and keeps a rolling window (default 31 frames) queried by pass name or `prefix *` pattern; passes of one name in a frame are summed. `Supported` only on the full tier with timestamps. `FrameTimeProbe.Passes` (init) and `FrameTimeProbeMode`: `FrameTimeProbes` runs a probe in `GpuTime` when it names passes, `FrameTimeProbeSettings.PreferGpuTime` (default true) and the timings are supported, stepping once per completed frame (the dropped frames after each switch cover the frames in flight); the result carries `Mode` and labels itself "GPU time". Otherwise the frame time delta as before.
  - **Mapping is the game's, by pass name (rule 10).** The engine only names its passes; which passes a feature owns is a table in the Showcase (`Costs.cs`, presentation, moving to M24's F1 panel). A feature that replaces a fallback names the fallback's passes too, so the probe measures it against its fallback; a feature whose cost sits in the camera pass names `camera` (RT shadows, GI's lookups, VRS's savings, meshlet, grass and particle draws). A fallback that lives in the camera pass (distance fog, the uniform lights) doesn't pull it in: the camera pass varies by more than the feature (first fog run with it: −0.52 ± 1.25 ms; without: +0.13 ± 0.00).
  - **Post passes named** (all were `target`): `temporal anti-aliasing`, `bloom`, `depth of field`, `exposure meter` (portable meter path), `post composite`, `post effect`. Names change no drawing.
  - **Live toggles:** RT (all four effects, from `--rt off`), VRS and GI already switched live. Meshlets didn't (buffers and variants were made only while `Mode` was on at upload): `MeshletRendering.BuildWhileOff` (default false) makes them anyway; draws follow `Mode`. The Showcase sets it, so its default pixels are unchanged (classic draws). New panel toggle: GPU or CPU particles (`ParticleSimulation`, which moves pools live).
  - **Measured** (RTX 4060 Laptop, Showcase huts view at 7:30, 1600×900, Release): `--measure rt-ao` (from `--rt off`, so RT switched on live) GPU time +0.02 ms (±0.00; on 0.18, off 0.16: RT occlusion + blur against GTAO + blur + history); `--measure fog` +0.13 ms (±0.00; B5a 0.135); `--measure meshlets` (from off) +0.30 ms (±0.02, camera pass included). Panel readout with v-sync off against `YETI_DEBUG_GPU_PASSES=300` in the same run: fog 0.130 vs 0.132, TAA 0.167 (p10 0.167), camera 7.96 (p10 7.96, a bimodal scene); RT occlusion 0.173, reflections 0.090, GI 0.425, VRS rate image 0.086, clusters 0.057, as the B2–B5b addenda. With v-sync on the laptop GPU clocks down and every pass reads 1.3–3.5× slower (GPU frame 16.8–46 ms in three captures): the readout follows the clocks, the probe turns v-sync off.
  - **Not timed by pass:** the ray-tracing scene's builds (`ray tracing: top level`/`bottom levels`) belong to no single effect and aren't in the RT rows. Fallback cells show the last measurement while the feature is on, so RT shadows show `maps -` even though the shadow atlas keeps running (a follow-up could skip sun cascades when every receiver traces, B2's proposal).
  - **Pitch deck:** the design row's deck update is skipped; no deck exists in the repo.
  - **Goldens:** none. The goldens hide the panel; named passes and built-while-off meshlets draw the same pixels.
- **B7a addendum (the Forest's GI look: why the woods are dark, 2026-12-22):**
  - **Method.** Temporary shader outputs (not committed) wrote linear irradiance with the Forest's post off (no AO, bloom, grading; no tone mapping), `--view forest --hour 7`, frame 240: the probes' irradiance against the image-based irradiance it replaces, and against a brute-force reference (16 cosine rays per pixel through the same scene, misses take the sky, hits lit like the probes' hits).
  - **Sky term (point 1).** Probes that see only the sky (all rays forced to miss) give 1.01× the IBL on the robot's (mostly sideways) surfaces and 1.12× on ground facing up, warmer: misses took the irradiance tile as radiance, so the probes' cosine weighting blurred the sky twice and spread the orange horizon upwards. Now they take the IBL's prefiltered radiance at roughness 0.25 (level 1): 0.97–0.98× on the ground and the robot. Intensity and the matched scale (`iblScale`) were already the lit shaders'.
  - **Trees (point 2).** The firs are alpha-tested in the ray-tracing scene (scatter instances, mask 2, `ForceNoOpaque`, LOD 0), and the probe rays already alpha-test every candidate (`yetiRtSolid`, the B2 shadow rays' test). Forcing the cards opaque darkens the robot further (0.42 → 0.36× IBL), so the test works. Leaving the trees out entirely: robot 0.42 → 0.90×, shaded ground 0.68 → 1.10×: the canopy, not a missing alpha test, is what darkens. The brute-force reference agrees: the probes give 0.95–0.99× of it on the ground and 1.17× on the robot. Nothing changed here; no ray-query cost.
  - **Bug: probes under the terrain.** The back-face test needed a shading normal, and a terrain's height grid has none, so probes below the ground never counted as inside, stayed on and saw the IBL's lower hemisphere through the underside: a leak (shaded ground 1.26× the reference). The trace now uses the winding where a record has no normals. Those probes now turn off (in the camera's box about a layer or two of them).
  - **Skinned meshes (point 3).** The robot isn't in the scene, so it can't occlude its own probes; its 8 probes were all on (7.95 of 8 on average), with the lower ones above ground once the terrain fix is in. The biases (0.1, 0.3 m) are fine.
  - **The diffuse replacement (point 4).** GTAO multiplies the finished image (forward renderer), radius 0.6–0.7 m against 2 m probes: small-scale contact over GI, not double darkening; material occlusion multiplies the indirect light only, as before. **But the specular ambient wasn't occluded:** under the canopy the IBL sheen stayed at the open sky's brightness over diffuse light at 0.4×, which read as a grey film on the robot (the "muddy" look). New `RayTracedGlobalIllumination.SpecularOcclusion` (0..1, default 1): the share of the replaced diffuse ambient the probes give (clamped to 1) becomes the reflection's visibility through Lagarde and de Rousiers' roughness and view-angle formula, applied to the sky's share of the reflection only (reflection-probe captures already hold occlusion; RT and SSR reflections apply after it). Carried in `yetiGiAtlas.w` as a float's bits (0 in the kernels).
  - **Probe density (point 5).** The box is centred on the camera (64 × 16 × 64 m); the robot is about 6 m away, well inside; the firs (9 m) fit. With a third-person camera a few meters up, the lowest layer or two are underground (now off, costing only their fixed rays).
  - **Not fixed (follow-up):** the terrain is white to the rays (`RayTracingSurface.Opaque`), so ground bounce is too bright and not green: with the grass texture's mean colour as the terrain's, the robot drops 0.42 → 0.34×. Needs per-layer mean colours and splat weights on the terrain's ray-tracing geometry. Foliage doesn't transmit light (nor in the raster).
  - **Conclusion.** The darkening is physically right for this scene: the probes match the IBL in the open and a brute-force reference under the trees, and the fixes make the woods darker, not lighter (rows 120–680 mean luma 19.3 → 14.2, robot 22.0 → 13.4, off 20.7 and 36.7; of the robot's drop, 22.0 → 17.8 is the terrain and sky fixes and 17.8 → 13.4 the specular occlusion). The robot keeps its form as shading from above and loses the grey sheen. A game tuned with the open-sky ambient raises `Intensity` or its ambient, or sets `SpecularOcclusion` lower; Yeti's defaults stay physical.
  - **Look** (`yeti-goldens/m23b-b7a-gi`): the Showcase at 6:45, huts and spheres, `--rt gi`: huts unchanged (0.00 % of pixels change by more than 8), spheres 0.01 %, mean luma 90.66 → 90.03 (the rough red and chrome spheres' lower halves lose a little sky reflection near the plinth).
  - **Flicker** (frames 200 vs 201 / 240 vs 241, rows 400+, pixels changing by more than 20 luma): Showcase off 0.085 % (mean 1.040), GI 0.084 % (1.039); Forest woods off 0.013 % (0.046), GI 0.000 % (0.045). GI adds none.
  - **Cost:** the ray queries didn't change (same mask, same alpha test), so no GPU round; the lit shaders' GI variant gains a few ALU operations and a loop over at most 4 reflection probes' weights.
  - **Validation:** Debug Forest, `YETI_DEBUG_RT_EFFECTS=gi`, layers on: "validation on", no messages.
  - **Goldens:** none. GI is off by default. GL's preprocessing hash changed (the `YETI_RT_GI` blocks only; GL output unchanged); the seeds were rebuilt.
- **M23b review fixes (2026-12-22):**
  - **Rule 7 (the blocker).** `RayTracedFrame.BeginFrame` and `ShadingRateImages.BeginFrame` built their fallback lines (interpolated with the device's name) and a logging delegate every frame, on every backend, with RT and VRS Off. The lines are now constant formats filled in only when logged, and the delegates are cached. A steady-frame test drives `Renderer3D.UpdateRayTracing` with RT and VRS Off, and with every effect On on a device that can't (five lines, once each): 0 bytes.
  - **Top level after bottom-level refits.** `RayTracingPolicy.TopLevel` takes `bottomLevelsRefitted`. When an instance this frame references a dynamic (refitted) bottom level, the top level refits at least, never `Kept`, so it takes a deforming mesh's new bounds (Vulkan and DXR require it). The rebuild interval still applies. Covered by a policy test and a native scene test (a dynamic mesh, still: `Refitted`).
  - **Statistics after unloads.** Released geometries leave the built list every frame, not only in frames that build or refit, so `RayTracingStats.BottomLevels` and `BottomLevelBytes` drop at once.
  - **NVIDIA exit crash (`nvoglv64.dll_unloaded`): the probe's instance is handed over.** The default backend's `VulkanSupport.Probe` created and destroyed a full instance before the window, so the loader unloaded NVIDIA's ICD and the device loaded it again. Now `Probe(keepInstance: true)` keeps its instance when a GPU meets the baseline, and `VulkanDevice.Create` releases it once its own instance exists, so the drivers are never unloaded between the probe and the device. If no native device follows, the instance lives until exit. We picked this over enumerating without an instance (the picker needs each device's features, which need an instance) and over pinning the module (Windows only, and it would hide a cause rather than remove it).
    - **Measured** (RTX 4060 Laptop, driver 560.94, `Sandbox3D.Client --window 1280x720 --trails --decals --smoke-frames 30`, default backend, Event Log ID 1000): 0 of 40 crashed before the fix and 0 of 40 after. The earlier base rate was 2 in 80 (both `nvoglv64.dll_unloaded` at offset `0xe76052`, 2026-12-22). At about 2 %, 40 clean runs happen by chance about 45 % of the time, so neither count confirms or rules out the probe as the cause. About 150 clean runs would be needed to say so with 95 % confidence.
  - **Nits.** `GpuPassTimings.Supported` has an internal setter. The ray-traced effect settings refuse NaN (`SettingChecks.ThrowIfNaN`): comparisons let it through, and `IsNegative` lets through a positive-signed NaN. The SPIR-V layout repair test is renamed for the v1 shim's removal.
    - **GPU meshlet culling past `Far`: documented, not changed.** With the infinite projection, the far plane in `yeti_meshlet.glsl` is degenerate and skipped, so meshlets aren't culled at `Far`. Objects wholly past `Far` are culled on the CPU, and an object that reaches past `Far` draws whole (nothing clips it), so its meshlets draw too, as its classic draw would. Culling them at `Far` would cut such objects at meshlet granularity. So `CullingProjection` (B5c part 3) feeds every CPU path, and the meshlet task shader keeps the drawn projection on purpose.
  - **Checks:** no pixels changed (no goldens). Native self-test passes. Debug Showcase `--rt on --vrs on` with the layers: "validation on", 0 messages.

## D-078: M24 foliage, characters and the Wildwood demo (2026-12-22)
The maintainer's choices when M24 started:
- **Upscaling is Yeti's own temporal upscaler (TAAU)**, built on the existing TAA (jitter, motion vectors, history), on native and SDL3. AMD FSR stays out (it would be a vendored dependency, rule 8); DLSS stays out unless the maintainer approves its SDK.
- **The Wildwood demo's asset budget is 150 MB in the repo, with 2k textures at most**, CC0 only (Poly Haven, ambientCG, Quaternius), credited in the sample's CREDITS.md, in plain git (no LFS). It replaces the Showcase's 60 MB policy (D-076 D5) for this sample; the Showcase's assets are deleted with it.
- **The demo is original.** It uses the reference's style (a sunlit, dense forest; a hunter with a bow), never characters, creatures, names, art, music or levels from an existing game.
- **A1+A2 foliage shading (2026-12-22):**
  - `Material.Translucency`/`TranslucencyColor`/`Thickness` add sun transmission through thin surfaces; at the defaults nothing changes.
  - `Lighting.AntiAliasCutouts` (on) uses alpha-to-coverage on multisampled window cameras, a dithered edge on cameras with motion vectors, and the plain alpha test elsewhere.
  - `FoliagePrototype.BladeWidth` (off by default) widens blades thinner than `FoliageSettings.MinBladePixels` on screen.
  - `FoliagePrototype.RootOcclusion` darkens a plant's ambient light towards its root; foliage gets specular occlusion.
  - SDL3 gets the translucency only. OpenGL gets none of it (a zero constant, so its output is unchanged).
  - The still-camera flicker metric can't show the widening (0.091 % → 0.097 %; the far grass is under fog). It is measured again in Wildwood with a moving camera.
- **Anisotropic filtering (2026-12-22, the maintainer: "the distance looks super foggy and blurry"):** `SamplerDesc.MaxAnisotropy` on native Vulkan and SDL3 (GL skipped: it needs an extension check). `QualityTier.Anisotropy` defaults are Low 2, Medium 4, High 8, Ultra 16; the player's `GraphicsSettings.Anisotropy` wins over the tier. It applies to mipmapped, linear, repeat-wrapped colour textures, never to depth, shadow, post or UI. The Forest's fog moved from 70–600 m to 120–1300 m.
- **A3 hierarchical wind (2026-12-22):**
  - A `Wind` resource plus `WindResponse` on `Material`, `ModelRenderer` and `FoliagePrototype`; off by default.
  - It runs on native v2 only: the lit, shadow and foliage vertex stages, with last frame's wind in the motion vectors. SDL3 and GL draw at rest.
  - Vertex colours: R is the flutter mask, G the branch phase, B the branch stiffness and A the trunk weight. Without them, height weighting.
  - Ray tracing keeps the rest pose. Windy draws skip meshlets.
  - Open: merge `FoliageSettings`' wind into `Wind`. Skinned and LOD-group models ignore wind, and culling bounds aren't widened.
- **Wildwood may use CC-BY assets (the maintainer, 2026-12-22)**, besides CC0. Each is credited in `samples/Wildwood/CREDITS.md` with author, source URL and licence version. NC, ND and SA licences, and anything that recreates an existing game's characters or creatures, stay out. The 150 MB / 2k budget is unchanged.
- **Crispness (2026-12-22, the maintainer: "overall just seems blurry"):**
  - Measured causes: bilinear TAA history, no mip bias under jitter, heavy feedback with weak sharpening, imported model textures without mips, terrain repeat, and the Showcase's strong DoF and bloom.
  - Fixes: Catmull-Rom history; `TemporalAntiAliasing.MipBias` −1 while TAA runs (plus log2(render/output), ready for TAAU); feedback 0.82/0.95, motion rejection 16 px and CAS sharpening 0.7; imported glTF/OBJ textures get mips, trilinear and anisotropy (NEAREST samplers stay exact); `TextureFilter.Trilinear`; `TerrainLayer.AntiTiling` on by default (`.terrain` v3; GL draws with 0, so its output is unchanged).
  - Results: the Showcase is 27 % sharper still and 39 % sharper panned (mean gradient). Grass flicker went from 0.097 % to 0.118 %, under the 0.15 % limit.
- **A4 contact shadows (2026-12-22):**
  - `Lighting.ContactShadows`, off by default; quality tiers allow it from Medium up.
  - Inline in the native lit pass, marching last frame's linear depth (reprojected) towards the sun. It takes the darker of that and the cascade or RT term; back-lit translucent leaves skip it.
  - Native v2 only.
  - Cost: +1.4 ms at 12 steps, +1.0 ms at 8, on a screen of sunlit ferns at 1600×900.
  - The engine default stays 12 steps; a game tunes `Steps` (Wildwood picks its own).
  - Limits: one frame of lag on fast movers; none on a camera's first frame.
- **A8 animation import and scatter cost (2026-12-22, gaps found by Wildwood):**
  - glTF bind poses come from skin 0's `inverseBindMatrices` on every import path (files that agree with the rest pose stay bit-identical, within 1e-4).
  - Clips hold their last key, and every root joint is placed by its parent node.
  - Clip and bone names are kept whole; a name cut at 31 characters still resolves to the first longer name it begins, so old content loads.
  - `ScatterPrototype.ShadowDistance` (0 = cast as far as drawn) and `ScatterPrototype.ForModel(model, detail, draw, shadow)`.
  - Wildwood: 16.6 → 13.5 ms per frame with the new distances.
  - raylib keeps its own animation sampling (frozen backend).
- **A6 temporal upscaling (2026-12-22):**
  - `TemporalAntiAliasing.RenderScale` per camera (0 follows quality), `RenderQuality`/`QualityTier.RenderScale`, and the player's `GraphicsSettings.RenderScale`, which wins over the tier. Every default is 1 (native). Presets: 0.77, 0.67, 0.5.
  - Scene, occlusion and reflections run at render size; TAA resolves to output size; exposure, DoF, bloom, the composite, user effects and all 2D run at output size.
  - Native Vulkan and SDL3. GL has no TAA, so it renders at native size.
  - At 0.67, 1600×900: a still frame keeps 82–84 % of native sharpness, a panned one 68 %; the GPU frame is 19–32 % shorter.
- **A6b foliage edges (2026-12-22):**
  - Cause of the stair-steps: ambient occlusion was multiplied in after the TAA resolve, from the current frame's jittered depth. On TAA cameras the resolve now reads the scene with occlusion applied (native and SDL3); auto-exposure still meters without it.
  - Cut-out, blade-width and LOD dithers move each frame while TAA runs (native only). `TemporalAntiAliasing.DefaultSharpness` is 0.75.
  - Flicker 0.093 % → 0.009 %; sharpness within 3 % at native scale.
  - Open: at 0.67, thin grass near a moving camera smears slightly; contact-shadow noise shows as a faint checker while the camera moves.
- **Wildwood's developer panel (2026-12-22):** F1 carries the Showcase's switches, measurements and flags; golden shots are data (`path`, `clearing`, `night`, `rain`). The level uses the engine's default shadow bias (the maintainer). Before the Showcase is deleted, its lost coverage (hundreds of clustered lights, baked reflection probes, SSR on large water) moves to Sandbox3D.
- **A7 texture streaming (2026-12-22):** design in `docs/design/texture-streaming.md`.
  - Native Vulkan streams mips of KTX2, trilinear PNG, terrain and glTF material textures within a budget, by screen size and UV density from the CPU. SDL3 and GL load whole (SDL3 keeps M21's KTX2 streaming).
  - Off in every tier: it touches every texture, and Wildwood fits without it. PNG streaming saves GPU memory only, since the whole file is decoded each time.
  - Wildwood at 64 MiB instead of 308 MiB: one mip softer, no measurable frame cost.
  - Left out: KTX2 inside glTF, OBJ and data-URI textures.
- **The Showcase is deleted (the maintainer, 2026-12-22).** Wildwood's four golden shots, approved the same day, replace its goldens. No new test scenes were added for what only the Showcase covered (hundreds of clustered lights, baked reflection probes, SSR on large water): nothing uses them now. This replaces the plan above to move that coverage to Sandbox3D.
- **Character shading is parked (the maintainer, 2026-12-22)** until a realistic character needs it.

## D-079: The editor's Graphite look (2026-12-22)
The maintainer finds ImGui too limited for a cutting-edge editor and chose to restyle it first, in the "Graphite" style, before deciding on another UI toolkit.
- `EditorTheme` holds every panel colour, size and spacing; the extension facade picks it up, so extensions need no changes.
- Inter 4.1 (SIL OFL 1.1) is embedded for the editor's text, beside Font Awesome (D-073). No packages were added.
- Extensions can give an entity kind an icon with `EditorExtensions.AddEntityIcon<T>`.
- Avalonia is the leading alternative (C#, MIT core, can show Vulkan images). It needs the maintainer's approval and a spike first.

## D-080: Configure in the editor, override in code (2026-12-22, M25)
The maintainer wants most of a game built by configuring it in the editor, with code as the override, not the starting point.
- **`Yeti.Gameplay` is a new optional package** (approved) for ready-made behaviours. Core and the client stay free of game policy (rule 10); a game that doesn't reference the package gets none of it.
- **Every behaviour is an ordinary component** with its own system. A game can change its values, replace one part, or disable it and write its own.
- **Event lists instead of visual scripting:** simple cause and effect is configured; anything beyond that is C#.
- **The measure is the Forest sample, rebuilt mostly without code** (the maintainer, 2026-12-22), with a step-by-step guide that builds it from an empty project. It replaces both the planned new sample and the separate Forest rework.
- **Packages are added from the editor (the maintainer, 2026-12-22).** Yeti's own optional packages come first (M25), because `Yeti.Gameplay` must be addable without code. They stay ordinary references plus plugins, so code can do the same. Third-party packages use NuGet rather than a store of our own (M27), with consent before their code runs.
- **Store integrations are add-ons, not engine parts (the maintainer, 2026-12-22).** `Yeti.Steam` leaves the engine in M27, once packages can hook into publishing. Core keeps only the store-neutral interfaces. This will supersede D-075's place for Steam in the engine repository; its rules about Valve's files still hold.

## D-081: Yeti is MIT licensed (2026-12-22)
The maintainer chose MIT, as Godot uses: free to use, change and sell, with no royalties or claims on games made with Yeti.
- `LICENSE` covers Yeti's own code. Bundled libraries and fonts keep their own licences, in the files beside them. Sample art follows each sample's `CREDITS.md`.
- Dependencies stay permissive (rule 8), so a game made with Yeti can always be sold and closed source.

## D-082: One renderer, native Vulkan (2026-12-22; next on the roadmap)
The maintainer wants raylib removed and native Vulkan as the only renderer, to cut code and complexity. It comes after M25. Sound moves from raylib to SDL3 first. Whether SDL3's drawing goes too, and experimental macOS support with it, is still to be confirmed.

## D-083: M25 step by step (2026-12-22)
- **Step 1, settings that stick:**
  - `SceneLook` (client) holds a scene's look beside `SceneSettings` (Core), on the same entity. Unset values leave the engine's or game's setting alone.
  - Precedence, weakest first: engine defaults and the game's resources; the active scene, written on load and when its own value changes; code that sets the resource later; `TimeOfDay` and `Sky` for ambient light; quality tier and player settings.
  - A `PostProcess` on the settings entity is the default for 3D cameras without their own.
  - Inspector metadata is attributes in Core (`[Range]`, `[Unit]`, `[Step]`, `[Header]`, `[ShowIf]`, `[Tooltip]`); help text comes from XML docs by default.
  - JPEG decoding is one vendored file from StbImageSharp (public domain or MIT), not a package. TGA and HDR are refused with a clear message.
- **Step 2, reusable pieces:**
  - **Materials** are `.material.json` data assets. `Material.Shared` points at one, and `Material.Overrides` names the values an object keeps. Renderers resolve them as they gather, so file edits show at once and batching compares resolved values.
  - **Prefab overrides** (`docs/design/prefab-overrides.md`): `SceneOverrides` on the instance root stores only differences, keyed by file id. The editor finds them by comparing with a clean spawn after each edit, not command by command, so every tool works on prefab parts. An override whose target is gone is kept and reported.
  - The 5 FPS seen in step 1's screenshots couldn't be reproduced: the same scene runs at 75–110 FPS on native Vulkan in Debug.
- **Step 3a, the Packages panel** (`docs/design/packages.md`):
  - A feature describes itself in `yeti.package.json`; `yeti.project.json` records what a project added and its settings.
  - The editor keeps the project references and a generated `YetiPackages.g.cs` in step with it. That file names the plugins directly, so nothing is scanned at run time.
  - Precedence: settings passed in code, then the panel's, then the defaults. A plugin is never added twice.
  - Open: networking still needs code to choose what is replicated, and its port is fixed in the build.
- **Step 3b, `Yeti.Gameplay`** (`docs/guides/gameplay.md`):
  - Behaviours are components with their own systems. Code overrides a value, one rule class (`MoveRules3D`, `DamageRules` and so on), one entity (`Enabled`) or a whole system (`GameplayConfig`).
  - They announce what happens through `GameplayEvents` (`IGameplayEvent`: a subject and another entity), which step 4's event lists will use.
  - Controls are an asset (`InputMap`), compatible with player rebinding.
  - Forest would still need code for its quest, HUD, damage numbers, ragdolls, saves and day clock.
- **Forest guide, chapters 1 to 4:** built from the text alone with `YETI_EDITOR_DRIVE`, which drives YetiEditor with scripted clicks. Things any game wants went into `Yeti.Gameplay` (day clock, footsteps by surface, hit effects, health bars, flickering lights); what is Forest's own is two short scripts. No event lists or drawn paths were needed so far. CI builds every chapter project (`tools/check-guide-projects.ps1`).
- **Forest guide, chapters 5 to 7:** a quest is a global dialogue variable that conversations, objects, UI and scripts all read (`Yeti.Gameplay.Dialogue`). Menus are ordinary UI canvases with `MenuScreen` and `MenuButton`, in their own package (`Yeti.Menus`). Saves store differences by scene id on top of a freshly loaded level. The old Forest sample stays beside the guide's game: only it shows ragdolls, foot IK, a second language and co-op.

## D-084: YetiEditor can run a game's client systems (2026-12-24)
YetiEditor loads the gameplay project, so a game whose camera, controls, HUD and dressing live in its client showed an empty level, and Play wasn't the real game. Wildwood was one.
- **A game names its client project and a plugin in it under `editorPlugins`.** That entry already loaded editor extensions, so nothing was added to the engine or the project file.
- The client's setup moves from `Program.cs` into that plugin, which the game itself also adds. There is one set-up, not two.
- A game's state outside components resets on `App.WorldRestored`, because Stop recreates every entity.
- **Rejected:** YetiEditor loading the client project by itself. A client's `Program.cs` owns its window and flags, and the editor can't guess which parts to run.

## D-085: Published builds don't know where they were built (2026-12-24)
- `YetiPublish` maps the game's folder to `/_/` and the engine's source to `/yeti/` in assemblies and symbols, and turns source link off. A test publishes a game and searches every file for the build machine's paths.
- Game code reads assets through `AssetServer.Files`, never `File.*`: a published game's assets are in a pack.

## D-086: An open source ecosystem is a long-term goal (2026-12-24)
The maintainer wants others to be able to build on Yeti and share what they make. This replaces D-043's "no marketplace".
- **Code is shared as NuGet packages** that the Packages panel can find and add, as D-080 decided. Nothing runs before the developer has seen the author, licence and version, and agreed.
- **An asset store** for models, sounds and tools comes after that. Its hosting, moderation and licences are open, and nothing is scheduled.
- Node-based visual scripting stays out of scope.

## D-087: The roadmap is for readers, the milestones are the record (2026-12-24)
`ROADMAP.md` had grown into a 550-line work log that a visitor couldn't read.
- `ROADMAP.md` holds what works today, what's next, what's not planned, and the known issues.
- `MILESTONES.md` holds what was built. Nothing open lives there.
- Guides end with a **Limits** section that says plainly what a feature doesn't do, without hinting at dates.

## D-088: macOS isn't supported (2026-12-24)
The maintainer dropped it. Nobody on the project has a Mac, no frame was ever seen on one, and GitHub often had no macOS machine for the CI job, which failed the whole run. This replaces D-075's experimental support.
- **Gone:** the `macos` CI job, `osx-arm64` in YetiEditor's Publish dialog and the scripts' help, and every claim in the guides.
- **Still in the code, unsupported and untested:** the Metal shader path and the app-bundle publishing. They go with SDL3's renderer (D-082), rather than in a rushed change to working platforms.
- The Windows build job may take 90 minutes instead of 40, because the suite runs twice on `main` and was being cut off.

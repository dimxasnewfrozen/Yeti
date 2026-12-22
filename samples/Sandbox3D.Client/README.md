# Sandbox3D

A 3D physics sandbox where each engine feature sits behind a key or a flag: bodies, triggers and picking; a character on a
controller; navigation; shadows, instancing and a robot crowd; terrain, a forest, a sky; UI, AI and dialogue. For a game
that puts them together, see [Forest](../Forest/README.md) and [Wildwood](../Wildwood/README.md).

- **Sandbox3D.Shared** (`SandboxPlugin`): the ground, a 30-box pyramid, spheres and capsules, the goal zone
  (a prefab, `assets/goal-zone.scene.json`, placed as a linked instance; its `GoalZoneCounter` script keeps the
  `GoalCount` resource from the `TriggerEnter3D`/`TriggerExit3D` events physics raises on scripts), respawn below y = -20, and the `reset` action.
  Deterministic layout and seed; runs identically on client and server.
- **Sandbox3D.Client**: meshes for every collider, the orbit camera, shooting balls, lights, fog, grid and HUD.
- **Sandbox3D.Server**: the same simulation headless; logs tick, body count and goal count once a second.

## Controls

The bar at the bottom shows the main controls; H shows all of them, wrapped to the window (`--full-help` starts that way).

| Input | Action |
|---|---|
| H | Show all controls in the help bar, or only the main ones |
| V | Switch between the free orbit camera and a third-person camera that follows the hero |
| WASD / arrows / left stick (follow camera) | Move the hero, relative to the camera |
| Space / A button | Jump (with coyote time and jump buffering) |
| Shift | Walk instead of run |
| Q / X button | Wave (an upper-body animation layer) |
| E / Y button (`--dialogue-demo`) | Talk to the robot in reach; then Enter/Space/A advances and picks, arrows/stick choose |
| Ctrl + left click | Send the walking robots near the clicked ground there |
| N | Draw the navmesh, its off-mesh link and the walkers' paths |
| Right mouse drag | Orbit |
| Mouse wheel | Zoom |
| WASD / arrows (orbit camera) | Pan the orbit target |
| Left click | Shoot a ball through the cursor |
| R | Reset the stack |
| F5 | Save the props to `sandbox-save.scene.json` |
| F9 | Delete the props and load the saved ones |
| F3 | Show or hide the field of 5,000 swaying blocks (instanced `MeshRenderer`s with a custom vertex shader) |
| F4 | Turn automatic instancing on or off (compare the frame time and the draw counts in F1) |
| F6 | Turn post-processing on or off (with `--ui-demo`: English or German) |
| F7 | Turn all shadows on or off |
| F8 | Next clip on the animated robot |
| F10 | Tint the sun's four shadow cascades |
| G | Spawn or remove a crowd of animated robots (300, or `--crowd N`), each on one of the 14 clips |
| K | Switch animation skinning between GPU (default) and CPU |
| P (`--gpu-particles [N]`) | Switch the ember fountain between GPU (native Vulkan and SDL3) and CPU simulation |
| F1 (Debug) | Toggle the stats overlay (with the 3D draw calls, instanced draws and shadow tiles) |
| F2 (Debug) | Switch between the game and the in-game editor; `--editor` starts in it, with the top box selected. In the editor: right-drag orbits, middle-drag pans, wheel zooms, F frames the selection; left-click selects; W/E/R move/rotate/scale gizmo (Ctrl snaps); Ctrl+Z/Ctrl+Y undo/redo; Play/Stop run and restore the scene |

## Run

```sh
cd samples/Sandbox3D.Client && dotnet run              # play
cd samples/Sandbox3D.Client && dotnet run -- --smoke 3 # writes sandbox3d-smoke.png after 3 s and exits
cd samples/Sandbox3D.Client && dotnet run -- --ui-demo  # UI: nameplates, damage numbers, a 6x4 inventory, F6 switches English/German
cd samples/Sandbox3D.Client && dotnet run -- --ai-demo  # AI: two guards patrol, chase the hero on sight and search (behaviour tree, perception, MoveTo)
cd samples/Sandbox3D.Client && dotnet run -- --dialogue-demo  # dialogue: press E (gamepad Y) by the robot R-7 for a short quest conversation
cd samples/Sandbox3D.Client && dotnet run -- --dialogue-demo --editor --dialogue-panel  # ...and its conversation open in Window > Dialogue
dotnet run --project samples/Sandbox3D.Server -- --ticks 180
```

More flags, each turning on one thing:

| Flag | Shows |
|---|---|
| `--terrain`, `--hero-terrain` | Hills around the sandbox; the hero walks up one ([Terrain](../../docs/guides/terrain.md)) |
| `--cam-rig`, `--top-down` | A camera rig on the hero in a hut whose walls fade: B switches views, J shakes ([Cameras](../../docs/guides/cameras.md)) |
| `--ambience` | Forest sounds, a hut with reverb, footsteps by surface ([Audio](../../docs/guides/audio.md)) |
| `--ragdoll` | F shoots the hero into a ragdoll ([Animation](../../docs/guides/animation.md#ragdolls)) |
| `--trails` | Trails behind moving things ([Particles and trails](../../docs/guides/particles-and-trails.md#trails)) |
| `--profiler` | Times 120 frames and saves them to `sandbox3d-profile.json` |
| `--backend vulkan\|sdl3\|raylib`, `--window WxH`, `--msaa N` | The rendering backend, the window size, the anti-aliasing samples |

## Characters and navigation

- **Course** (`Sandbox3D.Shared/Hero.cs`): left of the pyramid, a ramp up to a deck, four 0.24 m steps down from it, and
  an orange kinematic platform that swings and turns beside the deck (`PlatformSystem` sets its velocity each tick).
- **Hero** (`HeroSystem`, shared): a `CharacterController3D` capsule moved once per fixed step after the physics step.
  Gravity, acceleration, `JumpAssist3D` (coyote time and buffering), riding the platform and leaving it with its speed
  are game code. It writes `AnimationParameters` (`speed`, `grounded`, `jump`, `wave`, `waveWeight`) from the fixed
  step, so the server runs it unchanged. The client only fills `HeroInput` from the keys and the camera's yaw.
- **Animation** (`assets/robot.animgraph.data.json`): a `Simple1D` locomotion tree (idle, walk at 1.6 m/s, run at
  4.5 m/s), a jump/fall state machine on the `jump` trigger and `grounded` bool, and an upper-body `Wave` layer masked
  to `Torso` whose weight is `waveWeight`. Footsteps fire through the graph and kick up dust.
- **IK** (`Characters.cs`): the head (with the neck) turns towards the nearest ball with `LookAtIK`. Foot placement
  uses `TwoBoneIK.PlaceOnGround` with `Animators.Raycast` wired to `PhysicsWorld3D.Raycast`. The robot's feet hang off
  its root bone, so the goals name the legs (`MidBone`, `RootBone`). Foot placement fades out in the air.
- **Walkers** (`Walkers.cs`, shared): eight robots with a `NavAgent` and a `CharacterController3D`. The navmesh is baked
  at startup, in the background, from the static colliders through `Yeti.Navigation.Physics3D`. `NavObstacle`s carve
  out the pyramid and the goal, and a one-way `NavOffMeshLink` drops off the deck. `WalkerBrainSystem` patrols
  (seeded); `WalkerMoveSystem` moves each controller by `DesiredVelocity` plus gravity and sets `speed` from it.
- **Pre-baked navmesh:** `--prebaked-navmesh` (client or server) loads `Sandbox3D.Shared/assets/sandbox.navmesh`
  instead of baking. Regenerate it with `dotnet run --project samples/Sandbox3D.Server -- --save-navmesh <path>`.
- **Server:** the hero, walkers, navmesh and parameters all run headless. The log line shows the hero, the polygon
  count and how many walkers are walking. Graphs and IK are client-only.
- **Check flags** (hidden): `--hero` (run up the ramp, jump off the deck, wave; writes `sandbox3d-hero-jump.png` and
  `-wave.png`), `--hero-platform` (ride the platform and log the hero's offset in its frame, which stays constant;
  `sandbox3d-hero-platform.png`), `--click-walk` (send every walker to one point; `sandbox3d-click-walk.png`),
  `--nav-debug` (start with N on), `--no-foot-ik`. Each logs the hero's graph layers and foot heights, or the agents' status.

## Shadows and instancing

- The sun casts 4 cascades of 1024 px over 60 m; the magenta spot light by the toon sphere and the warm point light
  (with a post beside it) cast shadows too. `ShadowsAndInstancing.cs` holds the field and the keys above.
- Flags: `--field` (start with the field shown), `--no-instancing`, `--cascade-debug`, `--cascades N`, and `--bench`
  (vsync off; logs the average frame time between second 1 and the smoke screenshot). `--orbit yaw,pitch,distance,x,y,z`
  sets where the camera starts, for screenshots.
- Measured on an RTX 4060 laptop (Release, 1600x900, `--smoke 3 --field --bench`): 32.5 ms a frame (31 FPS, 15,787 draw
  calls) with `--no-instancing`, 2.9 ms (340 FPS, 144 draw calls) with instancing.

## Forest: LOD, impostors, cutout and scatter

- `--forest` (`Forest.cs`): rolling hills around the play area with about 4,600 scattered firs and rocks: one
  `ScatterRenderer` drawing a `.scatter` file (written to `assets/forest.scatter` at startup by `ScatterPlacement`, with
  the hills' height function as the surface probe). Not entities. The firs have three mesh levels (about 2,700, 80 and
  18 triangles) of crossed leaf cards with an alpha-cutout, two-sided texture, then a billboard impostor, crossfading
  over 15% bands; their shadows use one level coarser. The rocks have two levels and fade out with distance. A ring of
  24 firs around the clearing are `LodGroup` + `MeshRenderer` entities, and six robot statues are `LodGroup` +
  `ModelRenderer` with an impostor baked from the model.
- Keys: L turns LOD off and on, I impostors. Flags: `--no-lod`, `--no-impostors`; `--bench` with `--smoke 6` logs the
  average frame time over seconds 2 to 6; `--lod-level N` (hidden) forces every object to level N, for screenshots;
  `--select-forest` (hidden, Debug) starts the editor with the forest selected for the scatter brush (Window > Scatter).
- Measured on an RTX 4060 laptop (Release, 1920x1080, `--forest --smoke 6 --bench --orbit 0.35,0.25,160,0,4,-90`):
  9.0 ms a frame with LOD and impostors, 8.3 ms with impostors off (the 18-triangle level all the way), 12.2 ms with LOD
  off (every fir at full detail).
- With `--terrain` as well, the forest grows on the sandbox's terrain instead of the hills mesh: the probe is
  `ScatterPlacement.OnTerrain`, so firs, rocks, the ring and the statues stand on the terrain's own triangles (sunk 20 cm,
  with `TerrainRendering.LodDistance` raised to 4 so far chunks keep enough detail). The terrain is 160 m across, so
  there are fewer instances (about 900).

## GPU skinning crowd

- `Crowd.cs`: G spawns a grid of robots behind the field, on a floor of their own, sharing one model; every 5th uses the
  toon surface shader and every 7th the `bob` shader (`assets/bob.frag` + `bob.vert`, a custom vertex shader that calls
  `yetiDeform`), so all three skin on the GPU and batch per shader. Their shadows animate in every shadow pass.
- Flags: `--crowd N` (start with N robots), `--skinning cpu|gpu`; with `--bench` the log line also says how many
  robots skinned on each path.
- Measured on an RTX 4060 laptop (Release, 1600x900, `--smoke 3 --bench`): 1.75 ms a frame without the crowd; 300 robots
  3.64 ms with GPU skinning (463 draw calls, 256 of them instanced) vs 172.9 ms with CPU skinning (16,384 draw
  calls); 500 robots 4.74 ms vs 222.0 ms.

## World, sky and atmosphere

Each behind a flag (`WorldAndSky.cs`), so the default sandbox is unchanged:

- `--sky`: a procedural `Sky` behind the main camera and a `TimeOfDay` driven by `assets/daycycle.data.json` (sun,
  ambient, fog and sky colours). The clock is the sample's: a game hour per 20 s, hold T for 30 times faster;
  `--hour H` picks the start (16.5 by default). The time shows top-right.
- `--ssao`: screen-space ambient occlusion on the main camera (`--ssao-full`, `--ssao-samples N` for measuring).
- `--decals`: a ball hitting something static leaves a scorch mark (pooled `Decals`, 20 s each); six marks and one
  placed `Decal` entity (orange) are there from the start, between the pyramid and the goal and behind the pyramid.
- `--stream`: a ring of 16 m cells around the sandbox (`Sandbox3D.Shared/assets/stream.streaming.data.json`, each a copy
  of `streamcell.scene.json` placed at its cell) loads and unloads around the hero; the count shows top-right.
  `Sandbox3D.Server --stream` loads every cell (`LoadAll`). With `--terrain` too, `CellsOnTerrainSystem` (Shared)
  drops each cell's flat tile and lifts its trees and rocks onto the terrain as the cell loads, on client and server.
- With `--terrain`, the ground box keeps its collider but isn't drawn: the terrain's clearing is level with its top.
  `--terrain --forest --sky --ssao --decals` shows every outdoor feature together (add `--stream` for the cells).
- `--bench-until S` stretches `--bench`'s window from second 1 to second S, for small differences.
- Measured on an RTX 4060 laptop (Release, 1600x900, `--smoke 10 --bench --bench-until 9.5`): about 3.4 ms a frame; SSAO
  (half resolution, 16 samples) under 0.3 ms more, within the noise; the decals 0.2–0.4 ms more.

## Scenes and prefabs

- **Ball prefab:** `Sandbox3D.Shared/assets/ball.scene.json` holds a `Prop`, a bullet `RigidBody3D`, a sphere
  `Collider3D`, interpolation, and a `MeshRenderer` whose mesh is the virtual path `yeti:mesh/sphere?...` with a
  `Material`. A left click spawns a copy. The server loads the same file and skips `MeshRenderer` (with one log line).
- **Save (F5):** every `Prop` entity is saved with `Scenes.Save` to `sandbox-save.scene.json` in the **working
  directory** (not the asset root, so saving never triggers a hot reload). Transform3D (with the box scale),
  RigidBody3D, Collider3D, MeshRenderer (primitive mesh path and material) and interpolation all round-trip.
- **Load (F9):** the props are deleted (`DeleteTree`) and the file is spawned. Velocities live in the physics engine,
  not in components, so they aren't saved: loaded props start at rest.
- `dotnet run -- --save-load-test` (hidden) spawns a ball, saves at fixed tick 60, loads at tick 61, logs the counts
  and exits.

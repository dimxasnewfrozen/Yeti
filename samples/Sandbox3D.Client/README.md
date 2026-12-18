# Sandbox3D

A small 3D physics sandbox that shows off M3: BepuPhysics v2 bodies (D-020) (boxes, spheres, capsules), a trigger volume,
`Camera3D` with an orbit camera, picking with `Cameras.ScreenRay`, meshes and materials, lights and fog,
and `Draw` gizmos and HUD. For M4 it adds scene save/load and a prefab.

- **Sandbox3D.Shared** (`SandboxPlugin`): the ground, a 30-box pyramid, spheres and capsules, the goal zone
  (a prefab, `assets/goal-zone.scene.json`, placed as a linked instance; its `GoalZoneCounter` script keeps the
  `GoalCount` resource from the `TriggerEnter3D`/`TriggerExit3D` events physics raises on scripts), respawn below y = -20, and the `reset` action.
  Deterministic layout and seed; runs identically on client and server.
- **Sandbox3D.Client**: meshes for every collider, the orbit camera, shooting balls, lights, fog, grid and HUD.
- **Sandbox3D.Server**: the same simulation headless; logs tick, body count and goal count once a second.

## Controls

| Input | Action |
|---|---|
| Right mouse drag | Orbit |
| Mouse wheel | Zoom |
| WASD / arrows | Pan the orbit target |
| Left click | Shoot a ball through the cursor |
| R | Reset the stack |
| F5 | Save the props to `sandbox-save.scene.json` |
| F9 | Delete the props and load the saved ones |
| F3 | Show or hide the field of 5,000 swaying blocks (instanced `MeshRenderer`s with a custom vertex shader) |
| F4 | Turn automatic instancing on or off (compare the frame time and the draw counts in F1) |
| F7 | Turn all shadows on or off |
| F10 | Tint the sun's four shadow cascades |
| G | Spawn or remove a crowd of animated robots (300, or `--crowd N`), each on one of the 14 clips |
| K | Switch animation skinning between GPU (default) and CPU |
| F1 (Debug) | Toggle the stats overlay (with the 3D draw calls, instanced draws and shadow tiles) |
| F2 (Debug) | Switch between the game and the in-game editor; `--editor` starts in it, with the top box selected. In the editor: right-drag orbits, middle-drag pans, wheel zooms, F frames the selection; left-click selects; W/E/R move/rotate/scale gizmo (Ctrl snaps); Ctrl+Z/Ctrl+Y undo/redo; Play/Stop run and restore the scene |

## Run

```sh
cd samples/Sandbox3D.Client && dotnet run              # play
cd samples/Sandbox3D.Client && dotnet run -- --smoke 3 # writes sandbox3d-smoke.png after 3 s and exits
dotnet run --project samples/Sandbox3D.Server -- --ticks 180
```

## Shadows and instancing (M16)

- The sun casts 4 cascades of 1024 px over 60 m; the magenta spot light by the toon sphere and the warm point light
  (with a post beside it) cast shadows too. `ShadowsAndInstancing.cs` holds the field and the keys above.
- Flags: `--field` (start with the field shown), `--no-instancing`, `--cascade-debug`, `--cascades N`, and `--bench`
  (vsync off; logs the average frame time between second 1 and the smoke screenshot). `--orbit yaw,pitch,distance,x,y,z`
  sets where the camera starts, for screenshots.
- Measured on the dev machine (Release, 1600x900, `--smoke 3 --field --bench`): 32.5 ms a frame (31 FPS, 15,787 draw
  calls) with `--no-instancing`, 2.9 ms (340 FPS, 144 draw calls) with instancing.

## GPU skinning crowd (M16)

- `Crowd.cs`: G spawns a grid of robots behind the field, on a floor of their own, sharing one model; every 5th uses the
  toon surface shader and every 7th the `bob` shader (`assets/bob.frag` + `bob.vert`, a custom vertex shader that calls
  `yetiDeform`), so all three skin on the GPU and batch per shader. Their shadows animate in every shadow pass.
- Flags: `--crowd N` (start with N robots), `--skinning cpu|gpu`; with `--bench` the log line also says how many
  robots skinned on each path.
- Measured on the dev machine (Release, 1600x900, `--smoke 3 --bench`): 1.75 ms a frame without the crowd; 300 robots
  3.64 ms with GPU skinning (463 draw calls, 256 of them instanced) vs 172.9 ms with CPU skinning (16,384 draw
  calls); 500 robots 4.74 ms vs 222.0 ms.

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

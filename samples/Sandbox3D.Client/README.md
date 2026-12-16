# Sandbox3D

A small 3D physics sandbox that shows off M3: Box3D bodies (boxes, spheres, capsules), a trigger volume,
`Camera3D` with an orbit camera, picking with `Cameras.ScreenRay`, meshes and materials, lights and fog,
and `Draw` gizmos and HUD.

- **Sandbox3D.Shared** (`SandboxPlugin`): the ground, a 30-box pyramid, spheres and capsules, the goal zone
  (`GoalCount` resource from `TriggerEnter`/`TriggerExit`), respawn below y = -20, and the `reset` action.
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
| F1 (Debug) | Toggle the debug overlay |

## Run

```sh
cd samples/Sandbox3D.Client && dotnet run              # play
cd samples/Sandbox3D.Client && dotnet run -- --smoke 3 # writes sandbox3d-smoke.png after 3 s and exits
dotnet run --project samples/Sandbox3D.Server -- --ticks 180
```

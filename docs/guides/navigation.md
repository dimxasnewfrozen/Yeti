# Navigation

`Yeti.Navigation` finds paths and steers agents along them:

- **3D navmeshes**, built with DotRecast (a C# port of Recast and Detour). Bake one at runtime in the background, or bake once and ship it as a `.navmesh` asset.
- **A 2D grid** with A*, filled from a tile map or by your own code.
- **Agents**: a `NavAgent` component that plans a path, follows it, avoids other agents and tells you the velocity it wants.

Navigation only answers "how do I get there". Deciding *where* to go (patrols, chasing, fleeing) is your game's AI code. The package is pure C# with no graphics, so it runs on servers and in tests.

## Setting it up

In YetiEditor, open **Packages** and add **Navigation**. The agent's size and the other settings are in the form there ([Packages](editor.md#packages)). If the project has 3D physics, navmeshes bake from your colliders too.

**In code instead,** add the package to your shared project and the plugin to your shared gameplay plugin:

```xml
<YetiReference Include="Yeti.Navigation" />
<!-- Only if you want to bake from Yeti.Physics3D colliders: -->
<YetiReference Include="Yeti.Navigation.Physics3D" />
```

```csharp
using Yeti.Navigation;
using Yeti.Navigation.Physics3D;

app.AddPlugin(new NavigationPlugin(new NavigationConfig
{
    // The agent the navmesh is for: 0.35 m wide, 1.5 m tall, climbing 0.3 m steps.
    NavMesh = new NavMeshSettings { AgentRadius = 0.35f, AgentHeight = 1.5f, AgentMaxClimb = 0.3f },
}));
app.AddPlugin(new NavigationPhysics3DPlugin()); // bake from the physics colliders (optional)
```

Either way you get three resources: `NavMesh3D`, `NavGrid2D` and `NavAgents`. It also registers the `.navmesh` asset loader and adds two systems. One applies finished bakes at the start of each frame. The other steers agents in `FixedUpdate`.

## Baking a navmesh

Nothing is baked automatically. You choose when to bake, and what from.

### At runtime, in the background

`NavMesh3D.BakeAsync()` collects geometry from the mesh's `Sources` on the calling thread, then bakes on a background thread. The result replaces the navmesh at the start of the first frame after it finishes, so a frame never waits for a bake. Bake once your level exists, for example at the end of startup:

```csharp
app.OnStartup(a =>
{
    // ... create the level first ...
    var bake = a.Resources.Get<NavMesh3D>().BakeAsync();
});
```

- `NavMesh3D.IsReady` says whether there is a navmesh to query. Until then, agents wait.
- The returned `NavBakeJob` has `IsCompleted`, `Succeeded`, `Error`, `Data` and `Cancel()`. A newer bake cancels an older one.
- `Version` goes up whenever the navmesh changes, and agents re-plan when it does.

With `NavigationPhysics3DPlugin`, the source is every **static** body with a non-trigger `Collider3D`: boxes, spheres, capsules, and the triangles of mesh and convex-hull colliders (once their `CollisionMesh` has loaded). To change what's included, configure the source:

```csharp
app.AddPlugin(new NavigationPhysics3DPlugin(source =>
{
    source.IncludeKinematic = true;     // kinematic bodies, where they stand at bake time
    source.CategoryMask = 1u << 0;      // only colliders in category 0
}));
```

Your own geometry (terrain, a procedural level) goes in through an `INavGeometrySource` added to `NavMesh3D.Sources`, or through `BakeAsync(NavGeometry)` with a `NavGeometry` you fill yourself (`AddTriangles`, `AddBox`, `AddSphere`, `AddCapsule`). Triangles are walkable where they face up within `AgentMaxSlope`. Winding is counter-clockwise seen from the front.

### Baked once and saved

For big levels, bake ahead of time and ship the result. `NavMeshData.Save` writes a `.navmesh` file. In the game, load it like any asset and hand it to the navmesh, which follows its hot reloads. `Use`, `SetData` and `Clear` cancel a bake still running, so a late bake never replaces the navmesh you chose. Loading checks a file before allocating for it: its tile grid must match its bounds, and every index inside its tiles must be in range.

```csharp
// A tool, a test or a server flag: bake now, on this thread, and save.
var geometry = new NavGeometry();
geometry.AddBox(new Vector3(30, 1, 30), Matrix4x4.CreateTranslation(0, -0.5f, 0));
var data = navMesh.Bake(geometry);
using (var file = File.Create("level.navmesh")) data.Save(file);

// The game: use the saved navmesh instead of baking.
var assets = app.Resources.Get<AssetServer>();
navMesh.Use(NavMeshAsset.Load(assets, "level.navmesh"), assets);
```

By default the file also holds the source geometry, which obstacles need to carve the navmesh at runtime. `Save(stream, includeSource: false)` writes a smaller file that can't change after loading.

### Settings

`NavMeshSettings` describes the agent and how finely the level is sampled. Units are meters and degrees.

| Setting | Default | What |
|---|---|---|
| `AgentRadius` | 0.5 | How far the navmesh stays from walls. |
| `AgentHeight` | 2 | The clearance an agent needs under ceilings. |
| `AgentMaxClimb` | 0.4 | The highest ledge an agent steps up. |
| `AgentMaxSlope` | 45 | The steepest walkable slope. |
| `CellSize` / `CellHeight` | 0.25 / 0.1 | The sampling grid. Smaller is more accurate and slower to bake: keep `CellSize` at a half to a third of `AgentRadius`. |
| `TileSize` | 64 | Cells per tile side. Obstacles rebuild whole tiles. |
| `Partition` | `Watershed` | How regions are split: `Watershed`, `Monotone` (fastest) or `Layers`. |

A navmesh fits one agent size. For very different sizes, bake a navmesh per size.

## Queries

`NavMesh3D` answers questions on the main thread, without allocating once warm. Positions are snapped to the navmesh within `QueryExtents` (2 × 4 × 2 m by default).

```csharp
var navMesh = app.Resources.Get<NavMesh3D>();
Span<Vector3> corners = stackalloc Vector3[32];
var status = navMesh.FindPath(start, end, corners, out var count);   // Complete, Partial or Failed
if (navMesh.Raycast(start, end, out var wall)) { /* a wall at wall.Point */ }
if (navMesh.SamplePosition(clicked, 1.5f, out var onMesh)) { /* the nearest walkable point */ }
```

- **`FindPath`** writes the path's corners: the start, each turn, the end. `Partial` means the end can't be reached and the path leads as close as it can. A `List<Vector3>` overload exists too.
- **`Raycast`** walks along the navmesh surface and reports the first wall. Use it for "can I walk straight there" checks.
- **`SamplePosition`** and **`ClosestPoint`** find the nearest point on the navmesh, for example to snap a clicked point.

## Area costs

Every navmesh polygon has an **area** from 0 to 63. Geometry is `NavArea.Walkable` (63) by default, and `NavArea.NotWalkable` (0) carves. Areas 1 to 62 are yours to name: water, road, mud. Mark them in the bake input:

```csharp
const byte Water = 1;
geometry.AddAreaBox(new Vector3(-5, -1, -5), new Vector3(5, 0.5f, 5), Water);
```

A `NavQueryFilter` prices areas and picks which polygons a query may use. A polygon's cost is its length times its area's cost, so keep costs at 1 or more:

```csharp
var wader = new NavQueryFilter();
wader.SetAreaCost(Water, 5f);                 // happy to wade, but prefers dry land
navMesh.FindPath(start, end, corners, out _, wader);

// Agents pick a filter by index.
var agents = app.Resources.Get<NavAgents>();
agents.Filters.Add(null);   // 0: the default
agents.Filters.Add(wader);  // 1: NavAgent.Filter = 1
```

Each area also gets polygon **flags** (`NavMeshSettings.SetAreaFlags`), which a filter's `IncludeFlags` and `ExcludeFlags` test. Use flags to close a door to every agent at once, or to keep some agents out of certain areas.

## Off-mesh links

An off-mesh link connects two points agents can't walk between: a jump down, a gap, a ladder. As a component its `Start` and `End` are in the entity's local space, and they are baked into the navmesh:

```csharp
// A one-way drop from a ledge 1.2 m up to the ground 1.4 m further out.
app.World.CreateEntity(new Transform3D(ledgeEdge), new NavOffMeshLink(new Vector3(0.3f, 0, 0), new Vector3(-1.4f, -1.2f, 0), bidirectional: false));
```

Each end must lie within `Radius` (0.5 m) of the navmesh. Links are baked, so after adding or moving one, bake again or call `RebuildTiles` around it. While an agent crosses a link, its status includes `NavAgentStatus.OnOffMeshLink`, so you can play a jump or a climb.

## Obstacles

A `NavObstacle` carves a hole in the navmesh at runtime: a door, a crate, a parked cart. Adding, moving (more than `ObstacleMoveThreshold`, 0.1 m), turning or removing one rebuilds the tiles it touches on a background thread. Agents re-plan when the rebuild lands.

```csharp
app.World.CreateEntity(new Transform3D(cratePosition), NavObstacle.Box(new Vector3(1.2f, 1, 1.2f)) with { Offset = new Vector3(0, 0.5f, 0) });
app.World.CreateEntity(new Transform3D(pillarPosition), NavObstacle.Cylinder(0.5f, 3f));
```

Obstacles stay upright (only yaw counts), and the hole grows by `AgentRadius`, like walls do. Carving needs the bake's source geometry: it works on navmeshes baked at runtime and on `.navmesh` files saved with their source.

## The 2D grid

`NavGrid2D` is a grid of cell costs with A*. A cost of 0 blocks a cell, 1 is normal ground, and higher costs (up to 255) make paths avoid a cell when they can. Units are world units: pixels, +Y down.

The easy way is to let a tile map drive it. Add `NavGridSource2D` to the map entity, and the grid is rebuilt from the map's collision layers whenever its cells change:

```csharp
mapEntity.Add(new NavGridSource2D());
```

Or fill it yourself:

```csharp
var grid = app.Resources.Get<NavGrid2D>();
grid.Resize(40, 30, new Vector2(16, 16));    // 40 x 30 cells of 16 px
grid.SetWalkable(10, 5, false);
grid.SetCost(new Rect(0, 0, 160, 64), 4);    // a muddy strip, in world units

var path = new List<Vector2>();
var status = grid.FindPath(new Vector2(8, 8), new Vector2(600, 400), path);
```

`Connectivity` (four or eight neighbours), `Diagonals` (whether diagonal steps may cut corners), `Smoothing` (string-pulling the path) and `MaxSearchNodes` are settings on the grid. `HasLineOfSight` and `ClosestWalkable` help with AI checks.

## Agents

A `NavAgent` on an entity with a `Transform3D` steers on the navmesh; on a `Transform2D` entity, it steers on the grid. Set a destination, and every fixed step the agent plans, follows its corners, avoids other agents and writes what it wants:

```csharp
var walker = app.World.CreateEntity(new Transform3D(start), new NavAgent { Speed = 2f, Radius = 0.4f });
walker.Get<NavAgent>().SetDestination(target);
```

| Field | Default | What |
|---|---|---|
| `Speed`, `Acceleration` | 3.5, 8 | Top speed (units/s) and how fast velocity changes (units/s²). |
| `AngularSpeed` | 2π | How fast `Facing` turns (radians/s). |
| `StoppingDistance` | 0.1 | How close counts as arrived. |
| `Radius`, `Height` | 0.5, 2 | For avoidance, and for finding the navmesh under the agent. |
| `Avoidance`, `AvoidancePriority` | true, 50 | Whether it avoids others; it gives way to agents with the same or a lower number. Others avoid it either way. |
| `Filter` | 0 | Which `NavAgents.Filters` entry prices the navmesh. |
| `MovesTransform` | false | Let the agent move its own transform (clamped to the navmesh polygons its `Filter` allows, or out of blocked cells). |

It writes these outputs:

- **`DesiredVelocity`:** the velocity it wants this step, after avoidance and acceleration. In 3D it is horizontal; gravity and slopes are the mover's job.
- **`Facing`:** the yaw it turns towards the direction of travel. In 3D, 0 faces +Z.
- **`Status`:** flags: `HasPath`, `PathPending`, `Arrived`, `PathFailed`, `PartialPath`, `OnOffMeshLink`. Test them with `agent.Is(NavAgentStatus.Arrived)`.
- **`SteeringTarget`**, **`RemainingDistance`**.

`Stop()` drops the destination. `NavAgents.GetPath(entity, span)` copies an agent's remaining path, for debug lines.

Planning is budgeted: at most `MaxPathRequestsPerStep` (16) paths are found per step, and waiting agents report `PathPending`. Moving agents re-plan every `RepathInterval` (1 s), when their destination changes, and when the navmesh does. Avoidance steers around other agents, not walls: the path keeps agents off walls. Each agent avoids its nearest `AvoidanceMaxNeighbours` (6) neighbours in range.

### Wiring agents to character controllers

The agent only steers. The usual mover in 3D is a [character controller](physics.md#character-controllers), which adds gravity, climbs steps and collides with props. The agent system runs at `SystemOrder.BeforePhysics - 100`, so a system that runs later in the same step reads this step's `DesiredVelocity`:

```csharp
using Yeti.Animation;
using Yeti.Navigation;
using Yeti.Physics3D;

/// <summary>Moves each agent's character controller by what the agent wants, plus gravity, and feeds its animation.</summary>
public sealed class AgentMoverSystem(PhysicsWorld3D physics) : QuerySystem<Transform3D, NavAgent, Faller>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                ref readonly var agent = ref chunk.Span2[i];
                ref var fall = ref chunk.Span3[i].Speed;
                var grounded = entity.TryGet<CharacterControllerState3D>(out var state) && state.IsGrounded;
                fall = grounded ? 0f : fall + 20f * Delta;
                physics.Move(entity, (agent.DesiredVelocity with { Y = -fall }) * Delta);
                chunk.Span1[i].Rotation = Quaternion.CreateFromYawPitchRoll(agent.Facing, 0, 0);
                entity.SetAnimationFloat("speed", agent.DesiredVelocity.Length());
            }
    }
}

/// <summary>An agent's vertical speed.</summary>
public struct Faller : IComponent { public float Speed; }

// After the physics step, so controllers ride moving platforms without lag.
app.AddSystem(Phase.FixedUpdate, new AgentMoverSystem(app.Resources.Get<PhysicsWorld3D>()));
```

Make the controller and the bake agree: `NavMeshSettings.AgentMaxClimb` no higher than the controller's `StepHeight`, and `AgentRadius` at least the controller's radius. A kinematic body or your own code works as a mover too. `MovesTransform = true` is the simplest, with no physics at all.

## Seeing it

The `Sandbox3D` sample draws its navmesh with **N**, using `NavMesh3D.GetDebugEdges`, `GetDebugTriangles` and `GetDebugOffMeshLinks`, plus each walker's path from `NavAgents.GetPath`. `NavAgents.GetDebugAgents` lists every agent's position, radius, velocity and status. The data is plain Yeti types, so you can draw it with `Draw` or in your own tools.

## In the Sandbox3D sample

- Eight walking robots, each a `NavAgent` plus a `CharacterController3D` (`samples/Sandbox3D.Shared/Walkers.cs`).
- The navmesh is baked at startup in the background from the static colliders, through the physics bridge. `NavObstacle`s carve out the dynamic pyramid and the goal zone, and a one-way `NavOffMeshLink` drops off the deck.
- A seeded patrol system picks where to go. That's game code: it runs before the agent system. It starts on a fixed step (`Walkers.PatrolStartTick`), not when the background bake happens to finish, so client and server make the same choices on the same steps.
- **Ctrl+click** sends the walkers near the clicked point running there, spread around it with `SamplePosition`.
- Each walker's `speed` animation parameter comes from `DesiredVelocity`, so the animation graph blends walk and run.
- `--prebaked-navmesh` loads `sandbox.navmesh` instead of baking; `Sandbox3D.Server --save-navmesh <file>` writes it.

## On a server

Everything here is headless. A dedicated server bakes or loads the same navmesh and steers the same agents. Put the agents, and the system that moves them, in shared gameplay code. If clients predict their own player, only that player re-simulates: agents are server state that you replicate (their `Transform3D`, and `AnimationParameters` for their animation).

Steering is deterministic for the same inputs on one platform and doesn't allocate in steady state. Bakes run on worker threads; everything else runs on the main thread.

## Limits

- One navmesh agent size per `NavMesh3D`. Bake several navmeshes for very different sizes.
- Obstacles carve whole tiles in the background. A moving obstacle is a few frames behind, so use avoidance (other agents) or physics for fast-moving things.
- Off-mesh links are baked: moving one needs a re-bake or `RebuildTiles`.
- Avoidance is between agents only. Static and dynamic props are kept out by the navmesh (bake or carve them) or by the mover's collisions.
- No crowd formations, flow fields or hierarchical paths over huge worlds.
- The 2D grid is a single layer with no off-mesh links. 2D agents need 2D-sized settings (pixels).

## See also

- [AI](ai.md): behaviour trees, utility brains and perception that decide where to go, with `MoveTo` driving agents through the `Yeti.AI.Navigation` bridge.
- [Physics](physics.md#character-controllers): character controllers, the usual mover.
- [Animation](animation.md#animation-graphs): driving locomotion from `speed`.
- API: [NavMesh3D](xref:Yeti.Navigation.NavMesh3D), [NavAgent](xref:Yeti.Navigation.NavAgent), [NavAgents](xref:Yeti.Navigation.NavAgents), [NavGrid2D](xref:Yeti.Navigation.NavGrid2D), [NavMeshData](xref:Yeti.Navigation.NavMeshData), [NavObstacle](xref:Yeti.Navigation.NavObstacle), [NavOffMeshLink](xref:Yeti.Navigation.NavOffMeshLink), [NavQueryFilter](xref:Yeti.Navigation.NavQueryFilter), [PhysicsNavGeometrySource](xref:Yeti.Navigation.Physics3D.PhysicsNavGeometrySource).

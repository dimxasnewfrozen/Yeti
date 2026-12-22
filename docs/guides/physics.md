# Physics

Yeti has two physics packages with the same shape:

| Package | Library | Units |
|---|---|---|
| `Yeti.Physics2D` | Box2D.NET | pixels, +Y down (`Physics2DConfig.PixelsPerMeter` converts) |
| `Yeti.Physics3D` | BepuPhysics v2 | meters, +Y up |

Both are pure C#, so they run on servers and in tests.

**To add one,** open **Packages** in YetiEditor and add **2D physics** or **3D physics**. Gravity and the other settings are in the form there ([Packages](editor.md#packages)). Games from the 2D template have 2D physics already.

**In code instead:** put `<YetiReference Include="Yeti.Physics3D" />` in `<Game>.Shared.csproj` and `app.AddPlugin<Physics3DPlugin>()` in your shared gameplay plugin (`Physics2DPlugin` for 2D). Pass a `Physics3DConfig` to set it up there.

[Your first 2D game](first-2d-game.md) and [Your first 3D scene](first-3d-scene.md) walk through the basics; this page is the reference.

## Bodies and colliders

An entity gets a body when it has a transform, a `RigidBody2D`/`RigidBody3D` and a `Collider2D`/`Collider3D`. The body is created on the next fixed step and removed when any of the three goes.

- **`Type`:** `Static` (never moves), `Kinematic` (moved by your code, pushes others) or `Dynamic` (moved by physics).
- **Colliders:** 2D has `Box`, `Circle` and `Capsule`; 3D has `Box`, `Sphere`, `Capsule`, `ConvexHull` and `Mesh`. Each has friction, restitution, density, `IsTrigger`, and a `Category`/`Mask` pair for filtering. In 3D, solid colliders with the same nonzero `Group` never collide with each other (a ragdoll's limbs, a vehicle's parts).
- **Scale is ignored.** Size the collider to match the visual.

The physics step runs in `FixedUpdate` at `SystemOrder.Physics`. Systems at `BeforePhysics` run before it (apply input there); systems at the default order run after it and see that step's contacts.

The `PhysicsWorld2D`/`PhysicsWorld3D` resources move bodies and ask questions: `GetVelocity`, `SetVelocity`, `ApplyImpulse`, `ApplyForce`, `IsAwake`, `Raycast`, `OverlapBox` and more.

### Parenting

- **Dynamic bodies should be root entities.** Physics owns their position.
- **Static and kinematic children follow their parent.** When the parent is a body that physics moves, its static and kinematic children are moved in the same step, so they don't trail one step behind.

### Sleeping and waking

Bodies that stop moving fall asleep, which costs nothing. They wake on contact, when you set their velocity or apply a force, and in two cases you might not expect:

- **2D:** setting `PhysicsWorld2D.Gravity` wakes every dynamic body, so sleeping bodies feel the new gravity.
- **3D:** changing a collider's `Mask` wakes the bodies touching it, so a body resting on a floor that stops colliding with it falls instead of hanging in the air.

## Mesh colliders (3D)

For shapes that aren't boxes, spheres or capsules, point a collider at a model file through a `CollisionMesh`. It reads only the vertex positions of an `.obj`, `.gltf` or `.glb` file, with no GPU, so **a server collides with the same model the client draws**.

| Shape | Use it for | Bodies |
|---|---|---|
| `ConvexHull` | rocks, crates, props: the convex hull of the vertices | any, including dynamic; mass from the hull's volume |
| `Mesh` | level geometry and other concave shapes: the triangles themselves | **static or kinematic only** |

```csharp
using System.Numerics;
using Yeti;
using Yeti.Assets;
using Yeti.Physics3D;
using Yeti.Transforms;

var assets = app.Resources.Get<AssetServer>();
var rockShape = CollisionMesh.LoadNow(assets, "rock.glb");
var levelShape = CollisionMesh.LoadNow(assets, "level.glb");

app.World.CreateEntity(new Transform3D(new Vector3(0, 5, 0)), new RigidBody3D(BodyType3D.Dynamic), Collider3D.ConvexHull(rockShape));
app.World.CreateEntity(new Transform3D(), new RigidBody3D(BodyType3D.Static), Collider3D.TriangleMesh(levelShape));
```

In the editor, set the collider's `Shape` and drop the model file on its `Mesh` field. Scenes save it as the file's path. The collider's `Size` scales the mesh per axis.

Limits to know:

- **Mesh colliders are one-sided.** Triangles collide, and are hit by rays, from their front (vertices counter-clockwise, the glTF and OBJ convention).
- **Two mesh colliders never collide with each other.** A dynamic body with a `Mesh` collider is simulated as kinematic; use `ConvexHull`, or several bodies, for moving parts.
- **Big or broken files are refused.** A file over `Physics3DConfig.CollisionMeshMaxVertices` or `CollisionMeshMaxTriangles` (2²² each) or `CollisionMeshMaxNodeVisits` (65,536), or with out-of-range indices or non-finite positions, fails to load before anything is allocated.
- glTF positions must be plain floats (no quantization or Draco), and buffer files must be inside the asset folder.
- Until the mesh has loaded, the collider has no body.

## Raycasts and triggers

`Raycast` returns the closest hit (`Entity`, `Point`, `Normal`, `Distance`, `Fraction`). By default **triggers are ignored**. The overload with `includeTriggers` lets a ray hit them too, for line-of-sight checks against zones or pickups:

```csharp
var physics = app.Resources.Get<PhysicsWorld3D>();
if (physics.Raycast(origin, direction, 50f, uint.MaxValue, includeTriggers: true, out var hit))
{
    // hit.Entity may be a trigger now
}
```

`PhysicsWorld2D.Raycast` has the same overload. A ray that starts inside a collider doesn't hit that collider.

**Sphere casts (3D).** `PhysicsWorld3D.SphereCast(origin, direction, distance, radius, mask, out hit)` sweeps a sphere: a thick ray, for camera collision ([Cameras](cameras.md#collision)), projectiles with a size, or a line of sight that a crack can't sneak through.

- `hit.Distance` is how far the center travelled before touching, so the sphere fits at `origin + direction * hit.Distance`.
- `hit.Point` is the contact point.
- Triggers are ignored, and so is anything the sphere overlaps at the start.

**Surface materials (3D).** Tag colliders with a `ColliderSurface` and terrain layers with `TerrainLayer.Surface`. Then `SurfaceAt(point)` and `SurfaceOf(hit)` tell you what's underfoot: grass, rock, wood. See [Audio](audio.md#surface-materials).

## Events

Contacts and triggers reach your code two ways:

- **Systems** read the `CollisionEvents2D`/`CollisionEvents3D` resource after the physics step: `Begin` and `End` contacts, trigger enters and exits, and broken joints.
- **Scripts** on the entities involved implement `IScriptHandler<TriggerEnter3D>` and friends ([Scripts and data assets](scripts-and-data-assets.md#events-collisions-triggers-and-your-own)).

## Joints

A joint is a plain component, `Joint2D` or `Joint3D`, that names body A and body B by `Entity`. A null `BodyA` means the joint's own entity; a null `BodyB` means the world. The factory methods cover the common kinds:

| 2D | 3D |
|---|---|
| `Revolute`, `Distance`, `Rope`, `Spring`, `Prismatic`, `Wheel`, `Weld`, `TargetJoint` | `BallSocket`, `Hinge`, `Distance`, `Rope`, `Spring`, `Weld`, `Slider`, `SwingTwist`, `TargetJoint` |

Joints have limits, motors and springs, can break at a `BreakForce`/`BreakTorque` (reported as `JointBrokenEvent2D`/`3D`), and save in scenes.

### Anchors inside prefabs

A joint to the world has its world-side anchor (`AnchorB`) in world coordinates by default. That doesn't work in a prefab, which can be placed anywhere. Set `AnchorSpace` to `Local` (`AnchorSpace2D.Local` or `AnchorSpace3D.Local`), and the anchor, the axis and the reference rotation become relative to where the joint's entity was placed:

```csharp
// A plank hinged to the world at a point 0.5 m to the left of where its entity is placed.
var hinge = Joint3D.Hinge(default, new Vector3(-0.5f, 0, 0), new Vector3(-0.5f, 0, 0), Vector3.UnitZ, Vector3.UnitZ);
hinge.AnchorSpace = AnchorSpace3D.Local;
plank.Add(hinge);
```

The placement is taken when the joint is built, and again whenever something other than the simulation moves the entity (a scene edit, a teleport, a restore).

### Seeing joints

In the editor, **View > Physics > Joints** draws every acting joint: anchors, axes, limits and lengths. In code, `PhysicsWorld2D.GetJointDebugShapes` and `PhysicsWorld3D.GetJointDebugShapes` fill a list with the same geometry as Yeti types, for your own debug drawing.

## Character controllers

A **character controller** moves a player or an NPC the way players expect, not the way physics would: it doesn't tip over, bounce or get shoved around. `CharacterController2D` and `CharacterController3D` are kinematic capsules (or boxes) moved by shape casts. On each move it:

- slides along walls;
- walks up slopes up to `SlopeLimit`, and slides down steeper ones;
- climbs steps up to `StepHeight`;
- sticks to the ground over small drops;
- rides moving and turning platforms;
- pushes the dynamic bodies it walks into.

Speeds, gravity and jumping stay in your code, so the feel is yours.

### Moving

Put the controller on an entity with a transform, without a `RigidBody` or `Collider`. The entity gets a kinematic body of the controller's shape, so raycasts, triggers, other controllers and dynamic bodies all see it. Then call `Move` once per fixed step with the motion for that step:

```csharp
using System.Numerics;
using Yeti;
using Yeti.Input;
using Yeti.Physics3D;
using Yeti.Transforms;

/// <summary>Your game's own motion state.</summary>
public struct Mover : IComponent { public Vector3 Velocity; }

public sealed class PlayerMoveSystem(PhysicsWorld3D physics, InputAction move, InputAction jump) : QuerySystem<Mover, JumpAssist3D>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                ref var v = ref chunk.Span1[i].Velocity;
                entity.TryGet<CharacterControllerState3D>(out var state);   // the last move's result
                var input = move.Vector;                                      // y-down: W gives -1
                (v.X, v.Z) = (input.X * 5f, input.Y * 5f);
                if (chunk.Span2[i].Update(state.IsGrounded, jump.WasPressedFixed, Delta))
                    v.Y = 7f + state.PlatformVelocity.Y;                     // jump
                else if (state.IsGrounded) v.Y = 0f;
                else v.Y -= 20f * Delta;                                      // gravity is yours
                physics.Move(entity, v * Delta);
            }
    }
}

// The entity's origin at its feet: the capsule sits half its height above it.
app.World.CreateEntity(new Transform3D(spawn),
    CharacterController3D.Capsule(0.4f, 1.8f) with { Offset = new Vector3(0, 0.9f, 0) },
    new Mover(), new JumpAssist3D());
// After the physics step, so a platform has already moved this step and riding it has no lag.
app.AddSystem(Phase.FixedUpdate, new PlayerMoveSystem(app.Resources.Get<PhysicsWorld3D>(), move, jump));
```

- **Under a parent** (a character prefab placed as a [linked instance](scenes-and-prefabs.md#linked-scenes)), the controller still moves in world space: `Move` places it through the parent chain's current transforms and writes the result back relative to the parent, and `CharacterControllerState` stays in world space. The parent's own motion isn't swept: the character just goes where the parent puts it, like a teleport, and the next move pushes it out of anything it then overlaps. So parent controllers to placement roots that don't move every step. To ride something that moves, stand on it (`RidePlatforms`). Prediction replays work the same as for a root.
- **Call `Move` every step, even with zero motion.** That's when the controller rides its platform and refreshes its ground state.
- **Run the system after the physics step** (the default order): platforms have already moved, so the rider keeps up with them.
- **`Move` returns `CollisionFlags3D`**: `Sides` for a wall or a too-steep slope, `Above` for a ceiling (stop rising), `Below` for walkable ground.
- **The transform is the source of truth.** Write its position to teleport.
- **The shape never rotates with the entity,** so `Transform3D.Rotation` is free for facing.
- **It can't tunnel.** Each move is a series of shape casts, so even a fast move stops at the first surface.

2D is the same in pixels with +Y down: `PhysicsWorld2D.Move(entity, Vector2)`, `CharacterController2D.Capsule(new Vector2(16, 32))` or `.Box(...)`.

### State and hits

After each move, `CharacterControllerState3D` (or `2D`) says what happened. The physics step adds it to every controller entity that doesn't have it yet.

| Field | What |
|---|---|
| `IsGrounded` | Standing on walkable ground. |
| `GroundNormal`, `GroundPoint`, `GroundEntity` | What it stands on. |
| `Velocity` | The actual velocity over the move, platform motion included. |
| `PlatformVelocity` | What the platform added. Subtract it for "how fast am I walking"; add it to a jump to leave a moving platform with its speed. |
| `CollisionFlags` | Which sides touched something. |
| `JustLanded`, `JustLeftGround` | True for the one move where that happened, for landing sounds and coyote time. |

Every entity the move touched is listed in `PhysicsWorld3D.ControllerHits` until the next move. It is also raised as a `ControllerHit3D` event on the scripts of both entities, once per pair per move, inside the `Move` call. The event carries `Point`, `Normal`, `MoveDirection` and `SelfIsController`. A handler may move another controller: each move's hits are still delivered once each, to the right entities.

### Jump assist

`JumpAssist3D` and `JumpAssist2D` are optional components for the two tricks that make jumping feel fair:

- **Coyote time:** a jump still works for `CoyoteTime` (0.1 s) after walking off a ledge.
- **Jump buffering:** a press up to `BufferTime` (0.1 s) before landing jumps on landing.

Call `Update(grounded, pressed, Delta)` once per step with the fixed-step press (`WasPressedFixed`). It returns true when the character should jump now. Nothing in the engine reads it; it's plain data, so it saves in scenes and replicates with a predicted player.

### Platforms and pushing

- **Riding:** standing on any moving body, kinematic or dynamic, carries the controller with it (`RidePlatforms`). A platform turning about `Up` also turns the entity's rotation (`RotateWithPlatform`). Move a kinematic platform by its velocity (`SetVelocity`, `SetAngularVelocity`) so the step carries it smoothly. The carry is swept like any other motion, so a platform can't push its rider through a wall. A platform that moves farther than `MaxPlatformCarry` in one step (1 m, or 64 px in 2D) counts as teleported: the rider lets go of it, loses its ground and gets no `PlatformVelocity`.
- **Pushing:** walking into a dynamic body pushes it (`PushDynamicBodies`), as hard as a body of `PushStrength` kilograms (1 by default) moving at the controller's speed would. Bodies the controller stands on aren't pushed.
- **Other controllers** block each other like walls.

### Prediction and replay

A predicted player ([Multiplayer](multiplayer.md#predicted-character-controllers)) re-runs its moves after a correction. The controller replays from two things: the `Transform3D` position and the `CharacterControllerState3D`. Replicate both, since nothing else carries over between moves. During a replay, pass `sideEffects: false`:

```csharp
physics.Move(entity, v * Delta, sideEffects: !net.IsReplaying);
```

The move and its state come out exactly the same, but dynamic bodies aren't pushed twice and script events aren't raised twice. Platforms aren't rewound: a replay rides them where they are now. So on a moving platform the first replayed `Move` carries the platform's whole motion since the acknowledged state, and the later replayed moves carry none. The rider still ends up in the right place, but over a long replay on a fast platform that whole motion can exceed `MaxPlatformCarry`, and then the replay lets go of the platform. Raise the limit if your platforms are fast and your replays long.

### Settings and defaults

`new CharacterController3D()` has these defaults. `default(CharacterController3D)` has zero sizes and a zero mask, and collides with nothing.

| Field | 3D default | 2D default | What |
|---|---|---|---|
| `Shape` | `Capsule` | `Capsule` | Or `Box`. |
| size | `Radius` 0.5, `Height` 2 (`Size` 1×2×1 for a box) | `Size` 32×64 px | The shape. |
| `Offset` | 0 | 0 | The shape's center from the entity's position (half the height for an origin at the feet). |
| `Up` | +Y | (0, -1) | Which way is up. |
| `SlopeLimit` | 45° | 45° | The steepest walkable slope. |
| `StepHeight` | 0.3 m | 8 px | The highest ledge it climbs while grounded; 0 turns stepping off. |
| `SnapToGround` | 0.3 m | 8 px | How far down it sticks to the ground over drops; 0 turns snapping off. |
| `SkinWidth` | 0.01 m | 0.5 px | The gap kept from surfaces. |
| `MaxIterations` | 5 | 5 | Casts per move phase: how many surfaces one move can slide along. |
| `Category`, `Mask` | 1, all | 1, all | Collision filtering, as for colliders. |
| `PushDynamicBodies`, `PushStrength` | true, 1 | true, 1 | Pushing. |
| `RidePlatforms`, `RotateWithPlatform` | true, true | true | Riding. |
| `MaxPlatformCarry` | 1 m | 64 px | The farthest a platform carries it in one move; farther counts as a teleport and lets go. Not positive: the default. Infinity never lets go. |

Changes apply on the next move.

### Limits

- No one-way platforms in the controller itself: decide them in game code (masks, or a `ContactFilter`).
- Platforms are followed by their pose between moves. A platform teleported less than `MaxPlatformCarry` away still carries its rider, swept so that it stops at walls.
- Controllers move one at a time, in the order your system calls `Move`: two controllers walking into each other each see where the other stood.
- No crouching (change `Height`, after checking there's room with a cast of your own), ladders or swimming built in. Those are game states that change how you call `Move`.
- In 3D the controller's shape stays upright along `Up`. Wall walking and planet gravity need `Up` changed by your code.

### In the Sandbox3D sample

The hero in `samples/Sandbox3D.Shared/Hero.cs` runs up a ramp and steps, jumps with `JumpAssist3D`, rides a swinging, turning platform and leaves it with its speed. It also sets its animation parameters from the controller's state. `Sandbox3D.Client --hero-platform` logs the hero's offset in the platform's frame while it rides, and the offset stays constant.

## Ragdolls

`Ragdolls` turns an animated character into dynamic bodies joined by swing-twist and hinge joints, and back. The bodies are ordinary headless physics, so servers can simulate them; on clients the skinned model follows them. See [Animation](animation.md#ragdolls).

## Settings

`Physics2DConfig` and `Physics3DConfig`, passed to the plugin, hold gravity, the solver settings, the 2D pixels-per-meter and tile collision, and the 3D mesh limits. A `ContactFilter` callback per world decides which pairs collide, and friction and restitution combine modes are settings too.

## What's not there yet

- No 2D polygon or chain colliders. Tile maps get 2D collision automatically, and terrains get 3D collision automatically ([Terrain](terrain.md#collision)).
- No cloth, soft bodies or vehicles.

## See also

- [Navigation](navigation.md): navmesh agents, moved through character controllers.
- [Combat and interaction](combat-and-interaction.md): hitboxes and interaction, without physics bodies.
- API: [PhysicsWorld2D](xref:Yeti.Physics2D.PhysicsWorld2D), [PhysicsWorld3D](xref:Yeti.Physics3D.PhysicsWorld3D), [CharacterController3D](xref:Yeti.Physics3D.CharacterController3D), [CharacterControllerState3D](xref:Yeti.Physics3D.CharacterControllerState3D), [JumpAssist3D](xref:Yeti.Physics3D.JumpAssist3D), [CharacterController2D](xref:Yeti.Physics2D.CharacterController2D), [Collider3D](xref:Yeti.Physics3D.Collider3D), [CollisionMesh](xref:Yeti.Physics3D.CollisionMesh), [Joint3D](xref:Yeti.Physics3D.Joint3D), [Ragdolls](xref:Yeti.Physics3D.Ragdolls).

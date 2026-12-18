# Physics

Yeti has two physics packages with the same shape:

| Package | Library | Units |
|---|---|---|
| `Yeti.Physics2D` | Box2D.NET | pixels, +Y down (`Physics2DConfig.PixelsPerMeter` converts) |
| `Yeti.Physics3D` | BepuPhysics v2 | meters, +Y up |

Both are pure C#, so they run on servers and in tests. Add the plugin in your shared gameplay plugin (`app.AddPlugin<Physics2DPlugin>()` or `Physics3DPlugin`) and the package to `<Game>.Shared.csproj` (`<YetiReference Include="Yeti.Physics3D" />`). [Your first 2D game](first-2d-game.md) and [Your first 3D scene](first-3d-scene.md) walk through the basics; this page is the reference.

## Bodies and colliders

An entity gets a body when it has a transform, a `RigidBody2D`/`RigidBody3D` and a `Collider2D`/`Collider3D`. The body is created on the next fixed step and removed when any of the three goes.

- **`Type`:** `Static` (never moves), `Kinematic` (moved by your code, pushes others) or `Dynamic` (moved by physics).
- **Colliders:** 2D has `Box`, `Circle` and `Capsule`; 3D has `Box`, `Sphere`, `Capsule`, `ConvexHull` and `Mesh`. Each has friction, restitution, density, `IsTrigger`, and a `Category`/`Mask` pair for filtering.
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

## Settings

`Physics2DConfig` and `Physics3DConfig`, passed to the plugin, hold gravity, the solver settings, the 2D pixels-per-meter and tile collision, and the 3D mesh limits. A `ContactFilter` callback per world decides which pairs collide, and friction and restitution combine modes are settings too.

## What's not there yet

- No character controller: move a kinematic or dynamic body yourself.
- No 2D polygon or chain colliders, and no 3D heightfields. Tile maps get 2D collision automatically.
- No cloth, ragdoll helpers, soft bodies or vehicles.

## See also

- API: [PhysicsWorld2D](xref:Yeti.Physics2D.PhysicsWorld2D), [PhysicsWorld3D](xref:Yeti.Physics3D.PhysicsWorld3D), [Collider3D](xref:Yeti.Physics3D.Collider3D), [CollisionMesh](xref:Yeti.Physics3D.CollisionMesh), [Joint3D](xref:Yeti.Physics3D.Joint3D).

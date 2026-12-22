# Your first 3D scene

This guide builds a small lit 3D scene with physics: a camera, lights and shadows, meshes and an animated glTF model, a custom shader, and boxes that fall and bounce. The Sandbox3D sample (`samples/Sandbox3D.*`) does all of this and more, if you want to see a bigger version.

Start with a **3D** project: in YetiEditor's hub choose **New project**, template **3D** (or `dotnet new yeti-3d -n My3DGame --YetiSource <path to Yeti>/src`). You get a camera, a sun, a ground plane and a spinning cube.

Units in 3D are **meters**, and **+Y is up**. A camera, a spot light and a directional light all point down their local **-Z** axis.

## The camera

Select **Camera** in the Hierarchy. It has a `Transform3D` and a `Camera3D`:

| Field | What |
|---|---|
| `FieldOfView` | Vertical field of view in degrees (60 by default). |
| `Projection` | `Perspective` or `Orthographic`; `OrthoSize` is the orthographic view height. |
| `Near`, `Far` | The near clipping distance and the draw distance (on native Vulkan nothing is clipped beyond `Far`; it only culls). |
| `ClearColor` | The background. Empty means the window's clear colour. |
| `Viewport` | The part of the window it draws to, from 0 to 1, for split screen. |
| `Order` | Several cameras draw in ascending order; the lowest is the main camera. |
| `Target` | Draw into a render target instead of the window (a minimap, a TV screen). |

Rotations show as Euler angles in degrees in the Inspector. Use the gizmo (E) to aim the camera, or click **2D/3D** in the toolbar and look through the editor camera: right-drag orbits, middle-drag pans, the wheel zooms, and F frames the selection.

A camera can also have a `PostProcess` component for bloom, tone mapping, ambient occlusion, anti-aliasing and colour grading ([Post-processing](post-processing.md)). Each part has an `Enabled` flag.

## Lights and shadows

The template has one `DirectionalLight` named **Sun**. Select it and tick **CastShadows**: the cube now throws a shadow on the ground. Only one directional light casts shadows at a time.

Add more lights by creating an entity with a `Transform3D` and one of these:

| Component | Fields |
|---|---|
| `DirectionalLight` | `Color`, `Intensity`, `CastShadows`. Shines down its -Z; position doesn't matter. |
| `PointLight` | `Color`, `Intensity`, `Range` in meters, `CastShadows`. |
| `SpotLight` | `Color`, `Intensity`, `Range`, `InnerAngle` and `OuterAngle` in degrees, `CastShadows`. Shines down its -Z. |

**Spot and point lights cast shadows too.** Tick their `CastShadows`. A spot light renders one shadow map; a point light renders six (one per cube face), so it's the most expensive. By default each camera gives shadows to the best 2 spot lights and 1 point light that ask for them; the others still light, without shadows.

The renderer uses up to 4 directional, 8 point and 4 spot lights per camera by default, choosing the strongest visible ones. **Window > Lighting** shows those limits under **Light limits**.

Ambient light, fog and the rest of the look belong to the scene. Open **Window > Lighting** and click **Create Scene Look**, then tick a field to set it: `AmbientColor`, `FogStart` and `FogEnd`, `ShadowDistance`, `ShadowCascades`, `ContactShadows` and more. Hover a name to see what it does. It's all saved with the scene; [A scene's look](rendering-and-shadows.md#a-scenes-look) has the details.

Each `MeshRenderer` and `ModelRenderer` has `CastShadows` and `ReceiveShadows`, both on by default.

### Cascades

The sun's shadow is one map fitted to the camera's view, out to 40 m. That's sharp enough for a small scene. For shadows that reach far, split it into **cascades**: sharp maps near the camera, coarser ones further away.

```csharp
var lighting = app.Resources.Get<Lighting>();
var shadows = lighting.Shadows;
shadows.Distance = 80f;
shadows.Cascades = 4;        // 1..4
shadows.Resolution = 1024;   // per cascade: 4 × 1024 costs what one 2048 map does
lighting.Shadows = shadows;
```

To see where the cascades fall, tick **Tint cascades** in **Window > Lighting** (or set `ShadowSettings.DebugCascades`). Every extra cascade draws the shadow casters again, so stay at 1 unless you need the distance. [Rendering and shadows](rendering-and-shadows.md) has every setting and the budgets.

## Meshes and materials

Select the **Cube**. Its `MeshRenderer` has a `Mesh` and a `Material`.

**Built-in shapes** are virtual asset paths, built from the path rather than a file, so they save in scenes like any asset:

```
yeti:mesh/cube?size=1.5
yeti:mesh/sphere?radius=0.5&rings=16&slices=16
yeti:mesh/plane?width=20&depth=20
yeti:mesh/cylinder?radius=0.5&height=1
yeti:mesh/capsule?radius=0.5&height=2
```

Type one into the `Mesh` field. Missing parameters take their defaults.

**Materials** have:
- `Albedo`: the base colour. An alpha below 255 makes it transparent.
- `Texture`: drag an image from Assets onto it.
- `Emissive`: 0 to 1, how much it glows regardless of light (it blooms if the camera has bloom on).
- `Unlit`: skip lighting entirely.
- `Shader` and `Uniforms`: a custom surface shader (below).

To use one material on many objects, press **Save as File...** and drop the file on the others: see [Material files](rendering-and-shadows.md#material-files).

### Models

Copy a glTF (`.gltf`/`.glb`) or OBJ file into `assets/`. Sandbox3D has one you can borrow: `samples/Sandbox3D.Client/assets/robot.glb` (CC0, see the `LICENSE.txt` next to it). Then:

1. Create an entity (**+** in the Hierarchy) with a `Transform3D`.
2. **Add Component > ModelRenderer**, and drag `robot.glb` onto its `Model` field.

Click the file in Assets first to see a turntable preview. A model brings its own meshes and materials; `Tint` colours the whole thing.

### An animated model

To play the model's animations, add an `Animator` too, and drop `robot.glb` on its `Animations` field. Its `Clip` field takes a clip name, such as `Robot_Dance`. In code that looks like Sandbox3D's `Effects3D.cs`:

```csharp
var models = app.Resources.Get<Models>();
var robot = models.Load("robot.glb");
var clips = models.LoadAnimations("robot.glb");
app.World.CreateEntity(new Transform3D(new Vector3(-3, 0, 2)), new ModelRenderer(robot), new Animator(clips, "Robot_Dance"));
```

The model is **skinned on the GPU**: any number of entities can share one model, and those that share a model and material draw with one instanced call, shadows included. In Sandbox3D, 300 animated robots take under 4 ms a frame.

Clips can fire **events**, such as a footstep at the moment a foot lands. Add them in code, or in a `robot.anim.data.json` file next to the model, and read them from `Animators.Events`:

```csharp
var animators = app.Resources.Get<Animators>();
animators.AddEvent(clips, "Robot_Walking", "footstep", 0.5f, normalized: true);  // halfway through the clip
```

[Animation](animation.md) covers crossfades, bone attachments, events, and when skinning falls back to the CPU.

### Lots of the same thing

When many `MeshRenderer`s share a mesh and a material (colours may differ), Yeti **instances** them: one draw call per batch instead of one per object. You don't have to do anything. Press F1 in a Debug build to see the draw calls and instanced draws. In Sandbox3D, a field of 5,000 blocks takes 2.9 ms a frame with instancing and 33 ms without. For thousands of things that don't need to be entities, see `MeshInstances` in [Rendering and shadows](rendering-and-shadows.md#instancing).

## Code: client and shared

3D rendering types (`MeshRenderer`, lights, `Models`) live in `Yeti.Client`, so code that uses them goes in your **client** project. Gameplay that a server should also run goes in **Shared** and must not touch them. You can still put rendering components in scene and prefab files: a server skips the ones it doesn't know.

Lights, fog and a model from the client's `Program.cs`:

```csharp
using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Transforms;

app.OnStartup(a =>
{
    var lighting = a.Resources.Get<Lighting>();
    lighting.Ambient = new AmbientLight(new Color(190, 205, 235), 0.35f);
    lighting.Fog = new Fog(new Color(178, 200, 222), 30f, 80f);
    lighting.Shadows = new ShadowSettings { Distance = 45f };

    // A warm point light, and a sphere made from a built-in mesh.
    a.World.CreateEntity(new Transform3D(new Vector3(-3, 3, 2)), new PointLight(new Color(255, 170, 90), 1.2f, 12f));
    var sphere = a.Resources.Get<Meshes>().Sphere(0.75f, 24, 24);
    a.World.CreateEntity(new Transform3D(new Vector3(2, 1, 0)), new MeshRenderer(sphere, new Material(Color.Gold)));
});
```

### A custom shader

A **surface shader** is a GLSL fragment shader that replaces the lighting for one material ([shader interface v2](shader-migration.md); GLSL 330 still works but is deprecated). The engine compiles it with its own vertex shader (or yours, from a `.vert` file of the same name) and fills in the camera, light, shadow and fog uniforms. `#include "yeti_lighting.glsl"` gives your shader the engine's lighting as one function call. Sandbox3D's `assets/toon.frag` is a complete example, and [Custom shaders](custom-shaders.md#surface-shaders) explains the includes and the rules for your own vertex shader.

```csharp
var material = new Material(new Color(90, 170, 255));
material.Shader = app.Resources.Get<Shaders>().LoadSurface("toon.frag");
material.Uniforms.Set("rimColor", new Color(255, 240, 180, 230));  // your shader's own uniforms: up to 4
material.Uniforms.Set("bands", 3f);
```

In the editor, type the shader's path into a material's `Shader` field, and fill the uniforms in its `Uniforms` section. To replace the lighting for *everything*, set `Lighting.Shader`.

## Physics

3D physics is a package (`Yeti.Physics3D`, BepuPhysics underneath). In YetiEditor, open the **Packages** tab beside the Inspector, find **3D physics** and click **Add**. The editor adds it to your project, rebuilds and reloads. Gravity is in its settings there: -9.81 m/s², with +Y up.

To do the same in code, put `<YetiReference Include="Yeti.Physics3D" />` next to the other references in `<Game>.Shared.csproj`, add the plugin in your shared plugin's `Build`, and press **Ctrl+R**:

```csharp
app.AddPlugin<Physics3DPlugin>();
```

Then give things bodies in the editor:

1. **Ground:** add a `RigidBody3D` with Type `Static`, and a `Collider3D` with Shape `Box` and Size 20 × 0.1 × 20.
2. **Cube:** add a `RigidBody3D` (Type `Dynamic`) and a `Collider3D` (Shape `Box`, Size 1.5 × 1.5 × 1.5). Move it up a few meters.

Press **Play**. The cube falls and lands, with its shadow following. (Remove its `Spin` first, or the spin system and physics will fight over its rotation.)

> [!IMPORTANT]
> Colliders ignore the transform's scale. Set the collider's size to match the mesh. Sandbox3D uses unit-size meshes scaled by the transform, and sizes the collider to match.

Other shapes are `Sphere` (`Radius`), `Capsule` (`Radius`, `Height`), and two built from a model file through the collider's `Mesh` field: `ConvexHull` (any body, including dynamic) and `Mesh` (the triangles themselves, for static level geometry). [Physics](physics.md#mesh-colliders-3d) has the details and limits. `IsTrigger` turns a collider into a trigger that reports overlaps without blocking, which scripts receive as `TriggerEnter3D`/`TriggerExit3D`.

### Spawning bodies from code

The usual pattern is a prefab with the visuals, body and collider, spawned by shared code. Make `ball.prefab.json` holding one entity with `Transform3D`, `PreviousTransform3D` (for smooth motion), a `MeshRenderer` (`yeti:mesh/sphere?radius=0.4`), a `RigidBody3D` (Dynamic) and a `Collider3D` (Sphere, Radius 0.4). Then, in the shared project:

```csharp
using System.Numerics;
using Yeti;
using Yeti.Input;
using Yeti.Physics3D;
using Yeti.Scenes;
using Yeti.Transforms;

/// <summary>Drops a ball from above the origin when "drop" is pressed.</summary>
public sealed class DropBallSystem(InputAction drop, Scenes scenes, PhysicsWorld3D physics) : GameSystem
{
    private SceneHandle _ball;

    protected override void OnUpdate()
    {
        if (!drop.WasPressedFixed) return;
        if (!_ball.IsValid) _ball = scenes.Load("ball.prefab.json"); // loaded once and kept, which keeps its mesh
        var ball = scenes.Spawn(_ball, World);
        ball.Teleport(new Transform3D(new Vector3(0, 6, 0)));
        physics.SetVelocity(ball, new Vector3(1, 0, 0));
    }
}
```

Register it in `Build`, after the physics plugin:

```csharp
var drop = app.Resources.Get<InputActions>().Button("drop").Bind(Key.B);
app.AddSystem(Phase.FixedUpdate,
    new DropBallSystem(drop, app.Resources.Get<Scenes>(), app.Resources.Get<PhysicsWorld3D>()),
    SystemOrder.BeforePhysics);
```

`PhysicsWorld3D` also has `ApplyImpulse`, `ApplyForce`, `GetVelocity`, `Raycast`, `OverlapBox` and `OverlapSphere`. On the client, `Cameras.ScreenRay(mousePosition)` gives you a ray through the cursor for picking.

On a server, the same prefab loads without its `MeshRenderer` (one log line says so), so the simulation is identical.

## What's not there yet

- Only one directional light casts shadows (spot and point lights can cast too, within the per-camera limits).
- No lightmaps. Bounce light needs [ray tracing](ray-tracing.md). Materials are PBR, lit by the sky and reflection probes ([Rendering and shadows](rendering-and-shadows.md#materials-and-the-lighting-model)); terrain and level of detail have guides of their own ([Terrain](terrain.md), [Large scenes](large-scenes.md)).
- Triangle-mesh colliders are for static and kinematic bodies only; moving parts use convex hulls.

## See also

- [Rendering and shadows](rendering-and-shadows.md), [Animation](animation.md) and [Physics](physics.md) go deeper.
- [ECS basics](ecs-basics.md) and [Scenes and prefabs](scenes-and-prefabs.md).
- [Extending Yeti](extending-yeti.md#custom-rendering): your own renderables and render passes.
- The Sandbox3D README lists its controls (H shows them in the game).
- API: [Camera3D](xref:Yeti.Graphics.Camera3D), [Material](xref:Yeti.Graphics.Material), [Lighting](xref:Yeti.Graphics.Lighting), [PhysicsWorld3D](xref:Yeti.Physics3D.PhysicsWorld3D).

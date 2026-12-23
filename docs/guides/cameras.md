# Cameras

A `Camera3D` draws from wherever its entity is. Moving it is up to you: write its `Transform3D` yourself, or let a **camera rig** follow a character for you. This guide covers the rig (third-person and top-down), camera collision, objects that fade or get cut away when they hide the player, and camera shake. They're all mechanisms: which camera style, which offsets and which objects fade are your game's choices.

> [!TIP]
> To have a camera follow the player without code, add a [Follow Camera](gameplay.md#players). It sets up and drives the rig below.

## Camera rigs

A `CameraRig` on a camera entity orbits a target entity at a distance, a pitch and a yaw. A critically damped spring follows the target, so the camera never overshoots, and the motion looks the same at any frame rate.

```csharp
var camera = world.CreateEntity(new Transform3D(), new Camera3D(), CameraRig.ThirdPerson(player));
```

`CameraRig.ThirdPerson` and `CameraRig.TopDown` are starting points. Each one is a plain `CameraRig` you can change field by field.

| Setting | Third person | Top-down | What it does |
|---|---|---|---|
| `TargetOffset` | (0, 1.6, 0) | (0, 1, 0) | The point to look at, relative to the target's position |
| `Distance` | 5 m | 14 m | From the focus to the camera |
| `Pitch` | 15° | 60° | Degrees above the horizon (positive looks down) |
| `Yaw` | 0° | 0° | Around +Y; 0 puts the camera on the focus's +Z side |
| `PositionSmoothing` | 0.1 s | 0.2 s | Spring smooth time of the focus and the distance (0 snaps) |
| `RotationSmoothing` | 0.08 s | 0.08 s | Spring smooth time of yaw, pitch and roll |
| `LookAhead` | 0 | 0.25 s | Leads a moving target by this much of its horizontal velocity (capped by `MaxLookAhead`, 3 m) |
| `DeadZone` | none | 0.4 × 0.5 × 0.4 m | Half-size of a box the target can move in without moving the camera |
| `Collision` | on | off | Pull in when something is between the focus and the camera |
| `FadeOccluders` | on | on | Fade or cut away `CameraOccluder`s in the way |

The rig runs in `PostUpdate`, right after transforms propagate (`SystemOrder.Engine + 50`). So it follows the target where it's drawn, interpolation included, and the camera is in place before anything renders. It writes the camera's `Transform3D` and its world and render matrices. Don't give a rig camera `PreviousTransform3D`: the rig is already smooth.

Everything that reads the camera later in the frame sees this frame's view: shake (`Engine + 60`), occluder fades (`Engine + 70`), audio and world-space UI anchors at the end of PostUpdate, and rendering. Nameplates don't lag a frame behind the rig.

### Input and switching modes

Orbiting, zooming and switching modes are just writes to the rig. It eases towards the new values:

```csharp
ref var rig = ref camera.Get<CameraRig>();
rig.Yaw -= 0.3f * 2f;   // mouse delta × sensitivity, in degrees
rig.Pitch = Math.Clamp(rig.Pitch + 1f, 5f, 80f);
rig.Distance = Math.Clamp(rig.Distance * 0.9f, 2f, 20f);
```

To switch to top-down, assign the other preset. The rig keeps its moving state in a separate `CameraRigState` component, so the camera glides to the new view instead of jumping:

```csharp
var yaw = rig.Yaw;
rig = CameraRig.TopDown(rig.Target);
rig.Yaw = yaw;
```

`CameraRigState` is readable. `Focus` is the smoothed point the camera looks at, `CollisionDistance` is the distance after collision, and `Blocked` says whether something pulled the camera in.

## Collision

Yeti.Client doesn't reference physics, so your game supplies the cast, the same way it supplies `Animators.Raycast` for foot IK. With Yeti.Physics3D, use its sphere cast and leave out the followed character's own collider:

```csharp
var physics = app.Resources.Get<PhysicsWorld3D>();
app.Resources.Get<CameraRigs>().Cast = (Vector3 origin, Vector3 direction, float distance, float radius, uint mask, out float hit) =>
{
    var found = physics.SphereCast(origin, direction, distance, radius, mask & ~(CharacterCategory | HutCategory), out var info);
    hit = info.Distance;
    return found;
};
```

`CharacterCategory` and `HutCategory` are Sandbox3D's own collision categories (this is its `CamFx.cs`): it leaves out the hut too, whose walls fade instead (see below).

- The cast runs from the focus towards the camera with `CollisionRadius` (0.25 m), against `CollisionMask`.
- When something is in the way, the camera moves in **at once**, but never closer than `MinDistance` (0.5 m). Walls never show in front of the character.
- When the way is clear again, the camera eases back out with `CollisionEaseOut` (0.3 s).
- With no `Cast` set, there's no collision.

`PhysicsWorld3D.SphereCast` reports how far the sphere's center travelled before touching. It ignores triggers and anything the sphere already overlaps at the start.

## Occluders: fade and cutaway

Put a `CameraOccluder` on a `MeshRenderer` or `ModelRenderer` entity that might hide the player: a tree, a wall, a roof. This works with or without a `LodGroup`. Only entities with the component ever fade.

- **Blocking the view.** Every frame, each rig with `FadeOccluders` checks the segment from the camera to its focus, `CameraOccluders.Radius` (0.3 m) thick. It stops `TargetMargin` (0.5 m) short of the focus. An occluder in the way dithers down to `BlockingOpacity` (30% of its pixels) over `FadeTime` (0.25 s). Set `BlockingOpacity = 0` to cut it away entirely.
- **Cutaway groups.** Give a roof or an upper floor a `Group` (1..64) and turn off `FadeWhenBlocking`. Then put an `OccluderVolume` of the same group inside the building. While a rig's target stands in the volume, the whole group is cut away:

```csharp
world.CreateEntity(new Transform3D(house + new Vector3(0, 3, 0), Quaternion.Identity, new Vector3(6, 0.2f, 6)),
    new MeshRenderer(meshes, roofMaterial),
    new CameraOccluder { FadeWhenBlocking = false, Group = 1, BoundsSize = Vector3.One });
world.CreateEntity(new Transform3D(house + new Vector3(0, 1.5f, 0), Quaternion.Identity, new Vector3(6, 3, 6)),
    new OccluderVolume(1));
```

- **Your own rules.** For other shapes, use a physics trigger. Call `CameraOccluders.SetGroupHidden(group, true)` on enter and `false` on exit.
- **Bounds.** By default the test uses the renderer's bounding sphere. That's fine for tree crowns, but too fat for long walls. Give walls a local box with `BoundsSize` and `BoundsCenter`.
- **Shadows.** Faded and cut-away objects still cast shadows, so the room under a hidden roof stays in shade. Turn this off with `CastShadowsWhenHidden = false`.
- **Cameras without a rig.** Call `CameraOccluders.Focus(cameraPosition, targetPoint, target, viewer: cameraEntity)` each frame, before PostUpdate's occluder pass (`SystemOrder.Engine + 70`).
- **Close to the lens.** A dither right in front of the camera is coarse. `CameraOccluders.CutawayDistance` (0, off, by default) cuts away blocking occluders within that many meters of the camera instead of dithering them.
- **Scatter.** Scatter instances aren't entities, so they have no `CameraOccluder`. Set `ScatterPrototype.FadeAsOccluder` and `OccluderOpacity` (0.3) instead: each instance's bounding sphere is tested against the same segments, per camera, and fades over `CameraOccluders.ScatterFadeTime` (0.25 s). Forest's firs do this, cut away completely.

**Per camera.** Each focus names the camera that sees its fades; a rig names its own camera. In split screen, each player's camera fades only what hides its own player, and a minimap or render-target camera draws the world whole. Every camera sees the fades of a group hidden with `SetGroupHidden` and of `Focus` calls without a viewer. `Camera3D.IgnoreOccluderFades` turns all fades off for one camera.

The fade is a screen-door dither in the built-in lit shader, not transparency, so there's no sorting and no depth trouble. It works for instanced renderers (faded ones draw in their own batch) and for LOD renderers (the fade folds into the LOD crossfade code). The dither is interleaved gradient noise, which has no repeating grid, and the occluder fade samples it apart from the LOD crossfade, so the two patterns don't line up.

A custom surface shader can honour the fade: declare `uniform float occluderFade;` and discard that fraction of the pixels. Otherwise the object draws unfaded. Animated (skinned) models and terrains don't fade.

## Camera shake

A `CameraShake` on any camera, with or without a rig, shakes it by **trauma**. Add trauma on a hit; it decays by `Decay` per second (1 by default). The strength is trauma squared (`Exponent`), so small knocks barely move the view and big ones shake hard.

```csharp
camera.Add(new CameraShake { Seed = 7 });
camera.Get<CameraShake>().AddTrauma(0.5f);
```

- The motion is smooth noise at `Frequency` (15 Hz). It's seeded by `Seed`, so the same seed and trauma give the same shake every run.
- Limits: `MaxAngle` (3°) for yaw and pitch, `MaxRoll` (2°), and `MaxOffset` (0.1 m sideways and up).
- The shake moves only the camera's render matrix, after the rig (`SystemOrder.Engine + 60`). It never builds up in the transform, and gameplay reading the camera's `Transform3D` doesn't see it.
- The shake clock runs on game time, so it freezes while the game is paused.

## Try it

`samples/Sandbox3D.Client` has these behind flags:

- `--cam-rig` puts a rig on the hero, who starts in a small hut. B switches between third person and top-down (`--top-down` starts in top-down), right-drag orbits, the wheel zooms and J shakes.
- The walls fade when they come between the camera and the hero. The roof is cut away while the hero is inside.

## See also

- [Rendering and shadows](rendering-and-shadows.md) and [Animation](animation.md).
- [Physics](physics.md): `SphereCast` and surface materials.
- API: [CameraRig](xref:Yeti.Graphics.CameraRig), [CameraRigMath](xref:Yeti.Graphics.CameraRigMath), [CameraOccluder](xref:Yeti.Graphics.CameraOccluder), [CameraOccluders](xref:Yeti.Graphics.CameraOccluders), [OccluderVolume](xref:Yeti.Graphics.OccluderVolume), [CameraShake](xref:Yeti.Graphics.CameraShake).

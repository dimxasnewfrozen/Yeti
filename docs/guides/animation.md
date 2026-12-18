# Animation

Yeti animates two kinds of things:

- **3D models** with skeletons: glTF clips played by an `Animator`, crossfaded, skinned on the GPU, with bones you can attach things to.
- **2D sprites**: frame-by-frame clips played by a `SpriteAnimator`.

For characters, an **animation graph** (state machines, blend trees, layers) chooses and blends the clips from parameters your gameplay sets, and **IK** bends limbs and heads towards targets after the pose.

Both kinds of clip can fire **named events** (a footstep, a hit frame, a sound cue) that systems and scripts react to.

Animation is presentation, so it lives in `Yeti.Client` and runs only on clients: a server doesn't animate. The code on this page goes in your client project. For tweening values (moving, fading, scaling over time), see `Tweens` in `Yeti.Timing` instead.

## Models and clips

A glTF (`.gltf`/`.glb`) file can hold a model and its animation clips. Load them separately: the model with `Models.Load`, the clips with `Models.LoadAnimations`. Then put a `ModelRenderer` and an `Animator` on one entity:

```csharp
using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Transforms;

app.OnStartup(a =>
{
    var models = a.Resources.Get<Models>();
    var robot = models.Load("robot.glb");
    var clips = models.LoadAnimations("robot.glb");

    a.World.CreateEntity(
        new Transform3D(new Vector3(0, 0, 2)),
        new ModelRenderer(robot),
        new Animator(clips, "Robot_Walking") { CrossFade = 0.3f });
});
```

`Sandbox3D.Client/assets/robot.glb` (CC0) has 14 clips if you need one to try. `models.ClipCount(clips)` and `models.ClipName(clips, i)` list them, and `ClipDuration` gives each length.

In the editor, add `ModelRenderer` and `Animator` components and drop the `.glb` on their `Model` and `Animations` fields; the `Clip` field takes a clip name.

### The Animator

| Field | Default | What |
|---|---|---|
| `Animations` | | The clips, from `Models.LoadAnimations`. They must match the model's skeleton. |
| `Clip` | first clip | The clip's name (exact match first, then ignoring case). |
| `Time` | 0 | Seconds into the clip. |
| `Speed` | 1 | Playback speed; negative plays backwards. |
| `Loop` | true | Wrap at the end, or stop on the last frame and set `Finished`. |
| `Playing` | true | Whether time advances. |
| `CrossFade` | 0.2 | Seconds to blend from the old clip when `Clip` changes. 0 snaps. |

Create it with a constructor or `new Animator { ... }`. `default(Animator)` has speed 0 and doesn't move.

### Playing and crossfading

Changing `Clip` blends from the old clip over `CrossFade` seconds. `Animators.Play` does the same and restarts the clip, with an optional crossfade of its own:

```csharp
var animators = app.Resources.Get<Animators>();
animators.Play(robot, "Robot_Running");             // blend over the animator's CrossFade
animators.Play(robot, "Robot_Jump", crossFade: 0.1f); // a quicker blend this time
```

For more than a few clips, use an [animation graph](#animation-graphs) instead of choosing clips in code.

### When the pose is ready

The pose is computed once per frame, in `Phase.Update` at `SystemOrder.Late`. Anything that reads bones (attachments, events) should run after it: later in `Update` (`SystemOrder.Late + 10`) or in `PostUpdate`.

## Attaching things to bones

`Animators` finds bones and reads their current transforms:

- `FindBone(entity, "Palm2.R")` gives a bone's index (-1 if missing), `BoneCount` and `BoneName` list them.
- `TryGetBoneLocalMatrix(entity, bone, out matrix)`: the bone relative to the entity. Use it for a **child** entity's local transform: a sword in a hand.
- `TryGetBoneMatrix(entity, bone, out matrix)`: the bone in world space (the simulation's `WorldMatrix`, not the interpolated render pose).

Bones exist once the model has been posed, so look them up lazily. Parent the attachment to the character and copy the bone's local transform each frame:

```csharp
/// <summary>Keeps <paramref name="sword"/> (a child of <paramref name="character"/>) in the character's right hand.</summary>
sealed class HoldSwordSystem(Entity character, Entity sword, Animators animators) : GameSystem
{
    private int _hand = -2; // not looked up yet

    protected override void OnUpdate()
    {
        if (_hand == -2 && animators.BoneCount(character) > 0) _hand = animators.FindBone(character, "Palm2.R");
        if (_hand >= 0 && animators.TryGetBoneLocalMatrix(character, _hand, out var m)
            && Matrix4x4.Decompose(m, out _, out var rotation, out var position))
            sword.Get<Transform3D>() = new Transform3D(position, rotation);
    }
}

// After the animator has posed the model this frame:
app.AddSystem(Phase.Update, new HoldSwordSystem(robot, sword, animators), SystemOrder.Late + 10);
```

Dropping the bone's scale, as above, keeps the attachment its own size.

## GPU and CPU skinning

**Skinning** bends a model's mesh to follow its bones. By default Yeti does it in the **vertex shader** (GPU skinning):

- Every animated entity shares its model's GPU buffers. Each keeps only its pose.
- All the bone matrices of a frame go into one bone texture (texture unit 13), uploaded once.
- Entities that share a model, shader and material are drawn with **one instanced call per mesh**, in the lit pass and every shadow pass, so crowds are cheap and their shadows animate.

In Sandbox3D, 300 robots take 3.6 ms a frame with GPU skinning and 173 ms with CPU skinning (press G to spawn them and K to switch).

The `Animators` resource has the settings:

| Setting | Default | What |
|---|---|---|
| `Skinning` | `SkinningMode.Gpu` | `Cpu` skins every entity on the CPU. Can change at any time. |
| `MaxGpuBones` | 256 | The most bones a skeleton may have for GPU skinning, 1..256. |
| `GpuSkinnedCount`, `CpuSkinnedCount` | | How many entities took each path last frame. |

**When an entity falls back to the CPU** even in GPU mode:

- its skeleton has more than `MaxGpuBones` bones (256 is the hard limit: raylib stores bone indices as bytes);
- the model file brought its own shader;
- its surface shader has its own `.vert` that doesn't call `yetiDeform` from `yeti_vertex.glsl` ([Rendering and shadows](rendering-and-shadows.md#custom-surface-shaders)).

CPU skinning works with any shader, but each entity keeps its own copy of the meshes, skinned and uploaded again every frame its pose changes. It suits dozens of characters, not hundreds. If a crowd is slow, check `CpuSkinnedCount`.

## Animation events

A clip can carry **named events** at a time in seconds, or at a normalized time (0..1 of its length). Each frame, every event the playhead crosses fires once. Events come from three places, and all of them fire (nothing de-duplicates them):

**1. Code**, with `Animators.AddEvent`. The clips need not be loaded yet, and the events survive hot reloads:

```csharp
var animators = app.Resources.Get<Animators>();
animators.AddEvent(clips, "Robot_Running", "footstep", 0f, normalized: true);
animators.AddEvent(clips, "Robot_Running", "footstep", 0.5f, normalized: true);
```

`RemoveEvents(clips, clip, name)` removes events added this way.

**2. A sidecar file** next to the model, named after it: `robot.anim.data.json` for `robot.glb`. It's a data asset (`AnimationEventTable`), so you can edit it in the editor's Inspector, and it hot-reloads:

```json
{
  "type": "yeti.animation-events",
  "version": 1,
  "data": {
    "Events": [
      { "Clip": "Robot_Walking", "Name": "footstep", "Time": 0.0, "Normalized": true },
      { "Clip": "Robot_Walking", "Name": "footstep", "Time": 0.5, "Normalized": true }
    ]
  }
}
```

**3. The glTF file itself**, in each animation's `extras`, which some exporters can write: `"extras": { "events": [{ "name": "footstep", "time": 0.4 }] }` (or `"normalizedTime": 0.5` instead of `"time"`).

### Reacting to events

**In a system**, read `Animators.Events`: a span of this frame's `AnimationEvent`s (`Entity`, `Name`, `Clip`, `Time`). It's filled at `SystemOrder.Late` in `Update`, so read it after that:

```csharp
sealed class FootstepSystem(Animators animators, Particles particles, Entity dust) : GameSystem
{
    protected override void OnUpdate()
    {
        foreach (ref readonly var e in animators.Events)
        {
            if (e.Name != "footstep") continue;
            particles.Emit(dust, 12, e.Entity.Get<Transform3D>().Position);
        }
    }
}

app.AddSystem(Phase.Update, new FootstepSystem(animators, particles, dust), SystemOrder.Late + 10);
```

The buffer is reused every frame; copy what you keep.

**In a script**, implement `IScriptHandler<AnimationEvent>` on a script on the animated entity. It's called after every animator has stepped:

```csharp
using Yeti.Graphics;
using Yeti.Scripting;

public sealed class FootstepSounds : Script, IScriptHandler<AnimationEvent>
{
    public int Steps;

    public void OnEvent(in AnimationEvent e)
    {
        if (e.Name == "footstep") Steps++;
    }
}
```

`AnimationEvent` is a client type, so a script that handles it lives in your **client** project; your shared gameplay project can't see it. Attach it in code with `ScriptRunner.Add<FootstepSounds>(entity)`. If shared gameplay needs to know, raise your own event from the client.

### The rules

- **Half-open spans.** An event at the starting time fires (a clip played from 0 fires its event at 0 at once); one exactly at the end of a frame's span fires next frame.
- **Loops.** A frame that wraps fires the rest of the pass, then the start of the next. Each event fires exactly once per pass at any frame rate.
- **Fast playback** fires each event once per pass covered, up to `MaxEventsPerAnimator` (64) per animator per frame.
- **Crossfades:** only the target clip fires. The outgoing clip goes silent the moment the clip changes.
- **Jumps fire nothing.** Setting `Time` directly, or `Play`, skips what it jumps over. A paused animator fires nothing. Backwards playback crosses events backwards.

## Sprite animation

A sprite clip is a list of source rectangles played at a fixed rate. Register clips once with the `SpriteAnimations` resource and play them with a `SpriteAnimator` next to a `Sprite`:

```csharp
app.OnStartup(a =>
{
    var sheet = new SpriteSheet(a.Resources.Get<Textures>().Load("player.png"), 16, 16);
    var clips = a.Resources.Get<SpriteAnimations>();
    var idle = clips.Add("player.idle", sheet, first: 0, count: 2, fps: 2);
    var run = clips.Add("player.run", sheet, first: 2, count: 4, fps: 12);

    a.World.CreateEntity(new Transform2D(new Vector2(100, 100)), sheet.Sprite(0), new SpriteAnimator(idle));
});
```

`animator.Play(run)` switches clips; calling it every frame with the same clip keeps it going. `Speed`, `Playing` and `Finished` work like the 3D `Animator`'s.

**Name your clips** (the `string` overloads of `Add`) when animators are saved in scenes. A named clip's handle comes from its name (`SpriteClip.Named("player.run")`), so a scene saves the name and finds the clip again, even if the scene loads before the code registers it. An unnamed clip saves as no clip. Clip names are process-wide and the table only grows, up to `SpriteClip.MaxNames` (65,536).

### Sprite frame events

`AddEvent` names a frame of a clip. Each time an animator reaches the start of that frame, the event fires:

```csharp
clips.AddEvent(run, 0, "footstep");   // the run cycle's two contact frames
clips.AddEvent(run, 2, "footstep");
```

Read them from `SpriteAnimations.Events` (`SpriteFrameEvent`: `Entity`, `Clip`, `Frame`, `Name`) in `PostUpdate` or later, since sprites animate at the end of `Update`. Scripts on the entity receive them through `IScriptHandler<SpriteFrameEvent>`. The firing rules are the same as for skeletal events: frame 0 fires when a clip starts and at each loop, fast playback fires every frame it passes, and switching clips or setting `Time` fires nothing for the jump.

The Platformer's run cycle plays a footstep sound this way (`Platformer.Client/Program.cs` and `GameAudio.cs`).

## Animation graphs

An animation graph is a data asset (`<name>.animgraph.data.json`) holding **layers** of **state machines**. Each state plays a clip or a **blend tree**, and **transitions** between states test **parameters**. The graph lives in your client project; the parameters live in Core, so your shared gameplay code, and your server, can drive animation without referencing the client.

In the editor, **Window > Animation Graph** edits graphs on a node canvas, with live state while the character plays ([The editor](editor.md#the-animation-graph-panel)). The rest of this section describes the file it writes.

### Parameters (shared gameplay)

`AnimationParameters` (in `Yeti.Animation`, Yeti.Core) holds up to 16 named floats, ints, bools and triggers. Set them from gameplay, for example in `FixedUpdate`:

```csharp
using Yeti.Animation;

ref var anim = ref player.Get<AnimationParameters>();
anim.SetFloat("speed", velocity.Length());
anim.SetBool("grounded", onGround);
if (jumped) anim.SetTrigger("jump");

// Or, adding the component if it's missing:
player.SetAnimationFloat("speed", velocity.Length());
```

The component is plain data: it saves in scenes and replicates with `NetEndpoint.Replicate<AnimationParameters>()`. That's why it has 16 fixed slots rather than a list (the network field codec doesn't take arrays). Setting a 17th name throws.

**Triggers** are counters. `SetTrigger` adds one, and each client's graph remembers how many it has consumed, so a trigger fires one transition per `SetTrigger` and the graph never writes back. With replication this means:

- the server never needs to know that a client consumed one;
- a snapshot can't re-arm a trigger that was already consumed;
- a client that joins late, or a graph that starts, treats earlier triggers as consumed.

`ResetTrigger` cancels a trigger that hasn't been consumed yet. If gameplay must know that something happened, such as a landed attack, keep that in gameplay state: the trigger only asks for the animation.

### The graph file

```json
{
  "type": "yeti.animation-graph",
  "version": 1,
  "data": {
    "Layers": [ { "Name": "Base", "Entry": "Locomotion",
      "States": [ { "Name": "Locomotion", "Tree": "Move" }, { "Name": "Jump", "Clip": "Robot_Jump", "Loop": false } ],
      "Transitions": [
        { "From": "*", "To": "Jump", "Conditions": [ { "Parameter": "jump", "Op": "True" } ], "Duration": 0.1 },
        { "From": "Jump", "To": "Locomotion", "ExitTime": 0.9, "Duration": 0.25 } ] } ],
    "BlendTrees": [ { "Name": "Move", "Kind": "Simple1D", "ParameterX": "speed", "Children": [
      { "Clip": "Robot_Idle", "Threshold": 0 }, { "Clip": "Robot_Walking", "Threshold": 2 }, { "Clip": "Robot_Running", "Threshold": 6 } ] } ]
  }
}
```

Play it with an `AnimationGraphPlayer` next to the `Animator`. The animator still supplies the clips, an overall `Speed` and `Playing`; the graph chooses the clips instead of `Animator.Clip`:

```csharp
var graph = a.Resources.Get<DataAssets>().Load<AnimationGraph>("robot.animgraph.data.json");
var robot = a.World.CreateEntity(
    new Transform3D(new Vector3(0, 0, 2)),
    new ModelRenderer(model),
    new Animator(clips),
    new AnimationGraphPlayer(graph),
    new AnimationParameters());
```

The file hot-reloads, and each layer keeps its current state by name across a reload. Problems are logged once and the rest of the graph still plays: an unknown clip or state, a tree that contains itself, a mask bone the model lacks. A state with nothing to play shows the bind pose.

### States and transitions

| State field | Default | What |
|---|---|---|
| `Name` | | Unique in its layer. |
| `Clip` / `Tree` | | What it plays: a clip name, or a blend tree's name. |
| `Speed` | 1 | Playback speed; negative plays backwards. |
| `SpeedParameter` | | A parameter multiplied into `Speed`. |
| `Loop` | true | Otherwise it holds its last frame. |
| `Mirror` | false | Plays the motion mirrored left to right. |

| Transition field | Default | What |
|---|---|---|
| `From` | | The state it leaves; `"*"` is the **any state**: from every state. |
| `To` | | The state it enters. |
| `Conditions` | none | All must hold. `Op` is `True`, `False`, `Greater`, `Less`, `Equal` or `NotEqual`, against `Value`. A missing parameter fails every test except `False`. |
| `ExitTime` | none | The leaving state's normalized time (1 is one pass). Below 1 on a looping state, it opens once per loop as the time crosses it; otherwise it opens once reached and stays open. |
| `Duration` | 0.2 | The crossfade in seconds; 0 switches at once. |
| `Offset` | 0 | The normalized time the new state starts at. |
| `Interruption` | `None` | What may cut into this transition while it runs. `None` lets nothing in, not even any-state transitions. `Current`, `Next`, `CurrentThenNext` and `NextThenCurrent` allow transitions from those states, plus any-state transitions. An interrupted transition fades from the pose it had reached, so nothing pops. |
| `CanTransitionToSelf` | false | Lets an any-state transition restart the state it enters while that state plays. |

Each frame, a layer advances its clocks, finishes a crossfade that is done, and then takes at most one transition. Any-state transitions are checked first, then the current state's, each list in file order. A trigger condition consumes the trigger when its transition is taken.

### Blend trees

A blend tree weights its children (clips, or other trees up to 8 deep) by parameters:

- **`Simple1D`**: `ParameterX` between the children's `Threshold`s, linearly. Below the lowest or above the highest threshold, that child plays alone.
- **`Directional2D`**: `ParameterX` and `ParameterY` as a direction and a speed (gradient bands in polar space), for movement clips laid out around an idle at the origin by `Position`.
- **`Cartesian2D`**: the two parameters as unrelated axes, such as lean and aim pitch.

The weights always sum to 1. The children play **in sync**: they share one normalized time, and the tree's length is the weighted average of theirs, so a walk and a run of different lengths keep their feet together.

### Layers and masks

The first layer is the base: it always has full weight. Each later layer's `Blend` is `Override` (the default) or `Additive`, and it has:

- a `Weight` (default 1);
- optionally a `WeightParameter` multiplied into the weight, so gameplay can fade the layer;
- a **mask**: `MaskBones` names single bones, and `MaskRoots` names bones that count together with everything below them.

An upper-body wave over locomotion looks like this:

```json
{ "Name": "Upper", "MaskRoots": [ "Torso" ], "WeightParameter": "waving",
  "States": [ { "Name": "Wave", "Clip": "Robot_Wave" } ] }
```

Layers, crossfades and blend trees all blend in parent-relative space, so a masked arm stays attached to a walking body and limbs keep their length between very different poses. A hot reload in the middle of a crossfade keeps the state being faded to. An **additive** layer adds each clip's motion relative to that clip's first keyframe; use it for breathing or a flinch.

**Mirroring** reflects the pose across the model's X = 0 plane. It pairs bones by name (`.L`/`.R`, `_L`/`_R`, `L_`/`R_`, `Left`/`Right`) and assumes the rig's bind pose is symmetric.

### Reading and forcing state

`AnimationGraphPlayer.State` and `NormalizedTime` mirror the base layer every frame. For any layer, use `Animators`:

```csharp
var animators = app.Resources.Get<Animators>();
if (animators.TryGetLayerState(robot, 0, out var layer))
    Console.WriteLine($"{layer.State} {layer.NormalizedTime:0.00} -> {layer.NextState} ({layer.TransitionProgress:P0})");
animators.PlayState(robot, "Jump", layer: 0, crossFade: 0.1f); // jump straight to a state from code
```

`LayerCount` and `FindLayer` list the layers. A state's normalized time keeps counting on a loop: 2.5 is halfway through its third pass.

### Events from graphs

Clip events fire from graphs too, following one rule per layer:

- In each layer with a weight above 0, the state being entered fires (during a transition, that's the target, as with a crossfade).
- Inside a blend tree, only the child clip with the largest weight fires, at its own times along the shared normalized time.

So a walk/run blend with footsteps on both clips fires each footstep once. Each animator still fires at most `MaxEventsPerAnimator` events per frame, across all its layers.

## Inverse kinematics

IK runs after every animator has posed and before skinning, on both skinning paths. An IK goal is its own entity that names the character, so one character can have any number of goals (two feet, two hands, a head):

```csharp
// Reach for a door handle with the right hand (the robot's palm), elbow pointing down and out.
a.World.CreateEntity(new TwoBoneIK(robot, "Palm2.R") { TargetEntity = handle, Pole = new Vector3(2, 0, 0), Weight = 1f });

// Look at the player, turning the head and neck together, up to 60 degrees.
a.World.CreateEntity(new LookAtIK(robot, "Head") { TargetEntity = player, ChainLength = 2, MaxAngle = 60f });
```

**`TwoBoneIK`** bends the named end bone's parent and grandparent (a thigh and shin, an upper and lower arm) so the end reaches the target:

- Some rigs hang the foot or hand off the root instead of off the limb (an "IK target" bone). The Sandbox3D robot is one: its `Foot.L` is a child of the root bone. For these, name the limb with `MidBone` and `RootBone`. The end bone then rides on the end of the lower bone, keeping its animated orientation.

- The target is `TargetEntity`'s world position if it is set, otherwise `Target` in world space.
- The middle joint bends towards `Pole` or `PoleEntity`; without a pole, it keeps the plane the animation bends it in.
- A target out of reach straightens the limb towards it. Bones never stretch.
- `Weight` blends from the animated pose. `KeepEndRotation` keeps the animated hand or foot orientation.

In the Inspector, `Pole` has a checkbox: unticked means no pole. Clearing `MidBone` or `RootBone` sets it back to none (the bone's parent and grandparent), not to an empty name.

**`LookAtIK`** turns a bone so its `Forward` points at the target:

- `Forward` is the bone's facing in the model's bind pose (+Z by default, glTF's forward).
- The turn is limited to `MaxAngle` degrees (default 70) and shared evenly over `ChainLength` bones up from the head.

### Foot placement

Yeti.Client doesn't reference physics, so foot placement uses a ray cast your game supplies. Set `PlaceOnGround` on a foot's `TwoBoneIK` and give `Animators.Raycast` a callback. Each frame, a ray is cast down `Animators.Up` (default +Y), from `RayAbove` (0.5) above the animated foot to `RayBelow` (0.75) below it. The foot then keeps its animated height above the character's ground plane, measured from the hit. Without a hit, the foot keeps its animation.

```csharp
var physics = app.Resources.Get<PhysicsWorld3D>(); // your client references Yeti.Physics3D; Yeti.Client doesn't
animators.Raycast = (Vector3 origin, Vector3 direction, float distance, out Vector3 point) =>
{
    var hit = physics.Raycast(origin, direction, distance, out var info);
    point = info.Point;
    return hit;
};
// The robot's legs, named explicitly because its feet hang off the root bone (see above).
a.World.CreateEntity(new TwoBoneIK(robot, "Foot.L") { MidBone = "LowerLeg.L", RootBone = "UpperLeg.L", PlaceOnGround = true, KeepEndRotation = true });
a.World.CreateEntity(new TwoBoneIK(robot, "Foot.R") { MidBone = "LowerLeg.R", RootBone = "UpperLeg.R", PlaceOnGround = true, KeepEndRotation = true });
```

Turn foot placement off in the air: lower the goals' `Weight` to 0 while the character isn't grounded. Otherwise a jump pulls the feet down to the ground below. Your character's rays should skip its own collider, for example with a collision mask that leaves out the characters' category.

IK runs in `PostUpdate`, after transform propagation, and works in render space: the character, its targets and its poles are read from their `RenderMatrix`, the interpolated matrix the model is drawn with. So with interpolation on, a hand meets its target where both are drawn, and foot rays start from the foot where it is drawn.

IK always starts from the animated pose. When a pose isn't sampled again in a frame (a paused clip, an unknown clip name, a graph that hasn't loaded), last frame's IK is undone before this frame's runs, so goals never stack up past their `Weight` or `MaxAngle`. Non-finite targets, poles and limits are ignored.

## In the Sandbox3D sample

The hero and the walking robots in `samples/Sandbox3D.*` put this together:

- **Parameters from shared code.** `HeroSystem` (in `Sandbox3D.Shared/Hero.cs`) runs in `FixedUpdate` on client and server alike. It sets `speed` from the character controller's velocity (minus what a platform adds), `grounded`, a `jump` trigger, a `wave` trigger and a `waveWeight` float it fades in and out. The walkers set `speed` from their navigation agent's `DesiredVelocity`.
- **The graph** (`Sandbox3D.Client/assets/robot.animgraph.data.json`) has two layers:
  - **Base:** `Locomotion`, a `Simple1D` tree of idle (0), walk (1.6) and run (4.5) on `speed`. `Jump` is entered on the trigger. `Fall` is the jump clip held mid-air (`Speed` 0, entered with an `Offset`): it's entered when `grounded` goes false or the jump runs out. Both go back to `Locomotion` when `grounded` is true again.
  - **Upper:** an `Override` layer masked to `Torso` (arms, neck and head) that plays `Robot_Wave`. Its weight is `waveWeight`, and `"*" → Wave` on the `wave` trigger with `CanTransitionToSelf` restarts it on each press.
- **IK** (`Sandbox3D.Client/Characters.cs`): a `LookAtIK` on `Head` with `ChainLength` 2 follows the nearest ball, eased so the head doesn't snap. Two foot goals use `MidBone`/`RootBone` and `PlaceOnGround`, with `Animators.Raycast` calling `PhysicsWorld3D.Raycast`. Their weight drops to 0 in the air.
- **Footsteps** still fire through the graph: the walk and run clips' events come from the blend tree's heaviest clip, and each one kicks up dust.
- `Sandbox3D.Client --hero` runs a scripted course and logs each layer's state, the parameters and the foot heights.

## What's not there yet

- No root motion.
- IK has no hip adjustment for uneven ground (the hips don't lower to let a foot reach a lower step), no full-body solver, and no rotation targets for hands.
- No morph targets (blend shapes).
- Sprite clips are made in code; there is no sprite-clip asset or editor.

## See also

- [Rendering and shadows](rendering-and-shadows.md): custom vertex shaders and `yetiDeform`.
- [Scripts and data assets](scripts-and-data-assets.md#events-collisions-triggers-and-your-own): script events.
- API: [Animator](xref:Yeti.Graphics.Animator), [Animators](xref:Yeti.Graphics.Animators), [AnimationGraph](xref:Yeti.Graphics.AnimationGraph), [AnimationGraphPlayer](xref:Yeti.Graphics.AnimationGraphPlayer), [AnimationParameters](xref:Yeti.Animation.AnimationParameters), [TwoBoneIK](xref:Yeti.Graphics.TwoBoneIK), [LookAtIK](xref:Yeti.Graphics.LookAtIK), [AnimationEvent](xref:Yeti.Graphics.AnimationEvent), [AnimationEventTable](xref:Yeti.Graphics.AnimationEventTable), [SkinningMode](xref:Yeti.Graphics.SkinningMode), [SpriteAnimations](xref:Yeti.Graphics.SpriteAnimations), [SpriteClip](xref:Yeti.Graphics.SpriteClip).

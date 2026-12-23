# Import a model with animations

**You'll have:** a robot in place of the capsule, which idles, walks, runs and jumps as it moves.

You need [the third-person character](third-person-character.md). The same steps work for the enemy.

## 1. Get the model into the project

Copy `samples/Sandbox3D.Client/assets/robot.glb` from the Yeti repository into your `assets/` folder (it's CC0), or use a model of your own. Yeti reads glTF (`.glb`, `.gltf`). For FBX, see [FBX](../fbx.md).

Click the file in Assets. The preview turns the model around. A character for these guides should face +Z.

## 2. An animation graph

The graph picks and blends the clips. Create `assets/robot.animgraph.data.json`. The `Move` tree blends idle, walk and run by speed, in meters per second:

```json
{
  "type": "yeti.animation-graph",
  "version": 1,
  "data": {
    "Layers": [ { "Name": "Base", "Entry": "Locomotion",
      "States": [
        { "Name": "Locomotion", "Tree": "Move" },
        { "Name": "Jump", "Clip": "Robot_Jump", "Loop": false } ],
      "Transitions": [
        { "From": "Locomotion", "To": "Jump", "Conditions": [ { "Parameter": "jump", "Op": "True" } ], "Duration": 0.1 },
        { "From": "Jump", "To": "Locomotion", "Conditions": [ { "Parameter": "grounded", "Op": "True" } ], "ExitTime": 0.5, "Duration": 0.2 } ] } ],
    "BlendTrees": [ { "Name": "Move", "Kind": "Simple1D", "ParameterX": "speed", "Children": [
      { "Clip": "Robot_Idle", "Threshold": 0 },
      { "Clip": "Robot_Walking", "Threshold": 1.8 },
      { "Clip": "Robot_Running", "Threshold": 4.5 } ] } ]
  }
}
```

With your own model, change the clip names. **Window > Animation Graph** lists them and edits the graph on a canvas.

## 3. Feed it

The graph reads named parameters. Create `MyGame.Shared/CharacterAnimation.cs`:

```csharp
using Yeti;
using Yeti.Animation;
using Yeti.Physics3D;

namespace MyGame;

/// <summary>
/// Feeds a character's animation graph. The model is a child of the character, with the AnimationParameters on it; the
/// numbers come from the parent's character controller, so it works for the player and the enemies alike.
/// </summary>
public sealed class CharacterAnimationSystem : QuerySystem<AnimationParameters>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var character = chunk.Entities[i].Parent;
                if (!character.IsAlive || !character.TryGet<CharacterControllerState3D>(out var state)) continue;
                ref var animation = ref chunk.Span1[i];
                animation.SetFloat("speed", ((state.Velocity - state.PlatformVelocity) with { Y = 0 }).Length());
                animation.SetBool("grounded", state.IsGrounded);
                if (state.JustLeftGround && state.Velocity.Y > 1f) animation.SetTrigger("jump");
            }
    }
}

/// <summary>Add it in MyGamePlugin.Build, after PlayerPlugin.</summary>
public sealed class CharacterAnimationPlugin : IPlugin
{
    public void Build(App app) => app.AddSystem(Phase.FixedUpdate, new CharacterAnimationSystem(), SystemOrder.Late);
}
```

In `MyGamePlugin.Build`:

```csharp
app.AddPlugin<CharacterAnimationPlugin>();
```

## 4. Put it on the player

In `player.prefab.json`, delete the Nose entity and replace the Body entity with this one:

```json
{
  "id": 2,
  "parent": 1,
  "components": {
    "Yeti.Graphics.Animator": { "Animations": "robot.glb" },
    "Yeti.Graphics.ModelRenderer": { "Model": "robot.glb" },
    "Yeti.Name": { "Value": "Body" },
    "Yeti.Transforms.Transform3D": { "Position": [0, 0, 0], "Scale": [0.4, 0.4, 0.4] },
    "yeti.animation-graph-player": { "Graph": "robot.animgraph.data.json" },
    "yeti.animation-parameters": {}
  }
}
```

The model is a child, so its scale doesn't touch the character's collider. Press **Ctrl+R**, then **Build & Run**.

## Common mistakes

- **The model stands in its bind pose.** No clip is playing: a clip name is wrong, or the `Animations` field is empty. The log names what it couldn't find.
- **The feet slide.** The thresholds in the tree should match how fast each clip really walks. Change them, or the character's `WalkSpeed` and `RunSpeed`.
- **The model is huge, tiny or sunk.** Set the scale and position on the Body child, never on the character.
- **It walks backwards.** The model faces -Z. Turn the Body child by 180°.
- **No textures.** Yeti loads PNG and JPG textures. A model that uses TGA or PSD files needs them converted.

## Next

- Footstep sounds: [animation events](../animation.md#animation-events). Feet on slopes and a head that looks around: [inverse kinematics](../animation.md#inverse-kinematics).
- One clip set for several models: [retargeting](../animation.md#retargeting-between-humanoid-rigs).
- Just one looping clip and no graph: set `Animator.Clip` ([Models and clips](../animation.md#models-and-clips)).

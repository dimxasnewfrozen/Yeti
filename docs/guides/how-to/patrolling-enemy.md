# An enemy that patrols and chases

**You'll have:** an enemy that walks between random points, notices the player inside its view cone, chases, and searches where it last saw them. Walls block its view.

## Without code

You need the player from [Without code](third-person-character.md#without-code) in the third-person guide.

1. Choose **Create > Enemy with a Patrol Route**. The first time, the editor adds **AI** and **Navigation**.
2. Move the points of the **Route** to where the enemy should walk. The view draws the way between them.
3. Put some **Create > Solid > Box** objects in the way, and press **Play**.

The enemy walks its route until it sees or hears the player. Then it chases and attacks, searches where it lost them, and goes back.

| To change | Look at, on the enemy |
|---|---|
| How far and how wide it sees, how well it hears | **Perception** |
| When it attacks, how long it searches, how far it follows | **Patrol Chase** |
| How fast it walks and runs | **Character Mover 3D** |
| How hard it hits | **Melee Attack** |
| How much it takes | **Health** |

Without a **Route** it stands guard. To change whom it goes for, see [Replace one rule](../gameplay.md#replace-one-rule).

## With your own code

The rest of this guide builds an enemy on a behaviour tree, which you can extend with decisions of your own. You need [the third-person character](third-person-character.md#with-your-own-code) made with code.

## 1. Add navigation and AI

In YetiEditor, open **Packages** and add **Navigation**, then **AI** ([Packages](../editor.md#packages)). They connect to each other and to 3D physics by themselves.

Without the editor, add these to `MyGame.Shared.csproj`:

```xml
<YetiReference Include="Yeti.Navigation" />
<YetiReference Include="Yeti.Navigation.Physics3D" />
<YetiReference Include="Yeti.AI" />
<YetiReference Include="Yeti.AI.Navigation" />
```

## 2. The behaviour

What the enemy decides is data. Create `assets/enemy.bt.data.json`. A selector tries its children in order, so chasing beats searching, and searching beats patrolling:

```json
{
  "type": "yeti.behaviour-tree",
  "version": 1,
  "data": {
    "Root": "root",
    "Keys": [
      { "Name": "target", "Type": "Entity" },
      { "Name": "targetVisible", "Type": "Bool" },
      { "Name": "targetPosition", "Type": "Vector3" },
      { "Name": "patrolPoint", "Type": "Vector3" }
    ],
    "Nodes": [
      { "Id": "root", "Kind": "Selector", "Children": [ "sees", "remembers", "patrol" ] },
      { "Id": "sees", "Kind": "BlackboardCondition", "Key": "targetVisible", "Abort": "Both", "Children": [ "chase" ] },
      { "Id": "chase", "Kind": "Action", "Name": "MoveTo", "Params": [ { "Name": "Target", "Value": "target" }, { "Name": "Speed", "Value": "3.5" }, { "Name": "AcceptanceRadius", "Value": "1.2" } ] },
      { "Id": "remembers", "Kind": "BlackboardCondition", "Key": "targetPosition", "Abort": "LowerPriority", "Children": [ "search" ] },
      { "Id": "search", "Kind": "Sequence", "Children": [ "goLook", "lookAround" ] },
      { "Id": "goLook", "Kind": "Action", "Name": "MoveTo", "Params": [ { "Name": "Target", "Value": "targetPosition" }, { "Name": "Speed", "Value": "2.5" } ] },
      { "Id": "lookAround", "Kind": "Wait", "Seconds": 1.5 },
      { "Id": "patrol", "Kind": "Sequence", "Children": [ "pick", "walk", "rest" ] },
      { "Id": "pick", "Kind": "Action", "Name": "PickPatrolPoint", "Params": [ { "Name": "Key", "Value": "patrolPoint" }, { "Name": "Radius", "Value": "6" } ] },
      { "Id": "walk", "Kind": "Action", "Name": "MoveTo", "Params": [ { "Name": "Target", "Value": "patrolPoint" }, { "Name": "Speed", "Value": "1.5" } ] },
      { "Id": "rest", "Kind": "Wait", "Seconds": 1.5, "RandomDeviation": 1 }
    ]
  }
}
```

The perception system fills in `target`, `targetVisible` and `targetPosition` for you. `MoveTo` and `Wait` are built in; `PickPatrolPoint` is yours.

## 3. The code

Create `MyGame.Shared/Enemy.cs`:

```csharp
using System.Numerics;
using Yeti;
using Yeti.AI;
using Yeti.AI.Navigation;
using Yeti.Navigation;
using Yeti.Navigation.Physics3D;
using Yeti.Physics3D;
using Yeti.Scenes;
using Yeti.Transforms;

namespace MyGame;

/// <summary>Marks an enemy, and holds its falling speed.</summary>
public struct Enemy : IComponent
{
    [Transient] public float FallSpeed;
}

/// <summary>A tree action: picks a random reachable point around where the enemy started.</summary>
public sealed class PickPatrolPoint : IBehaviourAction
{
    public BlackboardKeyRef Key = default; // set from the tree's Params, by name
    public float Radius = 6f;
    private Vector3? _home;

    public BtStatus OnTick(AIContext context)
    {
        _home ??= context.Entity.WorldPosition();
        var angle = context.Random.NextFloat() * MathF.Tau; // seeded per agent
        var point = _home.Value + new Vector3(MathF.Cos(angle), 0, MathF.Sin(angle)) * Radius;
        if (!context.Get<NavMesh3D>().SamplePosition(point, 2f, out point)) return BtStatus.Failure;
        context.Blackboard.SetVector3(Key, point);
        return BtStatus.Success;
    }
}

/// <summary>The agent only says which way it wants to go; this moves the character there, with gravity.</summary>
public sealed class EnemyMoveSystem(PhysicsWorld3D physics) : QuerySystem<Transform3D, NavAgent, Enemy>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                ref readonly var agent = ref chunk.Span2[i];
                ref var fall = ref chunk.Span3[i].FallSpeed;
                fall = entity.TryGet<CharacterControllerState3D>(out var state) && state.IsGrounded ? 0f : fall + 20f * Delta;
                physics.Move(entity, (agent.DesiredVelocity with { Y = -fall }) * Delta);
                chunk.Span1[i].Rotation = Quaternion.CreateFromYawPitchRoll(agent.Facing, 0, 0);
            }
    }
}

/// <summary>Bakes the navmesh in the background each time a level has loaded and its colliders exist.</summary>
public sealed class BakeNavMeshSystem : GameSystem
{
    private long _bakeAt = long.MaxValue;

    protected override void OnUpdate()
    {
        foreach (ref readonly var e in Resources.Get<SceneManager>().Events)
            if (e.Kind == SceneEventKind.Loaded) _bakeAt = App.Time.FixedTick + 5; // a few steps, so physics has made the bodies
        if (App.Time.FixedTick < _bakeAt) return;
        _bakeAt = long.MaxValue;
        Resources.Get<NavMesh3D>().BakeAsync();
    }
}

/// <summary>Add it in MyGamePlugin.Build, after PlayerPlugin.</summary>
public sealed class EnemyPlugin : IPlugin
{
    public void Build(App app)
    {
        app.AddPlugin(new NavigationPlugin(new NavigationConfig
        {
            NavMesh = new NavMeshSettings { AgentRadius = 0.4f, AgentHeight = 1.8f, AgentMaxClimb = 0.3f },
        }));
        app.AddPlugin(new NavigationPhysics3DPlugin()); // bakes the navmesh from the static colliders
        app.AddPlugin(new AIPlugin());
        app.AddPlugin(new AINavigationPlugin());        // MoveTo drives the NavAgent
        app.Resources.Get<BehaviourRegistry>().RegisterAction<PickPatrolPoint>("PickPatrolPoint");

        // Walls block the view. Characters don't: the ray would stop at the player's own collider.
        var physics = app.Resources.Get<PhysicsWorld3D>();
        app.Resources.Get<AIPerception>().LineOfSight = (from, to, target) =>
            !physics.Raycast(from, to - from, Vector3.Distance(from, to), ~PlayerControls.CharacterCategory, out _);

        app.AddSystem(Phase.PreUpdate, new BakeNavMeshSystem());
        app.AddSystem(Phase.FixedUpdate, new EnemyMoveSystem(physics));
    }
}
```

The plugin adds navigation and AI itself because it needs them right away, and it passes the enemy's size. Settings in code win over the Packages panel, and nothing is added twice.

In `MyGamePlugin.Build`, after `PlayerPlugin`:

```csharp
app.AddPlugin<EnemyPlugin>();
```

## 4. The prefabs

Copy `player.prefab.json` to `enemy.prefab.json`. In the copy, give the capsule another colour, name the entity `Enemy`, and replace the `MyGame.Player` and `JumpAssist3D` lines with these:

```json
"MyGame.Enemy": {},
"Yeti.Navigation.NavAgent": { "Speed": 1.5, "Acceleration": 12, "Radius": 0.45, "Height": 1.8, "StoppingDistance": 0.3 },
"yeti.behaviour-tree-runner": { "Tree": "enemy.bt.data.json", "TickRate": 10 },
"yeti.perception": { "SightRange": 10, "SightAngle": 110, "EyeOffset": [0, 1.6, 0], "Team": 2, "MemorySeconds": 4 }
```

Agents only notice entities with a `PerceptionSource`, on another team. Add one to the player's components in `player.prefab.json`:

```json
"yeti.perception-source": { "Team": 1, "Offset": [0, 1.2, 0] }
```

(You can make both changes in the editor instead: double-click the prefab and use **Add Component**.)

Press **Ctrl+R**, drag `enemy.prefab.json` into the level a few meters from the player, and add some static boxes to hide behind. This works in Play mode as well as in the game.

## Common mistakes

- **The enemy stands still.** There is no navmesh. It's baked from static bodies with colliders, a moment after the level loads. **View > Navigation** draws it: no triangles means no static ground.
- **It never sees you.** Check the `PerceptionSource`, that the teams differ, and that the line-of-sight ray skips the characters' category.
- **It walks into walls.** Keep `AgentRadius` at least the controller's radius, and `AgentMaxClimb` at most its `StepHeight` (0.3).
- **It slides the wrong way after you turned the prefab.** The code writes a world direction, so place enemies unrotated, or convert as Forest's `Placement.LocalYaw` does.

## Next

- [Health, damage and a hit reaction](health-and-damage.md), so you can fight back.
- See the tree run live: list `Yeti.AI.Editor.AIEditorPlugin` in your project's `editorPlugins`, then open **Window > Behaviour Tree** ([how](../ai.md#the-editor-and-debugging)).
- Reference: [AI](../ai.md) (nodes, blackboards, hearing) and [Navigation](../navigation.md). The Forest sample's enemies also punch.

# AI: behaviour trees, utility and perception

`Yeti.AI` is a runtime for game AI:

- **Behaviour trees** stored as data assets (`.bt.data.json`) and hot-reloaded.
- **Utility brains** (`.utility.data.json`): options scored by considerations, with momentum so they don't flicker.
- **Blackboards**: each agent's typed memory, optionally shared by a group.
- **Perception**: sight cones with a line-of-sight hook, hearing, and memory, written into the blackboard.
- **`MoveTo`**, which walks agents through navigation without Yeti.AI knowing about navigation.

The package is the machinery only. **Behaviours are your game's code**: the actions an agent takes ("attack", "open the door", "pick a patrol point"), the conditions it checks, and the numbers a utility brain weighs are C# classes in your gameplay project. The trees and brains that arrange them are data your designers edit. Yeti.AI decides nothing about your genre, your teams or your player.

Everything here is headless, so it runs on servers and in tests.

## Setting it up

In YetiEditor, open **Packages** and add **AI**. That also brings the Behaviour Tree panel, and connects `MoveTo` to navigation if the project has **Navigation**. How often trees tick and the other settings are in the form there ([Packages](editor.md#packages)).

**In code instead,** add the packages to your shared gameplay project:

```xml
<YetiReference Include="Yeti.AI" />
<!-- Only if MoveTo should drive Yeti.Navigation agents: -->
<YetiReference Include="Yeti.AI.Navigation" />
```

Then add the plugins.

Your own behaviours are always registered in code. If you added the packages in the panel, keep the `RegisterAction` lines and replace the three `AddPlugin` lines with `app.AddPlugin<AIPlugin>();`, so the registry is there when you need it:

```csharp
using Yeti.AI;
using Yeti.AI.Navigation;

app.AddPlugin(new NavigationPlugin());         // if you use navigation
app.AddPlugin(new AIPlugin(new AIConfig
{
    TreeTickRate = 10,                         // trees tick 10 times a second (0, the default: every fixed step)
}));
app.AddPlugin(new AINavigationPlugin());       // MoveTo drives NavAgents

var behaviours = app.Resources.Get<BehaviourRegistry>();
behaviours.RegisterAction<PickPatrolPoint>("PickPatrolPoint");
behaviours.RegisterCondition<HasAmmo>("HasAmmo");
behaviours.RegisterInput<HealthFraction>("Health");
```

The plugin adds three resources: `AIAgents` (every agent's runtime state), `BehaviourRegistry` (your behaviours by name) and `AIPerception`. It also adds one system in `FixedUpdate` that advances the AI clock, updates perception, then ticks every runner. It runs at `SystemOrder.BeforePhysics - 200`, before navigation agents plan, so a `MoveTo` decided this step is planned this step.

## Behaviour trees

A tree is a data asset: its nodes, which node is the root, and the blackboard keys it uses. Nodes refer to their children by id, in priority order:

```json
{
  "type": "yeti.behaviour-tree",
  "version": 1,
  "data": {
    "Root": "root",
    "Keys": [
      { "Name": "target", "Type": "Entity" },
      { "Name": "targetVisible", "Type": "Bool" },
      { "Name": "patrolPoint", "Type": "Vector3" }
    ],
    "Nodes": [
      { "Id": "root", "Kind": "Selector", "Children": [ "seen", "patrol" ] },
      { "Id": "seen", "Kind": "BlackboardCondition", "Key": "targetVisible", "Abort": "Both", "Children": [ "chase" ] },
      { "Id": "chase", "Kind": "Action", "Name": "MoveTo", "Params": [ { "Name": "Target", "Value": "target" }, { "Name": "Speed", "Value": "4" } ] },
      { "Id": "patrol", "Kind": "Sequence", "Children": [ "pick", "walk", "rest" ] },
      { "Id": "pick", "Kind": "Action", "Name": "PickPatrolPoint", "Params": [ { "Name": "Key", "Value": "patrolPoint" } ] },
      { "Id": "walk", "Kind": "Action", "Name": "MoveTo", "Params": [ { "Name": "Target", "Value": "patrolPoint" } ] },
      { "Id": "rest", "Kind": "Wait", "Seconds": 2, "RandomDeviation": 1 }
    ]
  }
}
```

Run it on an entity with a `BehaviourTreeRunner`:

```csharp
var tree = app.Resources.Get<DataAssets>().LoadNow<BehaviourTree>("ai/guard.bt.data.json");
world.CreateEntity(new Transform3D(spawn), new NavAgent(), new Perception(), new BehaviourTreeRunner(tree));
```

In a scene, the runner saves the tree as its path, like any `DataAsset<T>` field.

### Nodes

| Kind | Children | What it does |
|---|---|---|
| `Sequence` | 1+ | Runs children in order until one fails (fails) or all succeed (succeeds). |
| `Selector` | 1+ | Runs children in order until one succeeds (succeeds) or all fail (fails). |
| `Parallel` | 1+ | Ticks every child each tick. `Policy`: `AllSucceed` (the default; fails as soon as one fails), `OneSucceeds`, or `FirstChild` (the first child's result; the others run in the background). Children still running are aborted when it finishes. |
| `RandomSelector` | 1+ | A selector that tries children in a random order, weighted by `Weights`, drawn from the agent's seeded generator. |
| `Inverter` | 1 | Swaps success and failure. |
| `Succeeder` | 1 | Succeeds when its child finishes. |
| `Repeat` | 1 | Runs its child `Count` times (0: forever), one run per tick; fails if the child fails. |
| `Cooldown` | 1 | Fails without running its child for `Seconds` after the child last finished or was aborted. |
| `TimeLimit` | 1 | Aborts its child and fails once the child has run for `Seconds`. |
| `BlackboardCondition` | 0 or 1 | Compares `Key` with `Value` by `Op` (`IsSet`, `IsNotSet`, `Equal`, `NotEqual`, `Less`, `LessOrEqual`, `Greater`, `GreaterOrEqual`). A leaf without a child; a guard with one. |
| `Condition` | 0 or 1 | Your `ICondition` named `Name`, with `Params`. A leaf or a guard. |
| `Wait` | 0 | Runs for `Seconds` ± a random `RandomDeviation`, then succeeds. |
| `SetBlackboard` | 0 | Sets `Key` to `Value` (empty unsets it). |
| `Log` | 0 | Logs `Value` and succeeds. For debugging: it formats a message. |
| `Action` | 0 | Your `IBehaviourAction` named `Name`, with `Params`. `MoveTo` is built in. |

`IsSet` on a bool key means "set and true"; on an entity key it means "set and alive". Values are text in the invariant culture: `true`, `3.5`, `"1, 0, 2"` for a vector.

A tree with a mistake doesn't run. `BehaviourTree.Validate(registry)` lists what's wrong: missing ids, wrong child counts, a node with two parents or in a cycle, undeclared keys, unknown actions, or parameters that don't parse. The runner logs the list once per version of the file. Nodes the root doesn't reach are kept but never run, so the editor can hold half-built branches.

### Conditional aborts

A condition with `Abort` set keeps watching while the tree runs elsewhere, like Unreal's observer aborts:

- **`Self`**: while its child runs, the condition is re-checked every tick. When it turns false, the child is aborted and the guard fails.
- **`LowerPriority`**: while a later sibling under the same `Selector` runs, the condition is re-checked. When it turns true, that sibling is aborted and the selector restarts at this condition.
- **`Both`**: both.

A `BlackboardCondition` re-checks only when its key's value changes (keys are versioned), so watching is nearly free. A game `Condition` with an abort is evaluated every tick it is watched.

Aborts clean up deepest first: every running action gets `OnExit` with `ExitReason.Aborted` before its parents stop. The same happens when a `TimeLimit` runs out, a `Parallel` finishes, the runner is disabled or removed, the entity is deleted, or the tree file reloads.

### Running and ticking

| `BehaviourTreeRunner` field | Default | What |
|---|---|---|
| `Tree` | | The `.bt.data.json` asset. |
| `Enabled` | true | Turning it off aborts the tree; turning it on restarts it. |
| `TickRate` | 0 | Ticks per second; 0 uses `AIConfig.TreeTickRate` (every fixed step by default). |
| `Group` | 0 | The group whose shared blackboard its shared keys use; 0 for none. |
| `Seed` | 0 | Its random seed; 0 derives one from `AIConfig.Seed` and the entity's id. |
| `RunOnce` | false | Stop when the root finishes instead of restarting. |

Agents with a tick rate are spread across fixed steps by entity id, so a hundred agents at 10 Hz don't all tick on the same step. A finished root restarts on the next tick, unless `RunOnce` is set.

**Hot reload:** save the file while the game runs, and every agent running it aborts its running nodes and starts the new version. Its blackboard keeps its values, and keys the new version adds take their defaults.

## Writing actions and conditions

An action is a class that implements `IBehaviourAction`. `OnEnter` and `OnExit` are optional. Its public fields are its parameters, set from the node's `Params` by name, and its field initializers are the defaults:

```csharp
using System.Numerics;
using Yeti.AI;

/// <summary>Picks a random patrol point into a Vector3 key.</summary>
public sealed class PickPatrolPoint : IBehaviourAction
{
    public BlackboardKeyRef Key;   // a key name in the asset; resolved to the agent's blackboard
    public float Radius = 10f;     // "Radius": "6" in the asset overrides it

    public BtStatus OnTick(AIContext context)
    {
        var angle = context.Random.NextFloat() * MathF.Tau;   // seeded per agent
        var home = context.Entity.WorldPosition();
        context.Blackboard.SetVector3(Key, home + new Vector3(MathF.Cos(angle), 0, MathF.Sin(angle)) * Radius);
        return BtStatus.Success;
    }
}

/// <summary>Plays the attack and succeeds when its cooldown ends; cancels the swing if aborted.</summary>
public sealed class Attack : IBehaviourAction
{
    public float Duration = 0.8f;
    private double _until;

    public void OnEnter(AIContext context) => _until = context.Time + Duration;

    public BtStatus OnTick(AIContext context) => context.Time >= _until ? BtStatus.Success : BtStatus.Running;

    public void OnExit(AIContext context, ExitReason reason)
    {
        if (reason == ExitReason.Aborted) { /* stop the swing, drop the hitbox */ }
    }
}

/// <summary>A condition: whether the agent has ammo left.</summary>
public sealed class HasAmmo : ICondition
{
    public int AtLeast = 1;
    public bool Evaluate(AIContext context) => context.Entity.Get<Ammo>().Count >= AtLeast;
}

public struct Ammo : IComponent { public int Count; }
```

- **Parameters** can be `bool`, `int`, `float`, `double`, `string`, an enum, `Vector2`, `Vector3`, or `BlackboardKeyRef`, which takes a key's name.
- **Instances:** each agent gets its own instance per node, created when its tree is built, so instance fields like `_until` are per agent. The class needs a public parameterless constructor, unless you register it with a factory: `RegisterAction("Attack", () => new Attack(sounds))`.
- **The context** gives you the agent's `Entity`, its `Blackboard`, the AI clock (`Time` and `Delta`), a seeded `Random`, `Resources` with `Get<T>()`, `Log`, and the `Mover`.
- **Names:** a node's `Name` is a registered name first, else a type name resolved through `GameTypes` (`[SceneName("game.attack")]` or the full name). So unregistered classes work too, and the editor lists them.
- **Exceptions:** if a behaviour throws, the error is logged and its node fails. The tree keeps running.
- **Rules:** ticks run in `FixedUpdate`, so don't allocate per tick and don't read the wall clock. Make behaviour classes `public`: C# warns that the fields of an internal class are "never assigned", because the engine sets them by reflection.

## Blackboards

Each agent has a blackboard of typed keys: `Bool`, `Int`, `Float`, `Vector3`, `Entity` and `String`. Each key is either unset or holds a value. A tree declares its keys (with optional defaults), and perception and your code can add more:

```csharp
var agents = app.Resources.Get<AIAgents>();
var bb = agents.GetBlackboard(guard);
bb.SetVector3("home", spawn);            // by name: adds the key if missing
var alert = bb.Find("alert");            // or by index, no lookup
if (alert >= 0 && bb.GetBool(alert)) { /* ... */ }
```

- **Shared keys:** a key declared with `"Shared": true` lives on the group's board (`AIAgents.GetSharedBlackboard(group)`) for every runner with that `Group`. Use them for a squad's "alarm raised" or "last known player position".
- **Observing:** `Observe(key, observer)` calls an `IBlackboardObserver` when the value changes, and `VersionOf(key)` counts changes. Setting the value a key already holds changes nothing.
- **Text:** `TrySetText` and `FormatValue` read and write values as assets and tools write them.

## Utility brains

A utility brain picks one of several options by score. Use one instead of a tree for agents that juggle many needs, like a villager who eats, sleeps, works and flees. A chosen option runs a behaviour tree or a single action:

```json
{
  "type": "yeti.utility-brain",
  "version": 1,
  "data": {
    "Options": [
      { "Name": "flee", "Action": "Flee",
        "Considerations": [
          { "Input": "Health", "Curve": { "Type": "Linear", "Slope": -1, "Exponent": 1, "YShift": 1 } },
          { "Key": "threat", "Max": 10, "Curve": { "Type": "Logistic", "Slope": 12, "Exponent": 1, "XShift": 0.5 } } ] },
      { "Name": "work", "Weight": 0.6, "Tree": "ai/work.bt.data.json" },
      { "Name": "idle", "Weight": 0.1, "Action": "Idle" }
    ],
    "Selection": "Best",
    "Momentum": 0.25,
    "MinCommitSeconds": 1,
    "WeightedThreshold": 0.5
  }
}
```

- **Scores:** an option's score is its `Weight` times each consideration's curve of its normalized input, `(input − Min) / (Max − Min)`. Each factor gets Dave Mark's compensation, so options with many considerations aren't punished for their count.
- **Inputs:** a consideration reads a blackboard key as a number (`Key`) or calls your `IUtilityInput` (`Input`, with `Params`). See below.
- **Curves:** `Linear`, `Polynomial`, `Logistic` and `Step`, with `Slope`, `Exponent`, `XShift` and `YShift`. Results are clamped to 0..1.
- **Hysteresis:** the running option's score is multiplied by `1 + Momentum`, and it keeps running for at least `MinCommitSeconds` unless it finishes. A finished option is re-scored at once.
- **Selection:** `Best`, or `WeightedRandom` among options scoring at least `WeightedThreshold` × the best, drawn from the agent's seeded generator.

Run it with a `UtilityBrainRunner` (re-scored at `AIConfig.BrainTickRate`, 10 Hz by default). Inputs are your code:

```csharp
/// <summary>The agent's health as a fraction, 0..1.</summary>
public sealed class HealthFraction : IUtilityInput
{
    public float Evaluate(AIContext context)
    {
        var health = context.Entity.Get<Health>();
        return health.Max > 0 ? health.Current / health.Max : 0f;
    }
}

public struct Health : IComponent { public float Current, Max; }
```

## Perception

Give an agent a `Perception`, and give what it should notice a `PerceptionSource`:

```csharp
world.CreateEntity(new Transform3D(spawn), new Perception
{
    SightRange = 15, SightAngle = 110, EyeOffset = new Vector3(0, 1.6f, 0),
    HearingRadius = 12, Team = 1, MemorySeconds = 6,
});
player.Add(new PerceptionSource(team: 0, offset: new Vector3(0, 1.2f, 0)));

// A gunshot: heard within each agent's hearing radius × 3.
app.Resources.Get<AIPerception>().EmitNoise(muzzle, loudness: 3f, source: player, team: 0);
```

| `Perception` field | Default | What |
|---|---|---|
| `SightRange`, `SightAngle` | 15, 120° | The sight cone: range in world units, full angle in degrees (360 sees all around). |
| `EyeOffset`, `Forward` | zero, +Z | Where it looks from and which way, in its own space. Use +X for a 2D side view. |
| `HearingRadius` | 10 | How far a noise of loudness 1 is heard. |
| `Team`, `Teams` | 0, `Others` | Its team, and which teams it notices: `Others`, `Same` or `All`. |
| `MemorySeconds` | 5 | How long it remembers a target after last sensing it. |
| `UpdateInterval` | 0.2 | Seconds between its updates. |

Each update writes the agent's blackboard:

| Key | Type | What |
|---|---|---|
| `target` | Entity | The primary target: the nearest one in sight, else the most recently sensed. |
| `targetVisible` | Bool | Whether the primary target is in sight now. |
| `targetPosition` | Vector3 | Where it is (in sight) or was last sensed. |
| `noisePosition` | Vector3 | The last noise heard, until forgotten. |

Keys are unset once their target is forgotten. Rename them, or turn writing off, in `AIConfig.Perception` (`TargetKey`, `TargetVisibleKey`, `TargetPositionKey`, `NoiseKey`, `WriteBlackboard`). `AIPerception.GetKnownTargets(agent)` lists everything the agent remembers, with last-seen positions and times.

**Line of sight is yours to wire,** because Yeti.AI can't see colliders. It uses the same delegate as `InteractionFinder.LineOfSight`. With Yeti.Physics3D, cast a ray that skips your characters' collision category:

```csharp
var physics = app.Resources.Get<PhysicsWorld3D>();
app.Resources.Get<AIPerception>().LineOfSight = (from, to, target) =>
    !physics.Raycast(from, to - from, Vector3.Distance(from, to), ~CharacterCategory, out _);
```

Without a hook, sight passes through walls.

**Scale:** sources go into a spatial hash grid once per step (`CellSize`, 8 by default), and each agent visits only the cells its sight range covers. At most `MaxUpdatesPerStep` agents update per step (64, round robin). Updates don't allocate once warm.

## Navigation: `MoveTo`

`MoveTo` is a built-in action. It moves the agent to a `Vector3` key, or follows an `Entity` key, through an `IMover`:

| Parameter | Default | What |
|---|---|---|
| `Target` | | A Vector3 or Entity key. |
| `AcceptanceRadius` | 0.5 | How close counts as arrived. |
| `Speed` | 0 | The speed to move at; 0 keeps the mover's own. |
| `RepathDistance` | 0.5 | How far an entity target must move before the destination is updated. |

It succeeds on arrival. It fails if the key is unset, the target entity is gone, there is no mover, or the mover reports failure. It stops the mover whenever it exits.

**Why an interface:** Yeti.AI depends only on Core. `AINavigationPlugin` (package `Yeti.AI.Navigation`) sets `AIAgents.Mover` to a `NavAgentMover`, which sets the agent's `NavAgent` destination and speed and reports arrival from its status. Neither package knows the other, so a game without navigation doesn't pull in DotRecast, and a game with its own movement (flying, grid steps, rails) implements the two-method `IMover`:

```csharp
/// <summary>Flies straight at the destination.</summary>
public sealed class FlyingMover : IMover
{
    public MoveStatus Move(Entity agent, in MoveRequest request)
    {
        ref var t = ref agent.Get<Transform3D>();
        var to = request.Destination - t.Position;
        if (to.Length() <= request.AcceptanceRadius) return MoveStatus.Arrived;
        t.Position += Vector3.Normalize(to) * MathF.Min(to.Length(), (request.Speed > 0 ? request.Speed : 5f) / 60f);
        return MoveStatus.Moving;
    }

    public void Stop(Entity agent) { }
}

app.Resources.Get<AIAgents>().Mover = new FlyingMover();
```

The agent only steers. Moving the entity by `NavAgent.DesiredVelocity` (or `MovesTransform`) stays your mover system's job, as in [Navigation](navigation.md#wiring-agents-to-character-controllers). While the 3D navmesh is still baking, a move waits instead of failing (`NavAgentMover.FailWithoutNavMesh` changes that).

## The editor and debugging

Adding **AI** in the Packages panel brings the editor tools, in YetiEditor and in your game's in-game editor. If you add AI in code, add them in Debug builds, after the editor and the AI plugin; for YetiEditor, list `Yeti.AI.Editor.AIEditorPlugin` in your project's `editorPlugins`:

```csharp
#if DEBUG
app.AddPlugin(new Yeti.AI.Editor.AIEditorPlugin());
#endif
```

**Window > Behaviour Tree** edits the tree selected in Assets, or the one the selected entity runs:

- **Canvas:** right-click to add nodes, add children, connect a child, set the root, disconnect, reorder, or delete. Drag nodes to move them; middle-drag pans and the wheel zooms. Child numbers show priority order.
- **Inspector:** the selected node's id, kind and settings. For actions and conditions, a dropdown lists registered names plus every `IBehaviourAction` or `ICondition` in your loaded assemblies, with a typed field per parameter (a key dropdown for `BlackboardKeyRef`).
- **Blackboard keys:** add, rename (references follow), retype, share, and set defaults.
- **Errors:** the tree's validation errors, live.
- **Saving:** **Save** writes the tree through `DataAssets` plus a layout sidecar (`<name>.bt.layout.json`), so the runtime file holds no editor data. Every edit is undoable. Edits apply to running agents at once, like a hot reload.

**Live debugging:** in Play, the selected agent's nodes are coloured by state: running (orange), succeeded (green), failed (red) or aborted (purple), faded when not ticked this tick. Its blackboard values are listed on the left. Pause and step to follow a decision tick by tick.

**View > Perception (selected)** draws the selected agents' sight cones, hearing radii and lines to the targets they know (solid in sight, faint remembered); **View > Perception of all agents** shows everyone's. From code, `AIPerception.GetKnownTargets` and `AIAgents.GetTree(agent).GetState(nodeId)` give the same data for your own debug drawing.

## Determinism and servers

- Every agent's randomness comes from its own seeded `AIRandom`, so the same seed, inputs and tick order give the same decisions on client and server. Give runners explicit `Seed`s when entity ids may differ between machines.
- The AI clock is the sum of fixed steps, never the wall clock.
- In multiplayer, run AI on the server and replicate its results (transforms, animation parameters), the same as navigation agents.
- Steady-state ticking doesn't allocate: 200 agents with trees, perception and moves are tested at zero bytes per step. Building an agent's instance allocates once.

## Limits

- No subtree node: a tree can't include another tree. A utility option can run a tree.
- No services or event-driven ticking: trees tick at their rate from the root.
- `Log` nodes and the editor allocate. Everything else ticks allocation-free.
- Perception has sight and hearing only (no damage or touch senses: raise those from game code). Sources are points, so a large target is seen if its offset point is.
- Shared keys are per group id, with no hierarchy of groups.
- Assets are saved with each top-level field on one line, like other data assets. The `Nodes` array is one long line, so diff it with a JSON-aware tool.

## In the Sandbox3D sample

`Sandbox3D.Client --ai-demo` adds two guard robots that run `assets/guard.bt.data.json`. They patrol, chase the hero while it is in sight, and search where they last saw it. Their sight is a physics raycast that walls block, and they move through `MoveTo` on their `NavAgent`s. Their cones are drawn yellow (patrolling), orange (searching) or red (chasing). `AiDemo.cs` holds all the game-side code: the `PickPatrolPoint` action, the line-of-sight hook and the mover system.

## See also

- [Navigation](navigation.md): agents, and wiring them to character controllers.
- [Scripts and data assets](scripts-and-data-assets.md): how data assets load and hot-reload.
- [Combat and interaction](combat-and-interaction.md): the same line-of-sight delegate for interactions.
- API: [AIPlugin](xref:Yeti.AI.AIPlugin), [BehaviourTree](xref:Yeti.AI.BehaviourTree), [BehaviourTreeRunner](xref:Yeti.AI.BehaviourTreeRunner), [BehaviourTreeInstance](xref:Yeti.AI.BehaviourTreeInstance), [IBehaviourAction](xref:Yeti.AI.IBehaviourAction), [Blackboard](xref:Yeti.AI.Blackboard), [UtilityBrain](xref:Yeti.AI.UtilityBrain), [Perception](xref:Yeti.AI.Perception), [AIPerception](xref:Yeti.AI.AIPerception), [IMover](xref:Yeti.AI.IMover), [AINavigationPlugin](xref:Yeti.AI.Navigation.AINavigationPlugin).

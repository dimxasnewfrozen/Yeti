# Combat and interaction

Yeti gives action games the building blocks, not the rules:

- **Hitboxes and hurtboxes:** volumes that report when an attack overlaps a target, once per swing per target.
- **Attack windows** opened and closed by animation events, and the same windows on an authoritative server that never animates.
- **Hit-stop:** a short time freeze on impact.
- **Interaction:** finding the door, chest or NPC a character would use, and telling your code it was used.

Damage, health, knockback, combos, factions, prompts and what a door does are your game's. Everything here is in Yeti.Core (`Yeti.Combat`, `Yeti.Interaction`, `Yeti.Animation`), so it runs on clients, servers and in tests, and doesn't need a physics package: combat shapes are plain math. Add the plugins you use in your shared gameplay plugin:

```csharp
using Yeti.Combat;
using Yeti.Interaction;

app.AddPlugin(new CombatPlugin());      // Hitboxes and HitStop
app.AddPlugin(new InteractionPlugin()); // InteractionFinder
```

> [!TIP]
> Health, damage, teams and attacks set up in the inspector are in [Ready-made behaviours](gameplay.md#health-and-damage), built on what follows.

## Hitboxes and hurtboxes

A `Hitbox` hits; a `Hurtbox` can be hit. Each has a `CombatShape` (a sphere, a capsule or a box) placed relative to its entity and moved, turned and scaled with it. Put them on the character or on child entities (a weapon, a head):

```csharp
using System.Numerics;
using Yeti.Combat;
using Yeti.Transforms;

var knight = a.World.CreateEntity(new Transform3D(Vector3.Zero),
    new Hurtbox(CombatShape.Capsule(0.4f, 1.8f, new Vector3(0, 0.9f, 0))) { Team = 1 });

// The sword: a child entity, so it turns with the knight. Owner says who attacks with it.
var sword = a.World.CreateEntity(new Transform3D(new Vector3(0.3f, 1.1f, 0.6f)),
    new Hitbox(CombatShape.Box(new Vector3(0.1f, 0.1f, 1.1f)), owner: knight, name: "sword") { Team = 1, Id = 1 });
knight.AddChild(sword);
```

| `Hitbox` field | Default | What |
|---|---|---|
| `Shape` | a 0.5 sphere | The volume, relative to the entity. |
| `Owner` | this entity | Who attacks. Hits name it, and it never hits its own hurtboxes. |
| `Name` | | What animation events call it (`hitbox_on:sword`). |
| `Id` | 0 | Your number for it (which attack, which limb), copied into hits. |
| `Layer`, `Mask` | 1, all | Its layers, and the hurtbox layers it hits (bit flags). |
| `Team` | 0 (none) | A hitbox doesn't hit hurtboxes of its own nonzero team, unless `Hitboxes.FriendlyFire` is on. |
| `Active` | false | Whether it hits now. |

| `Hurtbox` field | Default | What |
|---|---|---|
| `Shape` | a 0.5 sphere | The volume. |
| `Owner` | this entity | The victim hits name. A character with several hurtboxes (body, head) is still hit once per swing. |
| `Id` | 0 | Your number for it (head, body, weak spot), copied into hits. |
| `Layer`, `Mask` | 1, all | Its layers, and the hitbox layers that can hit it. |
| `Team` | 0 | The victim's team. |
| `Enabled` | true | Turn it off for invulnerability frames. |

### Hits

Every fixed step (at `SystemOrder.Late` by default: `CombatConfig.StepOrder` changes it), each active hitbox is tested against every hurtbox. A hitbox hits a hurtbox when they overlap, the hurtbox is enabled, the owners differ, each one's layer is in the other's mask, and the teams allow it. Each **activation window** hits each victim **once**: turning a hitbox on opens a window, and it ignores victims it already hit until it's turned on again. There are no multi-hits from one swing, however many steps the blade stays inside.

Read the step's `HitEvent`s (`Attacker`, `Victim`, `Hitbox`, `Hurtbox`, `HitboxId`, `HurtboxId`, `Point`, `Window`) in a later fixed system:

```csharp
/// <summary>Takes health off victims. Health, damage and what a hit does are the game's.</summary>
sealed class DamageSystem(Hitboxes hitboxes) : GameSystem
{
    protected override void OnUpdate()
    {
        foreach (ref readonly var hit in hitboxes.Events)
            if (hit.Victim.TryGet<Health>(out _))
                hit.Victim.Get<Health>().Value -= hit.HitboxId == 1 ? 25 : 10;
    }
}

public struct Health : IComponent { public int Value; }

app.AddSystem(Phase.FixedUpdate, new DamageSystem(app.Resources.Get<Hitboxes>()), SystemOrder.Late + 10);
```

Scripts receive them as well, through `IScriptHandler<HitEvent>`: the attacker's, the victim's, and the hitbox's and hurtbox's entities when those are different. The events are in a stable order, so the same world gives the same hits on every machine. The test is every active hitbox against every hurtbox, after a bounding-sphere check: fine for dozens of fighters, and it allocates nothing.

`Hitboxes.Activate(entity)` turns a hitbox on and opens a new window even if it was on (the next swing of a combo can hit the same enemy). A window opened and closed between two fixed steps (a short window at a low frame rate) is still tested once. `Deactivate` turns it off; `VictimCount` says how many it has hit this window.

## Attack windows from animation events

An attack's active frames usually come from its animation. Name an event after the hitbox ([animation events](animation.md#animation-events) come from code, the glTF file or a sidecar `<model>.anim.data.json`):

```json
{ "Clip": "Robot_Punch", "Name": "hitbox_on:fist", "Time": 0.3, "Normalized": true },
{ "Clip": "Robot_Punch", "Name": "hitbox_off:fist", "Time": 0.55, "Normalized": true }
```

On a client with `CombatPlugin`, every animation event goes to `Hitboxes.HandleAnimationEvent`: `hitbox_on:fist` activates the animated character's hitbox named `fist` (one whose `Owner` is the character, or on the character itself) and `hitbox_off:fist` deactivates it. Other events are ignored. The prefixes are settings (`Hitboxes.OnPrefix`, `OffPrefix`). Events fire in `Update` and the overlap test runs in the next fixed step, which keeps up with the clip at any frame rate.

### On an authoritative server

Servers don't animate, so they can't fire animation events. They run the same windows from the clips' **timing data**: `AnimationTiming` reads each clip's name, length and events from the glTF file and its sidecar, headless, and `ClipPlayhead` steps through a clip with the client animator's exact clock and event rules. A server that starts a punch at the tick the client does crosses `hitbox_on:fist` on the same tick:

```csharp
using Yeti.Animation;
using Yeti.Combat;

/// <summary>Server side: an attack plays as a playhead over timing data, toggling the attacker's hitboxes.</summary>
public struct Attack : IComponent
{
    public ClipPlayhead Playhead;
}

sealed class AttackWindowSystem(AnimationTiming timing, Hitboxes hitboxes) : QuerySystem<Attack>
{
    private readonly List<int> _crossed = [];

    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var attack = ref chunk.Span1[i];
                _crossed.Clear();
                attack.Playhead.Advance(timing, Delta, _crossed);
                foreach (var e in _crossed)
                    hitboxes.HandleAnimationEvent(chunk.Entities[i], timing.EventName(attack.Playhead.Clip, e));
            }
    }
}

// Startup: the same file the client animates, read without a window.
var timing = AnimationTiming.LoadNow(a.Resources.Get<AssetServer>(), "robot.glb");
var punch = timing.FindClip("Robot_Punch");
a.AddSystem(Phase.FixedUpdate, new AttackWindowSystem(timing, a.Resources.Get<Hitboxes>()), SystemOrder.BeforePhysics);
// When a knight attacks:
knight.Add(new Attack { Playhead = new ClipPlayhead(punch) });
```

- Clip lengths match the client's loader exactly (60 keyframes per second), so normalized event times resolve to the same seconds.
- `AnimationTiming.AddClip` and `AddEvent` declare clips and events in code, for clips the server only knows by length, and `TryGetWindow(clip, "hitbox_on:fist", "hitbox_off:fist", out start, out end)` gives a window's times directly.
- The client plays its attack from an animation graph and the server from a playhead, so start them on the same tick (a replicated trigger or state) and play the attack clip at speed 1 in its own state. Blend-tree attacks and per-state speed parameters aren't modelled by the playhead.
- Hitboxes on the server sit relative to the character, not to animated bones (the server has no bones). Shape the volumes to cover the swing, or move them from gameplay code.

## Hit-stop

A few frames of frozen time make hits feel heavy. It's just `Time.Scale`: at 0, no fixed steps run and `Time.Delta` is 0, so gameplay, physics and animation all hold while UI, on real time, keeps going. `HitStop` does it for a number of real seconds and then puts the scale back:

```csharp
var stop = app.Resources.Get<HitStop>();
foreach (ref readonly var hit in hitboxes.Events)
    if (hit.HitboxId == 1) stop.Trigger(0.08f);      // freeze for 80 ms
// Trigger(0.15f, scale: 0.2f) slows to 20 % instead.
```

A second `Trigger` during a stop extends it to the later end and keeps the lower scale; `Cancel` ends it now. Changing `Time.Scale` yourself during a stop is overwritten when it ends.

## Interaction

An `Interactable` marks something a character can use: a prompt text key for your UI, a reach radius, a priority and an enabled flag. `InteractionFinder` picks the one an interactor would use:

```csharp
using Yeti.Interaction;

a.World.CreateEntity(new Transform3D(new Vector3(4, 0, 0)), new Interactable("prompt.open_chest", radius: 1.5f));
a.World.CreateEntity(new Transform3D(new Vector3(5, 0, 1)), new Interactable("prompt.talk", radius: 2.5f, priority: 1));

var finder = app.Resources.Get<InteractionFinder>();
finder.FacingAngle = 70f;                          // only what the player faces
finder.EyeOffset = new Vector3(0, 1.6f, 0);        // look from the eyes
finder.RequireLineOfSight = true;
var physics = app.Resources.Get<PhysicsWorld3D>();
finder.LineOfSight = (from, to, target) =>
    !physics.Raycast(from, to - from, Vector3.Distance(from, to), out var hit) || hit.Entity == target;
```

- A candidate is enabled, within its `Radius` (and `MaxDistance`, if set) of the interactor's eye, and within `FacingAngle` of its `Forward` (+Z by default).
- The best has the highest `Priority`, then the lowest score: the distance plus `AngleWeight` × the angle off forward. With `RequireLineOfSight`, candidates are tried best first until one is visible.
- `TryFind(player, out target, out interactable)` returns the pick and its component, so your UI (world-space or HUD) can show `interactable.Prompt`.
- `Interact(player)` uses the best one: it raises an `InteractEvent` (`Interactor`, `Target`) into `Events` (cleared at the start of each fixed step) and to the scripts of the target and the interactor. `Interact(player, target)` raises one without checking reach.

```csharp
/// <summary>A chest that opens when used.</summary>
public sealed class Chest : Script, IScriptHandler<InteractEvent>
{
    public bool Open;

    public void OnEvent(in InteractEvent e) => Open = true;
}
```

Call the finder from `FixedUpdate` for gameplay (read the button with `WasPressedFixed`). It reads the entities' current transforms, so it also works from `Update` for a prompt that follows the camera. It allocates nothing once warm.

## Why Core, not physics

Combat shapes are tested against each other, not against the world, so they don't need a physics engine: they are cheap math in Yeti.Core. That keeps them deterministic, usable by 2D games (at z = 0) and by servers without a physics package, and free of physics' broadphase and contact rules. Line of sight, the one question that needs the world, is a callback you wire to the physics you use.

## What's not there yet

- No swept hitboxes: a very fast blade can pass through a thin hurtbox between two steps. Make blades thick or add a sphere chain along the swing.
- No spatial partitioning: every active hitbox is tested against every hurtbox.
- No lag compensation (rewinding hurtboxes to what a client saw) for networked hits.

## See also

- How-to: [health, damage and a hit reaction](how-to/health-and-damage.md), [pick up an item](how-to/pick-up-items.md) and [an enemy that chases](how-to/patrolling-enemy.md).
- [Animation](animation.md): events, additive hit reactions, root motion, ragdolls.
- [Physics](physics.md): raycasts for line of sight, ragdoll bodies.
- API: [Hitbox](xref:Yeti.Combat.Hitbox), [Hurtbox](xref:Yeti.Combat.Hurtbox), [Hitboxes](xref:Yeti.Combat.Hitboxes), [HitEvent](xref:Yeti.Combat.HitEvent), [HitStop](xref:Yeti.Combat.HitStop), [AnimationTiming](xref:Yeti.Animation.AnimationTiming), [ClipPlayhead](xref:Yeti.Animation.ClipPlayhead), [Interactable](xref:Yeti.Interaction.Interactable), [InteractionFinder](xref:Yeti.Interaction.InteractionFinder).

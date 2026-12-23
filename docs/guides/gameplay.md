# Ready-made behaviours

`Yeti.Gameplay` has the behaviours most games start with: a player that walks, runs and jumps, a camera that follows, health and damage, attacks, pickups, doors, lifts, spawners, and enemies that patrol and chase. You set them up in the inspector and change them in code only where your game is different.

They are optional. A game without the package gets none of this, and nothing else in Yeti depends on it.

## Make something to play

In YetiEditor, with a 3D project open:

1. Choose **Create > Player** (in the menu bar, or behind the **+** in the Hierarchy). The editor says which packages it needs and adds them: **Add and Create**. It builds, reloads and then makes the player.
2. Choose **Create > Pickup**, **Create > Door** and **Create > Enemy with a Patrol Route**, and move them where you want them.
3. Press **Play**. WASD or the left stick walks, Shift runs, Space jumps, the left mouse button attacks. Drag with the right mouse button to look around; the wheel zooms.

Everything in the menu is made of the components below and simple shapes. Select it, read its fields in the Inspector, and hover one for its help. To give a character your own look, delete its **Body** and **Visor** children and drag a model onto it in the Hierarchy.

In a 2D view the same menu makes the 2D kind, in pixels.

| Create | What you get |
|---|---|
| **Player** | A character you control. The scene's camera follows it |
| **Enemy**, **Enemy with a Patrol Route** | A character that guards or patrols, notices players, chases and attacks |
| **Pickup** | A coin, collected by touch |
| **Door** | Opens when a player comes near |
| **Lift**, **Moving Platform** | Goes up when stepped on; goes back and forth |
| **Hazard** | Hurts whoever touches it |
| **Checkpoint** | Where players come back |
| **Spawner** | Makes copies of a prefab at its points. Put a prefab in its **Prefab** field |
| **Route** | Points for enemies and platforms. Move its children to shape it |
| **Character to Talk To** | Somebody with something to say, and the prompt that says so |
| **Day and Night** | A clock that makes the sun go round. 3D only |
| **Effects > Fire** | Flames, embers, smoke and a flickering light. 3D only |
| **Solid > Box**, **Floor** | Something to stand on |
| **UI > Health Bar**, **Items**, **Quest Line** | Pieces of a HUD. **UI** has menus, too: [Menus and saved games](menus.md) |

> [!NOTE]
> A mesh is only a picture: characters fall through it. **Create > Player** and **Enemy** make the shape or model they are put on solid. Other ground needs a static `RigidBody3D` and a `Collider3D`, which **Solid** objects have.

Add your own starting points to the menu with [`EditorExtensions.AddCreateItem`](extending-yeti.md).

## The packages

Add **Gameplay** in the [Packages panel](editor.md#packages). Its parts come along with the packages they work with:

| With | You also get |
|---|---|
| 3D physics | `CharacterMover3D`; walls stop projectiles, sight and the camera |
| 2D physics | `CharacterMover2D`; walls stop projectiles and sight |
| AI and Navigation | `PatrolChase`, `NoisySteps` |
| Dialogue | `Talk`, and conditions such as `quest == 1` |
| a client project | `FollowCamera`, `CombatEffects`, `HealthBar`, `Footsteps`, `LightFlicker`, `InteractPrompt`, `ItemEffects`, and the parts of a HUD |

In code, add the plugins after the ones they build on:

```csharp
public static void AddBehaviours(App app)
{
    app.AddPlugin(new Physics3DPlugin());
    app.AddPlugin(new GameplayPlugin());
    app.AddPlugin(new GameplayPhysics3DPlugin());
}
```

Everything but the camera and the effects is headless and runs in the fixed step, so it works on a server and in [tests](testing.md).

## Players

| Component | What it does |
|---|---|
| `PlayerControl` | Turns the player's keys, mouse and gamepad into what the character wants. Move relative to the camera or the world, in all directions or only left and right |
| `CharacterMover3D`, `CharacterMover2D` | Walks, runs, jumps and falls through the [character controller](physics.md#character-controllers): slopes, steps, moving platforms |
| `FollowCamera` | On the camera: third person, first person, top-down or side view; in 2D, straight on |

The **mover** has the speeds, acceleration, control in the air, turning, jump height and gravity. **Late jump** still allows a jump just after walking off a ledge ("coyote time"), and **Early jump** remembers a press just before landing.

The body's size is the `CharacterController3D`'s. A mover adds one of a person's size when there is none.

For **first person**, set the camera's **View** to First Person and **Mouse** to Always, and the mover's **Faces** to View. Escape gives the mouse back; a click takes it again.

### Animation

A mover sets the parameters of the character's [animation graph](animation.md), on the character or on a model under it. [Build Forest, chapter 2](build-forest/2-player.md#4-idle-walk-and-run) makes such a graph step by step. Give your graph parameters with these names:

| Parameter | Kind | Set by |
|---|---|---|
| `speed` | float, units per second | the mover |
| `grounded` | bool | the mover |
| `jump` | trigger | the mover |
| `attack` | trigger | an attack (its **Animation trigger**) |
| `hurt` | trigger | health |
| `dead` | bool | health |

## Controls

**Window > Input** shows the game's actions and their controls. **Edit the Controls** saves them as `assets/controls.input.json`, and from then on that file is what the game uses.

- Click a control, then press the key, mouse button, gamepad button or stick you want. Escape keeps the old one; Backspace leaves it empty.
- **+ Control** adds another: one action can have a key, a mouse button and a gamepad button.
- **Add Action** makes one of your own. Ask for it by name in code.
- The dead zones say how far a stick or trigger must move before it counts.

These are the actions the behaviours use, with the controls they have when you change nothing:

| Action | Keyboard and mouse | Gamepad |
|---|---|---|
| `move` | WASD, arrows | Left stick |
| `look` | (the mouse, set on the camera) | Right stick |
| `zoom` | Page Up, Page Down (and the wheel) | |
| `jump` | Space | Bottom button |
| `run` | Left Shift | Left bumper |
| `attack` | Left button | Left button |
| `attack2` | Right button | Right bumper |
| `interact` | E | Top button |

The file holds the defaults. What a player changes in a [settings screen](settings-and-rebinding.md) is saved on their machine and goes on top. Actions your code defines keep working, and take their controls from the file when it has them.

For two players on one machine, make a second set of actions (`p2.move` and so on) and type their names into the second player's `PlayerControl`.

## Health and damage

| Component | What it does |
|---|---|
| `Health` | How much something can take, how long it is safe after a hit, and what happens after it died: it stays, disappears or respawns |
| `Team` | Members of a team don't hurt each other. Enemies look for other teams |
| `ContactDamage` | Hurts whoever touches it |
| `MeleeAttack` | A blow in front of the character, with a wind-up |
| `ProjectileAttack`, `Projectile` | Shoots a prefab, or a small glowing ball without one |
| `HitDamage` | Gives a [hitbox](combat-and-interaction.md) of your own an amount |
| `RespawnPoint` | Where a team comes back, or a checkpoint |

A melee attack hits what is in its **Shape**. To hit with a sword or a hand instead, put a `Hitbox` with a name on that object and type the name into **Hitbox name**. With **Timing** on Animation Events, the clip's `hitbox_on:name` and `hitbox_off:name` [events](combat-and-interaction.md#attack-windows-from-animation-events) turn it on and off.

A character that respawns comes back at the last checkpoint it touched, else at the nearest respawn point of its team, else where it started. One that falls out of the level dies (**Fall limit** in the package's settings).

To time a blow by its animation, set **Timing** to Animation Events and give the clip the events `hitbox_on:melee` and `hitbox_off:melee`; that works for the attack's own **Shape**, too.

## Effects

What you see and hear of all this. They are in the client part, so a server has none of it.

| Component | What it does |
|---|---|
| `CombatEffects` | On a character: the sound of its attack, and when it is hurt a flash, a sound, sparks and the damage as a number |
| `HealthBar` | A bar over its head, while some health is missing or always |
| `Footsteps` | The sound of its steps, by the ground: the **Surface** number of a terrain layer (Terrain panel) or of a floor's `ColliderSurface`. In time with `footstep` [events](animation.md) of its animations when it has them |
| `LightFlicker` | On a light: flickers like a fire |

To freeze the game for a moment on a hit, set **Hit stop** on the attack.

## Day and night

`DayClock` lets the time of a [`TimeOfDay`](sky-and-atmosphere.md#time-of-day) on the same object pass; **Day length** is in minutes. Scripts read and set the hour in `TimeOfDay.Hours`.

## Things in the level

| Component | What it does |
|---|---|
| `Pickup` | Gives an item, health or both to who touches it, or presses interact near it. It can come back after a while |
| `Inventory` | What a character carries: names and counts. Needed to take pickups |
| `Door` | Slides or swings open for who comes near, or uses it. It can need a key: the name of an item |
| `MovingPlatform` | Moves between two stops or along a `Route`: always, when stepped on, or when told |
| `Spawner` | Copies of a prefab, at its children or where it is: how often, how many at once, how many in all |

To block the way or be stood on, a door or platform needs a kinematic `RigidBody3D` and a collider, as the ones from the Create menu have.

## Talking and quests

With the [Dialogue](dialogue.md) package, `Talk` makes somebody to talk to: a player presses interact near it, both turn to each other, and its **Dialogue** begins. The player stands still until it is over. Select it and open **Window > Dialogue** to write what it says.

In the conversation:

| Write | To |
|---|---|
| Speaker `npc`, `player`, or the character's name | Say who speaks |
| Animation `wave` | Set that trigger in the speaker's animation graph |
| Event `give`, with `"gold bolt"` and `3` | Put three into the player's `Inventory` |
| Event `take`, with `"golden gear"` | Take one out |
| Condition `has("golden gear")`, `count("coin") >= 10` | Ask what the player carries |

**A quest is a global variable.** Declare `quest` in the conversation, let the answers set it, and ask it anywhere else:

| Component | What it does |
|---|---|
| `UsableWhen` | On a pickup, a door or anything to interact with: works only while its **Condition** holds |
| `ConditionalText` | On a UI text: the first of its lines whose condition holds. **Create > UI > Quest Line** makes one |
| a script | `GetResource<DialogueVariables>().GetGlobal("quest")` and `SetGlobal` |

Outside a conversation, a name without a prefix is a global variable, and one that was never set counts as 0. Conditions are the [expressions](dialogue.md#expressions) of conversations; without the Dialogue package, answer them yourself with `GameConditions.Test`.

`InteractPrompt` on the player shows the key and what it would do, over the thing in reach. The words come from **Prompt** of its `Interactable`: yours, or a key of your [string tables](localization.md).

## On the screen

| Component | What it does |
|---|---|
| `Hud` | On a canvas: hides while a menu is open |
| `HealthGauge` | Makes an element as wide as the health that is left, on the coloured part of a bar |
| `ItemSlots` | Shows what the player carries in a `UiSlotGrid`: give each item its picture |
| `ConditionalText` | Says what fits the moment |
| `ItemEffects` | On the player: a sound and the item's name when they get one |

They show the player's values, or somebody else's with **Of**.

## Enemies

`PatrolChase` decides; the mover on the same object moves it and its attack attacks. It walks its **Route**, or stands guard without one. When its [perception](ai.md) sees or hears somebody of another team it gives chase, attacks from **Attack distance**, searches where it lost them for **Search time**, and goes back.

- Its eyes and ears are the `Perception` component: range, angle and hearing.
- `NoisySteps` on the player makes running audible. Walking is silent.
- Being hurt tells it who did it, even from behind.
- For a shooter, give it a `ProjectileAttack` instead of a `MeleeAttack` and a large **Attack distance**.

In 3D it finds its way around things with a navigation mesh. A level with such characters gets one by itself: the scene's saved `.navmesh` if there is one, else it is baked when the level starts. **Bake** in the [Navigation panel](editor.md#navigation) saves that time. In 2D it uses the [navigation grid](navigation.md) when there is one, and otherwise walks straight ahead.

## What they announce

Each behaviour raises an event when something happened. A script gets it when it is on one of the objects involved:

```csharp
/// <summary>Opens a door once ten coins were collected.</summary>
public sealed class CoinGate : Script, IScriptHandler<PickedUp>
{
    public Entity Gate;
    public int Coins = 10;

    public void OnEvent(in PickedUp e)
    {
        if (e.Item == "coin" && e.Total >= Coins) Door.Open(Gate);
    }
}
```

A system reads them from `GameplayEvents`: `Step<T>()` in a fixed system, `Frame<T>()` in `Update` or later, for a HUD or sounds.

```csharp
/// <summary>Counts the hits for the client's damage numbers.</summary>
public sealed class HitCounter(GameplayEvents events) : GameSystem
{
    public int Hits { get; private set; }

    protected override void OnUpdate()
    {
        foreach (ref readonly var hit in events.Frame<Damaged>())
            if (hit.Cause == DamageCause.Hit) Hits++;
    }
}
```

| Event | `Subject` | `Other` |
|---|---|---|
| `Jumped`, `Landed` | the character | what it landed on |
| `Attacked` | the attacker | the projectile, if any |
| `Damaged`, `Healed`, `Died` | who it happened to | who did it |
| `Respawned`, `CheckpointReached` | the character | the point |
| `ProjectileHit` | the projectile | who it hit, or nobody for a wall |
| `PickedUp` | who took it | the pickup |
| `DoorOpened`, `DoorClosed`, `DoorLocked` | the door | who opened it, or has no key |
| `PlatformArrived` | the platform | |
| `Spawned`, `SpawnerFinished` | the spawner | what it made |
| `TargetSpotted`, `TargetLost` | the enemy | whom it is after |
| `HourPassed` | the day clock | |
| `TalkStarted`, `TalkEnded` | who they talk to | the player |
| `ButtonPressed` | a button on the screen | its canvas |

Scripts get their events at the end of the fixed step, when they can change the world. Your own events work the same way: a struct with `IGameplayEvent`, raised with `GameplayEvents.Raise`.

## Make it your own

From the smallest change to the largest.

### Change a value

The components are plain data. Set them from a script:

```csharp
/// <summary>Runs faster while it is badly hurt.</summary>
public sealed class Adrenaline : Script
{
    public float Boost = 1.5f;

    private float _speed;

    public override void OnStart() => _speed = Entity.Get<CharacterMover3D>().RunSpeed;

    public override void OnFixedUpdate()
    {
        var hurt = Entity.Get<Health>() is { IsDead: false, Current: < 25f };
        Entity.Get<CharacterMover3D>().RunSpeed = hurt ? _speed * Boost : _speed;
    }
}
```

`Damage` (a resource) hurts, heals, kills and respawns from code. `Door.Open`, `MovingPlatform.Go` and `Spawner.Spawn` tell those what to do. To steer a character yourself, remove its `PlayerControl` and write its `CharacterInput`.

### Replace one rule

Each behaviour asks a small class for its decisions. Put a subclass of it in the resources, and the behaviour keeps doing the rest:

```csharp
/// <summary>A second jump in the air.</summary>
public sealed class DoubleJump : MoveRules3D
{
    public override bool Jumps(in MoveStep3D step, ref CharacterMotion3D motion) =>
        base.Jumps(step, ref motion) || (step.Input.Jump && !step.Ground.IsGrounded && motion.Jumps < 2);
}

/// <summary>Hits on part 1, the head, count double.</summary>
public sealed class Headshots : DamageRules
{
    public override float Amount(in DamageInfo hit, in Health health) => base.Amount(hit, health) * (hit.Part == 1 ? 2f : 1f);
}
```

```csharp
public static void UseMyRules(App app)
{
    app.Resources.Insert<MoveRules3D>(new DoubleJump());
    app.Resources.Insert<DamageRules>(new Headshots());
}
```

| Rules | What they decide |
|---|---|
| `MoveRules3D`, `MoveRules2D` | Steering, whether it jumps, how fast, how it falls |
| `DamageRules` | Whether a hit counts, and how much it takes |
| `PickupRules` | Who may take what, and what they get |
| `DoorRules` | Who may open which door |
| `SpawnRules` | Where a copy appears, and how it is made |
| `ChaseRules` | Whom enemies go for, and when they attack |
| `SaveRules` | What a [saved game](menus.md#saved-games) says something about |

The rules serve every character. To treat one differently, look at the entity they are given.

`GameplaySpace` holds the tests for what is solid, which you can replace too.

### Turn it off on one object

Every behaviour has **Enabled**. Turn it off in the Inspector or from a script while something else moves the character, such as a cutscene. `PlayerControl.Enabled` makes the player stand still. For as long as something else has their attention, `PlayerHold.Hold(this)` is better: several can hold the player at once, and each lets go of its own.

### Leave a system out

In the Gameplay package's settings, or in code, turn off the system you want to write yourself. Its components stay, as data your system can read:

```csharp
public static void AddWithoutPickups(App app) => app.AddPlugin(new GameplayPlugin(new GameplayConfig { Pickups = false }));
```

`GameplayOrder` names the places in the fixed step where the systems run, for one of yours that goes before or after them.

## In multiplayer

The behaviours keep all their state in components and run in the fixed step, so they can run on the server and be predicted on a client. Choosing what to replicate is still up to your code. On a server that gets input over the network, turn **Player input** off in the settings and write `CharacterInput` from what arrives.

## See also

- [A third-person character](how-to/third-person-character.md), [an enemy](how-to/patrolling-enemy.md), [health](how-to/health-and-damage.md) and [items](how-to/pick-up-items.md), step by step, without code and with your own.
- [Menus and saved games](menus.md).
- [Combat and interaction](combat-and-interaction.md), [Physics](physics.md#character-controllers), [Cameras](cameras.md), [AI](ai.md) and [Navigation](navigation.md): what the behaviours are built on.

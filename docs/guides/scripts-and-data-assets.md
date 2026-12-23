# Scripts and data assets

Two features make Yeti comfortable for per-object gameplay and designer-tuned data:

- **Scripts** are C# classes attached to one entity, with lifecycle callbacks. Think MonoBehaviour (Unity) or a node script (Godot), on top of the ECS.
- **Data assets** are your own C# types stored in their own JSON files and shared by handle. Think ScriptableObject (Unity) or DataAsset (Unreal).

Both live in your gameplay project (`<Game>.Shared`), show up in the editor automatically, and run on servers too.

## Scripts

### Creating one

In YetiEditor, select an object and choose **Add Script > Create script...**. Type a name, such as `DoorOpener`. The editor:

1. writes `<Game>.Shared/Scripts/DoorOpener.cs`, with your game's namespace, `OnStart`, `OnUpdate` and an example field;
2. builds the game and reloads it, keeping the scene and what you have selected;
3. attaches the script to the object, and offers to open the file in your code editor.

If the game doesn't build, the file stays and the editor shows the error. The script is attached after the next build that succeeds (Ctrl+R).

**Import...** beside it copies a C# file you already have into the same folder. A script is code that runs as part of your game, so only import ones you trust.

**Open**, in the menu and header of a script's section, opens its file. (The in-game F2 editor doesn't have the source code, so it has none of these.)

### Writing one

Derive from `Script` (in `Yeti.Scripting`) and override the callbacks you need:

```csharp
using System.Collections;
using Yeti;
using Yeti.Scripting;
using Yeti.Timing;
using Yeti.Transforms;

namespace MyGame;

/// <summary>Moves the entity back and forth along X.</summary>
public sealed class Patrol : Script
{
    public float Distance = 64;   // public fields: saved in the scene and shown in the Inspector
    public float Speed = 1;

    private float _startX, _time; // private fields: runtime state only

    public override void OnStart() => _startX = Entity.Get<Transform2D>().Position.X;

    public override void OnFixedUpdate()
    {
        _time += Delta;
        ref var t = ref Entity.Get<Transform2D>();
        t.Position.X = _startX + Distance * MathF.Sin(_time * Speed);
    }
}
```

| Callback | When |
|---|---|
| `OnStart()` | Once, at the `PreUpdate` of the first frame the script exists and is enabled. |
| `OnFixedUpdate()` | Every fixed step. `Delta` is the fixed step. Put simulation here. |
| `OnUpdate()` | Every frame. `Delta` is the frame time. |
| `OnDestroy()` | When the script is removed, its entity is deleted, or scripts reload. Only for scripts that started. |

Inside a script you have `Entity`, `World`, `App`, `Resources`, `Time`, `Delta`, `Enabled`, and `GetResource<T>()` as a shortcut for `Resources.Get<T>()`.

Callbacks run on the main thread, in a fixed order: entities by id, then each entity's scripts in the order they were added. If a callback throws, the error is logged and the script is disabled (`ScriptsConfig.DisableOnException`), so one broken script doesn't stop the game.

### Attaching one

- **In the editor:** select an entity and click **Add Script**. The list has every `Script` class in your gameplay project. Each script gets its own section in the Inspector, with an enable toggle, its fields, Up/Down and remove. Scripts don't run in edit mode, only in Play.
- **In code:** `app.Resources.Get<ScriptRunner>().Add<Patrol>(entity)`.

Behind the scenes, the entity's `Scripts` component holds plain data (the script type names and their saved fields), and the `ScriptRunner` resource holds the live objects. That's why scripts can be saved in scenes and survive a reload in the editor.

### Fields

Saved and shown in the Inspector:
- `public` fields,
- non-public fields marked `[SerializeField]` (in `Yeti.Scenes`).

Not saved:
- private fields without `[SerializeField]`,
- fields marked `[Transient]` or `[NonSerialized]`.

Field initializers are the defaults when you add the script. A script needs a public parameterless constructor.

Fields can be numbers, strings, enums, vectors, colours, asset handles (`Texture`, `Sound`, `DataAsset<T>`...), `Entity` references, arrays and lists. Asset fields (a `DataAsset<T>`, a texture) are loaded together with the scene, so when the scene is loaded synchronously (`Scenes.Load` then `Spawn`), they are ready in `OnStart`. An `Entity` field takes a drop from the Hierarchy; an asset field takes a drop from Assets. For a `string` that holds an asset path, add `[AssetPath]` so that renaming the asset updates it.

### How fields look in the Inspector

A few attributes from the `Yeti` namespace say how a field is edited. They work on scripts, components, data assets and the structs inside them, and change nothing at run time.

```csharp
using Yeti;
using Yeti.Scripting;

public sealed class Guard : Script
{
    /// <summary>How fast the guard walks its route.</summary>
    [Header("Movement"), Range(0, 20, SoftMax = 5), Unit(FieldUnit.MetersPerSecond)]
    public float WalkSpeed = 2;

    /// <summary>Whether it runs when it sees someone.</summary>
    public bool Chases = true;

    /// <summary>How fast it runs then.</summary>
    [ShowIf(nameof(Chases)), Range(0), Unit(FieldUnit.MetersPerSecond)]
    public float RunSpeed = 5;

    /// <summary>How wide it sees. The code gets radians; the Inspector shows 0 to 180 degrees.</summary>
    [Header("Senses"), Unit(FieldUnit.Radians), Range(0, 180)]
    public float ViewAngle = 1.5f;
}
```

| Attribute | Does |
|---|---|
| `[Range(min, max)]` | Limits what can be entered, with a slider. `[Range(0)]` has no upper limit and no slider. `SoftMin` and `SoftMax` shorten the slider; you can still type up to the real limit |
| `[Unit(FieldUnit.Seconds)]` | Shows the unit after the number. `Radians`, `RadiansPerSecond` and `Percent` also convert: you edit degrees or 0 to 100. `[Unit("km", 0.001)]` makes your own |
| `[Step(0.25)]` | Dragging moves in these steps. Typing isn't rounded |
| `[Header("Senses")]` | Starts a titled group |
| `[ShowIf(nameof(Field), values)]` | Shows the field only while another one has one of these values, or without values, while it is on or not zero |
| `[Tooltip("...")]` | The help text, when it should differ from the summary |

Ranges and steps are in the unit you see, so an angle's range is in degrees.

**Help comes from your comments.** The `<summary>` above a field, component, script or enum value is its help in the Inspector. The compiler has to write it to a file: projects from Yeti's templates do. In an older project, add this to `Directory.Build.props`:

```xml
<GenerateDocumentationFile>true</GenerateDocumentationFile>
<NoWarn>$(NoWarn);CS1591</NoWarn>
```

The range guides editing only. A value set in code or already in a file is left as it is.

### Events: collisions, triggers and your own

Physics delivers events to scripts on the entities involved, right after each physics step. Implement `IScriptHandler<TEvent>`:

```csharp
using Yeti.Physics2D;

public sealed class Spikes : Script, IScriptHandler<TriggerEnter2D>
{
    public int Damage = 1;

    public void OnEvent(in TriggerEnter2D e)
    {
        if (!e.SelfIsTrigger || !e.Other.Has<Health>()) return;
        e.Other.Get<Health>().Value -= Damage;
    }
}
```

| 2D events | 3D events |
|---|---|
| `CollisionEnter2D`, `CollisionExit2D` | `CollisionEnter3D`, `CollisionExit3D` |
| `TriggerEnter2D`, `TriggerExit2D` | `TriggerEnter3D`, `TriggerExit3D` |
| `JointBrokenEvent2D` | `JointBrokenEvent3D` |

Both entities in a pair get the event; `Self` is the one the script is on and `Other` is the one it touched. A joint's break event goes to scripts on the joint's entity.

On the client, animation delivers events the same way, after the animators have stepped:

| Event | Raised when | Package |
|---|---|---|
| `AnimationEvent` | a skeletal clip crosses a named event (`Name`, `Clip`, `Time`) | `Yeti.Client` |
| `SpriteFrameEvent` | a sprite clip reaches a frame with a named event (`Name`, `Clip`, `Frame`) | `Yeti.Client` |

```csharp
using Yeti.Graphics;
using Yeti.Scripting;

public sealed class Footsteps : Script, IScriptHandler<AnimationEvent>, IScriptHandler<SpriteFrameEvent>
{
    public int Count;

    public void OnEvent(in AnimationEvent e) { if (e.Name == "footstep") Count++; }

    public void OnEvent(in SpriteFrameEvent e) { if (e.Name == "footstep") Count++; }
}
```

These are client types, so a script that handles them lives in your **client** project and is attached in code (`ScriptRunner.Add<Footsteps>(entity)`). [Animation](animation.md#animation-events) explains where events come from and exactly when they fire.

You can raise your own events the same way. Any struct works:

```csharp
public readonly record struct Damaged(int Amount);

var runner = app.Resources.Get<ScriptRunner>();
runner.Raise(target, new Damaged(5));   // scripts on one entity that implement IScriptHandler<Damaged>
runner.Broadcast(new Damaged(5));       // every script that does
```

### Coroutines

A coroutine is a C# iterator that waits between steps. Start one from a script; it stops when the script goes away:

```csharp
public sealed class Blinker : Script
{
    public override void OnStart() => StartCoroutine(Blink());

    private IEnumerator Blink()
    {
        while (true)
        {
            Entity.AddTag<Hidden>();
            yield return Wait.Seconds(0.5f);
            Entity.RemoveTag<Hidden>();
            yield return Wait.Seconds(0.5f);
        }
    }
}

public struct Hidden : ITag;
```

`Wait.Seconds`, `Wait.Frames`, `Wait.Until(() => condition)` and `Wait.ForTween(tween)` are the waits. `ForTween` resumes once a tween has finished (after its `OnComplete` callback) or been cancelled, which makes step-by-step sequences easy:

```csharp
public sealed class Door : Script
{
    public override void OnStart() => StartCoroutine(Open());

    private IEnumerator Open()
    {
        var tweens = GetResource<Tweens>();
        var at = Entity.Get<Transform2D>().Position;
        yield return Wait.ForTween(tweens.MoveTo(Entity, at + new Vector2(0, -32), 0.5f, Ease.QuadOut));
        yield return Wait.Seconds(2);
        yield return Wait.ForTween(tweens.MoveTo(Entity, at, 0.5f, Ease.QuadIn));
    }
}
```

A tween that loops forever never finishes, so `ForTween` would wait forever: cancel it, or use `Wait.Until`. Outside scripts, use the `Coroutines`, `Timers` and `Tweens` resources (`Yeti.Timing`) directly.

### Scripts on servers

Servers run scripts too, so the same coin or door logic works in a multiplayer game. Scripts live in `<Game>.Shared`, which has no graphics code, so they can't touch client-only types like sprites or sounds. Raise a game event instead and let the client react to it, as the Platformer does with its `GameEvents` resource.

### When not to use a script

Scripts are great for one-off behaviour, but every script is an object with virtual calls. For behaviour that thousands of entities share, write a system instead. [ECS basics](ecs-basics.md#scripts-or-systems) has a comparison table.

## Data assets

A data asset is an instance of your own type, stored in its own `.data.json` file and shared by handle. Use one for anything you'd tune in one place and reference from many: enemy stats, weapon tables, level lists, game settings.

### Defining a type

Mark a class or struct with `[DataAsset]` (in `Yeti.Assets`). It follows the same field rules as scripts, except it can't hold `Entity` references, since a data asset isn't part of a world:

```csharp
using Yeti.Assets;

[DataAsset]
public sealed class EnemyStats
{
    public int Health = 10;
    public float Speed = 2;
}
```

Add `[SceneName("game.enemy-stats")]` too if you want the file to keep working when you rename or move the class.

### Making and editing one

In the editor's Assets panel, click **+** (Create Data Asset) and pick the type. Select the new file to edit it in the Inspector, then click **Save**. The file is plain JSON, one field per line, so it diffs and merges well:

```json
{
  "type": "MyGame.EnemyStats",
  "version": 1,
  "data": {
    "Health": 10,
    "Speed": 2
  }
}
```

### Using one

Reference it from a component or script with a `DataAsset<T>` field. Scenes save the field as the file's path:

```csharp
public struct Enemy : IComponent
{
    public DataAsset<EnemyStats> Stats;
}
```

In the editor, drag the `.data.json` file from Assets onto the field. In code, read it through the `DataAssets` resource:

```csharp
var data = app.Resources.Get<DataAssets>();
var stats = data.Get(enemy.Stats);                          // the current object
var goblin = data.LoadNow<EnemyStats>("goblin.data.json");  // load one by path
if (data.TryGet(goblin, out var s)) { /* s.Health ... */ }
```

Data assets hot-reload: edit and save the file while the game runs, and the new values swap in under the same handle. So read through the handle each time (`data.Get(handle)`) rather than keeping the object.

The tile map's `TileSet` is a data asset too (`*.tileset.data.json`), which is how many maps can share one tileset.

## See also

- The templates' `Bob.cs` has an example script (`Bob`) and data asset (`GameSettings`).
- The Platformer's `LevelScripts.cs` has `CoinPickup` and `GoalTrigger`.
- API: [Script](xref:Yeti.Scripting.Script), [ScriptRunner](xref:Yeti.Scripting.ScriptRunner), [DataAssets](xref:Yeti.Assets.DataAssets).

# ECS basics

Yeti is built on an **entity component system** (ECS). If you've used Unity's GameObjects or Godot's nodes, the idea is a little different: the things in your game don't carry their own behaviour. Data and logic are kept apart.

- An **entity** is just an id: a thing in the world.
- A **component** is a small piece of plain data on an entity: a position, a health value, a sprite.
- A **system** is the logic: each frame it finds every entity with the components it cares about and updates them.

This guide covers the pieces in the order you'll meet them. All the types are in the `Yeti` namespace unless noted.

## App, World and plugins

Every Yeti program builds an `App`, adds plugins and runs it:

```csharp
using Yeti;
using Yeti.Client;

var app = new App(new AppConfig { Name = "My Game" })
    .AddPlugin(new ClientPlugin(new WindowConfig { Width = 1280, Height = 720 }))
    .AddPlugin<MyGamePlugin>();
app.Run();
```

- `App` holds one `World` (the entities), the systems for each phase, the `Resources`, and `Time`.
- A **plugin** is a class implementing `IPlugin`. Its `Build(App app)` method adds systems and resources. Your game is a plugin, and so is every engine feature: physics, rendering, networking.
- Without `ClientPlugin`, the app runs **headless**: no window, no graphics. That's how a dedicated server runs the same gameplay.

```csharp
public sealed class MyGamePlugin : IPlugin
{
    public void Build(App app)
    {
        app.AddPlugin<Physics2DPlugin>();                  // plugins can add other plugins
        app.Resources.Insert(new Score());                 // a resource (see below)
        app.AddSystem(Phase.FixedUpdate, new SpinSystem()); // a system
        app.OnStartup(a => a.World.CreateEntity(new Transform2D(new(640, 360)), new Spin { Speed = 2 }));
    }
}
```

`AddPlugin` ignores a second plugin of the same type, so two plugins can both add `Physics2DPlugin` safely.

## Entities and components

A component is a `struct` that implements `IComponent`. Keep it to plain data: numbers, vectors, colours, asset handles, references to other entities. No services, no logic.

```csharp
public struct Health : IComponent
{
    public int Value;
    public int Max;
}

public struct Spin : IComponent
{
    public float Speed; // radians per second
}
```

Create entities with up to eight components at once (one structural change, nothing allocated beyond the entity), then add, read, change and remove them:

```csharp
var world = app.World;
var ship = world.CreateEntity(new Transform2D(new Vector2(100, 100)), new Health { Value = 10, Max = 10 });

ship.Add(new Spin { Speed = 1 });           // add a component
ref var health = ref ship.Get<Health>();    // a reference into storage: changes stick
health.Value -= 3;
if (ship.TryGet<Spin>(out var spin)) { }    // a copy, if it's there
ship.Set(new Spin { Speed = 3 });           // replace, or add if missing
ship.Remove<Spin>();
bool alive = ship.IsAlive;
ship.Delete();                              // DeleteTree() also deletes its children
```

For more than eight components, or components and tags together, use the builder. It is pooled by the world, so it also
creates the entity in one structural change without allocating once warm. Finish each builder with `Create()`, which is single-use:

```csharp
var boss = world.Build()
    .With(new Transform3D(spawnPoint)).With(new Health { Value = 500, Max = 500 }).With(new Spin { Speed = 1 })
    .WithTag<Boss>()                        // tags too
    .Create();
```

`Get<T>()` returns a `ref`. If you take a copy instead (`var h = ship.Get<Health>()`), change it, and don't write it back with `Set`, your change is lost.

**Tags** are components with no data, for marking entities. They implement `ITag`:

```csharp
public struct Enemy : ITag;

ship.AddTag<Enemy>();
bool isEnemy = ship.HasTag<Enemy>();
```

**Hierarchy:** `parent.AddChild(child)`, `entity.Parent`, `entity.Children`. A child's `Transform2D`/`Transform3D` is relative to its parent. The engine works out the world position for you each frame in `WorldMatrix` (for gameplay) and `RenderMatrix` (for drawing). To read or set a world position right now, before `WorldMatrix` is updated (in `FixedUpdate`, or on the frame an entity spawned), use the `WorldTransforms` extensions: `entity.WorldPosition()`, `entity.TeleportToWorld(position)` ([Scenes and prefabs](scenes-and-prefabs.md#working-with-linked-content-in-code)).

**Naming:** Yeti's own components have names like `Transform2D` and `Transform3D`. Avoid the names `Position`, `Rotation`, `Scale3` and `Transform` for your own components: the ECS library underneath already uses them.

## Systems and queries

A system derives from `QuerySystem<T1, ...>` (up to four component types) and overrides `OnUpdate`. Its `Query` matches every entity that has all those components. Iterate it chunk by chunk; each chunk gives you spans you can change in place:

```csharp
public sealed class SpinSystem : QuerySystem<Transform2D, Spin>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
        {
            var transforms = chunk.Span1;
            var spins = chunk.Span2;
            for (var i = 0; i < chunk.Length; i++)
                transforms[i].Rotation += spins[i].Speed * Delta;
        }
    }
}
```

- `Delta` is the time step in seconds: the fixed step in `FixedUpdate`, the frame time elsewhere.
- `chunk.Entities[i]` is the entity for row `i`, if you need to call `Get`, `Has` or a physics method on it.
- Filter a query with tags: `Query.WithTag<Enemy>()`, `Query.WithoutTag<Enemy>()`, or `Query.Without<Health>()`. Set filters once, in `OnAttach`.

For anything that isn't a plain loop over one query, derive from `GameSystem` and make your own queries:

```csharp
public sealed class DamageReportSystem : GameSystem
{
    private Query<Health> _all = null!;
    private Query<Health> _enemies = null!;

    protected override void OnAttach()
    {
        _all = World.Query<Health>();
        _enemies = World.Query<Health>().WithTag<Enemy>();
    }

    protected override void OnUpdate()
    {
        var total = _all.Count;
        var enemies = _enemies.Count;
    }
}
```

A system gets what it needs through its constructor (other resources, input actions) and through its `App`, `World` and `Resources` properties once it's attached. Set `Enabled = false` to switch a system off.

There's also `query.ForEach((ref Health h, Entity e) => ...)`. It's convenient for one-off code, such as startup, but the chunk loop is faster and allocates nothing.

### Changing structure while iterating

Don't create or delete entities, or add or remove components, while you're iterating a query: that moves entities between chunks under your feet. Record the changes in a `CommandBuffer` and play them back after the loop:

```csharp
public sealed class DeathSystem : QuerySystem<Health>
{
    private CommandBuffer _commands = null!;

    protected override void OnAttach() => _commands = World.CreateCommandBuffer();

    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                if (chunk.Span1[i].Value <= 0)
                    _commands.DeleteTree(chunk.Entities[i].Id);
        _commands.Playback();
    }
}
```

### No allocations per frame

Systems run every frame, so they shouldn't allocate: no LINQ, no `new` of classes, no lambdas that capture changing state. Iterate chunks, as above. The engine's own systems follow the same rule.

## Phases

Each frame runs the systems phase by phase:

```
First → PreUpdate → FixedUpdate (0..N times) → Update → PostUpdate → Render → RenderUI
```

| Phase | Use it for |
|---|---|
| `First` | Engine work: input devices are read, assets finish loading. |
| `PreUpdate` | Reacting to what just happened: scene events, network snapshots, input actions. |
| `FixedUpdate` | **Gameplay simulation**: movement, physics, anything that must give the same result on every machine. |
| `Update` | Per-frame logic that isn't simulation: cameras, animation, UI logic. |
| `PostUpdate` | The engine updates `WorldMatrix`/`RenderMatrix` here; late fix-ups. |
| `Render`, `RenderUI` | Drawing. Client only: a server never runs them. |

Within a phase, systems run in `SystemOrder`, then in the order you added them:

```csharp
app.AddSystem(Phase.FixedUpdate, new PlayerInputSystem(), SystemOrder.BeforePhysics); // before the physics step
app.AddSystem(Phase.FixedUpdate, new ScoreSystem());                                  // Default: after physics
app.AddSystem(Phase.Update, new CameraFollowSystem(), SystemOrder.Late);
```

The anchors are `Engine`, `BeforePhysics`, `Physics`, `Default` (the default), `Late` and `Final`, 1000 apart, so you can fit between them: `SystemOrder.Physics + 10`.

## The fixed timestep

`FixedUpdate` runs at a fixed rate, 60 times a second by default (`AppConfig.FixedHz`). Each frame the app adds up the real time that passed and runs as many fixed steps as fit. At 144 fps most frames run none or one; at 30 fps every frame runs two.

Why it matters:

- **The same result everywhere.** A fixed step makes physics stable and lets a server and its clients simulate the same thing. It's also the network tick (`Time.FixedTick`).
- **Read input the fixed-step way.** In `FixedUpdate`, use an action's `WasPressedFixed`/`WasReleasedFixed`, never `WasPressed`: a frame can run zero or two fixed steps, so a plain `WasPressed` could be missed or seen twice. `IsDown` and `Value` are safe anywhere.
- **Smooth drawing.** Things moved in `FixedUpdate` would stutter between steps. Call `entity.EnableInterpolation()` (or add `PreviousTransform2D`/`PreviousTransform3D` in the editor), and the renderer blends between the last two steps. To jump an entity somewhere without a smear, use `entity.Teleport(transform)`.
- **No wall-clock time in simulation.** Use `Delta` and `Time.FixedTick`, and seed any `Random` explicitly in shared code.

`Time` has the rest: `Time.Scale` (slow motion), `Time.Paused`, `Time.StepOnce()`, and the unscaled `RealDelta`/`RealElapsed`.

## Resources

A resource is one shared object of a given type: game state, settings, or an engine service. Resources are classes, keyed by type:

```csharp
public sealed class Score { public int Coins; }

app.Resources.Insert(new Score());                    // add
var score = app.Resources.Get<Score>();               // get (throws if missing)
if (app.Resources.TryGet<Score>(out var s)) { }       // get if present
var same = app.Resources.GetOrInsert(() => new Score()); // either
```

The engine's services are resources too: `Time`, `InputActions`, `AssetServer`, `Scenes`, `SceneManager`, `PhysicsWorld2D`, `Draw`, `AudioPlayer` and so on. Get them in `Build` and pass them to your systems' constructors:

```csharp
var physics = app.Resources.Get<PhysicsWorld2D>();
app.AddSystem(Phase.FixedUpdate, new PlayerMovementSystem(move, jump, physics), SystemOrder.BeforePhysics);
```

## Built-in plugins

`new App()` adds these plugins for you: transforms, input, assets, scenes, timing (timers, tweens, coroutines), persistence (saves and settings) and scripts. Any of them can be left out with `AppConfig.DefaultPlugins`, or replaced; see [Extending Yeti](extending-yeti.md). On the client, `WindowConfig.Features` does the same for audio, UI, particles and animation.

## Scripts or systems?

Yeti also has **scripts**: C# classes attached to a single entity, with `OnStart`, `OnUpdate`, `OnFixedUpdate` and event callbacks. They're covered in [Scripts and data assets](scripts-and-data-assets.md). Both are first-class; pick by the job.

| Use a **system** when... | Use a **script** when... |
|---|---|
| Many entities share the behaviour: movement, bullets, AI for a crowd. | The behaviour belongs to one placed thing: a door, a switch, a level's intro. |
| It's performance-sensitive. Systems iterate tight arrays. | It's glue: "when the player touches this, do that". |
| It reads or writes many components at once. | You want designers to tune it per entity in the Inspector. |
| It must run in a particular order relative to physics or other systems. | It reacts to physics events on its own entity. |

The Platformer sample uses both: player movement is a system, and coins, the goal and a hinged plank are scripts in their prefabs.

## Next

- [Scripts and data assets](scripts-and-data-assets.md)
- [Scenes and prefabs](scenes-and-prefabs.md)
- The API reference for [World](xref:Yeti.World), [Entity](xref:Yeti.Entity), [GameSystem](xref:Yeti.GameSystem) and [App](xref:Yeti.App).

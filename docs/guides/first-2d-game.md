# Your first 2D game

In this guide you build a tiny platformer in YetiEditor: a tile-map level, a player you can run and jump with, coins to collect, and a door to a second level. It follows the same pattern as the Platformer sample (`samples/Platformer.*`), cut down to the essentials.

You need a 2D project open in YetiEditor. If you don't have one, follow [Getting started](getting-started.md) first and call the project `MyGame`.

The plan:
1. Write the code: a `Player` component, a movement system, a coin script and a door script.
2. Make a tile-map level.
3. Make a player prefab in a scene of its own.
4. Place it, make a coin in the level and turn it into a prefab, add a door, and make a second level.
5. Show the coin count in the game window.

## 1. The code

Gameplay code goes in `MyGame.Shared`. That project has no graphics code, so the same gameplay runs in the editor, in the game and on a server.

Create `MyGame.Shared/Platformer.cs`:

```csharp
using System.Numerics;
using Yeti;
using Yeti.Input;
using Yeti.Physics2D;
using Yeti.Scenes;
using Yeti.Scripting;
using Yeti.Transforms;

namespace MyGame;

/// <summary>Marks the player and holds its tuning. Edit the values in the Inspector.</summary>
public struct Player : IComponent
{
    public float RunSpeed;
    public float JumpSpeed;

    public Player()
    {
        RunSpeed = 120;
        JumpSpeed = 420;
    }
}

/// <summary>Coins collected so far. A resource: one shared object, not a component.</summary>
public sealed class Score
{
    public int Coins;
}

/// <summary>Runs and jumps by setting the player's velocity, every fixed step.</summary>
public sealed class PlayerMovementSystem(InputAction move, InputAction jump, PhysicsWorld2D physics)
    : QuerySystem<Player, WorldMatrix>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                var player = chunk.Span1[i];
                var velocity = physics.GetVelocity(entity);
                velocity.X = move.Value * player.RunSpeed;

                // On the ground: a short ray straight down from the player's centre hits something.
                var feet = chunk.Span2[i].Position2D;
                var grounded = physics.Raycast(feet, Vector2.UnitY, 10f, out _);
                if (grounded && jump.WasPressedFixed) velocity.Y = -player.JumpSpeed; // y points down

                physics.SetVelocity(entity, velocity);
            }
    }
}

/// <summary>On a coin's trigger: when the player touches it, count it and remove the coin.</summary>
public sealed class CoinPickup : Script, IScriptHandler<TriggerEnter2D>
{
    public void OnEvent(in TriggerEnter2D e)
    {
        if (!e.SelfIsTrigger || !e.Other.Has<Player>()) return;
        GetResource<Score>().Coins++;
        // A placed prefab is a root entity with the prefab's content under it. Remove the whole instance.
        var root = Entity.Parent;
        (root.IsAlive && root.Has<SceneLink>() ? root : Entity).DeleteTree();
    }
}

/// <summary>On a door's trigger: when the player touches it, switch to the next scene.</summary>
public sealed class Door : Script, IScriptHandler<TriggerEnter2D>
{
    /// <summary>The scene to load, e.g. "level2.scene.json". [AssetPath] keeps it right when the file is renamed.</summary>
    [AssetPath] public string NextScene = "";

    private bool _used; // private, so it isn't saved or shown in the Inspector

    public void OnEvent(in TriggerEnter2D e)
    {
        if (_used || !e.SelfIsTrigger || !e.Other.Has<Player>() || NextScene.Length == 0) return;
        _used = true;
        GetResource<SceneManager>().Load(NextScene, SceneLoadMode.Single, SceneTransition.Fade(0.4f));
    }
}
```

A few things to notice:

- **`Player` is a component**: a plain `struct` with data and no behaviour. Its parameterless constructor sets the defaults the editor uses when you add it.
- **`PlayerMovementSystem` is a system.** It runs every fixed step for every entity that has both `Player` and `WorldMatrix`. `WorldMatrix` is added by the engine to anything with a transform, and holds its position in the world.
- **`WasPressedFixed`, not `WasPressed`.** Fixed-step code must use the fixed-step edges, or it can miss a press or see it twice.
- **`CoinPickup` and `Door` are scripts.** Physics calls `OnEvent` on them when something enters their trigger, right after the physics step.

Now register the system. Open `MyGame.Shared/MyGamePlugin.cs` and replace the plugin's `Build` method with this. It replaces the template's `JumpSystem` too, since both would claim the "jump" action:

```csharp
public void Build(App app)
{
    // 16-pixel tiles: 16 pixels per physics meter, and a snappier gravity than the default 980.
    app.AddPlugin(new Physics2DPlugin(new Physics2DConfig { Gravity = new Vector2(0, 1400), PixelsPerMeter = 16 }));

    var actions = app.Resources.Get<InputActions>();
    var move = actions.Axis("move").BindKeys(Key.A, Key.D).BindKeys(Key.Left, Key.Right).Bind(GamepadAxis.LeftX);
    var jump = actions.Button("jump").Bind(Key.Space).Bind(Key.W).Bind(GamepadButton.RightFaceDown);

    app.Resources.GetOrInsert(() => new Score());
    app.AddSystem(Phase.FixedUpdate, new PlayerMovementSystem(move, jump, app.Resources.Get<PhysicsWorld2D>()),
        SystemOrder.BeforePhysics);
}
```

`SystemOrder.BeforePhysics` runs the system just before the physics step in the same fixed update, so the new velocity is used straight away. You can delete the template's `JumpSystem` class and `Jumper` component if you like, but then also delete the ball in the scene, which uses `Jumper` (you'll do that in the next step anyway).

Press **Ctrl+R** in YetiEditor. The editor builds and reloads, and your new types now show in **Add Component** and **Add Script**.

## 2. A tile-map level

You need a tileset image. The Platformer sample has one: copy `samples/Platformer.Client/assets/tiles.png` from the Yeti repository into your project's `assets/` folder. It has eight 16×16 tiles: grass, dirt, brick, plank, bush, flower, grass tuft and cloud.

The level is `main.scene.json`, which is already open. Clear out the template's things first: select **Ball**, **Ground** and **Camera** in the Hierarchy and press Delete. (The player prefab gets its own camera.)

Now make the map:

1. In the **Tile Map** panel, under **Create Tile Map**, pick `tiles.png` as the **Image**, keep **Tile width** and **Tile height** at 16, and click **Create Tile Map**. The editor makes `tiles.tileset.data.json` (the tileset, a data asset) and a new entity with a `TileMap2D` on it.
2. The **Paint** tool is active. Click a tile in the palette, then click and drag in the view to paint. Paint a floor and a few platforms. Drag over several tiles in the palette to paint a multi-tile stamp.
3. In **Layers**, tick the **solid** box on "Layer 1" (the third checkbox; its tooltip says "Collision layer"). Every painted tile on that layer now collides; the physics package merges them into a few boxes for you. Tick **Show collision** at the top of the panel to see them.
4. Optional: **Add** a second layer for decoration (bushes, flowers) and leave its Collision off.

Other tools: **Erase**, **Rect** (fill a rectangle), **Fill** (flood fill) and **Pick** (pick a tile from the map). The keys for Paint, Erase, Rect, Fill and Pick are B, E, U, G and I, and Esc goes back to selecting. Each stroke is one undo step. [Tile maps](tile-maps.md) is the full reference: every tool, layer setting and collision option.

Press **Ctrl+S** to save.

## 3. A player prefab

A prefab is just a scene file you place inside other scenes. There are two ways to make one: build it in a scene of its own (**File > New Scene...**), or build it right in your level and turn it into a prefab (**Save as Prefab...** in the Hierarchy's right-click menu). The player uses the first way; the coin, in the next section, the second.

### The player

1. **Save** the level first. Then choose **File > New Scene...**, type `player.prefab.json` and click **Create**. The editor writes the empty file and opens it; the world is now empty.
2. In the Hierarchy, click **+** (Create an entity). Select the new entity and set its name to `Player` at the top of the Inspector.
3. **Add Component** each of these, and set the fields shown:
   - `Transform2D`
   - `RectShape`: Size 10 × 16, any colour you like. (Or use a `Sprite` with the Platformer's `player.png`.)
   - `RigidBody2D`: Type `Dynamic`, `FixedRotation` on, so the player doesn't tip over.
   - `Collider2D`: Shape `Box`, Size 10 × 16, Friction 0, so the player doesn't stick to walls.
   - `PreviousTransform2D`: turns on interpolation, so movement looks smooth at any frame rate.
   - `Player`: the defaults are fine.
4. With the player selected, click the Hierarchy's boxed **+** (Create a child of the selected entity). On the child, **Add Component** `Camera2D` and set its `Zoom` to 3. A camera under the player follows it around.
5. **Save**.

## 4. Build the level

Open `main.scene.json` again (double-click it in Assets).

1. Drag `player.prefab.json` from Assets into the view, above the floor.

### A coin

Now make the coin in place, in the level:

1. Create an entity (**+** in the Hierarchy) named `Coin`, with:
   - `Transform2D`: put it over one of your platforms.
   - `CircleShape`: Radius 5, a gold colour.
   - `RigidBody2D`: Type `Static`.
   - `Collider2D`: Shape `Circle`, Radius 6, `IsTrigger` on. A trigger reports overlaps without blocking anything.
2. **Add Script > CoinPickup**.
3. Right-click `Coin` in the Hierarchy, choose **Save as Prefab...**, keep the suggested `coin.prefab.json` and click **Save**. The editor writes the prefab and swaps your coin for a linked instance of it, in the same spot. (Ctrl+Z undoes the swap; the file stays.)
4. Drag `coin.prefab.json` from Assets into the view a few more times, along your platforms.

Placed prefabs show a chain icon in the Hierarchy. They're **linked**: if you change `coin.prefab.json` later, every coin in every level follows. You can move a linked instance, but its content is read-only. To edit it, right-click and choose **Open Source Scene**. [Scenes and prefabs](scenes-and-prefabs.md) explains linking and **Make Local**.

Press **Play**. Run with A/D or the arrow keys, jump with Space or W, and collect the coins. Press **Stop** to put everything back.

### A door to a second level

First make level 2. The simplest way is to save a copy of level 1:

1. **Save** `main.scene.json`.
2. Choose **File > Save Scene As...**, type `level2.scene.json` and click **Save**. That writes a copy under the new name, and you're now editing the copy.
3. Repaint it a little so you can tell the levels apart, and **Save**.

Now add the door to level 1. Open `main.scene.json` and:

1. Create an entity named `Door` with `Transform2D`, a `RectShape` (16 × 24, any colour), `RigidBody2D` (Type `Static`) and `Collider2D` (Box, 16 × 24, `IsTrigger` on).
2. **Add Script > Door**, and set its `NextScene` to `level2.scene.json`.
3. Move it to the end of the level and **Save**.

Press Play and walk into the door: the screen fades out and level 2 fades in. Your coin count survives the switch, because `Score` is a resource, not part of the level.

## 5. Show the score in the game

The HUD is drawing, which is client-only, so it goes in `MyGame.Client/Program.cs`. Add this after the `var app = ...` statement:

```csharp
// The coin counter, drawn in screen space. The label is rebuilt only when the count changes.
var draw = app.Resources.Get<Yeti.Graphics.Draw>();
var score = app.Resources.Get<Score>();
var shown = -1;
var label = "";
app.AddSystem(Phase.RenderUI, new Yeti.Systems.ActionSystem(() =>
{
    if (score.Coins != shown)
    {
        shown = score.Coins;
        label = $"Coins: {shown}";
    }
    draw.Screen.Text(label, new System.Numerics.Vector2(16, 16), 24, Color.White);
}));
```

Click **Build & Run** (the gamepad) in YetiEditor's toolbar. It builds the client and starts the real game in its own window, on `main.scene.json` (the `startupScene` in `yeti.project.json`).

The HUD only shows in the game window. Inside the editor, Play runs your shared gameplay, but not the client's `Program.cs`.

## What you made

| Piece | Kind | Where |
|---|---|---|
| `Player` | component | `MyGame.Shared/Platformer.cs` |
| `PlayerMovementSystem` | system, `FixedUpdate` | `MyGame.Shared/Platformer.cs`, registered in `MyGamePlugin` |
| `Score` | resource | `MyGame.Shared/Platformer.cs` |
| `CoinPickup`, `Door` | scripts | `MyGame.Shared/Platformer.cs` |
| `tiles.tileset.data.json` | data asset (`TileSet`) | `assets/` |
| `player.prefab.json`, `coin.prefab.json` | prefabs | `assets/` |
| `main.scene.json`, `level2.scene.json` | levels | `assets/` |
| The coin counter | client system, `RenderUI` | `MyGame.Client/Program.cs` |

## Where to go next

- The Platformer sample (`samples/Platformer.*`) is this game grown up: coyote time and jump buffering, a menu, music and sounds, save/continue, and levels imported from Tiled. Its README walks through how it's put together.
- [ECS basics](ecs-basics.md) explains components, systems and queries properly.
- [Scripts and data assets](scripts-and-data-assets.md) covers coroutines, script fields and typed data files.
- [Tile maps](tile-maps.md) covers the tile tools, layers, per-tile solidity and animation, collision and Tiled import in depth.

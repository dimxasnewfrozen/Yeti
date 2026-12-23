# Pick up an item and show it in the HUD

**You'll have:** coins lying in the level, picked up by walking into them, and a counter in the corner of the screen.

## Without code

You need the player from [Without code](third-person-character.md#without-code) in the third-person guide.

1. Choose **Create > Pickup** and place the coin. Duplicate it (Ctrl+D) for more.
2. In its **Pickup** component, set the **Item** and **Count**, or **Heals** for a potion.
3. Press **Play** and walk into it.

The player's **Inventory** counts the items by name. A **Door** whose **Key** is the name of an item opens only for who carries it.

The counter on screen still takes a few lines of code. In a client system, read `Inventory.Count("coin")` when a `PickedUp` event arrives ([What they announce](../gameplay.md#what-they-announce)), and set a text as in [step 2](#2-the-counter).

## With your own code

The rest of this guide writes the inventory, the coin and the counter itself. You need [the third-person character](third-person-character.md#with-your-own-code) made with code.

## 1. The inventory and the pickup

The coin's behaviour is a **script**, so any item can use it with its own settings. Create `MyGame.Shared/Items.cs`:

```csharp
using Yeti;
using Yeti.Physics3D;
using Yeti.Scenes;
using Yeti.Scripting;

namespace MyGame;

/// <summary>What the player carries: item name to count. A resource, so it survives level changes.</summary>
public sealed class Inventory
{
    public Dictionary<string, int> Items { get; private set; } = [];
    public int Version { get; private set; } // grows on every change, so the HUD knows when to redraw

    public int Count(string item) => Items.GetValueOrDefault(item);

    public void Add(string item, int count = 1)
    {
        Items[item] = Count(item) + count;
        Version++;
    }

    public void Replace(Dictionary<string, int> items) // used when a save is loaded
    {
        Items = new Dictionary<string, int>(items);
        Version++;
    }
}

/// <summary>On a trigger collider: the player who touches it takes the item.</summary>
public sealed class Pickup : Script, IScriptHandler<TriggerEnter3D>
{
    public string Item = "coin"; // shown in the Inspector and saved with the prefab
    public int Count = 1;

    public void OnEvent(in TriggerEnter3D e)
    {
        if (!e.SelfIsTrigger || !e.Other.Has<Player>()) return;
        GetResource<Inventory>().Add(Item, Count);
        // A placed prefab is a link root with the content under it: remove the whole instance.
        var root = Entity.Parent;
        (root.IsAlive && root.Has<SceneLink>() ? root : Entity).DeleteTree();
    }
}

/// <summary>Add it in MyGamePlugin.Build.</summary>
public sealed class ItemsPlugin : IPlugin
{
    public void Build(App app) => app.Resources.GetOrInsert(() => new Inventory());
}
```

In `MyGamePlugin.Build`:

```csharp
app.AddPlugin<ItemsPlugin>();
```

## 2. The counter

Create `MyGame.Client/ItemHud.cs`:

```csharp
using System.Numerics;
using Yeti;
using Yeti.Scenes;
using Yeti.UI;

namespace MyGame;

/// <summary>The coin counter in the top-right corner. Add it in Program.cs.</summary>
public sealed class ItemHudPlugin : IPlugin
{
    public void Build(App app) => app.AddSystem(Phase.Update, new ItemHudSystem(app.Resources.Get<Inventory>()));
}

public sealed class ItemHudSystem(Inventory inventory) : GameSystem
{
    private Entity _label;
    private int _shown = -1;

    protected override void OnAttach()
    {
        var canvas = World.CreateEntity(new UiCanvas());
        canvas.AddTag<Persistent>(); // survives level changes
        var panel = World.CreateEntity(UiRect.TopRight(new Vector2(-16, 16), new Vector2(180, 44)), new UiPanel(new Color(0, 0, 0, 140)));
        _label = World.CreateEntity(UiRect.Stretch(), new UiText("", 26) { Color = Color.Gold });
        panel.AddChild(_label);
        canvas.AddChild(panel);
    }

    protected override void OnUpdate()
    {
        if (inventory.Version == _shown) return; // build the text only when it changed
        _shown = inventory.Version;
        _label.Get<UiText>().Text = $"Coins: {inventory.Count("coin")}";
    }
}
```

In `Program.cs`:

```csharp
.AddPlugin<ItemHudPlugin>()
```

## 3. The coin

Create `assets/coin.prefab.json`. A **trigger** collider reports who touches it and blocks nobody:

```json
{
  "version": 1,
  "entities": [
    {
      "id": 1,
      "parent": 0,
      "components": {
        "Yeti.Graphics.MeshRenderer": { "Mesh": "yeti:mesh/sphere?radius=0.3", "Material": { "Albedo": "#FFCB00FF", "Metallic": 1, "Roughness": 0.35 } },
        "Yeti.Name": { "Value": "Coin" },
        "Yeti.Physics3D.Collider3D": { "Shape": "Sphere", "Radius": 0.5, "IsTrigger": true },
        "Yeti.Physics3D.RigidBody3D": { "Type": "Static" },
        "Yeti.Transforms.Transform3D": { "Position": [0, 0.6, 0] },
        "yeti.scripts": { "Items": [{ "Type": "MyGame.Pickup" }] }
      }
    }
  ]
}
```

Press **Ctrl+R** and drag a few coins into the level. **Build & Run** and walk through them. In Play mode the coins are collected too, but the counter only shows in the game.

To make another item, copy the prefab, open it in the editor and change `Item` and `Count` on the Pickup script.

## Common mistakes

- **The coin stops the player.** `IsTrigger` is off.
- **Nothing happens.** The script's type name in the JSON must include your namespace. **Add Script > Pickup** in the editor gets it right.
- **`DeleteTree` on the entity alone** leaves an empty prefab instance in the level. Delete the link root, as above.
- **The text is rebuilt every frame.** Building a string each frame makes garbage. Compare a version or the last value first.

## Next

- Press a key instead of touching: [Interaction](../combat-and-interaction.md#interaction) finds the nearest thing the player faces.
- An icon beside the number: [rich text](../ui.md#rich-text). A bag with drag and drop: [slot grids](../ui.md#slot-grids-inventories-with-drag-and-drop).
- [Save and load progress](save-and-load.md), so the coins stay collected.
- Reference: [Scripts and data assets](../scripts-and-data-assets.md) and [Game UI](../ui.md).

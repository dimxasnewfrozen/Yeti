# Save and load progress

**You'll have:** F5 to save and F9 to load. A save brings back the level, the player's position and the items.

> [!TIP]
> Games made of [ready-made behaviours](../gameplay.md) are saved by one call, or a button: [Saved games](../menus.md#saved-games). This page writes a format of your own.

You need [the third-person character](third-person-character.md) and [the inventory](pick-up-items.md).

A save is a small object you write yourself, not a copy of the world. Loading starts the level fresh, then puts back what the object says. That keeps old saves working when you change the level.

## 1. What to save, and how to apply it

Create `MyGame.Shared/GameSaves.cs`:

```csharp
using System.Numerics;
using Yeti;
using Yeti.Persistence;
using Yeti.Scenes;
using Yeti.Transforms;

namespace MyGame;

/// <summary>What a save holds. Plain fields, written as JSON.</summary>
public sealed class SaveData
{
    public string Level = GameInfo.StartupScene;
    public float[] Position = [0, 0, 0];
    public Dictionary<string, int> Items = [];
}

/// <summary>Saves the running game, and loads it back. A resource.</summary>
public sealed class GameSaves(App app)
{
    public const string Slot = "autosave";

    /// <summary>A loaded save, waiting for its level to come in.</summary>
    public SaveData? Pending { get; set; }

    public bool Exists => app.Resources.Get<SaveGames>().Exists(Slot);

    public void Save()
    {
        foreach (var chunk in app.World.Query<Player>().Chunks)
        {
            if (chunk.Length == 0) continue;
            var at = chunk.Entities[0].WorldPosition();
            app.Resources.Get<SaveGames>().Save(Slot, new SaveData
            {
                Position = [at.X, at.Y, at.Z],
                Items = app.Resources.Get<Inventory>().Items,
            });
        }
    }

    /// <summary>Reloads the level; the save is applied once it is there. False when there is no readable save.</summary>
    public bool Load()
    {
        if (!app.Resources.Get<SaveGames>().TryLoad<SaveData>(Slot, out var data)) return false;
        app.Resources.Get<SceneManager>().Load(data.Level);
        Pending = data;
        return true;
    }
}

/// <summary>Applies a loaded save as soon as its level has switched in and the player exists.</summary>
public sealed class ApplySaveSystem(GameSaves saves) : QuerySystem<Player>
{
    private bool _levelIn;

    protected override void OnUpdate()
    {
        if (saves.Pending is not { } data) return;
        foreach (ref readonly var e in Resources.Get<SceneManager>().Events) _levelIn |= e.Kind == SceneEventKind.Loaded;
        if (!_levelIn || Query.Count == 0) return; // until the switch, the player here is the old level's
        foreach (var chunk in Query.Chunks)
            chunk.Entities[0].TeleportToWorld(new Vector3(data.Position[0], data.Position[1], data.Position[2]));
        Resources.Get<Inventory>().Replace(data.Items);
        (saves.Pending, _levelIn) = (null, false);
    }
}

/// <summary>Add it in MyGamePlugin.Build, after ItemsPlugin.</summary>
public sealed class SavesPlugin : IPlugin
{
    public void Build(App app)
    {
        var saves = app.Resources.GetOrInsert(() => new GameSaves(app));
        app.AddSystem(Phase.PreUpdate, new ApplySaveSystem(saves));
    }
}
```

In `MyGamePlugin.Build`, after `ItemsPlugin`:

```csharp
app.AddPlugin<SavesPlugin>();
```

## 2. The keys

Create `MyGame.Client/SaveKeys.cs`:

```csharp
using Yeti;
using Yeti.Input;

namespace MyGame;

/// <summary>F5 saves, F9 loads. Add it in Program.cs.</summary>
public sealed class SaveKeysPlugin : IPlugin
{
    public void Build(App app)
    {
        var actions = app.Resources.Get<InputActions>();
        var save = actions.Button("save").Bind(Key.F5);
        var load = actions.Button("load").Bind(Key.F9);
        var saves = app.Resources.Get<GameSaves>();
        app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
        {
            if (save.WasPressed) saves.Save();
            if (load.WasPressed) saves.Load();
        }));
    }
}
```

In `Program.cs`:

```csharp
.AddPlugin<SaveKeysPlugin>()
```

**Build & Run**, collect a coin, press F5, walk away, and press F9.

The file is `saves/autosave.json` in the game's data folder: `%APPDATA%\MyGame` on Windows, `~/.config/MyGame` on Linux. The folder's name comes from `AppConfig.Name`. It's plain JSON, so you can read it.

## 3. A Continue button

With [the main menu](menus.md), add a button and call `Load` when it's clicked: `Resources.Get<GameSaves>().Load()`. Show it only when `GameSaves.Exists` is true.

## 4. When you change the save

Adding a field is safe: old saves load with its default. For a bigger change, raise `SaveGames.Version` and set `SaveGames.Migrate`, which gets the old JSON and returns it in the new shape.

## Common mistakes

- **The position is ignored.** The level loads in the background. Applying the save right after `Load` changes the old level's player. Wait for the `Loaded` event, as `ApplySaveSystem` does.
- **Collected coins are back in the level.** They are part of the scene. Save the names of the placed instances you removed, and delete those after loading. Forest's `Saves.cs` does this for defeated enemies.
- **Fields come back empty.** Only public fields and properties are written.
- **Saving every frame.** A save writes a file. Save at checkpoints or on a key.

## Next

- Settings (volume, resolution, keys) have a system of their own: [Settings and rebinding](../settings-and-rebinding.md).
- Cloud saves: [Steam](../steam.md#cloud-saves). Tests that never touch the disk: [Testing your game](../testing.md#scenes-assets-and-saves).
- API: [SaveGames](xref:Yeti.Persistence.SaveGames).

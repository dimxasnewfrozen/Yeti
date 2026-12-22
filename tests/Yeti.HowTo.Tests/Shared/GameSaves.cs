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

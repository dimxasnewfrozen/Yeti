using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Atmosphere;
using Yeti.Dialogue;
using Yeti.Persistence;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Forest;

/// <summary>What a save holds: plain JSON through <see cref="SaveGames"/> (D-038). The quest's flags are the dialogue variables.</summary>
public sealed class ForestSaveData
{
    /// <summary>The player's position (x, y, z) and facing (yaw, radians).</summary>
    public float[] Player { get; set; } = [0, 0, 0, 0];

    /// <summary>The player's health.</summary>
    public float Health { get; set; }

    /// <summary>The time of day, hours.</summary>
    public float Hours { get; set; }

    /// <summary>The defeated enemies, by their names in the level.</summary>
    public List<string> Defeated { get; set; } = [];

    /// <summary>The player's items.</summary>
    public List<string> Inventory { get; set; } = [];

    /// <summary>The dialogue variables: the quest's flags (and anything else a conversation set).</summary>
    public DialogueSaveData? Dialogue { get; set; }
}

/// <summary>
/// Save and continue. <see cref="Save"/> writes the slot at once. <see cref="Load"/> asks for the level to be
/// reloaded and the save applied on the next fixed step (<see cref="SaveLoadSystem"/>): the level comes back fresh
/// (every enemy standing, the gear in place), then the save removes what was defeated or picked up and puts the player,
/// the clock, the items and the quest flags back.
/// </summary>
public static class ForestSaves
{
    /// <summary>The slot the game uses (the smoke flow uses its own).</summary>
    public const string Slot = "forest";

    /// <summary>Captures the game into <paramref name="slot"/>; false (logged) if there's no player yet or the write failed.</summary>
    public static bool Save(App app, string slot = Slot)
    {
        var game = app.Resources.Get<ForestGame>();
        if (!game.Player.IsAlive) return false;
        var at = game.Player.WorldPosition(); // the player stays inside its linked instance: save world values
        var data = new ForestSaveData
        {
            Player = [at.X, at.Y, at.Z, Placement.WorldYaw(game.Player)],
            Health = game.Player.Get<Health>().Current,
            Inventory = [.. game.Inventory],
            Dialogue = app.Resources.Get<DialogueRunner>().Variables.Capture(),
        };
        foreach (var chunk in app.World.Query<TimeOfDay>().Chunks)
            if (chunk.Length > 0) data.Hours = chunk.Span1[0].Hours;
        foreach (var chunk in app.World.Query<Enemy>().WithTag<Defeated>().Chunks)
            for (var i = 0; i < chunk.Length; i++)
                if (Placement.InstanceName(chunk.Entities[i]) is { } name) data.Defeated.Add(name);
        try
        {
            app.Resources.Get<SaveGames>().Save(slot, data);
            app.Log.LogInformation("Forest: saved to {Slot} ({Defeated} defeated, {Items} items, quest stage {Stage})", slot, data.Defeated.Count,
                data.Inventory.Count, Quest.Stage(app.Resources.Get<DialogueRunner>().Variables));
            return true;
        }
        catch (IOException e)
        {
            app.Log.LogWarning("Forest: couldn't save ({Message})", e.Message);
            return false;
        }
    }

    /// <summary>Reads <paramref name="slot"/> and reloads the level with it on the next fixed step; false if there's no readable save.</summary>
    public static bool Load(App app, string slot = Slot)
    {
        if (!app.Resources.Get<SaveGames>().TryLoad<ForestSaveData>(slot, out var data)) return false;
        app.Resources.Get<ForestGame>().PendingLoad = data;
        return true;
    }

    /// <summary>Whether <paramref name="slot"/> has a save.</summary>
    public static bool Exists(App app, string slot = Slot) => app.Resources.Get<SaveGames>().Exists(slot);
}

/// <summary>
/// Applies a pending load at the start of a fixed step: deletes the level's entities, spawns the level again, lets
/// <see cref="WorldSetupSystem"/> find the characters, then applies the save. The navmesh is kept
/// (the level's static geometry is the same).
/// </summary>
/// <remarks>
/// The save goes on top only once every linked instance in the level has its content (<see cref="Scenes.LinksReady(ReadOnlySpan{Entity})"/>):
/// a prefab whose source is still loading spawns its characters on a later frame, and "delete the defeated" must see them.
/// </remarks>
public sealed class SaveLoadSystem(ForestGame game) : GameSystem
{
    private readonly List<Entity> _doomed = [];
    private ForestSaveData? _applying; // the level is respawned; the save waits for its linked instances

    /// <inheritdoc />
    protected override void OnUpdate()
    {
        if (_applying is { } waiting)
        {
            if (!Resources.Get<Scenes>().LinksReady(CollectionsMarshal.AsSpan(game.LevelRoots))) return;
            _applying = null;
            Apply(waiting);
            return;
        }
        if (game.PendingLoad is not { } data || !game.Scene.IsValid) return;
        game.PendingLoad = null;
        var scenes = Resources.Get<Scenes>();
        var runner = Resources.Get<DialogueRunner>();
        runner.StopAll();
        game.Talk = null;

        // The level: what was spawned from the scene (the characters are inside it).
        _doomed.Clear();
        foreach (var root in game.LevelRoots) if (root.IsAlive) _doomed.Add(root);
        foreach (var e in _doomed) if (e.IsAlive) e.DeleteTree();
        game.Player = game.Npc = game.Gear = default;
        var roots = new Entity[scenes.Get(game.Scene).RootCount];
        scenes.SpawnAll(game.Scene, World, roots);
        game.LevelRoots.Clear();
        game.LevelRoots.AddRange(roots);
        game.Generation++;
        if (!scenes.LinksReady(roots))
        {
            _applying = data; // a linked prefab is still loading: apply the save once it has spawned
            return;
        }
        Apply(data);
    }

    /// <summary>The save on top of the fresh level: the player, the clock, the defeated enemies, the items and the quest.</summary>
    private void Apply(ForestSaveData data)
    {
        var runner = Resources.Get<DialogueRunner>();
        WorldSetupSystem.Prepare(World, game);
        var p = data.Player;
        if (game.Player.IsAlive && p.Length >= 4)
        {
            Placement.TeleportTo(game.Player, new Vector3(p[0], p[1], p[2]), p[3]);
            game.Player.Get<Health>().Current = data.Health > 0 ? data.Health : game.Player.Get<Health>().Max;
        }
        foreach (var chunk in World.Query<TimeOfDay>().Chunks)
            foreach (ref var t in chunk.Span1) t.Hours = data.Hours;
        _doomed.Clear();
        foreach (var chunk in World.Query<Enemy>().Chunks)
            for (var i = 0; i < chunk.Length; i++)
                if (Placement.InstanceName(chunk.Entities[i]) is { } name && data.Defeated.Contains(name)) _doomed.Add(Placement.InstanceRoot(chunk.Entities[i]));
        foreach (var e in _doomed) e.DeleteTree();
        game.Inventory.Clear();
        game.Inventory.AddRange(data.Inventory);
        game.InventoryVersion++;
        if (data.Dialogue != null) runner.Variables.Restore(data.Dialogue);
        else runner.Variables.Clear();
        if (Quest.Stage(runner.Variables) >= 2 && game.Gear.IsAlive)
        {
            var root = game.Gear.Parent;
            (root.IsAlive && root.Has<SceneLink>() ? root : game.Gear).DeleteTree();
            game.Gear = default;
        }
        App.Log.LogInformation("Forest: loaded a save ({Defeated} defeated, {Items} items, quest stage {Stage}, {Hours:0.0} h)", data.Defeated.Count,
            data.Inventory.Count, Quest.Stage(runner.Variables), data.Hours);
    }
}

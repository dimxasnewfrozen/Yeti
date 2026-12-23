using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Yeti.Atmosphere;
using Yeti.Persistence;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Gameplay;

/// <summary>What a save says about one object of the level. What isn't there is as the level has it.</summary>
public sealed class SavedObject
{
    /// <summary>Its name, for whoever reads the file.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string? Name { get; set; }

    /// <summary>Whether it is gone: defeated, or taken.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Gone { get; set; }

    /// <summary>Where a character is, in the world.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public float[]? Position { get; set; }

    /// <summary>The direction a character faces.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public float[]? Facing { get; set; }

    /// <summary>Its health.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public float? Health { get; set; }

    /// <summary>What it carries.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Dictionary<string, int>? Items { get; set; }

    /// <summary>The checkpoint it comes back at.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string? Checkpoint { get; set; }

    /// <summary>Whether a door is open.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool? Open { get; set; }

    /// <summary>Whether a door's key was used up.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool? Unlocked { get; set; }

    /// <summary>The hour of a time of day.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public float? Hours { get; set; }
}

/// <summary>A saved game, as <see cref="GameSaves"/> writes it.</summary>
public sealed class SavedGame
{
    /// <summary>The scene it is in.</summary>
    public string Level { get; set; } = "";

    /// <summary>What changed in the level, by the objects' numbers in the scene file.</summary>
    public Dictionary<string, SavedObject> Objects { get; set; } = [];

    /// <summary>What packages and the game's code added (<see cref="GameSaves.AddPart"/>), by name.</summary>
    public Dictionary<string, JsonElement> Parts { get; set; } = [];
}

/// <summary>Which objects a <see cref="GameSaves"/> saves. Replace it with a subclass in the resources.</summary>
public class SaveRules
{
    /// <summary>Whether a save says anything about <paramref name="entity"/>. By default yes. Without it, the object is as the level has it after loading.</summary>
    public virtual bool Saves(Entity entity) => true;
}

/// <summary>
/// Saves the running game and brings it back: where characters are, their health and what they carry, who was defeated, what was
/// taken, which doors are open, the time of day, and the variables of conversations. A resource; menus use it, and scripts can.
/// </summary>
/// <remarks>
/// <para><b>Loading starts the level fresh</b> and puts back what the save says. So a level you changed since still loads: what
/// is new in it is there, and what you removed is left out. Objects are known by their numbers in the scene file, so a copy
/// or a new name doesn't confuse it.</para>
/// <para><b>Not saved:</b> objects made while playing (a spawner's), projectiles, moving platforms, and pickups that come back.
/// The content of a scene that was added to the level isn't either.</para>
/// <para><b>Your own values:</b> the easiest place is a variable of your conversations. Anything else is a part:
/// <see cref="AddPart"/>.</para>
/// </remarks>
public sealed class GameSaves
{
    /// <summary>The slot used when none is given.</summary>
    public const string DefaultSlot = "game";

    private sealed record Part(Func<object?> Capture, Type Type, Action<object?> Restore);

    private readonly App _app;
    private readonly Dictionary<string, Entity> _objects = new(StringComparer.Ordinal); // of the level, by key
    private readonly Dictionary<string, string?> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Part> _parts = new(StringComparer.Ordinal);
    private readonly List<(Entity Entity, string Checkpoint)> _checkpoints = [];
    private SavedGame? _pending;
    private int _loading; // the scene instance that is on its way

    private GameSaves(App app) => _app = app;

    /// <summary>Adds the resource and its systems.</summary>
    internal static void Install(App app)
    {
        if (!app.Resources.Contains<SaveGames>() || !app.Resources.Contains<SceneManager>()) return; // an app without them can't
        app.Resources.GetOrInsert(static () => new SaveRules());
        var saves = app.Resources.Insert(new GameSaves(app));
        app.AddSystem(Phase.PreUpdate, new ApplySystem(saves), SystemOrder.Engine);
        app.AddSystem(Phase.FixedUpdate, new LevelObjectsSystem(saves), GameplayOrder.Setup + 20); // after new health got its state
    }

    /// <summary>Raised after a save was written, with its slot.</summary>
    public event Action<string>? Saved;

    /// <summary>Raised once a loaded save is in place: the level is there, as it was.</summary>
    public event Action<string>? Loaded;

    /// <summary>Whether a level is being loaded for <see cref="Load"/> or <see cref="Start"/>.</summary>
    public bool IsLoading => _loading != 0;

    private string _slot = DefaultSlot;

    /// <summary>
    /// Saves something of your own with every game, and brings it back.
    /// </summary>
    /// <param name="name">Its name in the file.</param>
    /// <param name="capture">Returns what to save: an object with public fields or properties, written as JSON.</param>
    /// <param name="restore">Gets it back when a save is loaded, or null when the save doesn't have it or a new game starts.</param>
    public void AddPart<T>(string name, Func<T?> capture, Action<T?> restore) where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(restore);
        _parts[name] = new Part(capture, typeof(T), o => restore((T?)o));
    }

    /// <summary>Whether there is a save in <paramref name="slot"/>.</summary>
    public bool Exists(string slot = DefaultSlot) => _app.Resources.Get<SaveGames>().Exists(slot);

    /// <summary>Whether the game can be saved now: not without a level, while one loads, or while a player is down.</summary>
    public bool CanSave
    {
        get
        {
            if (IsLoading || _objects.Count == 0) return false;
            foreach (var chunk in _app.World.Query<PlayerControl>().WithTag<Dead>().Chunks)
                if (chunk.Length > 0) return false;
            return true;
        }
    }

    /// <summary>Saves the game to <paramref name="slot"/>, over what is there. False, saying why in the log, when it can't.</summary>
    public bool Save(string slot = DefaultSlot)
    {
        if (!CanSave || _app.Resources.Get<SceneManager>().ActivePath is not { Length: > 0 } level)
        {
            _app.Log.LogWarning("The game can't be saved now: there is no level, one is loading, or the player is down.");
            return false;
        }
        var game = new SavedGame { Level = level };
        var rules = _app.Resources.Get<SaveRules>();
        foreach (var (key, entity) in _objects)
            if (Describe(entity, rules) is { } saved)
            {
                saved.Name = _names[key];
                game.Objects[key] = saved;
            }
        var files = _app.Resources.Get<SaveGames>();
        foreach (var (name, part) in _parts)
            if (part.Capture() is { } value) game.Parts[name] = JsonSerializer.SerializeToElement(value, part.Type, files.JsonOptions);
        try
        {
            files.Save(slot, game);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _app.Log.LogError("The game couldn't be saved: {Problem}", e.Message);
            return false;
        }
        Saved?.Invoke(slot);
        return true;
    }

    /// <summary>Loads the game in <paramref name="slot"/>: its level comes back fresh, then what the save says. False when there is none that can be read.</summary>
    /// <param name="slot">The slot.</param>
    /// <param name="transition">A fade, or null for none.</param>
    public bool Load(string slot = DefaultSlot, SceneTransition? transition = null)
    {
        if (!Exists(slot) || !_app.Resources.Get<SaveGames>().TryLoad<SavedGame>(slot, out var game) || string.IsNullOrEmpty(game.Level)) return false;
        _slot = slot;
        Go(game.Level, game, transition);
        return true;
    }

    /// <summary>Starts a new game in a level: it comes in fresh, and everything a save would bring back is forgotten. Saves stay.</summary>
    /// <param name="level">The scene, or null for the one the game is in.</param>
    /// <param name="transition">A fade, or null for none.</param>
    public void Start(string? level = null, SceneTransition? transition = null) =>
        Go(string.IsNullOrEmpty(level) ? _app.Resources.Get<SceneManager>().ActivePath ?? throw new InvalidOperationException("There is no level to start: name one.") : level, null, transition);

    private void Go(string level, SavedGame? game, SceneTransition? transition)
    {
        _pending = game;
        _loading = _app.Resources.Get<SceneManager>().Load(level, SceneLoadMode.Single, transition).Id;
    }

    // ---------------------------------------------------------------- the level's objects

    /// <summary>What a save calls an object: its number in the scene file, or for a part of a linked prefab the instance's and the names down to it. Null for one made while playing.</summary>
    private static string? KeyOf(Entity entity, SceneManager scenes)
    {
        if (!entity.HasTag<SceneLinkContent>()) return scenes.IdOf(entity) is > 0 and var id ? id.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        var path = "";
        var e = entity;
        for (; e.IsAlive && e.HasTag<SceneLinkContent>(); e = e.Parent)
        {
            var place = 0;
            foreach (var child in e.Parent.Children)
            {
                if (child == e) break;
                place++;
            }
            path = $"/{place}{path}";
        }
        return e.IsAlive && KeyOf(e, scenes) is { } root ? root + path : null;
    }

    /// <summary>Takes note of an object, unless it was made while playing.</summary>
    internal void Note(Entity entity)
    {
        if (KeyOf(entity, _app.Resources.Get<SceneManager>()) is not { } key) return;
        _objects[key] = entity;
        _names[key] = Placed.RootOf(entity).TryGet<Name>(out var name) ? name.Value : null;
    }

    private SavedObject? Describe(Entity entity, SaveRules rules)
    {
        if (!entity.IsAlive) return new SavedObject { Gone = true };
        if (!rules.Saves(entity)) return null;
        var saved = new SavedObject();
        var any = false;
        var down = entity.HasTag<Dead>();
        if (entity.TryGet<Health>(out var health))
        {
            if (down && health.AfterDeath != AfterDeath.Respawn) return new SavedObject { Gone = true };
            if (!down) saved.Health = health.Current;
            any = !down;
            if (entity.TryGet<HealthState>(out var state) && state.Checkpoint.IsAlive)
                foreach (var (key, point) in _objects)
                    if (point == state.Checkpoint) saved.Checkpoint = key;
        }
        if (!down && entity.Has<CharacterSpeed>() && entity.Has<CharacterInput>())
        {
            var (at, facing) = (entity.WorldPosition(), Facing.Of(entity));
            (saved.Position, saved.Facing, any) = ([at.X, at.Y, at.Z], [facing.X, facing.Y, facing.Z], true);
        }
        if (entity.TryGet<Inventory>(out var bag))
        {
            saved.Items = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var stack in bag.Items ?? [])
                if (stack.Item != null) saved.Items[stack.Item] = stack.Count;
            any = true;
        }
        if (entity.TryGet<DoorState>(out var door)) (saved.Open, saved.Unlocked, any) = (door.WantOpen, door.Unlocked, true);
        if (entity.TryGet<TimeOfDay>(out var time)) (saved.Hours, any) = (time.Hours, true);
        return any ? saved : null;
    }

    // ---------------------------------------------------------------- putting it back

    /// <summary>Once the level is in: forgets the old one's objects, and puts back what the save says.</summary>
    internal void Update()
    {
        var scenes = _app.Resources.Get<SceneManager>();
        foreach (ref readonly var e in scenes.Events)
        {
            if (e.Kind == SceneEventKind.Failed && e.Instance.Id == _loading) (_loading, _pending) = (0, null);
            if (e.Kind != SceneEventKind.Loaded || e.Instance != scenes.Active) continue;
            _objects.Clear();
            _names.Clear();
            _checkpoints.Clear();
            _noted = false;
        }
        if (_loading == 0 || scenes.Active.Id != _loading || !LinksReady(scenes)) return;
        _loading = 0;
        var game = _pending;
        _pending = null;
        var options = _app.Resources.Get<SaveGames>().JsonOptions;
        foreach (var (name, part) in _parts)
            part.Restore(game != null && game.Parts.TryGetValue(name, out var json) ? json.Deserialize(part.Type, options) : null);
        if (game == null) return;
        NoteAll();
        foreach (var (key, saved) in game.Objects)
            if (_objects.TryGetValue(key, out var entity) && entity.IsAlive) Apply(entity, saved);
        Loaded?.Invoke(_slot);
    }

    private readonly List<Entity> _roots = [];

    private bool LinksReady(SceneManager scenes)
    {
        _roots.Clear();
        foreach (var chunk in _app.World.Query<SceneMember>().Chunks)
            for (var i = 0; i < chunk.Length; i++)
                if (chunk.Span1[i].Instance == scenes.Active.Id) _roots.Add(chunk.Entities[i]);
        return _app.Resources.Get<Scenes.Scenes>().LinksReady(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_roots));
    }

    private void Apply(Entity entity, SavedObject saved)
    {
        if (saved.Gone)
        {
            Placed.RootOf(entity).DeleteTree();
            return;
        }
        if (saved.Position is { Length: 3 } at)
        {
            entity.TeleportToWorld(new Vector3(at[0], at[1], at[2]));
            if (saved.Facing is { Length: 3 } facing) Facing.Turn(entity, new Vector3(facing[0], facing[1], facing[2]));
        }
        if (saved.Health is > 0f and var health && entity.Has<Health>()) entity.Get<Health>().Current = MathF.Min(health, entity.Get<Health>().Max);
        if (saved.Items is { } items && entity.Has<Inventory>())
        {
            ref var bag = ref entity.Get<Inventory>();
            bag.Items = null;
            foreach (var (item, count) in items)
                if (count > 0 && item.Length > 0) bag.Add(item, count);
        }
        if (saved.Open is { } open && entity.TryGet<Door>(out var door) && !entity.Has<DoorState>())
            entity.Add(DoorState.For(entity) with { WantOpen = open, IsOpen = open, Openness = open ? 1f : 0f, Unlocked = saved.Unlocked ?? false, Left = door.StaysOpen });
        if (saved.Hours is { } hours && entity.Has<TimeOfDay>()) entity.Get<TimeOfDay>().Hours = hours;
        if (saved.Checkpoint is { } point) _checkpoints.Add((entity, point));
    }

    /// <summary>The checkpoints of a loaded save, once the characters have their state.</summary>
    internal void Checkpoints()
    {
        if (_checkpoints.Count == 0) return;
        foreach (var (entity, key) in _checkpoints)
            if (entity.IsAlive && entity.Has<HealthState>() && _objects.TryGetValue(key, out var point) && point.IsAlive) entity.Get<HealthState>().Checkpoint = point;
        _checkpoints.Clear();
    }

    /// <summary>Takes note of everything in the world a save says something about.</summary>
    private void NoteAll()
    {
        _noted = true;
        Note<Health>();
        Note<Inventory>();
        Note<Pickup>();
        Note<Door>();
        Note<TimeOfDay>();
        Note<RespawnPoint>();
        Note<PlayerControl>();

        void Note<T>() where T : struct, IComponent
        {
            foreach (var chunk in _app.World.Query<T>().Chunks)
                foreach (var entity in chunk.Entities) this.Note(entity);
        }
    }

    private sealed class ApplySystem(GameSaves saves) : GameSystem
    {
        protected override void OnUpdate() => saves.Update();
    }

    /// <summary>
    /// Takes note of the level's objects in its first step, before any is gone. In the editor every Play does so again: the objects
    /// noted before are the ones Stop deleted.
    /// </summary>
    private sealed class LevelObjectsSystem(GameSaves saves) : GameSystem
    {
        protected override void OnUpdate()
        {
            if (!saves.Knows()) saves.NoteAll();
            saves.Checkpoints();
        }
    }

    private bool _noted; // the level's objects, or that it has none a save can name

    private bool Knows()
    {
        if (!_noted) return false;
        if (_objects.Count == 0) return true;
        foreach (var entity in _objects.Values)
            if (entity.IsAlive) return true;
        _objects.Clear();
        _names.Clear();
        return _noted = false;
    }
}

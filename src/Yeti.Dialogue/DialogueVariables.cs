using Yeti.Persistence;

namespace Yeti.Dialogue;

/// <summary>
/// The saved form of <see cref="DialogueVariables"/>: global and per-actor variables as plain JSON (System.Text.Json,
/// so it goes into a <see cref="SaveGames"/> slot as it is, or as a field of the game's own save object).
/// </summary>
/// <remarks><code>{ "Version": 1, "Globals": { "robot_quest": true }, "Actors": { "robot": { "trust": 2 } } }</code></remarks>
public sealed class DialogueSaveData
{
    /// <summary>The format version (1).</summary>
    public int Version = 1;

    /// <summary>Global variables by name.</summary>
    public Dictionary<string, DialogueValue> Globals = new(StringComparer.Ordinal);

    /// <summary>Actor variables by actor id, then name.</summary>
    public Dictionary<string, Dictionary<string, DialogueValue>> Actors = new(StringComparer.Ordinal);
}

/// <summary>
/// Dialogue variables that outlive a conversation: global ones (quest-like flags: <c>global.name</c>) and per-actor ones
/// (<c>speaker.name</c>, <c>role.name</c>). A headless resource added by <see cref="DialoguePlugin"/>; game code reads and
/// writes it too. Conversation-local variables live in their <see cref="DialogueSession"/>.
/// </summary>
/// <remarks>
/// <para><b>Saving:</b> <see cref="Capture"/> gives a <see cref="DialogueSaveData"/> and <see cref="Restore"/> puts one
/// back, so the flags can be a field of the game's own save object; <see cref="Save"/> and <see cref="Load"/> use a
/// <see cref="SaveGames"/> slot of their own. Quests themselves are game code; their flags can live here.</para>
/// <para>Setting a variable to <see cref="DialogueValue.None"/> removes it. Reads and writes allocate nothing (a new
/// actor's first variable adds its table).</para>
/// </remarks>
public sealed class DialogueVariables
{
    private readonly Dictionary<string, DialogueValue> _globals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, DialogueValue>> _actors = new(StringComparer.Ordinal);

    /// <summary>Grows by one on every change (set, remove, clear, restore); UIs and tools compare it to refresh.</summary>
    public int Version { get; private set; }

    /// <summary>The global variables (for tools and debugging).</summary>
    public IReadOnlyDictionary<string, DialogueValue> Globals => _globals;

    /// <summary>The actors that have variables.</summary>
    public IEnumerable<string> Actors => _actors.Keys;

    /// <summary>A global variable, if set.</summary>
    public bool TryGetGlobal(string name, out DialogueValue value) => _globals.TryGetValue(name, out value);

    /// <summary>A global variable, or none.</summary>
    public DialogueValue GetGlobal(string name) => _globals.TryGetValue(name, out var v) ? v : DialogueValue.None;

    /// <summary>Sets a global variable (none removes it).</summary>
    public void SetGlobal(string name, DialogueValue value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (value.IsNone)
        {
            if (_globals.Remove(name)) Version++;
            return;
        }
        if (_globals.TryGetValue(name, out var old) && old.Type == value.Type && old.Equals(value)) return;
        _globals[name] = value;
        Version++;
    }

    /// <summary>An actor's variable, if set.</summary>
    public bool TryGetActor(string actor, string name, out DialogueValue value)
    {
        value = DialogueValue.None;
        return _actors.TryGetValue(actor, out var vars) && vars.TryGetValue(name, out value);
    }

    /// <summary>An actor's variable, or none.</summary>
    public DialogueValue GetActor(string actor, string name) => TryGetActor(actor, name, out var v) ? v : DialogueValue.None;

    /// <summary>Sets an actor's variable (none removes it).</summary>
    public void SetActor(string actor, string name, DialogueValue value)
    {
        ArgumentException.ThrowIfNullOrEmpty(actor);
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (value.IsNone)
        {
            if (_actors.TryGetValue(actor, out var existing) && existing.Remove(name)) Version++;
            return;
        }
        if (!_actors.TryGetValue(actor, out var vars)) _actors[actor] = vars = new Dictionary<string, DialogueValue>(StringComparer.Ordinal);
        if (vars.TryGetValue(name, out var old) && old.Type == value.Type && old.Equals(value)) return;
        vars[name] = value;
        Version++;
    }

    /// <summary>An actor's variables (empty if it has none).</summary>
    public IReadOnlyDictionary<string, DialogueValue> GetActorVariables(string actor) =>
        _actors.TryGetValue(actor, out var vars) ? vars : Empty;

    private static readonly Dictionary<string, DialogueValue> Empty = new();

    /// <summary>Removes every variable of <paramref name="actor"/>.</summary>
    public bool ClearActor(string actor)
    {
        if (!_actors.Remove(actor)) return false;
        Version++;
        return true;
    }

    /// <summary>Removes every global and actor variable.</summary>
    public void Clear()
    {
        _globals.Clear();
        _actors.Clear();
        Version++;
    }

    /// <summary>A copy of every global and actor variable, names in ordinal order (same state, same JSON).</summary>
    public DialogueSaveData Capture()
    {
        var data = new DialogueSaveData();
        foreach (var key in _globals.Keys.Order(StringComparer.Ordinal)) data.Globals[key] = _globals[key];
        foreach (var actor in _actors.Keys.Order(StringComparer.Ordinal))
        {
            var vars = _actors[actor];
            if (vars.Count == 0) continue;
            var copy = new Dictionary<string, DialogueValue>(StringComparer.Ordinal);
            foreach (var key in vars.Keys.Order(StringComparer.Ordinal)) copy[key] = vars[key];
            data.Actors[actor] = copy;
        }
        return data;
    }

    /// <summary>Replaces every global and actor variable with <paramref name="data"/>'s (none values are skipped).</summary>
    /// <exception cref="NotSupportedException">The data is from a newer format version.</exception>
    public void Restore(DialogueSaveData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Version > 1) throw new NotSupportedException($"Dialogue save data version {data.Version} is newer than this engine reads (1).");
        _globals.Clear();
        _actors.Clear();
        if (data.Globals != null)
            foreach (var (k, v) in data.Globals)
                if (!string.IsNullOrEmpty(k) && !v.IsNone) _globals[k] = v;
        if (data.Actors != null)
            foreach (var (actor, vars) in data.Actors)
            {
                if (string.IsNullOrEmpty(actor) || vars == null) continue;
                var copy = new Dictionary<string, DialogueValue>(StringComparer.Ordinal);
                foreach (var (k, v) in vars)
                    if (!string.IsNullOrEmpty(k) && !v.IsNone) copy[k] = v;
                if (copy.Count > 0) _actors[actor] = copy;
            }
        Version++;
    }

    /// <summary>Saves <see cref="Capture"/> to its own <paramref name="saves"/> slot.</summary>
    /// <exception cref="ArgumentException">The slot name is invalid.</exception>
    /// <exception cref="IOException">The save couldn't be written.</exception>
    public void Save(SaveGames saves, string slot)
    {
        ArgumentNullException.ThrowIfNull(saves);
        saves.Save(slot, Capture());
    }

    /// <summary>Loads a slot written by <see cref="Save"/> and <see cref="Restore"/>s it; false (variables unchanged) if the slot is missing or unreadable.</summary>
    /// <exception cref="ArgumentException">The slot name is invalid.</exception>
    public bool Load(SaveGames saves, string slot)
    {
        ArgumentNullException.ThrowIfNull(saves);
        if (!saves.TryLoad<DialogueSaveData>(slot, out var data)) return false;
        Restore(data);
        return true;
    }
}

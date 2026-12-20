using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Persistence;

namespace Yeti.Input;

/// <summary>
/// A player's rebinds, saved as the differences from the game's defaults: only the bindings the player changed are
/// written, so a game that ships a new default reaches every action the player never touched. The file format is
/// <c>{ "version": 1, "actions": { "jump": [ { "index": 0, "controls": ["Keyboard:Space"] } ] } }</c>, with controls
/// written as <see cref="InputControl.ToString"/> (<c>Device:Name</c>). Headless.
/// </summary>
/// <remarks>
/// Per binding index: a changed binding lists all its controls (and its <c>kind</c> or <c>pad</c> when those changed);
/// a binding the player added past the defaults has its <c>kind</c>; <c>"removed": true</c> at an index drops it and
/// every binding after it. Game sources (<see cref="InputBindingKind.Source"/>) are never written.
/// </remarks>
public sealed class InputBindingOverrides
{
    /// <summary>The format version, 1.</summary>
    public const int CurrentVersion = 1;

    /// <summary>The format version of this file.</summary>
    [JsonPropertyName("version")]
    public int Version = CurrentVersion;

    /// <summary>The changes, by action name.</summary>
    [JsonPropertyName("actions")]
    public Dictionary<string, List<InputBindingOverride>> Actions = new();

    /// <summary>The differences between every action's bindings and its defaults.</summary>
    public static InputBindingOverrides Capture(InputActions actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        var result = new InputBindingOverrides();
        foreach (var action in actions.All)
        {
            if (action.IsDefault) continue;
            var current = action.Bindings;
            var defaults = action.DefaultBindings;
            List<InputBindingOverride> changes = [];
            for (var i = 0; i < current.Count; i++)
            {
                var b = current[i];
                if (b.Kind == InputBindingKind.Source) continue;
                if (i < defaults.Count)
                {
                    var d = defaults[i];
                    if (b == d) continue;
                    changes.Add(new InputBindingOverride
                    {
                        Index = i,
                        Kind = b.Kind != d.Kind ? b.Kind : null,
                        Pad = b.Pad != d.Pad ? b.Pad : null,
                        Controls = Controls(b),
                    });
                }
                else changes.Add(new InputBindingOverride { Index = i, Kind = b.Kind, Pad = b.Pad != -1 ? b.Pad : null, Controls = Controls(b) });
            }
            if (current.Count < defaults.Count) changes.Add(new InputBindingOverride { Index = current.Count, Removed = true });
            if (changes.Count > 0) result.Actions[action.Name] = changes;
        }
        return result;
    }

    /// <summary>
    /// Returns every action to its defaults, then applies these changes. Unknown actions, controls that don't parse and
    /// bindings that don't fit their action are skipped with a warning. Returns how many bindings changed.
    /// </summary>
    public int ApplyTo(InputActions actions, ILogger? log = null) => ApplyTo(actions, log, unknown: null);

    /// <summary>
    /// <see cref="ApplyTo(InputActions, ILogger?)"/>; with <paramref name="unknown"/>, the changes of actions that
    /// aren't defined are added there instead of being warned about.
    /// </summary>
    internal int ApplyTo(InputActions actions, ILogger? log, Dictionary<string, List<InputBindingOverride>>? unknown)
    {
        ArgumentNullException.ThrowIfNull(actions);
        log ??= NullLogger.Instance;
        actions.CaptureMissingDefaults();
        actions.ResetAll();
        var applied = 0;
        foreach (var (name, changes) in Actions)
        {
            if (!actions.TryGet(name, out var action))
            {
                if (unknown != null) unknown[name] = changes;
                else log.LogWarning("Input bindings: unknown action '{Action}' skipped", name);
                continue;
            }
            applied += ApplyAction(action, changes, log);
        }
        return applied;
    }

    /// <summary>Applies one action's saved changes over its current bindings (its defaults, after a reset).</summary>
    internal static int ApplyAction(InputAction action, List<InputBindingOverride>? changes, ILogger log)
    {
        if (changes == null) return 0;
        var name = action.Name;
        var applied = 0;
        {
            var ordered = changes.Where(static c => c != null).OrderBy(static c => c.Index).ToList();
            var removedAt = int.MaxValue;
            foreach (var change in ordered)
            {
                if (change.Removed)
                {
                    removedAt = Math.Min(removedAt, change.Index);
                    continue;
                }
                if (change.Index < 0) continue;
                var defaults = action.DefaultBindings;
                InputBinding baseBinding;
                if (change.Index < action.Bindings.Count) baseBinding = action.Bindings[change.Index];
                else if (change.Kind is { } addedKind) baseBinding = new InputBinding(addedKind, default);
                else
                {
                    log.LogWarning("Input bindings: binding {Index} of '{Action}' has no kind; skipped", change.Index, name);
                    continue;
                }
                if (baseBinding.Kind == InputBindingKind.Source && change.Index < defaults.Count) continue; // the game's own source
                var binding = baseBinding with { Kind = change.Kind ?? baseBinding.Kind, Pad = change.Pad ?? baseBinding.Pad };
                if (!TryParseControls(change.Controls, ref binding))
                {
                    log.LogWarning("Input bindings: binding {Index} of '{Action}' has a control that doesn't parse; skipped", change.Index, name);
                    continue;
                }
                if (!action.Accepts(binding) || binding.Pad < -1 || binding.Pad >= InputDevices.MaxGamepads)
                {
                    log.LogWarning("Input bindings: a {Kind} binding doesn't fit action '{Action}'; skipped", binding.Kind, name);
                    continue;
                }
                if (change.Index < action.Bindings.Count) action.SetBinding(change.Index, binding);
                else action.AddBinding(binding);
                applied++;
            }
            while (action.Bindings.Count > removedAt && removedAt >= 0)
            {
                action.RemoveBinding(action.Bindings.Count - 1);
                applied++;
            }
        }
        return applied;
    }

    private static List<string> Controls(InputBinding b)
    {
        var list = new List<string>(b.PartCount);
        for (var p = 0; p < b.PartCount; p++) list.Add(b[p].ToString());
        return list;
    }

    private static bool TryParseControls(List<string>? controls, ref InputBinding binding)
    {
        if (controls == null) return true;
        var parts = binding.Kind switch
        {
            InputBindingKind.KeyAxis => 2,
            InputBindingKind.KeyVector => 4,
            _ => 1,
        };
        for (var p = 0; p < Math.Min(parts, controls.Count); p++)
        {
            if (!InputControl.TryParse(controls[p], out var control)) return false;
            if (binding.Kind == InputBindingKind.Stick && !control.IsNone && control.Device != InputDeviceKind.GamepadAxis) return false;
            binding = binding.With(p, control);
        }
        return true;
    }
}

/// <summary>One changed binding in <see cref="InputBindingOverrides"/>.</summary>
public sealed class InputBindingOverride
{
    /// <summary>The binding's index in <see cref="InputAction.Bindings"/>.</summary>
    [JsonPropertyName("index")]
    public int Index;

    /// <summary>The binding's shape, when it differs from the default (always for an added binding).</summary>
    [JsonPropertyName("kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InputBindingKind? Kind;

    /// <summary>Every control of the binding, as <see cref="InputControl.ToString"/>.</summary>
    [JsonPropertyName("controls")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Controls;

    /// <summary>The pad slot, when it differs from the default.</summary>
    [JsonPropertyName("pad")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Pad;

    /// <summary>True: this binding and all after it were removed.</summary>
    [JsonPropertyName("removed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Removed;
}

/// <summary>
/// One player's bindings profile: loads and saves the rebinds of an <see cref="InputActions"/> set as
/// <see cref="InputBindingOverrides"/> under <c>settings/input/&lt;profile&gt;.json</c> of an <see cref="ISaveStorage"/>.
/// <see cref="InputBindingsPlugin"/> adds one for the app's own actions; a local-multiplayer game that keeps one
/// <see cref="InputActions"/> per player creates one per player (<c>"p2"</c>, ...). Headless.
/// </summary>
public sealed class InputBindings
{
    private readonly JsonSerializerOptions _options;
    private readonly ILogger _log;
    private readonly Dictionary<string, List<InputBindingOverride>> _pending = [];
    private readonly List<string> _applied = [];
    private int _seenActions;

    /// <summary>Creates a profile; nothing is read until <see cref="Load"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="profile"/> isn't a valid name (<see cref="SaveGames.IsValidSlotName"/>).</exception>
    public InputBindings(InputActions actions, ISaveStorage storage, string profile = DefaultProfile, JsonSerializerOptions? options = null, ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(storage);
        if (!SaveGames.IsValidSlotName(profile)) throw new ArgumentException($"'{profile}' isn't a valid profile name.", nameof(profile));
        Actions = actions;
        Storage = storage;
        Profile = profile;
        Key = KeyFor(profile);
        _options = options ?? SaveGames.CreateJsonOptions();
        _log = log ?? NullLogger.Instance;
    }

    /// <summary>The profile used when a game doesn't name one: <c>"default"</c>.</summary>
    public const string DefaultProfile = "default";

    /// <summary>The storage key of a profile: <c>settings/input/&lt;profile&gt;.json</c>.</summary>
    public static string KeyFor(string profile) => $"settings/input/{profile}.json";

    /// <summary>The actions this profile saves.</summary>
    public InputActions Actions { get; }

    /// <summary>Where the profile is kept.</summary>
    public ISaveStorage Storage { get; }

    /// <summary>The profile's name.</summary>
    public string Profile { get; }

    /// <summary>The storage key.</summary>
    public string Key { get; }

    /// <summary>Whether <see cref="Load"/> has run.</summary>
    public bool Loaded { get; private set; }

    /// <summary>Raised after <see cref="Load"/>, <see cref="Save"/> and <see cref="ResetAll"/>.</summary>
    public event Action<InputBindings>? Changed;

    /// <summary>
    /// Captures the defaults of actions that have none yet, then applies the saved changes over the defaults. A missing
    /// file leaves the defaults; an unreadable one too, with a warning. Returns whether a file was applied.
    /// </summary>
    public bool Load()
    {
        Loaded = true;
        Actions.CaptureMissingDefaults();
        InputBindingOverrides? overrides = null;
        try
        {
            if (Storage.TryRead(Key, out var bytes)) overrides = JsonSerializer.Deserialize<InputBindingOverrides>(bytes, _options);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            _log.LogWarning("Input bindings {Key} could not be read ({Reason}); using the defaults", Key, e.Message);
        }
        if (overrides != null && overrides.Version > InputBindingOverrides.CurrentVersion)
            _log.LogWarning("Input bindings {Key} are format {Version}, newer than this game reads ({Current}); trying anyway", Key, overrides.Version, InputBindingOverrides.CurrentVersion);
        _pending.Clear();
        (overrides ?? new InputBindingOverrides()).ApplyTo(Actions, _log, _pending);
        _seenActions = Actions.Count;
        if (_pending.Count > 0)
            _log.LogDebug("Input bindings {Key}: {Count} action(s) not defined yet; their rebinds are kept until they are", Key, _pending.Count);
        Changed?.Invoke(this);
        return overrides != null;
    }

    /// <summary>
    /// The actions with saved rebinds that the game hasn't defined yet (a level's actions, defined when it loads). Their
    /// rebinds are applied when they are defined (<see cref="ApplyPending"/>) and written back by <see cref="Save"/>
    /// meanwhile, so they are never lost.
    /// </summary>
    public IReadOnlyCollection<string> PendingActions => _pending.Keys;

    /// <summary>
    /// Applies the kept rebinds of actions defined since the last load or call, and returns how many actions got theirs.
    /// <see cref="InputBindingsPlugin"/> calls it at the start of every frame in which the number of actions changed, so
    /// an action defined during a frame has its rebinds from the next one; call it yourself to apply them at once (after
    /// the action's fluent <c>Bind</c> calls, which make its defaults). Allocation-free when nothing is pending.
    /// </summary>
    public int ApplyPending()
    {
        _seenActions = Actions.Count;
        if (_pending.Count == 0 || !Loaded) return 0;
        _applied.Clear();
        foreach (var (name, changes) in _pending)
        {
            if (!Actions.TryGet(name, out var action)) continue;
            if (!action.HasDefaults) action.CaptureDefaults();
            InputBindingOverrides.ApplyAction(action, changes, _log);
            _applied.Add(name);
        }
        foreach (var name in _applied) _pending.Remove(name);
        if (_applied.Count > 0) Changed?.Invoke(this);
        return _applied.Count;
    }

    /// <summary>Calls <see cref="ApplyPending"/> when actions were defined since it last ran (an int compare otherwise).</summary>
    internal void ApplyPendingIfDefined()
    {
        if (Actions.Count != _seenActions) ApplyPending();
    }

    /// <summary>
    /// Writes the differences from the defaults, plus the kept rebinds of actions not defined yet
    /// (<see cref="PendingActions"/>), deleting the file when there are none.
    /// </summary>
    /// <exception cref="IOException">The file couldn't be written.</exception>
    public void Save()
    {
        Actions.CaptureMissingDefaults();
        ApplyPending(); // an action defined this frame takes its rebinds before the save compares it with its defaults
        var overrides = InputBindingOverrides.Capture(Actions);
        foreach (var (name, changes) in _pending) overrides.Actions[name] = changes; // not defined yet: kept as saved
        if (overrides.Actions.Count == 0) Storage.Delete(Key);
        else Storage.Write(Key, JsonSerializer.SerializeToUtf8Bytes(overrides, _options));
        Changed?.Invoke(this);
    }

    /// <summary>
    /// Returns every action to its defaults (not saved), and drops the kept rebinds of actions not defined yet: the player
    /// asked for the game's defaults everywhere. <see cref="Load"/> brings them back until the next <see cref="Save"/>.
    /// </summary>
    public void ResetAll()
    {
        Actions.ResetAll();
        _pending.Clear();
        Changed?.Invoke(this);
    }
}

/// <summary>
/// Saves the player's rebinds of the app's <see cref="InputActions"/>: adds an <see cref="InputBindings"/> resource for
/// <paramref name="profile"/> (default <c>"default"</c>) on <see cref="SaveGames.Storage"/>. Once the app has started
/// (at its first frame, after every startup callback has defined its actions) it captures the defaults and loads the
/// saved changes; rebinds of actions the game defines later (when a level loads) are applied at the start of the frame
/// after they are defined, and kept in the file until then. Saving is the game's call (<see cref="InputBindings.Save"/>), or the settings menu's Apply. Headless.
/// </summary>
/// <param name="profile">The profile name: one file per local player (<c>settings/input/&lt;profile&gt;.json</c>).</param>
public sealed class InputBindingsPlugin(string profile = InputBindings.DefaultProfile) : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        var actions = app.Resources.Require<InputActions>("InputBindingsPlugin", "Keep DefaultPlugins.Input, or add InputPlugin first.");
        var saves = app.Resources.Require<SaveGames>("InputBindingsPlugin", "Keep DefaultPlugins.Persistence, or add PersistencePlugin first.");
        var bindings = app.Resources.Insert(new InputBindings(actions, saves.Storage, profile, saves.JsonOptions, app.CreateLogger<InputBindings>()));
        app.AddSystem(Phase.First, new LoadSystem(bindings), SystemOrder.Engine - 1);
    }

    /// <summary>Loads at the first frame, then applies kept rebinds when actions are defined later.</summary>
    private sealed class LoadSystem(InputBindings bindings) : GameSystem
    {
        private bool _done;

        protected override void OnUpdate()
        {
            if (_done)
            {
                bindings.ApplyPendingIfDefined();
                return;
            }
            _done = true;
            if (!bindings.Loaded) bindings.Load();
        }
    }
}

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti.Input;

/// <summary>
/// A game's controls as an asset (<c>controls.input.json</c>): its actions, their keys, buttons and sticks, and the dead zones. The
/// editor's Input panel edits it, and every app applies it to its <see cref="InputActions"/> when it starts.
/// </summary>
/// <remarks>
/// <para>The actions in it are ordinary <see cref="InputAction"/>s: get them by name. An action the game's code defined before
/// startup keeps its identity, settings and <see cref="IInputSource"/>s, and gets the file's controls. Code that runs at startup or
/// later finds the file's actions there, so it should use <see cref="InputActions.TryGet"/> before it defines one.</para>
/// <para>The file's controls are the defaults a player's own changes are saved against (<see cref="InputBindings"/>).</para>
/// </remarks>
[DataAsset, SceneName("yeti.input-map")]
public sealed class InputMap
{
    /// <summary>The ending of input files: <c>.input.json</c>.</summary>
    public const string Extension = ".input.json";

    /// <summary>The file apps look for (<see cref="AppConfig.InputMap"/>): <c>controls.input.json</c>.</summary>
    public const string DefaultPath = "controls" + Extension;

    /// <summary>How far a stick must be pushed before it counts (<see cref="InputActions.StickDeadzone"/>).</summary>
    [Range(0, 0.95), Unit(FieldUnit.Percent)]
    public float StickDeadzone = 0.15f;

    /// <summary>The same for a trigger or a single stick axis (<see cref="InputActions.AxisDeadzone"/>).</summary>
    [Range(0, 0.95), Unit(FieldUnit.Percent)]
    public float AxisDeadzone = 0.15f;

    /// <summary>The actions.</summary>
    public InputMapAction[] Actions = [];

    /// <summary>Describes the actions a game has now, except those of the UI (<see cref="InputAction.ConflictGroup"/> <c>"ui"</c>).</summary>
    public static InputMap From(InputActions actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        return new InputMap
        {
            StickDeadzone = actions.StickDeadzone,
            AxisDeadzone = actions.AxisDeadzone,
            Actions = [.. actions.All.Where(static a => a.ConflictGroup != "ui").Select(static a => new InputMapAction
            {
                Name = a.Name, Kind = a.Kind, DisplayName = a.DisplayName, Group = a.ConflictGroup.Length > 0 ? a.ConflictGroup : null, Fixed = !a.Rebindable,
                Bindings = [.. a.DefaultBindings.Where(static b => b.Kind != InputBindingKind.Source).Select(InputMapBinding.From)],
            })],
        };
    }

    /// <summary>
    /// Defines the actions <paramref name="actions"/> doesn't have, and gives all of them these controls as their defaults. What
    /// doesn't fit (a control that isn't one, an action the code defined as another kind) is skipped with a warning.
    /// </summary>
    public void ApplyTo(InputActions actions, ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(actions);
        log ??= NullLogger.Instance;
        actions.StickDeadzone = Math.Clamp(StickDeadzone, 0f, 0.95f);
        actions.AxisDeadzone = Math.Clamp(AxisDeadzone, 0f, 0.95f);
        foreach (var entry in Actions ?? [])
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            if (!actions.TryGet(entry.Name, out var action))
            {
                action = entry.Kind switch
                {
                    InputActionKind.Axis => actions.Axis(entry.Name),
                    InputActionKind.Vector2 => actions.Vector2(entry.Name),
                    _ => actions.Button(entry.Name),
                };
            }
            else if (action.Kind != entry.Kind)
            {
                log.LogWarning("Input: the code defines {Action} as {Code}, the input file as {File}; the code's is kept", entry.Name, action.Kind, entry.Kind);
                continue;
            }
            if (!string.IsNullOrEmpty(entry.DisplayName)) action.DisplayName = entry.DisplayName;
            if (!string.IsNullOrEmpty(entry.Group)) action.ConflictGroup = entry.Group;
            action.Rebindable = !entry.Fixed;
            var bindings = new List<InputBinding>();
            foreach (var saved in entry.Bindings ?? [])
            {
                if (saved.TryParse(out var binding) && action.Accepts(binding) && binding.Pad >= -1 && binding.Pad < InputDevices.MaxGamepads) bindings.Add(binding);
                else log.LogWarning("Input: a control of {Action} in the input file can't be used: {Kind} {Controls}", entry.Name, saved.Kind, string.Join(", ", saved.Controls ?? []));
            }
            action.SetDefaults(bindings);
        }
    }
}

/// <summary>One action of an <see cref="InputMap"/>.</summary>
public struct InputMapAction
{
    /// <summary>The name the game asks for it by.</summary>
    public string? Name;

    /// <summary>A button, one axis, or a direction.</summary>
    public InputActionKind Kind;

    /// <summary>What a settings menu calls it (text or a localization key); empty for the name.</summary>
    public string? DisplayName;

    /// <summary>The conflict group (<see cref="InputAction.ConflictGroup"/>); empty for the game's own.</summary>
    public string? Group;

    /// <summary>Whether players can't change its controls.</summary>
    public bool Fixed;

    /// <summary>Its controls.</summary>
    public InputMapBinding[]? Bindings;
}

/// <summary>One control, or set of controls, of an <see cref="InputMapAction"/>.</summary>
public struct InputMapBinding
{
    /// <summary>Its shape: one control, a pair, four for a direction, or a stick.</summary>
    public InputBindingKind Kind;

    /// <summary>Its controls, written as <see cref="InputControl.ToString"/>: "Keyboard:Space". For a pair −, +; for a direction left, right, up, down.</summary>
    public string[]? Controls;

    /// <summary>Which gamepad: -1 any, 0 the first.</summary>
    public int Pad;

    /// <summary>One control on any gamepad.</summary>
    public InputMapBinding() => Pad = -1;

    /// <summary>Describes <paramref name="binding"/>.</summary>
    public static InputMapBinding From(InputBinding binding)
    {
        var controls = new string[binding.PartCount];
        for (var i = 0; i < controls.Length; i++) controls[i] = binding[i].ToString();
        return new InputMapBinding { Kind = binding.Kind, Controls = controls, Pad = binding.Pad };
    }

    /// <summary>The binding it describes; false when a control isn't one.</summary>
    public readonly bool TryParse(out InputBinding binding)
    {
        binding = new InputBinding(Kind, default, Pad: Pad);
        if (Kind == InputBindingKind.Source) return false;
        for (var i = 0; i < Math.Min(binding.PartCount, Controls?.Length ?? 0); i++)
        {
            if (!InputControl.TryParse(Controls![i], out var control)) return false;
            if (Kind == InputBindingKind.Stick && !control.IsNone && control.Device != InputDeviceKind.GamepadAxis) return false;
            binding = binding.With(i, control);
        }
        return true;
    }
}

/// <summary>Applies the app's input file when it starts, and again when the file changes.</summary>
internal sealed class InputMapSystem(InputActions actions, string path) : GameSystem
{
    private DataAsset<InputMap> _map;

    /// <summary>Loads the file, if there is one.</summary>
    public void Load()
    {
        if (!Resources.TryGet<AssetServer>(out var assets) || !Resources.TryGet<DataAssets>(out var data)) return;
        if (!assets.Files.Exists(Path.Combine(assets.Root, path))) return;
        try { _map = data.LoadNow<InputMap>(path); }
        catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException)
        {
            App.Log.LogError("Input: {Path} couldn't be read, so the game keeps the controls in its code: {Message}", path, e.Message);
            return;
        }
        Apply();
    }

    private void Apply()
    {
        if (!Resources.TryGet<DataAssets>(out var data) || !data.TryGet(_map, out var map)) return;
        map.ApplyTo(actions, App.Log);
        if (Resources.TryGet<InputBindings>(out var player) && player.Loaded) player.Load(); // the player's changes on top again
    }

    protected override void OnUpdate()
    {
        if (!_map.IsValid || !Resources.TryGet<AssetServer>(out var assets)) return;
        foreach (ref readonly var e in assets.Events)
            if (e.Id == _map.Id && e.Kind == AssetEventKind.Reloaded) Apply();
    }
}

using ImGuiNET;
using Yeti.Assets;
using Yeti.Input;

namespace Yeti.Editor;

/// <summary>
/// The game's controls (Window &gt; Input): its actions, their keys, buttons and sticks, and the dead zones, saved as the input
/// file every app applies when it starts (<see cref="InputMap"/>, <see cref="AppConfig.InputMap"/>). Press a control's button, then
/// the key, mouse button, gamepad button or stick to use. Each change is saved at once, can be undone, and works in the next Play.
/// </summary>
internal sealed class InputPanel(App app) : IEditorPanel
{
    public const string WindowTitle = "Input";

    private const float ListenThreshold = 0.6f; // how far a stick or trigger must go to be meant

    private static readonly string[] KindNames = ["Button", "Axis", "Direction"];
    private static readonly string[] DirectionParts = ["Left", "Right", "Up", "Down"];
    private static readonly string[] PairParts = ["-", "+"];
    private static readonly Key[] Keys = Enum.GetValues<Key>();
    private static readonly MouseButton[] MouseButtons = Enum.GetValues<MouseButton>();
    private static readonly GamepadButton[] PadButtons = Enum.GetValues<GamepadButton>();
    private static readonly GamepadAxis[] PadAxes = Enum.GetValues<GamepadAxis>();

    private readonly InputActions _actions = app.Resources.Get<InputActions>();
    private readonly InputDevices _devices = app.Resources.Get<InputDevices>();
    private readonly InputNames _names = app.Resources.Get<InputNames>();
    private readonly AssetServer _assets = app.Resources.Get<AssetServer>();
    private readonly string _path = app.Config.InputMap;
    private InputMap? _map;
    private bool _looked;
    private string? _error;
    private (int Action, int Binding, int Part)? _listening;
    private int _listenFrames;

    public string Title => WindowTitle;

    /// <summary>The controls being edited, or null while the project has no input file.</summary>
    internal InputMap? Map
    {
        get
        {
            Look();
            return _map;
        }
    }

    /// <summary>Whether a control's button was pressed and the panel waits for the control to use (test support).</summary>
    internal bool IsListening => _listening != null;

    public void Draw(EditorContext context)
    {
        Look();
        if (_path.Length == 0)
        {
            Ui.Dim("This game doesn't use an input file (AppConfig.InputMap is empty).");
            return;
        }
        if (_error != null) Ui.Error(_error, 0);
        if (_map is not { } map)
        {
            ImGui.PushTextWrapPos(0);
            ImGui.TextUnformatted(_actions.All.Any(static a => a.ConflictGroup != "ui")
                ? "The game has controls from its code and packages. Change them here: they are saved in assets/" + _path + "."
                : "The game has no controls yet. Start with your own.");
            ImGui.PopTextWrapPos();
            if (ImGui.Button("Edit the Controls")) CreateFile();
            return;
        }

        var stick = map.StickDeadzone * 100f;
        var axis = map.AxisDeadzone * 100f;
        Ui.BeginField("Stick dead zone");
        if (Ui.Slider("##value", ref stick, 0, 95, "%")) Change(context, m => m.StickDeadzone = stick / 100f, "stick");
        Ui.EndField();
        Ui.Tooltip("How far a stick must be pushed before it counts. More hides a worn stick's drift.");
        Ui.BeginField("Trigger dead zone");
        if (Ui.Slider("##value", ref axis, 0, 95, "%")) Change(context, m => m.AxisDeadzone = axis / 100f, "axis");
        Ui.EndField();
        ImGui.Separator();

        for (var i = 0; i < map.Actions.Length; i++)
        {
            ImGui.PushID(i);
            DrawAction(context, map, i);
            ImGui.PopID();
        }
        ImGui.Separator();
        if (ImGui.Button(Icons.Add + " Add Action")) Change(context, static m => m.Actions = [.. m.Actions, new InputMapAction { Name = FreeName(m), Bindings = [] }]);
        Listen(context);
    }

    private void DrawAction(EditorContext context, InputMap map, int index)
    {
        var action = map.Actions[index];
        var keep = true;
        var open = Ui.Section(Icons.Gamepad, string.IsNullOrEmpty(action.Name) ? "(no name)" : action.Name, KindNames[Math.Clamp((int)action.Kind, 0, 2)].ToLowerInvariant(), closable: true, ref keep, defaultOpen: false);
        if (!keep)
        {
            Change(context, m => m.Actions = [.. m.Actions[..index], .. m.Actions[(index + 1)..]]);
            return;
        }
        DrawBindings(context, action, index);
        if (!open) return;

        var name = action.Name ?? "";
        Ui.BeginField("Name");
        if (ImGui.InputText("##value", ref name, 64) && name.Trim().Length > 0 && !map.Actions.Where((_, i) => i != index).Any(a => a.Name == name.Trim()))
            Change(context, m => m.Actions[index].Name = name.Trim(), "name" + index);
        Ui.EndField();
        Ui.Tooltip("What the game asks for it by, in Player Control and in code");
        var kind = (int)action.Kind;
        Ui.BeginField("Kind");
        if (ImGui.Combo("##value", ref kind, KindNames, KindNames.Length))
            Change(context, m =>
            {
                m.Actions[index].Kind = (InputActionKind)kind;
                m.Actions[index].Bindings = []; // another kind takes other controls
            });
        Ui.EndField();
        Ui.Tooltip("Button: pressed or not. Axis: from -1 to 1. Direction: a stick or four keys. Changing it removes its controls.");
        var shown = action.DisplayName ?? "";
        Ui.BeginField("Shown as");
        if (ImGui.InputTextWithHint("##value", action.Name ?? "", ref shown, 64)) Change(context, m => m.Actions[index].DisplayName = shown.Length > 0 ? shown : null, "shown" + index);
        Ui.EndField();
        Ui.Tooltip("What a settings menu calls it: text or a localization key");
        var rebindable = !action.Fixed;
        Ui.BeginField("Players can change it");
        if (Ui.Checkbox("##value", ref rebindable)) Change(context, m => m.Actions[index].Fixed = !rebindable);
        Ui.EndField();
        ImGui.Spacing();
    }

    /// <summary>The action's controls: a button for each, which waits for another, then removing and adding.</summary>
    private void DrawBindings(EditorContext context, in InputMapAction action, int index)
    {
        var bindings = action.Bindings ?? [];
        ImGui.Indent();
        for (var b = 0; b < bindings.Length; b++)
        {
            ImGui.PushID(b);
            var binding = bindings[b];
            var valid = binding.TryParse(out var parsed);
            var parts = binding.Kind switch { InputBindingKind.KeyVector => DirectionParts, InputBindingKind.KeyAxis => PairParts, _ => null };
            for (var part = 0; part < Math.Max(parsed.PartCount, 1); part++)
            {
                if (part > 0) ImGui.SameLine();
                ImGui.PushID(part);
                var control = !valid ? "?" : parsed[part].IsNone ? "none" : binding.Kind == InputBindingKind.Stick ? StickName(parsed) : _names.Get(parsed[part], parsed.Pad).Text;
                var waiting = _listening == (index, b, part);
                if (ImGui.SmallButton(waiting ? "press it..." : control)) StartListening(index, b, part);
                Ui.Tooltip((parts != null ? parts[part] + ": " : "") + "click, then press the key, button or stick to use. Escape keeps this one, Backspace leaves it empty.");
                ImGui.PopID();
            }
            ImGui.SameLine();
            if (Ui.IconButton(Icons.Remove + "##remove", "Remove this control"))
            {
                var at = b;
                Change(context, m => m.Actions[index].Bindings = [.. m.Actions[index].Bindings![..at], .. m.Actions[index].Bindings![(at + 1)..]]);
            }
            ImGui.PopID();
        }
        if (ImGui.SmallButton(Icons.Add + " Control")) ImGui.OpenPopup("##add");
        if (ImGui.BeginPopup("##add"))
        {
            switch (action.Kind)
            {
                case InputActionKind.Vector2:
                    AddItem(context, index, "Four keys or buttons", InputBindingKind.KeyVector);
                    AddItem(context, index, "Left stick", InputBindingKind.Stick, InputControl.Of(GamepadAxis.LeftX));
                    AddItem(context, index, "Right stick", InputBindingKind.Stick, InputControl.Of(GamepadAxis.RightX));
                    break;
                case InputActionKind.Axis:
                    AddItem(context, index, "Two keys or buttons (- and +)", InputBindingKind.KeyAxis);
                    AddItem(context, index, "One key, button, trigger or stick axis", InputBindingKind.Single);
                    break;
                default:
                    AddItem(context, index, "Key, mouse button or gamepad button", InputBindingKind.Single);
                    break;
            }
            ImGui.EndPopup();
        }
        ImGui.Unindent();
    }

    private void AddItem(EditorContext context, int action, string label, InputBindingKind kind, InputControl control = default)
    {
        if (!ImGui.MenuItem(label)) return;
        var added = InputMapBinding.From(new InputBinding(kind, default).With(0, control));
        var at = _map!.Actions[action].Bindings?.Length ?? 0;
        Change(context, m => m.Actions[action].Bindings = [.. m.Actions[action].Bindings ?? [], added]);
        if (control.IsNone) StartListening(action, at, 0);
    }

    private static string StickName(InputBinding stick) => stick.A.Code == (int)GamepadAxis.LeftX ? "Left stick" : stick.A.Code == (int)GamepadAxis.RightX ? "Right stick" : "none";

    // ---------------------------------------------------------------- listening for a control

    private void StartListening(int action, int binding, int part)
    {
        _listening = (action, binding, part);
        _listenFrames = 0;
    }

    /// <summary>While a control's button waits: takes the next key, button or stick pressed.</summary>
    private unsafe void Listen(EditorContext context)
    {
        if (_listening is not { } at || _map is not { } map) return;
        if (at.Action >= map.Actions.Length || at.Binding >= (map.Actions[at.Action].Bindings?.Length ?? 0))
        {
            _listening = null; // undone meanwhile
            return;
        }
        ImGui.GetIO().NativePtr->WantTextInput = 1; // the editor's shortcuts leave the keys alone this frame
        if (++_listenFrames < 3) return; // not the click that started it
        if (_devices.WasKeyPressed(Key.Escape))
        {
            _listening = null;
            return;
        }
        var binding = map.Actions[at.Action].Bindings![at.Binding];
        var control = _devices.WasKeyPressed(Key.Backspace) ? InputControl.None : Pressed(binding.Kind);
        if (control is not { } pressed || !binding.TryParse(out var parsed)) return;
        var changed = InputMapBinding.From(parsed.With(at.Part, pressed));
        Change(context, m => m.Actions[at.Action].Bindings![at.Binding] = changed);
        // Four keys are asked for one after the other.
        if (at.Part + 1 < parsed.PartCount && parsed[at.Part + 1].IsNone) StartListening(at.Action, at.Binding, at.Part + 1);
        else _listening = null;
    }

    /// <summary>The control pressed this frame that fits a part of such a binding, or null.</summary>
    private InputControl? Pressed(InputBindingKind kind)
    {
        for (var pad = 0; pad < _devices.GamepadCount; pad++)
        {
            foreach (var axis in PadAxes)
            {
                var value = _devices.GetGamepadAxis(pad, axis);
                if (MathF.Abs(value) < ListenThreshold) continue;
                if (kind == InputBindingKind.Stick)
                {
                    if (axis is GamepadAxis.LeftX or GamepadAxis.LeftY or GamepadAxis.RightX or GamepadAxis.RightY) return InputControl.Of(axis);
                    continue;
                }
                return InputControl.Of(axis, value > 0 ? AxisDirection.Positive : AxisDirection.Negative);
            }
            if (kind == InputBindingKind.Stick) continue;
            foreach (var button in PadButtons)
                if (_devices.WasGamepadButtonPressed(pad, button)) return InputControl.Of(button);
        }
        if (kind == InputBindingKind.Stick) return null;
        foreach (var key in Keys)
            if (key != Key.None && _devices.WasKeyPressed(key)) return InputControl.Of(key);
        foreach (var button in MouseButtons)
            if (_devices.WasMousePressed(button)) return InputControl.Of(button);
        return null;
    }

    // ---------------------------------------------------------------- the file

    /// <summary>Reads the file once, and again after it changed on disk.</summary>
    private void Look()
    {
        foreach (ref readonly var e in _assets.Events)
            if (e.Kind == AssetEventKind.Reloaded && e.Is<DataAssetValue<InputMap>>()) _looked = false;
        if (_looked || _path.Length == 0) return;
        _looked = true;
        _map = null;
        _error = null;
        if (!_assets.Files.Exists(Path.Combine(_assets.Root, _path))) return;
        try
        {
            var data = app.Resources.Get<DataAssets>();
            _map = Copy(data.Get(data.LoadNow<InputMap>(_path)));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException) { _error = $"{_path} can't be read: {e.Message}"; }
    }

    /// <summary>Makes the input file from the actions the game has now.</summary>
    internal void CreateFile()
    {
        _map = InputMap.From(_actions);
        Save(_map);
        _looked = true;
    }

    /// <summary>Changes the controls as one undo step (merged with the last one of the same <paramref name="merge"/>), saves them and applies them.</summary>
    internal void Change(EditorContext context, Action<InputMap> edit, string? merge = null)
    {
        if (_map == null) return;
        var before = _map;
        var after = Copy(before);
        edit(after);
        context.RecordAssetEdit(() => Put(after), () => Put(before), merge == null ? null : (this, merge));
    }

    private void Put(InputMap map)
    {
        _map = map;
        Save(map);
    }

    private void Save(InputMap map)
    {
        try
        {
            var data = app.Resources.Get<DataAssets>();
            data.Write(_path, typeof(InputMap), map);
            _error = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _error = $"{_path} can't be saved: {e.Message}"; }
        map.ApplyTo(_actions, app.Log);
        if (app.Resources.Get<EditorState>().Ui is { } ui) ui.AssetBrowser.MarkDirty();
    }

    private static InputMap Copy(InputMap map) => new()
    {
        StickDeadzone = map.StickDeadzone,
        AxisDeadzone = map.AxisDeadzone,
        Actions = [.. (map.Actions ?? []).Select(static a => a with { Bindings = [.. (a.Bindings ?? []).Select(static b => b with { Controls = [.. b.Controls ?? []] })] })],
    };

    private static string FreeName(InputMap map)
    {
        for (var i = 1; ; i++)
        {
            var name = i == 1 ? "action" : $"action{i}";
            if (!Array.Exists(map.Actions, a => a.Name == name)) return name;
        }
    }
}

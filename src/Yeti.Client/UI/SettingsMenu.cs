using System.Globalization;
using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti.Audio;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Localization;
using Yeti.Persistence;

namespace Yeti.UI.Settings;

/// <summary>How a <see cref="SettingsMenuBinder"/> behaves. Every member has a default; replace what the game decides differently.</summary>
public sealed record SettingsMenuOptions
{
    /// <summary>
    /// What to do with a rebind that conflicts with other actions; null rejects it. Default: swap
    /// (<see cref="ConflictResolution.Swap"/>), so the other action takes the old control.
    /// </summary>
    public Func<RebindResult, ConflictResolution?> ResolveConflict { get; init; } = static _ => ConflictResolution.Swap;

    /// <summary>Which actions get rows. Default: <see cref="InputAction.Rebindable"/> ones outside the UI's <c>"ui"</c> group.</summary>
    public Func<InputAction, bool> ShowAction { get; init; } = static a => a.Rebindable && a.ConflictGroup != "ui";

    /// <summary>How the rebinder listens (devices, cancel key, threshold). Null: <see cref="RebindOptions.Default"/>.</summary>
    public RebindOptions? Rebind { get; init; }

    /// <summary>The MSAA choices for <c>graphics.msaa</c>. Default 0, 2, 4, 8.</summary>
    public IReadOnlyList<int> MsaaChoices { get; init; } = [0, 2, 4, 8];

    /// <summary>
    /// The resolutions for <c>graphics.resolution</c>; null (the default) lists common sizes that fit the current
    /// monitor (<see cref="GraphicsSettings.CommonResolutions"/>).
    /// </summary>
    public IReadOnlyList<(int Width, int Height)>? Resolutions { get; init; }
}

/// <summary>
/// Adds <see cref="SettingsMenus"/>, which binds settings screens laid out by the game (opt-in). Add
/// <see cref="GraphicsSettingsPlugin"/>, <see cref="AudioSettingsPlugin"/> and <see cref="InputBindingsPlugin"/> for the
/// sections the menu has; a binder skips sections whose settings are missing.
/// </summary>
public sealed class SettingsMenuPlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        var menus = app.Resources.Insert(new SettingsMenus(app));
        app.AddSystem(Phase.Update, new SettingsMenuSystem(menus), SystemOrder.Late - 10);
    }

    private sealed class SettingsMenuSystem(SettingsMenus menus) : GameSystem
    {
        protected override void OnUpdate() => menus.Update();
    }
}

/// <summary>The settings screens bound with <see cref="Bind"/>. A resource added by <see cref="SettingsMenuPlugin"/>.</summary>
public sealed class SettingsMenus
{
    private readonly App _app;
    private readonly List<SettingsMenuBinder> _binders = [];

    internal SettingsMenus(App app) => _app = app;

    /// <summary>The bound menus.</summary>
    public IReadOnlyList<SettingsMenuBinder> Binders => _binders;

    /// <summary>
    /// Binds the settings screen under <paramref name="root"/>: finds its elements by <see cref="Name"/> (see
    /// <see cref="SettingsMenuBinder"/>), fills them from the current settings and keeps them working. Call it after the
    /// layout exists (in a startup callback, say).
    /// </summary>
    public SettingsMenuBinder Bind(Entity root, SettingsMenuOptions? options = null)
    {
        var binder = new SettingsMenuBinder(_app, root, options ?? new SettingsMenuOptions());
        _binders.Add(binder);
        return binder;
    }

    /// <summary>Stops updating <paramref name="binder"/>'s screen (the entities stay). Returns whether it was bound.</summary>
    public bool Unbind(SettingsMenuBinder binder)
    {
        if (!_binders.Remove(binder)) return false;
        binder.Cancel();
        return true;
    }

    internal void Update()
    {
        for (var i = _binders.Count - 1; i >= 0; i--)
        {
            if (!_binders[i].Root.IsAlive) _binders.RemoveAt(i);
            else _binders[i].Update();
        }
    }
}

/// <summary>
/// Wires a settings screen the game laid out with Yeti's game UI: it finds elements by <see cref="Name"/> under a root
/// and connects them to <see cref="GraphicsSettings"/>, <see cref="AudioSettings"/> and the input bindings. The look is
/// the game's; elements that aren't there are skipped. Create it with <see cref="SettingsMenus.Bind"/>.
/// </summary>
/// <remarks>
/// <para><b>Names it looks for</b> (anywhere under the root):</para>
/// <list type="bullet">
/// <item><b>Choices</b> <c>graphics.resolution</c>, <c>graphics.mode</c>, <c>graphics.msaa</c>,
/// <c>graphics.quality</c>, <c>graphics.backend</c>: any element; children named <c>prev</c> and <c>next</c> (buttons)
/// step through the values, a <c>value</c> child (or the element's own <see cref="UiText"/>) shows the current one, and a
/// click on the element itself (when it is a <see cref="UiButton"/>) steps forward.</item>
/// <item><b>Toggles</b> <c>graphics.vsync</c> and <c>audio.&lt;bus&gt;.mute</c>: <see cref="UiToggle"/>s.</item>
/// <item><b>Sliders</b> <c>audio.&lt;bus&gt;</c> (<c>audio.Master</c>, <c>audio.Music</c>, ...): <see cref="UiSlider"/>s, 0..1.</item>
/// <item><b>Bindings</b> <c>bindings.list</c>: a container that gets one row per rebindable action (one per part for
/// composite bindings such as WASD), each a copy of the <c>bindings.row</c> template (hidden with <see cref="UiHidden"/>
/// and kept), whose children <c>label</c> and <c>binding0</c>, <c>binding1</c>, ... (buttons with text) show the
/// action and its bindings. Clicking a binding listens for a new control (<see cref="InputRebinder"/>).</item>
/// <item><b>Buttons</b> <c>apply</c> (saves everything), <c>revert</c> (back to what was saved) and <c>defaults</c>
/// (the game's defaults, not saved until Apply); and <c>status</c>, a text that says what waits for a restart.</item>
/// </list>
/// <para>Changes preview live (<see cref="Settings{T}.NotifyChanged"/>, rebinds on the actions) and are saved only by
/// Apply. Texts are localization keys with English fallbacks: <c>settings.listening</c> ("Press a key..."),
/// <c>settings.unbound</c>, <c>settings.mode.windowed</c>/<c>borderless</c>/<c>exclusive</c>, <c>settings.msaa.off</c>,
/// <c>settings.part.left</c>/<c>right</c>/<c>up</c>/<c>down</c>/<c>negative</c>/<c>positive</c>, <c>settings.restart</c>,
/// <c>settings.fallback</c> (<c>{0}</c> is the backend) and <c>settings.quality.&lt;tier&gt;</c>.</para>
/// </remarks>
public sealed class SettingsMenuBinder
{
    private readonly App _app;
    private readonly SettingsMenuOptions _options;
    private readonly UiEvents _events;
    private readonly Settings<GraphicsSettings>? _graphics;
    private readonly Settings<AudioSettings>? _audio;
    private readonly GraphicsSettingsState? _graphicsState;
    private readonly InputBindings? _bindings;
    private readonly InputRebinder? _rebinder;
    private readonly InputNames? _names;
    private readonly List<Choice> _choices = [];
    private readonly List<(Entity Slider, string Bus)> _sliders = [];
    private readonly List<(Entity Toggle, string Bus)> _mutes = [];
    private readonly List<Row> _rows = [];
    private Entity _vsync, _apply, _revert, _defaults, _status, _list, _template;
    private Cell? _listening;
    private int _graphicsVersion = -1, _audioVersion = -1, _bindingsVersion = -1;

    internal SettingsMenuBinder(App app, Entity root, SettingsMenuOptions options)
    {
        _app = app;
        Root = root;
        _options = options;
        _events = app.Resources.Get<UiEvents>();
        app.Resources.TryGet(out _graphics);
        app.Resources.TryGet(out _audio);
        app.Resources.TryGet(out _graphicsState);
        app.Resources.TryGet(out _bindings);
        app.Resources.TryGet(out _rebinder);
        app.Resources.TryGet(out _names);
        Find(root);
        BuildRows();
        Refresh();
    }

    /// <summary>The root of the screen.</summary>
    public Entity Root { get; }

    /// <summary>Whether a binding is waiting for a key.</summary>
    public bool IsListening => _listening != null;

    /// <summary>The binding rows made from <c>bindings.row</c>, in order.</summary>
    public IReadOnlyList<Entity> Rows => _rows.Select(static r => r.Entity).ToArray();

    /// <summary>Raised after <see cref="Apply"/> saved.</summary>
    public event Action<SettingsMenuBinder>? Applied;

    /// <summary>Saves the graphics, audio and binding settings (what <c>apply</c> does).</summary>
    public void Apply()
    {
        Cancel();
        TrySave(() => _graphics?.Save());
        TrySave(() => _audio?.Save());
        TrySave(() => _bindings?.Save());
        Refresh();
        Applied?.Invoke(this);
    }

    /// <summary>Returns everything to what was last saved (what <c>revert</c> does).</summary>
    public void Revert()
    {
        Cancel();
        _graphics?.Load();
        _audio?.Load();
        _bindings?.Load();
        Refresh();
    }

    /// <summary>Returns everything to the game's defaults, previewed but not saved until <see cref="Apply"/> (what <c>defaults</c> does).</summary>
    public void ResetToDefaults()
    {
        Cancel();
        _graphics?.Reset();
        _audio?.Reset();
        _bindings?.ResetAll();
        Refresh();
    }

    /// <summary>Stops listening for a key, if a binding is.</summary>
    public void Cancel()
    {
        if (_listening == null) return;
        _listening = null;
        _rebinder?.Cancel();
        RefreshRows();
    }

    /// <summary>Re-reads every element from the current settings (after the game changed them itself, say).</summary>
    public void Refresh()
    {
        foreach (var c in _choices) ShowChoice(c);
        if (_graphics != null && _vsync.IsAlive && _vsync.Has<UiToggle>())
            _vsync.Get<UiToggle>().Value = _graphics.Value.VSync ?? _graphicsState?.Config?.VSync ?? true;
        if (_audio != null)
        {
            foreach (var (slider, bus) in _sliders) slider.Get<UiSlider>().Value = BusVolume(bus);
            foreach (var (toggle, bus) in _mutes) toggle.Get<UiToggle>().Value = _audio.Value.IsMuted(bus);
        }
        RefreshRows();
        ShowStatus();
        _graphicsVersion = _graphics?.Version ?? -1;
        _audioVersion = _audio?.Version ?? -1;
        _bindingsVersion = BindingsVersion();
    }

    internal void Update()
    {
        // Rebinding: the rebinder heard something (or was cancelled) for our cell.
        if (_listening is { } cell && _rebinder?.Result is { } result && result.Action == cell.Row.Action)
        {
            _listening = null;
            if (!result.Cancelled && _options.ResolveConflict(result) is { } resolution) _rebinder.Apply(result, resolution);
            RefreshRows();
        }
        else if (_listening != null && _rebinder is { IsListening: false }) Cancel(); // someone else took the rebinder

        if (_apply.IsAlive && _events.WasClicked(_apply)) Apply();
        if (_revert.IsAlive && _events.WasClicked(_revert)) Revert();
        if (_defaults.IsAlive && _events.WasClicked(_defaults)) ResetToDefaults();

        foreach (var c in _choices)
        {
            var step = c.Next.IsAlive && _events.WasClicked(c.Next) || c.SelfClick && _events.WasClicked(c.Entity) ? 1
                : c.Prev.IsAlive && _events.WasClicked(c.Prev) ? -1 : 0;
            if (step != 0) StepChoice(c, step);
        }
        if (_graphics != null && _vsync.IsAlive && _events.TryGetValueChanged(_vsync, out var vsync))
        {
            _graphics.Value.VSync = vsync != 0;
            _graphics.NotifyChanged();
        }
        if (_audio != null)
        {
            foreach (var (slider, bus) in _sliders)
                if (_events.TryGetValueChanged(slider, out var v))
                {
                    _audio.Value.Volume[bus] = Math.Clamp(v, 0f, 1f);
                    _audio.NotifyChanged();
                }
            foreach (var (toggle, bus) in _mutes)
                if (_events.TryGetValueChanged(toggle, out var m))
                {
                    _audio.Value.Muted[bus] = m != 0;
                    _audio.NotifyChanged();
                }
        }
        foreach (var row in _rows)
            for (var k = 0; k < row.Cells.Count; k++)
            {
                var c = row.Cells[k];
                if (c.Entity.IsAlive && c.BindingIndex >= 0 && _events.WasClicked(c.Entity)) Listen(c);
            }

        // Someone else changed the settings (a keyboard shortcut, the game): show it.
        if ((_graphics?.Version ?? -1) != _graphicsVersion || (_audio?.Version ?? -1) != _audioVersion || BindingsVersion() != _bindingsVersion)
            Refresh();
    }

    // ---------------------------------------------------------------- finding elements

    private void Find(Entity e)
    {
        if (e.TryGet<Name>(out var n) && n.Value is { } name)
        {
            switch (name)
            {
                case "graphics.resolution":
                case "graphics.mode":
                case "graphics.msaa":
                case "graphics.quality":
                case "graphics.backend":
                    if (_graphics != null) _choices.Add(NewChoice(e, name));
                    break;
                case "graphics.vsync":
                    if (e.Has<UiToggle>()) _vsync = e;
                    break;
                case "apply": _apply = e; break;
                case "revert": _revert = e; break;
                case "defaults": _defaults = e; break;
                case "status": _status = e; break;
                case "bindings.list": _list = e; break;
                case "bindings.row":
                    _template = e;
                    return; // the template's children belong to rows
                default:
                    if (name.StartsWith("audio.", StringComparison.Ordinal))
                    {
                        if (name.EndsWith(".mute", StringComparison.Ordinal) && e.Has<UiToggle>()) _mutes.Add((e, name[6..^5]));
                        else if (e.Has<UiSlider>()) _sliders.Add((e, name[6..]));
                    }
                    break;
            }
        }
        foreach (var child in e.Children) Find(child);
    }

    private static Entity Named(Entity root, string name)
    {
        foreach (var child in root.Children)
        {
            if (child.TryGet<Name>(out var n) && n.Value == name) return child;
            var deeper = Named(child, name);
            if (deeper.IsAlive) return deeper;
        }
        return default;
    }

    // ---------------------------------------------------------------- choices

    private sealed class Choice
    {
        public Entity Entity, Prev, Next, Value;
        public string Name = "";
        public bool SelfClick;
    }

    private static Choice NewChoice(Entity e, string name)
    {
        var value = Named(e, "value");
        return new Choice
        {
            Entity = e,
            Name = name,
            Prev = Named(e, "prev"),
            Next = Named(e, "next"),
            Value = value.IsAlive ? value : e,
            SelfClick = e.Has<UiButton>(),
        };
    }

    /// <summary>The values a choice offers, and the index of the current one (-1: none of them).</summary>
    private (int Count, int Current) Values(Choice c)
    {
        var s = _graphics!.Value;
        var config = _graphicsState?.Config;
        switch (c.Name)
        {
            case "graphics.mode":
                var mode = s.Mode ?? (config is { Fullscreen: true }
                    ? config.FullscreenMode == FullscreenMode.Exclusive ? WindowDisplayMode.Exclusive : WindowDisplayMode.Borderless
                    : WindowDisplayMode.Windowed);
                return (3, (int)mode);
            case "graphics.msaa":
                var msaa = s.MsaaSamples ?? config?.MsaaSamples ?? 4;
                return (_options.MsaaChoices.Count, IndexOf(_options.MsaaChoices, msaa));
            case "graphics.quality":
                var tiers = _app.Resources.TryGet<QualityTiers>(out var t) ? t : null;
                if (tiers == null) return (0, -1);
                var current = tiers.Find(s.Quality) ?? tiers.Find(tiers.DefaultTier);
                return (tiers.Tiers.Count, current == null ? -1 : tiers.Tiers.IndexOf(current));
            case "graphics.backend":
                var names = Backends();
                var backend = s.Backend ?? _graphicsState?.DefaultBackendName ?? ClientBackends.Raylib;
                return (names.Count, names.FindIndex(n => string.Equals(n, backend, StringComparison.OrdinalIgnoreCase)));
            default: // graphics.resolution
                var sizes = Resolutions();
                var w = s.Width ?? config?.Width ?? 0;
                var h = s.Height ?? config?.Height ?? 0;
                return (sizes.Count, sizes.IndexOf((w, h)));
        }
    }

    private void StepChoice(Choice c, int step)
    {
        var (count, current) = Values(c);
        if (count == 0) return;
        var next = current < 0 ? (step > 0 ? 0 : count - 1) : ((current + step) % count + count) % count;
        var s = _graphics!.Value;
        switch (c.Name)
        {
            case "graphics.mode": s.Mode = (WindowDisplayMode)next; break;
            case "graphics.msaa": s.MsaaSamples = _options.MsaaChoices[next]; break;
            case "graphics.quality": s.Quality = _app.Resources.Get<QualityTiers>().Tiers[next].Name; break;
            case "graphics.backend": s.Backend = Backends()[next]; break;
            default:
                var (w, h) = Resolutions()[next];
                s.Width = w;
                s.Height = h;
                break;
        }
        _graphics.NotifyChanged(); // preview; Refresh follows from the version change
    }

    private void ShowChoice(Choice c)
    {
        if (_graphics == null || !c.Value.IsAlive || !c.Value.Has<UiText>()) return;
        var (_, current) = Values(c);
        var s = _graphics.Value;
        string text;
        switch (c.Name)
        {
            case "graphics.mode":
                var mode = (WindowDisplayMode)Math.Max(0, current);
                text = Text("settings.mode." + mode.ToString().ToLowerInvariant(), mode.ToString());
                break;
            case "graphics.msaa":
                var msaa = current >= 0 ? _options.MsaaChoices[current] : s.MsaaSamples ?? 0;
                text = msaa <= 0 ? Text("settings.msaa.off", "Off") : msaa.ToString(CultureInfo.InvariantCulture) + "x";
                break;
            case "graphics.quality":
                var tier = current >= 0 ? _app.Resources.Get<QualityTiers>().Tiers[current].Name : s.Quality ?? "";
                text = Text("settings.quality." + tier.ToLowerInvariant(), tier);
                break;
            case "graphics.backend":
                text = current >= 0 ? Backends()[current] : s.Backend ?? "";
                break;
            default:
                var size = current >= 0 ? Resolutions()[current] : (s.Width ?? _graphicsState?.Config?.Width ?? 0, s.Height ?? _graphicsState?.Config?.Height ?? 0);
                text = $"{size.Item1} × {size.Item2}";
                break;
        }
        c.Value.Get<UiText>().Text = text;
    }

    private List<string> Backends() =>
        _app.Resources.TryGet<ClientBackends>(out var b) ? [.. b.Names] : [ClientBackends.Raylib];

    private List<(int Width, int Height)> Resolutions()
    {
        if (_options.Resolutions is { } fixedList) return [.. fixedList];
        var window = _app.Resources.TryGet<Window>(out var w) ? w : null;
        var monitors = window?.Monitors;
        var (mw, mh) = monitors is { Count: > 0 } ? (monitors[Math.Clamp(window!.MonitorIndex, 0, monitors.Count - 1)].Width, monitors[Math.Clamp(window.MonitorIndex, 0, monitors.Count - 1)].Height) : (1920, 1080);
        return [.. GraphicsSettings.CommonResolutions(mw, mh)];
    }

    private static int IndexOf(IReadOnlyList<int> list, int value)
    {
        for (var i = 0; i < list.Count; i++)
            if (list[i] == value) return i;
        return -1;
    }

    // ---------------------------------------------------------------- bindings

    private sealed class Row
    {
        public Entity Entity, Label;
        public InputAction Action = null!;
        public int Part;
        public readonly List<Cell> Cells = [];
    }

    private sealed class Cell
    {
        public Row Row = null!;
        public Entity Entity;
        public int BindingIndex = -1;
    }

    private void BuildRows()
    {
        if (!_list.IsAlive || !_template.IsAlive || _bindings == null || _rebinder == null) return;
        if (!_template.HasTag<UiHidden>()) _template.AddTag<UiHidden>();
        var actions = _bindings.Actions;
        foreach (var action in actions.All)
        {
            if (!_options.ShowAction(action)) continue;
            var rebindable = new List<int>();
            var parts = 0;
            for (var i = 0; i < action.Bindings.Count; i++)
            {
                if (!action.Bindings[i].IsRebindable) continue;
                rebindable.Add(i);
                parts = Math.Max(parts, action.Bindings[i].PartCount);
            }
            if (rebindable.Count == 0) continue;
            for (var p = 0; p < parts; p++)
            {
                var entity = UiClone.Clone(_template);
                entity.RemoveTag<UiHidden>();
                ref var name = ref entity.Get<Name>();
                name.Value = $"bindings.row.{action.Name}" + (parts > 1 ? "." + p.ToString(CultureInfo.InvariantCulture) : "");
                _list.AddChild(entity);
                var row = new Row { Entity = entity, Label = Named(entity, "label"), Action = action, Part = p };
                for (var k = 0; ; k++)
                {
                    var cellEntity = Named(entity, "binding" + k.ToString(CultureInfo.InvariantCulture));
                    if (!cellEntity.IsAlive) break;
                    row.Cells.Add(new Cell { Row = row, Entity = cellEntity, BindingIndex = k < rebindable.Count ? rebindable[k] : -1 });
                }
                _rows.Add(row);
            }
        }
    }

    private void RefreshRows()
    {
        if (_names == null) return;
        foreach (var row in _rows)
        {
            var action = row.Action;
            var maxParts = 0;
            foreach (var b in action.Bindings) maxParts = Math.Max(maxParts, b.PartCount);
            var label = _names.ActionName(action);
            if (maxParts > 1) label += " " + PartName(action, row.Part);
            SetText(row.Label, label);
            foreach (var cell in row.Cells)
            {
                string text;
                if (cell == _listening) text = Text("settings.listening", "Press a key...");
                else if (cell.BindingIndex < 0 || cell.BindingIndex >= action.Bindings.Count || action.Bindings[cell.BindingIndex].PartCount <= row.Part) text = "";
                else
                {
                    var b = action.Bindings[cell.BindingIndex];
                    text = b.Kind == InputBindingKind.Stick ? _names.GetText(b) : b[row.Part].IsNone ? "" : _names.Get(b[row.Part], b.Pad).Text;
                    if (text.Length == 0) text = Text("settings.unbound", "-");
                }
                SetText(cell.Entity, text);
            }
        }
    }

    private string PartName(InputAction action, int part)
    {
        var kind = InputBindingKind.Single;
        foreach (var b in action.Bindings)
            if (b.PartCount > part) { kind = b.Kind; break; }
        var (key, english) = kind == InputBindingKind.KeyAxis
            ? part == 0 ? ("settings.part.negative", "-") : ("settings.part.positive", "+")
            : part switch
            {
                0 => ("settings.part.left", "Left"),
                1 => ("settings.part.right", "Right"),
                2 => ("settings.part.up", "Up"),
                _ => ("settings.part.down", "Down"),
            };
        return Text(key, english);
    }

    private void Listen(Cell cell)
    {
        var action = cell.Row.Action;
        if (cell.BindingIndex >= action.Bindings.Count || action.Bindings[cell.BindingIndex].PartCount <= cell.Row.Part) return;
        if (action.Bindings[cell.BindingIndex].Kind == InputBindingKind.Stick && cell.Row.Part != 0) return;
        _listening = cell;
        _rebinder!.Begin(action, cell.BindingIndex, cell.Row.Part, _options.Rebind);
        RefreshRows();
    }

    private int BindingsVersion()
    {
        var v = 0;
        foreach (var row in _rows) v = unchecked(v * 31 + row.Action.BindingsVersion);
        return v;
    }

    // ---------------------------------------------------------------- texts

    private void ShowStatus()
    {
        if (!_status.IsAlive || !_status.Has<UiText>()) return;
        var text = "";
        if (_graphicsState?.BackendFallback is { } failed)
            text = Text("settings.fallback", "The {0} renderer didn't start, so the default is used.").Replace("{0}", failed, StringComparison.Ordinal);
        else if (_graphicsState != null && _graphics != null && _graphicsState.PendingRestart(_graphics.Value).Count > 0)
            text = Text("settings.restart", "Some changes apply after a restart.");
        _status.Get<UiText>().Text = text;
    }

    private float BusVolume(string bus) => _audio!.Value.Volume.TryGetValue(bus, out var v) ? v : 1f;

    private string Text(string key, string english) =>
        _app.Resources.TryGet<Localizer>(out var loc) && loc.TryGet(key, out var text) ? text : english;

    /// <summary>Sets the text of <paramref name="e"/>, or of its first descendant with a <see cref="UiText"/>.</summary>
    private static void SetText(Entity e, string text)
    {
        if (!e.IsAlive) return;
        if (e.Has<UiText>())
        {
            ref var t = ref e.Get<UiText>();
            t.Text = text;
            t.Key = null; // the binder's text, not a localization key
            return;
        }
        foreach (var child in e.Children) SetText(child, text);
    }

    private void TrySave(Action save)
    {
        try { save(); }
        catch (IOException e) { _app.Log.LogWarning("Settings couldn't be saved ({Reason})", e.Message); }
    }
}

/// <summary>
/// Copies UI entities for templates such as <c>bindings.row</c>: the UI's own components and tags, <see cref="Name"/>,
/// and the children, recursively. Other components are not copied (a template is plain UI).
/// </summary>
internal static class UiClone
{
    public static Entity Clone(Entity source)
    {
        var copy = source.World.CreateEntity();
        Copy<UiRect>(source, copy);
        Copy<UiPanel>(source, copy);
        Copy<UiImage>(source, copy);
        Copy<UiText>(source, copy);
        Copy<UiButton>(source, copy);
        Copy<UiToggle>(source, copy);
        Copy<UiSlider>(source, copy);
        Copy<UiTextField>(source, copy);
        Copy<UiStack>(source, copy);
        Copy<UiLayoutElement>(source, copy);
        Copy<UiBlocker>(source, copy);
        Copy<UiMask>(source, copy);
        Copy<UiTooltip>(source, copy);
        Copy<UiCanvas>(source, copy);
        Copy<Name>(source, copy);
        if (source.HasTag<UiHidden>()) copy.AddTag<UiHidden>();
        if (source.HasTag<UiDisabled>()) copy.AddTag<UiDisabled>();
        foreach (var child in source.Children) copy.AddChild(Clone(child));
        return copy;
    }

    private static void Copy<T>(Entity from, Entity to) where T : struct, IComponent
    {
        if (from.TryGet<T>(out var c)) to.Add(c);
    }
}

/// <summary>
/// A plain default layout for <see cref="SettingsMenuBinder"/>: panels, text and the standard element names, with no
/// art, so a game can start from it and restyle or replace it. Its labels use localization keys
/// (<c>settings.label.resolution</c>, <c>settings.label.display</c>, <c>settings.label.quality</c>,
/// <c>settings.label.msaa</c>, <c>settings.label.vsync</c>, <c>settings.label.volume.&lt;bus&gt;</c>, <c>settings.apply</c>, <c>settings.revert</c>, <c>settings.defaults</c>) when the
/// given <see cref="Localizer"/> has them, and English otherwise.
/// </summary>
public static class SettingsMenuLayout
{
    /// <summary>
    /// Creates the layout as a centered panel (child of nothing: add it under a <see cref="UiCanvas"/>), with graphics
    /// choices, VSync, volume sliders for <paramref name="buses"/> (default Master, Music, Sfx), the bindings list and the
    /// Apply, Revert and Defaults buttons. Returns its root.
    /// </summary>
    public static Entity Create(World world, IReadOnlyList<string>? buses = null, Localizer? localizer = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        UiText Label(string key, string english, float size = 20, TextAlign align = TextAlign.Center) =>
            localizer != null && localizer.Has(key) ? new UiText("", size, align) { Key = key } : new UiText(english, size, align);
        buses ??= ["Master", "Music", "Sfx"];
        // Two columns at the 1280×720 reference: graphics and audio on the left, the bindings list on the right.
        var root = world.CreateEntity(UiRect.Center(new Vector2(1200, 660)), new UiPanel(new Color(18, 20, 28, 245)),
            new UiStack(UiAxis.Horizontal, 24, controlChildSize: true) { Padding = new Vector4(16) }, new Name("settings"));
        var left = world.CreateEntity(UiRect.Sized(new Vector2(540, 0)), new UiStack(UiAxis.Vertical, 6, controlChildSize: true),
            new UiLayoutElement { PreferredSize = new Vector2(540, 0), Flexible = new Vector2(0, 1) });
        var right = world.CreateEntity(UiRect.Sized(new Vector2(600, 0)), new UiStack(UiAxis.Vertical, 2, controlChildSize: true),
            new UiLayoutElement { PreferredSize = new Vector2(600, 0), Flexible = new Vector2(1, 1) });
        root.AddChild(left);
        root.AddChild(right);

        Entity Line(Entity parent, string label, string english, float height = 32)
        {
            var line = world.CreateEntity(UiRect.Sized(new Vector2(0, height)), new UiStack(UiAxis.Horizontal, 8, controlChildSize: true),
                new UiLayoutElement { PreferredSize = new Vector2(0, height) });
            var text = world.CreateEntity(UiRect.Sized(new Vector2(200, height)), Label(label, english, 20, TextAlign.Left),
                new UiLayoutElement { PreferredSize = new Vector2(200, height) });
            line.AddChild(text);
            parent.AddChild(line);
            return line;
        }

        Entity Button(string? name, string text, float width, float height = 32)
        {
            var b = world.CreateEntity(UiRect.Sized(new Vector2(width, height)), new UiButton(), new UiText(text, 20),
                new UiLayoutElement { PreferredSize = new Vector2(width, height) });
            if (name != null) b.Add(new Name(name));
            return b;
        }

        void Choice(string name, string label, string english)
        {
            var line = Line(left, label, english);
            var choice = world.CreateEntity(UiRect.Sized(new Vector2(300, 32)), new UiStack(UiAxis.Horizontal, 4, controlChildSize: true), new Name(name),
                new UiLayoutElement { PreferredSize = new Vector2(300, 32) });
            choice.AddChild(Button("prev", "<", 36));
            var value = world.CreateEntity(UiRect.Sized(new Vector2(220, 32)), new UiText("", 20), new Name("value"),
                new UiLayoutElement { PreferredSize = new Vector2(220, 32) });
            choice.AddChild(value);
            choice.AddChild(Button("next", ">", 36));
            line.AddChild(choice);
        }

        Choice("graphics.resolution", "settings.label.resolution", "Resolution");
        Choice("graphics.mode", "settings.label.display", "Display");
        Choice("graphics.quality", "settings.label.quality", "Quality");
        Choice("graphics.msaa", "settings.label.msaa", "Anti-aliasing");
        var vsync = Line(left, "settings.label.vsync", "VSync");
        vsync.AddChild(world.CreateEntity(UiRect.Sized(new Vector2(32, 32)), new UiToggle(), new Name("graphics.vsync"),
            new UiLayoutElement { PreferredSize = new Vector2(32, 32) }));
        foreach (var bus in buses)
        {
            var line = Line(left, "settings.label.volume." + bus.ToLowerInvariant(), bus + " volume");
            line.AddChild(world.CreateEntity(UiRect.Sized(new Vector2(300, 24)), new UiSlider(0, 1, 1, 0.05f), new Name("audio." + bus),
                new UiLayoutElement { PreferredSize = new Vector2(300, 24) }));
        }
        var spacer = world.CreateEntity(UiRect.Sized(new Vector2(0, 0)), new UiLayoutElement { Flexible = new Vector2(0, 1) });
        left.AddChild(spacer);
        var status = world.CreateEntity(UiRect.Sized(new Vector2(0, 48)), new UiText("", 18) { Color = new Color(240, 200, 120), Wrap = true }, new Name("status"),
            new UiLayoutElement { PreferredSize = new Vector2(0, 48) });
        left.AddChild(status);
        var buttons = world.CreateEntity(UiRect.Sized(new Vector2(0, 36)), new UiStack(UiAxis.Horizontal, 8, UiAlignment.Center, controlChildSize: true),
            new UiLayoutElement { PreferredSize = new Vector2(0, 36) });
        var apply = Button("apply", "", 120);
        apply.Get<UiText>() = Label("settings.apply", "Apply");
        var revert = Button("revert", "", 120);
        revert.Get<UiText>() = Label("settings.revert", "Revert");
        var defaults = Button("defaults", "", 120);
        defaults.Get<UiText>() = Label("settings.defaults", "Defaults");
        buttons.AddChild(apply);
        buttons.AddChild(revert);
        buttons.AddChild(defaults);
        left.AddChild(buttons);

        var list = world.CreateEntity(UiRect.Sized(new Vector2(0, 0)), new UiStack(UiAxis.Vertical, 2, controlChildSize: true), new Name("bindings.list"),
            new UiLayoutElement { Flexible = new Vector2(1, 1) }, new UiMask());
        var row = world.CreateEntity(UiRect.Sized(new Vector2(0, 28)), new UiStack(UiAxis.Horizontal, 8, controlChildSize: true), new Name("bindings.row"),
            new UiLayoutElement { PreferredSize = new Vector2(0, 28) });
        row.AddChild(world.CreateEntity(UiRect.Sized(new Vector2(220, 28)), new UiText("", 18, TextAlign.Left), new Name("label"),
            new UiLayoutElement { PreferredSize = new Vector2(220, 28) }));
        row.AddChild(Button("binding0", "", 175, 28));
        row.AddChild(Button("binding1", "", 175, 28));
        row.AddTag<UiHidden>();
        list.AddChild(row);
        right.AddChild(list);
        return root;
    }
}

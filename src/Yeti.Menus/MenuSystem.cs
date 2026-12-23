using Microsoft.Extensions.Logging;
using Yeti.Gameplay;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Persistence;
using Yeti.Scenes;
using Yeti.Scripting;
using Yeti.UI;
using Yeti.UI.Settings;

namespace Yeti.Menus;

/// <summary>What the menus share.</summary>
public sealed class MenusConfig
{
    /// <summary>The action that opens the pause menu and closes it again. A game that doesn't define it gets Escape and Start.</summary>
    public string PauseAction { get; set; } = "pause";

    /// <summary>Seconds the screen takes to go dark, and to come back, around a level that loads. 0 for none.</summary>
    [Range(0, SoftMax = 2), Unit(FieldUnit.Seconds)]
    public float Fade { get; set; } = 0.4f;

    /// <summary>The slot games are saved to.</summary>
    public string SaveSlot { get; set; } = GameSaves.DefaultSlot;
}

/// <summary>
/// The game's menus: which screen is open, and what their buttons do, for scripts that want to do the same. A resource added by
/// <see cref="MenusPlugin"/>.
/// </summary>
public sealed class GameMenus
{
    private readonly App _app;
    private readonly MenusConfig _config;
    private readonly PlayerHold _hold;
    private readonly List<Entity> _open = []; // the last one shows
    private bool _stoppedTime;

    internal GameMenus(App app, MenusConfig config)
    {
        _app = app;
        _config = config;
        _hold = app.Resources.Get<PlayerHold>();
    }

    /// <summary>The screen that shows, or a null entity.</summary>
    public Entity Current => _open.Count > 0 ? _open[^1] : default;

    /// <summary>Whether the level that loads next opens its <see cref="ScreenOpens.AtStart"/> screen.</summary>
    internal bool ToMenu { get; set; } = true;

    /// <summary>Opens a screen over the one that shows.</summary>
    public void Open(Entity screen)
    {
        if (!screen.IsAlive || Current == screen) return;
        if (Current.IsAlive) Current.AddTag<UiHidden>();
        _open.Remove(screen);
        _open.Add(screen);
        Refresh();
    }

    /// <summary>Closes the screen that shows and goes back to the one before, if there is one.</summary>
    public void Back()
    {
        if (_open.Count == 0) return;
        if (Current.IsAlive) Current.AddTag<UiHidden>();
        _open.RemoveAt(_open.Count - 1);
        Refresh();
    }

    /// <summary>Closes every screen: the game goes on.</summary>
    public void Close()
    {
        foreach (var screen in _open)
            if (screen.IsAlive) screen.AddTag<UiHidden>();
        _open.Clear();
        Refresh();
    }

    /// <summary>Starts a new game in a level (null: the scene the game is in, from its beginning).</summary>
    public void StartGame(string? scene = null)
    {
        ToMenu = false;
        Go(() => _app.Resources.Get<GameSaves>().Start(scene, Transition));
    }

    /// <summary>Goes on with the saved game. False when there is none.</summary>
    public bool Continue()
    {
        if (!_app.Resources.Get<GameSaves>().Load(_config.SaveSlot, Transition)) return false;
        ToMenu = false;
        Go(static () => { });
        return true;
    }

    /// <summary>Leaves the game for the main menu: the screen that opens at the start of <paramref name="scene"/> (null: the scene the game is in).</summary>
    public void QuitToMenu(string? scene = null)
    {
        ToMenu = true;
        Go(() => _app.Resources.Get<GameSaves>().Start(scene, Transition));
    }

    private SceneTransition? Transition => _config.Fade > 0f ? SceneTransition.Fade(_config.Fade) : null;

    /// <summary>The open screen stays until the level is in, but it doesn't take another press.</summary>
    private void Go(Action load)
    {
        load();
        Leaving = true;
        if (Current.IsAlive) Current.AddTag<UiDisabled>();
    }

    /// <summary>Whether a level is on its way.</summary>
    internal bool Leaving { get; set; }

    /// <summary>The old level is gone, and its screens with it.</summary>
    internal void Forget()
    {
        Leaving = false;
        for (var i = _open.Count - 1; i >= 0; i--)
        {
            if (_open[i].IsAlive) // a persistent one
            {
                _open[i].AddTag<UiHidden>();
                _open[i].RemoveTag<UiDisabled>();
            }
            _open.RemoveAt(i);
        }
        Refresh();
    }

    /// <summary>Shows what is on top, and stops players and time when it says so.</summary>
    private void Refresh()
    {
        while (_open.Count > 0 && !_open[^1].IsAlive) _open.RemoveAt(_open.Count - 1);
        var screen = Current;
        var focus = _app.Resources.Get<UiFocus>();
        if (!screen.IsAlive)
        {
            _hold.Release(this);
            focus.ClearFocus();
        }
        else
        {
            _hold.Hold(this);
            screen.RemoveTag<UiHidden>();
            screen.RemoveTag<UiDisabled>();
            focus.Focus(First(screen), showOutline: focus.ShowOutline); // so a gamepad and the arrow keys work at once
        }
        var stop = false;
        foreach (var open in _open) stop |= open.IsAlive && open.TryGet<MenuScreen>(out var menu) && menu.StopsTime && !UnderStart(open);
        if (stop != _stoppedTime) _app.Time.Paused = _stoppedTime = stop;
    }

    /// <summary>Whether a screen was opened from one that lets the world go on: the settings of the main menu.</summary>
    private bool UnderStart(Entity screen) =>
        _open.Count > 0 && _open[0] != screen && _open[0].IsAlive && _open[0].TryGet<MenuScreen>(out var root) && !root.StopsTime;

    /// <summary>The first button that can be pressed: grey ones are passed over.</summary>
    private static Entity First(Entity element)
    {
        if (element.HasTag<UiHidden>() || element.HasTag<UiDisabled>()) return default;
        if (element.TryGet<UiButton>(out var button) && button.Interactable) return element;
        foreach (var child in element.Children)
            if (First(child) is { IsAlive: true } found) return found;
        return default;
    }
}

/// <summary>Opens the screens at their moment and does what their buttons say.</summary>
internal sealed class MenuSystem(GameMenus menus, MenusConfig config, InputActions actions, UiEvents ui, SettingsMenus settings) : GameSystem
{
    private readonly List<Entity> _pressed = [];
    private readonly Dictionary<Entity, SettingsMenuBinder> _binders = [];
    private Query<MenuScreen> _screens = null!;
    private Query<MenuButton, UiButton> _buttons = null!;
    private Entity _said; // the button that says "Saved" now
    private string? _usual;
    private float _saidFor;
    private bool _running, _started;

    protected override void OnAttach()
    {
        _screens = World.Query<MenuScreen>();
        _buttons = World.Query<MenuButton, UiButton>();
    }

    protected override void OnUpdate()
    {
        var running = !Resources.TryGet<ScriptRunner>(out var scripts) || scripts.Running;
        if (running != _running) // the editor's Play and Stop
        {
            _running = running;
            _started = false;
            menus.ToMenu = true;
            menus.Forget();
            _binders.Clear();
        }
        if (!running) return;
        foreach (ref readonly var e in Resources.Get<SceneManager>().Events)
        {
            if (e.Kind == SceneEventKind.Failed && menus.Leaving) menus.Forget();
            if (e.Kind != SceneEventKind.Loaded || e.Instance != Resources.Get<SceneManager>().Active) continue;
            menus.Forget();
            _binders.Clear();
            _started = false;
        }
        if (!_started && _screens.Count > 0)
        {
            _started = true;
            if (menus.ToMenu && Find(ScreenOpens.AtStart) is { IsAlive: true } first) menus.Open(first);
        }
        SayAgain();
        if (menus.Leaving) return;
        Grey();
        var listening = Bind();
        Keys(listening);
        Press();
    }

    private Entity Find(ScreenOpens when)
    {
        foreach (var chunk in _screens.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                if (chunk.Span1[i].Opens == when) return chunk.Entities[i];
        return default;
    }

    private void Keys(bool listening)
    {
        if (listening) return; // Escape cancels a key that is being chosen
        var pause = actions.TryGet(config.PauseAction, out var action) && action.WasPressed;
        var screen = menus.Current;
        if (!screen.IsAlive)
        {
            if (pause) menus.Open(Find(ScreenOpens.OnPause));
            return;
        }
        if (!pause && !ui.Cancel) return;
        var start = screen.TryGet<MenuScreen>(out var menu) && menu.Opens == ScreenOpens.AtStart;
        if (!start) Leave(screen);
    }

    /// <summary>Leaves a screen for the one before. Settings that weren't applied are taken back.</summary>
    private void Leave(Entity screen)
    {
        foreach (var (panel, binder) in _binders)
            if (panel.IsAlive && IsOn(panel, screen)) binder.Revert();
        menus.Back();
    }

    private void Press()
    {
        foreach (var chunk in _buttons.Chunks)
            foreach (var entity in chunk.Entities)
                if (ui.WasClicked(entity)) _pressed.Add(entity);
        foreach (var button in _pressed)
            if (button.IsAlive) Do(button, button.Get<MenuButton>());
        _pressed.Clear();
    }

    private void Do(Entity button, in MenuButton says)
    {
        switch (says.Does)
        {
            case MenuAction.StartGame: menus.StartGame(says.Scene); break;
            case MenuAction.Continue: menus.Continue(); break;
            case MenuAction.Save:
                if (Resources.Get<GameSaves>().Save(config.SaveSlot)) Say(button, says.Done);
                break;
            case MenuAction.Resume: menus.Close(); break;
            case MenuAction.OpenScreen:
                if (says.Screen.IsAlive) menus.Open(says.Screen);
                else App.Log.LogWarning("The button {Name} opens no screen: choose one in its Menu Button component.", button.TryGet<Name>(out var name) ? name.Value : "");
                break;
            case MenuAction.Back: Leave(menus.Current); break;
            case MenuAction.QuitToMenu: menus.QuitToMenu(says.Scene); break;
            case MenuAction.QuitGame: App.RequestExit(); break;
        }
    }

    /// <summary>Buttons that can't do anything now are grey: Continue without a save, Save while the player is down.</summary>
    private void Grey()
    {
        if (!menus.Current.IsAlive) return;
        var saves = Resources.Get<GameSaves>();
        bool? exists = null;
        foreach (var chunk in _buttons.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var grey = chunk.Span1[i].Does switch
                {
                    MenuAction.Continue => !(exists ??= saves.Exists(config.SaveSlot)),
                    MenuAction.Save => !saves.CanSave,
                    _ => false,
                };
                if (chunk.Span1[i].Does is not (MenuAction.Continue or MenuAction.Save) || chunk.Span2[i].Interactable == !grey) continue;
                chunk.Span2[i].Interactable = !grey;
            }
    }

    // ---------------------------------------------------------------- "Saved"

    private void Say(Entity button, string? done)
    {
        if (string.IsNullOrEmpty(done) || !button.Has<UiText>()) return;
        if (_said != button) (_said, _usual) = (button, button.Get<UiText>().Text);
        button.Get<UiText>().Text = done;
        _saidFor = 1.5f;
    }

    private void SayAgain()
    {
        if (_said == default || (_saidFor -= (float)App.Time.RealDelta) > 0f) return;
        if (_said.IsAlive && _said.Has<UiText>()) _said.Get<UiText>().Text = _usual;
        _said = default;
    }

    // ---------------------------------------------------------------- settings

    /// <summary>Connects the settings of the open screen, once. Returns whether a control is being chosen.</summary>
    private bool Bind()
    {
        var screen = menus.Current;
        if (!screen.IsAlive) return false;
        var listening = false;
        if (Panel(screen) is { IsAlive: true } panel)
        {
            if (!_binders.TryGetValue(panel, out var binder)) _binders[panel] = binder = settings.Bind(panel);
            listening = binder.IsListening;
            if (!Resources.Contains<Settings<GraphicsSettings>>()) NoGraphics(panel);
        }
        return listening;
    }

    private static Entity Panel(Entity element)
    {
        if (element.Has<SettingsPanel>()) return element;
        foreach (var child in element.Children)
            if (Panel(child) is { IsAlive: true } found) return found;
        return default;
    }

    private static bool IsOn(Entity element, Entity screen)
    {
        for (var e = element; e.IsAlive; e = e.Parent)
            if (e == screen) return true;
        return false;
    }

    /// <summary>In the editor the window isn't the game's: say so where the values would be.</summary>
    private static void NoGraphics(Entity element)
    {
        if (element.TryGet<Name>(out var name) && element.Has<UiText>())
        {
            if (name.Value == "value") element.Get<UiText>().Text = "-";
            else if (name.Value == "status") element.Get<UiText>().Text = "Graphics change in the built game, not in the editor.";
        }
        foreach (var child in element.Children) NoGraphics(child);
    }
}

/// <summary>
/// Adds the menus: <see cref="MenuScreen"/>, <see cref="MenuButton"/>, <see cref="SettingsPanel"/> and <see cref="GameMenus"/>, and
/// keeps what the player sets for sound and controls. Add it after <see cref="GameplayPlugin"/> and <see cref="Client.ClientPlugin"/>.
/// For graphics, add <see cref="SavedGraphicsPlugin"/> too, before the client.
/// </summary>
/// <param name="config">Settings; null for the project's, else the defaults.</param>
public sealed class MenusPlugin(MenusConfig? config) : IPlugin
{
    /// <summary>Creates the plugin with the project's settings (<see cref="ProjectPackages"/>), else the defaults.</summary>
    public MenusPlugin() : this(null) { }

    /// <inheritdoc />
    public void Build(App app)
    {
        app.Resources.Require<GameplayEvents>(nameof(MenusPlugin), "Add GameplayPlugin before it.");
        var ui = app.Resources.Require<UiEvents>(nameof(MenusPlugin), "Add ClientPlugin before it, with ClientFeatures.UI.");
        app.Resources.Require<GameSaves>(nameof(MenusPlugin), "Keep GameplayConfig.Saves on, and Core's persistence and scenes.");
        var settings = app.Resources.Insert(ProjectPackages.Settings(app, config, static () => new MenusConfig()));
        var actions = app.Resources.Get<InputActions>();
        app.AddPlugin<Audio.AudioSettingsPlugin>().AddPlugin<SettingsMenuPlugin>();
        if (!app.HasPlugin<InputBindingsPlugin>()) app.AddPlugin(new InputBindingsPlugin());
        app.OnStartup(_ =>
        {
            if (!actions.TryGet(settings.PauseAction, out var _)) actions.Button(settings.PauseAction).Bind(Key.Escape).Bind(GamepadButton.MiddleRight);
        });
        var menus = app.Resources.Insert(new GameMenus(app, settings));
        app.AddSystem(Phase.Update, new MenuSystem(menus, settings, actions, ui, app.Resources.Get<SettingsMenus>()), SystemOrder.Late + 90);
    }
}

/// <summary>
/// Keeps what the player sets for graphics, and opens the window with it (<see cref="GraphicsSettingsPlugin"/>). It has to be there
/// before the window: from the Packages panel it is by itself; in code, add it before <see cref="Client.ClientPlugin"/>.
/// </summary>
public sealed class SavedGraphicsPlugin : IEarlyPlugin
{
    /// <inheritdoc />
    public void Build(App app) => app.AddPlugin<GraphicsSettingsPlugin>();
}

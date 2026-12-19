using System.Collections;
using System.Numerics;
using Microsoft.Extensions.Logging;
using Platformer;
using Yeti;
using Yeti.Input;
using Yeti.Persistence;
using Yeti.Scenes;
using Yeti.Timing;
using Yeti.UI;

/// <summary>What the "autosave" slot holds. Saved when a level starts and on Save &amp; Quit.</summary>
internal sealed class SaveData
{
    /// <summary>The level scene to continue from (it restarts from its beginning).</summary>
    public string Level = "";
    /// <summary>Coins collected before that level started.</summary>
    public int Coins;
    public string Name = "";
}

internal enum Screen { Menu, NewGame, Settings, Playing, Paused }

/// <summary>
/// The game's flow: main menu, new game, settings, levels, pause, win. All screens are persistent UI canvases built once
/// and shown or hidden; levels and the menu backdrop are scenes switched with <see cref="SceneManager"/> fades.
/// </summary>
internal sealed class GameFlow(App app, GameAudio audio, InputAction pause) : GameSystem
{
    public const string MenuScene = "menu.scene.json", SaveSlot = "autosave";
    private static readonly SceneTransition LevelFade = SceneTransition.Fade(0.5f);

    private SceneManager _scenes = null!;
    private SaveGames _saves = null!;
    private Settings<GameSettings> _settings = null!;
    private Level _level = null!;
    private Score _score = null!;
    private UiEvents _ui = null!;
    private UiFocus _focus = null!;
    private Timers _timers = null!;
    private Tweens _tweens = null!;
    private Coroutines _coroutines = null!;

    public Screen Screen { get; private set; } = Screen.Menu;
    public string PlayerName { get; private set; } = "";
    public string CurrentLevelScene { get; private set; } = "";
    private int _banked;            // coins when the current level started
    private string _message = "A Yeti sample";
    private Screen _settingsReturn;
    private SceneInstance _menuLoad, _lastLoad; // _lastLoad: the newest scene load this flow made
    private bool _goalReached;
    private Entity _lastFocus;

    // Screens and widgets.
    public Entity MenuCanvas, NewGameCanvas, SettingsCanvas, PauseCanvas, HudCanvas;
    public Entity PlayButton, ContinueButton, SettingsButton, QuitButton, MessageText;
    public Entity NameField, StartButton, BackButton;
    public Entity MasterSlider, MusicSlider, SfxSlider, FullscreenToggle, VSyncToggle, SettingsBack;
    public Entity ResumeButton, PauseSettingsButton, SaveQuitButton;
    public Entity NameText, CoinText, IntroText;
    private Action<float> _setCoinScale = null!, _setIntroAlpha = null!;
    private int _shownCoins = -1;
    private TweenHandle _introTween;

    protected override void OnAttach()
    {
        var r = app.Resources;
        (_scenes, _saves, _settings) = (r.Get<SceneManager>(), r.Get<SaveGames>(), r.Get<Settings<GameSettings>>());
        (_level, _score, _ui, _focus) = (r.Get<Level>(), r.Get<Score>(), r.Get<UiEvents>(), r.Get<UiFocus>());
        (_timers, _tweens, _coroutines) = (r.Get<Timers>(), r.Get<Tweens>(), r.Get<Coroutines>());
        BuildUi();
        var events = r.Get<GameEvents>();
        events.LevelStarted += OnLevelStarted;
        events.LevelFailed += (scene, reason) => LevelFailed(scene, reason);
        events.GoalReached += () => _goalReached = true; // raised in the fixed step; handled in Update
    }

    private void BuildUi()
    {
        var w = World;
        MenuCanvas = Ui.Screen(w, 10, new Vector2(460, 470), out var menu);
        Ui.Text(menu, "PLATFORMER", 56, new Vector2(400, 70));
        MessageText = Ui.Text(menu, _message, 22, new Vector2(400, 56));
        MessageText.Get<UiText>().Wrap = true;
        PlayButton = Ui.Button(menu, "Play");
        ContinueButton = Ui.Button(menu, "Continue");
        SettingsButton = Ui.Button(menu, "Settings");
        QuitButton = Ui.Button(menu, "Quit");

        NewGameCanvas = Ui.Screen(w, 11, new Vector2(460, 330), out var newGame);
        Ui.Text(newGame, "New game", 40, new Vector2(400, 50));
        Ui.Text(newGame, "Your name", 22, new Vector2(380, 26), TextAlign.Left);
        NameField = Ui.Child(newGame, UiRect.Sized(new Vector2(380, 46)), new UiTextField { Placeholder = "Player", MaxLength = 16 });
        StartButton = Ui.Button(newGame, "Start");
        BackButton = Ui.Button(newGame, "Back");

        SettingsCanvas = Ui.Screen(w, 30, new Vector2(480, 450), out var settings, dim: true);
        var s = _settings.Value;
        Ui.Text(settings, "Settings", 40, new Vector2(400, 50));
        MasterSlider = Ui.Slider(settings, "Master", s.MasterVolume);
        MusicSlider = Ui.Slider(settings, "Music", s.MusicVolume);
        SfxSlider = Ui.Slider(settings, "Effects", s.SfxVolume);
        FullscreenToggle = Ui.Toggle(settings, "Fullscreen", s.Fullscreen);
        VSyncToggle = Ui.Toggle(settings, "VSync", s.VSync);
        SettingsBack = Ui.Button(settings, "Back");

        PauseCanvas = Ui.Screen(w, 20, new Vector2(460, 300), out var paused, dim: true);
        Ui.Text(paused, "Paused", 44, new Vector2(400, 56));
        ResumeButton = Ui.Button(paused, "Resume");
        PauseSettingsButton = Ui.Button(paused, "Settings");
        SaveQuitButton = Ui.Button(paused, "Save & Quit to Menu");

        // The HUD: name top-center (clear of the Debug stats overlay), coins top-right, controls bottom-left, the level
        // intro centered.
        HudCanvas = w.CreateEntity(new UiCanvas());
        HudCanvas.AddTag<Persistent>();
        HudCanvas.AddTag<UiHidden>();
        var hudBack = Ui.Dim;
        NameText = Ui.Child(HudCanvas, UiRect.TopCenter(new Vector2(0, 14), new Vector2(300, 44)), new UiPanel(hudBack));
        NameText.Add(new UiText("", 28));
        CoinText = Ui.Child(HudCanvas, UiRect.TopRight(new Vector2(-16, 14), new Vector2(300, 44)), new UiPanel(hudBack));
        CoinText.Add(new UiText("", 30) { Color = Color.Gold });
        var help = Ui.Child(HudCanvas, UiRect.BottomLeft(new Vector2(0, 0), new Vector2(760, 34)), new UiPanel(hudBack));
        help.Add(new UiText("A/D or arrows: run   Space/W/Up: jump   Esc/Start: pause   (gamepad: stick + A)", 18));
        IntroText = Ui.Child(HudCanvas, UiRect.Center(new Vector2(900, 120), new Vector2(0, -80)), new UiText("", 72));
        _setCoinScale = k => CoinText.Get<UiText>().Size = 30 * k;
        _setIntroAlpha = a => IntroText.Get<UiText>().Color = Color.White.WithAlpha(a);
    }

    /// <summary>Loads the menu backdrop scene; the menu itself shows once it has switched in.</summary>
    public void Start()
    {
        _menuLoad = _lastLoad = _scenes.Load(MenuScene);
        audio.MusicTo(audio.MenuMusic);
    }

    protected override void OnUpdate()
    {
        foreach (var ev in _scenes.Events)
        {
            if (ev.Kind == SceneEventKind.Loaded && ev.Instance == _menuLoad) ShowMenu();
            // A failed load of the newest scene we asked for (superseded ones are expected and ignored).
            else if (ev.Kind == SceneEventKind.Failed && ev.Instance == _lastLoad) SceneFailed(ev.Instance, ev.Path, ev.Error);
        }

        foreach (var click in _ui.Clicked) Click(click.Entity);
        foreach (var change in _ui.ValueChanged) Changed(change.Entity, change.Value);
        foreach (var submit in _ui.Submitted)
            if (submit.Entity == NameField) Click(StartButton);

        switch (Screen)
        {
            case Screen.NewGame when _ui.Cancel: Click(BackButton); break;
            case Screen.Settings when _ui.Cancel: Click(SettingsBack); break;
            case Screen.Paused when _ui.Cancel || pause.WasPressed: Click(ResumeButton); break;
            case Screen.Playing when pause.WasPressed && _level.Active && !_level.Completed && !_scenes.IsTransitioning:
                Pause();
                break;
        }

        if (_goalReached)
        {
            _goalReached = false;
            _coroutines.StopAll(IntroText); // cut a running "Level N" intro short
            _introTween.Cancel();
            IntroText.Get<UiText>().Text = "Level complete!";
            _setIntroAlpha(1);
            Ui.Show(IntroText, true);
            _timers.After(1.6f, NextLevel);
        }

        if (_score.Collected != _shownCoins)
        {
            if (_shownCoins >= 0 && _score.Collected > _shownCoins) _tweens.Tween(1.6f, 1f, 0.45f, Ease.BackOut, _setCoinScale);
            _shownCoins = _score.Collected;
            CoinText.Get<UiText>().Text = $"Coins {_score.Collected}";
        }

        // A blip when keyboard or gamepad navigation moves the focus.
        if (_focus.Focused != _lastFocus)
        {
            if (_focus.Focused.IsAlive && _lastFocus.IsAlive) audio.Ui(audio.MenuMove);
            _lastFocus = _focus.Focused;
        }
    }

    /// <summary>What a click on <paramref name="widget"/> does (also called by the smoke script).</summary>
    public void Click(Entity widget)
    {
        if (widget == default) return;
        audio.Ui(audio.MenuSelect);
        if (widget == PlayButton) Open(Screen.NewGame);
        else if (widget == ContinueButton) Continue();
        else if (widget == SettingsButton || widget == PauseSettingsButton) { _settingsReturn = Screen; Open(Screen.Settings); }
        else if (widget == QuitButton) app.RequestExit();
        else if (widget == StartButton)
        {
            var name = NameField.Get<UiTextField>().Text;
            NewGame(string.IsNullOrWhiteSpace(name) ? "Player" : name.Trim());
        }
        else if (widget == BackButton) Open(Screen.Menu);
        else if (widget == SettingsBack)
        {
            try
            {
                _settings.Save();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                app.Log.LogWarning("Couldn't save the settings: {Error}", e.Message); // they still apply this session
            }
            Open(_settingsReturn);
        }
        else if (widget == ResumeButton) Resume();
        else if (widget == SaveQuitButton)
        {
            Save();
            Resume();
            GoToMenu("Saved. Continue picks up at the start of level " + _level.Number + ".");
        }
    }

    private void Changed(Entity widget, float value)
    {
        var s = _settings.Value;
        if (widget == MasterSlider) s.MasterVolume = value;
        else if (widget == MusicSlider) s.MusicVolume = value;
        else if (widget == SfxSlider) s.SfxVolume = value;
        else if (widget == FullscreenToggle) s.Fullscreen = value != 0;
        else if (widget == VSyncToggle) s.VSync = value != 0;
        else return;
        _settings.NotifyChanged(); // applied at once (GameSettings.Bind); written to disk when the panel closes
    }

    public void NewGame(string name)
    {
        PlayerName = name;
        _score.Collected = 0;
        StartLevel(PlatformerPlugin.Level1);
    }

    public void Continue()
    {
        if (!_saves.TryLoad<SaveData>(SaveSlot, out var save) || save.Level.Length == 0) return;
        PlayerName = save.Name;
        _score.Collected = save.Coins;
        StartLevel(save.Level);
    }

    private void StartLevel(string scene)
    {
        CurrentLevelScene = scene;
        _lastLoad = _scenes.Load(scene, SceneLoadMode.Single, LevelFade);
        audio.MusicTo(audio.LevelMusic);
        Open(Screen.Playing); // the HUD shows once the level has switched in, under the fade
    }

    /// <summary>The level scene switched in and PlatformerPlugin built it (PreUpdate, this frame).</summary>
    private void OnLevelStarted(Level level)
    {
        _banked = _score.Collected;
        Save();
        NameText.Get<UiText>().Text = PlayerName;
        Ui.Show(HudCanvas, true);
        _coroutines.Start(IntroText, LevelIntro($"Level {level.Number}"));
        app.Log.LogInformation("Level {Number} started ({Scene}), {Name}, {Coins} coins", level.Number, CurrentLevelScene, PlayerName, _score.Collected);
    }

    private IEnumerator LevelIntro(string text)
    {
        IntroText.Get<UiText>().Text = text;
        Ui.Show(IntroText, true);
        _introTween = _tweens.Tween(0, 1, 0.5f, Ease.QuadOut, _setIntroAlpha);
        yield return Wait.Seconds(1.5f);
        _introTween = _tweens.Tween(1, 0, 0.6f, Ease.QuadIn, _setIntroAlpha);
        yield return Wait.Seconds(0.6f);
        Ui.Show(IntroText, false);
    }

    private void NextLevel()
    {
        // "Level complete!" stays up through the fade-out; the next level's intro replaces it.
        if (_level.Next.Length > 0)
        {
            StartLevel(_level.Next);
            return;
        }
        _saves.Delete(SaveSlot); // the run is over
        GoToMenu($"You win, {PlayerName}! You collected {_score.Collected} coins.");
    }

    private void GoToMenu(string message)
    {
        _message = message;
        Ui.Show(HudCanvas, false);
        _coroutines.StopAll(IntroText);
        _menuLoad = _lastLoad = _scenes.Load(MenuScene, SceneLoadMode.Single, SceneTransition.Fade(0.6f));
        audio.MusicTo(audio.MenuMusic);
        Screen = Screen.Menu; // the menu canvas shows once the menu scene has switched in
    }

    /// <summary>Writes the save slot; a disk error (full, read-only, locked) is logged and the game goes on.</summary>
    public void Save()
    {
        try
        {
            _saves.Save(SaveSlot, new SaveData { Level = CurrentLevelScene, Coins = _banked, Name = PlayerName });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            app.Log.LogWarning("Couldn't write save slot {Slot}: {Error}", SaveSlot, e.Message);
        }
    }

    public void Pause()
    {
        app.Time.Paused = true; // also pauses the Sfx bus (the torch); music and UI keep playing
        Open(Screen.Paused);
    }

    private void Resume()
    {
        app.Time.Paused = false;
        Open(Screen.Playing);
    }

    /// <summary>A scene load failed: a level goes back to the menu with the reason; a failed menu still shows the menu.</summary>
    private void SceneFailed(SceneInstance instance, string path, string? error)
    {
        app.Log.LogWarning("Scene {Path} failed to load: {Error}", path, error);
        if (instance == _menuLoad)
        {
            _message = "The menu scene didn't load.";
            ShowMenu(); // over whatever is left; the buttons still work
        }
        else LevelFailed(path, error ?? "unknown error");
    }

    /// <summary>A level couldn't start (its scene or its map failed): back to the menu with a message, no save written.</summary>
    private void LevelFailed(string scene, string reason)
    {
        app.Log.LogWarning("Level {Scene} couldn't start ({Reason}); back to the menu", scene, reason);
        GoToMenu($"Couldn't load {Path.GetFileNameWithoutExtension(scene)}. Try again or pick another save.");
    }

    private void ShowMenu()
    {
        MessageText.Get<UiText>().Text = _message;
        Ui.Enable(ContinueButton, _saves.Exists(SaveSlot));
        Open(Screen.Menu);
    }

    private void Open(Screen screen)
    {
        Screen = screen;
        Ui.Show(MenuCanvas, screen == Screen.Menu);
        Ui.Show(NewGameCanvas, screen == Screen.NewGame);
        Ui.Show(SettingsCanvas, screen == Screen.Settings);
        Ui.Show(PauseCanvas, screen == Screen.Paused);
        var first = screen switch
        {
            Screen.Menu => PlayButton,
            // Start, not the name field: a field being edited ignores the gamepad (see README), so gamepad players
            // start as "Player"; keyboard and mouse players click the field (or move up and press Enter) to type.
            Screen.NewGame => StartButton,
            Screen.Settings => MasterSlider,
            Screen.Paused => ResumeButton,
            _ => default,
        };
        if (first.IsAlive) _focus.Focus(first);
        else _focus.ClearFocus();
        _lastFocus = _focus.Focused;
    }
}

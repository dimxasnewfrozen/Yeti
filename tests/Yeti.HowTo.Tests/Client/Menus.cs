using System.Numerics;
using Yeti;
using Yeti.Input;
using Yeti.Scenes;
using Yeti.UI;

namespace MyGame;

/// <summary>A main menu, and a pause menu on Escape. Add it in Program.cs.</summary>
public sealed class MenuPlugin : IPlugin
{
    public const string MenuScene = "menu.scene.json";

    public void Build(App app)
    {
        var pause = app.Resources.Get<InputActions>().Button("pause").Bind(Key.Escape).Bind(GamepadButton.MiddleRight);
        app.AddSystem(Phase.Update, new MenuSystem(pause));
    }
}

public sealed class MenuSystem(InputAction pause) : GameSystem
{
    private Entity _main, _play, _quit, _paused, _resume, _toMenu;

    protected override void OnAttach()
    {
        _main = Screen("My Game", out var column);
        _play = Button(column, "Play");
        _quit = Button(column, "Quit");
        _paused = Screen("Paused", out column);
        _resume = Button(column, "Resume");
        _toMenu = Button(column, "Quit to menu");
        App.OnStartup(_ => ShowMain());
    }

    protected override void OnUpdate()
    {
        var ui = Resources.Get<UiEvents>();
        if (ui.WasClicked(_play))
        {
            Show(_main, false);
            Resources.Get<SceneManager>().Load(GameInfo.StartupScene, SceneLoadMode.Single, SceneTransition.Fade(0.4f));
        }
        else if (ui.WasClicked(_quit)) App.RequestExit();
        else if (ui.WasClicked(_toMenu)) ShowMain();
        else if (ui.WasClicked(_resume) || (pause.WasPressed && _main.HasTag<UiHidden>())) SetPaused(!App.Time.Paused);
    }

    private void ShowMain()
    {
        SetPaused(false);
        Resources.Get<SceneManager>().Load(MenuPlugin.MenuScene);
        Show(_main, true, _play);
    }

    private void SetPaused(bool paused)
    {
        App.Time.Paused = paused; // stops the fixed step and game time; Update and the UI go on
        Show(_paused, paused, _resume);
    }

    private void Show(Entity screen, bool show, Entity focus = default)
    {
        if (!show)
        {
            screen.AddTag<UiHidden>();
            return;
        }
        screen.RemoveTag<UiHidden>();
        Resources.Get<UiFocus>().Focus(focus); // so a gamepad or the arrow keys work at once
    }

    /// <summary>A hidden full-screen canvas with a title over a column. Persistent, so level changes keep it.</summary>
    private Entity Screen(string title, out Entity column)
    {
        var canvas = World.CreateEntity(new UiCanvas { SortOrder = 100 }, new UiPanel(new Color(0, 0, 0, 160)));
        canvas.AddTag<Persistent>();
        canvas.AddTag<UiHidden>();
        column = World.CreateEntity(UiRect.Center(new Vector2(420, 320)), new UiPanel(new Color(20, 24, 34, 240)),
            new UiStack(UiAxis.Vertical, 16, UiAlignment.Center) { Padding = new Vector4(24) });
        canvas.AddChild(column);
        column.AddChild(World.CreateEntity(UiRect.Sized(new Vector2(360, 70)), new UiText(title, 48)));
        return canvas;
    }

    private Entity Button(Entity column, string label)
    {
        var button = World.CreateEntity(UiRect.Sized(new Vector2(300, 52)), new UiButton(), new UiText(label, 26));
        column.AddChild(button);
        return button;
    }
}

# A main menu and a pause menu

**You'll have:** a title screen with Play and Quit, and a pause menu on Escape (or Start) with Resume and Quit to menu. Mouse, keyboard and gamepad all work.

> [!TIP]
> **Create > UI > Main Menu** and **Pause Menu** in YetiEditor make these without code: [Menus and saved games](../menus.md). This page builds them by hand.

It works in any project. The code uses `GameInfo.StartupScene` from the templates as the level to play.

## 1. A backdrop

The menu needs a scene of its own, so that quitting to it removes the level. In YetiEditor choose **File > New Scene...** and type `menu.scene.json`. Add an entity with a camera (`Transform3D` and `Camera3D`, or `Transform2D` and `Camera2D`), and whatever you want behind the menu. Save.

## 2. The menus

Yeti's UI is made of entities: a canvas, a column, buttons. Create `MyGame.Client/Menus.cs`:

```csharp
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
```

## 3. Start in the menu

In `Program.cs`, add the plugin:

```csharp
.AddPlugin<MenuPlugin>()
```

and remove the template's line that loads the level at once, since the menu does that now:

```text
app.OnStartup(a => a.Resources.Get<SceneManager>().Load(GameInfo.StartupScene));
```

**Build & Run.** The menu opens first. Play fades into the level, and Escape pauses it.

## Common mistakes

- **The menu disappears after Play.** A `Single` scene load deletes every root entity without the `Persistent` tag. Tag canvases that must survive.
- **Buttons don't react while paused.** `Time.Paused` stops the fixed step and game time, not `Update`. Read clicks in `Update`, as above, and never in `FixedUpdate`.
- **The camera still turns behind the pause menu.** Check `App.Time.Paused` in code that reads the mouse in `Update`.
- **A gamepad can't reach the buttons.** Nothing has focus. Call `UiFocus.Focus` when a screen opens.

## Next

- A Settings screen: [the settings menu](../settings-and-rebinding.md#the-settings-menu) has the graphics, audio and key bindings ready to bind.
- A Continue button: [Save and load progress](save-and-load.md).
- Fonts, images and other languages: [Game UI](../ui.md) and [Localization](../localization.md). The Platformer sample's `GameFlow.cs` is a bigger menu built the same way.

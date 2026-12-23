# Menus and saved games

A main menu, a pause menu, a settings screen and saved games are the same in most games. The **Menus** package has them ready: screens you make with one click and restyle in the editor, and buttons that start, continue, save and quit. It builds on [ready-made behaviours](gameplay.md) and the [game UI](ui.md).

[Build Forest, chapter 6](build-forest/6-menus.md) makes all of it step by step. To write a menu entirely in code instead, see [A main menu and a pause menu](how-to/menus.md).

## Make one

In YetiEditor:

1. **Create > UI > Main Menu**. The first time, the editor adds the package: **Add and Create**.
2. **Create > UI > Pause Menu** and **Create > UI > Settings**. The **Settings** buttons of the other two open it.
3. Press **Play**.

They are ordinary UI under a canvas each: move, recolour, rename or delete what is in them. A menu shows in the edit view only while it, or something in it, is selected.

## Screens

A canvas becomes a screen with the component `MenuScreen`.

| Field | What it does |
|---|---|
| **Opens** | **AtStart** (a main menu), **OnPause** (Escape, or Start on a gamepad), or **WhenAsked** (a button or a script) |
| **Stops time** | Whether the world stands still behind it |

One screen shows at a time, and leaving it goes back to the one before. While one is open, players stand still, the follow camera lets go of the mouse, and canvases with the component `Hud` hide. The first button has the focus, so keys and gamepads work at once.

A screen that opens at the start belongs to the scene it is in. The menu can be in the level itself, with the world as its backdrop, or in a scene of its own: then set **Scene** on its **New Game** button to the level, and on **Quit to Menu** to the menu's scene.

## Buttons

A `UiButton` with a `MenuButton` does what its **Does** says:

| Does | |
|---|---|
| **StartGame** | A new game, in **Scene** or in the scene the game is in, from its beginning |
| **Continue** | Loads the saved game. Dark while there is none |
| **Save** | Saves the game. Dark while a player is down |
| **Resume** | Closes the menu |
| **OpenScreen**, **Back** | Opens **Screen** over this one, and goes back |
| **QuitToMenu** | Leaves the game for the main menu, without saving |
| **QuitGame** | Closes the program. In the editor it stops **Play** |
| **Nothing** | Only what your script does |

Every press of a button, of a menu or not, also reaches the scripts on it:

```csharp
/// <summary>A button that makes it morning.</summary>
public sealed class MorningButton : Script, IScriptHandler<ButtonPressed>
{
    public Entity Clock;

    public void OnEvent(in ButtonPressed e) => Clock.Get<TimeOfDay>().Hours = 8f;
}
```

## Settings

`SettingsPanel` connects the elements under it to the game's settings by their names, such as `graphics.quality` or `audio.Music`: [the settings menu](settings-and-rebinding.md#the-settings-menu) lists them all. Changes show at once, and **Apply** keeps them. Leaving the screen without it takes them back.

The package adds what is needed to keep the player's graphics, sound and controls, and opens the window with the saved size, mode and backend. In YetiEditor the graphics part does nothing, since the window is the editor's.

## Saved games

`GameSaves` (in `Yeti.Gameplay`, so servers and tests have it too) saves the running game and brings it back:

```csharp
var saves = app.Resources.Get<GameSaves>();
saves.Save();                       // or Save("slot2")
if (saves.Exists()) saves.Load();   // the level comes back, then what the save says
saves.Start("cave.scene.json");     // a new game in a level
```

| Saved | |
|---|---|
| Characters | where they are, which way they look, health, items, their last checkpoint |
| Whoever was defeated, and pickups that were taken | they stay gone |
| Doors | open or closed, and whether the key was used up |
| `TimeOfDay` | the hour |
| [Dialogue variables](dialogue.md#variables-and-saves) | with the Dialogue package: quests, and what people know |

Loading starts the level fresh and puts the save on top. So a level you changed since still loads. A save knows objects by their numbers in the scene file, so names may change and repeat. It doesn't keep what was made while playing (a spawner's copies, projectiles), moving platforms, pickups that come back, and scenes added to the level.

### Your own values

The easiest place for a number or a flag is a dialogue variable. Anything else is a part of its own:

```csharp
public sealed class Score
{
    public int Points { get; set; }
}

public static void SaveTheScore(App app, Score score)
{
    app.Resources.Get<GameSaves>().AddPart("score",
        capture: () => score,
        restore: saved => score.Points = saved?.Points ?? 0); // null: a new game, or an older save
}
```

Call it once the app has started. To leave objects out, put your own `SaveRules` into the resources.

## Change what it does

| To | Do |
|---|---|
| Use another key for pause | Change `pause` in **Window > Input** |
| Change the fade, the slot, or the action that pauses | The form of **Menus** in the Packages panel (`MenusConfig`) |
| Hold the player for something of your own | `PlayerHold.Hold(this)` and `Release(this)`: a cutscene, a map |
| Open and close screens from code | `GameMenus`: `Open`, `Back`, `Close`, `StartGame`, `Continue`, `QuitToMenu` |
| Stay when the game is asked to quit | `App.ExitRequested`: return true to stay |
| Leave saving out | Turn **Saves** off in the Gameplay package's settings |

In code, without the Packages panel:

```csharp
var app = new App(new AppConfig { Name = "My Game" })
    .AddPlugin(new SavedGraphicsPlugin())   // before the client: the window opens with the saved settings
    .AddPlugin(new ClientPlugin())
    .AddPlugin(new GameplayPlugin())
    .AddPlugin(new GameplayClientPlugin())
    .AddPlugin(new MenusPlugin());
```

## See also

- [Settings and rebinding](settings-and-rebinding.md), [Game UI](ui.md), [Save and load progress](how-to/save-and-load.md) in your own format.
- API: [GameSaves](xref:Yeti.Gameplay.GameSaves), [MenuScreen](xref:Yeti.Menus.MenuScreen), [MenuButton](xref:Yeti.Menus.MenuButton), [GameMenus](xref:Yeti.Menus.GameMenus).

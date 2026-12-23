using Yeti.Scenes;
using Yeti.UI;

namespace Yeti.Menus;

/// <summary>When a <see cref="MenuScreen"/> opens.</summary>
public enum ScreenOpens
{
    /// <summary>When a button or a script opens it.</summary>
    WhenAsked,

    /// <summary>When the game starts: a main menu.</summary>
    AtStart,

    /// <summary>When the player presses pause (Escape, or Start on a gamepad): a pause menu.</summary>
    OnPause,
}

/// <summary>
/// Makes a canvas a screen of the game's menus. One shows at a time, and while one does, players stand still and HUDs hide.
/// </summary>
/// <remarks>
/// Its canvas is hidden in the scene (the tag <see cref="UiHidden"/>), and this shows it at the right moment. In the editor it shows
/// while it, or something on it, is selected. Its buttons say what they do with <see cref="MenuButton"/>.
/// </remarks>
[SceneName("yeti.menus.screen")]
public struct MenuScreen : IComponent
{
    /// <summary>When it opens.</summary>
    public ScreenOpens Opens;

    /// <summary>Whether time stands still while it is open. Off, the world goes on behind it.</summary>
    public bool StopsTime;

    /// <summary>A screen that opens when asked, and stops time.</summary>
    public MenuScreen() => StopsTime = true;
}

/// <summary>What a <see cref="MenuButton"/> does.</summary>
public enum MenuAction
{
    /// <summary>Only what a script on it does (<see cref="Gameplay.ButtonPressed"/>).</summary>
    Nothing,

    /// <summary>Starts a new game.</summary>
    StartGame,

    /// <summary>Goes on with the saved game. Grey while there is none.</summary>
    Continue,

    /// <summary>Saves the game.</summary>
    Save,

    /// <summary>Closes the menu, and the game goes on.</summary>
    Resume,

    /// <summary>Opens another screen.</summary>
    OpenScreen,

    /// <summary>Goes back to the screen before.</summary>
    Back,

    /// <summary>Leaves the game for the main menu, without saving.</summary>
    QuitToMenu,

    /// <summary>Closes the program. In the editor it stops Play.</summary>
    QuitGame,
}

/// <summary>Makes a <see cref="UiButton"/> do something every game's menu does.</summary>
/// <remarks>For anything else, choose <see cref="MenuAction.Nothing"/>, or leave this out, and put a script on the button that handles <see cref="Gameplay.ButtonPressed"/>.</remarks>
[SceneName("yeti.menus.button")]
public struct MenuButton : IComponent
{
    /// <summary>What it does.</summary>
    public MenuAction Does;

    /// <summary>The screen it opens.</summary>
    [ShowIf(nameof(Does), MenuAction.OpenScreen)]
    public Entity Screen;

    /// <summary>The scene of the level, or of the main menu. Empty: the scene the game is in, from its beginning.</summary>
    [ShowIf(nameof(Does), MenuAction.StartGame, MenuAction.QuitToMenu)]
    public string? Scene;

    /// <summary>What the button says for a moment once the game is saved.</summary>
    [ShowIf(nameof(Does), MenuAction.Save)]
    public string? Done;

    /// <summary>A button that does <paramref name="does"/>.</summary>
    public MenuButton(MenuAction does)
    {
        Does = does;
        Done = "Saved";
    }

    /// <summary>One that resumes the game.</summary>
    public MenuButton() : this(MenuAction.Resume) { }
}

/// <summary>
/// On the settings of a <see cref="MenuScreen"/>: makes its elements change the game's settings. Which element does what goes by its
/// name, such as <c>graphics.quality</c> or <c>audio.Music</c> (docs: Settings and rebinding).
/// </summary>
/// <remarks>What the player changes shows at once and is kept with Apply. Leaving without it takes it back.</remarks>
[SceneName("yeti.menus.settings")]
public struct SettingsPanel : IComponent;

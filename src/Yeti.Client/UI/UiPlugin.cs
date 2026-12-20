using Yeti.Graphics;
using Yeti.Input;

namespace Yeti.UI;

/// <summary>
/// Retained game UI built on entities (D-027): layout, widgets, pointer and focus interaction, and the
/// <see cref="ScreenFade"/> overlay. <see cref="Client.ClientPlugin"/> adds it, so games don't need to.
/// </summary>
/// <remarks>
/// <para>Adds the resources <see cref="UiEvents"/>, <see cref="UiFocus"/>, <see cref="UiTheme"/>,
/// <see cref="UiOnScreenKeyboard"/>, <see cref="ScreenFade"/>, <see cref="UiWorldSpace"/>, <see cref="UiSlotGrids"/> and
/// <see cref="FloatingText"/>, and the input actions <see cref="Navigate"/> (Vector2: arrows, WASD, left stick; the d-pad
/// is read directly), <see cref="Submit"/> (Enter, Space, gamepad A) and <see cref="Cancel"/> (Escape, gamepad B),
/// and for the <see cref="UiOnScreenKeyboard"/> <see cref="KeyboardDelete"/> (gamepad X), <see cref="KeyboardShift"/>
/// (gamepad Y) and <see cref="KeyboardDone"/> (gamepad Start), unless the game defined actions with those names first.
/// Rebind them through <c>InputActions</c>; they are in the conflict group <c>"ui"</c> (<see cref="InputAction.ConflictGroup"/>)
/// unless the game set another. The on-screen keyboard moves with <see cref="Navigate"/> (and the d-pad),
/// types the selected key with <see cref="Submit"/> and closes with <see cref="Cancel"/>. While it is open the UI
/// captures gamepads from gameplay, so these actions keep reading them (<see cref="InputAction.IgnoresGamepadCapture"/>,
/// which the UI manages on them: off while someone else, such as the editor, has the gamepads).</para>
/// <para>Frame order:</para>
/// <list type="bullet">
/// <item><see cref="Phase.First"/>: pointer hit test against last frame's layout; sets
/// <c>InputDevices.MouseCapturedByUI</c> while the pointer is over a blocking element (or drags a widget) and
/// <c>KeyboardCapturedByUI</c> while a text field is being edited, before actions are evaluated.</item>
/// <item><see cref="Phase.PreUpdate"/>: clicks, drags, navigation and text editing fill <see cref="UiEvents"/>.</item>
/// <item><see cref="Phase.PostUpdate"/>: <see cref="FloatingText"/> entries age (late); then, last, the layout resolves
/// <see cref="UiText.Key"/>s through the <c>Localizer</c> (when <c>LocalizationPlugin</c> is added), projects
/// <see cref="UiWorldAnchor"/>s and writes <see cref="UiComputedRect"/>.</item>
/// <item><see cref="Phase.RenderUI"/>: canvases (with <see cref="FloatingText"/> among them, at its
/// <see cref="FloatingText.CanvasOrder"/>) draw after <c>Draw.Screen</c>'s replay, sorted by
/// <see cref="UiCanvas.SortOrder"/> then hierarchy order (parents before children), then the focus outline, then the
/// <see cref="ScreenFade"/>. Editor overlays draw above all of it.</item>
/// </list>
/// <para>UI entities use plain-data components only, so they save and load in scenes; the computed and interaction
/// state (<see cref="UiComputedRect"/>, <see cref="UiInteractable"/>) is transient.</para>
/// </remarks>
public sealed class UiPlugin : IPlugin
{
    /// <summary>Name of the Vector2 action that moves focus.</summary>
    public const string Navigate = "ui.navigate";

    /// <summary>Name of the button action that activates the focused widget.</summary>
    public const string Submit = "ui.submit";

    /// <summary>Name of the button action reported as <see cref="UiEvents.Cancel"/>; it also closes the on-screen keyboard.</summary>
    public const string Cancel = "ui.cancel";

    /// <summary>Name of the button action that deletes the character before the caret from the on-screen keyboard (default gamepad X).</summary>
    public const string KeyboardDelete = "ui.keyboard.delete";

    /// <summary>Name of the button action that toggles Shift on the on-screen keyboard (default gamepad Y).</summary>
    public const string KeyboardShift = "ui.keyboard.shift";

    /// <summary>Name of the button action that finishes editing from the on-screen keyboard, like its Done key (default gamepad Start).</summary>
    public const string KeyboardDone = "ui.keyboard.done";

    /// <inheritdoc />
    public void Build(App app)
    {
        var frame = app.Resources.Insert(new UiFrame()); // internal type: the editor reads the laid-out nodes for picking
        var capture = new UiCapture();
        var events = app.Resources.Insert(new UiEvents());
        var focus = app.Resources.Insert(new UiFocus());
        var theme = app.Resources.Insert(new UiTheme());
        var fade = app.Resources.Insert(new ScreenFade());
        var keyboard = app.Resources.Insert(new UiOnScreenKeyboard());
        var worldSpace = app.Resources.Insert(new UiWorldSpace());
        var grids = app.Resources.Insert(new UiSlotGrids());
        var floating = app.Resources.Insert(new FloatingText());
        var links = new UiLinkHits();
        var tooltip = new UiTooltipState();
        const string fix = "They come from Core's InputPlugin: keep DefaultPlugins.Input in AppConfig.DefaultPlugins (or add your own "
            + "InputPlugin through AppConfig.EarlyPlugins), or leave game UI out by clearing ClientFeatures.UI in WindowConfig.Features.";
        var devices = app.Resources.Require<InputDevices>("UiPlugin (ClientFeatures.UI)", fix);
        var actions = app.Resources.Require<InputActions>("UiPlugin (ClientFeatures.UI)", fix);

        if (!actions.TryGet(Navigate, out var navigate))
            navigate = actions.Vector2(Navigate)
                .BindKeys(Key.Left, Key.Right, Key.Up, Key.Down)
                .BindKeys(Key.A, Key.D, Key.W, Key.S)
                .BindStick(GamepadStick.Left);
        if (!actions.TryGet(Submit, out var submit))
            submit = actions.Button(Submit).Bind(Key.Enter).Bind(Key.KeypadEnter).Bind(Key.Space).Bind(GamepadButton.RightFaceDown);
        if (!actions.TryGet(Cancel, out var cancel))
            cancel = actions.Button(Cancel).Bind(Key.Escape).Bind(GamepadButton.RightFaceRight);
        // Gamepad only: a keyboard user types with the keyboard (Backspace, Shift and Enter work in the field directly).
        if (!actions.TryGet(KeyboardDelete, out var delete))
            delete = actions.Button(KeyboardDelete).Bind(GamepadButton.RightFaceLeft);
        if (!actions.TryGet(KeyboardShift, out var shift))
            shift = actions.Button(KeyboardShift).Bind(GamepadButton.RightFaceUp);
        if (!actions.TryGet(KeyboardDone, out var done))
            done = actions.Button(KeyboardDone).Bind(GamepadButton.MiddleRight);
        var ui = new UiActions(navigate, submit, cancel, delete, shift, done);
        // M21: the UI's actions conflict only among themselves when players rebind (unless the game grouped them itself).
        foreach (var action in (ReadOnlySpan<InputAction>)[navigate, submit, cancel, delete, shift, done])
            if (action.ConflictGroup.Length == 0) action.ConflictGroup = "ui";

        app.AddSystem(Phase.First, new UiPointerSystem(frame, focus, capture, devices, keyboard, ui, links), SystemOrder.Late); // after the backend's poll
        app.AddSystem(Phase.PreUpdate, new UiInteractionSystem(frame, focus, events, capture, devices, ui, keyboard, grids, links, tooltip, theme));
        // D-027: the scene manager's transition fade drives the screen fade (drawn above game UI, below the editor).
        if (app.Resources.TryGet<Yeti.Scenes.SceneManager>(out var scenes))
            app.AddSystem(Phase.PostUpdate, new SceneFadeSystem(scenes, fade), SystemOrder.Late);
        app.AddSystem(Phase.PostUpdate, new FloatingTextUpdateSystem(floating), SystemOrder.Late);
        app.OnStartup(a =>
        {
            var window = a.Resources.Get<Window>();
            var fonts = a.Resources.Get<Fonts>();
            var textures = a.Resources.Get<Textures>();
            var batch = a.Resources.TryGet<Batch2D>(out var b) ? b : a.Resources.Insert(new Batch2D()); // M19 S6: 2D on the device
            var rich = a.Resources.TryGet<RichText>(out var r) ? r : new RichText(fonts, textures, batch);
            a.Resources.TryGet<Cameras>(out var cameras);
            a.Resources.TryGet<Yeti.Localization.Localizer>(out var localizer); // optional: LocalizationPlugin
            a.AddSystem(Phase.PostUpdate, new UiLayoutSystem(frame, window, new FontTextMeasure(fonts, rich), cameras, worldSpace, localizer), SystemOrder.Final);
            var floatingRenderer = cameras != null ? new FloatingTextRenderer(floating, cameras, fonts, rich, window, batch) : null;
            a.AddSystem(Phase.RenderUI, new UiRenderSystem(frame, focus, theme, fade, capture, devices,
                textures, fonts, window, keyboard, rich, grids, links, tooltip, floatingRenderer, batch), SystemOrder.Final);
        });
    }
}

/// <summary>Copies the scene manager's transition fade into <see cref="ScreenFade"/> each frame.</summary>
internal sealed class SceneFadeSystem(Yeti.Scenes.SceneManager scenes, ScreenFade fade) : GameSystem
{
    private bool _driving;

    protected override void OnUpdate()
    {
        // Only take over the fade while a transition runs, so games can still use ScreenFade themselves.
        if (scenes.IsTransitioning || scenes.TransitionAlpha > 0)
        {
            fade.Color = scenes.TransitionColor;
            fade.Alpha = scenes.TransitionAlpha;
            _driving = true;
        }
        else if (_driving)
        {
            fade.Alpha = 0;
            _driving = false;
        }
    }
}

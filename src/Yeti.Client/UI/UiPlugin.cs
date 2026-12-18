using Yeti.Graphics;
using Yeti.Input;

namespace Yeti.UI;

/// <summary>
/// Retained game UI built on entities (D-027): layout, widgets, pointer and focus interaction, and the
/// <see cref="ScreenFade"/> overlay. <see cref="Client.ClientPlugin"/> adds it, so games don't need to.
/// </summary>
/// <remarks>
/// <para>Adds the resources <see cref="UiEvents"/>, <see cref="UiFocus"/>, <see cref="UiTheme"/>,
/// <see cref="UiOnScreenKeyboard"/> and <see cref="ScreenFade"/>, and the input actions <see cref="Navigate"/> (Vector2: arrows, WASD, left stick; the d-pad
/// is read directly), <see cref="Submit"/> (Enter, Space, gamepad A) and <see cref="Cancel"/> (Escape, gamepad B),
/// unless the game defined actions with those names first. Rebind them through <c>InputActions</c>.</para>
/// <para>Frame order:</para>
/// <list type="bullet">
/// <item><see cref="Phase.First"/>: pointer hit test against last frame's layout; sets
/// <c>InputDevices.MouseCapturedByUI</c> while the pointer is over a blocking element (or drags a widget) and
/// <c>KeyboardCapturedByUI</c> while a text field is being edited, before actions are evaluated.</item>
/// <item><see cref="Phase.PreUpdate"/>: clicks, drags, navigation and text editing fill <see cref="UiEvents"/>.</item>
/// <item><see cref="Phase.PostUpdate"/> (last): layout writes <see cref="UiComputedRect"/>.</item>
/// <item><see cref="Phase.RenderUI"/>: canvases draw after <c>Draw.Screen</c>'s replay, sorted by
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

    /// <summary>Name of the button action reported as <see cref="UiEvents.Cancel"/>.</summary>
    public const string Cancel = "ui.cancel";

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

        app.AddSystem(Phase.First, new UiPointerSystem(frame, focus, capture, devices, keyboard), SystemOrder.Late); // after the backend's poll
        app.AddSystem(Phase.PreUpdate, new UiInteractionSystem(frame, focus, events, capture, devices, navigate, submit, cancel, keyboard));
        // D-027: the scene manager's transition fade drives the screen fade (drawn above game UI, below the editor).
        if (app.Resources.TryGet<Yeti.Scenes.SceneManager>(out var scenes))
            app.AddSystem(Phase.PostUpdate, new SceneFadeSystem(scenes, fade), SystemOrder.Late);
        app.OnStartup(a =>
        {
            var window = a.Resources.Get<Window>();
            var fonts = a.Resources.Get<Fonts>();
            a.AddSystem(Phase.PostUpdate, new UiLayoutSystem(frame, window, new FontTextMeasure(fonts)), SystemOrder.Final);
            a.AddSystem(Phase.RenderUI, new UiRenderSystem(frame, focus, theme, fade, capture, devices,
                a.Resources.Get<Textures>(), fonts, window, keyboard), SystemOrder.Final);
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

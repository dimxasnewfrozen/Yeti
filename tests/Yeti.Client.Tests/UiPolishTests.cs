using System.Numerics;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Samples;
using Yeti.Testing;
using Yeti.UI;

namespace Yeti.Client.Tests;

/// <summary>
/// M15 UI and window polish without a window: labels sized to their text, the gamepad on-screen keyboard, focus
/// without the outline, the window's close request, and the samples' <c>--window</c> flag.
/// </summary>
public class UiPolishTests
{
    // ---------------------------------------------------------------- SizeToText

    /// <summary>Half the line height per character, one line per newline-separated line.</summary>
    private sealed class FakeMeasure : IUiTextMeasure
    {
        public readonly List<float> Sizes = [];

        public Vector2 Measure(Font font, string text, float size)
        {
            Sizes.Add(size);
            var lines = text.Split('\n');
            return new Vector2(lines.Max(l => l.Length) * size * 0.5f, lines.Length * size);
        }
    }

    private static App LayoutApp(Vector2 window, IUiTextMeasure measure)
    {
        var app = new App();
        app.AddSystem(Phase.PostUpdate, new UiLayoutSystem(new UiFrame(), new Window("t", (int)window.X, (int)window.Y), measure));
        app.Startup();
        return app;
    }

    private static Entity Child(Entity parent, UiRect rect, params IComponent[] more)
    {
        var e = parent.World.CreateEntity(rect);
        foreach (var c in more) Add(e, c);
        parent.AddChild(e);
        return e;
    }

    private static void Add(Entity e, IComponent c)
    {
        switch (c)
        {
            case UiText t: e.Add(t); break;
            case UiStack s: e.Add(s); break;
            default: throw new NotSupportedException(c.GetType().Name);
        }
    }

    private static Rect Computed(Entity e) => e.Get<UiComputedRect>().Rect;

    [Fact]
    public void A_label_sized_to_its_text_keeps_its_pivot_point_and_others_keep_their_rect()
    {
        var measure = new FakeMeasure();
        var app = LayoutApp(new Vector2(800, 600), measure);
        var canvas = app.World.CreateEntity(new UiCanvas { Mode = UiScaleMode.ConstantPixel });
        var sized = Child(canvas, UiRect.Center(new Vector2(100, 50)), new UiText("Hello", 20) { SizeToText = true });
        var fixedSize = Child(canvas, UiRect.Center(new Vector2(100, 50)), new UiText("Hello", 20));
        var corner = Child(canvas, UiRect.TopLeft(new Vector2(10, 10), new Vector2(5, 5)), new UiText("ab\nabcd", 10) { SizeToText = true });
        var empty = Child(canvas, UiRect.Center(new Vector2(100, 50)), new UiText("", 20) { SizeToText = true });
        app.Update(1.0 / 60);

        Assert.Equal(new Rect(375, 290, 50, 20), Computed(sized));     // 5 chars x 10, centered where the rect was
        Assert.Equal(new Rect(350, 275, 100, 50), Computed(fixedSize)); // the default: the rect decides
        Assert.Equal(new Rect(10, 10, 20, 20), Computed(corner));      // top-left pivot stays; widest line, two lines
        Assert.Equal(new Rect(400, 300, 0, 0), Computed(empty));
    }

    [Fact]
    public void Sized_labels_measure_at_the_drawn_pixel_size_and_size_a_stack_s_children()
    {
        var measure = new FakeMeasure();
        var app = LayoutApp(new Vector2(2560, 1440), measure); // canvas scale 2
        var canvas = app.World.CreateEntity(new UiCanvas());
        var stack = Child(canvas, UiRect.TopLeft(Vector2.Zero, new Vector2(400, 400)), new UiStack(UiAxis.Vertical, spacing: 4));
        var a = Child(stack, UiRect.Sized(new Vector2(300, 100)), new UiText("abcd", 20) { SizeToText = true });
        var b = Child(stack, UiRect.Sized(new Vector2(300, 100)), new UiText("ab", 10) { SizeToText = true });
        app.Update(1.0 / 60);

        Assert.Contains(40f, measure.Sizes); // 20 units at scale 2: measured in drawn pixels
        Assert.Equal(new Rect(0, 0, 80, 40), Computed(a));      // 40 x 20 units
        Assert.Equal(new Rect(0, 48, 20, 20), Computed(b));     // after a's 20 units + 4 spacing, 10 x 10 units
    }

    [Fact]
    public void FitToSize_keeps_the_pivot_point()
    {
        Assert.Equal(new Rect(15, 20, 10, 10), UiLayoutSystem.FitToSize(new Rect(10, 10, 20, 20), new Vector2(0.5f, 1f), new Vector2(10, 10)));
    }

    // ---------------------------------------------------------------- on-screen keyboard (pure)

    [Fact]
    public void Keyboard_selection_wraps_in_a_row_and_keeps_its_place_across_rows()
    {
        var k = new UiOnScreenKeyboard { Rows = ["abcd", "ef"] };
        k.Open();
        Assert.Equal((0, 0, 3), (k.Row, k.Column, k.RowCount));
        k.Move(new Vector2(-1, 0));
        Assert.Equal(3, k.Column); // wrapped to 'd'
        k.Move(new Vector2(0, 1));
        Assert.Equal((1, 1), (k.Row, k.Column)); // the right half of "ef"
        k.Move(new Vector2(0, 1));
        Assert.Equal((2, 3), (k.Row, k.Column)); // the special row (Shift, Space, Backspace, Done): its right half
        k.Move(new Vector2(0, 1));
        Assert.Equal(2, k.Row); // stops at the last row
        k.Move(new Vector2(0, -1));
        k.Move(new Vector2(0, -1));
        k.Move(new Vector2(0, -1));
        Assert.Equal(0, k.Row);

        Assert.Equal(OnScreenKeyKind.Character, k.KeyAt(0, 1, out var c));
        Assert.Equal('b', c);
        k.Shifted = true;
        k.KeyAt(0, 1, out c);
        Assert.Equal('B', c);
        Assert.Equal(OnScreenKeyKind.Space, k.KeyAt(2, 1, out c));
        Assert.Equal(' ', c);
        Assert.Equal(OnScreenKeyKind.Done, k.KeyAt(2, 3, out _));
        Assert.Throws<ArgumentException>(() => k.Rows = ["abc", ""]);
    }

    [Fact]
    public void Keyboard_layout_sits_at_the_bottom_and_hit_tests_its_keys()
    {
        var k = new UiOnScreenKeyboard { Rows = ["ab"], KeySize = 50 };
        k.Layout(new Vector2(800, 600), 1f);
        var area = k.Area;
        Assert.Equal(600f, area.Bottom, 1e-3f);
        Assert.Equal(400f, area.X + area.Width / 2, 1e-3f); // centered
        Assert.False(k.HitTest(k.KeyRect(0, 1).Center, out _, out _)); // closed: nothing to hit
        k.Open();
        Assert.True(k.HitTest(k.KeyRect(0, 1).Center, out var row, out var column));
        Assert.Equal((0, 1), (row, column));
        Assert.True(k.HitTest(k.KeyRect(1, 3).Center, out row, out column));
        Assert.Equal((1, 3), (row, column));
        Assert.False(k.HitTest(new Vector2(400, 10), out _, out _));
        // A narrow window shrinks the keys to fit.
        k.Layout(new Vector2(200, 600), 2f);
        Assert.True(k.Area.Width <= 200f);
    }

    // ---------------------------------------------------------------- on-screen keyboard (with the UI systems)

    private static TestApp UiTestApp(out Entity field)
    {
        Entity made = default;
        var t = TestApp.Create(app =>
        {
            var window = new Window("t", 800, 600);
            var assets = app.Resources.Get<Yeti.Assets.AssetServer>();
            app.Resources.Insert(window);
            app.Resources.Insert(new Textures(window, assets));
            app.Resources.Insert(new Fonts(window, assets));
            app.AddPlugin(new UiPlugin());
            var canvas = app.World.CreateEntity(new UiCanvas { Mode = UiScaleMode.ConstantPixel });
            made = app.World.CreateEntity(UiRect.Center(new Vector2(200, 40)), new UiTextField());
            canvas.AddChild(made);
        });
        field = made;
        t.Step(); // the first layout
        return t;
    }

    private static void Pad(TestApp t, GamepadButton button)
    {
        t.Input.Press(button);
        t.Step();
        t.Input.Release(button);
        t.Step();
    }

    [Fact]
    public void A_gamepad_types_into_a_text_field_through_the_on_screen_keyboard()
    {
        using var t = UiTestApp(out var field);
        var focus = t.Get<UiFocus>();
        var keyboard = t.Get<UiOnScreenKeyboard>();
        var devices = t.Get<InputDevices>();
        var events = t.Get<UiEvents>();

        t.Input.Press(GamepadButton.RightFaceDown); // A: focuses the field and starts editing, from a gamepad
        t.Step();
        Assert.True(focus.IsEditing && focus.Focused == field);
        Assert.True(keyboard.IsOpen);
        t.Input.Release(GamepadButton.RightFaceDown);
        t.Step();
        Assert.True(devices.GamepadCapturedByUI); // game actions don't see the pad while it types

        Pad(t, GamepadButton.RightFaceDown);  // '1'
        Pad(t, GamepadButton.LeftFaceRight);  // to '2'
        Pad(t, GamepadButton.RightFaceDown);
        Assert.Equal("12", field.Get<UiTextField>().Text);
        Pad(t, GamepadButton.RightFaceLeft);  // X: delete
        Assert.Equal("1", field.Get<UiTextField>().Text);
        Pad(t, GamepadButton.RightFaceUp);    // Y: Shift
        Pad(t, GamepadButton.LeftFaceDown);   // to 'w'
        Pad(t, GamepadButton.RightFaceDown);
        Assert.Equal("1W", field.Get<UiTextField>().Text);

        t.Input.Press(GamepadButton.MiddleRight); // Start: done
        t.Step();
        Assert.True(events.TryGetSubmitted(field, out var submitted));
        Assert.Equal("1W", submitted);
        Assert.False(focus.IsEditing);
        Assert.False(keyboard.IsOpen);
        t.Input.Release(GamepadButton.MiddleRight);
        t.Step();
        Assert.False(devices.GamepadCapturedByUI);
    }

    [Fact]
    public void B_closes_the_keyboard_and_a_mouse_click_on_a_field_doesn_t_open_it()
    {
        using var t = UiTestApp(out var field);
        var focus = t.Get<UiFocus>();
        var keyboard = t.Get<UiOnScreenKeyboard>();
        Pad(t, GamepadButton.RightFaceDown);
        Assert.True(keyboard.IsOpen);
        Pad(t, GamepadButton.RightFaceRight); // B
        Assert.False(keyboard.IsOpen);
        Assert.False(focus.IsEditing);

        t.Input.MoveMouse(new Vector2(400, 300)).Press(MouseButton.Left);
        t.Step(2);
        t.Input.Release(MouseButton.Left);
        t.Step();
        Assert.True(focus.IsEditing);
        Assert.False(keyboard.IsOpen); // Mode.Gamepad: the mouse user has a keyboard

        keyboard.Mode = OnScreenKeyboardMode.Never;
        focus.ClearFocus();
        Pad(t, GamepadButton.RightFaceDown);
        Assert.True(focus.IsEditing);
        Assert.False(keyboard.IsOpen);
    }

    [Fact]
    public void The_on_screen_keyboard_follows_rebound_and_game_defined_actions()
    {
        Entity field = default;
        using var t = TestApp.Create(app =>
        {
            // A game defines one of the keyboard actions itself, before the UI: the UI uses it as it is.
            app.Resources.Get<InputActions>().Button(UiPlugin.KeyboardDone).Bind(GamepadButton.LeftTrigger1);
            var window = new Window("t", 800, 600);
            var assets = app.Resources.Get<Yeti.Assets.AssetServer>();
            app.Resources.Insert(window);
            app.Resources.Insert(new Textures(window, assets));
            app.Resources.Insert(new Fonts(window, assets));
            app.AddPlugin(new UiPlugin());
            var canvas = app.World.CreateEntity(new UiCanvas { Mode = UiScaleMode.ConstantPixel });
            field = app.World.CreateEntity(UiRect.Center(new Vector2(200, 40)), new UiTextField());
            canvas.AddChild(field);
        });
        t.Step();
        var actions = t.Get<InputActions>();
        var keyboard = t.Get<UiOnScreenKeyboard>();
        var focus = t.Get<UiFocus>();
        // Rebind at runtime: type with the right trigger, delete with the left trigger, move with the right stick.
        actions.Get(UiPlugin.Submit).ClearBindings().Bind(GamepadButton.RightTrigger2);
        actions.Get(UiPlugin.KeyboardDelete).ClearBindings().Bind(GamepadButton.LeftTrigger2);
        actions.Get(UiPlugin.KeyboardShift).ClearBindings().Bind(GamepadButton.RightThumb);
        actions.Get(UiPlugin.Cancel).ClearBindings().Bind(GamepadButton.MiddleLeft);
        Assert.Equal(1, actions.Get(UiPlugin.KeyboardDone).BindingCount); // the game's own, not replaced

        Pad(t, GamepadButton.RightTrigger2); // opens the field and the keyboard
        Assert.True(keyboard.IsOpen && focus.IsEditing);
        Pad(t, GamepadButton.RightFaceDown);  // the old A: nothing now
        Assert.Equal("", field.Get<UiTextField>().Text ?? "");
        Pad(t, GamepadButton.RightTrigger2);  // '1'
        Pad(t, GamepadButton.RightTrigger2);  // '1'
        Pad(t, GamepadButton.RightFaceLeft);  // the old X: nothing
        Assert.Equal("11", field.Get<UiTextField>().Text);
        Pad(t, GamepadButton.LeftTrigger2);   // delete
        Assert.Equal("1", field.Get<UiTextField>().Text);
        Pad(t, GamepadButton.RightThumb);     // Shift
        Assert.True(keyboard.Shifted);
        Pad(t, GamepadButton.RightFaceRight); // the old B: still open
        Assert.True(keyboard.IsOpen);
        Pad(t, GamepadButton.MiddleRight);    // the default Start isn't bound: the game's Done is
        Assert.True(focus.IsEditing);
        Pad(t, GamepadButton.LeftTrigger1);   // the game's Done
        Assert.False(focus.IsEditing);
        Assert.False(keyboard.IsOpen);
        Assert.Equal("1", field.Get<UiTextField>().Text);

        // Cancel, rebound, closes it.
        focus.Focus(field, edit: true);
        keyboard.Open();
        t.Step();
        Pad(t, GamepadButton.MiddleLeft);
        Assert.False(keyboard.IsOpen);
    }

    [Fact]
    public void An_action_reads_captured_gamepads_only_when_it_ignores_gamepad_capture()
    {
        using var t = TestApp.Create(_ => { });
        var actions = t.Get<InputActions>();
        var plain = actions.Button("plain").Bind(GamepadButton.RightFaceDown);
        var ui = actions.Button("ui").Bind(GamepadButton.RightFaceDown).Bind(Key.Space);
        ui.IgnoresGamepadCapture = true;
        var devices = t.Get<InputDevices>();
        devices.GamepadCapturedByUI = true;
        devices.KeyboardCapturedByUI = true;
        t.Input.Press(GamepadButton.RightFaceDown);
        t.Step();
        Assert.False(plain.IsDown);
        Assert.True(ui.IsDown);
        t.Input.Release(GamepadButton.RightFaceDown).Press(Key.Space);
        t.Step();
        Assert.False(ui.IsDown); // keys stay captured
    }

    [Fact]
    public void Focus_can_skip_the_outline()
    {
        using var t = UiTestApp(out var field);
        var focus = t.Get<UiFocus>();
        focus.Focus(field, edit: true, showOutline: false);
        Assert.True(focus.IsEditing);
        Assert.False(focus.ShowOutline);
        focus.Focus(field);
        Assert.True(focus.ShowOutline);
    }

    // ---------------------------------------------------------------- window close request

    [Fact]
    public void Close_requests_go_through_the_handlers_which_may_cancel()
    {
        var window = new Window("t", 800, 600);
        Assert.True(window.ConfirmClose(null)); // no handlers: close

        var asked = 0;
        var keepOpen = true;
        window.CloseRequested += r => { asked++; r.Cancel = keepOpen; };
        window.CloseRequested += r => r.Cancel = false; // can't overrule the first handler's cancel
        window.CloseRequested += _ => throw new InvalidOperationException("a broken handler");
        Assert.False(window.ConfirmClose(null));
        keepOpen = false;
        Assert.True(window.ConfirmClose(null)); // the request is reset each time; a throwing handler doesn't cancel
        Assert.Equal(2, asked);

        Assert.False(window.TakeCloseRequest());
        window.RequestClose();
        Assert.True(window.TakeCloseRequest());
        Assert.False(window.TakeCloseRequest());
    }

    [Fact]
    public void A_close_flag_asks_once_when_it_turns_on_whether_the_backend_clears_it_or_latches_it()
    {
        // GLFW (what Raylib-cs ships): the flag is on for one frame per click.
        var glfw = new Yeti.Client.CloseEdge();
        Assert.Equal([false, true, false, false, true, false], new[] { false, true, false, false, true, false }.Select(glfw.Rose));
        // SDL / RGFW: latched after the first close; a cancelled close isn't asked again every frame.
        var latched = new Yeti.Client.CloseEdge();
        Assert.Equal([false, true, false, false, false], new[] { false, true, true, true, true }.Select(latched.Rose));
    }

    // ---------------------------------------------------------------- --window WxH

    [Fact]
    public void The_window_flag_sets_an_exact_pixel_size()
    {
        var config = new WindowConfig { Width = 1280, Height = 720 };
        Assert.Same(config, WindowArgs.Apply(config, ["--smoke", "3"]));
        var sized = WindowArgs.Apply(config, ["--window", "1920x1080"]);
        Assert.Equal((1920, 1080, false), (sized.Width, sized.Height, sized.ScaleWithDpi));
        Assert.True(WindowArgs.TryParse("640X480", out var w, out var h) && (w, h) == (640, 480));
        Assert.False(WindowArgs.TryParse("640", out _, out _));
        Assert.False(WindowArgs.TryParse("0x480", out _, out _));
        Assert.False(WindowArgs.TryParse("-640x480", out _, out _));
        Assert.Throws<ArgumentException>(() => WindowArgs.Apply(config, ["--window"]));
        Assert.Throws<ArgumentException>(() => WindowArgs.Apply(config, ["--window", "big"]));
    }

    [Fact]
    public void The_backend_flag_picks_raylib_sdl3_or_vulkan()
    {
        var config = new WindowConfig { Width = 1280, Height = 720 };
        Assert.Null(WindowArgs.ParseBackend(["--smoke", "3"]));
        Assert.Null(WindowArgs.Apply(config, []).Backend); // null: the engine's default (M23b B0a: native Vulkan, SDL3 on macOS)
        Assert.Equal("raylib", WindowArgs.Apply(config, ["--backend", "raylib"]).Backend?.Name); // raylib only on request
        Assert.Equal("sdl3", WindowArgs.Apply(config, ["--backend", "SDL3"]).Backend?.Name);
        var both = WindowArgs.Apply(config, ["--backend", "sdl3", "--window", "800x600"]);
        Assert.Equal(("sdl3", 800, 600), (both.Backend?.Name, both.Width, both.Height));
        Assert.Throws<ArgumentException>(() => WindowArgs.Apply(config, ["--backend"]));
        Assert.Equal("vulkan", WindowArgs.Apply(config, ["--backend", "Vulkan"]).Backend?.Name);
        Assert.Throws<ArgumentException>(() => WindowArgs.Apply(config, ["--backend", "d3d12"]));
        Assert.Equal(0, WindowArgs.Apply(config, ["--msaa", "0"]).MsaaSamples);
        Assert.Equal(4, WindowArgs.Apply(config, ["--smoke", "3"]).MsaaSamples);
        Assert.Throws<ArgumentException>(() => WindowArgs.Apply(config, ["--msaa", "x"]));
    }

    [Fact]
    public void The_backend_guide_examples_compile()
    {
        // docs/guides/backends.md: opting in, and moving the shader cache.
        var useSdl3 = true;
        var config = new WindowConfig
        {
            Width = 1280,
            Height = 720,
            Backend = Yeti.Backend.Sdl3.Sdl3Backend.Create(), // leave it out (null) for raylib
        };
        var chosen = config with { Backend = useSdl3 ? Yeti.Backend.Sdl3.Sdl3Backend.Create() : null };
        var cached = new WindowConfig
        {
            Backend = Yeti.Backend.Sdl3.Sdl3Backend.Create(),
            ShaderCacheDirectory = Path.Combine(AppContext.BaseDirectory, "shader-cache"), // next to the game instead
        };
        Assert.Equal(("sdl3", "sdl3", "sdl3"), (config.Backend.Name, chosen.Backend?.Name, cached.Backend.Name));
    }
}

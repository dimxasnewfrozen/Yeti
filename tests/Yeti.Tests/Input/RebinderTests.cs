using Yeti.Input;
using Yeti.Localization;
using Yeti.Testing;

namespace Yeti.Tests.Input;

/// <summary>M21 SR2: listening for a new control, conflicts, and display names.</summary>
public class RebinderTests
{
    private static (TestApp Test, InputAction Jump, InputAction Fire, InputRebinder Rebinder) Create()
    {
        var test = TestApp.Create();
        var actions = test.Get<InputActions>();
        var jump = actions.Button("jump").Bind(Key.Space).Bind(GamepadButton.RightFaceDown);
        var fire = actions.Button("fire").Bind(Key.F);
        return (test, jump, fire, test.Get<InputRebinder>());
    }

    [Fact]
    public void The_next_new_press_is_heard_and_never_reaches_actions()
    {
        var (test, jump, fire, rebinder) = Create();
        using var owner = test;
        test.Input.Press(Key.Enter); // held from the menu press that started listening
        test.Step();
        rebinder.Begin(jump, 0, 0);
        Assert.True(rebinder.IsListening);

        test.Step();
        Assert.Null(rebinder.Result); // Enter is still held: not a new press
        test.Input.Press(Key.J);
        test.Step();
        var result = Assert.IsType<RebindResult>(rebinder.Result);
        Assert.False(result.Cancelled);
        Assert.Equal(InputControl.Of(Key.J), result.Control);
        Assert.Equal(InputControl.Of(Key.Space), result.Previous);
        Assert.Empty(result.Conflicts);
        Assert.False(rebinder.IsListening);
        Assert.Equal(InputControl.Of(Key.Space), jump.Bindings[0].A); // the rebinder never changes bindings itself

        rebinder.Apply(result);
        test.Step();
        Assert.Null(rebinder.Result); // one frame only
        Assert.False(jump.IsDown);    // J is still held from the capture: no press until it is released
        test.Input.Release(Key.J).Release(Key.Enter);
        test.Step();
        test.Input.Press(Key.J);
        test.Step();
        Assert.True(jump.WasPressed);
        Assert.False(fire.IsDown);
    }

    [Fact]
    public void Escape_cancels_and_listening_hides_input_from_gameplay()
    {
        var (test, jump, _, rebinder) = Create();
        using var owner = test;
        var menu = test.Get<InputActions>().Button("menu").Bind(Key.Escape);
        RebindResult? completed = null;
        rebinder.Completed += r => completed = r;
        rebinder.Begin(jump, 0, 0);
        test.Input.Press(Key.Space);
        test.Step();
        Assert.True(rebinder.Result!.Value.Control == InputControl.Of(Key.Space)); // same control as before: no conflicts
        Assert.False(jump.IsDown);
        test.Input.Release(Key.Space);
        test.Step();

        rebinder.Begin(jump, 0, 0);
        test.Input.Press(Key.Escape);
        test.Step();
        Assert.True(rebinder.Result!.Value.Cancelled);
        Assert.True(completed!.Value.Cancelled);
        Assert.False(menu.WasPressed); // the cancel press is taken by the rebinder

        rebinder.Begin(jump, 0, 0);
        rebinder.Cancel();
        Assert.True(rebinder.Result!.Value.Cancelled);
        Assert.False(rebinder.IsListening);
    }

    [Fact]
    public void Conflicts_in_the_same_group_are_reported_and_swapped_on_apply()
    {
        var (test, jump, fire, rebinder) = Create();
        using var owner = test;
        rebinder.Begin(jump, 0, 0);
        test.Input.Press(Key.F);
        test.Step();
        var result = rebinder.Result!.Value;
        Assert.Equal([new InputConflict(fire, 0, 0)], result.Conflicts);
        rebinder.Apply(result, ConflictResolution.Swap);
        Assert.Equal(InputControl.Of(Key.F), jump.Bindings[0].A);
        Assert.Equal(InputControl.Of(Key.Space), fire.Bindings[0].A);

        // Another group doesn't conflict.
        fire.ConflictGroup = "vehicle";
        rebinder.Begin(jump, 0, 0);
        test.Input.Release(Key.F);
        test.Step();
        test.Input.Press(Key.Space);
        test.Step();
        Assert.Empty(rebinder.Result!.Value.Conflicts);
    }

    [Fact]
    public void Axes_count_past_the_threshold_with_their_direction_and_must_start_at_rest()
    {
        var (test, jump, _, rebinder) = Create();
        using var owner = test;
        test.Input.SetAxis(GamepadAxis.RightX, 0.9f); // already pushed when listening starts
        test.Step();
        rebinder.Begin(jump, 1, 0, new RebindOptions { Devices = InputDeviceMask.Gamepad });
        test.Step();
        Assert.Null(rebinder.Result);
        test.Input.SetAxis(GamepadAxis.LeftY, -0.4f); // below the threshold
        test.Step();
        Assert.Null(rebinder.Result);
        test.Input.SetAxis(GamepadAxis.LeftY, -0.8f);
        test.Step();
        Assert.Equal(InputControl.Of(GamepadAxis.LeftY, AxisDirection.Negative), rebinder.Result!.Value.Control);
    }

    [Fact]
    public void Device_filter_exclusions_and_stick_targets_skip_controls_that_do_not_fit()
    {
        var (test, _, _, rebinder) = Create();
        using var owner = test;
        var move = test.Get<InputActions>().Vector2("move").BindStick(GamepadStick.Left);
        rebinder.Begin(move, 0, 0);
        test.Input.Press(Key.Q).Press(GamepadButton.RightFaceUp); // a stick takes axes only
        test.Step();
        Assert.True(rebinder.IsListening);
        test.Input.SetAxis(GamepadAxis.RightX, 1f);
        test.Step();
        rebinder.Apply(rebinder.Result!.Value);
        Assert.Equal(InputBinding.Stick(GamepadStick.Right), move.Bindings[0]);

        var jump = test.Get<InputActions>().Get("jump");
        rebinder.Begin(jump, 0, 0, new RebindOptions { Devices = InputDeviceMask.Keyboard, Excluded = [InputControl.Of(Key.W)] });
        test.Input.Press(MouseButton.Left).Press(Key.W);
        test.Step();
        Assert.True(rebinder.IsListening);
        test.Input.Press(Key.X);
        test.Step();
        Assert.Equal(InputControl.Of(Key.X), rebinder.Result!.Value.Control);
    }

    [Fact]
    public void Begin_on_a_missing_binding_throws()
    {
        var (test, jump, _, rebinder) = Create();
        using var owner = test;
        Assert.Throws<ArgumentOutOfRangeException>(() => rebinder.Begin(jump, 4, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => rebinder.Begin(jump, 0, 1));
    }

    [Fact]
    public void Display_names_follow_the_device_and_the_pad_layout()
    {
        using var test = TestApp.Create();
        var names = test.Get<InputNames>();
        Assert.Equal(new InputGlyph("Space", "key.space"), names.Get(InputControl.Of(Key.Space)));
        Assert.Equal("Left Ctrl", names.Get(InputControl.Of(Key.LeftControl)).Text);
        Assert.Equal("Num 7", names.Get(InputControl.Of(Key.Keypad7)).Text);
        Assert.Equal("[", names.Get(InputControl.Of(Key.LeftBracket)).Text);
        Assert.Equal(new InputGlyph("Right Mouse", "mouse.right"), names.Get(InputControl.Of(MouseButton.Right)));

        var a = InputControl.Of(GamepadButton.RightFaceDown);
        Assert.Equal(new InputGlyph("South Button", "pad.generic.south"), names.Get(a));
        test.Input.Press(GamepadButton.LeftFaceUp);
        test.Step();
        test.Get<InputDevices>().SetGamepadLayout(0, GamepadLayout.PlayStation);
        Assert.Equal(new InputGlyph("Cross", "pad.ps.cross"), names.Get(a));
        test.Get<InputDevices>().SetGamepadLayout(0, GamepadLayout.Nintendo);
        Assert.Equal("B", names.Get(a).Text);
        names.LayoutOverride = GamepadLayout.Xbox;
        Assert.Equal(new InputGlyph("A", "pad.xbox.a"), names.Get(a));
        Assert.Equal(new InputGlyph("Left Stick Up", "pad.xbox.ls.up"), names.Get(InputControl.Of(GamepadAxis.LeftY, AxisDirection.Negative)));
        Assert.Equal("RT", names.Get(InputControl.Of(GamepadAxis.RightTrigger)).Text);
        Assert.Equal(new InputGlyph("D-pad Left", "pad.xbox.dpad.left"), names.Get(InputControl.Of(GamepadButton.LeftFaceLeft)));
        Assert.Equal("Left Arrow", names.Get(InputControl.Of(Key.Left)).Text); // not to be mistaken for a pad direction
        Assert.Equal("Down Arrow", names.Get(InputControl.Of(Key.Down)).Text);

        var actions = test.Get<InputActions>();
        var move = actions.Vector2("move").BindKeys(Key.A, Key.D, Key.W, Key.S).BindStick(GamepadStick.Left);
        Assert.Equal("W/A/S/D", names.GetText(move, 0));
        Assert.Equal("Left Stick", names.GetText(move, 1));
        Assert.Equal("", names.GetText(move, 2));
        move.SetControl(0, 2, InputControl.None);
        Assert.Equal("A/S/D", names.GetText(move, 0));
    }

    [Theory]
    [InlineData("forest.fast-time", "Fast time")]
    [InlineData("jump", "Jump")]
    [InlineData("ui.move_left", "Move left")]
    [InlineData("a.b.", "B")]
    [InlineData(".", ".")]
    public void Action_names_without_a_display_name_read_as_their_last_segment(string name, string shown) =>
        Assert.Equal(shown, InputNames.Humanize(name));

    [Fact]
    public void Pad_names_fall_back_to_a_layout_free_string_key()
    {
        using var test = TestApp.Create(app => app.AddPlugin(new LocalizationPlugin()));
        var table = new StringTable("de");
        table.Set("input.pad.dpad.left", "Steuerkreuz links");
        table.Set("input.pad.ls.up", "Linker Stick hoch");
        table.Set("input.pad.ls", "Linker Stick");
        table.Set("input.pad.ps.dpad.left", "PS links");
        test.Get<Localizer>().AddTable(table);
        test.Get<Localizer>().SetLocale("de");
        var names = test.Get<InputNames>();
        foreach (var layout in new[] { GamepadLayout.Xbox, GamepadLayout.Nintendo, GamepadLayout.Generic })
        {
            names.LayoutOverride = layout;
            Assert.Equal("Steuerkreuz links", names.Get(InputControl.Of(GamepadButton.LeftFaceLeft)).Text);
            Assert.Equal("Linker Stick hoch", names.Get(InputControl.Of(GamepadAxis.LeftY, AxisDirection.Negative)).Text);
        }
        names.LayoutOverride = GamepadLayout.PlayStation;
        Assert.Equal("PS links", names.Get(InputControl.Of(GamepadButton.LeftFaceLeft)).Text); // the layout's own key wins
        var move = test.Get<InputActions>().Vector2("move").BindStick(GamepadStick.Left);
        Assert.Equal("Linker Stick", names.GetText(move, 0));
    }

    [Fact]
    public void Display_names_use_the_string_tables_then_the_keyboard_layout()
    {
        using var test = TestApp.Create(app => app.AddPlugin(new LocalizationPlugin()));
        var loc = test.Get<Localizer>();
        var table = new StringTable("en");
        table.Set("input.key.space", "Leertaste");
        table.Set("action.jump", "Springen");
        loc.AddTable(table);
        var names = test.Get<InputNames>();
        Assert.Equal("Leertaste", names.Get(InputControl.Of(Key.Space)).Text);

        names.KeyNames = key => key == Key.W ? "Z" : null; // AZERTY
        Assert.Equal("Z", names.Get(InputControl.Of(Key.W)).Text);
        Assert.Equal("key.w", names.Get(InputControl.Of(Key.W)).IconKey);
        Assert.Equal("Leertaste", names.Get(InputControl.Of(Key.Space)).Text);

        var jump = test.Get<InputActions>().Button("jump").Bind(Key.Space);
        Assert.Equal("Jump", names.ActionName(jump));
        jump.DisplayName = "action.jump";
        Assert.Equal("Springen", names.ActionName(jump));
    }
}

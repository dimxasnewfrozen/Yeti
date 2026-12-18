using System.Numerics;
using Yeti.Input;
using Yeti.Systems;
using Yeti.Testing;

namespace Yeti.Tests.Input;

public class InputActionTests
{
    [Fact]
    public void Every_app_has_input_resources()
    {
        var app = new App();
        Assert.True(app.HasPlugin<InputPlugin>());
        Assert.NotNull(app.Resources.Get<InputDevices>());
        Assert.NotNull(app.Resources.Get<InputActions>());
    }

    [Fact]
    public void Key_drives_button_pressed_held_released()
    {
        // Migrated to Yeti.Testing (M14): TestInput writes the devices after BeginFrame, like a backend.
        using var test = TestApp.Create();
        var jump = test.Get<InputActions>().Button("jump").Bind(Key.Space);

        test.Step();
        Assert.False(jump.IsDown);

        test.Input.Press(Key.Space);
        test.Step();
        Assert.True(jump.IsDown);
        Assert.True(jump.WasPressed);
        Assert.False(jump.WasReleased);
        Assert.Equal(1f, jump.Value);

        test.Step();                             // held: backend reports no change
        Assert.True(jump.IsDown);
        Assert.False(jump.WasPressed);

        test.Input.Release(Key.Space);
        test.Step();
        Assert.False(jump.IsDown);
        Assert.True(jump.WasReleased);
        Assert.Equal(0f, jump.Value);

        test.Step();
        Assert.False(jump.WasReleased);
    }

    [Fact]
    public void Button_ors_key_mouse_and_gamepad()
    {
        using var test = TestApp.Create();
        var fire = test.Get<InputActions>().Button("fire").Bind(Key.F).Bind(MouseButton.Left).Bind(GamepadButton.RightFaceDown);

        test.Input.Press(MouseButton.Left);
        test.Step();
        Assert.True(fire.WasPressed);
        test.Input.Press(GamepadButton.RightFaceDown);
        test.Step();
        Assert.True(fire.IsDown);
        Assert.False(fire.WasPressed);           // already down via the mouse
        test.Input.Release(MouseButton.Left);
        test.Step();
        Assert.True(fire.IsDown);                // still held on the pad
    }

    [Fact]
    public void Trigger_bound_to_button_presses_above_half()
    {
        var h = new InputTestHarness();
        var shoot = h.Actions.Button("shoot").Bind(GamepadAxis.RightTrigger);
        h.Start();

        h.Write(d => { d.SetGamepadConnected(1, true); d.SetGamepadAxis(1, GamepadAxis.RightTrigger, 0.4f); }).Frame();
        Assert.False(shoot.IsDown);
        h.Write(d => d.SetGamepadAxis(1, GamepadAxis.RightTrigger, 0.6f)).Frame();
        Assert.True(shoot.WasPressed);
    }

    [Fact]
    public void Press_in_frame_without_fixed_steps_is_seen_once_by_next_step()
    {
        var h = new InputTestHarness();
        var jump = h.Actions.Button("jump").Bind(Key.Space);
        var seen = new List<bool>();
        h.App.AddSystem(Phase.FixedUpdate, new ActionSystem(() => seen.Add(jump.WasPressedFixed)));
        h.Start();

        h.Write(d => d.SetKey(Key.Space, true)).Frame(0);
        Assert.True(jump.WasPressed);
        Assert.Empty(seen);

        h.Frame(0);                              // still no step: the edge stays latched
        Assert.Empty(seen);

        h.Frame(1);
        Assert.Equal([true], seen);
        h.Frame(2);
        Assert.Equal([true, false, false], seen);
    }

    [Fact]
    public void Press_in_frame_with_three_fixed_steps_is_seen_only_on_first()
    {
        var h = new InputTestHarness();
        var jump = h.Actions.Button("jump").Bind(Key.Space);
        var pressed = new List<bool>();
        var released = new List<bool>();
        h.App.AddSystem(Phase.FixedUpdate, new ActionSystem(() =>
        {
            pressed.Add(jump.WasPressedFixed);
            released.Add(jump.WasReleasedFixed);
        }));
        h.Start();

        h.Write(d => d.SetKey(Key.Space, true)).Frame(3);
        Assert.Equal([true, false, false], pressed);

        h.Write(d => d.SetKey(Key.Space, false)).Frame(3);
        Assert.Equal([false, false, false, true, false, false], released);
    }

    private static (InputTestHarness h, InputAction jump, List<bool> seen) PausableJump()
    {
        var h = new InputTestHarness();
        var jump = h.Actions.Button("jump").Bind(Key.Space);
        var seen = new List<bool>();
        h.App.AddSystem(Phase.FixedUpdate, new ActionSystem(() => seen.Add(jump.WasPressedFixed)));
        h.Start();
        return (h, jump, seen);
    }

    [Fact]
    public void Press_while_paused_never_reaches_fixed_update_after_unpause()
    {
        var (h, jump, seen) = PausableJump();
        h.App.Time.Paused = true;

        h.Write(d => d.SetKey(Key.Space, true));
        h.App.Update(0.1);
        Assert.True(jump.WasPressed);            // menus still see the edge while paused
        h.App.Update(0.1);
        h.Write(d => d.SetKey(Key.Space, false));
        h.App.Update(0.1);
        Assert.True(jump.WasReleased);
        Assert.Empty(seen);

        h.App.Time.Paused = false;
        h.Frame(3);
        Assert.Equal([false, false, false], seen);
    }

    [Fact]
    public void Press_still_pending_when_pausing_is_dropped()
    {
        var (h, _, seen) = PausableJump();
        h.Write(d => d.SetKey(Key.Space, true)).Frame(0);   // latched, no step yet
        h.App.Time.Paused = true;
        h.App.Update(0.1);
        h.App.Time.Paused = false;
        h.Frame(1);
        Assert.Equal([false], seen);
    }

    [Fact]
    public void Press_on_step_once_frame_is_seen_by_that_step()
    {
        var (h, _, seen) = PausableJump();
        h.App.Time.Paused = true;

        h.Write(d => d.SetKey(Key.Space, true));
        h.App.Time.StepOnce();
        h.App.Update(0.1);
        Assert.Equal([true], seen);

        h.App.Time.StepOnce();
        h.App.Update(0.1);
        Assert.Equal([true, false], seen);
    }

    [Fact]
    public void Press_on_unpause_frame_is_seen()
    {
        var (h, _, seen) = PausableJump();
        h.App.Time.Paused = true;
        h.App.Update(0.1);

        h.App.Time.Paused = false;
        h.Write(d => d.SetKey(Key.Space, true)).Frame(0);   // unpaused frame without a step: stays latched
        h.Frame(2);
        Assert.Equal([true, false], seen);
    }

    [Fact]
    public void Axis_key_pair_and_gamepad_axis_largest_magnitude_wins()
    {
        var h = new InputTestHarness();
        var steer = h.Actions.Axis("steer").BindKeys(negative: Key.Left, positive: Key.Right).Bind(GamepadAxis.LeftX);
        h.Start();

        h.Write(d => d.SetKey(Key.Left, true)).Frame();
        Assert.Equal(-1f, steer.Value);
        Assert.True(steer.IsDown);

        h.Write(d => d.SetKey(Key.Right, true)).Frame();   // both keys cancel
        Assert.Equal(0f, steer.Value);

        h.Write(d => { d.SetGamepadConnected(0, true); d.SetGamepadAxis(0, GamepadAxis.LeftX, 0.575f); }).Frame();
        Assert.Equal(0.5f, steer.Value, 5);                // (0.575 - 0.15) / 0.85

        h.Write(d => { d.SetKey(Key.Right, false); }).Frame(); // keys: -1 beats stick 0.5
        Assert.Equal(-1f, steer.Value);

        h.Write(d => { d.SetKey(Key.Left, false); d.SetGamepadAxis(0, GamepadAxis.LeftX, 0.1f); }).Frame();
        Assert.Equal(0f, steer.Value);                     // inside axis deadzone
        Assert.False(steer.IsDown);
    }

    [Fact]
    public void Vector_keyboard_diagonal_is_normalised_and_y_down()
    {
        var h = new InputTestHarness();
        var move = h.Actions.Vector2("move").BindKeys(left: Key.A, right: Key.D, up: Key.W, down: Key.S);
        h.Start();

        h.Write(d => d.SetKey(Key.W, true)).Frame();
        Assert.Equal(new Vector2(0, -1), move.Vector);

        h.Write(d => d.SetKey(Key.D, true)).Frame();
        var s = MathF.Sqrt(0.5f);
        Assert.Equal(s, move.Vector.X, 5);
        Assert.Equal(-s, move.Vector.Y, 5);
        Assert.Equal(1f, move.Value, 5);
    }

    [Fact]
    public void Vector_sums_keys_and_stick_and_clamps_to_unit_length()
    {
        var h = new InputTestHarness();
        var move = h.Actions.Vector2("move").BindKeys(Key.A, Key.D, Key.W, Key.S).BindStick(GamepadStick.Left);
        h.Start();

        h.Write(d =>
        {
            d.SetKey(Key.D, true);
            d.SetGamepadConnected(0, true);
            d.SetGamepadAxis(0, GamepadAxis.LeftY, 1f);
        }).Frame();
        Assert.Equal(1f, move.Vector.Length(), 5);
        Assert.Equal(move.Vector.X, move.Vector.Y, 5);     // (1,1) normalised
    }

    [Fact]
    public void Stick_radial_deadzone_zeroes_small_and_rescales_large()
    {
        var h = new InputTestHarness();
        var look = h.Actions.Vector2("look").BindStick(GamepadStick.Right);
        h.Start();

        h.Write(d =>
        {
            d.SetGamepadConnected(0, true);
            d.SetGamepadAxis(0, GamepadAxis.RightX, 0.1f);
            d.SetGamepadAxis(0, GamepadAxis.RightY, 0.1f);  // length 0.141 < 0.15
        }).Frame();
        Assert.Equal(Vector2.Zero, look.Vector);

        h.Write(d => { d.SetGamepadAxis(0, GamepadAxis.RightX, 0.16f); d.SetGamepadAxis(0, GamepadAxis.RightY, 0f); }).Frame();
        Assert.InRange(look.Vector.X, 0.005f, 0.02f);      // just outside starts near 0

        h.Write(d => d.SetGamepadAxis(0, GamepadAxis.RightX, -1f)).Frame();
        Assert.Equal(-1f, look.Vector.X, 5);               // full tilt still reaches 1

        h.Actions.StickDeadzone = 0f;
        h.Write(d => d.SetGamepadAxis(0, GamepadAxis.RightX, 0.1f)).Frame();
        Assert.Equal(0.1f, look.Vector.X, 5);
    }

    [Fact]
    public void Any_pad_binding_reads_all_pads_specific_pad_reads_one()
    {
        var h = new InputTestHarness();
        var any = h.Actions.Button("any").Bind(GamepadButton.RightFaceDown);
        var p1 = h.Actions.Button("p1").Bind(GamepadButton.RightFaceDown, pad: 0);
        var p2 = h.Actions.Button("p2").Bind(GamepadButton.RightFaceDown, pad: 1);
        h.Start();

        h.Write(d =>
        {
            d.SetGamepadConnected(0, true);
            d.SetGamepadConnected(1, true);
            d.SetGamepadButton(1, GamepadButton.RightFaceDown, true);
        }).Frame();
        Assert.True(any.IsDown);
        Assert.False(p1.IsDown);
        Assert.True(p2.IsDown);
    }

    [Fact]
    public void Disconnected_pad_is_ignored()
    {
        var h = new InputTestHarness();
        var jump = h.Actions.Button("jump").Bind(GamepadButton.RightFaceDown);
        var steer = h.Actions.Axis("steer").Bind(GamepadAxis.LeftX, pad: 2);
        h.Start();

        h.Write(d =>
        {
            d.SetGamepadButton(3, GamepadButton.RightFaceDown, true);   // never connected
            d.SetGamepadAxis(2, GamepadAxis.LeftX, 1f);
        }).Frame();
        Assert.False(jump.IsDown);
        Assert.Equal(0f, steer.Value);

        h.Write(d => { d.SetGamepadConnected(2, true); d.SetGamepadAxis(2, GamepadAxis.LeftX, 1f); }).Frame();
        Assert.Equal(1f, steer.Value);

        h.Write(d => d.SetGamepadConnected(2, false)).Frame();       // disconnect clears state
        Assert.Equal(0f, steer.Value);
        Assert.Equal(0f, h.Devices.GetGamepadAxis(2, GamepadAxis.LeftX));
    }

    [Fact]
    public void Duplicate_action_name_throws()
    {
        var actions = new App().Resources.Get<InputActions>();
        actions.Button("jump");
        Assert.Throws<ArgumentException>(() => actions.Axis("jump"));
        Assert.Equal(1, actions.Count);
    }

    [Fact]
    public void Lookup_and_clear_bindings()
    {
        var h = new InputTestHarness();
        var jump = h.Actions.Button("jump").Bind(Key.Space);
        Assert.Same(jump, h.Actions.Get("jump"));
        Assert.True(h.Actions.TryGet("jump", out var found));
        Assert.Same(jump, found);
        Assert.False(h.Actions.TryGet("x", out _));
        Assert.Throws<KeyNotFoundException>(() => h.Actions.Get("x"));
        h.Start();

        h.Write(d => d.SetKey(Key.Space, true)).Frame();
        Assert.True(jump.IsDown);
        jump.ClearBindings().Bind(Key.Enter);
        h.Frame();
        Assert.False(jump.IsDown);
        Assert.True(jump.WasReleased);
    }

    [Fact]
    public void Bindings_must_match_action_kind()
    {
        var actions = new App().Resources.Get<InputActions>();
        Assert.Throws<InvalidOperationException>(() => actions.Button("a").BindKeys(Key.A, Key.D));
        Assert.Throws<InvalidOperationException>(() => actions.Axis("b").BindStick(GamepadStick.Left));
        Assert.Throws<InvalidOperationException>(() => actions.Vector2("c").Bind(Key.A));
        Assert.Throws<ArgumentOutOfRangeException>(() => actions.Button("d").Bind(GamepadButton.Middle, pad: InputDevices.MaxGamepads)); // 16: past every backend slot
        Assert.Throws<ArgumentOutOfRangeException>(() => actions.StickDeadzone = 1f);
    }

    [Fact]
    public void Server_without_backend_keeps_actions_neutral()
    {
        var h = new InputTestHarness();
        var move = h.Actions.Vector2("move").BindKeys(Key.A, Key.D, Key.W, Key.S).BindStick(GamepadStick.Left);
        var jump = h.Actions.Button("jump").Bind(Key.Space);
        h.Start();
        for (var i = 0; i < 5; i++) h.Frame();
        Assert.Equal(Vector2.Zero, move.Vector);
        Assert.False(jump.IsDown);
        Assert.False(jump.WasPressedFixed);
    }

    [Fact]
    public void Press_that_unpauses_from_pre_update_never_reaches_fixed_update()
    {
        var h = new InputTestHarness();
        var confirm = h.Actions.Button("confirm").Bind(Key.Enter);
        var seen = new List<bool>();
        h.App.AddSystem(Phase.PreUpdate, new ActionSystem(() =>
        {
            if (confirm.WasPressed) h.App.Time.Paused = false;   // pause menu: "resume"
        }));
        h.App.AddSystem(Phase.FixedUpdate, new ActionSystem(() => seen.Add(confirm.WasPressedFixed)));
        h.Start();
        h.App.Time.Paused = true;
        h.App.Update(0.1);

        h.Write(d => d.SetKey(Key.Enter, true));
        h.App.Update(h.FixedDelta);
        Assert.False(h.App.Time.Paused);
        Assert.Equal(0, h.App.Time.FixedStepsThisFrame);       // the frame started paused
        h.Frame(3);
        Assert.Equal([false, false, false], seen);
    }

    [Fact]
    public void Press_that_pauses_from_pre_update_never_reaches_fixed_update()
    {
        var h = new InputTestHarness();
        var pause = h.Actions.Button("pause").Bind(Key.Escape);
        var seen = new List<bool>();
        h.App.AddSystem(Phase.PreUpdate, new ActionSystem(() =>
        {
            if (pause.WasPressed) h.App.Time.Paused = true;
        }));
        h.App.AddSystem(Phase.FixedUpdate, new ActionSystem(() => seen.Add(pause.WasPressedFixed)));
        h.Start();

        h.Write(d => d.SetKey(Key.Escape, true));
        h.App.Update(h.FixedDelta * 2);
        Assert.Equal(0, h.App.Time.FixedStepsThisFrame);       // paused before the fixed steps
        h.App.Time.Paused = false;
        h.Frame(1);
        Assert.Equal([false], seen);
    }

    [Fact]
    public void Keyboard_capture_blocks_new_presses_and_ending_it_does_not_press()
    {
        var h = new InputTestHarness();
        var jump = h.Actions.Button("jump").Bind(Key.Space);
        var seen = new List<bool>();
        h.App.AddSystem(Phase.FixedUpdate, new ActionSystem(() => seen.Add(jump.WasPressedFixed)));
        h.Start();

        h.Devices.KeyboardCapturedByUI = true;
        h.Write(d => d.SetKey(Key.Space, true)).Frame();
        Assert.True(h.Devices.IsKeyDown(Key.Space));            // raw state is the truth
        Assert.True(h.Devices.WasKeyPressed(Key.Space));
        Assert.False(jump.IsDown);
        Assert.False(jump.WasPressed);

        h.Devices.KeyboardCapturedByUI = false;                 // still held: no press edge
        h.Frame();
        Assert.False(jump.IsDown);
        Assert.False(jump.WasPressed);

        h.Write(d => d.SetKey(Key.Space, false)).Frame();       // released, then a fresh press works
        h.Write(d => d.SetKey(Key.Space, true)).Frame();
        Assert.True(jump.WasPressed);
        Assert.Equal([false, false, false, true], seen);
    }

    [Fact]
    public void Mouse_capture_ignores_clicks()
    {
        var h = new InputTestHarness();
        var fire = h.Actions.Button("fire").Bind(MouseButton.Left);
        h.Start();

        h.Devices.MouseCapturedByUI = true;
        h.Write(d => d.SetMouseButton(MouseButton.Left, true)).Frame();
        Assert.True(h.Devices.WasMousePressed(MouseButton.Left));
        Assert.False(fire.IsDown);
        Assert.False(fire.WasPressed);
        h.Write(d => d.SetMouseButton(MouseButton.Left, false)).Frame();
        Assert.False(fire.WasReleased);
    }

    [Fact]
    public void Capture_starting_while_held_releases_the_action()
    {
        var h = new InputTestHarness();
        var fire = h.Actions.Button("fire").Bind(MouseButton.Left);
        var move = h.Actions.Vector2("move").BindKeys(Key.A, Key.D, Key.W, Key.S);
        var released = new List<bool>();
        h.App.AddSystem(Phase.FixedUpdate, new ActionSystem(() => released.Add(fire.WasReleasedFixed)));
        h.Start();

        h.Write(d => { d.SetMouseButton(MouseButton.Left, true); d.SetKey(Key.D, true); }).Frame();
        Assert.True(fire.IsDown);
        Assert.Equal(1f, move.Vector.X);

        h.Devices.MouseCapturedByUI = true;
        h.Devices.KeyboardCapturedByUI = true;
        h.Frame();
        Assert.False(fire.IsDown);
        Assert.True(fire.WasReleased);
        Assert.Equal(Vector2.Zero, move.Vector);
        Assert.Equal([false, true], released);
        Assert.True(h.Devices.IsMouseDown(MouseButton.Left));
    }

    [Fact]
    public void Gamepad_capture_is_not_affected_by_ui_flags()
    {
        var h = new InputTestHarness();
        var jump = h.Actions.Button("jump").Bind(GamepadButton.RightFaceDown);
        h.Start();
        h.Devices.KeyboardCapturedByUI = true;
        h.Devices.MouseCapturedByUI = true;
        h.Write(d => { d.SetGamepadConnected(0, true); d.SetGamepadButton(0, GamepadButton.RightFaceDown, true); }).Frame();
        Assert.True(jump.WasPressed);
    }

    [Fact]
    public void Pad_disconnect_while_held_releases_at_device_and_action_level()
    {
        var h = new InputTestHarness();
        var jump = h.Actions.Button("jump").Bind(GamepadButton.RightFaceDown);
        var released = new List<bool>();
        h.App.AddSystem(Phase.FixedUpdate, new ActionSystem(() => released.Add(jump.WasReleasedFixed)));
        h.Start();

        h.Write(d => { d.SetGamepadConnected(0, true); d.SetGamepadButton(0, GamepadButton.RightFaceDown, true); }).Frame();
        Assert.True(jump.IsDown);

        h.Write(d => d.SetGamepadConnected(0, false)).Frame();
        Assert.True(h.Devices.WasGamepadButtonReleased(0, GamepadButton.RightFaceDown));
        Assert.True(jump.WasReleased);
        Assert.Equal([false, true], released);

        h.Frame();
        Assert.False(h.Devices.WasGamepadButtonReleased(0, GamepadButton.RightFaceDown));
    }

    [Fact]
    public void Key_held_at_startup_or_at_definition_reports_a_press()
    {
        var h = new InputTestHarness();
        var jump = h.Actions.Button("jump").Bind(Key.Space);
        var seen = new List<bool>();
        h.App.AddSystem(Phase.FixedUpdate, new ActionSystem(() => seen.Add(jump.WasPressedFixed)));
        h.Devices.SetKey(Key.Space, true);                      // held before the first frame
        h.Start();

        h.Frame();
        Assert.True(jump.WasPressed);
        Assert.Equal([true], seen);

        var late = h.Actions.Button("late").Bind(Key.Space);    // defined at runtime while held
        h.Frame();
        Assert.True(late.WasPressed);
        Assert.False(jump.WasPressed);
    }
}

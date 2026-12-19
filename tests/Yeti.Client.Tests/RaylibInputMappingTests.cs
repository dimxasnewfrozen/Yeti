#pragma warning disable CS0618 // RaylibInputPlugin is obsolete (M20); these tests check that ClientPlugin still adds it on raylib
using Yeti.Backend.Raylib;
using Yeti.Client.Input;
using Yeti.Input;

namespace Yeti.Client.Tests;

public class RaylibInputMappingTests
{
    [Theory]
    [InlineData(-1f, 0f)]
    [InlineData(0f, 0.5f)]
    [InlineData(1f, 1f)]
    [InlineData(-0.5f, 0.25f)]
    public void Trigger_remaps_minus_one_to_one_onto_zero_to_one(float raw, float expected) =>
        Assert.Equal(expected, RaylibInputMapping.RemapTrigger(raw), 5);

    [Theory]
    [InlineData(-3f, 0f)]
    [InlineData(5f, 1f)]
    [InlineData(float.NegativeInfinity, 0f)]
    [InlineData(float.PositiveInfinity, 1f)]
    [InlineData(float.NaN, 0f)]
    public void Trigger_clamps_out_of_range_and_nan(float raw, float expected) =>
        Assert.Equal(expected, RaylibInputMapping.RemapTrigger(raw));

    [Theory]
    [InlineData(GamepadAxis.LeftTrigger)]
    [InlineData(GamepadAxis.RightTrigger)]
    public void ConvertAxis_remaps_triggers(GamepadAxis axis)
    {
        Assert.Equal(0f, RaylibInputMapping.ConvertAxis(axis, -1f));
        Assert.Equal(1f, RaylibInputMapping.ConvertAxis(axis, 1f));
    }

    [Theory]
    [InlineData(GamepadAxis.LeftX)]
    [InlineData(GamepadAxis.LeftY)]
    [InlineData(GamepadAxis.RightX)]
    [InlineData(GamepadAxis.RightY)]
    public void ConvertAxis_passes_sticks_through(GamepadAxis axis)
    {
        Assert.Equal(-1f, RaylibInputMapping.ConvertAxis(axis, -1f));
        Assert.Equal(0f, RaylibInputMapping.ConvertAxis(axis, 0f));
        Assert.Equal(0.3f, RaylibInputMapping.ConvertAxis(axis, 0.3f));
    }

    [Fact]
    public void Pollable_keys_are_every_key_except_none()
    {
        var keys = RaylibInputMapping.PollableKeys();
        Assert.DoesNotContain(Key.None, keys);
        Assert.Equal(Enum.GetValues<Key>().Length - 1, keys.Length);
        Assert.Contains(Key.Space, keys);
    }

    [Fact]
    public void Gamepad_button_range_covers_every_button_except_unknown()
    {
        var expected = Enum.GetValues<GamepadButton>().Where(b => b != GamepadButton.Unknown).Select(b => (int)b).Order();
        var actual = Enumerable.Range(
            RaylibInputMapping.FirstGamepadButton,
            RaylibInputMapping.LastGamepadButton - RaylibInputMapping.FirstGamepadButton + 1);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ClientPlugin_adds_raylib_input_backend()
    {
        var app = new App();
        app.AddPlugin(new ClientPlugin());
        Assert.True(app.HasPlugin<RaylibInputPlugin>());
        Assert.True(app.Resources.Contains<InputDevices>());
    }

    [Fact]
    public void Core_begin_frame_runs_before_raylib_poll_in_First()
    {
        var app = new App();
        app.AddPlugin(new ClientPlugin());   // Build doesn't open a window

        var names = app.GetPhase(Phase.First).Select(s => s.GetType().FullName).ToList();
        var beginFrame = names.IndexOf("Yeti.Input.InputPlugin+BeginFrameSystem");
        var poll = names.IndexOf(typeof(InputBackendPlugin.PollInputSystem).FullName);

        Assert.True(beginFrame >= 0, "InputPlugin's BeginFrameSystem not found in Phase.First: " + string.Join(", ", names));
        Assert.True(poll >= 0, "PollInputSystem not found in Phase.First");
        Assert.True(beginFrame < poll, $"BeginFrame at {beginFrame} must run before the raylib poll at {poll}");
    }
}

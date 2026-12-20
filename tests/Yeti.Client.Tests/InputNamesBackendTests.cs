using Yeti.Backend;
using Yeti.Input;

namespace Yeti.Client.Tests;

/// <summary>M21 SR4: the client hands the backend's key names to <see cref="InputNames"/>; raylib guesses pad layouts from names.</summary>
public class InputNamesBackendTests
{
    [Theory]
    [InlineData("Xbox Wireless Controller", GamepadLayout.Xbox)]
    [InlineData("XInput Gamepad (GLFW)", GamepadLayout.Xbox)]
    [InlineData("PS5 Controller", GamepadLayout.PlayStation)]
    [InlineData("Sony DualSense", GamepadLayout.PlayStation)]
    [InlineData("Wireless Controller DUALSHOCK 4", GamepadLayout.PlayStation)]
    [InlineData("Nintendo Switch Pro Controller", GamepadLayout.Nintendo)]
    [InlineData("Joy-Con (L/R)", GamepadLayout.Nintendo)]
    [InlineData("Logitech Dual Action", GamepadLayout.Generic)]
    [InlineData("", GamepadLayout.Generic)]
    [InlineData(null, GamepadLayout.Generic)]
    public void Raylib_pad_names_give_a_layout(string? name, GamepadLayout layout) =>
        Assert.Equal(layout, GamepadLayoutNames.FromName(name));

    [Fact]
    public void The_client_wires_the_platform_key_names_unless_the_game_set_its_own()
    {
        var app = new App();
        app.AddPlugin(new ClientPlugin(new WindowConfig { Backend = new NullBackend() }));
        var names = app.Resources.Get<InputNames>();
        Assert.NotNull(names.KeyNames);
        Assert.Null(names.KeyNames!(Key.W)); // the null platform doesn't know a layout
        Assert.Equal("W", names.Get(InputControl.Of(Key.W)).Text);

        var own = new App();
        Func<Key, string?> mine = _ => "mine";
        own.Resources.Get<InputNames>().KeyNames = mine;
        own.AddPlugin(new ClientPlugin(new WindowConfig { Backend = new NullBackend() }));
        Assert.Same(mine, own.Resources.Get<InputNames>().KeyNames);
    }
}

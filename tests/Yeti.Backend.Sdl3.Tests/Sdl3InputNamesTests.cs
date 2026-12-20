using SDL3;
using Yeti.Input;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>M21 SR4: SDL's gamepad types become Yeti's button layouts; key names need an initialized SDL.</summary>
[Collection(Sdl3DeviceCollection.Name)]
public class Sdl3InputNamesTests
{
    [Fact]
    public void Every_sdl_gamepad_type_maps_to_a_layout()
    {
        foreach (var type in Enum.GetValues<SDL.GamepadType>())
        {
            var name = type.ToString();
            var expected = name.StartsWith("Xbox", StringComparison.Ordinal) ? GamepadLayout.Xbox
                : name.StartsWith("PS", StringComparison.Ordinal) ? GamepadLayout.PlayStation
                : name.StartsWith("Nintendo", StringComparison.Ordinal) ? GamepadLayout.Nintendo
                : GamepadLayout.Generic;
            Assert.Equal(expected, Sdl3Input.LayoutOf(type));
        }
        Assert.Contains(Enum.GetValues<SDL.GamepadType>(), t => Sdl3Input.LayoutOf(t) == GamepadLayout.PlayStation);
        Assert.Contains(Enum.GetValues<SDL.GamepadType>(), t => Sdl3Input.LayoutOf(t) == GamepadLayout.Nintendo);
        Assert.Contains(Enum.GetValues<SDL.GamepadType>(), t => Sdl3Input.LayoutOf(t) == GamepadLayout.Xbox);
    }

    [Fact]
    public void Key_names_wait_for_sdl()
    {
        using var platform = new Sdl3Platform();
        Assert.Null(platform.KeyName(Key.W)); // not initialized: no SDL call
        Assert.Null(platform.KeyName(Key.Space));
    }
}

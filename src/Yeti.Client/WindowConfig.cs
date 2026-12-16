
namespace Yeti.Client;

/// <summary>Window and frame settings for the raylib client.</summary>
public sealed record WindowConfig
{
    /// <summary>Window title. Defaults to <see cref="AppConfig.Name"/>.</summary>
    public string? Title { get; init; }

    /// <summary>Initial width in pixels.</summary>
    public int Width { get; init; } = 1280;

    /// <summary>Initial height in pixels.</summary>
    public int Height { get; init; } = 720;

    /// <summary>Whether the window can be resized.</summary>
    public bool Resizable { get; init; } = true;

    /// <summary>Sync presentation to the display refresh rate.</summary>
    public bool VSync { get; init; } = true;

    /// <summary>Frame cap when VSync is off; 0 = uncapped.</summary>
    public int TargetFps { get; init; }

    /// <summary>Enable 4x MSAA.</summary>
    public bool Msaa { get; init; } = true;

    /// <summary>Color the window is cleared to each frame, before any camera draws.</summary>
    public Color ClearColor { get; init; } = new(24, 26, 33, 255);

    /// <summary>Exit when Escape is pressed (raylib default). Off by default; games usually use Escape for menus.</summary>
    public bool ExitOnEscape { get; init; }
}

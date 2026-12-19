using System.Numerics;
using Yeti;

namespace Bounce;

/// <summary>Linear velocity in pixels per second. Only free balls have one; moons ride on their parent.</summary>
public struct Velocity2D : IComponent
{
    /// <summary>The velocity, in pixels per second.</summary>
    public Vector2 Value;
}

/// <summary>Angular speed in radians per second, applied to <c>Transform2D.Rotation</c>.</summary>
public struct Spin : IComponent
{
    /// <summary>The angular speed, in radians per second.</summary>
    public float Value;
}

/// <summary>A ball: free (with <see cref="Velocity2D"/>) or a moon orbiting its parent.</summary>
public struct Ball : IComponent
{
    /// <summary>The ball's radius, in pixels.</summary>
    public float Radius;
    /// <summary><see cref="Yeti.Color"/> is headless, so shared code can pick colors without depending on the renderer.</summary>
    public Color Color;
}

/// <summary>Playfield bounds. A resource.</summary>
public sealed class Arena(float width, float height)
{
    /// <summary>The playfield width, in pixels.</summary>
    public float Width { get; set; } = width;
    /// <summary>The playfield height, in pixels.</summary>
    public float Height { get; set; } = height;
}

using System.Numerics;
using Yeti;

namespace Bounce;

/// <summary>Linear velocity in pixels per second. Only free balls have one; moons ride on their parent.</summary>
public struct Velocity2D : IComponent { public Vector2 Value; }

/// <summary>Angular speed in radians per second, applied to <c>Transform2D.Rotation</c>.</summary>
public struct Spin : IComponent { public float Value; }

public struct Ball : IComponent
{
    public float Radius;
    /// <summary><see cref="Yeti.Color"/> is headless, so shared code can pick colors without depending on the renderer.</summary>
    public Color Color;
}

/// <summary>Playfield bounds. A resource.</summary>
public sealed class Arena(float width, float height)
{
    public float Width { get; set; } = width;
    public float Height { get; set; } = height;
}

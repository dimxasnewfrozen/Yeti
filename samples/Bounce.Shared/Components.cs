using System.Numerics;
using Friflo.Engine.ECS;

namespace Bounce;

/// <summary>Linear velocity in pixels per second. Only free balls have one; moons ride on their parent.</summary>
public struct Velocity2D : IComponent { public Vector2 Value; }

/// <summary>Angular speed in radians per second, applied to <c>Transform2D.Rotation</c>.</summary>
public struct Spin : IComponent { public float Value; }

public struct Ball : IComponent
{
    public float Radius;
    /// <summary>Packed ARGB, so shared code stays independent of the renderer.</summary>
    public uint Rgba;
}

/// <summary>Playfield bounds. A resource.</summary>
public sealed class Arena(float width, float height)
{
    public float Width { get; set; } = width;
    public float Height { get; set; } = height;
}

using System.Numerics;
using Friflo.Engine.ECS;

namespace Bounce;

public struct Position2D : IComponent { public Vector2 Value; }

/// <summary>Position2D at the previous fixed step, for render interpolation.</summary>
public struct PreviousPosition2D : IComponent { public Vector2 Value; }

public struct Velocity2D : IComponent { public Vector2 Value; }

public struct Ball : IComponent
{
    public float Radius;
    /// <summary>Packed RGBA, so shared code stays independent of the renderer.</summary>
    public uint Rgba;
}

/// <summary>Playfield bounds. A resource.</summary>
public sealed class Arena(float width, float height)
{
    public float Width { get; set; } = width;
    public float Height { get; set; } = height;
}

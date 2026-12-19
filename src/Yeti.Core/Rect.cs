using System.Numerics;

namespace Yeti;

/// <summary>An axis-aligned rectangle: a top-left corner and a size (+Y down). Headless, so shared code can use it.</summary>
public struct Rect : IEquatable<Rect>
{
    /// <summary>Left edge.</summary>
    public float X;

    /// <summary>Top edge.</summary>
    public float Y;

    /// <summary>Width, extending right from <see cref="X"/>.</summary>
    public float Width;

    /// <summary>Height, extending down from <see cref="Y"/>.</summary>
    public float Height;

    /// <summary>Creates a rectangle from its top-left corner and size.</summary>
    public Rect(float x, float y, float width, float height)
    {
        X = x;
        Y = y;
        Width = width;
        Height = height;
    }

    /// <summary>The unit rectangle (0, 0, 1, 1): a full viewport in normalized coordinates.</summary>
    public static Rect Unit => new(0, 0, 1, 1);

    /// <summary>The top-left corner.</summary>
    public readonly Vector2 Position => new(X, Y);

    /// <summary>The size (<see cref="Width"/>, <see cref="Height"/>).</summary>
    public readonly Vector2 Size => new(Width, Height);

    /// <summary>The right edge (<see cref="X"/> + <see cref="Width"/>).</summary>
    public readonly float Right => X + Width;

    /// <summary>The bottom edge (<see cref="Y"/> + <see cref="Height"/>).</summary>
    public readonly float Bottom => Y + Height;

    /// <summary>Whether the rectangle has no area.</summary>
    public readonly bool IsEmpty => !(Width > 0) || !(Height > 0);

    /// <summary>The center point.</summary>
    public readonly Vector2 Center => new(X + Width * 0.5f, Y + Height * 0.5f);

    /// <summary>Whether <paramref name="point"/> lies inside (left/top edges inclusive, right/bottom exclusive).</summary>
    public readonly bool Contains(Vector2 point) =>
        point.X >= X && point.Y >= Y && point.X < X + Width && point.Y < Y + Height;

    /// <summary>Whether the two rectangles overlap (touching edges don't count).</summary>
    public readonly bool Overlaps(Rect other) =>
        X < other.Right && other.X < Right && Y < other.Bottom && other.Y < Bottom;

    /// <inheritdoc />
    public readonly bool Equals(Rect other) => X == other.X && Y == other.Y && Width == other.Width && Height == other.Height;

    /// <inheritdoc />
    public override readonly bool Equals(object? obj) => obj is Rect other && Equals(other);

    /// <inheritdoc />
    public override readonly int GetHashCode() => HashCode.Combine(X, Y, Width, Height);

    /// <summary>Whether two rectangles are identical.</summary>
    public static bool operator ==(Rect left, Rect right) => left.Equals(right);

    /// <summary>Whether two rectangles differ.</summary>
    public static bool operator !=(Rect left, Rect right) => !left.Equals(right);

    /// <inheritdoc />
    public override readonly string ToString() => $"Rect({X}, {Y}, {Width}, {Height})";
}

using System.Numerics;
using Friflo.Engine.ECS;

namespace Yeti.Transforms;

/// <summary>
/// The local 2D transform of an entity, relative to its parent (or the world for root entities).
/// </summary>
/// <remarks>
/// Coordinates match raylib's <c>Camera2D</c>: world units with <b>+Y pointing down</b>.
/// <see cref="Rotation"/> is in radians about +Z, so a positive angle turns +X towards +Y,
/// which appears clockwise on screen.
/// <para>
/// <c>new Transform2D()</c> and the other constructors give a scale of <see cref="Vector2.One"/>,
/// but <c>default(Transform2D)</c> (and Friflo's <c>AddComponent&lt;Transform2D&gt;()</c> without a value)
/// has a <b>zero scale</b>, which collapses the entity and its children. Prefer <see cref="Identity"/>.
/// </para>
/// </remarks>
public struct Transform2D : IComponent
{
    /// <summary>Position in world units (+Y down), relative to the parent.</summary>
    public Vector2 Position;

    /// <summary>Rotation in radians about +Z (clockwise on screen with +Y down).</summary>
    public float Rotation;

    /// <summary>Scale along local X and Y.</summary>
    public Vector2 Scale;

    /// <summary>Creates a transform at the origin with no rotation and a scale of one.</summary>
    public Transform2D()
    {
        Position = Vector2.Zero;
        Rotation = 0;
        Scale = Vector2.One;
    }

    /// <summary>Creates a transform.</summary>
    /// <param name="position">Position relative to the parent.</param>
    /// <param name="rotation">Rotation in radians about +Z.</param>
    /// <param name="scale">Scale; defaults to <see cref="Vector2.One"/>.</param>
    public Transform2D(Vector2 position, float rotation = 0, Vector2? scale = null)
    {
        Position = position;
        Rotation = rotation;
        Scale = scale ?? Vector2.One;
    }

    /// <summary>The identity transform: origin, no rotation, scale one.</summary>
    public static Transform2D Identity => new();

    /// <summary>
    /// The local matrix: <c>Scale(x, y, 1) * RotationZ * Translation(x, y, 0)</c>,
    /// in System.Numerics row-vector order (transform points with <c>Vector2.Transform</c>).
    /// </summary>
    public readonly Matrix4x4 ToMatrix()
    {
        // Built by hand on a zeroed matrix: equal to the composition above. This runs for every 2D entity
        // every frame. On .NET 10 both CreateRotationZ-and-multiply and the 16-argument Matrix4x4
        // constructor cost 100-400 ns per call; setting fields costs ~25 ns.
        var s = MathF.Sin(Rotation);
        var c = MathF.Cos(Rotation);
        Matrix4x4 m = default;
        m.M11 = Scale.X * c;
        m.M12 = Scale.X * s;
        m.M21 = -Scale.Y * s;
        m.M22 = Scale.Y * c;
        m.M33 = 1f;
        m.M41 = Position.X;
        m.M42 = Position.Y;
        m.M44 = 1f;
        return m;
    }

    /// <inheritdoc />
    public override readonly string ToString() => $"Transform2D(Position: {Position}, Rotation: {Rotation}, Scale: {Scale})";
}

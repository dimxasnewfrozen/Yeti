using System.Numerics;
using Friflo.Engine.ECS;

namespace Yeti.Transforms;

/// <summary>
/// The local 3D transform of an entity, relative to its parent (or the world for root entities).
/// </summary>
/// <remarks>
/// <c>new Transform3D()</c> and the other constructors give an identity rotation and a scale of
/// <see cref="Vector3.One"/>, but <c>default(Transform3D)</c> (and Friflo's <c>AddComponent&lt;Transform3D&gt;()</c>
/// without a value) has a <b>zero scale</b> and a zero quaternion. Prefer <see cref="Identity"/>.
/// If an entity has both <see cref="Transform2D"/> and <see cref="Transform3D"/>, the 3D one is used.
/// </remarks>
public struct Transform3D : IComponent
{
    /// <summary>Position relative to the parent.</summary>
    public Vector3 Position;

    /// <summary>Rotation relative to the parent.</summary>
    public Quaternion Rotation;

    /// <summary>Scale along local X, Y and Z.</summary>
    public Vector3 Scale;

    /// <summary>Creates a transform at the origin with an identity rotation and a scale of one.</summary>
    public Transform3D()
    {
        Position = Vector3.Zero;
        Rotation = Quaternion.Identity;
        Scale = Vector3.One;
    }

    /// <summary>Creates a transform.</summary>
    /// <param name="position">Position relative to the parent.</param>
    /// <param name="rotation">Rotation; defaults to <see cref="Quaternion.Identity"/>.</param>
    /// <param name="scale">Scale; defaults to <see cref="Vector3.One"/>.</param>
    public Transform3D(Vector3 position, Quaternion? rotation = null, Vector3? scale = null)
    {
        Position = position;
        Rotation = rotation ?? Quaternion.Identity;
        Scale = scale ?? Vector3.One;
    }

    /// <summary>The identity transform: origin, identity rotation, scale one.</summary>
    public static Transform3D Identity => new();

    /// <summary>
    /// The local matrix: <c>Scale * Rotation * Translation</c>, in System.Numerics row-vector order.
    /// </summary>
    public readonly Matrix4x4 ToMatrix() =>
        Matrix4x4.CreateScale(Scale)
        * Matrix4x4.CreateFromQuaternion(Rotation)
        * Matrix4x4.CreateTranslation(Position);

    /// <inheritdoc />
    public override readonly string ToString() => $"Transform3D(Position: {Position}, Rotation: {Rotation}, Scale: {Scale})";
}

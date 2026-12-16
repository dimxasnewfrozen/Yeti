using System.Numerics;
using Friflo.Engine.ECS;

namespace Yeti.Transforms;

/// <summary>
/// The authoritative world transform of an entity, computed from the <b>current</b> simulation state
/// (<c>local * parentWorld</c>) by <see cref="TransformPlugin"/> in <see cref="Phase.PostUpdate"/>.
/// Gameplay, physics and servers read this; renderers read <see cref="RenderMatrix"/>.
/// </summary>
/// <remarks>Added automatically to every entity with a <see cref="Transform2D"/> or <see cref="Transform3D"/>.</remarks>
public struct WorldMatrix : IComponent
{
    /// <summary>The world matrix, in System.Numerics row-vector order.</summary>
    public Matrix4x4 Value;

    /// <summary>The world-space translation.</summary>
    public readonly Vector3 Translation => Value.Translation;

    /// <summary>The world-space translation's X and Y (the 2D world position, +Y down).</summary>
    public readonly Vector2 Position2D => new(Value.M41, Value.M42);
}

/// <summary>
/// The world transform used for drawing. Equal to <see cref="WorldMatrix"/> unless the entity or one of its
/// ancestors opted into interpolation (see <see cref="PreviousTransform2D"/>), in which case it is blended
/// between the last two fixed steps with <see cref="Time.FixedAlpha"/>.
/// </summary>
/// <remarks>Added automatically to every entity with a <see cref="Transform2D"/> or <see cref="Transform3D"/>.</remarks>
public struct RenderMatrix : IComponent
{
    /// <summary>The render matrix, in System.Numerics row-vector order.</summary>
    public Matrix4x4 Value;
}

/// <summary>
/// The entity's <see cref="Transform2D"/> as of the previous fixed step. Its <b>presence opts the entity into
/// render interpolation</b>. Add it with <see cref="TransformExtensions.EnableInterpolation"/>.
/// </summary>
/// <remarks>Interpolation assumes the transform is moved in <see cref="Phase.FixedUpdate"/>.</remarks>
public struct PreviousTransform2D : IComponent
{
    /// <summary>The transform snapshot taken at the start of the latest fixed step.</summary>
    public Transform2D Value;
}

/// <summary>
/// The entity's <see cref="Transform3D"/> as of the previous fixed step. Its <b>presence opts the entity into
/// render interpolation</b>. Add it with <see cref="TransformExtensions.EnableInterpolation"/>.
/// </summary>
/// <remarks>Interpolation assumes the transform is moved in <see cref="Phase.FixedUpdate"/>.</remarks>
public struct PreviousTransform3D : IComponent
{
    /// <summary>The transform snapshot taken at the start of the latest fixed step.</summary>
    public Transform3D Value;
}

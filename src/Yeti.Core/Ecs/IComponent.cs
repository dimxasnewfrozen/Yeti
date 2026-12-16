namespace Yeti;

/// <summary>
/// Marks a <c>struct</c> as an ECS component: plain data stored per entity in a <see cref="World"/>.
/// </summary>
/// <remarks>
/// Components are unmanaged-friendly structs with public fields and no references to engine services.
/// Logic lives in systems (<see cref="GameSystem"/>, <see cref="QuerySystem{T1}"/>).
/// <code>
/// public struct Velocity2D : IComponent { public Vector2 Value; }
/// </code>
/// </remarks>
public interface IComponent : Friflo.Engine.ECS.IComponent
{
}

/// <summary>
/// Marks a data-less <c>struct</c> as an ECS tag. Tags label entities (e.g. <c>Player</c>, <c>Enemy</c>)
/// and filter queries with <see cref="Query{T1}.WithTag{TTag}"/>; they take no storage per entity.
/// </summary>
/// <remarks><code>public struct Enemy : ITag { }</code></remarks>
public interface ITag : Friflo.Engine.ECS.ITag
{
}

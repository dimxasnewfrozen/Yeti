namespace Yeti.Scenes;

/// <summary>
/// The stable name a component or tag is saved under in scene files. Without it the type's full name is used, so
/// add it before renaming or moving a type that scenes already contain.
/// </summary>
/// <remarks><code>[SceneName("game.health")] public struct Health : IComponent { public int Value; }</code></remarks>
[AttributeUsage(AttributeTargets.Struct, Inherited = false)]
public sealed class SceneNameAttribute(string name) : Attribute
{
    /// <summary>The name written to scene files.</summary>
    public string Name { get; } = string.IsNullOrWhiteSpace(name)
        ? throw new ArgumentException("A scene name can't be empty.", nameof(name))
        : name;
}

/// <summary>
/// Excludes a component, tag or field from scenes: runtime-only or derived state that is rebuilt anyway (e.g.
/// <see cref="Transforms.WorldMatrix"/>). Excluded components aren't saved; excluded fields keep their default when
/// loaded.
/// </summary>
[AttributeUsage(AttributeTargets.Struct | AttributeTargets.Field, Inherited = false)]
public sealed class TransientAttribute : Attribute
{
}

/// <summary>
/// Saves a component's presence but not its fields, which are runtime state. Engine-internal: used for the
/// interpolation opt-in components (<see cref="Transforms.PreviousTransform2D"/>/<see cref="Transforms.PreviousTransform3D"/>),
/// which <see cref="Scenes.Spawn(SceneHandle, World, Entity)"/> resets to the spawned transform.
/// </summary>
[AttributeUsage(AttributeTargets.Struct, Inherited = false)]
internal sealed class SceneMarkerAttribute : Attribute
{
}

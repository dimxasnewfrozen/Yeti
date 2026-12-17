namespace Yeti.Scenes;

/// <summary>
/// The stable name a component or tag is saved under in scene files. Without it the type's full name is used, so
/// add it before renaming or moving a type that scenes already contain.
/// </summary>
/// <remarks>
/// <code>[SceneName("game.health")] public struct Health : IComponent { public int Value; }</code>
/// Also names <see cref="Scripting.Script"/> classes in <see cref="Scripting.Scripts"/> data and data asset types in
/// <c>.data.json</c> files (see <see cref="GameTypes.NameOf"/>), so they can be renamed or moved without breaking files.
/// </remarks>
[AttributeUsage(AttributeTargets.Struct | AttributeTargets.Class, Inherited = false)]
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
/// Saves a non-public field too, as Unity's attribute of the same name does. By default scenes, scripts and data
/// assets save public instance fields only; this opts a private or protected one in. The field follows the same rules
/// (supported types, <see cref="TransientAttribute"/> wins).
/// </summary>
/// <remarks><code>public sealed class Door : Script { [SerializeField] private float _speed = 2; }</code></remarks>
[AttributeUsage(AttributeTargets.Field, Inherited = false)]
public sealed class SerializeFieldAttribute : Attribute
{
}

/// <summary>
/// Marks a <see cref="string"/> field that holds an asset path (relative to <see cref="Assets.AssetServer.Root"/>,
/// absolute, or virtual), so <see cref="Assets.AssetReferences.Rewrite(string, string, string, IEnumerable{string})"/>
/// updates it when the asset is renamed or moved. Asset handle fields need no attribute.
/// </summary>
[AttributeUsage(AttributeTargets.Field, Inherited = false)]
public sealed class AssetPathAttribute : Attribute
{
}

/// <summary>Engine-internal: a <see cref="string"/> field holding JSON text, written into scene files as that JSON rather than as a string.</summary>
[AttributeUsage(AttributeTargets.Field, Inherited = false)]
internal sealed class RawJsonAttribute : Attribute
{
}

/// <summary>Engine-internal: the field is left out of scene files while it holds its default value (null, 0, the null entity).</summary>
[AttributeUsage(AttributeTargets.Field, Inherited = false)]
internal sealed class OmitDefaultAttribute : Attribute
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

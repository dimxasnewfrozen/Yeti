namespace Yeti.Scenes;

/// <summary>What a <see cref="SceneOverride"/> does to its target.</summary>
public enum SceneOverrideKind
{
    /// <summary>Sets one field to a value.</summary>
    Set,

    /// <summary>Adds a component, tag or script the source doesn't have.</summary>
    Add,

    /// <summary>Removes a component, tag or script the source has.</summary>
    Remove,
}

/// <summary>
/// One difference between a linked instance and its source scene: a field value, or an added or removed component, tag or
/// script. See <see cref="SceneOverrides"/>.
/// </summary>
public struct SceneOverride
{
    /// <summary>
    /// The entity: its id in the source file, or a path through nested linked scenes (<c>"2/5"</c>: entity 5 of the scene
    /// that entity 2 links).
    /// </summary>
    public string? Target;

    /// <summary>The component's or tag's name in scene files; <c>yeti.scripts</c> for a script.</summary>
    public string? Component;

    /// <summary>For a script, its type name, with <c>#2</c> for the second script of the same type and so on.</summary>
    [OmitDefault] public string? Script;

    /// <summary>The field to set, with dots through plain structs (<c>Material.Roughness</c>); null for a whole component or script.</summary>
    [OmitDefault] public string? Field;

    /// <summary>What to do.</summary>
    [OmitDefault] public SceneOverrideKind Kind;

    /// <summary>
    /// The value as JSON by the scene rules. An entity is <c>"@2/5"</c> (one of the instance, by <see cref="Target"/> path)
    /// or <c>"#0"</c> (an index into <see cref="Entities"/>).
    /// </summary>
    [RawJson, OmitDefault] public string? Value;

    /// <summary>Entities outside the instance that <see cref="Value"/> refers to.</summary>
    [OmitDefault] public Entity[]? Entities;

    /// <summary>Whether both change the same thing (whatever the value).</summary>
    internal readonly bool SameKey(in SceneOverride other) =>
        Target == other.Target && Component == other.Component && Script == other.Script && Field == other.Field;

    /// <summary>The <see cref="Field"/> that stands for a script's enabled switch.</summary>
    internal const string DisabledField = "$disabled";

    /// <inheritdoc />
    public override readonly string ToString() => Kind switch
    {
        SceneOverrideKind.Add => $"entity {Target}: added {Script ?? Component}",
        SceneOverrideKind.Remove => $"entity {Target}: removed {Script ?? Component}",
        _ => $"entity {Target}: {Script ?? Component}.{Field} = {Value ?? "null"}",
    };
}

/// <summary>
/// How a linked instance (<see cref="SceneLink"/>) differs from its source scene. It sits beside the link on the instance's
/// root and is applied whenever the content is spawned, so changes to the source still arrive for everything not listed.
/// </summary>
/// <remarks>
/// <para>
/// The editor keeps the list by itself. In code, change the instance's entities and call
/// <see cref="Scenes.CaptureOverrides(Entity)"/> to have the changes survive a reload of the source and be saved with the instance.
/// </para>
/// <para>
/// <b>Only the outermost root counts:</b> for an instance inside another, the differences are listed on the outer one, with
/// a path as their <see cref="SceneOverride.Target"/>. A source file can itself hold an instance with overrides; those are
/// applied first.
/// </para>
/// <para>
/// An override whose target no longer exists is kept and does nothing; <see cref="Scenes.CheckOverrides"/> reports it.
/// </para>
/// </remarks>
[SceneName("yeti.scene-overrides")]
public struct SceneOverrides : IComponent
{
    /// <summary>The differences, sorted by target, component, script and field. Replace the array to change it.</summary>
    public SceneOverride[]? Items;
}

/// <summary>Whether a <see cref="SceneOverride"/> has something to act on (<see cref="Scenes.CheckOverrides"/>).</summary>
public enum SceneOverrideState
{
    /// <summary>It is in effect.</summary>
    Applied,

    /// <summary>The source has no entity with that id any more.</summary>
    MissingEntity,

    /// <summary>The entity no longer has the component or script.</summary>
    MissingComponent,

    /// <summary>The component or script no longer has the field, or it can't hold the value.</summary>
    MissingField,

    /// <summary>No loaded type has that name (expected on a server for client components).</summary>
    UnknownType,
}

/// <summary>
/// The place of a linked instance's content entity in its source: which entity of which scene file it is. Set by the engine
/// when content spawns; runtime-only.
/// </summary>
[Transient]
internal struct SceneLinkPart : IComponent
{
    /// <summary>The entity's id in the source file.</summary>
    public int Id;

    /// <summary>The source scene's asset id.</summary>
    public int Scene;
}

/// <summary>Lets a struct leave fields out of files, depending on its other values.</summary>
internal interface ISelectiveFields
{
    /// <summary>Whether <paramref name="field"/> is written.</summary>
    bool Saves(string field);
}

using Yeti.Scenes;

namespace Yeti.Scripting;

/// <summary>
/// The scripts attached to an entity, as plain data (rule 5): each script's type name and saved field values. The live
/// <see cref="Script"/> objects belong to the <see cref="ScriptRunner"/> resource, which creates them from this data,
/// so scenes save and spawn scripts like any other component (D-037).
/// </summary>
/// <remarks>
/// <para>
/// In a scene file:
/// <code>"yeti.scripts": { "Items": [{ "Type": "Game.Door", "Fields": [{ "Name": "Speed", "Value": 2.5 }, { "Name": "Target", "Entity": 7 }] }] }</code>
/// </para>
/// <para>
/// Game code usually attaches scripts with <see cref="ScriptRunner.Add{T}(Entity)"/> and reads them with
/// <see cref="ScriptRunner.Get{T}(Entity)"/>. To change this data directly, assign a new <see cref="Items"/> array: the
/// runner notices a new array and recreates the entity's scripts from it; changes inside the old array go unnoticed.
/// The live objects' field values are written back here by <see cref="ScriptRunner.Flush()"/>, which runs automatically
/// before every scene save.
/// </para>
/// </remarks>
[SceneName("yeti.scripts")]
public struct Scripts : IComponent
{
    /// <summary>The scripts, in call order.</summary>
    public ScriptData[]? Items;
}

/// <summary>One script attached to an entity: its type and saved fields.</summary>
public struct ScriptData
{
    /// <summary>The script class's name (<see cref="GameTypes.NameOf"/>), resolved with <see cref="GameTypes.Resolve"/>.</summary>
    public string? Type;

    /// <summary>True when the script is disabled (<see cref="Script.Enabled"/> false).</summary>
    [OmitDefault] public bool Disabled;

    /// <summary>The saved field values, by name. Fields missing here keep the class's initial values.</summary>
    [OmitDefault] public ScriptField[]? Fields;
}

/// <summary>
/// One saved script field. Exactly one of the value members is used, depending on the field's type; the others stay
/// at their defaults and aren't written.
/// </summary>
public struct ScriptField
{
    /// <summary>The field name.</summary>
    public string? Name;

    /// <summary>A plain value as JSON by the scene rules (numbers, strings, vectors, structs, arrays...). Written into files as that JSON.</summary>
    [RawJson, OmitDefault] public string? Value;

    /// <summary>An <see cref="Entity"/> field. Saved as a scene-local id and remapped on spawn, like any entity field.</summary>
    [OmitDefault] public Entity Entity;

    /// <summary>An <c>Entity[]</c> or <c>List&lt;Entity&gt;</c> field.</summary>
    [OmitDefault] public Entity[]? Entities;

    /// <summary>An asset handle field, as the asset's path (renames rewrite it).</summary>
    [AssetPath, OmitDefault] public string? Asset;
}

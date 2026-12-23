namespace Yeti.Scenes;

/// <summary>
/// Marks an entity as <b>authored</b>: part of the scene being edited, so an authored-only save
/// (<see cref="SceneSaveOptions.AuthoredOnly"/>, which <see cref="SceneSaveOptions.Editor"/> turns on) writes it.
/// Entities without it were made by code at run time (by game systems, scripts, or prefabs game code spawned) and are
/// left out of such saves.
/// </summary>
/// <remarks>
/// <para>
/// Game code never needs to touch it. It is added by spawning with <see cref="SpawnOptions.Authored"/> (the editor opens
/// scenes that way) and by the editor to everything it creates, pastes or places. Games that never save authored-only
/// pay nothing: a game's own scene loads don't add it.
/// </para>
/// <para>
/// <see cref="Id"/> is the entity's id in the scene file, kept so saving again writes the same ids and the file diffs
/// cleanly. 0 means "not assigned yet": the next save gives it a fresh id (one above the highest in the file) and
/// writes that back. Duplicates (a copy of an authored entity) are given fresh ids the same way.
/// </para>
/// <para>
/// <b>What is saved for an authored entity:</b> all of its components and tags as they are at save time, including
/// ones game code added at run time, except <see cref="TransientAttribute"/> types (and those a
/// <see cref="SceneSaveOptions.ComponentFilter"/> rejects). Save from edit mode, where game systems don't run, or mark
/// runtime-only components <see cref="TransientAttribute"/>. Runtime children of an authored entity are not saved;
/// authored children of a runtime entity are saved as roots.
/// </para>
/// </remarks>
[SceneName("yeti.authored")]
public struct Authored : IComponent
{
    /// <summary>The entity's id in its scene file; 0 until a save assigns one. Not written as a field: it is the entity's <c>"id"</c>.</summary>
    [Transient] public int Id;
}

/// <summary>
/// Makes an entity the root of a <b>linked</b> instance of another scene (Godot-style nesting): the scene's
/// entities are spawned as its children, and they follow the source file: when it is reloaded (hot reload, an editor
/// save, <see cref="Assets.AssetServer.Reload(int)"/>), they are deleted and spawned again. An instance can still differ from
/// its source: see <see cref="SceneOverrides"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Saved as a reference.</b> A save writes the root itself (its own components: transform, name, this link, and
/// anything else on it) and its children that aren't the source's content, but not the content, which the source
/// file holds. Loading the parent spawns the content again from the source. <see cref="SceneSaveOptions.NestedScenes"/>
/// switches to writing the content as plain entities instead (a flat copy).
/// </para>
/// <para>
/// <b>Reloads</b> keep the root entity, so its transform, parent, sibling position, name and the references other
/// entities hold to it survive; the content's entities are new (references into them become dead). Runtime changes to
/// the content are lost on reload unless they are recorded as overrides (<see cref="Scenes.CaptureOverrides(Entity)"/>).
/// </para>
/// <para>
/// <b>Making one:</b> <see cref="Scenes.Spawn(SceneHandle, World, Entity, SpawnOptions)"/> with
/// <see cref="SpawnOptions.Linked"/>, or a scene file that holds one. <see cref="Scenes.MakeLocal"/> unlinks an instance
/// into plain entities. A scene can't contain itself, directly or through other scenes; spawning, reloading or saving
/// such a cycle reports an error that names the chain.
/// </para>
/// </remarks>
[SceneName("yeti.scene-link")]
public struct SceneLink : IComponent
{
    /// <summary>The source scene. Saved as its path; loading the parent scene loads it.</summary>
    public SceneHandle Scene;

    /// <summary>
    /// The source's <see cref="Assets.AssetServer.GetRevision"/> when the content was spawned (runtime only, not
    /// saved). Copies of the root (an editor's snapshots) keep it, so a restore can tell whether the restored content
    /// predates a reload of the source.
    /// </summary>
    internal int Revision;
}

/// <summary>
/// Tags the entities a <see cref="SceneLink"/> spawned from its source (its content), so saves skip them and reloads
/// replace exactly them. Set and cleared by the engine; runtime-only.
/// </summary>
[Transient]
public struct SceneLinkContent : ITag
{
}

/// <summary>Options for <see cref="Scenes.Spawn(SceneHandle, World, Entity, SpawnOptions)"/> and <see cref="Scenes.SpawnAll(SceneHandle, World, Span{Entity}, Entity, SpawnOptions)"/>.</summary>
[Flags]
public enum SpawnOptions
{
    /// <summary>A flat copy owned by nobody: the default for game code.</summary>
    None = 0,

    /// <summary>
    /// Every spawned entity gets <see cref="Authored"/> with its file id, so an authored-only save writes it back with
    /// the same ids. The editor opens and places scenes with this.
    /// </summary>
    Authored = 1 << 0,

    /// <summary>
    /// <see cref="Scenes.Spawn(SceneHandle, World, Entity, SpawnOptions)"/> only: the result is a linked instance. A new
    /// root carries <see cref="SceneLink"/>, and the scene's top-level entities become its <see cref="SceneLinkContent"/>
    /// children. The root gets an identity <see cref="Transforms.Transform2D"/> if every top-level entity has one, an
    /// identity <see cref="Transforms.Transform3D"/> if every one has that, and nothing otherwise.
    /// </summary>
    Linked = 1 << 1,
}

/// <summary>How a save writes linked instances (<see cref="SceneLink"/>).</summary>
public enum NestedSceneSaveMode
{
    /// <summary>The root and its own children, with the link; not the content (the default).</summary>
    Reference,

    /// <summary>The content too, as plain entities without the link: the file becomes independent of the source.</summary>
    Flatten,
}

/// <summary>Options for <see cref="Scenes.Save(World, string, ReadOnlySpan{Entity}, SceneSaveOptions)"/> and its overloads.</summary>
public sealed record SceneSaveOptions
{
    /// <summary>The defaults: every entity, linked instances as references. What the overloads without options use.</summary>
    public static readonly SceneSaveOptions Default = new();

    /// <summary>
    /// What an editor uses to save the scene being edited: <see cref="AuthoredOnly"/> on, linked instances as
    /// references.
    /// </summary>
    public static readonly SceneSaveOptions Editor = new() { AuthoredOnly = true };

    /// <summary>
    /// What an editor uses for a session snapshot it restores itself (e.g. before restarting to reload game code): the
    /// whole world, runtime entities included, with <see cref="Authored"/> marks and their ids written into the file
    /// (as <c>"yeti.authored": {}</c> on each authored entity), linked instances as references. Spawn it back with
    /// <see cref="Scenes.SpawnAll(SceneHandle, World, Span{Entity}, Entity)"/> <i>without</i>
    /// <see cref="SpawnOptions.Authored"/>: each entity comes back authored exactly when it was, with the same id, so
    /// a later <see cref="Editor"/> save still leaves runtime entities out and writes the same ids. Script fields are
    /// flushed first, as for every save. Not saved: <see cref="TransientAttribute"/> components and linked content's
    /// runtime state (the content is spawned again from its source). Same settings as <see cref="Default"/>, named for
    /// clarity.
    /// </summary>
    public static readonly SceneSaveOptions Session = new();

    /// <summary>
    /// Save only entities with <see cref="Authored"/> (default false). Others are skipped, but their authored
    /// descendants are still saved, as roots. <see cref="Authored"/> itself isn't written: every entity in the file is
    /// authored. Ids come from <see cref="Authored.Id"/>.
    /// </summary>
    public bool AuthoredOnly { get; init; }

    /// <summary>How linked instances are written (default <see cref="NestedSceneSaveMode.Reference"/>).</summary>
    public NestedSceneSaveMode NestedScenes { get; init; } = NestedSceneSaveMode.Reference;

    /// <summary>
    /// Decides per entity and component (or tag) type whether it is written; <c>null</c> (the default) writes all
    /// non-<see cref="TransientAttribute"/> ones. For leaving out components that game code adds at run time.
    /// </summary>
    public Func<Entity, Type, bool>? ComponentFilter { get; init; }
}

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Assets;
using Yeti.Transforms;

namespace Yeti.Scenes;

/// <summary>
/// Saves entities to scene files and spawns them back: scenes and prefabs are the same thing. A resource added by
/// <see cref="ScenesPlugin"/>; headless.
/// </summary>
/// <remarks>
/// <para>
/// <b>Format.</b> Versioned, indented JSON, written the same way every time so it diffs well:
/// <code>
/// { "version": 1, "entities": [
///   { "id": 1, "parent": 0, "components": { "Yeti.Transforms.Transform2D": { "Position": [0, 0], ... } }, "tags": ["Game.Enemy"] } ] }
/// </code>
/// Ids are local to the file; parents come before their children. Components are sorted by name and fields keep
/// declaration order. The recommended extension is <c>.scene.json</c> (<c>.scene</c> also works).
/// </para>
/// <para>
/// <b>What is saved.</b> Every <see cref="IComponent"/> and <see cref="ITag"/>, named by <see cref="SceneNameAttribute"/>
/// or else the type's full name, except types and fields marked <see cref="TransientAttribute"/>. Components save their
/// public instance fields: primitives, enums, strings, vectors, quaternions, <see cref="Color"/>, nullables, one-dimensional
/// arrays and <see cref="List{T}"/>s (as JSON arrays; each spawn gets its own copy), plain structs of these,
/// <see cref="Entity"/> (as a file-local id, remapped on spawn, also inside arrays and lists) and asset handles
/// (<see cref="IAssetHandle{TSelf}"/>, as the asset's path, relative to <see cref="AssetServer.Root"/> when under it).
/// Types with a converter registered in <see cref="SceneValueConverters"/> are written by that converter. Any other
/// field type throws <see cref="NotSupportedException"/> naming the field. Unknown component, tag and field
/// names in a file are skipped and logged once, so a server can load scenes that contain client-only components.
/// </para>
/// <para>
/// <b>Loading.</b> Scenes are <see cref="AssetServer"/> assets of type <see cref="Scene"/>: cached, reference counted
/// and hot-reloaded. A file is parsed once; <see cref="Spawn(SceneHandle, World, Entity)"/> only copies. Asset handles in a scene are loaded when
/// the scene loads (with <c>LoadNow</c> for <see cref="Load(string)"/>, in the background for <see cref="LoadAsync"/>), and the
/// scene keeps one reference to each until it is unloaded. Files are read through <see cref="AssetServer.Files"/>, so
/// scenes load from a packed archive too. <see cref="Load(Stream, string?)"/> reads a scene that isn't an asset (a
/// save game, a download, an editor buffer).
/// </para>
/// <para>
/// <b>Lifetime (D-022).</b> A loaded scene holds references to the assets it names; spawned instances hold none.
/// Keep a prefab or scene loaded (don't <see cref="Release"/> it) for as long as its instances exist, the way Unity and
/// Godot keep prefab assets: releasing the last reference also releases those assets, and an instance whose textures
/// or meshes nobody else holds would then draw nothing. Release it only when every asset it names is held elsewhere
/// too, or when its instances are gone.
/// </para>
/// <para>
/// <b>Hot reload.</b> Saving the file reloads the <see cref="Scene"/> and raises <see cref="AssetEventKind.Reloaded"/>.
/// Later spawns use the new version. Flat copies already spawned are not changed (despawn and spawn again to update
/// them); <see cref="SceneLink">linked instances</see> follow the new version (<see cref="RefreshLinks"/>).
/// </para>
/// <para>
/// <b>Authoring.</b> An editor opens a scene with <see cref="SpawnOptions.Authored"/>, places prefabs with
/// <see cref="SpawnOptions.Linked"/> (or as flat copies), and saves with <see cref="SceneSaveOptions.Editor"/>: only
/// <see cref="Authored"/> entities are written, with stable ids, so entities game code made at run time stay out of the
/// file and re-saving an unchanged scene gives identical bytes.
/// </para>
/// </remarks>
public sealed class Scenes
{
    private readonly AssetServer _assets;
    private readonly ILogger _log;
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.Ordinal);
    private readonly Action<string, bool> _warnOnce;

    /// <summary>Creates the resource on <paramref name="assets"/>, registering the <see cref="Scene"/> loader if it isn't yet.</summary>
    /// <param name="assets">The asset server scenes load through.</param>
    /// <param name="log">Where warnings go; <c>null</c> discards them.</param>
    public Scenes(AssetServer assets, ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(assets);
        _assets = assets;
        _log = log ?? NullLogger.Instance;
        _warnOnce = WarnUnknown;
        if (!assets.HasLoader<Scene>())
            assets.Register(new SceneLoader(this));
    }

    // ---------------------------------------------------------------- saving

    /// <summary>
    /// Raised at the start of every save (and of the editor's clipboard copy), before anything is written, with the world
    /// being saved. Subscribers bring component data up to date first: <see cref="Scripting.ScriptRunner"/> writes its
    /// scripts' field values into their <see cref="Scripting.Scripts"/> components here.
    /// </summary>
    public event Action<World>? Saving;

    /// <summary>
    /// Saves <paramref name="roots"/>, each with its whole subtree, to <paramref name="path"/> (relative paths resolve
    /// against <see cref="AssetServer.Root"/>). Overwrites the file and creates its directory.
    /// </summary>
    /// <remarks>
    /// An <see cref="Entity"/> field pointing outside the saved entities is saved as null, and an asset handle without a
    /// path (made in code) as empty; both log a warning. Roots inside another root's subtree are saved once.
    /// Uses <see cref="SceneSaveOptions.Default"/>: every entity, linked instances as references.
    /// </remarks>
    /// <exception cref="NotSupportedException">A component has a field type scenes can't store; the message names it.</exception>
    /// <exception cref="InvalidOperationException">Two component types are saved under the same name, or the file would
    /// contain a linked instance of itself.</exception>
    public void Save(World world, string path, ReadOnlySpan<Entity> roots) => Save(world, path, roots, SceneSaveOptions.Default);

    /// <summary>
    /// Saves <paramref name="roots"/>, each with its whole subtree, to <paramref name="path"/> with
    /// <paramref name="options"/>. An editor saving the scene being edited passes <see cref="SceneSaveOptions.Editor"/>
    /// (authored entities only; linked instances as references).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Layout (diff-friendly).</b> One entity object per block, one component per line, components sorted by
    /// name, fields in declaration order. An entity with <see cref="Authored"/> keeps its <see cref="Authored.Id"/> as its
    /// file id; new and duplicated ones get fresh ids, written back. Saving an unchanged scene again writes the same bytes.
    /// </para>
    /// <para>Raises <see cref="Saving"/> first. Writes to the disk, whatever <see cref="AssetServer.Files"/> reads.</para>
    /// </remarks>
    /// <inheritdoc cref="Save(World, string, ReadOnlySpan{Entity})" path="/exception"/>
    public void Save(World world, string path, ReadOnlySpan<Entity> roots, SceneSaveOptions options)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(options);
        var fullPath = ResolveFile(path);
        CheckWorld(world, roots);
        Saving?.Invoke(world);
        var bytes = new SceneWriter(_assets, _log, options).Write(roots, fullPath, _assets.ResolvePath(fullPath));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllBytes(fullPath, bytes); // saving is an authoring action: always to disk, whatever AssetServer.Files reads
    }

    /// <summary>
    /// Writes <paramref name="roots"/>, each with its whole subtree, as scene JSON to <paramref name="stream"/> (a save
    /// game, a network message, a custom store). The same format and rules as <see cref="Save(World, string, ReadOnlySpan{Entity})"/>;
    /// asset paths under <see cref="AssetServer.Root"/> are written relative to it. The stream is left open.
    /// </summary>
    /// <exception cref="NotSupportedException">A component has a field type scenes can't store; the message names it.</exception>
    /// <exception cref="InvalidOperationException">Two component types are saved under the same name.</exception>
    public void Save(World world, Stream stream, ReadOnlySpan<Entity> roots) => Save(world, stream, roots, SceneSaveOptions.Default);

    /// <summary><see cref="Save(World, Stream, ReadOnlySpan{Entity})"/> with <paramref name="options"/>.</summary>
    /// <inheritdoc cref="Save(World, Stream, ReadOnlySpan{Entity})" path="/exception"/>
    public void Save(World world, Stream stream, ReadOnlySpan<Entity> roots, SceneSaveOptions options)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(options);
        CheckWorld(world, roots);
        Saving?.Invoke(world);
        stream.Write(new SceneWriter(_assets, _log, options).Write(roots, "stream"));
    }

    private static void CheckWorld(World world, ReadOnlySpan<Entity> roots)
    {
        foreach (var root in roots)
            if (root.IsAlive && root.World != world)
                throw new ArgumentException($"Entity {root.Id} belongs to another world.", nameof(roots));
    }

    /// <summary>Writes every root entity of <paramref name="world"/> (those without a parent), in id order, with their subtrees.</summary>
    /// <inheritdoc cref="Save(World, Stream, ReadOnlySpan{Entity})"/>
    public void Save(World world, Stream stream) => Save(world, stream, SceneSaveOptions.Default);

    /// <summary>Writes every root entity of <paramref name="world"/> with their subtrees, with <paramref name="options"/>.</summary>
    /// <inheritdoc cref="Save(World, Stream, ReadOnlySpan{Entity})" path="/exception"/>
    public void Save(World world, Stream stream, SceneSaveOptions options)
    {
        ArgumentNullException.ThrowIfNull(world);
        Save(world, stream, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(RootsOf(world)), options);
    }

    /// <summary>The entities of <paramref name="world"/> without a parent, in id order.</summary>
    internal static List<Entity> RootsOf(World world)
    {
        var roots = new List<Entity>();
        foreach (var handle in world.Store.Entities)
        {
            var entity = new Entity(handle);
            if (!entity.Parent.IsAlive) roots.Add(entity);
        }
        roots.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        return roots;
    }

    /// <summary>Saves every root entity of <paramref name="world"/> (those without a parent), in id order, with their subtrees.</summary>
    /// <inheritdoc cref="Save(World, string, ReadOnlySpan{Entity})"/>
    public void Save(World world, string path) => Save(world, path, SceneSaveOptions.Default);

    /// <summary>
    /// Saves every root entity of <paramref name="world"/> with their subtrees, with <paramref name="options"/>. The call
    /// an editor makes to save the scene it is editing: <c>scenes.Save(world, path, SceneSaveOptions.Editor)</c>.
    /// </summary>
    /// <inheritdoc cref="Save(World, string, ReadOnlySpan{Entity}, SceneSaveOptions)"/>
    public void Save(World world, string path, SceneSaveOptions options)
    {
        ArgumentNullException.ThrowIfNull(world);
        Save(world, path, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(RootsOf(world)), options);
    }

    // ---------------------------------------------------------------- loading

    /// <summary>
    /// Loads the scene at <paramref name="path"/> now, with the assets it refers to, or returns the cached handle.
    /// Adds a reference.
    /// </summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file isn't a valid scene; the message says where.</exception>
    /// <exception cref="NotSupportedException">The file's format version is newer than this engine, or a component has an unsupported field type.</exception>
    public SceneHandle Load(string path) => new(_assets.LoadNow<Scene>(path));

    /// <summary>
    /// Like <see cref="Load(string)"/>, but with <paramref name="fresh"/> true a scene that is already cached is read
    /// from its file again now (<see cref="AssetServer.ReloadNow"/>), so the result matches the file even while hot
    /// reload is off or a background reload hasn't finished (after a save, a rename's rewrite or an outside edit). The
    /// fresh version replaces the cached one under the same handle, for every holder, and linked instances of it
    /// refresh as on a hot reload. Scenes it links to are not re-read. Adds a reference.
    /// </summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file isn't a valid scene; the message says where. A cached scene keeps its previous version, and no reference is added.</exception>
    /// <exception cref="NotSupportedException">The file's format version is newer than this engine, or a component has an unsupported field type.</exception>
    public SceneHandle Load(string path, bool fresh)
    {
        var cached = fresh && _assets.TryGetId<Scene>(path, out var id) && _assets.GetState(id) == LoadState.Loaded;
        var handle = new SceneHandle(_assets.LoadNow<Scene>(path));
        if (!cached) return handle;
        try
        {
            _assets.ReloadNow(handle.Id);
        }
        catch
        {
            _assets.Release(handle.Id);
            throw;
        }
        return handle;
    }

    /// <summary>
    /// Starts loading the scene at <paramref name="path"/> in the background and returns its handle at once. Adds a
    /// reference. <see cref="TryGet"/> succeeds once <see cref="GetState"/> is <see cref="LoadState.Loaded"/>; its assets
    /// may still be loading then.
    /// </summary>
    public SceneHandle LoadAsync(string path) => new(_assets.Load<Scene>(path));

    /// <summary>
    /// Reads a scene from <paramref name="stream"/> (to its end) and loads the assets it names now. The scene is not an
    /// asset: it isn't cached or hot-reloaded, and it holds its asset references until <see cref="Unload"/>. Spawn it
    /// with <see cref="Spawn(Scene, World, Entity)"/> or <see cref="SpawnAll(Scene, World, Span{Entity}, Entity)"/>.
    /// The stream is left open.
    /// </summary>
    /// <param name="stream">The scene JSON.</param>
    /// <param name="name">A name for messages and <see cref="Scene.Path"/>; defaults to <c>"stream"</c>.</param>
    /// <exception cref="InvalidDataException">The data isn't a valid scene; the message says where.</exception>
    /// <exception cref="NotSupportedException">The format version is newer than this engine, or a component has an unsupported field type.</exception>
    public Scene Load(Stream stream, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] bytes;
        if (stream is MemoryStream { Position: 0 } memory && memory.TryGetBuffer(out var buffer) && buffer.Offset == 0 && buffer.Count == buffer.Array!.Length)
            bytes = buffer.Array;
        else
        {
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            bytes = copy.ToArray();
        }
        var scene = ParseFromMemory(bytes, string.IsNullOrEmpty(name) ? "stream" : name);
        scene.IsStandalone = true;
        return scene;
    }

    /// <summary>Releases the asset references of a scene from <see cref="Load(Stream, string?)"/>. Safe to call twice.</summary>
    /// <remarks>The same lifetime rule as <see cref="Release"/> applies: instances hold no references.</remarks>
    /// <exception cref="InvalidOperationException">The scene is an asset; release it with <see cref="Release"/>.</exception>
    public void Unload(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (!scene.IsStandalone)
            throw new InvalidOperationException($"Scene {scene.Path} is an asset; release its handle with Release instead.");
        scene.ReleaseAssets(_assets);
    }

    /// <summary>The scene's load state.</summary>
    public LoadState GetState(SceneHandle scene) => _assets.GetState(scene.Id);

    /// <summary>Drops a reference added by <see cref="Load(string)"/> or <see cref="LoadAsync"/>. At none, the scene and its asset references are released.</summary>
    /// <remarks>
    /// Spawned instances hold no references, neither to the scene nor to its assets. Releasing the scene while
    /// its instances live can therefore unload assets they still show; keep it loaded until they are gone, unless every
    /// asset it names is also held elsewhere.
    /// </remarks>
    /// <exception cref="ArgumentException">The handle is invalid.</exception>
    public void Release(SceneHandle scene) => _assets.Release(scene.Id);

    /// <summary>Gets the scene behind <paramref name="scene"/>, if it is loaded.</summary>
    public bool TryGet(SceneHandle scene, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Scene? data) =>
        _assets.TryGet<Scene>(scene.Id, out data);

    /// <summary>The scene behind <paramref name="scene"/>.</summary>
    /// <exception cref="ArgumentException">The handle is invalid or the scene isn't loaded.</exception>
    public Scene Get(SceneHandle scene) =>
        TryGet(scene, out var data) ? data : throw new ArgumentException($"Scene {scene.Id} is not loaded.", nameof(scene));

    // ---------------------------------------------------------------- spawning

    /// <summary>
    /// Creates a copy of the scene's entities in <paramref name="world"/>, with their hierarchy, and returns the root.
    /// Spawn the same scene any number of times: it is a prefab.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>With one top-level entity, that entity is the root. With several (or none), a new root is created and they
    /// become its children: it gets an identity <see cref="Transform2D"/> if every top-level entity has one, an identity
    /// <see cref="Transform3D"/> if every one has that, and no components otherwise.</item>
    /// <item><see cref="Entity"/> fields that pointed inside the scene point at the matching new entities.</item>
    /// <item>Interpolated entities start with their previous transform equal to the spawned one, as after
    /// <see cref="TransformExtensions.Teleport(Entity, Transform2D)"/>.</item>
    /// <item>If <paramref name="parent"/> is alive, the root becomes its child.</item>
    /// </list>
    /// The instance holds no asset references: keep the scene loaded while it exists (see <see cref="Release"/>).
    /// Use <see cref="SpawnAll(SceneHandle, World, Span{Entity}, Entity)"/> to get several top-level entities without a wrapping root.
    /// This makes structural changes; don't call it while iterating a query.
    /// </remarks>
    /// <exception cref="ArgumentException">The scene isn't loaded.</exception>
    public Entity Spawn(SceneHandle scene, World world, Entity parent = default) => Spawn(Get(scene), world, parent);

    /// <summary>
    /// <see cref="Spawn(SceneHandle, World, Entity)"/> with <paramref name="options"/>: mark the entities
    /// <see cref="SpawnOptions.Authored"/> (the editor opening or placing a scene), and/or make the result a
    /// <see cref="SpawnOptions.Linked"/> instance that follows the source file (see <see cref="SceneLink"/>). Without
    /// <see cref="SpawnOptions.Linked"/> the result is a flat copy, as before.
    /// </summary>
    /// <exception cref="ArgumentException">The scene isn't loaded.</exception>
    /// <exception cref="InvalidOperationException">The scene contains itself through linked scenes; the message names the chain.</exception>
    public Entity Spawn(SceneHandle scene, World world, Entity parent, SpawnOptions options)
    {
        var data = Get(scene);
        if ((options & SpawnOptions.Linked) == 0) return Spawn(data, world, parent, options);
        ArgumentNullException.ThrowIfNull(world);
        SceneLinks.CheckCycles(_assets, scene.Id);
        var authored = (options & SpawnOptions.Authored) != 0;

        bool all2D = data.RootCount > 0, all3D = data.RootCount > 0;
        foreach (var e in data.Entities)
        {
            if (e.ParentIndex >= 0) continue;
            all2D &= e.Types.Has<Transform2D>();
            all3D &= e.Types.Has<Transform3D>();
        }
        var root = all2D ? world.CreateEntity(new Transform2D(), new SceneLink { Scene = scene })
            : all3D ? world.CreateEntity(new Transform3D(), new SceneLink { Scene = scene })
            : world.CreateEntity(new SceneLink { Scene = scene });
        if (authored) root.Add(new Authored());
        SceneLinks.Expand(root, scene, _assets, authored);
        if (parent.IsAlive) parent.AddChild(root);
        return root;
    }

    /// <summary>
    /// <see cref="Spawn(SceneHandle, World, Entity)"/> for a <see cref="Scene"/> object, e.g. one from
    /// <see cref="Load(Stream, string?)"/> or <see cref="Get"/>. Keep it loaded while its instances exist.
    /// </summary>
    public Entity Spawn(Scene data, World world, Entity parent = default) => Spawn(data, world, parent, SpawnOptions.None);

    /// <summary>
    /// <see cref="Spawn(Scene, World, Entity)"/> with <paramref name="options"/>. <see cref="SpawnOptions.Linked"/>
    /// needs the scene to be a loaded asset (not one from <see cref="Load(Stream, string?)"/>).
    /// </summary>
    /// <exception cref="ArgumentException"><see cref="SpawnOptions.Linked"/> for a scene that isn't a loaded asset.</exception>
    /// <exception cref="InvalidOperationException">The scene contains itself through linked scenes.</exception>
    public Entity Spawn(Scene data, World world, Entity parent, SpawnOptions options)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(world);
        if ((options & SpawnOptions.Linked) != 0)
            return Spawn(HandleOf(data), world, parent, options);
        var entities = data.Entities;
        var created = Instantiate(data, world, (options & SpawnOptions.Authored) != 0);

        var rootCount = 0;
        var lastRoot = -1;
        for (var i = 0; i < entities.Length; i++)
            if (entities[i].ParentIndex < 0) { rootCount++; lastRoot = i; }

        Entity root;
        if (rootCount == 1)
        {
            root = created[lastRoot];
        }
        else
        {
            bool all2D = rootCount > 0, all3D = rootCount > 0;
            for (var i = 0; i < entities.Length; i++)
            {
                if (entities[i].ParentIndex >= 0) continue;
                all2D &= created[i].Has<Transform2D>();
                all3D &= created[i].Has<Transform3D>();
            }
            root = all2D ? world.CreateEntity(new Transform2D())
                : all3D ? world.CreateEntity(new Transform3D())
                : world.CreateEntity();
            if ((options & SpawnOptions.Authored) != 0) root.Add(new Authored());
            for (var i = 0; i < entities.Length; i++)
                if (entities[i].ParentIndex < 0) root.AddChild(created[i]);
        }

        if (parent.IsAlive) parent.AddChild(root);
        return root;
    }

    private SceneHandle HandleOf(Scene data)
    {
        if (!data.IsStandalone && _assets.TryGetId<Scene>(data.Path, out var id) && _assets.TryGet<Scene>(id, out var loaded) && ReferenceEquals(loaded, data))
            return new SceneHandle(id);
        throw new ArgumentException($"Scene {data.Path} isn't a loaded scene asset, so it can't be linked; load it with Load or LoadAsync.", nameof(data));
    }

    /// <summary>
    /// Like <see cref="Spawn(SceneHandle, World, Entity)"/>, but without a wrapping root: writes the scene's top-level entities, in file order, to
    /// the start of <paramref name="roots"/> and returns how many there are (<see cref="Scene.RootCount"/>). For
    /// restoring a saved world, whose roots should stay roots.
    /// </summary>
    /// <remarks>If <paramref name="parent"/> is alive, each top-level entity becomes its child. The same lifetime rule as
    /// <see cref="Spawn(SceneHandle, World, Entity)"/> applies.</remarks>
    /// <exception cref="ArgumentException">The scene isn't loaded, or <paramref name="roots"/> is shorter than <see cref="Scene.RootCount"/>.</exception>
    public int SpawnAll(SceneHandle scene, World world, Span<Entity> roots, Entity parent = default) =>
        SpawnAll(Get(scene), world, roots, parent);

    /// <summary>
    /// <see cref="SpawnAll(SceneHandle, World, Span{Entity}, Entity)"/> with <paramref name="options"/>. An editor opens
    /// a scene for editing with <see cref="SpawnOptions.Authored"/>, so an authored-only save writes it back with the same
    /// ids. <see cref="SpawnOptions.Linked"/> is ignored here: the top level of an opened scene isn't an instance.
    /// </summary>
    /// <inheritdoc cref="SpawnAll(SceneHandle, World, Span{Entity}, Entity)" path="/exception"/>
    public int SpawnAll(SceneHandle scene, World world, Span<Entity> roots, Entity parent, SpawnOptions options) =>
        SpawnAll(Get(scene), world, roots, parent, options);

    /// <summary>
    /// <see cref="SpawnAll(SceneHandle, World, Span{Entity}, Entity)"/> for a <see cref="Scene"/> object, e.g. one from
    /// <see cref="Load(Stream, string?)"/>.
    /// </summary>
    public int SpawnAll(Scene data, World world, Span<Entity> roots, Entity parent = default) =>
        SpawnAll(data, world, roots, parent, SpawnOptions.None);

    /// <summary><see cref="SpawnAll(Scene, World, Span{Entity}, Entity)"/> with <paramref name="options"/> (see <see cref="SpawnAll(SceneHandle, World, Span{Entity}, Entity, SpawnOptions)"/>).</summary>
    public int SpawnAll(Scene data, World world, Span<Entity> roots, Entity parent, SpawnOptions options) =>
        SpawnAll(data, world, roots, parent, options, out _);

    /// <summary>The same, with every entity made, by its place in <see cref="Scene.Entities"/>.</summary>
    internal static int SpawnAll(Scene data, World world, Span<Entity> roots, Entity parent, SpawnOptions options, out Entity[] created)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(world);
        if (roots.Length < data.RootCount)
            throw new ArgumentException($"The scene has {data.RootCount} top-level entities but {nameof(roots)} holds only {roots.Length}.", nameof(roots));
        var entities = data.Entities;
        created = Instantiate(data, world, (options & SpawnOptions.Authored) != 0);
        var n = 0;
        for (var i = 0; i < entities.Length; i++)
        {
            if (entities[i].ParentIndex >= 0) continue;
            roots[n++] = created[i];
            if (parent.IsAlive) parent.AddChild(created[i]);
        }
        return n;
    }

    /// <summary>Creates the scene's entities with their components, references and hierarchy; returns them by scene index.</summary>
    /// <remarks>Linked instances in the scene are expanded (their content spawned) when their source is loaded.</remarks>
    internal static Entity[] Instantiate(Scene data, World world) => Instantiate(data, world, authored: false);

    /// <summary>Creates the scene's entities; <paramref name="authored"/> adds <see cref="Authored"/> with each file id.</summary>
    /// <exception cref="InvalidOperationException">The scene contains itself through linked scenes.</exception>
    internal static Entity[] Instantiate(Scene data, World world, bool authored)
    {
        if (data.LinkIndices.Length > 0 && data.Server != null)
            SceneLinks.CheckCycles(data.Server, data);
        return Instantiate(data, world, authored, content: false, depth: 0);
    }

    /// <summary>
    /// Creates the entities of <paramref name="data"/>. <paramref name="authored"/> adds <see cref="Authored"/> (with the
    /// file id); <paramref name="content"/> tags them <see cref="SceneLinkContent"/> (they are a link's content).
    /// </summary>
    internal static Entity[] Instantiate(Scene data, World world, bool authored, bool content, int depth)
    {
        var entities = data.Entities;
        var created = new Entity[entities.Length];

        // Each entity is created directly in its final archetype, so there are no per-component moves.
        for (var i = 0; i < entities.Length; i++)
        {
            var types = entities[i].Types;
            var tags = entities[i].Tags;
            if (authored) types.Add(SceneLinks.AuthoredType);
            if (content)
            {
                types.Add(SceneLinks.PartType);
                tags.Add(SceneLinks.ContentTag);
            }
            var archetype = world.Store.GetArchetype(in types, in tags);
            created[i] = new Entity(archetype.CreateEntity());
        }

        for (var i = 0; i < entities.Length; i++)
        {
            var handle = created[i].Handle;
            var marker = false;
            foreach (var template in entities[i].Components)
            {
                var value = template.Box;
                if (!template.Meta.Marker && template.Meta.Struct.NeedsCopy)
                    value = SceneSchema.CopyStruct(template.Meta.Struct, value); // instances share no arrays or lists
                else if (template.EntityRefs != null)
                    value = RuntimeHelpers.GetObjectValue(value)!; // a copy of the box, patched for this spawn
                if (template.EntityRefs != null)
                {
                    foreach (var reference in template.EntityRefs)
                        SceneSchema.SetPath(value, reference.Path, 0, reference.TargetIndex >= 0 ? created[reference.TargetIndex] : default(Entity));
                }
                template.Meta.Set!(handle, value);
                marker |= template.Meta.Marker;
            }
            if (marker) ResetInterpolation(created[i]); // after the transform is set
            if (created[i].Has<Authored>()) created[i].Get<Authored>().Id = entities[i].LocalId;
        }

        for (var i = 0; i < entities.Length; i++)
        {
            var p = entities[i].ParentIndex;
            if (p >= 0) created[p].AddChild(created[i]);
        }

        // Linked instances inside this scene: spawn their content under them, authored exactly when the root is (a
        // session snapshot spawns without SpawnOptions.Authored, but its roots carry Authored from the file), as
        // RefreshLink does.
        if (data.Server is { } server)
            foreach (var index in data.LinkIndices)
                SceneLinks.Expand(created[index], created[index].Get<SceneLink>().Scene, server, created[index].Has<Authored>(), depth + 1);
        return created;
    }

    // ---------------------------------------------------------------- linked instances

    /// <summary>
    /// Whether <see cref="SceneLink"/> instances follow their source automatically: when a source scene is reloaded or
    /// finishes loading, <see cref="ScenesPlugin"/>'s system calls <see cref="RefreshLinks"/> for it. Default true;
    /// turn it off to refresh by hand (e.g. at a safe moment in a game that hot-reloads levels).
    /// </summary>
    public bool AutoRefreshLinks { get; set; } = true;

    /// <summary>
    /// Unlinks a linked instance: removes its <see cref="SceneLink"/> and turns its content into plain entities that are
    /// saved with the parent scene ("make local copy"). Linked instances nested inside it stay linked. Authored content
    /// entities get fresh ids at the next save.
    /// </summary>
    /// <returns>The same root, now a plain entity.</returns>
    /// <exception cref="ArgumentException"><paramref name="instance"/> isn't a linked instance root.</exception>
    /// <remarks>Structural changes: don't call it while iterating a query.</remarks>
    public Entity MakeLocal(Entity instance)
    {
        if (!instance.IsAlive || !instance.Has<SceneLink>())
            throw new ArgumentException($"{instance} is not the root of a linked scene instance (it has no SceneLink).", nameof(instance));
        LinkOverrides.HandDown(instance);
        var content = SceneLinks.ContentChildren(instance);
        instance.Remove<SceneLink>();
        var authored = instance.Has<Authored>(); // local content of an authored root is saved with it
        foreach (var child in content)
            SceneLinks.Unmark(child, authored);
        return instance;
    }

    /// <summary>
    /// Re-spawns the content of every linked instance of <paramref name="scene"/> in <paramref name="world"/> from the
    /// scene's current version, keeping each root (its transform, parent and components). Returns how many instances
    /// were refreshed. Called automatically on reload while <see cref="AutoRefreshLinks"/> is on.
    /// </summary>
    /// <remarks>
    /// An instance whose source now contains itself is not refreshed (it keeps its previous content) and the cycle is
    /// logged as an error. Structural
    /// changes: don't call it while iterating a query.
    /// </remarks>
    public int RefreshLinks(World world, SceneHandle scene)
    {
        ArgumentNullException.ThrowIfNull(world);
        var roots = new List<Entity>();
        foreach (var chunk in world.Query<SceneLink>().Chunks)
        {
            var links = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < links.Length; i++)
                if (links[i].Scene == scene) roots.Add(entities[i]);
        }
        foreach (var root in roots) RefreshLink(root, onlyIfEmpty: false);
        return roots.Count;
    }

    /// <summary>
    /// Whether every linked instance (<see cref="SceneLink"/>) in the subtrees of <paramref name="roots"/>, at any depth,
    /// has its content: the "scene ready" signal. A link's content is spawned with it when its source is loaded, but a
    /// source still loading (a scene loaded with <see cref="LoadAsync"/> or through the <see cref="SceneManager"/>, whose
    /// links load in the background) fills in on a later frame, in <see cref="Phase.First"/>. Apply saved state, or
    /// anything else that must see the content, once this is true.
    /// </summary>
    /// <remarks>
    /// A link whose source failed to load, isn't loaded at all, or is empty counts as ready (nothing is coming). With
    /// <see cref="AutoRefreshLinks"/> off, content arrives only when the game calls <see cref="RefreshLinks"/>. Walks the
    /// subtrees; meant for a check after spawning, not every frame for a whole world.
    /// </remarks>
    public bool LinksReady(ReadOnlySpan<Entity> roots)
    {
        foreach (var root in roots)
            if (!LinksReady(root)) return false;
        return true;
    }

    /// <summary><see cref="LinksReady(ReadOnlySpan{Entity})"/> for one subtree.</summary>
    public bool LinksReady(Entity root)
    {
        if (!root.IsAlive) return true;
        if (root.TryGet<SceneLink>(out var link) && link.Scene.Id is var id and > 0)
        {
            switch (_assets.GetState(id))
            {
                case LoadState.Loading:
                    return false;
                case LoadState.Loaded when _assets.TryGet<Scene>(id, out var source) && source.RootCount > 0:
                    var filled = false;
                    foreach (var child in root.Children)
                        if (child.HasTag<SceneLinkContent>()) { filled = true; break; }
                    if (!filled) return false; // loaded, spawned before it was: the link system fills it next frame
                    break;
            }
        }
        foreach (var child in root.Children)
            if (!LinksReady(child)) return false;
        return true;
    }

    /// <summary>Re-spawns one linked instance's content (or only fills it when it has none yet).</summary>
    internal void RefreshLink(Entity root, bool onlyIfEmpty)
    {
        if (!root.IsAlive || !root.TryGet<SceneLink>(out var link)) return;
        var existing = SceneLinks.ContentChildren(root);
        if (onlyIfEmpty && existing.Count > 0) return;
        try
        {
            SceneLinks.CheckCycles(_assets, link.Scene.Id);
        }
        catch (InvalidOperationException e)
        {
            _log.LogError("Linked scene instance {Entity} was not refreshed: {Reason}", root.Id, e.Message);
            return;
        }
        var owner = LinkOverrides.OwnerOf(root);
        var before = LinkRefreshed != null && owner.IsAlive ? LinkOverrides.Index(owner) : null;
        foreach (var child in existing)
            if (child.IsAlive) child.DeleteTree();
        SceneLinks.Expand(root, link.Scene, _assets, root.Has<Authored>());
        // The instances around this one may differ inside it: put those differences back, the outermost last.
        for (var outer = LinkOverrides.OuterLink(root); outer.IsAlive; outer = LinkOverrides.OuterLink(outer))
            if (outer.Has<SceneOverrides>() && LinkOverrides.PathOf(root, outer) is { } path) Overrides.Apply(outer, path + "/");
        if (before == null) return;
        var map = new Dictionary<Entity, Entity>();
        var now = LinkOverrides.Index(owner);
        foreach (var (target, old) in before)
            if (now.TryGetValue(target, out var fresh) && fresh != old) map[old] = fresh;
        if (map.Count > 0) LinkRefreshed?.Invoke(map);
    }

    /// <summary>
    /// Raised after an instance's content was spawned again: each old content entity with the one that took its place (the
    /// editor's selection and history follow them).
    /// </summary>
    internal event Action<IReadOnlyDictionary<Entity, Entity>>? LinkRefreshed;

    // ---------------------------------------------------------------- overrides

    private LinkOverrides Overrides => LinkOverrides.For(_assets);

    /// <summary>
    /// Records how a linked instance differs from its source, as <see cref="SceneOverrides"/> on its root, so the
    /// differences survive reloads and are saved with it. The editor calls it after every edit; game code that changes an
    /// instance's entities calls it to keep the changes.
    /// </summary>
    /// <param name="instance">The instance's root or any entity of its content. The outermost instance is the one compared.</param>
    /// <returns>Whether the list changed. False too while the source isn't loaded or was reloaded since the content was spawned.</returns>
    /// <remarks>
    /// Compares every saved component, tag and script with a clean copy of the source, so call it on demand, not every frame.
    /// Values of live scripts count once they are written back (<see cref="Scripting.ScriptRunner.Flush(Entity)"/>).
    /// A structural change: don't call it while iterating a query.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="instance"/> isn't part of a linked instance.</exception>
    public bool CaptureOverrides(Entity instance) => Overrides.Capture(RequireOwner(instance), null);

    /// <summary><see cref="CaptureOverrides(Entity)"/> comparing only <paramref name="touched"/>; what was recorded for the rest stays.</summary>
    internal bool CaptureOverrides(Entity root, IReadOnlySet<Entity> touched) => Overrides.Capture(root, touched);

    /// <summary>
    /// Each override of a linked instance and whether it is in effect, in the order of <see cref="SceneOverrides.Items"/>. One
    /// whose entity, component or field no longer exists in the source is kept in the list but does nothing.
    /// </summary>
    /// <param name="instance">The instance's root or any entity of its content.</param>
    /// <exception cref="ArgumentException"><paramref name="instance"/> isn't part of a linked instance.</exception>
    public IReadOnlyList<(SceneOverride Override, SceneOverrideState State)> CheckOverrides(Entity instance) => Overrides.Check(RequireOwner(instance));

    /// <summary>
    /// Sets overridden values, components, tags and scripts of a linked instance back to its source's, and drops them from
    /// <see cref="SceneOverrides"/>.
    /// </summary>
    /// <param name="instance">The instance's root or any entity of its content.</param>
    /// <param name="which">Which overrides to revert; null for all of them.</param>
    /// <returns>How many were reverted.</returns>
    /// <exception cref="ArgumentException"><paramref name="instance"/> isn't part of a linked instance.</exception>
    public int RevertOverrides(Entity instance, Func<SceneOverride, bool>? which = null) => Overrides.Revert(RequireOwner(instance), which ?? (static _ => true));

    /// <summary>Applies a linked instance's recorded overrides to its content again (an editor's undo of a revert).</summary>
    internal void ReapplyOverrides(Entity root) => Overrides.Apply(root);

    /// <summary>
    /// Moves overrides of a linked instance into its source: writes them to the source's file on disk, reloads it, so every
    /// instance follows, and drops them from this instance. One inside a nested instance becomes an override in the source's
    /// file. Those that refer to entities outside the instance, or whose target is gone, stay.
    /// </summary>
    /// <param name="instance">The instance's root or any entity of its content.</param>
    /// <param name="which">Which overrides to apply; null for all of them.</param>
    /// <returns>How many were moved.</returns>
    /// <exception cref="ArgumentException"><paramref name="instance"/> isn't part of a linked instance.</exception>
    /// <exception cref="InvalidOperationException">The source isn't loaded from a file on disk.</exception>
    public int ApplyOverridesToSource(Entity instance, Func<SceneOverride, bool>? which = null)
    {
        var root = RequireOwner(instance);
        var bytes = BuildSource(root, which ?? (static _ => true), out var file, out var rest);
        var moved = (root.TryGet<SceneOverrides>(out var o) ? o.Items?.Length ?? 0 : 0) - rest.Length;
        if (moved > 0) ReplaceSource(root, file, bytes, rest);
        return moved;
    }

    /// <summary>What <see cref="ApplyOverridesToSource"/> would write: the source's new file and the overrides that would stay.</summary>
    internal byte[] BuildSource(Entity root, Func<SceneOverride, bool> which, out string file, out SceneOverride[] rest) =>
        Overrides.BuildSource(root, which, out file, out rest);

    /// <summary>Writes an instance's source file, gives the instance these overrides, and refreshes every instance of the source.</summary>
    internal void ReplaceSource(Entity root, string file, byte[] bytes, SceneOverride[] overrides)
    {
        File.WriteAllBytes(file, bytes);
        if (root.Has<SceneOverrides>()) root.Get<SceneOverrides>().Items = overrides;
        else if (overrides.Length > 0) root.Add(new SceneOverrides { Items = overrides });
        var scene = root.Get<SceneLink>().Scene;
        _assets.ReloadNow(scene.Id);
        RefreshLinks(root.World, scene);
    }

    private static Entity RequireOwner(Entity instance)
    {
        var owner = LinkOverrides.OwnerOf(instance);
        return owner.IsAlive ? owner : throw new ArgumentException($"{instance} isn't part of a linked scene instance.", nameof(instance));
    }

    /// <summary>
    /// Whether linking <paramref name="nested"/> into the scene file at <paramref name="scenePath"/> would make that file
    /// contain itself (directly or through scenes <paramref name="nested"/> links to). The editor asks before placing a
    /// linked instance; <see cref="Save(World, string, ReadOnlySpan{Entity}, SceneSaveOptions)"/> refuses such a file.
    /// </summary>
    /// <param name="scenePath">The scene file being edited (relative to <see cref="AssetServer.Root"/> or absolute).</param>
    /// <param name="nested">The scene to link.</param>
    /// <param name="chain">The chain of scene files that closes the cycle, for the message; null when there is none.</param>
    public bool WouldContainItself(string scenePath, SceneHandle nested, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? chain)
    {
        ArgumentException.ThrowIfNullOrEmpty(scenePath);
        var target = _assets.ResolvePath(scenePath);
        var steps = new List<string>();
        if (nested.IsValid && SceneLinks.Reaches(_assets, nested.Id, target, steps))
        {
            chain = SceneLinks.Short(target) + " → " + string.Join(" → ", steps);
            return true;
        }
        chain = null;
        return false;
    }

    internal static void ResetInterpolation(Entity entity)
    {
        if (entity.Has<PreviousTransform2D>() && entity.TryGet<Transform2D>(out var t2))
            entity.Get<PreviousTransform2D>().Value = t2;
        if (entity.Has<PreviousTransform3D>() && entity.TryGet<Transform3D>(out var t3))
            entity.Get<PreviousTransform3D>().Value = t3;
    }

    // ---------------------------------------------------------------- internals

    private string ResolveFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (AssetServer.IsVirtualPath(path))
            throw new ArgumentException($"Can't save a scene to the virtual path '{path}'.", nameof(path));
        return Path.GetFullPath(path, _assets.Root);
    }

    private void WarnUnknown(string name, bool transient)
    {
        if (!_warned.TryAdd(name, 0)) return;
        if (transient)
            _log.LogWarning("Scene data contains '{Name}', which is [Transient] (runtime-only); it is skipped", name);
        else if (SceneSchema.WhyUnusable(name) is { } why)
            _log.LogError("Scene data names '{Name}', which can't be used: {Reason}. It is skipped", name, why);
        else
            _log.LogWarning("Scene data names '{Name}', which no loaded type matches; it is skipped (this is expected on a server for client-only components)", name);
    }

    internal Scene Parse(byte[] utf8, string path) => new SceneReader(path, _log, _warnOnce).Read(utf8);

    /// <summary>
    /// Engine-internal (the editor's clipboard): writes <paramref name="roots"/> with their subtrees as scene JSON
    /// in memory, with the same writer and rules as <see cref="Save(World, string, ReadOnlySpan{Entity})"/>.
    /// </summary>
    internal byte[] WriteToMemory(ReadOnlySpan<Entity> roots, string displayPath)
    {
        if (roots.Length > 0 && roots[0].IsAlive) Saving?.Invoke(roots[0].World);
        return new SceneWriter(_assets, _log).Write(roots, displayPath);
    }

    /// <summary>
    /// Engine-internal (the editor's clipboard): parses scene JSON that isn't a file and loads the assets it
    /// names now. The returned scene holds those asset references until <see cref="Scene.ReleaseAssets"/>; spawn it
    /// with <see cref="Instantiate(Scene, World)"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">The text isn't a valid scene.</exception>
    /// <exception cref="NotSupportedException">The format version is too new, or a field type is unsupported.</exception>
    internal Scene ParseFromMemory(byte[] utf8, string displayPath)
    {
        var scene = Parse(utf8, displayPath);
        scene.ResolveAssets(_assets, synchronous: true, _log);
        return scene;
    }

    /// <summary>Loads scene and prefab files.</summary>
    private sealed class SceneLoader(Scenes scenes) : IAssetLoader<Scene>
    {
        private static readonly string[] SceneExtensions = [".json", ".scene"];

        public IReadOnlyList<string> Extensions => SceneExtensions;

        public Scene? LoadOnWorker(AssetLoadContext context) => scenes.Parse(context.ReadAllBytes(), context.Path);

        public bool FinishOnMainThread(Scene asset, AssetLoadContext context)
        {
            asset.ResolveAssets(scenes._assets, context.IsSynchronous, scenes._log);
            return true;
        }

        public void Unload(Scene asset) => asset.ReleaseAssets(scenes._assets);
    }
}

/// <summary>
/// Adds the <see cref="Scenes"/>, <see cref="SceneManager"/> and <see cref="ActiveSceneSettings"/> resources, registers
/// the <see cref="Scene"/> asset loader, and runs the scene manager in <see cref="Phase.First"/> (right after the asset
/// server), followed by the <see cref="ActiveSceneSettings"/> update. <see cref="App"/>
/// adds it automatically (<see cref="DefaultPlugins.Scenes"/>); it is headless and runs on servers.
/// </summary>
/// <remarks>Needs an <see cref="AssetServer"/> resource, from <see cref="AssetsPlugin"/> or a replacement; it throws
/// <see cref="InvalidOperationException"/> when building without one.</remarks>
public sealed class ScenesPlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        if (!app.Resources.TryGet<AssetServer>(out var assets))
            throw new InvalidOperationException(
                "ScenesPlugin needs an AssetServer resource: keep DefaultPlugins.Assets, or add a plugin that inserts one in AppConfig.EarlyPlugins.");
        var scenes = app.Resources.GetOrInsert(() => new Scenes(assets, app.CreateLogger<Scenes>()));
        var manager = app.Resources.GetOrInsert(() => new SceneManager(app.World, scenes, assets, app.Time, app.CreateLogger<SceneManager>()));
        app.AddSystem(Phase.First, new SceneManagerSystem(manager), SystemOrder.Engine + 100);
        var settings = app.Resources.GetOrInsert(() => new ActiveSceneSettings(app.World, manager, app.CreateLogger<ActiveSceneSettings>()));
        app.AddSystem(Phase.First, new SceneSettingsSystem(settings), SystemOrder.Engine + 101);
        app.AddSystem(Phase.First, new SceneLinkSystem(scenes, assets, app.World), SystemOrder.Engine + 102);
        app.WorldRestored += _ => RefreshStale(scenes, assets, app.World);
    }

    /// <summary>
    /// After a bulk restore (an editor's Stop, an undo that recreates a subtree), restored linked instances may hold
    /// content copied before their source was reloaded: refresh those whose source changed since (by
    /// <see cref="AssetServer.GetRevision"/>).
    /// </summary>
    private static void RefreshStale(Scenes scenes, AssetServer assets, World world)
    {
        if (!scenes.AutoRefreshLinks) return;
        List<Entity>? stale = null;
        foreach (var chunk in world.Query<SceneLink>().Chunks)
        {
            var links = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < links.Length; i++)
            {
                var id = links[i].Scene.Id;
                if (id > 0 && assets.GetState(id) == LoadState.Loaded && assets.GetRevision(id) != links[i].Revision)
                    (stale ??= []).Add(entities[i]);
            }
        }
        if (stale == null) return;
        foreach (var root in stale) scenes.RefreshLink(root, onlyIfEmpty: false);
    }

    /// <summary>Refreshes linked instances whose source scene was reloaded (or finished loading after they spawned).</summary>
    private sealed class SceneLinkSystem(Scenes scenes, AssetServer assets, World world) : GameSystem
    {
        private readonly Query<SceneLink> _links = world.Query<SceneLink>();
        private readonly List<Entity> _roots = [];

        protected override void OnUpdate()
        {
            if (!scenes.AutoRefreshLinks) return;
            foreach (var e in assets.Events)
            {
                if (e.AssetType != typeof(Scene) || e.Kind is not (AssetEventKind.Loaded or AssetEventKind.Reloaded)) continue;
                _roots.Clear();
                foreach (var chunk in _links.Chunks)
                {
                    var links = chunk.Span1;
                    var entities = chunk.Entities;
                    for (var i = 0; i < links.Length; i++)
                        if (links[i].Scene.Id == e.Id && (e.Kind == AssetEventKind.Loaded || links[i].Revision != assets.GetRevision(e.Id)))
                            _roots.Add(entities[i]); // not one that was refreshed already
                }
                foreach (var root in _roots)
                    scenes.RefreshLink(root, onlyIfEmpty: e.Kind == AssetEventKind.Loaded);
                _roots.Clear();
            }
        }
    }

    /// <summary>Finds the scene's <see cref="SceneSettings"/> each frame.</summary>
    private sealed class SceneSettingsSystem(ActiveSceneSettings settings) : GameSystem
    {
        protected override void OnUpdate() => settings.Update();
    }

    /// <summary>Runs scene changes and transitions.</summary>
    private sealed class SceneManagerSystem(SceneManager manager) : GameSystem
    {
        protected override void OnUpdate() => manager.Update();
    }
}

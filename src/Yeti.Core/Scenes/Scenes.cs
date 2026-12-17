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
/// Later spawns use the new version; instances already spawned are not changed (despawn and spawn again to update them).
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
    /// Saves <paramref name="roots"/>, each with its whole subtree, to <paramref name="path"/> (relative paths resolve
    /// against <see cref="AssetServer.Root"/>). Overwrites the file and creates its directory.
    /// </summary>
    /// <remarks>
    /// An <see cref="Entity"/> field pointing outside the saved entities is saved as null, and an asset handle without a
    /// path (made in code) as empty; both log a warning. Roots inside another root's subtree are saved once.
    /// </remarks>
    /// <exception cref="NotSupportedException">A component has a field type scenes can't store; the message names it.</exception>
    /// <exception cref="InvalidOperationException">Two component types are saved under the same name.</exception>
    public void Save(World world, string path, ReadOnlySpan<Entity> roots)
    {
        ArgumentNullException.ThrowIfNull(world);
        var fullPath = ResolveFile(path);
        foreach (var root in roots)
            if (root.IsAlive && root.World != world)
                throw new ArgumentException($"Entity {root.Id} belongs to another world.", nameof(roots));
        var bytes = new SceneWriter(_assets, _log).Write(roots, fullPath);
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
    public void Save(World world, Stream stream, ReadOnlySpan<Entity> roots)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(stream);
        foreach (var root in roots)
            if (root.IsAlive && root.World != world)
                throw new ArgumentException($"Entity {root.Id} belongs to another world.", nameof(roots));
        stream.Write(new SceneWriter(_assets, _log).Write(roots, "stream"));
    }

    /// <summary>Writes every root entity of <paramref name="world"/> (those without a parent), in id order, with their subtrees.</summary>
    /// <inheritdoc cref="Save(World, Stream, ReadOnlySpan{Entity})"/>
    public void Save(World world, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(world);
        Save(world, stream, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(RootsOf(world)));
    }

    private static List<Entity> RootsOf(World world)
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
    public void Save(World world, string path)
    {
        ArgumentNullException.ThrowIfNull(world);
        Save(world, path, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(RootsOf(world)));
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
    /// <remarks>The same lifetime rule as <see cref="Release"/> applies (D-022): instances hold no references.</remarks>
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
    /// Spawned instances hold no references, neither to the scene nor to its assets (D-022). Releasing the scene while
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
    /// The instance holds no asset references: keep the scene loaded while it exists (see <see cref="Release"/>, D-022).
    /// Use <see cref="SpawnAll(SceneHandle, World, Span{Entity}, Entity)"/> to get several top-level entities without a wrapping root.
    /// This makes structural changes; don't call it while iterating a query.
    /// </remarks>
    /// <exception cref="ArgumentException">The scene isn't loaded.</exception>
    public Entity Spawn(SceneHandle scene, World world, Entity parent = default) => Spawn(Get(scene), world, parent);

    /// <summary>
    /// <see cref="Spawn(SceneHandle, World, Entity)"/> for a <see cref="Scene"/> object, e.g. one from
    /// <see cref="Load(Stream, string?)"/> or <see cref="Get"/>. Keep it loaded while its instances exist.
    /// </summary>
    public Entity Spawn(Scene data, World world, Entity parent = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(world);
        var entities = data.Entities;
        var created = Instantiate(data, world);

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
            for (var i = 0; i < entities.Length; i++)
                if (entities[i].ParentIndex < 0) root.AddChild(created[i]);
        }

        if (parent.IsAlive) parent.AddChild(root);
        return root;
    }

    /// <summary>
    /// Like <see cref="Spawn(SceneHandle, World, Entity)"/>, but without a wrapping root: writes the scene's top-level entities, in file order, to
    /// the start of <paramref name="roots"/> and returns how many there are (<see cref="Scene.RootCount"/>). For
    /// restoring a saved world, whose roots should stay roots.
    /// </summary>
    /// <remarks>If <paramref name="parent"/> is alive, each top-level entity becomes its child. The same lifetime rule as
    /// <see cref="Spawn(SceneHandle, World, Entity)"/> applies (D-022).</remarks>
    /// <exception cref="ArgumentException">The scene isn't loaded, or <paramref name="roots"/> is shorter than <see cref="Scene.RootCount"/>.</exception>
    public int SpawnAll(SceneHandle scene, World world, Span<Entity> roots, Entity parent = default) =>
        SpawnAll(Get(scene), world, roots, parent);

    /// <summary>
    /// <see cref="SpawnAll(SceneHandle, World, Span{Entity}, Entity)"/> for a <see cref="Scene"/> object, e.g. one from
    /// <see cref="Load(Stream, string?)"/>.
    /// </summary>
    public int SpawnAll(Scene data, World world, Span<Entity> roots, Entity parent = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(world);
        if (roots.Length < data.RootCount)
            throw new ArgumentException($"The scene has {data.RootCount} top-level entities but {nameof(roots)} holds only {roots.Length}.", nameof(roots));
        var entities = data.Entities;
        var created = Instantiate(data, world);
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
    internal static Entity[] Instantiate(Scene data, World world)
    {
        var entities = data.Entities;
        var created = new Entity[entities.Length];

        // Each entity is created directly in its final archetype, so there are no per-component moves.
        for (var i = 0; i < entities.Length; i++)
        {
            var archetype = world.Store.GetArchetype(in entities[i].Types, in entities[i].Tags);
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
        }

        for (var i = 0; i < entities.Length; i++)
        {
            var p = entities[i].ParentIndex;
            if (p >= 0) created[p].AddChild(created[i]);
        }
        return created;
    }

    private static void ResetInterpolation(Entity entity)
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
        else
            _log.LogWarning("Scene data names '{Name}', which no loaded type matches; it is skipped (this is expected on a server for client-only components)", name);
    }

    internal Scene Parse(byte[] utf8, string path) => new SceneReader(path, _log, _warnOnce).Read(utf8);

    /// <summary>
    /// Engine-internal (the editor's clipboard, D-029): writes <paramref name="roots"/> with their subtrees as scene JSON
    /// in memory, with the same writer and rules as <see cref="Save(World, string, ReadOnlySpan{Entity})"/>.
    /// </summary>
    internal byte[] WriteToMemory(ReadOnlySpan<Entity> roots, string displayPath) => new SceneWriter(_assets, _log).Write(roots, displayPath);

    /// <summary>
    /// Engine-internal (the editor's clipboard, D-029): parses scene JSON that isn't a file and loads the assets it
    /// names now. The returned scene holds those asset references until <see cref="Scene.ReleaseAssets"/>; spawn it
    /// with <see cref="Instantiate"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">The text isn't a valid scene.</exception>
    /// <exception cref="NotSupportedException">The format version is too new, or a field type is unsupported.</exception>
    internal Scene ParseFromMemory(byte[] utf8, string displayPath)
    {
        var scene = Parse(utf8, displayPath);
        scene.ResolveAssets(_assets, synchronous: true, _log);
        return scene;
    }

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
    }

    private sealed class SceneSettingsSystem(ActiveSceneSettings settings) : GameSystem
    {
        protected override void OnUpdate() => settings.Update();
    }

    private sealed class SceneManagerSystem(SceneManager manager) : GameSystem
    {
        protected override void OnUpdate() => manager.Update();
    }
}

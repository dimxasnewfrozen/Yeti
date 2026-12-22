using Microsoft.Extensions.Logging;
using Yeti.Assets;
using FComponentTypes = Friflo.Engine.ECS.ComponentTypes;
using FTags = Friflo.Engine.ECS.Tags;

namespace Yeti.Scenes;

/// <summary>A handle to a <see cref="Scene"/> loaded by <see cref="Scenes"/>. <c>default</c> is invalid.</summary>
public readonly record struct SceneHandle : IAssetHandle<SceneHandle>
{
    internal SceneHandle(int id) => Id = id;

    /// <summary>The scene's <see cref="AssetServer"/> id: 1-based, 0 means invalid.</summary>
    public int Id { get; }

    /// <summary>True if the handle came from <see cref="Scenes.Load(string)"/> or <see cref="Scenes.LoadAsync"/> (the scene may not be loaded).</summary>
    public bool IsValid => Id > 0;

    /// <inheritdoc />
    public int AssetId => Id;

    /// <inheritdoc />
    public static Type AssetType => typeof(Scene);

    /// <inheritdoc />
    public static SceneHandle FromAssetId(int id) => new(id);
}

/// <summary>
/// A loaded scene file: entities with their components, tags and hierarchy, parsed once and ready to instantiate any
/// number of times with <see cref="Scenes.Spawn(SceneHandle, World, Entity)"/>. Immutable. Get it from <see cref="Scenes.Get"/>.
/// </summary>
public sealed class Scene
{
    internal Scene(string path, int version, SceneEntity[] entities, AssetRef[] assets)
    {
        ArgumentNullException.ThrowIfNull(path);
        Path = path;
        Version = version;
        Entities = entities;
        Assets = assets;
        var links = new List<int>();
        for (var i = 0; i < entities.Length; i++)
        {
            if (entities[i].ParentIndex < 0) RootCount++;
            foreach (var c in entities[i].Components)
                if (c.Meta.Type == typeof(SceneLink)) { links.Add(i); break; }
        }
        LinkIndices = links.ToArray();
    }

    /// <summary>The absolute path the scene was loaded from, or the name given to <see cref="Scenes.Load(Stream, string?)"/>.</summary>
    public string Path { get; }

    /// <summary>The file format version.</summary>
    public int Version { get; }

    /// <summary>The number of entities a spawn creates, not counting a wrapping root (see <see cref="Scenes.Spawn(SceneHandle, World, Entity)"/>).</summary>
    public int EntityCount => Entities.Length;

    /// <summary>The number of top-level entities. With more than one, <see cref="Scenes.Spawn(SceneHandle, World, Entity)"/> wraps them in a new root.</summary>
    public int RootCount { get; }

    /// <summary>True for a scene read from a stream: not an asset, released with <see cref="Scenes.Unload"/>.</summary>
    public bool IsStandalone { get; internal set; }

    internal SceneEntity[] Entities { get; }
    internal AssetRef[] Assets { get; }

    /// <summary>Indices of the entities that carry a <see cref="SceneLink"/> (linked instances to expand on spawn).</summary>
    internal int[] LinkIndices { get; }

    /// <summary>The server that resolved the scene's assets (null before <see cref="ResolveAssets"/>); spawning expands links through it.</summary>
    internal AssetServer? Server { get; private set; }

    /// <summary>Asset ids preloaded for script fields (see <see cref="PreloadScriptAssets"/>); each holds one reference.</summary>
    private int[] _scriptAssetIds = [];

    /// <summary>
    /// Loads the assets the components refer to and writes their handles into the templates, and preloads the assets
    /// the entities' script fields name, the same way (synchronously for a scene loaded synchronously). Main thread.
    /// </summary>
    internal void ResolveAssets(AssetServer server, bool synchronous, ILogger log)
    {
        Server = server;
        AssetRef.ResolveAll(Assets, server, synchronous, log, Path, typeof(Scene));
        PreloadScriptAssets(server, synchronous, log);
    }

    /// <summary>
    /// Script asset fields are restored by the <see cref="Scripting.ScriptRunner"/> when it creates the scripts, with an
    /// ordinary <see cref="AssetServer.Load(Type, string)"/>. Loading them here first, held by the scene like its
    /// component assets, means a synchronous load and spawn gives scripts loaded assets in their first callback, and an
    /// asynchronous scene counts them in <see cref="HasPendingAssets(AssetServer)"/>. The same goes for the assets the
    /// overrides of linked instances name (<see cref="SceneOverrides"/>).
    /// </summary>
    private void PreloadScriptAssets(AssetServer server, bool synchronous, ILogger log)
    {
        List<int>? ids = null;
        foreach (var entity in Entities)
            foreach (var component in entity.Components)
            {
                if (component.Meta.Type == typeof(SceneOverrides))
                {
                    foreach (var (type, path) in LinkOverrides.AssetsOf(((SceneOverrides)component.Box).Items)) Preload(type, path);
                    continue;
                }
                if (component.Meta.Type != typeof(Scripting.Scripts)) continue;
                var items = ((Scripting.Scripts)component.Box).Items;
                if (items == null) continue;
                foreach (var item in items)
                {
                    if (item.Fields is not { Length: > 0 } fields) continue;
                    SerializedType? info = null;
                    foreach (var f in fields)
                    {
                        if (string.IsNullOrEmpty(f.Asset) || f.Name == null) continue;
                        if (info == null)
                        {
                            var type = GameTypes.Resolve(item.Type);
                            if (type == null || !typeof(Scripting.Script).IsAssignableFrom(type) || type.IsAbstract) break; // the runner warns
                            info = SerializedType.For(type);
                        }
                        if (info.Find(f.Name)?.AssetType is { } assetType) Preload(assetType, f.Asset);
                    }
                }
            }
        _scriptAssetIds = ids?.ToArray() ?? [];

        void Preload(Type assetType, string path)
        {
            if (!server.HasLoader(assetType)) return;
            if (assetType == typeof(Scene) && AssetRef.IsSelf(server, Path, path, typeof(Scene), out _)) return; // would pin itself
            try
            {
                (ids ??= []).Add(synchronous ? server.LoadNow(assetType, path) : server.Load(assetType, path));
            }
            catch (Exception e)
            {
                log.LogWarning("{Owner}: could not load asset {Asset} as {Type}: {Reason}", Path, path, assetType.Name, e.Message);
            }
        }
    }

    /// <summary>
    /// Whether an asset <see cref="ResolveAssets"/> started is still loading, including the assets of scenes this one
    /// refers to (recursively, up to <see cref="MaxPendingDepth"/> levels, which also stops reference cycles). Main thread.
    /// </summary>
    internal bool HasPendingAssets(AssetServer server) => HasPendingAssets(server, 0);

    /// <summary>How deep <see cref="HasPendingAssets(AssetServer)"/> follows scene-to-scene references.</summary>
    internal const int MaxPendingDepth = 8;

    private bool HasPendingAssets(AssetServer server, int depth)
    {
        foreach (var id in _scriptAssetIds)
            if (server.GetState(id) == LoadState.Loading) return true;
        foreach (var asset in Assets)
        {
            if (asset.LoadedId <= 0) continue;
            if (server.GetState(asset.LoadedId) == LoadState.Loading) return true;
            if (depth < MaxPendingDepth && asset.Ops.AssetType == typeof(Scene)
                && server.TryGet<Scene>(asset.LoadedId, out var child) && !ReferenceEquals(child, this)
                && child.HasPendingAssets(server, depth + 1))
                return true;
        }
        return false;
    }

    /// <summary>Drops the references <see cref="ResolveAssets"/> added. Main thread.</summary>
    internal void ReleaseAssets(AssetServer server)
    {
        AssetRef.ReleaseAll(Assets, server);
        foreach (var id in _scriptAssetIds)
            server.Release(id);
        _scriptAssetIds = [];
    }
}

/// <summary>One entity of a parsed scene.</summary>
internal sealed class SceneEntity
{
    public int LocalId;
    public int ParentIndex = -1;
    public ComponentTemplate[] Components = [];
    public FComponentTypes Types;
    public FTags Tags;
}

/// <summary>A component value to copy into each spawned entity; <see cref="EntityRefs"/> are patched per spawn.</summary>
internal sealed class ComponentTemplate(ComponentMeta meta, object box)
{
    public readonly ComponentMeta Meta = meta;
    public readonly object Box = box;
    public EntityRef[]? EntityRefs;
}

/// <summary>An <see cref="Entity"/> field inside a component, pointing at another entity of the scene.</summary>
internal readonly record struct EntityRef(PathStep[] Path, int TargetIndex);

/// <summary>An asset handle field inside a boxed value (a component template, a data asset), loaded when its owner finishes loading.</summary>
internal sealed class AssetRef(object targetBox, PathStep[] fieldPath, HandleOps ops, string assetPath)
{
    public readonly object TargetBox = targetBox;
    public readonly PathStep[] FieldPath = fieldPath;
    public readonly HandleOps Ops = ops;
    public readonly string AssetPath = assetPath;
    public int LoadedId;

    /// <summary>
    /// Loads every referenced asset (adding a reference each) and writes the handles into their boxes. An owner of
    /// <paramref name="ownerType"/> that names itself gets its handle without a reference, which would otherwise keep it
    /// loaded forever (and, loaded synchronously, recurse). Main thread.
    /// </summary>
    public static void ResolveAll(AssetRef[] refs, AssetServer server, bool synchronous, ILogger log, string ownerPath, Type ownerType)
    {
        foreach (var asset in refs)
        {
            var type = asset.Ops.AssetType;
            if (!server.HasLoader(type))
            {
                log.LogWarning("{Owner}: no loader for {Type} (is its plugin added?); {Asset} stays empty", ownerPath, type.Name, asset.AssetPath);
                continue;
            }
            if (type == ownerType && IsSelf(server, ownerPath, asset.AssetPath, ownerType, out var selfId))
            {
                SceneSchema.SetPath(asset.TargetBox, asset.FieldPath, 0, asset.Ops.FromId(selfId));
                continue;
            }
            int id;
            try
            {
                id = synchronous ? server.LoadNow(type, asset.AssetPath) : server.Load(type, asset.AssetPath);
            }
            catch (Exception e)
            {
                log.LogWarning("{Owner}: could not load {Asset} as {Type}: {Reason}", ownerPath, asset.AssetPath, type.Name, e.Message);
                continue;
            }
            asset.LoadedId = id;
            SceneSchema.SetPath(asset.TargetBox, asset.FieldPath, 0, asset.Ops.FromId(id));
        }
    }

    /// <summary>Drops the references <see cref="ResolveAll"/> added. Main thread.</summary>
    public static void ReleaseAll(AssetRef[] refs, AssetServer server)
    {
        foreach (var asset in refs)
        {
            if (asset.LoadedId > 0) server.Release(asset.LoadedId);
            asset.LoadedId = 0;
        }
    }

    internal static bool IsSelf(AssetServer server, string ownerPath, string assetPath, Type ownerType, out int id)
    {
        id = 0;
        string key;
        try { key = server.ResolvePath(assetPath); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        if (!AssetServer.PathComparer.Equals(key, server.ResolvePath(ownerPath))) return false;
        return server.TryGetId(ownerType, ownerPath, out id);
    }
}

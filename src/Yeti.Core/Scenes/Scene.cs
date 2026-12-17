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
        foreach (var e in entities)
            if (e.ParentIndex < 0) RootCount++;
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

    /// <summary>Loads the assets the components refer to and writes their handles into the templates. Main thread.</summary>
    internal void ResolveAssets(AssetServer server, bool synchronous, ILogger log)
    {
        foreach (var asset in Assets)
        {
            var type = asset.Ops.AssetType;
            if (!server.HasLoader(type))
            {
                log.LogWarning("Scene {Scene}: no loader for {Type} (is its plugin added?); {Asset} stays empty", Path, type.Name, asset.AssetPath);
                continue;
            }
            int id;
            if (type == typeof(Scene) && IsSelf(server, asset.AssetPath, out var selfId))
            {
                // A scene that names itself: point the handle at it without a reference, which would otherwise keep
                // the scene loaded forever (and, loaded synchronously, recurse).
                SceneSchema.SetPath(asset.Target.Box, asset.FieldPath, 0, asset.Ops.FromId(selfId));
                continue;
            }
            try
            {
                id = synchronous ? server.LoadNow(type, asset.AssetPath) : server.Load(type, asset.AssetPath);
            }
            catch (Exception e)
            {
                log.LogWarning("Scene {Scene}: could not load {Asset} as {Type}: {Reason}", Path, asset.AssetPath, type.Name, e.Message);
                continue;
            }
            asset.LoadedId = id;
            SceneSchema.SetPath(asset.Target.Box, asset.FieldPath, 0, asset.Ops.FromId(id));
        }
    }

    private bool IsSelf(AssetServer server, string assetPath, out int id)
    {
        id = 0;
        string key;
        try { key = server.ResolvePath(assetPath); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        return AssetServer.PathComparer.Equals(key, server.ResolvePath(Path)) && server.TryGetId<Scene>(Path, out id);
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
        foreach (var asset in Assets)
        {
            if (asset.LoadedId > 0) server.Release(asset.LoadedId);
            asset.LoadedId = 0;
        }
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

/// <summary>An asset handle field inside a component, loaded when the scene finishes loading.</summary>
internal sealed class AssetRef(ComponentTemplate target, PathStep[] fieldPath, HandleOps ops, string assetPath)
{
    public readonly ComponentTemplate Target = target;
    public readonly PathStep[] FieldPath = fieldPath;
    public readonly HandleOps Ops = ops;
    public readonly string AssetPath = assetPath;
    public int LoadedId;
}

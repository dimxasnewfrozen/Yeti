using Yeti.Scenes;

namespace Yeti.Editor;

/// <summary>
/// The editor's side of the authoring model: which entities belong to the edited scene
/// (<see cref="Authored"/>), which are linked scene content (read-only, owned by their source file), and the marks the
/// editor puts on what it creates.
/// </summary>
internal static class Authoring
{
    /// <summary>
    /// Marks <paramref name="root"/> and its subtree as new authored entities: each gets <see cref="Authored"/> with id 0,
    /// so the next save gives it a fresh id (copies never share an id with their original). Linked content is skipped: it
    /// belongs to its source scene and is marked by the engine when the link expands.
    /// </summary>
    public static void MarkNew(Entity root)
    {
        if (!root.IsAlive) return;
        var stack = new Stack<Entity>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var e = stack.Pop();
            if (!e.IsAlive || IsLinkedContent(e)) continue;
            if (e.Has<Authored>()) e.Get<Authored>().Id = 0;
            else e.Add(new Authored());
            var children = e.Children;
            for (var i = 0; i < children.Count; i++) stack.Push(children[i]);
        }
    }

    /// <summary><see cref="MarkNew(Entity)"/> for several roots.</summary>
    public static void MarkNew(IReadOnlyList<Entity> roots)
    {
        for (var i = 0; i < roots.Count; i++) MarkNew(roots[i]);
    }

    /// <summary>
    /// Whether the entity is content a <see cref="SceneLink"/> spawned from its source scene. Its values can be changed (the
    /// instance keeps the difference); it can't be deleted, moved to another parent or given children.
    /// </summary>
    public static bool IsLinkedContent(Entity e) => e.IsAlive && e.HasTag<SceneLinkContent>();

    /// <summary>Whether the entity is the root of a linked scene instance.</summary>
    public static bool IsLinkRoot(Entity e) => e.IsAlive && e.Has<SceneLink>();

    /// <summary>
    /// The linked instance root that owns <paramref name="e"/>: itself if it is a link root, the nearest link root above
    /// linked content, or the null entity.
    /// </summary>
    public static Entity LinkRootOf(Entity e)
    {
        for (var p = e; p.IsAlive; p = p.Parent)
        {
            if (p.Has<SceneLink>()) return p;
            if (!p.HasTag<SceneLinkContent>()) return default;
        }
        return default;
    }

    /// <summary>
    /// The entity a click on <paramref name="e"/> should select: the whole instance for linked content, or, when that instance
    /// or a part of it is <paramref name="selected"/> already, <paramref name="e"/> itself.
    /// </summary>
    public static Entity Selectable(Entity e, Entity selected = default)
    {
        if (!IsLinkedContent(e)) return e;
        var root = LinkOverrides.OwnerOf(e);
        return root.IsAlive && LinkOverrides.OwnerOf(selected) != root ? root : e;
    }

    /// <summary>The source scene path of a link root (relative to the asset root when it is under it), or null.</summary>
    public static string? SourcePath(Entity linkRoot, Assets.AssetServer assets)
    {
        if (!linkRoot.IsAlive || !linkRoot.TryGet<SceneLink>(out var link) || !link.Scene.IsValid) return null;
        return RelativePath(assets, assets.GetPath(link.Scene.Id));
    }

    /// <summary>An asset key made relative to <see cref="Assets.AssetServer.Root"/> where possible.</summary>
    public static string? RelativePath(Assets.AssetServer assets, string? key)
    {
        if (key == null) return null;
        var root = Assets.AssetServer.ToKey(Path.GetFullPath(assets.Root)).TrimEnd('/') + "/";
        var comparison = Assets.AssetServer.FilePathsIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return key.StartsWith(root, comparison) ? key[root.Length..] : key;
    }

    /// <summary>
    /// Gives every authored entity whose <see cref="Authored.Id"/> is still 0 (created since the last save) a fresh id
    /// above the highest in the world, so Play/Stop can match it ("keep changes"). Linked content keeps its source ids.
    /// The next save writes these ids.
    /// </summary>
    public static void AssignMissingIds(World world)
    {
        var max = 0;
        var missing = false;
        foreach (var chunk in world.Query<Authored>().Chunks)
        {
            var ids = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < ids.Length; i++)
            {
                if (entities[i].HasTag<SceneLinkContent>()) continue;
                if (ids[i].Id > max) max = ids[i].Id;
                else if (ids[i].Id <= 0) missing = true;
            }
        }
        if (!missing) return;
        foreach (var chunk in world.Query<Authored>().Chunks)
        {
            var ids = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < ids.Length; i++)
                if (ids[i].Id <= 0 && !entities[i].HasTag<SceneLinkContent>()) ids[i].Id = ++max;
        }
    }

    /// <summary>The authored, non-content entities by <see cref="Authored.Id"/>; ids held by several entities are left out.</summary>
    public static Dictionary<int, Entity> ById(World world)
    {
        var map = new Dictionary<int, Entity>();
        var dupes = new HashSet<int>();
        foreach (var chunk in world.Query<Authored>().Chunks)
        {
            var ids = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < ids.Length; i++)
            {
                var id = ids[i].Id;
                if (id <= 0 || entities[i].HasTag<SceneLinkContent>()) continue;
                if (!map.TryAdd(id, entities[i])) dupes.Add(id);
            }
        }
        foreach (var id in dupes) map.Remove(id);
        return map;
    }
}

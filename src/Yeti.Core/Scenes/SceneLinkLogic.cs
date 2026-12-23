using Yeti.Assets;
using FComponentTypes = Friflo.Engine.ECS.ComponentTypes;
using FTags = Friflo.Engine.ECS.Tags;

namespace Yeti.Scenes;

/// <summary>Linked nested scenes: expanding instances, cycle checks, unlinking.</summary>
internal static class SceneLinks
{
    /// <summary>How deep linked scenes may nest; deeper means a cycle slipped past the checks (or absurd nesting).</summary>
    public const int MaxDepth = 32;

    public static readonly FComponentTypes AuthoredType = FComponentTypes.Get<Authored>();
    public static readonly FComponentTypes PartType = FComponentTypes.Get<SceneLinkPart>();
    public static readonly FTags ContentTag = FTags.Get<SceneLinkContent>();

    /// <summary>
    /// Spawns <paramref name="scene"/>'s entities as <see cref="SceneLinkContent"/> children of <paramref name="root"/>.
    /// Does nothing if the scene isn't loaded (yet): the link system fills it when it loads.
    /// </summary>
    public static void Expand(Entity root, SceneHandle scene, AssetServer server, bool authored, int depth = 1)
    {
        if (!scene.IsValid || !server.TryGet<Scene>(scene.Id, out var nested)) return;
        if (depth > MaxDepth)
            throw new InvalidOperationException($"Linked scenes nest deeper than {MaxDepth} levels at {Short(nested.Path)}; does a scene contain itself?");
        var created = Scenes.Instantiate(nested, root.World, authored, content: true, depth);
        for (var i = 0; i < created.Length; i++)
            if (nested.Entities[i].ParentIndex < 0) root.AddChild(created[i]);
        for (var i = 0; i < created.Length; i++)
            created[i].Get<SceneLinkPart>() = new SceneLinkPart { Id = nested.Entities[i].LocalId, Scene = scene.Id };
        if (root.Has<SceneLink>()) root.Get<SceneLink>().Revision = server.GetRevision(scene.Id);
        if (root.Has<SceneOverrides>()) LinkOverrides.For(server).Apply(root);
    }

    /// <summary>
    /// The direct children of <paramref name="root"/> that are its link content. A linked root nested in another instance can
    /// also have children from that instance's source; they aren't included.
    /// </summary>
    public static List<Entity> ContentChildren(Entity root)
    {
        var list = new List<Entity>();
        var source = root.TryGet<SceneLink>(out var link) ? link.Scene.Id : 0;
        foreach (var child in root.Children)
            if (child.HasTag<SceneLinkContent>() && (!child.TryGet<SceneLinkPart>(out var part) || source == 0 || part.Scene == source)) list.Add(child);
        return list;
    }

    /// <summary>
    /// Turns content into plain entities, down to (not into) nested linked instances. <paramref name="authored"/> marks
    /// each one <see cref="Authored"/> (the unlinked root is authored, so its now-local content must be saved with it,
    /// also when it was spawned unmarked, e.g. from a session snapshot).
    /// </summary>
    public static void Unmark(Entity entity, bool authored)
    {
        entity.RemoveTag<SceneLinkContent>();
        entity.Remove<SceneLinkPart>();
        if (entity.Has<Authored>()) entity.Get<Authored>().Id = 0; // a fresh id in the parent file
        else if (authored) entity.Add(new Authored());
        if (entity.Has<SceneLink>())
        {
            // A nested instance: its content stays its own, but follows the root's authored mark.
            if (authored) MarkAuthored(entity);
            return;
        }
        var children = new List<Entity>();
        foreach (var child in entity.Children)
            if (child.HasTag<SceneLinkContent>()) children.Add(child);
        foreach (var child in children) Unmark(child, authored);
    }

    /// <summary>Adds <see cref="Authored"/> to a linked instance's content (at any depth) where it is missing.</summary>
    private static void MarkAuthored(Entity root)
    {
        foreach (var child in ContentChildren(root))
        {
            if (!child.Has<Authored>()) child.Add(new Authored());
            MarkAuthored(child);
        }
    }

    /// <summary>The scene asset ids <paramref name="scene"/> links to directly.</summary>
    public static IEnumerable<int> LinkedIds(Scene scene)
    {
        foreach (var index in scene.LinkIndices)
            foreach (var template in scene.Entities[index].Components)
                if (template.Meta.Type == typeof(SceneLink) && ((SceneLink)template.Box).Scene.Id is var id and > 0)
                    yield return id;
    }

    /// <summary>Throws if the scene <paramref name="sceneId"/> contains itself through links; the message names the chain.</summary>
    /// <exception cref="InvalidOperationException">There is a cycle.</exception>
    public static void CheckCycles(AssetServer server, int sceneId) => Visit(server, sceneId, [], []);

    /// <summary>Throws if <paramref name="scene"/> (an asset or not) contains itself through links.</summary>
    /// <exception cref="InvalidOperationException">There is a cycle.</exception>
    public static void CheckCycles(AssetServer server, Scene scene)
    {
        if (!scene.IsStandalone && server.TryGetId<Scene>(scene.Path, out var id))
        {
            Visit(server, id, [], []);
            return;
        }
        var safe = new HashSet<int>();
        foreach (var linked in LinkedIds(scene)) Visit(server, linked, [], safe);
    }

    private static void Visit(AssetServer server, int id, List<int> path, HashSet<int> safe)
    {
        if (safe.Contains(id)) return;
        var at = path.IndexOf(id);
        if (at >= 0)
        {
            var names = path.Skip(at).Append(id).Select(i => Short(server.GetPath(i) ?? $"#{i}"));
            throw new InvalidOperationException($"Scene {Short(server.GetPath(id) ?? $"#{id}")} contains itself through linked scenes: {string.Join(" → ", names)}.");
        }
        if (!server.TryGet<Scene>(id, out var scene)) return;
        path.Add(id);
        foreach (var linked in LinkedIds(scene)) Visit(server, linked, path, safe);
        path.RemoveAt(path.Count - 1);
        safe.Add(id);
    }

    /// <summary>
    /// Whether the scene <paramref name="sceneId"/> is the file <paramref name="targetKey"/> or links to it, at any
    /// depth. <paramref name="chain"/> receives the file names from <paramref name="sceneId"/> to the target.
    /// </summary>
    public static bool Reaches(AssetServer server, int sceneId, string targetKey, List<string> chain) =>
        Reaches(server, sceneId, targetKey, chain, []);

    private static bool Reaches(AssetServer server, int id, string targetKey, List<string> chain, HashSet<int> seen)
    {
        if (!seen.Add(id)) return false;
        var path = server.GetPath(id);
        if (path == null) return false;
        if (AssetServer.PathComparer.Equals(path, targetKey))
        {
            chain.Insert(0, Short(path));
            return true;
        }
        if (!server.TryGet<Scene>(id, out var scene)) return false;
        foreach (var linked in LinkedIds(scene))
        {
            if (!Reaches(server, linked, targetKey, chain, seen)) continue;
            chain.Insert(0, Short(path));
            return true;
        }
        return false;
    }

    /// <summary>A scene path as messages show it: the file name.</summary>
    public static string Short(string path) => AssetServer.IsVirtualPath(path) ? path : Path.GetFileName(path);
}

using System.Numerics;
using System.Text;
using Yeti.Assets;
using Yeti.Scenes;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Tests.Authoring;

[SceneName("m14.n")]
public struct M14N : IComponent { public int N; }

[SceneName("m14.runtime-only"), Transient]
public struct M14Runtime : IComponent { public int N; }

/// <summary>Authored-only and session saves, and linked nested scenes (D-043, D-044, D-047).</summary>
public class LinkedSceneTests
{
    private static string One(int n, string name = "Thing") =>
        $$"""{ "version": 1, "entities": [ { "id": 1, "components": { "Yeti.Name": { "Value": "{{name}}" }, "m14.n": { "N": {{n}} } } } ] }""";

    private static Scene Parse(TestApp test, string json) => test.Scenes.Load(new MemoryStream(Encoding.UTF8.GetBytes(json)), "snapshot");

    // ---------------------------------------------------------------- authored and session saves

    [Fact]
    public void Editor_save_keeps_only_authored_entities_with_stable_ids_and_identical_bytes()
    {
        using var test = TestApp.Create();
        var scene = test.LoadScene("level.scene.json", """
            { "version": 1, "entities": [
              { "id": 7, "components": { "Yeti.Name": { "Value": "A" }, "m14.n": { "N": 1 } } },
              { "id": 3, "parent": 7, "components": { "Yeti.Name": { "Value": "B" } } },
              { "id": 12, "components": { "Yeti.Name": { "Value": "C" } } } ] }
            """);
        var roots = new Entity[4];
        test.Scenes.SpawnAll(scene, test.World, roots, default, SpawnOptions.Authored);
        Assert.Equal(7, test.Find("A").Get<Authored>().Id);
        Assert.Equal(3, test.Find("B").Get<Authored>().Id);

        // Runtime entities (made by code) are left out; an authored child of a runtime entity is saved as a root.
        var runtime = test.World.CreateEntity(new Name("Runtime"));
        var orphan = test.World.CreateEntity(new Name("Orphan"), new Authored());
        runtime.AddChild(orphan);
        test.Find("A").Add(new M14Runtime { N = 5 }); // a [Transient] component added at run time

        var first = test.SaveScene("level.scene.json", SceneSaveOptions.Editor);
        Assert.DoesNotContain("Runtime", first);
        Assert.DoesNotContain("m14.runtime-only", first);
        Assert.DoesNotContain("yeti.authored", first); // implied by the file
        Assert.Contains("\"id\": 7", first);
        Assert.Contains("\"id\": 13", first); // the new authored entity gets one above the highest
        Assert.Equal(13, orphan.Get<Authored>().Id); // written back
        Assert.Equal(runtime, orphan.Parent); // still a runtime child in the world

        var second = test.SaveScene("level.scene.json", SceneSaveOptions.Editor);
        Assert.Equal(first, second);

        // Reopen what was saved and save again: the same bytes.
        foreach (var e in test.All<Authored>()) if (e.IsAlive) e.DeleteTree();
        runtime.DeleteTree();
        test.WaitForAssets();
        var reopened = test.Scenes.Load("level.scene.json", fresh: true);
        test.Scenes.SpawnAll(reopened, test.World, roots, default, SpawnOptions.Authored);
        Assert.Equal(first, test.SceneJson(SceneSaveOptions.Editor));
    }

    [Fact]
    public void Duplicated_authored_entities_get_fresh_ids()
    {
        using var test = TestApp.Create();
        var a = test.World.CreateEntity(new Name("A"), new Authored { Id = 4 });
        var copy = test.World.CreateEntity(new Name("Copy"), new Authored { Id = 4 });
        var json = test.SceneJson(SceneSaveOptions.Editor);
        Assert.Equal(4, a.Get<Authored>().Id);
        Assert.Equal(5, copy.Get<Authored>().Id);
        Assert.Contains("\"id\": 5", json);
    }

    [Fact]
    public void Session_save_keeps_runtime_entities_and_authored_marks()
    {
        using var test = TestApp.Create();
        test.World.CreateEntity(new Name("Authored"), new Authored { Id = 9 }, new M14N { N = 1 });
        test.World.CreateEntity(new Name("Runtime"), new M14N { N = 2 });
        var json = test.SceneJson(SceneSaveOptions.Session);
        Assert.Contains("\"yeti.authored\": {}", json);

        using var restored = TestApp.Create();
        var scene = Parse(restored, json);
        var roots = new Entity[2];
        Assert.Equal(2, restored.Scenes.SpawnAll(scene, restored.World, roots));
        Assert.Equal(9, restored.Find("Authored").Get<Authored>().Id);
        Assert.False(restored.Find("Runtime").Has<Authored>());
        // A later editor save still leaves the runtime entity out and keeps the id.
        var editor = restored.SceneJson(SceneSaveOptions.Editor);
        Assert.Contains("\"id\": 9", editor);
        Assert.DoesNotContain("Runtime", editor);
    }

    [Fact]
    public void ComponentFilter_leaves_out_chosen_components()
    {
        using var test = TestApp.Create();
        test.World.CreateEntity(new Name("A"), new M14N { N = 1 });
        var json = test.SceneJson(new SceneSaveOptions { ComponentFilter = (_, type) => type != typeof(M14N) });
        Assert.DoesNotContain("m14.n", json);
        Assert.Contains("\"A\"", json);
    }

    // ---------------------------------------------------------------- linked scenes

    [Fact]
    public void A_linked_instance_is_saved_as_a_reference_and_respawned_from_its_source()
    {
        using var test = TestApp.Create();
        var prefab = test.LoadScene("prefab.scene.json", One(1, "Inside"));
        var root = test.Spawn(prefab, SpawnOptions.Linked | SpawnOptions.Authored);
        Assert.True(root.Has<SceneLink>());
        var inside = test.Find("Inside");
        Assert.Equal(root, inside.Parent);
        Assert.True(inside.HasTag<SceneLinkContent>());
        Assert.True(inside.Has<Authored>()); // content of an authored root is authored

        var extra = test.World.CreateEntity(new Name("Extra"), new Authored());
        root.AddChild(extra);
        var json = test.SaveScene("level.scene.json", SceneSaveOptions.Editor);
        Assert.Contains("yeti.scene-link", json);
        Assert.Contains("prefab.scene.json", json);
        Assert.Contains("Extra", json);
        Assert.DoesNotContain("Inside", json); // the source holds the content

        var flat = test.SceneJson(SceneSaveOptions.Editor with { NestedScenes = NestedSceneSaveMode.Flatten });
        Assert.Contains("Inside", flat);
        Assert.DoesNotContain("yeti.scene-link", flat);

        using var other = TestApp.Create(new TestAppOptions { Files = CopyFiles(test) });
        var level = other.Scenes.Load("level.scene.json");
        var roots = new Entity[2];
        other.Scenes.SpawnAll(level, other.World, roots);
        Assert.Equal(1, other.Find("Inside").Get<M14N>().N);
        Assert.Equal(other.Find("Inside").Parent, other.Find("Extra").Parent);
    }

    [Fact]
    public void LinksReady_waits_for_links_whose_source_is_still_loading()
    {
        using var test = TestApp.Create();
        test.Files.Write("enemy.scene.json", One(1, "Enemy"));
        var source = test.Scenes.LoadAsync("enemy.scene.json"); // parsed on a worker: not loaded yet
        var level = test.World.CreateEntity(new Name("Level"));
        var link = test.World.CreateEntity(new Name("Enemy A"), new SceneLink { Scene = source });
        level.AddChild(link);
        test.Scenes.RefreshLinks(test.World, source); // nothing to fill yet
        Assert.False(test.Scenes.LinksReady(level)); // its content comes on a later frame
        Assert.Empty(test.FindAll("Enemy"));

        test.WaitForAssets();
        test.Step(); // the link system fills it in First
        Assert.True(test.Scenes.LinksReady([level, link]));
        Assert.Equal(link, test.Find("Enemy").Parent);

        // Ready also for links that will never fill: a failed source, or no source.
        var broken = test.World.CreateEntity(new SceneLink { Scene = test.Scenes.LoadAsync("missing.scene.json") });
        test.WaitForAssets();
        Assert.True(test.Scenes.LinksReady(broken));
        Assert.True(test.Scenes.LinksReady(test.World.CreateEntity(new SceneLink())));
        Assert.True(test.Scenes.LinksReady(default(Entity)));
    }

    [Fact]
    public void Reloading_the_source_refreshes_content_and_keeps_the_root_transform_parent_and_extras()
    {
        using var test = TestApp.Create();
        var prefab = test.LoadScene("prefab.scene.json", One(1, "Inside"));
        var holder = test.World.CreateEntity(new Name("Holder"), new Transform2D());
        var root = test.Scenes.Spawn(prefab, test.World, holder, SpawnOptions.Linked);
        root.Add(new Transform2D(new Vector2(5, 6))); // the prefab has no transform, so the root got none
        var extra = test.World.CreateEntity(new Name("Extra"));
        root.AddChild(extra);
        var oldContent = test.Find("Inside");
        oldContent.Get<M14N>().N = 100; // runtime change inside the content: lost on reload, by design

        test.Files.Write("prefab.scene.json", One(2, "Inside"));
        test.WaitForAssets();

        Assert.False(oldContent.IsAlive);
        var content = test.Find("Inside");
        Assert.Equal(2, content.Get<M14N>().N);
        Assert.Equal(root, content.Parent);
        Assert.True(root.IsAlive);
        Assert.Equal(holder, root.Parent);
        Assert.Equal(new Vector2(5, 6), root.Get<Transform2D>().Position);
        Assert.True(extra.IsAlive);
        Assert.Equal(root, extra.Parent);
        test.Log.AssertNoErrors();
    }

    [Fact]
    public void Nested_links_refresh_at_any_depth_and_stay_linked_when_the_outer_one_is_made_local()
    {
        using var test = TestApp.Create();
        test.Files.Write("inner.scene.json", One(1, "Inner"));
        var inner = test.Scenes.Load("inner.scene.json");
        test.World.CreateEntity(new Name("Mid"), new SceneLink { Scene = inner });
        test.SaveScene("mid.scene.json", SceneSaveOptions.Default);
        foreach (var e in test.All<SceneLink>()) e.DeleteTree();
        test.WaitForAssets(); // the save's change notice is applied while mid.scene.json isn't loaded: no reload later

        var mid = test.Scenes.Load("mid.scene.json");
        var outer = test.Spawn(mid, SpawnOptions.Linked | SpawnOptions.Authored);
        Assert.Equal(1, test.Find("Inner").Get<M14N>().N);
        var midRoot = test.Find("Mid");
        Assert.Equal(outer, midRoot.Parent);
        Assert.True(midRoot.HasTag<SceneLinkContent>());

        test.Files.Write("inner.scene.json", One(2, "Inner"));
        test.WaitForAssets();
        Assert.Equal(2, test.Find("Inner").Get<M14N>().N);
        Assert.Equal(midRoot, test.Find("Inner").Parent);

        // Make Local unlinks the outer instance; the nested one stays linked, and its content follows the authored mark.
        test.Scenes.MakeLocal(outer);
        Assert.False(outer.Has<SceneLink>());
        Assert.False(midRoot.HasTag<SceneLinkContent>());
        Assert.True(midRoot.Has<SceneLink>());
        Assert.True(midRoot.Has<Authored>());
        Assert.True(test.Find("Inner").Has<Authored>());

        var json = test.SceneJson(SceneSaveOptions.Editor);
        Assert.Contains("\"Mid\"", json);
        Assert.Contains("inner.scene.json", json);
        Assert.DoesNotContain("\"Inner\"", json); // still the nested source's content

        test.Files.Write("inner.scene.json", One(3, "Inner"));
        test.WaitForAssets();
        Assert.Equal(3, test.Find("Inner").Get<M14N>().N);

        Assert.Throws<ArgumentException>(() => test.Scenes.MakeLocal(outer)); // no longer an instance
    }

    [Fact]
    public void MakeLocal_content_is_saved_with_the_parent_scene_and_gets_fresh_ids()
    {
        using var test = TestApp.Create();
        var prefab = test.LoadScene("prefab.scene.json", One(4, "Inside"));
        var root = test.Spawn(prefab, SpawnOptions.Linked | SpawnOptions.Authored);
        test.SceneJson(SceneSaveOptions.Editor); // gives the root an id
        test.Scenes.MakeLocal(root);
        var inside = test.Find("Inside");
        Assert.Equal(0, inside.Get<Authored>().Id); // a fresh id at the next save

        var json = test.SceneJson(SceneSaveOptions.Editor);
        Assert.Contains("Inside", json);
        Assert.DoesNotContain("yeti.scene-link", json);
        Assert.NotEqual(root.Get<Authored>().Id, inside.Get<Authored>().Id);

        // The source changing no longer touches it.
        test.Files.Write("prefab.scene.json", One(5, "Inside"));
        test.WaitForAssets();
        Assert.Equal(4, inside.Get<M14N>().N);
    }

    [Fact]
    public void A_scene_that_links_itself_directly_or_indirectly_is_an_error_naming_the_chain()
    {
        using var test = TestApp.Create();
        const string link = """{ "version": 1, "entities": [ { "id": 1, "components": { "yeti.scene-link": { "Scene": "TARGET" } } } ] }""";
        test.Files.Write("self.scene.json", link.Replace("TARGET", "self.scene.json"));
        test.Files.Write("a.scene.json", link.Replace("TARGET", "b.scene.json"));
        test.Files.Write("b.scene.json", link.Replace("TARGET", "a.scene.json"));

        var self = test.Scenes.Load("self.scene.json");
        var direct = Assert.Throws<InvalidOperationException>(() => test.Spawn(self, SpawnOptions.Linked));
        Assert.Contains("self.scene.json → self.scene.json", direct.Message);
        Assert.Throws<InvalidOperationException>(() => test.Spawn(self));

        var a = test.Scenes.Load("a.scene.json");
        var indirect = Assert.Throws<InvalidOperationException>(() => test.Spawn(a));
        Assert.Contains("a.scene.json", indirect.Message);
        Assert.Contains("b.scene.json", indirect.Message);

        var b = test.Scenes.Load("b.scene.json");
        Assert.True(test.Scenes.WouldContainItself("a.scene.json", b, out var chain));
        Assert.Equal("a.scene.json → b.scene.json → a.scene.json", chain);
        test.Files.Write("leaf.scene.json", One(1));
        Assert.False(test.Scenes.WouldContainItself("a.scene.json", test.Scenes.Load("leaf.scene.json"), out chain));
        Assert.Null(chain);
    }

    [Fact]
    public void Saving_a_file_that_would_contain_itself_is_refused()
    {
        using var dir = new Assets.TempDir();
        var server = new AssetServer(new AssetConfig { Root = dir.Path, HotReload = false });
        var scenes = new global::Yeti.Scenes.Scenes(server);
        dir.Write("leaf.scene.json", One(1));
        var world = new World();
        var leaf = scenes.Load("leaf.scene.json");
        scenes.Spawn(leaf, world, default, SpawnOptions.Linked);
        var e = Assert.Throws<InvalidOperationException>(() => scenes.Save(world, "leaf.scene.json"));
        Assert.Contains("contain itself", e.Message);
        scenes.Save(world, "other.scene.json"); // a different file is fine
        server.Dispose();
    }

    [Fact]
    public void A_reload_that_makes_a_cycle_keeps_the_old_content_and_logs_an_error()
    {
        using var test = TestApp.Create();
        var prefab = test.LoadScene("p.scene.json", One(1, "Inside"));
        var root = test.Spawn(prefab, SpawnOptions.Linked);
        test.Files.Write("p.scene.json", """{ "version": 1, "entities": [ { "id": 1, "components": { "yeti.scene-link": { "Scene": "p.scene.json" } } } ] }""");
        test.WaitForAssets();
        Assert.True(root.IsAlive);
        Assert.Equal(root, test.Find("Inside").Parent); // not refreshed: the previous content stays
        Assert.Contains(test.Log.Errors, m => m.Contains("p.scene.json"));
    }

    [Fact]
    public void A_restore_refreshes_instances_whose_source_changed_since_by_revision()
    {
        using var test = TestApp.Create();
        var changing = test.LoadScene("changing.scene.json", One(1, "Changing"));
        var stable = test.LoadScene("stable.scene.json", One(1, "Stable"));
        test.Spawn(changing, SpawnOptions.Linked);
        test.Spawn(stable, SpawnOptions.Linked);
        var stableContent = test.Find("Stable");

        // The source reloads while auto-refresh is off: the instance keeps stale content and an old revision, as a
        // snapshot taken before the reload and restored after it would.
        test.Scenes.AutoRefreshLinks = false;
        test.Files.Write("changing.scene.json", One(2, "Changing"));
        test.WaitForAssets();
        Assert.Equal(1, test.Find("Changing").Get<M14N>().N);

        test.Scenes.AutoRefreshLinks = true;
        test.App.NotifyWorldRestored();
        Assert.Equal(2, test.Find("Changing").Get<M14N>().N);
        Assert.Equal(stableContent, test.Find("Stable")); // unchanged source: not respawned
    }

    [Fact]
    public void RefreshLinks_by_hand_and_linking_a_stream_scene_is_refused()
    {
        using var test = TestApp.Create();
        var prefab = test.LoadScene("p.scene.json", One(1, "Inside"));
        test.Spawn(prefab, SpawnOptions.Linked);
        test.Spawn(prefab, SpawnOptions.Linked);
        test.Scenes.AutoRefreshLinks = false;
        test.Files.Write("p.scene.json", One(3, "Inside"));
        test.WaitForAssets();
        Assert.All(test.FindAll("Inside"), e => Assert.Equal(1, e.Get<M14N>().N));
        Assert.Equal(2, test.Scenes.RefreshLinks(test.World, prefab));
        Assert.All(test.FindAll("Inside"), e => Assert.Equal(3, e.Get<M14N>().N));

        var standalone = Parse(test, One(1));
        Assert.Throws<ArgumentException>(() => test.Scenes.Spawn(standalone, test.World, default, SpawnOptions.Linked));
    }

    private static MemoryFileProvider CopyFiles(TestApp from)
    {
        var copy = new MemoryFileProvider(from.Files.Root);
        foreach (var file in from.Files.Files) copy.Write(file, from.Files.ReadAllBytes(file));
        return copy;
    }
}

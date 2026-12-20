using System.Numerics;
using System.Text;
using Yeti.Assets;
using Yeti.Scenes;
using Yeti.Testing;
using Yeti.Transforms;
using Yeti.UI;

namespace Yeti.Editor.Tests;

/// <summary>A test component that points at another entity (a follow target).</summary>
public struct FollowTarget : IComponent
{
    public Entity Target;
}

/// <summary>
/// The editor's window-free logic (M15): Save as Prefab's reference retargeting and sibling order, Open keeping the
/// game's persistent roots, the selection and undo history across a reload, the close request, the stats text and the
/// UiStack hint. Runs <see cref="EditorState"/> on an app without a window.
/// </summary>
public sealed class EditorLogicTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly List<App> _apps = [];

    public void Dispose()
    {
        foreach (var app in _apps) app.Resources.Get<AssetServer>().Dispose();
        _dir.Dispose();
    }

    private EditorState NewEditor(out App app)
    {
        app = new App(new AppConfig { Assets = new AssetConfig { Root = _dir.Path, HotReload = false } });
        _apps.Add(app);
        return new EditorState(app, new EditorConfig());
    }

    private static Entity Authored(World world, int id, string name, Vector2 position = default)
    {
        var e = world.CreateEntity(new Authored { Id = id }, new Name(name), new Transform2D { Position = position, Scale = Vector2.One });
        return e;
    }

    private static string NameOf(Entity e) => e.Get<Name>().Value ?? "";

    // ---------------------------------------------------------------- Save as Prefab

    [Fact]
    public void Save_as_prefab_keeps_the_sibling_order_and_retargets_outside_references_with_undo_and_redo()
    {
        var state = NewEditor(out var app);
        var world = app.World;
        var parent = Authored(world, 1, "parent");
        var before = Authored(world, 2, "before");
        var root = Authored(world, 3, "root", new Vector2(50, 60));
        var inner = Authored(world, 4, "inner", new Vector2(5, 0));
        var after = Authored(world, 5, "after");
        root.AddChild(inner);
        parent.AddChild(before);
        parent.AddChild(root);
        parent.AddChild(after);
        var toRoot = world.CreateEntity(new FollowTarget { Target = root });
        var toInner = world.CreateEntity(new FollowTarget { Target = inner });
        var toOther = world.CreateEntity(new FollowTarget { Target = before });

        var instance = state.SaveAsPrefab(root, "thing");

        Assert.True(File.Exists(Path.Combine(_dir.Path, "thing.prefab.json")));
        Assert.Equal(["before", "root", "after"], parent.Children.Select(NameOf));
        Assert.Equal(instance, parent.Children[1]);
        Assert.Equal(new Vector2(50, 60), instance.Get<Transform2D>().Position);
        Assert.Equal(instance, toRoot.Get<FollowTarget>().Target);
        var content = instance.Children[0];
        Assert.True(content.HasTag<SceneLinkContent>());
        Assert.Equal(content, toInner.Get<FollowTarget>().Target);
        Assert.Equal(before, toOther.Get<FollowTarget>().Target); // outside the subtree: untouched

        Assert.True(state.Undo.Undo());
        Assert.Equal(["before", "root", "after"], parent.Children.Select(NameOf));
        var restored = parent.Children[1];
        Assert.False(restored.Has<SceneLink>());
        Assert.Equal(restored, toRoot.Get<FollowTarget>().Target);
        Assert.Equal(restored.Children[0], toInner.Get<FollowTarget>().Target);

        Assert.True(state.Undo.Redo());
        var again = parent.Children[1];
        Assert.True(again.Has<SceneLink>());
        Assert.Equal(again, toRoot.Get<FollowTarget>().Target);
        Assert.Equal(again.Children[0], toInner.Get<FollowTarget>().Target);
    }

    [Fact]
    public void MatchTrees_pairs_by_position_and_stops_where_the_shapes_differ()
    {
        var world = new World();
        var a = world.CreateEntity();
        var a1 = world.CreateEntity();
        var a2 = world.CreateEntity();
        var a21 = world.CreateEntity();
        a.AddChild(a1);
        a.AddChild(a2);
        a2.AddChild(a21);
        var b = world.CreateEntity();
        var b1 = world.CreateEntity();
        var b2 = world.CreateEntity();
        b.AddChild(b1);
        b.AddChild(b2);
        var map = new Dictionary<Entity, Entity>();
        EditorState.MatchTrees(a, b, map);
        Assert.Equal(3, map.Count);
        Assert.Equal(b1, map[a1]);
        Assert.Equal(b2, map[a2]);
        Assert.False(map.ContainsKey(a21));
    }

    // ---------------------------------------------------------------- Open keeps persistent roots

    [Fact]
    public void Open_and_New_keep_the_game_s_persistent_roots_but_a_session_restore_replaces_them()
    {
        var state = NewEditor(out var app);
        var world = app.World;
        var scenes = app.Resources.Get<Scenes.Scenes>();
        var level = Authored(world, 1, "level");
        scenes.Save(world, "level.scene.json", [level], SceneSaveOptions.Editor);
        level.DeleteTree();

        var camera = world.CreateEntity(new Name("camera"));
        camera.AddTag<Persistent>();
        camera.AddChild(world.CreateEntity(new Name("camera child")));
        var spawned = world.CreateEntity(new Name("runtime"));

        state.OpenScene("level.scene.json");
        Assert.True(camera.IsAlive);
        Assert.Equal(1, camera.ChildCount);
        Assert.False(spawned.IsAlive);
        Assert.Equal(1, world.Query<Authored>().Count);

        state.NewScene("empty");
        Assert.True(camera.IsAlive);
        Assert.Equal(0, world.Query<Authored>().Count);

        state.OpenScene("level.scene.json");
        state.SaveSession(Path.Combine(_dir.Path, "session.scene.json"));
        state.RestoreSession(Path.Combine(_dir.Path, "session.scene.json"), dirty: false);
        Assert.False(camera.IsAlive); // replaced by the session's copy: one camera, not two
        Assert.Equal(1, world.Query<Name>().WithTag<Persistent>().Count);
    }

    [Fact]
    public void Open_does_not_keep_or_duplicate_a_persistent_root_that_came_from_a_scene_file()
    {
        var state = NewEditor(out var app);
        var world = app.World;
        var scenes = app.Resources.Get<Scenes.Scenes>();
        var hud = Authored(world, 1, "hud");
        hud.AddTag<Persistent>();
        scenes.Save(world, "level.scene.json", [hud], SceneSaveOptions.Editor);
        hud.DeleteTree();
        var camera = world.CreateEntity(new Name("camera")); // the game's own: not authored
        camera.AddTag<Persistent>();

        state.OpenScene("level.scene.json");
        state.OpenScene("level.scene.json");

        Assert.True(camera.IsAlive);
        Assert.Equal(1, world.Query<Authored>().Count); // one hud, from the file, not two
        Assert.Equal(2, world.Query<Name>().WithTag<Persistent>().Count);
        Assert.False(EditorState.IsGamePersistent(EditorState.CollectRoots(world).Single(e => e.Has<Authored>())));
    }

    [Fact]
    public void Open_during_play_restores_the_edited_world_first_and_leaks_nothing_spawned_in_play()
    {
        var state = NewEditor(out var app);
        var world = app.World;
        var scenes = app.Resources.Get<Scenes.Scenes>();
        var level = Authored(world, 1, "level");
        scenes.Save(world, "level.scene.json", [level], SceneSaveOptions.Editor);
        level.DeleteTree();
        var camera = world.CreateEntity(new Name("camera"));
        camera.AddTag<Persistent>();
        state.OpenScene("level.scene.json");

        state.Play();
        Assert.True(state.IsPlaying);
        var spawnedInPlay = world.CreateEntity(new Name("play camera")); // a persistent root the game spawned in play
        spawnedInPlay.AddTag<Persistent>();
        var runtime = world.CreateEntity(new Name("bullet"));

        state.OpenScene("level.scene.json");

        Assert.False(state.IsPlaying);
        Assert.False(spawnedInPlay.IsAlive);
        Assert.False(runtime.IsAlive);
        var roots = EditorState.CollectRoots(world);
        Assert.Equal(["camera"], roots.Where(e => e.HasTag<Persistent>()).Select(NameOf));
        Assert.Equal(["level"], roots.Where(e => e.Has<Authored>()).Select(NameOf));
        Assert.Equal(2, world.Count);
    }

    // ---------------------------------------------------------------- undo history across a reload

    [Fact]
    public void Selection_and_undo_history_survive_a_session_reload()
    {
        var session = Path.Combine(_dir.Path, "session.scene.json");
        var history = Path.Combine(_dir.Path, "session.history.json");
        var t2 = ComponentInfo.For(typeof(Transform2D))!;
        var nameInfo = ComponentInfo.For(typeof(Name))!;
        var hidden = ComponentInfo.For(typeof(UiHidden))!;

        var state = NewEditor(out var app);
        var world = app.World;
        var a = Authored(world, 1, "a", new Vector2(1, 1));
        var b = Authored(world, 2, "b", new Vector2(2, 2));
        var c = world.CreateEntity(new Authored(), new Name("c"), new Transform2D { Scale = Vector2.One }); // id assigned at save
        var runtime = world.CreateEntity(new Name("runtime"), new Transform2D { Scale = Vector2.One });

        Move(state, t2, a, new Vector2(10, 10));                                       // 1
        state.Undo.Execute(new MultiSetCommand(t2, [(a, a.Get<Transform2D>(), At(a, 20)), (b, b.Get<Transform2D>(), At(b, 30))], null)); // 2
        state.Undo.Execute(new AddComponentCommand(b, hidden, null));                  // 3
        state.Undo.Execute(new ReparentCommand(c, a, keepWorld: false));                // 4
        state.Undo.Execute(new SetComponentCommand(b, nameInfo, new Name("b"), new Name("bee"), null)); // 5
        Move(state, t2, b, new Vector2(99, 99));                                       // 6: undone below, so it's a redo
        Assert.True(state.Undo.Undo());
        state.SetSelection([a, c, runtime], active: c);

        var saved = state.SaveSession(session, history);
        Assert.Equal(new UndoHistoryFile.Result(5, 1, 0, 0, 2), saved); // the runtime entity has no id to come back by

        var reloaded = NewEditor(out var app2);
        reloaded.RestoreSession(session, dirty: false);
        var restored = reloaded.RestoreHistory(history);
        Assert.Equal(new UndoHistoryFile.Result(5, 1, 0, 0, 2), restored);
        var byId = Authoring.ById(app2.World);
        var (a2, b2, c2) = (byId[1], byId[2], byId[c.Get<Authored>().Id]);
        Assert.Equal([a2, c2], reloaded.Selection);
        Assert.Equal(c2, reloaded.Selected);
        Assert.False(reloaded.IsDirty);

        // Undo everything, step by step, back to the start.
        Assert.True(reloaded.Undo.Undo());
        Assert.Equal("b", NameOf(b2));
        Assert.True(reloaded.Undo.Undo());
        Assert.False(c2.Parent.IsAlive);
        Assert.True(reloaded.Undo.Undo());
        Assert.False(b2.HasTag<UiHidden>());
        Assert.True(reloaded.Undo.Undo());
        Assert.Equal((new Vector2(10, 10), new Vector2(2, 2)), (Pos(a2), Pos(b2)));
        Assert.True(reloaded.Undo.Undo());
        Assert.Equal(new Vector2(1, 1), Pos(a2));
        Assert.False(reloaded.Undo.CanUndo);
        Assert.True(reloaded.IsDirty);

        // Redo all of it, the step undone before the reload included.
        while (reloaded.Undo.Redo()) { }
        Assert.Equal((new Vector2(20, 20), new Vector2(99, 99), "bee"), (Pos(a2), Pos(b2), NameOf(b2)));
        Assert.Equal(a2, c2.Parent);
        Assert.True(b2.HasTag<UiHidden>());
    }

    [Fact]
    public void History_that_can_t_be_carried_stops_at_the_newest_step_that_can()
    {
        var session = Path.Combine(_dir.Path, "session.scene.json");
        var history = Path.Combine(_dir.Path, "session.history.json");
        var t2 = ComponentInfo.For(typeof(Transform2D))!;
        var state = NewEditor(out var app);
        var a = Authored(app.World, 1, "a");
        var gone = Authored(app.World, 2, "gone");
        Move(state, t2, a, new Vector2(1, 0));
        state.Undo.Execute(SubtreeCommand.Delete(gone)); // a delete holds a live snapshot: not carried
        Move(state, t2, a, new Vector2(2, 0));
        var follower = app.World.CreateEntity(new Authored { Id = 3 }, new FollowTarget { Target = a });
        state.Undo.Execute(new SetComponentCommand(follower, ComponentInfo.For(typeof(FollowTarget))!, follower.Get<FollowTarget>(),
            new FollowTarget(), null)); // an entity reference: not carried, and so nothing older

        Assert.Equal(new UndoHistoryFile.Result(0, 0, 4, 0, 0), state.SaveSession(session, history));
        state.Undo.Undo();
        // The move after the delete; the redo is the entity-reference edit, so it's dropped.
        Assert.Equal(new UndoHistoryFile.Result(1, 0, 2, 1, 0), state.SaveSession(session, history));
    }

    [Fact]
    public void A_history_file_is_deleted_after_its_restore_so_it_never_comes_back_twice()
    {
        var (session, history, _) = SavedSessionWithHistory();
        var reloaded = NewEditor(out _);
        reloaded.RestoreSession(session, dirty: false);
        Assert.NotNull(reloaded.RestoreHistory(history));
        Assert.False(File.Exists(history));
    }

    [Fact]
    public void A_history_written_for_another_session_world_is_refused_and_the_restored_world_kept()
    {
        var (session, history, _) = SavedSessionWithHistory();
        var stale = File.ReadAllText(history);
        var state = NewEditor(out var app);
        state.RestoreSession(session, dirty: false);
        state.SaveSession(session); // a newer session world: new id; the old history no longer matches it
        File.WriteAllText(history, stale);

        var reloaded = NewEditor(out var app2);
        reloaded.RestoreSession(session, dirty: false);
        Assert.Null(reloaded.RestoreHistory(history));
        Assert.False(reloaded.Undo.CanUndo);
        Assert.Empty(reloaded.Selection);
        Assert.Equal(2, app2.World.Query<Authored>().Count); // the world stays
        Assert.False(File.Exists(history));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("""{"Version":1,"Session":"SESSION","Selection":null,"Done":null,"Undone":null}""")]
    [InlineData("""{"Version":1,"Session":"SESSION","Done":[{"Kind":"composite","Children":null},{"Kind":null},{"Kind":"multi","Component":"Transform2D","Items":null}]}""")]
    [InlineData("""{"Version":1,"Session":"SESSION","Values":"{ broken scene","Done":[{"Kind":"set"}]}""")]
    [InlineData("""{"Version":1,"Session":"SESSION","Selection":[1,2,99],"Active":-5,"Values":"","Done":[{"Kind":"set","Component":"NoSuch","Entity":1}]}""")]
    public void A_malformed_history_file_drops_the_history_but_keeps_the_restored_world(string json)
    {
        var (session, history, _) = SavedSessionWithHistory();
        var reloaded = NewEditor(out var app);
        reloaded.RestoreSession(session, dirty: false);
        File.WriteAllText(history, json.Replace("SESSION", reloaded.SessionId));

        var result = reloaded.RestoreHistory(history); // never throws
        if (result is { } r) Assert.Equal(0, r.Undo + r.Redo);
        Assert.False(reloaded.Undo.CanUndo);
        Assert.Equal(2, app.World.Query<Authored>().Count);
        Assert.False(File.Exists(history));
    }

    /// <summary>A session world of two authored entities with one carried move and a selection.</summary>
    private (string Session, string History, EditorState State) SavedSessionWithHistory()
    {
        var session = Path.Combine(_dir.Path, "session.scene.json");
        var history = Path.Combine(_dir.Path, "session.history.json");
        var state = NewEditor(out var app);
        var a = Authored(app.World, 1, "a");
        Authored(app.World, 2, "b");
        Move(state, ComponentInfo.For(typeof(Transform2D))!, a, new Vector2(5, 5));
        state.Selected = a;
        Assert.Equal(new UndoHistoryFile.Result(1, 0, 0, 0, 1), state.SaveSession(session, history));
        return (session, history, state);
    }

    private static Vector2 Pos(Entity e) => e.Get<Transform2D>().Position;

    private static Transform2D At(Entity e, float xy) => e.Get<Transform2D>() with { Position = new Vector2(xy) };

    private static void Move(EditorState state, ComponentInfo t2, Entity e, Vector2 to) =>
        state.Undo.Execute(new SetComponentCommand(e, t2, e.Get<Transform2D>(), e.Get<Transform2D>() with { Position = to }, null));

    // ---------------------------------------------------------------- close request

    [Fact]
    public void The_close_request_closes_at_once_without_unsaved_changes_or_a_prompt_to_show()
    {
        var state = NewEditor(out var app);
        Assert.True(state.ConfirmClose()); // nothing to save
        state.MarkDirty();
        Assert.True(state.ConfirmClose()); // no editor UI to ask with (headless)
        state.HostHandlesClose = true;
        Assert.True(state.ConfirmClose()); // YetiEditor asks itself
    }

    // ---------------------------------------------------------------- stats text, UiStack hint

    [Fact]
    public void Stats_text_formats_into_its_buffer_without_allocating()
    {
        var text = new StatsText();
        var sample = new StatsSample(60, 0.0166667, 1.0, true, 1234, 2, 56, 1280, 720, 3, 144, 30, 15673, 11);
        text.Format(sample);
        string[] expected =
        [
            "FPS        60", "Frame      16.67 ms", "Time scale 1  PAUSED", "Fixed tick 1234  (2/frame)", "Entities   56",
            "Window     1280x720  cameras 3", "3D draws   144  instanced 30 (15673)  shadow tiles 11",
        ];
        Assert.Equal(expected, Enumerable.Range(0, StatsText.LineCount).Select(i => Encoding.UTF8.GetString(text.Line(i))));

        for (var i = 0; i < 2000; i++) text.Format(sample with { Paused = i % 2 == 0, TimeScale = 0.5, Fps = i }); // warm (and tier up)
        Allocations.AssertNone(() =>
        {
            for (var i = 0; i < 100; i++) text.Format(sample with { Fps = i, Entities = i * 7 });
        });
        Assert.Equal("Entities   693", Encoding.UTF8.GetString(text.Line(4)));
    }

    [Fact]
    public void Moving_an_element_inside_a_stack_gets_a_hint()
    {
        var world = new World();
        var stack = world.CreateEntity(UiRect.Stretch(), new UiStack(UiAxis.Horizontal));
        var item = world.CreateEntity(UiRect.Sized(new Vector2(10)));
        stack.AddChild(item);
        var free = world.CreateEntity(UiRect.Sized(new Vector2(10)));
        Assert.Contains("left or right in the Hierarchy", UiLayoutTool.StackHint(item));
        Assert.Null(UiLayoutTool.StackHint(free));
        Assert.Null(UiLayoutTool.StackHint(stack));
    }

    [Fact]
    public void An_inspector_edit_to_a_tileset_bumps_its_revision()
    {
        var tileSet = new Yeti.Tilemaps.TileSet { Tiles = [new Yeti.Tilemaps.TileSetTile { Id = 3 }] };
        Assert.True(tileSet.TryGetTile(3, out _));
        var revision = tileSet.Revision;
        // What the Inspector's field editor does: change a field in place, then announce it.
        tileSet.Tiles = [new Yeti.Tilemaps.TileSetTile { Id = 5, Solidity = Yeti.Tilemaps.TileSolidity.Passable }];
        AssetInspector.AfterEdit(tileSet);
        Assert.Equal(revision + 1, tileSet.Revision); // tile collision rebuilds on a new revision
        Assert.True(tileSet.TryGetTile(5, out var tile) && tile.Solidity == Yeti.Tilemaps.TileSolidity.Passable);
        AssetInspector.AfterEdit(new object()); // data assets that don't track changes are left alone
    }
}

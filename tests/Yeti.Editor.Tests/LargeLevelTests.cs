using System.Numerics;
using ImGuiNET;
using Yeti.Backend;
using Yeti.Client;
using Yeti.Editor.Scatter;
using Yeti.Editor.TerrainTools;
using Yeti.EditorApp;
using Yeti.Graphics;
using Yeti.Scatter;
using Yeti.Scenes;
using Yeti.Terrains;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Editor.Tests;

/// <summary>What building a large outdoor level in the editor needs (docs/guides/build-forest), without a window.</summary>
[Collection("imgui")] // one ImGui context at a time
public sealed class LargeLevelTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly TestApp _app;
    private readonly EditorState _state;
    private readonly EditorUi _ui;

    public LargeLevelTests()
    {
        _app = TestApp.Create(new TestAppOptions { AssetDirectory = _dir.Path }, app =>
        {
            app.AddPlugin(new ClientPlugin(new WindowConfig { Width = 800, Height = 600, Backend = new NullBackend() }));
            app.AddPlugin(new EditorPlugin(new EditorConfig { StartInEditMode = true, Overlay = new DebugOverlayConfig { LayoutFile = null } }));
        });
        _state = _app.Get<EditorState>();
        _ui = _state.Ui!;
    }

    public void Dispose()
    {
        _app.Dispose();
        _dir.Dispose();
    }

    /// <summary>A 64 m terrain with its corner at the origin: a slope along x from 10 m up to 42 m, over its second half.</summary>
    private (Entity Entity, TerrainData Data) Ground()
    {
        var handle = TerrainAsset.LoadNow(_app.Assets, "yeti:terrain/flat?samples=65&size=64&chunk=16&height=50");
        Assert.True(handle.TryGet(_app.Assets, out var data));
        data.Layers = [new TerrainLayer("grass.png"), new TerrainLayer("rock.png")];
        for (var z = 0; z < 65; z++)
            for (var x = 0; x < 65; x++) data.SetHeight(x, z, 10f + MathF.Max(0, x - 32));
        data.MarkHeightsChanged();
        var entity = _app.World.CreateEntity(new Transform3D(), new Terrain(handle));
        _app.Step();
        return (entity, data);
    }

    [Fact]
    public void Paint_everywhere_covers_what_the_slope_and_height_limits_allow_with_soft_edges()
    {
        var (_, data) = Ground();
        var config = new TerrainEditorConfig { FillHeightBlend = 2f };
        TerrainEditor.Fill(data, 1, minSlope: 30f, maxSlope: 90f, minHeight: 0f, float.PositiveInfinity, config);
        Assert.Equal(0, data.GetWeight(10, 30, 1)); // flat
        Assert.Equal(255, data.GetWeight(50, 30, 1)); // 45 degrees
        Assert.Equal(0, data.GetWeight(50, 30, 0));

        TerrainEditor.Fill(data, 0, 0f, 90f, minHeight: 30f, float.PositiveInfinity, config);
        Assert.Equal(255, data.GetWeight(62, 30, 0)); // 40 m up
        Assert.Equal(255, data.GetWeight(40, 30, 1)); // 18 m up
        for (var x = 0; x < 65; x++) Assert.Equal(255, data.GetWeight(x, 7, 0) + data.GetWeight(x, 7, 1));
    }

    [Fact]
    public void The_paint_brush_covers_in_one_pass_and_keeps_to_the_height_limits()
    {
        var (_, data) = Ground();
        var stroke = new TerrainStroke(1);
        // One dab at full strength, as short as a frame is.
        TerrainEditor.Apply(data, stroke, TerrainTool.Paint, new Vector2(48, 30), new TerrainBrush(8, 0), 1f, 1f / 240, 0, 0, 1, 0, 90, new TerrainEditorConfig(), maxHeight: 26f, coat: 1f);
        Assert.Equal(255, data.GetWeight(46, 30, 1)); // 24 m
        Assert.Equal(0, data.GetWeight(50, 30, 1)); // 28 m
    }

    [Fact]
    public void Filling_a_terrain_keeps_off_the_layer_and_is_one_undo_step_that_the_scene_saves()
    {
        var (_, data) = Ground();
        for (var z = 0; z < 65; z++)
            for (var x = 0; x < 20; x++) (data.Splat[data.SplatIndex(x, z, 0)], data.Splat[data.SplatIndex(x, z, 1)]) = (0, 255); // a path
        new ScatterData(16f).Save(_dir["trees.scatter"]);
        var set = ScatterAsset.LoadNow(_app.Assets, "trees.scatter");
        Assert.True(set.TryGet(_app.Assets, out var trees));
        var field = _app.World.CreateEntity(new Transform3D(), new Name("Trees"), new Authored(), new ScatterRenderer(set, new ScatterPrototype()));
        _state.Selected = field;
        _app.Step();
        var tools = (ScatterTools)_app.Get<EditorExtensions>().Panels.Single(p => p.Panel is ScatterTools).Panel;
        tools.Brush.Fit(1);
        tools.Brush.Settings = new ScatterBrushSettings { Density = 0.05f, SlopeMax = 30f, Radius = 3f };
        tools.KeepOff = 1;
        var steps = _ui.History.Count;
        tools.FillTerrains(_ui.Context, field, trees, set.Id);

        Assert.InRange(trees.Count, 10, 60); // the flat strip between the path and the slope: 12 x 64 m
        foreach (var chunk in trees.Chunks)
            foreach (ref readonly var tree in chunk.Instances)
            {
                Assert.InRange(tree.Position.X, 19f, 34f);
                Assert.Equal(10f, tree.Position.Y, 0.6f);
            }
        Assert.Equal(steps + 1, _ui.History.Count);
        Assert.Equal(3f, tools.Brush.Settings.Radius);
        Assert.True(_state.IsDirty);

        var count = trees.Count;
        _ui.History.Undo();
        Assert.Equal(0, trees.Count);
        _ui.History.Redo();
        _state.SaveScene("level.scene.json"); // the set with it
        Assert.Equal(count, ScatterData.Read(File.ReadAllBytes(_dir["trees.scatter"])).Count);
    }

    [Fact]
    public void A_model_with_levels_of_detail_scatters_with_all_of_them()
    {
        var one = ScatterTools.Prototype(default, "rock", 1);
        Assert.Equal(("rock", false, 0f), (one.Name, one.Lod.Impostor, one.Lod.Level0.Threshold));
        var three = ScatterTools.Prototype(default, "fir", 3);
        Assert.True(three.Lod.Impostor);
        Assert.True(three.Lod.Level0.Threshold > three.Lod.Level1.Threshold && three.Lod.Level1.Threshold > three.Lod.Level2.Threshold && three.Lod.Level2.Threshold > 0f);
        Assert.Equal(0f, three.Lod.Level3.Threshold);
    }

    [Fact]
    public void Things_are_placed_on_terrain_and_the_view_frames_it_and_stays_above()
    {
        var (terrain, _) = Ground();
        Assert.True(_ui.Picking.Surface(new Vector3(42, 100, 20), -Vector3.UnitY, 1000f, default, out var point));
        Assert.Equal(20f, point.Y, 3);
        Assert.True(_ui.Picking.SurfaceEntity(new Vector3(42, 100, 20), -Vector3.UnitY, 1000f, out var hit) && hit == terrain);

        var camera = _ui.Camera;
        _app.World.CreateEntity(new Transform3D(new Vector3(5, 3, 5)), new Camera3D()); // under the ground
        _app.Step();
        camera.Follow(default);
        camera.Apply();
        Assert.True(camera.View.Position.Y >= 10.4f, camera.View.Position.ToString());
        camera.Frame(terrain);
        camera.Apply();
        Assert.Equal(new Vector3(32, 10, 32), camera.Pivot3D);
        Assert.True(camera.View.Position.Y > 30f);
    }

    [Fact]
    public void A_camera_can_be_put_where_the_view_is()
    {
        var parent = _app.World.CreateEntity(new Transform3D(new Vector3(3, 0, 1), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1f)));
        var camera = _app.World.CreateEntity(new Transform3D(new Vector3(0, 5, 20)), new Camera3D());
        parent.AddChild(camera);
        _app.Step();
        _ui.Camera.Follow(default);
        _ui.Camera.Restore(_ui.Camera.Capture() with { Is3D = true, Init3D = true, Pivot = new Vector3(1, 2, 3), Yaw = 0.7f, Pitch = -0.3f, Distance = 12f });
        _ui.Camera.Apply();
        _state.Selected = camera;
        _ui.AlignWithView();
        var view = _ui.Camera.View;
        var world = camera.ComputeWorldMatrix();
        Assert.True(Vector3.Distance(view.Position, world.Translation) < 1e-3f);
        Assert.True(Vector3.Distance(view.Forward, -new Vector3(world.M31, world.M32, world.M33)) < 1e-3f);
        _ui.History.Undo();
        Assert.Equal(new Vector3(0, 5, 20), camera.Get<Transform3D>().Position);
    }

    [Fact]
    public void The_edit_view_shows_the_game_cameras_sky_and_post_processing_until_switched_off()
    {
        _app.World.CreateEntity(new Transform3D(), new Camera3D { Order = 5 });
        var main = _app.World.CreateEntity(new Transform3D(), new Camera3D(), new Sky(), new PostProcess());
        _app.Step();
        _ui.Camera.Follow(default);
        _ui.Camera.Apply();
        Assert.Equal(main, _ui.Camera.View.LookSource);
        Assert.True(_app.Get<ActiveSceneLook>().TryGetPostProcess(_ui.Camera.View, out _));
        _ui.Camera.ShowsGameLook = false;
        _ui.Camera.Apply();
        Assert.False(_ui.Camera.View.LookSource.IsAlive);
        Assert.False(_app.Get<ActiveSceneLook>().TryGetPostProcess(_ui.Camera.View, out _));
    }

    [Fact]
    public void A_scene_look_made_in_the_editor_is_part_of_the_scene()
    {
        _ui.SceneSettings.Create(_ui.Context);
        _state.SaveScene("look.scene.json");
        Assert.Contains("SceneLook", File.ReadAllText(_dir["look.scene.json"]), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Objects_keep_their_order_in_the_hierarchy_when_play_stops()
    {
        foreach (var name in new[] { "A", "B", "C" }) _app.World.CreateEntity(new Name(name), new Transform3D(), new Authored());
        _state.SaveScene("order.scene.json"); // gives them their ids
        _state.Play();
        _state.Stop();
        var found = new List<Entity>();
        foreach (var chunk in _app.World.Query<Name, Authored>().Chunks)
            foreach (var entity in chunk.Entities) found.Add(entity);
        found.Sort(HierarchyPanel.ByPlace);
        Assert.Equal(["A", "B", "C"], found.Select(e => e.Get<Name>().Value));
    }

    private void Frame(Action draw)
    {
        var io = ImGui.GetIO();
        io.DisplaySize = new Vector2(1400, 800);
        io.DeltaTime = 1 / 60f;
        ImGui.NewFrame();
        draw();
        ImGui.Render();
    }

    private void Click(Vector2 at, int button, Action draw)
    {
        ImGui.GetIO().AddMousePosEvent(at.X, at.Y);
        Frame(draw);
        for (var i = 0; i < 2; i++)
        {
            ImGui.GetIO().AddMouseButtonEvent(button, i == 0);
            Frame(draw);
        }
        Frame(draw);
    }

    /// <summary>Where a text is on the screen, found as a guide's script finds it.</summary>
    private static Vector2 At(string text)
    {
        var all = ScreenTexts.Read();
        var found = all.FindAll(t => t.Text == text);
        Assert.True(found.Count > 0, $"no \"{text}\" among: {string.Join(" | ", all.Select(static t => t.Text))}");
        return (found[^1].Min + found[^1].Max) * 0.5f;
    }

    [Fact]
    public void A_new_animation_graph_goes_to_the_selected_character_and_its_states_have_a_menu()
    {
        var robot = _app.World.CreateEntity(new Name("Robot"), new Transform3D(), new Authored(), new Animator());
        _state.Selected = robot;
        _app.Step();
        var panel = _app.Get<EditorExtensions>().Panels.Single(p => p.Panel is AnimationGraphPanel).Panel;
        void Draw()
        {
            ImGui.SetNextWindowPos(Vector2.Zero);
            ImGui.SetNextWindowSize(new Vector2(1400, 800));
            if (ImGui.Begin("Graph")) panel.Draw(_ui.Context);
            ImGui.End();
        }
        for (var i = 0; i < 3; i++) Frame(Draw);
        var name = At("Open") - new Vector2(150, 0);
        Click(name, 0, Draw);
        foreach (var c in "robot") ImGui.GetIO().AddInputCharacter(c);
        Frame(Draw);
        Click(At("New"), 0, Draw);
        Assert.True(File.Exists(_dir["robot.animgraph.data.json"]));
        Assert.True(robot.Has<AnimationGraphPlayer>());

        Click(At("Any State") + new Vector2(0, 150), 1, Draw);
        Click(At("Add State"), 0, Draw);
        var state = ScreenTexts.Read().Find(static t => t.Text.StartsWith("State", StringComparison.Ordinal) && t.Min.X < 1000);
        Click((state.Min + state.Max) * 0.5f, 1, Draw);
        At("Add Transition");
    }

    [Fact]
    public void Layer_edits_can_be_undone_and_a_removed_layer_takes_its_paint_along()
    {
        var (entity, data) = Ground();
        data.Layers = [new TerrainLayer("grass.png"), new TerrainLayer("dirt.png"), new TerrainLayer("rock.png")];
        void Paint(int x, int layer) => (data.Splat[data.SplatIndex(x, 5, 0)], data.Splat[data.SplatIndex(x, 5, layer)]) = (0, 255);
        Paint(10, 1);
        Paint(20, 2);
        _state.Selected = entity;
        var editor = (TerrainEditor)_app.Get<EditorExtensions>().Panels.Single(p => p.Panel is TerrainEditor).Panel;
        void Draw()
        {
            ImGui.SetNextWindowPos(Vector2.Zero);
            ImGui.SetNextWindowSize(new Vector2(600, 800));
            if (ImGui.Begin("Terrain")) ((IEditorPanel)editor).Draw(_ui.Context);
            ImGui.End();
        }
        for (var i = 0; i < 3; i++) Frame(Draw);
        var steps = _ui.History.Count;
        Click(At("2: rock.png"), 0, Draw);
        Click(At("Triplanar"), 0, Draw);
        Assert.True(data.Layers[2].Triplanar);
        Assert.Equal(steps + 1, _ui.History.Count);
        _ui.History.CloseMerge();
        Assert.True(_ui.History.Undo());
        Assert.False(data.Layers[2].Triplanar);
        _ui.History.Redo();
        Assert.True(data.Layers[2].Triplanar);

        _app.Step();
        editor.RemoveLayer(_ui.Context, data, entity.Get<Terrain>().Data.Id, 1);
        Assert.Equal(["grass.png", "rock.png"], data.Layers.Select(static l => l.Texture));
        Assert.Equal(255, data.GetWeight(20, 5, 1)); // the rock is still rock
        Assert.Equal(255, data.GetWeight(10, 5, 0)); // and grass where the dirt was
        _ui.History.Undo();
        Assert.Equal(3, data.Layers.Length);
        Assert.Equal((255, 255), (data.GetWeight(10, 5, 1), data.GetWeight(20, 5, 2)));

        Click(At("+ Add layer"), 0, Draw);
        Assert.Equal(4, data.Layers.Length);
        _ui.History.Undo();
        Assert.Equal(3, data.Layers.Length);
    }

    [Fact]
    public void What_is_scattered_goes_up_and_down_with_the_ground_in_the_same_step()
    {
        var (entity, data) = Ground();
        new ScatterData(16f).Save(_dir["trees.scatter"]);
        var set = ScatterAsset.LoadNow(_app.Assets, "trees.scatter");
        Assert.True(set.TryGet(_app.Assets, out var trees));
        // The set is moved, and the trees stand a little in the ground.
        _app.World.CreateEntity(new Transform3D(new Vector3(4, 1, 0)), new ScatterRenderer(set, new ScatterPrototype()));
        trees.Add(new ScatterInstance(new Vector3(6, 8.75f, 10), Quaternion.Identity, 1f, 0)); // at x 10
        trees.Add(new ScatterInstance(new Vector3(26, 8.75f, 10), Quaternion.Identity, 1f, 0)); // at x 30
        _state.Selected = entity;
        _app.Step();
        var tools = _app.Get<ScatterTools>();
        var before = tools.CaptureGround(entity, data);
        Assert.NotNull(before);
        for (var z = 5; z < 16; z++)
            for (var x = 5; x < 16; x++) data.SetHeight(x, z, 13f);
        data.MarkHeightsChanged();
        var steps = _ui.History.Count;
        tools.FollowGround(_ui.Context, before, data);
        float Height(float x)
        {
            foreach (var chunk in trees.Chunks)
                foreach (ref readonly var tree in chunk.Instances)
                    if (tree.Position.X == x) return tree.Position.Y;
            return float.NaN;
        }
        Assert.Equal(11.75f, Height(6), 3);
        Assert.Equal(8.75f, Height(26), 3);
        Assert.Equal(steps + 1, _ui.History.Count);
        _ui.History.Undo();
        Assert.Equal(8.75f, Height(6), 3);
    }

    [Fact]
    public void Colliders_are_made_from_the_shape_of_a_model()
    {
        // A tree: a trunk of 0.3 m under a cone of branches; both as rings of corners.
        List<Vector3> points = [];
        List<int> indices = [];
        void Cone(float bottom, float top, float radius, float tip)
        {
            var first = points.Count;
            for (var i = 0; i < 12; i++)
            {
                var (sin, cos) = MathF.SinCos(MathF.Tau * i / 12);
                points.Add(new Vector3(cos * radius, bottom, sin * radius));
                points.Add(new Vector3(cos * tip, top, sin * tip));
                int a = first + i * 2, b = first + (i + 1) % 12 * 2;
                indices.AddRange([a, a + 1, b, b, a + 1, b + 1]);
            }
        }
        Cone(0, 7, 0.3f, 0.1f);
        Cone(1.6f, 9, 2.6f, 0.01f);
        var tree = SolidShapes.Fit(points.ToArray(), indices.ToArray());
        Assert.Equal(Yeti.Physics3D.Shape3D.Capsule, tree.Shape);
        Assert.InRange(tree.Radius, 0.25f, 0.31f);
        Assert.InRange(tree.Height, 6f, 8f);
        Assert.Equal(tree.Height * 0.5f, tree.Offset.Y, 0.02f); // it stands on the ground

        points.Clear();
        indices.Clear();
        Cone(-0.7f, 0, 0.6f, 1.2f);
        Cone(0, 0.7f, 1.2f, 0.6f);
        var rock = SolidShapes.Fit(points.ToArray(), indices.ToArray());
        Assert.Equal(Yeti.Physics3D.Shape3D.Sphere, rock.Shape);
        Assert.InRange(rock.Radius, 0.8f, 1.2f);
        Cone(0, 0.1f, 5f, 5f);
        Assert.Equal(Yeti.Physics3D.Shape3D.Box, SolidShapes.Fit(points.ToArray(), indices.ToArray()).Shape);
    }

    [Fact]
    public void Saving_the_scene_saves_the_graphs_and_data_files_that_were_edited()
    {
        var data = _app.Get<Yeti.Assets.DataAssets>();
        data.Create(typeof(AnimationGraph), "robot.animgraph.data.json", new AnimationGraph { Layers = [new AnimationLayer { Name = "Base", States = [], Transitions = [] }] });
        data.Create(typeof(Yeti.Atmosphere.DayCycleProfile), "day.data.json", new Yeti.Atmosphere.DayCycleProfile());
        _state.ScenePath = "level.scene.json";
        _state.SaveScene("level.scene.json");
        Assert.False(_state.IsDirty);
        var graph = _state.AnimationGraph!.Open("robot.animgraph.data.json")!;
        graph.Edit(_ui.History, static (g, _) => g.Layers![0].Name = "Body");
        Assert.True(graph.IsDirty);
        Assert.False(_state.IsDirty); // the graph is an asset, not an edit to the scene
        _state.SaveScene("level.scene.json");
        Assert.False(graph.IsDirty || _state.IsDirty);
        Assert.Contains("Body", File.ReadAllText(_dir["robot.animgraph.data.json"]), StringComparison.Ordinal);
        graph.Edit(_ui.History, static (g, _) => g.Layers![0].Name = "Feet");
        _state.Play();
        _state.Stop();
        Assert.False(_state.IsDirty); // Stop keeps graph edits, which remain dirty in the graph document
        Assert.True(graph.IsDirty);
    }

    [Fact]
    public void New_objects_go_to_the_middle_of_what_no_panel_covers_and_drop_onto_the_ground()
    {
        Ground();
        _ui.Camera.Follow(default);
        _ui.Camera.Restore(_ui.Camera.Capture() with { Is3D = true, Manual = true, Init3D = true, Pivot = new Vector3(20, 10, 30), Yaw = 0, Pitch = -1.5f, Distance = 30f });
        _app.Step();
        _ui.Camera.Apply();
        _ui.Context.Viewport.View = _ui.Camera.View;
        var free = DockBuilder.CentralRect(12345u);
        Assert.Null(free);
        var entry = _app.Get<EditorExtensions>().CreateItems.Single(static c => c.Name == "Empty Entity");
        _ui.Create(entry);
        var made = _state.Selected;
        Assert.True(made.Has<Transform3D>());
        Assert.Equal(10f, made.WorldPosition().Y, 0.01f);

        made.Get<Transform3D>().Position = new Vector3(42, 3, 20); // under the slope, which is 20 m high there
        _ui.DropToGround();
        Assert.Equal(new Vector3(42, 20, 20), made.Get<Transform3D>().Position, (a, b) => Vector3.Distance(a, b) < 0.01f);
        _ui.History.Undo();
        Assert.Equal(3f, made.Get<Transform3D>().Position.Y);
    }
}

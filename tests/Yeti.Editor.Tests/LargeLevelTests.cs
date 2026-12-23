using System.Numerics;
using ImGuiNET;
using Yeti.Animation;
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
        Assert.True(robot.Has<AnimationGraphPlayer>() && robot.Has<AnimationParameters>()); // so that a mover can animate it

        Click(At("Any State") + new Vector2(0, 150), 1, Draw);
        Click(At("Add State"), 0, Draw);
        var state = ScreenTexts.Read().Find(static t => t.Text.StartsWith("State", StringComparison.Ordinal) && t.Min.X < 1000);
        Click((state.Min + state.Max) * 0.5f, 1, Draw);
        At("Add Transition");
    }
}

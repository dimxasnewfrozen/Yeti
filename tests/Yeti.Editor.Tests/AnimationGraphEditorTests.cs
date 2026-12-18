using System.Numerics;
using Yeti.Animation;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Testing;

namespace Yeti.Editor.Tests;

/// <summary>The animation graph editor's logic: edits, undo/redo, the layout sidecar, conditions and the mask bone tree.</summary>
public class AnimationGraphEditorTests
{
    private const string GraphJson = """
        {
          "type": "yeti.animation-graph",
          "version": 1,
          "data": {
            "Layers": [ { "Name": "Base", "Entry": "Idle",
              "States": [ { "Name": "Idle", "Clip": "Robot_Idle" }, { "Name": "Run", "Tree": "Move" }, { "Name": "Jump", "Clip": "Robot_Jump", "Loop": false } ],
              "Transitions": [
                { "From": "*", "To": "Jump", "Conditions": [ { "Parameter": "jump", "Op": "True" } ], "Duration": 0.1 },
                { "From": "Idle", "To": "Run", "Conditions": [ { "Parameter": "speed", "Op": "Greater", "Value": 0.1 } ] },
                { "From": "Jump", "To": "Idle", "ExitTime": 0.9 } ] } ],
            "BlendTrees": [ { "Name": "Move", "Kind": "Simple1D", "ParameterX": "speed", "Children": [
              { "Clip": "Robot_Walking", "Threshold": 1 }, { "Clip": "Robot_Running", "Threshold": 4 } ] } ]
          }
        }
        """;

    private static AnimationGraph Sample()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir["g" + AnimationGraph.Suffix], GraphJson);
        using var t = TestApp.Create(new TestAppOptions { AssetDirectory = dir.Path });
        var data = t.Get<DataAssets>();
        return GraphEdit.Clone(data.Get(data.LoadNow<AnimationGraph>("g" + AnimationGraph.Suffix)));
    }

    [Fact]
    public void Renaming_a_state_updates_transitions_and_the_entry()
    {
        var g = Sample();
        Assert.True(GraphEdit.RenameState(g, 0, "Idle", "Stand"));
        var l = g.Layers![0];
        Assert.Equal("Stand", l.Entry);
        Assert.Equal("Stand", l.Transitions![1].From);
        Assert.Equal("Stand", l.Transitions[2].To);
        Assert.False(GraphEdit.RenameState(g, 0, "Stand", "Run"), "a taken name");
        Assert.False(GraphEdit.RenameState(g, 0, "Stand", "*"), "the any state's name");
    }

    [Fact]
    public void Deleting_a_state_removes_its_transitions_and_moves_the_entry()
    {
        var g = Sample();
        GraphEdit.RemoveState(g, 0, "Idle");
        var l = g.Layers![0];
        Assert.Equal(["Run", "Jump"], l.States!.Select(s => s.Name));
        Assert.Single(l.Transitions!); // only the any-state transition to Jump is left
        Assert.Equal("Run", l.Entry);
    }

    [Fact]
    public void Clone_shares_no_arrays_with_the_original()
    {
        var g = Sample();
        var c = GraphEdit.Clone(g);
        c.Layers![0].Transitions![0].Conditions![0].Parameter = "changed";
        c.Layers[0].States![0].Name = "changed";
        c.BlendTrees![0].Children![0].Clip = "changed";
        Assert.Equal("jump", g.Layers![0].Transitions![0].Conditions![0].Parameter);
        Assert.Equal("Idle", g.Layers[0].States![0].Name);
        Assert.Equal("Robot_Walking", g.BlendTrees![0].Children![0].Clip);
    }

    [Fact]
    public void States_transitions_layers_and_trees_get_unique_names_and_keep_references()
    {
        var g = Sample();
        Assert.Equal("Idle 2", GraphEdit.AddState(g, 0, "Idle"));
        var t = GraphEdit.AddTransition(g, 0, "Idle 2", "Run");
        Assert.Equal("Idle 2", g.Layers![0].Transitions![t].From);
        var any = GraphEdit.AddTransition(g, 0, GraphEdit.AnyState, "Idle");
        Assert.Equal(GraphEdit.AnyState, g.Layers[0].Transitions![any].From);
        Assert.Equal(1, GraphEdit.AddLayer(g, "Base")); // "Base 2"
        Assert.Equal("Base 2", g.Layers![1].Name);
        Assert.Equal(1f, g.Layers[1].Weight);
        Assert.Equal("Move 2", GraphEdit.AddTree(g, "Move"));

        Assert.True(GraphEdit.RenameTree(g, "Move", "Locomotion"));
        Assert.Equal("Locomotion", g.Layers[0].States![1].Tree);
        GraphEdit.RemoveTree(g, "Locomotion");
        Assert.Null(g.Layers[0].States![1].Tree);

        var moved = GraphEdit.MoveTransition(g, 0, 0, 1);
        Assert.Equal(1, moved);
        Assert.Equal("Run", g.Layers[0].Transitions![0].To);
    }

    [Fact]
    public void Conditions_are_added_replaced_and_removed()
    {
        var g = Sample();
        var c = GraphEdit.AddCondition(g, 0, 1, GraphEdit.DefaultCondition("grounded", AnimationParameterType.Bool));
        Assert.Equal(1, c);
        Assert.Equal(AnimationConditionOp.True, g.Layers![0].Transitions![1].Conditions![1].Op);
        Assert.Equal(AnimationConditionOp.Greater, GraphEdit.DefaultCondition("speed", AnimationParameterType.Float).Op);
        GraphEdit.SetCondition(g, 0, 1, 0, new AnimationCondition("speed", AnimationConditionOp.Less, 3));
        Assert.Equal(AnimationConditionOp.Less, g.Layers[0].Transitions![1].Conditions![0].Op);
        Assert.Equal(3f, g.Layers[0].Transitions![1].Conditions![0].Value);
        GraphEdit.RemoveCondition(g, 0, 1, 0);
        Assert.Equal("grounded", Assert.Single(g.Layers[0].Transitions![1].Conditions!).Parameter);
        Assert.False(GraphEdit.UsesValue(AnimationConditionOp.True));
        Assert.True(GraphEdit.UsesValue(AnimationConditionOp.NotEqual));
    }

    [Fact]
    public void Parameter_names_come_from_the_graph_and_the_character()
    {
        var p = new AnimationParameters();
        p.SetFloat("aim", 0);
        p.SetFloat("speed", 0);
        var names = new List<string>();
        GraphEdit.CollectParameterNames(Sample(), p, names);
        Assert.Equal(["aim", "jump", "speed"], names);
    }

    [Fact]
    public void Edits_undo_and_redo_through_the_editor_history_without_dirtying_the_scene()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir["hero" + AnimationGraph.Suffix], GraphJson);
        using var t = TestApp.Create(new TestAppOptions { AssetDirectory = dir.Path });
        var doc = new AnimationGraphDocument(t.Get<DataAssets>(), t.Get<AssetServer>(), "hero" + AnimationGraph.Suffix);
        var history = new UndoStack();
        var original = doc.Graph!;
        Assert.False(doc.IsDirty);

        doc.Edit(history, (g, l) => { GraphEdit.AddState(g, 0, "Wave"); l.Set("Base", "Wave", new Vector2(300, 40)); });
        Assert.Equal(4, doc.Graph!.Layers![0].States!.Length);
        Assert.NotSame(original, doc.Graph); // a new object, so the runtime recompiles the graph
        Assert.True(doc.IsDirty);
        Assert.Equal(0, history.ChangeCount); // an asset edit: the scene isn't unsaved
        Assert.True(doc.Layout.TryGet("Base", "Wave", out _));

        // A drag of a float is one undo step.
        for (var i = 1; i <= 5; i++)
        {
            var speed = i * 0.5f;
            doc.Edit(history, (g, _) => g.Layers![0].States![0].Speed = speed, ("speed", 0, 0));
        }
        Assert.Equal(2, history.Count);
        Assert.Equal(2.5f, doc.Graph!.Layers![0].States![0].Speed);

        Assert.True(history.Undo());
        Assert.Equal(1f, doc.Graph!.Layers![0].States![0].Speed);
        Assert.True(history.Undo());
        Assert.Same(original, doc.Graph);
        Assert.False(doc.IsDirty, "back to the saved state");
        Assert.False(doc.Layout.TryGet("Base", "Wave", out _));
        Assert.True(history.Redo());
        Assert.Equal(4, doc.Graph!.Layers![0].States!.Length);

        // Recorded while the game plays (Stop doesn't throw asset edits away).
        history.Recording = false;
        doc.Edit(history, (g, _) => GraphEdit.RemoveState(g, 0, "Jump"));
        Assert.True(history.Undo());
        Assert.Equal(4, doc.Graph!.Layers![0].States!.Length);
    }

    [Fact]
    public void Save_writes_the_graph_and_its_layout_sidecar_which_load_back()
    {
        using var dir = new TempDir();
        var path = "chars/hero" + AnimationGraph.Suffix;
        Directory.CreateDirectory(dir["chars"]);
        File.WriteAllText(dir[path], GraphJson);
        using (var t = TestApp.Create(new TestAppOptions { AssetDirectory = dir.Path }))
        {
            var doc = new AnimationGraphDocument(t.Get<DataAssets>(), t.Get<AssetServer>(), path);
            var history = new UndoStack();
            doc.EnsureLayout("Base", doc.Graph!.Layers![0]);
            Assert.False(doc.IsDirty, "auto-placing nodes isn't an edit");
            var before = doc.BeginLayoutChange();
            doc.Layout.Set("Base", "Idle", new Vector2(123.5f, -40));
            doc.EndLayoutChange(history, before, changed: true);
            doc.Edit(history, (g, _) => GraphEdit.RenameState(g, 0, "Jump", "Hop"));
            doc.Save();
            Assert.False(doc.IsDirty);
        }
        Assert.Equal("chars/hero" + GraphLayout.Suffix, GraphLayout.PathFor(path));
        Assert.True(File.Exists(dir["chars/hero" + GraphLayout.Suffix]));
        Assert.Contains("\"Hop\"", File.ReadAllText(dir[path]));

        using (var t = TestApp.Create(new TestAppOptions { AssetDirectory = dir.Path }))
        {
            var doc = new AnimationGraphDocument(t.Get<DataAssets>(), t.Get<AssetServer>(), path);
            Assert.True(doc.Layout.TryGet("Base", "Idle", out var p));
            Assert.Equal(new Vector2(123.5f, -40), p);
            Assert.True(doc.Layout.TryGet("Base", GraphLayout.AnyNode, out _));
            Assert.Equal("Hop", doc.Graph!.Layers![0].States![2].Name);
        }
    }

    [Fact]
    public void Moving_or_removing_unnamed_layers_keeps_their_layouts_and_save_prunes_orphans()
    {
        var graph = new AnimationGraph
        {
            Layers =
            [
                new AnimationLayer { Name = "Base", States = [new AnimationState { Name = "Idle" }] },
                new AnimationLayer { States = [new AnimationState { Name = "A" }] }, // "#1"
                new AnimationLayer { States = [new AnimationState { Name = "B" }] }, // "#2"
            ],
        };
        var layout = new GraphLayout();
        layout.Set("Base", "Idle", new Vector2(1, 1));
        layout.Set("#1", "A", new Vector2(10, 10));
        layout.Set("#2", "B", new Vector2(20, 20));

        GraphEdit.MoveLayer(graph, 2, 1, layout); // B's layer is now #1, A's #2
        Assert.True(layout.TryGet("#1", "B", out var b) && b == new Vector2(20, 20));
        Assert.True(layout.TryGet("#2", "A", out var a) && a == new Vector2(10, 10));
        Assert.False(layout.TryGet("#1", "A", out _));

        GraphEdit.RemoveLayer(graph, 1, layout); // B's layer goes; A's becomes #1
        Assert.True(layout.TryGet("#1", "A", out a) && a == new Vector2(10, 10));
        Assert.False(layout.TryGet("#2", "A", out _)); // no orphan left behind
        Assert.False(layout.TryGet("#1", "B", out _));
        Assert.True(layout.TryGet("Base", "Idle", out _));

        // Saving drops positions nothing uses any more: stale layers and deleted states.
        layout.Set("#7", "Ghost", new Vector2(5, 5));
        layout.Set("Base", "Deleted", new Vector2(5, 5));
        layout.Set("Base", GraphLayout.AnyNode, new Vector2(0, 50));
        var saved = GraphLayout.FromJson(layout.Pruned(graph).ToJson());
        Assert.False(saved.TryGet("#7", "Ghost", out _));
        Assert.False(saved.TryGet("Base", "Deleted", out _));
        Assert.True(saved.TryGet("Base", "Idle", out _));
        Assert.True(saved.TryGet("Base", GraphLayout.AnyNode, out _));
        Assert.True(saved.TryGet("#1", "A", out _));
    }

    [Fact]
    public void Asset_edits_stay_undoable_across_play_and_stop_while_world_edits_go()
    {
        var undo = new UndoStack();
        var asset = new CountingCommand(recordWhilePlaying: true);
        var world = new CountingCommand(recordWhilePlaying: false);
        undo.Execute(world);
        undo.Execute(asset);
        undo.ClearWorldCommands(); // Play
        Assert.Equal(1, undo.Count);
        Assert.Equal(1, world.Discarded);
        Assert.Equal(0, asset.Discarded);
        undo.Recording = false;
        var whilePlaying = new CountingCommand(recordWhilePlaying: true);
        undo.Execute(whilePlaying);
        undo.Execute(new CountingCommand(recordWhilePlaying: false)); // a world edit while playing isn't recorded
        undo.ClearWorldCommands(); // Stop
        undo.Recording = true;
        Assert.Equal(2, undo.Count);
        Assert.True(undo.Undo());
        Assert.Equal(1, whilePlaying.Undone);
        Assert.True(undo.Undo());
        Assert.Equal(1, asset.Undone);
    }

    private sealed class CountingCommand(bool recordWhilePlaying) : EditorCommand
    {
        public int Undone, Discarded;
        public override bool RecordWhilePlaying => recordWhilePlaying;
        public override void Do(UndoStack stack) { }
        public override void Undo(UndoStack stack) => Undone++;
        public override void Discard() => Discarded++;
    }

    [Fact]
    public void A_null_nullable_field_draws_one_cached_placeholder()
    {
        var first = FieldEditor.Placeholder(typeof(Vector3));
        Assert.Same(first, FieldEditor.Placeholder(typeof(Vector3))); // not boxed again every frame
        Assert.Equal(Vector3.Zero, first);
        Assert.Equal(Quaternion.Identity, FieldEditor.Placeholder(typeof(Quaternion)));
    }

    [Fact]
    public void Layout_json_round_trips_and_skips_bad_entries()
    {
        var layout = new GraphLayout();
        layout.Set("Base", "Idle", new Vector2(10, 20));
        layout.Set("Upper", "*", new Vector2(-5, 7.26f));
        layout.Rename("Base", "Idle", "Stand");
        layout.RenameLayer("Upper", "Arms");
        var back = GraphLayout.FromJson(layout.ToJson());
        Assert.True(back.TryGet("Base", "Stand", out var a) && a == new Vector2(10, 20));
        Assert.True(back.TryGet("Arms", "*", out var b) && b == new Vector2(-5, 7.3f)); // one decimal
        Assert.False(back.TryGet("Base", "Idle", out _));

        var bad = GraphLayout.FromJson("""{ "layers": { "Base": { "A": [1, 2], "B": "x", "C": [1] } } }""");
        Assert.True(bad.TryGet("Base", "A", out _));
        Assert.False(bad.TryGet("Base", "B", out _));
        Assert.Equal(0, GraphLayout.FromJson("not json").LayerCount);
    }

    [Fact]
    public void The_bone_tree_orders_bones_depth_first_and_applies_the_mask_rules()
    {
        //        0 Hips
        //      /    \
        //  1 Spine   4 Leg
        //    |
        //  2 Arm -> 3 Hand
        string[] names = ["Hips", "Spine", "Arm", "Hand", "Leg"];
        var tree = BoneTree.Build(names, [-1, 0, 1, 2, 0]);
        Assert.Equal([0, 1, 2, 3, 4], tree.Order);
        Assert.Equal([0, 1, 2, 3, 1], tree.Depth);

        Assert.True(tree.Includes(4, null, null), "no names: every bone");
        string[] roots = ["Spine"];
        Assert.True(tree.Includes(3, null, roots));
        Assert.False(tree.Includes(4, null, roots));
        Assert.False(tree.Includes(0, null, roots));
        Assert.True(tree.Includes(4, ["Leg"], roots));
        Assert.Equal(BoneMaskFlags.Root, tree.Flags(1, null, roots));

        var bones = BoneTree.Toggle(null, "Leg", true);
        Assert.Equal(["Leg"], bones!);
        Assert.Null(BoneTree.Toggle(bones, "Leg", false));
        Assert.Equal(["Nope"], tree.Unknown(["Leg", "Nope"]));

        // A cycle or an out-of-range parent becomes a root instead of hanging.
        var broken = BoneTree.Build(["A", "B", "C"], [1, 0, 9]);
        Assert.Equal(3, broken.Order.Length);
    }

    [Fact]
    public void Arrow_hit_testing_measures_the_distance_to_the_segment()
    {
        Assert.Equal(5f, AnimationGraphPanel.DistanceToSegment(new Vector2(5, 5), Vector2.Zero, new Vector2(10, 0)), 3);
        Assert.Equal(5f, AnimationGraphPanel.DistanceToSegment(new Vector2(-3, 4), Vector2.Zero, new Vector2(10, 0)), 3);
    }
}

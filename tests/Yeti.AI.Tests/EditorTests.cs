using System.Numerics;
using Yeti.AI.Editor;
using Yeti.Assets;
using Yeti.Testing;
using static Yeti.AI.Tests.Kit;

namespace Yeti.AI.Tests;

/// <summary>The Behaviour Tree panel's pure editing commands, layout sidecar and document (undo, save).</summary>
public class EditorTests
{
    [Fact]
    public void Add_connect_reorder_and_delete_keep_the_tree_consistent()
    {
        var tree = BehaviourTreeEdit.NewTree();
        Assert.Empty(tree.Validate());
        var seq = BehaviourTreeEdit.AddNode(tree, BtNodeKind.Sequence, "root", 0);
        var log = BehaviourTreeEdit.AddNode(tree, BtNodeKind.Log, seq);
        Assert.Equal(["sequence", "wait"], tree.Nodes![tree.FindNode("root")].Children!);
        Assert.Equal("root", BehaviourTreeEdit.ParentOf(tree, seq));
        Assert.Equal(seq, BehaviourTreeEdit.ParentOf(tree, log));
        Assert.Empty(tree.Validate());

        Assert.False(BehaviourTreeEdit.CanConnect(tree, log, "wait", out var why));
        Assert.Contains("no children", why);
        Assert.False(BehaviourTreeEdit.Connect(tree, seq, "root"));  // a cycle
        Assert.True(BehaviourTreeEdit.Connect(tree, seq, "wait"));   // reconnect: leaves root
        Assert.Equal(["sequence"], tree.Nodes[tree.FindNode("root")].Children!);
        Assert.Equal([log, "wait"], tree.Nodes[tree.FindNode(seq)].Children!);
        Assert.True(BehaviourTreeEdit.MoveChild(tree, seq, 1, 0));
        Assert.Equal(["wait", log], tree.Nodes[tree.FindNode(seq)].Children!);

        var inv = BehaviourTreeEdit.AddNode(tree, BtNodeKind.Inverter, seq);
        var a = BehaviourTreeEdit.AddNode(tree, BtNodeKind.Wait, inv);
        Assert.False(BehaviourTreeEdit.CanConnect(tree, inv, log, out why));
        Assert.Contains("one child", why);
        Assert.True(BehaviourTreeEdit.DeleteNode(tree, inv));
        Assert.Equal(-1, tree.FindNode(inv));
        Assert.Null(BehaviourTreeEdit.ParentOf(tree, a)); // its child is loose now
        Assert.DoesNotContain(inv, tree.Nodes[tree.FindNode(seq)].Children!);
        Assert.Empty(tree.Validate()); // loose nodes don't run
    }

    [Fact]
    public void Rename_and_set_root_update_references()
    {
        var tree = BehaviourTreeEdit.NewTree();
        Assert.True(BehaviourTreeEdit.Rename(tree, "wait", "nap"));
        Assert.Equal(["nap"], tree.Nodes![tree.FindNode("root")].Children!);
        Assert.False(BehaviourTreeEdit.Rename(tree, "nap", "root"));
        Assert.True(BehaviourTreeEdit.Rename(tree, "root", "top"));
        Assert.Equal("top", tree.Root);
        Assert.True(BehaviourTreeEdit.SetRoot(tree, "nap"));
        Assert.Equal("nap", tree.Root);
        Assert.Null(tree.Nodes[tree.FindNode("top")].Children!);
        Assert.True(BehaviourTreeEdit.SetKind(tree, "top", BtNodeKind.Wait));
        Assert.Equal(1f, tree.Nodes[tree.FindNode("top")].Seconds);
    }

    [Fact]
    public void Keys_and_parameters_are_renamed_together()
    {
        var registry = Registry();
        var tree = BehaviourTreeEdit.NewTree();
        var k = BehaviourTreeEdit.AddKey(tree, "goal", BlackboardType.Vector3);
        Assert.Equal("goal2", BehaviourTreeEdit.AddKey(tree, "goal", BlackboardType.Vector3));
        var move = BehaviourTreeEdit.AddNode(tree, BtNodeKind.Action, "root");
        BehaviourTreeEdit.SetParam(tree, move, "Target", k);
        BehaviourTreeEdit.SetParam(tree, move, "Speed", "goal"); // not a key parameter: left alone
        var cond = BehaviourTreeEdit.AddNode(tree, BtNodeKind.BlackboardCondition, "root");
        tree.Nodes![tree.FindNode(cond)].Key = k;
        Assert.True(BehaviourTreeEdit.RenameKey(tree, "goal", "dest", registry));
        var m = tree.Nodes[tree.FindNode(move)];
        Assert.Equal("dest", BehaviourTreeEdit.GetParam(m, "Target"));
        Assert.Equal("goal", BehaviourTreeEdit.GetParam(m, "Speed"));
        Assert.Equal("dest", tree.Nodes[tree.FindNode(cond)].Key);
        BehaviourTreeEdit.SetParam(tree, move, "Speed", null);
        Assert.Null(BehaviourTreeEdit.GetParam(tree.Nodes[tree.FindNode(move)], "Speed"));
        Assert.True(BehaviourTreeEdit.RemoveKey(tree, "goal2"));
        Assert.Equal(-1, tree.FindKey("goal2"));
    }

    [Fact]
    public void Clone_shares_no_arrays()
    {
        var tree = BehaviourTreeEdit.NewTree();
        BehaviourTreeEdit.AddKey(tree, "k", BlackboardType.Int);
        var copy = BehaviourTreeEdit.Clone(tree);
        BehaviourTreeEdit.Rename(copy, "wait", "x");
        copy.Keys![0].Name = "z";
        Assert.Equal(["wait"], tree.Nodes![0].Children!);
        Assert.Equal("k", tree.Keys![0].Name);
    }

    [Fact]
    public void Layout_places_trees_top_down_and_round_trips()
    {
        var tree = BehaviourTreeEdit.NewTree();
        BehaviourTreeEdit.AddNode(tree, BtNodeKind.Log, "root");
        BehaviourTreeEdit.AddNode(tree, BtNodeKind.Wait); // loose
        var layout = new BehaviourTreeLayout();
        layout.AutoLayout(tree);
        Assert.Equal(4, layout.Count);
        var root = layout.Get("root");
        var wait = layout.Get("wait");
        var log = layout.Get("log");
        Assert.True(wait.Y > root.Y && log.Y == wait.Y && log.X > wait.X);
        Assert.Equal(root.X + BehaviourTreeLayout.NodeSize.X / 2, (wait.X + log.X) / 2 + BehaviourTreeLayout.NodeSize.X / 2, 3);
        Assert.True(layout.Get("wait2").Y > log.Y); // loose nodes below

        var json = layout.ToJson();
        var back = BehaviourTreeLayout.FromJson(json);
        Assert.Equal(json, back.ToJson());
        Assert.Equal(0, BehaviourTreeLayout.FromJson("{ nope").Count);
        Assert.Equal("ai/guard.bt.layout.json", BehaviourTreeLayout.PathFor("ai/guard.bt.data.json"));

        BehaviourTreeEdit.AddNode(tree, BtNodeKind.Wait, "root");
        Assert.True(back.IsMissing(tree));
        Assert.True(back.PlaceMissing(tree));
        Assert.False(back.IsMissing(tree));
        Assert.True(back.Get("wait3").Y > back.Get("root").Y);
        BehaviourTreeEdit.DeleteNode(tree, "wait2");
        Assert.Equal(tree.Nodes!.Length, back.Pruned(tree).Count);
    }

    [Fact]
    public void The_document_edits_with_undo_and_saves_the_tree_and_its_sidecar()
    {
        var dir = Path.Combine(Path.GetTempPath(), "yeti-ai-editor", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var t = TestApp.Create(new TestAppOptions { AssetDirectory = dir });
            var data = t.Get<DataAssets>();
            using var doc = BehaviourTreeDocument.Create(data, t.Get<AssetServer>(), "g.bt.data.json");
            doc.EnsureLayout();
            Assert.False(doc.IsDirty);

            var undo = new Stack<Action>();
            var redo = new Stack<Action>();
            void Record(Action apply, Action revert, object? key)
            {
                apply();
                undo.Push(revert);
                redo.Push(apply);
            }

            var before = doc.Tree;
            doc.Edit(Record, (tree, layout) =>
            {
                var id = BehaviourTreeEdit.AddNode(tree, BtNodeKind.Log, "root");
                layout.Set(id, new Vector2(300, 100));
            });
            Assert.True(doc.IsDirty);
            Assert.NotSame(before, doc.Tree);
            Assert.Equal(["wait"], before!.Nodes![0].Children!);
            Assert.Equal(new Vector2(300, 100), doc.Layout.Get("log"));
            undo.Pop()();
            Assert.Same(before, doc.Tree);
            Assert.False(doc.Layout.TryGet("log", out _));
            redo.Pop()();
            Assert.Equal(2, doc.Tree!.Nodes![0].Children!.Length);

            // A drag: one step.
            var dragBefore = doc.BeginLayoutChange();
            doc.Layout.Set("log", new Vector2(10, 10));
            doc.EndLayoutChange(Record, dragBefore, changed: true);
            Assert.Equal(new Vector2(10, 10), doc.Layout.Get("log"));

            doc.Save();
            Assert.False(doc.IsDirty);
            Assert.True(File.Exists(Path.Combine(dir, "g.bt.layout.json")));
            var saved = File.ReadAllText(Path.Combine(dir, "g.bt.data.json"));
            Assert.Contains("\"log\"", saved);
            Assert.Contains("\"log\"", File.ReadAllText(Path.Combine(dir, "g.bt.layout.json")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void The_panel_lists_registered_and_game_behaviours()
    {
        var names = BehaviourTreePanel.BehaviourNames(Registry(), BehaviourKind.Action);
        Assert.Contains("MoveTo", names);
        Assert.Contains("Probe", names);
        Assert.Contains(typeof(Unlisted).FullName!, names); // a game type nobody registered
        Assert.DoesNotContain(typeof(Probe).FullName, names); // registered under its short name
        Assert.Equal("Wait", BehaviourTreePanel.NodeTitle(new BtNode("w", BtNodeKind.Wait)));
        Assert.Equal("1.5 s", BehaviourTreePanel.Subtitle(new BtNode("w", BtNodeKind.Wait) { Seconds = 1.5f }));
        Assert.Equal("hp Less 3", BehaviourTreePanel.Subtitle(new BtNode("c", BtNodeKind.BlackboardCondition) { Key = "hp", Op = BtCompare.Less, Value = "3" }));
    }

    [Fact]
    public void The_sight_cone_outline_spans_its_angle_and_range()
    {
        var lines = Cone.Lines(Vector3.Zero, Vector3.UnitZ, Vector3.UnitY, 10, 90, 8);
        Assert.Equal(2 * (2 + 8), lines.Count);
        Assert.All(lines, l => Assert.InRange(l.B.Length(), 9.99f, 10.01f));
        var edge = lines[1].B; // the horizontal plane's +45° ray
        Assert.Equal(45f, MathF.Acos(Vector3.Dot(Vector3.Normalize(edge), Vector3.UnitZ)) * 180f / MathF.PI, 2);
        Assert.Equal(2 * 8, Cone.Lines(Vector3.Zero, Vector3.UnitZ, Vector3.UnitY, 10, 360, 8).Count);
        Assert.Empty(Cone.Lines(Vector3.Zero, Vector3.UnitZ, Vector3.UnitY, 0, 90, 8));
    }

    public sealed class Unlisted : IBehaviourAction
    {
        public BtStatus OnTick(AIContext context) => BtStatus.Success;
    }
}

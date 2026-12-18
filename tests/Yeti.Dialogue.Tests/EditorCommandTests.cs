using System.Numerics;
using Yeti.Assets;
using Yeti.Dialogue;
using Yeti.Dialogue.Editor;
using static Yeti.Dialogue.Tests.Kit;

namespace Yeti.Dialogue.Tests;

/// <summary>The Dialogue panel's editing commands, document (undo, save, revert, layout) and preview, without the UI.</summary>
public class EditorCommandTests
{
    /// <summary>A stand-in for the editor's history: apply now, undo/redo by snapshot actions, merge by key.</summary>
    private sealed class History : IDialogueHistory
    {
        private readonly List<(Action Apply, Action Revert, object? Key)> _done = [];
        private readonly List<(Action Apply, Action Revert, object? Key)> _undone = [];

        public int Count => _done.Count;

        public void Execute(Action apply, Action revert, object? mergeKey)
        {
            apply();
            _undone.Clear();
            if (mergeKey != null && _done.Count > 0 && Equals(_done[^1].Key, mergeKey))
            {
                _done[^1] = (apply, _done[^1].Revert, mergeKey);
                return;
            }
            _done.Add((apply, revert, mergeKey));
        }

        public void Undo()
        {
            var c = _done[^1];
            _done.RemoveAt(_done.Count - 1);
            c.Revert();
            _undone.Add(c);
        }

        public void Redo()
        {
            var c = _undone[^1];
            _undone.RemoveAt(_undone.Count - 1);
            c.Apply();
            _done.Add(c);
        }
    }

    [Fact]
    public void Adding_deleting_renaming_and_connecting_keep_the_graph_consistent()
    {
        var a = new DialogueAsset();
        var first = DialogueEdit.AddNode(a, DialogueNodeKind.Line);
        Assert.Equal("line", first);
        Assert.Equal("line", a.Start);                       // the first node becomes the start
        var second = DialogueEdit.AddNode(a, DialogueNodeKind.Line);
        Assert.Equal("line_2", second);
        var choice = DialogueEdit.AddNode(a, DialogueNodeKind.Choice, "ask");
        Assert.Equal(2, a.Nodes![2].Options!.Length);

        Assert.True(DialogueEdit.Connect(a, first, DialoguePortKind.Next, 0, choice));
        Assert.True(DialogueEdit.Connect(a, choice, DialoguePortKind.Option, 1, second));
        Assert.False(DialogueEdit.Connect(a, choice, DialoguePortKind.Option, 5, second));
        Assert.Equal(["1. Yes", "2. No", "(else)"], DialogueEdit.Ports(a.Nodes[2]).Select(p => p.Label));
        Assert.Equal(second, DialogueEdit.Ports(a.Nodes[2])[1].Target);

        Assert.True(DialogueEdit.RenameNode(a, choice, "question"));
        Assert.Equal("question", a.Nodes[0].Next);           // links follow the rename
        Assert.False(DialogueEdit.RenameNode(a, "question", "line"));  // taken
        Assert.False(DialogueEdit.RenameNode(a, "question", " "));
        Assert.True(DialogueEdit.RenameNode(a, first, "hello"));
        Assert.Equal("hello", a.Start);

        Assert.True(DialogueEdit.DeleteNode(a, second));
        Assert.Null(a.Nodes.Single(n => n.Id == "question").Options![1].Target); // links to it are cleared
        Assert.Equal(2, a.Nodes.Length);
        Assert.True(DialogueEdit.DeleteNode(a, "hello"));
        Assert.Null(a.Start);
        Assert.False(DialogueEdit.DeleteNode(a, "nope"));
    }

    [Fact]
    public void Options_cases_parameters_variables_and_keys()
    {
        var a = Asset(Choice("c", Option("A", null), Option("B", null)), Branch("b", null), Event("e", "go", null));
        Assert.Equal(2, DialogueEdit.AddOption(a, "c", "C"));
        Assert.True(DialogueEdit.MoveOption(a, "c", 2, -1));
        Assert.Equal(["A", "C", "B"], a.Nodes![0].Options!.Select(o => o.Text));
        Assert.False(DialogueEdit.MoveOption(a, "c", 0, -1));
        Assert.True(DialogueEdit.RemoveOption(a, "c", 0));
        Assert.Equal(-1, DialogueEdit.AddOption(a, "b"));    // not a choice
        Assert.Equal(0, DialogueEdit.AddCase(a, "b", "x > 1"));
        Assert.True(DialogueEdit.RemoveCase(a, "b", 0));
        Assert.Equal(0, DialogueEdit.AddParameter(a, "e", "\"item\""));
        Assert.True(DialogueEdit.RemoveParameter(a, "e", 0));

        Assert.Equal(0, DialogueEdit.AddVariable(a, "flag", DialogueVariableScope.Global, "false"));
        Assert.Equal(1, DialogueEdit.AddVariable(a, "flag", DialogueVariableScope.Global));
        Assert.Equal("flag2", a.Variables![1].Name);          // unique names
        Assert.True(DialogueEdit.SetVariable(a, 1, a.Variables[1] with { Scope = DialogueVariableScope.Actor }));
        Assert.True(DialogueEdit.RemoveVariable(a, 0));
        Assert.Equal("flag2", a.Variables!.Single().Name);

        var key = DialogueEdit.SuggestKey("talk/robot.dialogue.data.json", "c", 0);
        Assert.Equal("robot.c.1", key);
        Assert.True(DialogueEdit.SetUseKey(a, "c", 0, true, key));
        Assert.Equal("robot.c.1", a.Nodes[0].Options![0].Key);
        Assert.Equal("C", a.Nodes[0].Options![0].Text);       // the text stays as the fallback
        Assert.True(DialogueEdit.SetUseKey(a, "c", 0, false, key));
        Assert.Null(a.Nodes[0].Options![0].Key);
        Assert.True(DialogueEdit.ChangeKind(a, "e", DialogueNodeKind.Branch));
        Assert.Single(a.Nodes[2].Cases!);
    }

    [Fact]
    public void Layout_places_new_graphs_left_to_right_and_round_trips()
    {
        var a = Robot();
        var layout = new DialogueLayout();
        Assert.True(layout.EnsurePositions(a));
        Assert.False(layout.EnsurePositions(a));
        Assert.Equal(new Vector2(20, 20), layout.Get("hello"));
        Assert.True(layout.Get("check").X > layout.Get("hello").X);   // one column further along
        Assert.True(layout.Get("ask").X > layout.Get("check").X);
        var json = layout.ToJson();
        var back = DialogueLayout.FromJson(json);
        Assert.Equal(layout.Get("who"), back.Get("who"));
        Assert.Equal("robot.dialogue.layout.json", DialogueLayout.PathFor("robot.dialogue.data.json"));
        Assert.Equal(0, DialogueLayout.FromJson("{ broken").Count);
        a.Nodes = a.Nodes![..2];
        Assert.Equal(2, layout.Pruned(a).Count);
    }

    [Fact]
    public void The_document_edits_with_undo_saves_with_its_sidecar_and_reverts()
    {
        var dir = Path.Combine(Path.GetTempPath(), "yeti-dialogue-editor", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "robot.dialogue.data.json"), Robot().ToJson());
            using var t = TestApp.Create(new TestAppOptions { AssetDirectory = dir }, app => app.AddPlugin(new DialoguePlugin()));
            var data = t.Get<DataAssets>();
            using var doc = new DialogueDocument(data, t.Assets, "robot.dialogue.data.json");
            var history = new History();
            Assert.False(doc.IsDirty);
            var original = doc.Asset!;

            // A running conversation follows editor edits like a hot reload.
            var runner = t.Get<DialogueRunner>();
            var s = runner.Start(doc.Handle);

            doc.Edit(history, (a, _) => DialogueEdit.SetNode(a, "hello", (ref DialogueNode n) => n.Text = "Hi"), ("hello", "Text"));
            doc.Edit(history, (a, _) => DialogueEdit.SetNode(a, "hello", (ref DialogueNode n) => n.Text = "Hi!"), ("hello", "Text"));
            Assert.Equal(1, history.Count);                     // typing merges into one step
            Assert.Equal("Hi!", doc.Asset!.Nodes![0].Text);
            Assert.Equal("Hello, {player.name}.", original.Nodes![0].Text); // edits copy; the old version is intact
            Assert.True(doc.IsDirty);
            t.Step();
            Assert.Equal("Hi!", s.Line.Text);

            string? added = null;
            doc.Edit(history, (a, l) =>
            {
                added = DialogueEdit.AddNode(a, DialogueNodeKind.End);
                l.Set(added, new Vector2(500, 40));
            });
            Assert.Equal(new Vector2(500, 40), doc.Layout.Get(added!));
            history.Undo();
            Assert.Equal(-1, doc.Asset!.IndexOf(added));
            Assert.False(doc.Layout.TryGet(added!, out _));
            history.Undo();
            Assert.Same(original, doc.Asset);
            Assert.False(doc.IsDirty);
            history.Redo();
            Assert.Equal("Hi!", doc.Asset!.Nodes![0].Text);

            // A drag: one step for the whole move.
            doc.EnsureLayout();
            var before = doc.BeginLayoutChange();
            doc.Layout.Set("hello", new Vector2(1, 2));
            doc.Layout.Set("hello", new Vector2(3, 4));
            doc.EndLayoutChange(history, before, changed: true);
            Assert.Equal(2, history.Count);

            doc.Save();
            Assert.False(doc.IsDirty);
            var saved = File.ReadAllText(Path.Combine(dir, "robot.dialogue.data.json"));
            Assert.Contains("\"Text\": \"Hi!\"", saved);
            Assert.Contains("\"hello\": [", File.ReadAllText(Path.Combine(dir, "robot.dialogue.layout.json")));

            doc.Edit(history, (a, _) => DialogueEdit.DeleteNode(a, "who"));
            Assert.True(doc.IsDirty);
            doc.Revert();
            Assert.False(doc.IsDirty);
            Assert.True(doc.Asset!.IndexOf("who") >= 0);
            Assert.Equal(new Vector2(3, 4), doc.Layout.Get("hello"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void The_preview_plays_from_any_node_without_touching_the_game_s_variables()
    {
        var game = new DialogueRunner();
        game.Variables.SetGlobal("helped", true);
        var preview = new DialoguePreview();
        var asset = Robot();
        preview.Start(asset, null, game, copyGameVariables: false);
        preview.Advance();
        Assert.Equal(DialogueState.Choices, preview.Session!.State); // helped is false in the preview
        Assert.True(preview.Choose(1));
        Assert.True(preview.Runner!.Variables.GetGlobal("helped").AsBool);
        Assert.Contains("> I'll help.", preview.Transcript);
        Assert.Contains("[event give_quest(\"gear\", 2)]", preview.Transcript);
        Assert.Contains("npc: Thank you!", preview.Transcript);

        preview.Start(asset, null, game, copyGameVariables: true);
        preview.Advance();
        Assert.Equal("Thanks again.", preview.Session!.Line.Text);    // started from the game's flags
        game.Variables.Clear();
        Assert.True(preview.Runner!.Variables.GetGlobal("helped").AsBool); // a copy

        preview.Start(asset, "who", game, copyGameVariables: false);    // play from a node
        Assert.Equal("A robot.", preview.Session!.Line.Text);
        var edited = asset.Clone();
        edited.Nodes![asset.IndexOf("who")].Text = "A robot, edited.";
        preview.Follow(edited);
        Assert.Equal("A robot, edited.", preview.Session!.Line.Text);
        preview.Stop();
        Assert.Equal("[ended: stopped]", preview.Transcript[^1]);
    }
}

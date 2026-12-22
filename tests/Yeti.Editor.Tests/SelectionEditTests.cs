using System.Numerics;
using System.Reflection;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Scenes;
using Yeti.Scripting;
using Yeti.Transforms;

namespace Yeti.Editor.Tests;

/// <summary>A test script with a few kinds of fields.</summary>
public sealed class PatrolScript : Script
{
    /// <summary>Speed.</summary>
    public float Speed = 2f;

    /// <summary>Route.</summary>
    public Vector3[] Route = [];

    /// <summary>Label.</summary>
    public string Label = "guard";
}

/// <summary>Editing, copying and resetting components and scripts on several objects at once, without a window.</summary>
public sealed class SelectionEditTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly App _app;
    private readonly EditorState _state;
    private readonly AssetServer _assets;
    private readonly SelectionEdit _edit;

    public SelectionEditTests()
    {
        _app = new App(new AppConfig { Assets = new AssetConfig { Root = _dir.Path, HotReload = false } });
        _state = new EditorState(_app, new EditorConfig());
        _assets = _app.Resources.Get<AssetServer>();
        _edit = new SelectionEdit(_state, new EntityLabels(new ObjectIcons()), _state.Undo);
    }

    public void Dispose()
    {
        _assets.Dispose();
        _dir.Dispose();
    }

    private void Select(params Entity[] entities) // the last one is active
    {
        _state.Selected = default;
        foreach (var e in entities) _state.AddToSelection(e);
        _edit.Update();
    }

    private Entity Light(float intensity, float range, Vector3 at = default) => _app.World.CreateEntity(
        new Transform3D { Position = at, Rotation = Quaternion.Identity, Scale = Vector3.One }, new PointLight { Intensity = intensity, Range = range, Color = Color.White });

    /// <summary>What the inspector does when a widget changed the lead's component.</summary>
    private void Change<T>(Func<T, T> change, bool relative = false, FieldSpread? spread = null) where T : struct, IComponent
    {
        var info = ComponentInfo.For(typeof(T))!;
        object before = _edit.Lead.Get<T>(), after = change(_edit.Lead.Get<T>());
        _state.Undo.Execute(SelectionCommands.Edit(info, _edit.Targets, before, after, relative, spread, _assets, null, _edit.Key));
    }

    private static FieldSpread At<T>(string field, int parts = 0) => new(typeof(T).GetField(field)!, parts);

    private static Vector3 PositionOf(Entity e) => e.Get<Transform3D>().Position;

    [Fact]
    public void An_edit_changes_only_its_field_on_all_objects_in_one_step()
    {
        var all = new[] { Light(1, 10), Light(2, 20), Light(3, 30) };
        Select(all);
        Assert.True(_edit.IsMulti);
        Assert.Equal(all[2], _edit.Lead);
        Change<PointLight>(l => l with { Range = 5 });
        Assert.Equal([(1f, 5f), (2f, 5f), (3f, 5f)], all.Select(e => (e.Get<PointLight>().Intensity, e.Get<PointLight>().Range)));
        Assert.Equal(1, _state.Undo.Count);
        _state.Undo.Undo();
        Assert.Equal([10f, 20f, 30f], all.Select(e => e.Get<PointLight>().Range));
        _state.Undo.Redo();
        Assert.Equal(5f, all[0].Get<PointLight>().Range);
    }

    [Fact]
    public void Dragging_a_position_keeps_offsets_and_typing_one_axis_leaves_the_others()
    {
        var (a, b) = (Light(1, 1, new Vector3(1, 2, 3)), Light(1, 1, new Vector3(10, 20, 30)));
        Select(a, b);
        Change<Transform3D>(t => t with { Position = t.Position + new Vector3(2, 0, 0) }, relative: true);
        Change<Transform3D>(t => t with { Position = t.Position + new Vector3(3, 0, 0) }, relative: true); // the same drag, a frame later
        Assert.Equal((new Vector3(6, 2, 3), new Vector3(15, 20, 30)), (PositionOf(a), PositionOf(b)));
        Assert.Equal(1, _state.Undo.Count);
        _state.Undo.CloseMerge();
        Change<Transform3D>(t => t with { Position = t.Position with { Y = 7 } });
        Assert.Equal((new Vector3(6, 7, 3), new Vector3(15, 7, 30)), (PositionOf(a), PositionOf(b)));
        Assert.Equal(2, _state.Undo.Count);
        _state.Undo.Undo();
        _state.Undo.Undo();
        Assert.Equal((new Vector3(1, 2, 3), new Vector3(10, 20, 30)), (PositionOf(a), PositionOf(b)));
    }

    [Fact]
    public void Rotations_turn_together_when_dragged_and_match_one_axis_when_typed()
    {
        var (a, b) = (Light(1, 1), Light(1, 1));
        a.Get<Transform3D>().Rotation = FieldEditor.FromEulerDegrees(new Vector3(10, 40, 0));
        Select(a, b);
        Change<Transform3D>(t => t with { Rotation = FieldEditor.FromEulerDegrees(new Vector3(0, 30, 0)) }, relative: true);
        AssertAngles(new Vector3(10, 70, 0), a);
        _state.Undo.CloseMerge();
        Change<Transform3D>(t => t with { Rotation = FieldEditor.FromEulerDegrees(new Vector3(0, 90, 0)) });
        AssertAngles(new Vector3(10, 90, 0), a);

        static void AssertAngles(Vector3 expected, Entity e)
        {
            var angles = FieldEditor.ToEulerDegrees(e.Get<Transform3D>().Rotation);
            Assert.True(Vector3.Distance(expected, angles) < 0.01f, angles.ToString());
        }
    }

    [Fact]
    public void Differing_values_are_mixed_down_to_the_axis()
    {
        Select(Light(1, 10, new Vector3(1, 2, 3)), Light(1, 20, new Vector3(1, 5, 3)));
        var light = ComponentInfo.For(typeof(PointLight))!;
        var mixed = _edit.MixedOf(light)!;
        Assert.False(Field(light, mixed, nameof(PointLight.Intensity)).Any);
        Assert.True(Field(light, mixed, nameof(PointLight.Range)).Any);
        var transform = ComponentInfo.For(typeof(Transform3D))!;
        Assert.Equal(0b010, Field(transform, _edit.MixedOf(transform)!, nameof(Transform3D.Position)).Parts);
        Change<PointLight>(l => l with { Range = 5 });
        _edit.Update();
        Assert.False(_edit.MixedOf(light)!.Any);

        static MixedNode Field(ComponentInfo info, MixedNode node, string name) => node[Array.FindIndex(info.Type.GetFields(BindingFlags.Public | BindingFlags.Instance), f => f.Name == name)]!;
    }

    [Fact]
    public void A_value_the_active_object_already_has_can_be_given_to_all()
    {
        var (a, b) = (Light(1, 10, new Vector3(1, 2, 3)), Light(2, 20, new Vector3(4, 5, 6)));
        Select(a, b);
        Change<PointLight>(l => l, spread: At<PointLight>(nameof(PointLight.Range)));
        Assert.Equal((1f, 20f), (a.Get<PointLight>().Intensity, a.Get<PointLight>().Range));
        Change<Transform3D>(t => t, spread: At<Transform3D>(nameof(Transform3D.Position), parts: 0b100));
        Assert.Equal(new Vector3(1, 2, 6), PositionOf(a));
    }

    [Fact]
    public void Only_shared_components_show_and_adding_and_removing_covers_the_selection()
    {
        var (a, b) = (Light(1, 1), Light(2, 2));
        a.Add(new Decal());
        Select(b, a);
        Assert.DoesNotContain(_edit.Components, c => c.Type == typeof(Decal));
        Assert.Contains(_edit.Components, c => c.Type == typeof(PointLight));

        var decal = ComponentInfo.For(typeof(Decal))!;
        _state.Undo.Execute(SelectionCommands.Add(decal, _edit.Targets)!);
        Assert.True(a.Has<Decal>() && b.Has<Decal>());
        Assert.Null(SelectionCommands.Add(decal, _edit.Targets));
        _edit.Update();
        Assert.Contains(_edit.Components, c => c.Type == typeof(Decal));
        _state.Undo.Undo();
        Assert.True(a.Has<Decal>() && !b.Has<Decal>());

        _state.Undo.Execute(SelectionCommands.Remove(ComponentInfo.For(typeof(PointLight))!, _edit.Targets)!);
        Assert.False(a.Has<PointLight>() || b.Has<PointLight>());
        _state.Undo.Undo();
        Assert.Equal((1f, 2f), (a.Get<PointLight>().Intensity, b.Get<PointLight>().Intensity));
    }

    [Fact]
    public void Copied_values_paste_onto_all_and_a_reset_restores_the_defaults()
    {
        var (a, b, bare) = (Light(1, 1), Light(2, 2), _app.World.CreateEntity(new Transform3D()));
        var info = ComponentInfo.For(typeof(PointLight))!;
        var clipboard = new ValueClipboard(_assets);
        clipboard.Copy(info, Light(7, 70));
        Select(a, b, bare);
        _state.Undo.Execute(SelectionCommands.Put(info, _edit.Targets, clipboard.GetValue(), _assets));
        Assert.All(new[] { a, b, bare }, e => Assert.Equal((7f, 70f), (e.Get<PointLight>().Intensity, e.Get<PointLight>().Range)));
        _state.Undo.Undo();
        Assert.False(bare.Has<PointLight>());
        Assert.Equal(1f, a.Get<PointLight>().Range);

        Select(a, b);
        _state.Undo.Execute(SelectionCommands.Put(info, _edit.Targets, FieldEditor.NewOf(info.Type)!, _assets));
        Assert.Equal(new PointLight().Range, b.Get<PointLight>().Range);
        Assert.Equal(1, _state.Undo.Count);
    }

    [Fact]
    public void A_pasted_reference_to_a_deleted_entity_is_cleared()
    {
        var target = Light(1, 1);
        var from = _app.World.CreateEntity(new FollowTarget { Target = target });
        var clipboard = new ValueClipboard(_assets);
        clipboard.Copy(ComponentInfo.For(typeof(FollowTarget))!, from);
        Assert.Equal(target, ((FollowTarget)clipboard.GetValue()).Target);
        target.DeleteTree();
        Assert.Equal(default, ((FollowTarget)clipboard.GetValue()).Target);
    }

    [Fact]
    public void Lists_are_copied_per_object_not_shared()
    {
        var a = _app.World.CreateEntity(new PostProcess());
        var b = _app.World.CreateEntity(new PostProcess());
        Select(a, b);
        Change<PostProcess>(p => p with { Effects = [new PostEffect(default), new PostEffect(default)] });
        Assert.Equal(2, a.Get<PostProcess>().Effects!.Length);
        Assert.NotSame(a.Get<PostProcess>().Effects, b.Get<PostProcess>().Effects);
    }

    [Fact]
    public void Scripts_are_edited_together_by_class()
    {
        var runner = _state.Scripts!;
        var (a, b) = (Light(1, 1), Light(1, 1));
        runner.Add(a, new PatrolScript { Speed = 3 });
        runner.Add(b, new PatrolScript { Speed = 4, Label = "captain" });
        Select(a, b);
        var match = _edit.MatchScript(runner, 0)!;
        Assert.Equal([0, 0], match.Indices);
        Assert.True(match.Mixed.Any);

        var field = SerializedType.For(typeof(PatrolScript)).Find(nameof(PatrolScript.Speed))!;
        _state.Undo.Execute(SelectionCommands.EditScript(runner, _edit.Targets, match.Indices, typeof(PatrolScript), field, 4f, 9f, null, _assets, null, _edit.Key));
        Assert.Equal((9f, "guard"), (Of(a).Speed, Of(a).Label));
        Assert.Equal((9f, "captain"), (Of(b).Speed, Of(b).Label));
        _state.Undo.Undo();
        Assert.Equal((3f, 4f), (Of(a).Speed, Of(b).Speed));

        var defaults = SelectionCommands.ValuesOf(new PatrolScript());
        _state.Undo.Execute(SelectionCommands.PutScript(runner, _edit.Targets, match.Indices, typeof(PatrolScript), defaults, _assets)!);
        Assert.Equal((2f, "guard"), (Of(b).Speed, Of(b).Label));
        _state.Undo.Undo();
        Assert.Equal((4f, "captain"), (Of(b).Speed, Of(b).Label));

        PatrolScript Of(Entity e) => (PatrolScript)runner.GetScripts(e)[0]!;
    }

    [Fact]
    public void One_object_edits_as_before()
    {
        var a = Light(1, 1);
        Select(a);
        Assert.False(_edit.IsMulti);
        var info = ComponentInfo.For(typeof(PointLight))!;
        Assert.Null(_edit.MixedOf(info));
        Assert.IsType<SetComponentCommand>(SelectionCommands.Edit(info, _edit.Targets, a.Get<PointLight>(), new PointLight(), false, null, _assets, null, _edit.Key));
    }
}

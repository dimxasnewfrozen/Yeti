using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Scenes;
using Yeti.Scripting;

namespace Yeti.Editor.Tests;

/// <summary>Editing a linked prefab instance: what the history records, revert, apply, Play/Stop and reload, without a window.</summary>
public sealed class PrefabOverrideEditorTests : IDisposable
{
    private const string Prefab = """
        { "version": 1, "entities": [
          { "id": 1, "components": { "Yeti.Name": { "Value": "Lamp" }, "Yeti.Transforms.Transform3D": { "Position": [0, 0, 0] } } },
          { "id": 2, "parent": 1, "components": { "Yeti.Name": { "Value": "Bulb" }, "Yeti.Transforms.Transform3D": { "Position": [0, 1, 0] }, "Yeti.Graphics.PointLight": { "Color": "#FFFFFFFF", "Intensity": 1, "Range": 10 }, "yeti.scripts": { "Items": [{ "Type": "Yeti.Editor.Tests.PatrolScript" }] } } } ] }
        """;

    private readonly TempDir _dir = new();
    private readonly App _app;
    private readonly EditorState _state;
    private readonly Scenes.Scenes _scenes;
    private readonly string _file;
    private readonly List<string> _status = [];
    private Entity _root;

    public PrefabOverrideEditorTests()
    {
        _app = new App(new AppConfig { Assets = new AssetConfig { Root = _dir.Path, HotReload = false } });
        _state = new EditorState(_app, new EditorConfig());
        _scenes = _app.Resources.Get<Scenes.Scenes>();
        _file = Path.Combine(_dir.Path, "lamp.prefab.json");
        File.WriteAllText(_file, Prefab);
        _root = Place();
    }

    public void Dispose()
    {
        _app.Resources.Get<AssetServer>().Dispose();
        _dir.Dispose();
    }

    private Entity Place() => _scenes.Spawn(_scenes.Load("lamp.prefab.json"), _app.World, default, SpawnOptions.Linked | SpawnOptions.Authored);

    private Entity Lamp => _root.Children[0];
    private Entity Bulb => Lamp.Children[0];

    private void SetIntensity(float value, object? key = null)
    {
        var before = Bulb.Get<PointLight>();
        _state.Undo.Execute(new SetComponentCommand(Bulb, ComponentInfo.For(typeof(PointLight))!, before, before with { Intensity = value }, key));
    }

    private string[] Items(Entity root) => OverrideView.ItemsOf(root).Select(i => $"{i.Target} {i.Script ?? i.Component?.Split('.')[^1]} {i.Field} {i.Kind} {i.Value}").ToArray();

    private OverridePanel Panel() => new(_state, _state.Undo, new EntityLabels(new ObjectIcons()), _scenes, _app.Resources.Get<AssetServer>(), _status.Add);

    [Fact]
    public void Edits_undo_and_redo_keep_the_list_in_step_and_a_drag_counts_once_it_ends()
    {
        SetIntensity(5);
        Assert.Equal(["2 PointLight Intensity Set 5"], Items(_root));
        _state.Undo.Undo();
        Assert.Empty(Items(_root));
        _state.Undo.Redo();
        Assert.Equal(["2 PointLight Intensity Set 5"], Items(_root));

        SetIntensity(6, "drag");
        SetIntensity(7, "drag");
        Assert.Equal(["2 PointLight Intensity Set 5"], Items(_root));
        _state.Undo.CloseMerge();
        Assert.Equal(["2 PointLight Intensity Set 7"], Items(_root));

        _state.Undo.Execute(new RemoveComponentCommand(Bulb, ComponentInfo.For(typeof(PointLight))!));
        _state.Undo.Execute(new AddComponentCommand(Lamp, ComponentInfo.For(typeof(SpotLight))!, null));
        Assert.Equal(2, Items(_root).Length);
        Assert.Equal("2 PointLight  Remove ", Items(_root)[1]);
        _state.Undo.Undo();
        _state.Undo.Undo();
        Assert.Equal(["2 PointLight Intensity Set 7"], Items(_root));
        Assert.Equal(7, Bulb.Get<PointLight>().Intensity);
    }

    [Fact]
    public void Script_edits_are_recorded_through_the_live_script()
    {
        var runner = _app.Resources.Get<ScriptRunner>();
        runner.Sync();
        var script = SerializedType.For(typeof(PatrolScript));
        _state.Undo.Execute(new ScriptFieldCommand(runner, Bulb, 0, typeof(PatrolScript), script.Find("Speed")!, 2f, 8f, null));
        _state.Undo.CloseMerge();
        Assert.Equal(["2 Yeti.Editor.Tests.PatrolScript Speed Set { \"Value\": 8 }"], Items(_root)); // and no others, though the live script has every field

        Panel().Revert(Bulb, static _ => true);
        Assert.Equal(2f, runner.Get<PatrolScript>(Bulb)!.Speed);
        Assert.Empty(Items(_root));
        _state.Undo.Undo();
        Assert.Equal(8f, runner.Get<PatrolScript>(Bulb)!.Speed);
        Assert.Single(Items(_root));
    }

    [Fact]
    public void Apply_writes_the_prefab_for_every_instance_and_undo_gives_the_file_back()
    {
        var other = Place();
        SetIntensity(5);
        _state.Undo.Execute(new SetComponentCommand(Bulb, ComponentInfo.For(typeof(Name))!, Bulb.Get<Name>(), new Name("Mine"), null));
        _state.Selected = Bulb;
        var before = File.ReadAllText(_file);

        Panel().Apply(Bulb, o => o.Field == "Intensity");
        Assert.Contains("\"Intensity\": 5", File.ReadAllText(_file));
        Assert.Equal(["2 Name Value Set \"Mine\""], Items(_root));
        Assert.Equal(5, other.Children[0].Children[0].Get<PointLight>().Intensity);
        _state.ResolveSelection(_state.Undo);
        Assert.Equal(Bulb, _state.Selected); // the entity is a new one: the selection followed

        _state.Undo.Undo();
        Assert.Equal(before, File.ReadAllText(_file));
        Assert.Equal(2, Items(_root).Length);
        Assert.Equal((5f, 1f), (Bulb.Get<PointLight>().Intensity, other.Children[0].Children[0].Get<PointLight>().Intensity));
        _state.Undo.Undo(); // an edit from before the reload still finds its entity
        Assert.Equal("Bulb", Bulb.Get<Name>().Value);

        // A file changed by something else in between is left alone.
        _state.Undo.Redo();
        _state.Undo.Redo();
        File.AppendAllText(_file, "\n");
        _state.Undo.Undo();
        Assert.Contains("changed since", _status[^1]);
        Assert.Contains("\"Intensity\": 5", File.ReadAllText(_file));
    }

    [Fact]
    public void Play_and_stop_a_session_reload_and_make_local_keep_what_differs()
    {
        SetIntensity(5);
        _state.Play();
        Bulb.Get<PointLight>().Intensity = 99;
        _state.Stop();
        _root = Assert.Single(EditorState.CollectRoots(_app.World), e => e.Has<SceneLink>());
        Assert.Equal((5f, 1), (Bulb.Get<PointLight>().Intensity, Items(_root).Length));

        _state.SaveSession("session.scene.json");
        _state.RestoreSession("session.scene.json", dirty: true);
        _root = Assert.Single(EditorState.CollectRoots(_app.World), e => e.Has<SceneLink>());
        Assert.Equal((5f, 1), (Bulb.Get<PointLight>().Intensity, Items(_root).Length));

        _state.Undo.Execute(new MakeLocalCommand(_scenes, _root));
        Assert.Equal((5f, false), (Bulb.Get<PointLight>().Intensity, _root.Has<SceneOverrides>()));
        _state.Undo.Undo();
        Assert.Equal((5f, 1), (Bulb.Get<PointLight>().Intensity, Items(_root).Length));
    }

    [Fact]
    public void A_part_can_be_edited_but_not_moved_and_is_picked_after_its_instance()
    {
        var labels = new EntityLabels(new ObjectIcons());
        Assert.False(_state.IsReadOnly(Bulb, labels));
        Assert.True(_state.IsFixed(Bulb, labels));
        Assert.Equal(_root, Authoring.Selectable(Bulb));
        Assert.Equal(Bulb, Authoring.Selectable(Bulb, _root));
        Assert.Equal(Lamp, Authoring.Selectable(Lamp, Bulb));
        _state.SetSelection([Bulb]);
        var movable = new List<Entity>();
        _state.RootMost(movable, labels, move: true);
        Assert.Empty(movable);

        SetIntensity(5);
        var view = _state.Overrides!;
        view.Look(Bulb);
        Assert.Equal((SceneOverrideKind.Set, null), (view.KindOf("Yeti.Graphics.PointLight"), view.KindOf("Yeti.Name")));
        Assert.Equal(nameof(PointLight.Intensity), Assert.Single(Assert.Single(view.FieldsOf(ComponentInfo.For(typeof(PointLight))!.Meta))).Name);
        Assert.True(view.IsMarked(Bulb));
        Assert.False(view.IsMarked(Lamp));
        Assert.Equal("Bulb — PointLight: Intensity", Assert.Single(view.ListOf(_root, labels)).Label);
    }
}

/// <summary>Names as the inspector shows them.</summary>
public class FieldNamesTests
{
    [Theory]
    [InlineData("AmbientIntensity", "Ambient intensity")]
    [InlineData("_maxSpeed", "Max speed")]
    [InlineData("m_target", "Target")]
    [InlineData("UseHDR", "Use HDR")]
    [InlineData("HDRExposure", "HDR exposure")]
    [InlineData("MeshUVs", "Mesh UVs")]
    [InlineData("OffsetX", "Offset X")]
    [InlineData("Is2D", "Is 2D")]
    [InlineData("Uniform0", "Uniform 0")]
    [InlineData("Max3DLights", "Max 3D lights")]
    [InlineData("EntityIds", "Entity IDs")]
    [InlineData("LodBias", "LOD bias")]
    [InlineData("MaxFps", "Max FPS")]
    [InlineData("jump_height", "Jump height")]
    [InlineData("X", "X")]
    [InlineData("Radius", "Radius")]
    [InlineData("AIState", "AI state")]
    public void Code_names_read_as_words(string name, string shown) => Assert.Equal(shown, FieldNames.Readable(name));

    [Fact]
    public void Search_finds_both_spellings_and_the_tooltip_has_the_code_name()
    {
        Assert.True(FieldNames.Matches("MeshRenderer", "mesh ren"));
        Assert.True(FieldNames.Matches("MeshRenderer", "meshRen"));
        Assert.False(FieldNames.Matches("MeshRenderer", "light"));
        Assert.Equal("Intensity", FieldHints.For(typeof(PointLight).GetField("Intensity")).CodeName);
    }
}

/// <summary>What uses a material file.</summary>
public sealed class MaterialUseTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Users_are_found_in_the_scene_and_in_files_overrides_included()
    {
        var app = new App(new AppConfig { Assets = new AssetConfig { Root = _dir.Path, HotReload = false } });
        var assets = app.Resources.Get<AssetServer>();
        var materials = new Materials(assets, app.Resources.Get<DataAssets>());
        var bark = materials.Create("bark.material.json", new Material(Color.Green));
        var mesh = app.World.CreateEntity(new MeshRenderer(default, new Material(bark)));
        var model = app.World.CreateEntity(new ModelRenderer(default) { Materials = [new MaterialSlot(1, new Material(bark))] });
        var scatter = app.World.CreateEntity(new ScatterRenderer { Prototypes = [ScatterPrototype.ForMesh(default, new Material(bark))] });
        app.World.CreateEntity(new MeshRenderer(default, new Material(Color.Red)));
        Assert.Equal(new[] { mesh, model, scatter }.ToHashSet(), MaterialTools.UsersOf(app.World, bark.Id).ToHashSet());

        File.WriteAllText(Path.Combine(_dir.Path, "level.scene.json"), """
            { "version": 1, "entities": [
              { "id": 1, "components": { "Yeti.Graphics.MeshRenderer": { "Material": { "Shared": "bark.material.json" } } } },
              { "id": 2, "components": { "yeti.scene-link": { "Scene": "x.prefab.json" }, "yeti.scene-overrides": { "Items": [ { "Target": "1", "Component": "Yeti.Graphics.MeshRenderer", "Field": "Material.Shared", "Value": "bark.material.json" } ] } } } ] }
            """);
        var written = File.GetLastWriteTimeUtc(Path.Combine(_dir.Path, "level.scene.json"));
        var (file, count) = Assert.Single(AssetReferences.Find(_dir.Path, "bark.material.json", AssetReferences.FindFiles(_dir.Path)));
        Assert.Equal(("level.scene.json", 2), (Path.GetFileName(file), count));
        Assert.Equal(written, File.GetLastWriteTimeUtc(file));
        assets.Dispose();
    }
}

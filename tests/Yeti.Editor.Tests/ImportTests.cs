using System.Numerics;
using ImGuiNET;
using Yeti.Assets;
using Yeti.EditorApp;

namespace Yeti.Editor.Tests;

/// <summary>Selecting in the Assets panel and the Hierarchy with real mouse events, headless.</summary>
[Collection("imgui")] // one ImGui context at a time
public sealed class ClickAndDragTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly App _app;
    private readonly EditorState _state;
    private readonly nint _context;

    public ClickAndDragTests()
    {
        File.WriteAllText(_dir["tree.glb"], "x");
        _app = new App(new AppConfig { Assets = new AssetConfig { Root = _dir.Path, HotReload = false } });
        _state = new EditorState(_app, new EditorConfig());
        _app.Resources.Insert(new EditorExtensions());
        _context = ImGui.CreateContext();
        UiScaling.Setup(null);
        EditorTheme.Apply(dark: true);
        var io = ImGui.GetIO();
        unsafe { io.NativePtr->IniFilename = null; }
        io.DisplaySize = new Vector2(900, 500);
        io.DeltaTime = 1 / 60f;
    }

    public void Dispose()
    {
        ImGui.DestroyContext(_context);
        _app.Resources.Get<AssetServer>().Dispose();
        _dir.Dispose();
    }

    private static EditorPreferences Preferences(bool list)
    {
        var preferences = EditorPreferences.Load(null, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        preferences.AssetList = list;
        return preferences;
    }

    private static void Frame(Action draw)
    {
        ImGui.NewFrame();
        ImGui.SetNextWindowPos(Vector2.Zero);
        ImGui.SetNextWindowSize(new Vector2(500, 400));
        draw();
        ImGui.Render();
    }

    private static void Move(Vector2 to, Action draw)
    {
        ImGui.GetIO().AddMousePosEvent(to.X, to.Y);
        Frame(draw);
    }

    private static void Button(bool down, Action draw)
    {
        ImGui.GetIO().AddMouseButtonEvent(0, down);
        Frame(draw);
        Frame(draw);
    }

    private static void Click(Vector2 at, Action draw)
    {
        Move(at, draw);
        Button(true, draw);
        Button(false, draw);
    }

    /// <summary>Clicks its way over the window until something is selected, and returns where.</summary>
    private static Vector2 Find(Action draw, Func<bool> selected)
    {
        for (var i = 0; i < 3; i++) Frame(draw);
        for (var y = 30f; y < 380; y += 12)
        {
            var at = new Vector2(60, y);
            Click(at, draw);
            if (selected()) return at;
        }
        throw new InvalidOperationException("nothing in the window could be selected");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dragging_an_asset_does_not_select_it_and_a_click_does(bool list)
    {
        var assets = new AssetBrowser(_app, _state, static _ => { }, Preferences(list));
        var at = Find(assets.Draw, () => _state.SelectedAsset == "tree.glb");
        var entity = _app.World.CreateEntity(new Name("Tree"));
        _state.Selected = entity; // the inspector shows the entity again
        Assert.Null(_state.SelectedAsset);

        Move(at, assets.Draw);
        Button(true, assets.Draw);
        Assert.Null(_state.SelectedAsset); // pressed: it may become a drag
        Move(at + new Vector2(200, 60), assets.Draw);
        Move(at + new Vector2(700, 60), assets.Draw); // outside the panel, over a field of the inspector
        Assert.Equal("tree.glb", AssetBrowser.DraggedPath);
        Button(false, assets.Draw);
        Assert.Null(_state.SelectedAsset);
        Assert.Equal(entity, _state.Selected);

        Click(at, assets.Draw);
        Assert.Equal("tree.glb", _state.SelectedAsset);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dragging_an_entity_does_not_change_the_selection_and_a_click_does(bool searching)
    {
        var shown = _app.World.CreateEntity(new Name("Door"));
        var target = _app.World.CreateEntity(new Name("Key"));
        var hierarchy = new HierarchyPanel(_app, _state, _state.Undo, new EntityLabels(), static _ => { }) { SearchText = searching ? "Key" : "" };
        var at = Find(hierarchy.Draw, () => _state.Selected == target);
        _state.Selected = shown;

        Move(at, hierarchy.Draw);
        Button(true, hierarchy.Draw);
        Move(at + new Vector2(200, 60), hierarchy.Draw);
        Move(at + new Vector2(700, 60), hierarchy.Draw);
        Assert.Equal(target, HierarchyPanel.DraggedEntity);
        Assert.Equal(shown, _state.Selected);
        Button(false, hierarchy.Draw);
        Assert.Equal(shown, _state.Selected);

        Click(at, hierarchy.Draw);
        Assert.Equal(target, _state.Selected);
    }
}

/// <summary>Copying files from outside into the project (<see cref="ImportPlan"/>).</summary>
public sealed class ImportPlanTests : IDisposable
{
    private readonly TempDir _dir = new();

    public ImportPlanTests()
    {
        Directory.CreateDirectory(_dir["assets"]);
        Directory.CreateDirectory(_dir["from/textures"]);
        File.WriteAllText(_dir["from/tree.gltf"], """{ "buffers": [{ "uri": "tree.bin" }, { "uri": "data:application/octet-stream;base64,AA==" }], "images": [{ "uri": "textures/bark%20dark.png" }] }""");
        File.WriteAllText(_dir["from/tree.bin"], "bin");
        File.WriteAllText(_dir["from/textures/bark dark.png"], "png");
    }

    public void Dispose() => _dir.Dispose();

    private ImportPlan Plan(params string[] files) =>
        ImportPlan.Make(files.Select(f => _dir["from/" + f]), _dir["assets"], "models", static e => e is ".gltf" or ".glb" or ".obj" or ".png");

    private bool Has(string asset) => File.Exists(_dir["assets/" + asset]);

    [Fact]
    public void A_gltf_brings_its_buffers_and_textures_and_they_are_not_imported_twice()
    {
        var plan = Plan("tree.gltf", "tree.bin");
        Assert.Empty(plan.Refused); // the .bin came with the model
        Assert.Empty(plan.Conflicts());
        Assert.Equal(["models/tree.gltf"], plan.Copy(ImportConflict.Replace));
        Assert.True(Has("models/tree.bin") && Has("models/textures/bark dark.png"));
        Assert.Empty(Plan("tree.gltf").Conflicts()); // the same files again: nothing in the way
    }

    [Fact]
    public void An_obj_brings_its_materials_and_their_textures()
    {
        File.WriteAllText(_dir["from/rock.obj"], "mtllib rock.mtl\nv 0 0 0\n");
        File.WriteAllText(_dir["from/rock.mtl"], "newmtl a\nmap_Kd -s 1 1 1 rock.png\nmap_Bump missing.png\n");
        File.WriteAllText(_dir["from/rock.png"], "png");
        var plan = Plan("rock.obj");
        Assert.Contains(plan.Refused, static r => r.Why.Contains("missing.png")); // said, and imported anyway
        Assert.Equal(["models/rock.obj"], plan.Copy(ImportConflict.Replace));
        Assert.True(Has("models/rock.mtl") && Has("models/rock.png"));
    }

    [Fact]
    public void A_file_in_the_way_is_reported_and_replaced_or_kept_beside_the_new_one()
    {
        Directory.CreateDirectory(_dir["assets/models"]);
        File.WriteAllText(_dir["assets/models/tree.bin"], "the project's own");
        File.WriteAllText(_dir["assets/models/rock.glb"], "old");
        File.WriteAllText(_dir["from/rock.glb"], "new");
        Assert.Equal(["models/tree.bin", "models/rock.glb"], Plan("tree.gltf", "rock.glb").Conflicts());

        // A model with files of its own goes into a folder, so the names inside it still fit.
        Assert.Equal(["models/tree-2/tree.gltf", "models/rock-2.glb"], Plan("tree.gltf", "rock.glb").Copy(ImportConflict.KeepBoth));
        Assert.True(Has("models/tree-2/tree.bin") && Has("models/tree-2/textures/bark dark.png"));
        Assert.Equal("the project's own", File.ReadAllText(_dir["assets/models/tree.bin"]));

        Plan("rock.glb").Copy(ImportConflict.Replace);
        Assert.Equal("new", File.ReadAllText(_dir["assets/models/rock.glb"]));
    }

    [Theory]
    [InlineData("castle.blend", "Blender")]
    [InlineData("castle.fbx", ".glb")]
    [InlineData("castle.psd", "PNG")]
    [InlineData("castle.exe", "no use")]
    public void What_Yeti_cannot_load_is_refused_with_what_to_do(string file, string says)
    {
        File.WriteAllText(_dir["from/" + file], "x");
        var plan = Plan(file);
        Assert.Empty(plan.Items);
        Assert.Contains(says, Assert.Single(plan.Refused).Why);
    }

    [Fact]
    public void Folders_keep_their_shape_scripts_are_set_aside_and_project_files_stay_put()
    {
        File.WriteAllText(_dir["from/textures/Turner.cs"], "class Turner : Script { }");
        File.WriteAllText(_dir["assets/own.png"], "png");
        var plan = ImportPlan.Make([_dir["from/textures"], _dir["assets/own.png"]], _dir["assets"], "", static e => e == ".png");
        Assert.EndsWith("Turner.cs", Assert.Single(plan.Scripts));
        Assert.Equal(["textures/bark dark.png", "own.png"], plan.Copy(ImportConflict.KeepBoth));
        Assert.Single(Directory.GetFiles(_dir["assets"]));
    }
}

/// <summary>Creating, importing and finding script files (<see cref="ScriptSource"/>).</summary>
public sealed class ScriptSourceTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly YetiProject _project;

    public ScriptSourceTests()
    {
        Projects.Make(_dir["Game"]);
        _project = YetiProject.Load(_dir["Game"]);
    }

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void A_new_script_goes_into_the_scripts_folder_with_the_games_namespace_and_is_found_again()
    {
        var file = ScriptSource.Create(_project, "DoorOpener");
        Assert.Equal(Path.Combine(_dir["Game"], "Game.Shared", "Scripts", "DoorOpener.cs"), file);
        var text = File.ReadAllText(file);
        Assert.Contains("namespace Game;", text);
        Assert.Contains("override void OnStart()", text);
        Assert.Contains("override void OnUpdate()", text);
        Assert.Contains("public float Speed", text);
        Assert.Equal(["Game.DoorOpener"], ScriptSource.ScriptsIn(text));
        Assert.Throws<IOException>(() => ScriptSource.Create(_project, "DoorOpener")); // never written over
    }

    [Theory]
    [InlineData("")]
    [InlineData("2Doors")]
    [InlineData("Door Opener")]
    [InlineData("../Door")]
    [InlineData("class")]
    [InlineData("Entity")]
    [InlineData("Taken")]
    public void Names_that_cannot_be_a_class_are_refused(string name) =>
        Assert.NotNull(ScriptSource.CheckName(_project, name, static full => full == "Game.Taken"));

    [Fact]
    public void Good_names_pass_until_the_file_exists()
    {
        Assert.Null(ScriptSource.CheckName(_project, "Tür_2", static _ => false));
        ScriptSource.Create(_project, "Door");
        Assert.Contains("already", ScriptSource.CheckName(_project, "Door", static _ => false));
    }

    [Fact]
    public void Importing_copies_and_only_replaces_when_told()
    {
        File.WriteAllText(_dir["Fly.cs"], "namespace Other.Things;\npublic sealed class Fly : Yeti.Scripting.Script { }\npublic class NotOne { }");
        var copy = ScriptSource.Import(_project, _dir["Fly.cs"], replace: false);
        Assert.Equal(["Other.Things.Fly"], ScriptSource.ScriptsIn(File.ReadAllText(copy)));
        Assert.Throws<IOException>(() => ScriptSource.Import(_project, _dir["Fly.cs"], replace: false));
        ScriptSource.Import(_project, _dir["Fly.cs"], replace: true);
    }
}

/// <summary>Several edits as one undo step, which the Create menu uses (<see cref="UndoStack.AsOne"/>).</summary>
public sealed class OneStepTests
{
    [Fact]
    public void Edits_made_together_are_undone_and_redone_together_even_when_one_throws()
    {
        var world = new World();
        var undo = new UndoStack();
        var a = world.CreateEntity(new Name("a"));
        var info = ComponentInfo.For(typeof(Name))!;
        void Rename(string to) => undo.Execute(new SetComponentCommand(a, info, a.Get<Name>(), new Name(to), "same key"));
        undo.AsOne(() =>
        {
            Rename("b");
            undo.AsOne(() => Rename("c"));
            undo.Execute(SubtreeCommand.Created(world.CreateEntity(new Name("new"))));
        });
        Assert.Equal((1, 2), (undo.Count, world.Count));
        undo.Undo();
        Assert.Equal(("a", 1), (a.Get<Name>().Value, world.Count));
        undo.Redo();
        Assert.Equal(("c", 2), (a.Get<Name>().Value, world.Count));

        Assert.Throws<InvalidOperationException>(() => undo.AsOne(() =>
        {
            Rename("d");
            throw new InvalidOperationException();
        }));
        Assert.Equal(2, undo.Count); // what was done can be undone
        Rename("e"); // and the next edit is a step of its own
        Assert.Equal(3, undo.Count);
    }
}

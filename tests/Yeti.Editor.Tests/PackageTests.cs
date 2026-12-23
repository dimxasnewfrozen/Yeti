using System.Text.Json.Nodes;
using Yeti.EditorApp;

namespace Yeti.Editor.Tests;

/// <summary>The Packages panel's logic: what each package says about itself, and the edits it makes to a project.</summary>
public sealed class PackageTests
{
    private const string Shared = """
        <Project Sdk="Microsoft.NET.Sdk">
          <!-- Gameplay. -->
          <ItemGroup>
            <YetiReference Include="Yeti.Core" /> <!-- always -->
          </ItemGroup>

          <PropertyGroup><Foo>1</Foo></PropertyGroup>
        </Project>

        """;

    private const string Client = """
        <Project Sdk="Microsoft.NET.Sdk">
          <ItemGroup>
            <ProjectReference Include="../Game.Shared/Game.Shared.csproj" />
            <YetiReference Include="Yeti.Client" />
            <YetiReference Include="Yeti.Editor" Condition="'$(Configuration)' == 'Debug'" />
          </ItemGroup>
        </Project>
        """;

    private const string Server = """
        <Project Sdk="Microsoft.NET.Sdk">
          <ItemGroup>
            <ProjectReference Include="../Game.Shared/Game.Shared.csproj" />
          </ItemGroup>
        </Project>
        """;

    private const string Extra = """
        {
          "id": "extra", "name": "Extra", "summary": "x", "requires": ["physics3d"],
          "parts": [{ "package": "Yeti.Gameplay", "in": "shared", "plugin": "Yeti.Gameplay.GameplayPlugin" }]
        }
        """;

    private static YetiProject Make(TempDir dir, string shared = Shared, string client = Client, string? json = null)
    {
        Projects.Make(dir.Path, json ?? Projects.Json(server: "Game.Server/Game.Server.csproj"));
        Directory.CreateDirectory(dir["Game.Server"]);
        File.WriteAllText(dir["Game.Shared/Game.Shared.csproj"], shared);
        File.WriteAllText(dir["Game.Client/Game.Client.csproj"], client);
        File.WriteAllText(dir["Game.Server/Game.Server.csproj"], Server);
        return YetiProject.Load(dir.Path);
    }

    private static PackageProject Open(TempDir dir, params PackageInfo[] more) => new(YetiProject.Load(dir.Path), [.. PackageCatalog.Yeti, .. more]);

    private static PackageInfo Yeti(string id) => PackageCatalog.Yeti.Single(p => p.Id == id);

    private static Dictionary<string, string> Snapshot(TempDir dir) =>
        Directory.EnumerateFiles(dir.Path, "*", SearchOption.AllDirectories).ToDictionary(static f => f, File.ReadAllText);

    [Fact]
    public void Every_package_names_types_that_exist()
    {
        Assert.Equal(["2D physics", "3D physics", "AI", "Dialogue", "Gameplay", "Menus", "Navigation", "Networking", "Tiled maps"], PackageCatalog.Yeti.Select(p => p.Name));
        foreach (var package in PackageCatalog.Yeti)
        {
            Assert.True(File.Exists(Path.Combine(Repo.Root, "docs", "guides", package.Guide + ".md")), package.Id);
            foreach (var part in package.Parts)
            {
                Assert.True(File.Exists(Path.Combine(Repo.Root, "src", part.Package, part.Package + ".csproj")), part.Package);
                if (part.Plugin != null)
                {
                    var plugin = part.Find(part.Plugin);
                    Assert.True(plugin != null && typeof(IPlugin).IsAssignableFrom(plugin), part.Plugin);
                    Assert.NotNull(plugin.GetConstructor(Type.EmptyTypes));
                }
                foreach (var need in part.Needs) Assert.NotNull(Type.GetType(need));
                foreach (var name in part.Settings)
                {
                    var form = new SettingsForm(part.Find(name)!, part.Initial.GetValueOrDefault(name)?.ToJsonString());
                    Assert.Null(form.Error);
                    Assert.NotEmpty(global::Yeti.Scenes.SettingsSchema.For(form.Type).Meta.Fields);
                }
                foreach (var other in part.With) Assert.NotNull(Yeti(other));
            }
        }
    }

    [Fact]
    public void Adding_references_registers_and_records_a_package_and_removing_it_puts_everything_back()
    {
        using var dir = new TempDir();
        Make(dir);
        var before = Snapshot(dir);
        Assert.True(Open(dir).Add(Yeti("physics3d")).Apply());

        Assert.Equal(Shared.Replace("<!-- always -->", "<!-- always -->\n    <YetiReference Include=\"Yeti.Physics3D\" />"), File.ReadAllText(dir["Game.Shared/Game.Shared.csproj"]));
        Assert.Equal(Client, File.ReadAllText(dir["Game.Client/Game.Client.csproj"])); // it comes through the shared project
        var code = File.ReadAllText(dir["Game.Shared/YetiPackages.g.cs"]);
        Assert.Contains("ProjectPackages.Add<global::Yeti.Physics3D.Physics3DPlugin>();", code);
        Assert.False(File.Exists(dir["Game.Client/YetiPackages.g.cs"]));
        var json = File.ReadAllText(dir[YetiProject.FileName]);
        Assert.Contains("// comments and trailing commas are allowed", json);
        Assert.Contains("\"packages\": [", json);

        var packages = Open(dir);
        Assert.Equal(PackageState.Added, packages.StateOf(Yeti("physics3d")));
        Assert.False(packages.Sync().Apply()); // nothing left to do
        Assert.True(packages.Remove(Yeti("physics3d")).Apply());
        Assert.Equal(before, Snapshot(dir));
    }

    [Fact]
    public void Undo_puts_the_files_back_but_not_one_that_was_changed_since()
    {
        using var dir = new TempDir();
        Make(dir);
        var before = Snapshot(dir);
        var change = Open(dir).Add(Yeti("dialogue"));
        change.Apply();
        Assert.Empty(change.Undo());
        Assert.Equal(before, Snapshot(dir));

        change = Open(dir).Add(Yeti("dialogue"));
        change.Apply();
        File.AppendAllText(dir["Game.Shared/Game.Shared.csproj"], "<!-- mine -->");
        Assert.Equal([Path.GetFullPath(dir["Game.Shared/Game.Shared.csproj"])], change.Undo());
        Assert.EndsWith("<!-- mine -->", File.ReadAllText(dir["Game.Shared/Game.Shared.csproj"]));
    }

    [Fact]
    public void Client_and_editor_parts_go_into_the_client_project()
    {
        using var dir = new TempDir();
        Make(dir);
        Open(dir).Add(Yeti("dialogue")).Apply();
        var client = File.ReadAllText(dir["Game.Client/Game.Client.csproj"]);
        Assert.Contains("    <YetiReference Include=\"Yeti.Dialogue.Client\" />", client);
        Assert.Contains("    <YetiReference Include=\"Yeti.Dialogue.Editor\" Condition=\"'$(Configuration)' == 'Debug'\" />", client);
        var code = File.ReadAllText(dir["Game.Client/YetiPackages.g.cs"]);
        Assert.Contains("#if DEBUG\n        global::Yeti.ProjectPackages.Add<global::Yeti.Dialogue.Editor.DialogueEditorPlugin>(typeof(global::Yeti.Editor.EditorPlugin));\n#endif", code);
        Assert.Contains("Add<global::Yeti.Dialogue.DialogueUiPlugin>(typeof(global::Yeti.Dialogue.DialoguePlugin))", code);
        Assert.Equal(Server, File.ReadAllText(dir["Game.Server/Game.Server.csproj"]));
        Assert.Equal(["Yeti.Dialogue.Client", "Yeti.Dialogue.Editor"], Open(dir).PartsForEditor().Select(p => p.Package));
    }

    [Fact]
    public void Bridges_come_and_go_with_the_packages_they_join()
    {
        using var dir = new TempDir();
        Make(dir);
        string Csproj() => File.ReadAllText(dir["Game.Shared/Game.Shared.csproj"]);
        Open(dir).Add(Yeti("navigation")).Apply();
        Assert.DoesNotContain("Yeti.Navigation.Physics3D", Csproj());
        Open(dir).Add(Yeti("physics3d")).Apply();
        Assert.Contains("Yeti.Navigation.Physics3D", Csproj());
        Assert.Equal(["Yeti.Navigation.Physics3D", "Yeti.Physics3D"], Open(dir).AssembliesOnlyFor(Yeti("physics3d")).Order());
        Open(dir).Remove(Yeti("physics3d")).Apply();
        Assert.DoesNotContain("Physics3D", Csproj());
        Assert.Contains("Yeti.Navigation\"", Csproj());
    }

    [Fact]
    public void Several_packages_are_added_at_once_with_all_their_bridges()
    {
        using var dir = new TempDir();
        Make(dir);
        Open(dir).Add([Yeti("gameplay"), Yeti("physics3d"), Yeti("ai"), Yeti("navigation")]).Apply();
        var csproj = File.ReadAllText(dir["Game.Shared/Game.Shared.csproj"]);
        foreach (var name in (string[])["Yeti.Gameplay", "Yeti.Gameplay.Physics3D", "Yeti.Gameplay.AI", "Yeti.AI.Navigation", "Yeti.Navigation.Physics3D"]) Assert.Contains($"\"{name}\"", csproj);
        Assert.DoesNotContain("Physics2D", csproj);
        Assert.Contains("Yeti.Gameplay.Client", File.ReadAllText(dir["Game.Client/Game.Client.csproj"]));
        Assert.Contains("Yeti.Gameplay.Client", Open(dir).PartsForEditor().Select(p => p.Package));
    }

    [Fact]
    public void Required_packages_come_along_and_cant_be_removed_first()
    {
        using var dir = new TempDir();
        Make(dir);
        var extra = PackageCatalog.Parse(Extra);
        Assert.Equal(["physics3d", "extra"], Open(dir, extra).AddedWith(extra).Select(p => p.Id));
        Open(dir, extra).Add(extra).Apply();
        var packages = Open(dir, extra);
        Assert.Equal(PackageState.Added, packages.StateOf(Yeti("physics3d")));
        Assert.Equal([extra], packages.Dependents(Yeti("physics3d")));
        Assert.Equal(["extra"], Open(dir).Unknown.Select(e => e.Id)); // an editor without it keeps the entry
    }

    [Fact]
    public void A_package_added_in_code_keeps_its_references_and_only_gets_settings()
    {
        using var dir = new TempDir();
        Make(dir, Shared.Replace("Yeti.Core", "Yeti.Core;Yeti.Physics2D"));
        var packages = Open(dir);
        Assert.Equal(PackageState.InCode, packages.StateOf(Yeti("physics2d")));
        var before = Snapshot(dir);
        packages.SaveSettings(Yeti("physics2d"), new Dictionary<string, JsonObject?> { ["Yeti.Physics2D.Physics2DConfig"] = new() { ["SubSteps"] = 8 } }).Apply();
        var code = File.ReadAllText(dir["Game.Shared/YetiPackages.g.cs"]);
        Assert.Contains("""AddSettings<global::Yeti.Physics2D.Physics2DConfig>(""\"{"SubSteps":8}""\");""".Replace("\\", ""), code);
        Assert.DoesNotContain("Physics2DPlugin", code);
        Assert.Equal(PackageState.InCode, Open(dir).StateOf(Yeti("physics2d")));
        Assert.Contains("\"inCode\": true", File.ReadAllText(dir[YetiProject.FileName]));
        Open(dir).SaveSettings(Yeti("physics2d"), new Dictionary<string, JsonObject?> { ["Yeti.Physics2D.Physics2DConfig"] = null }).Apply();
        Assert.Equal(before, Snapshot(dir));
    }

    [Fact]
    public void Networking_names_the_game_on_both_sides()
    {
        using var dir = new TempDir();
        Make(dir);
        Open(dir).Add(Yeti("networking")).Apply();
        Assert.Contains("\"GameId\":\"Game\"", File.ReadAllText(dir["Game.Server/YetiPackages.g.cs"]));
        Assert.Contains("\"Address\":\"localhost\"", File.ReadAllText(dir["Game.Client/YetiPackages.g.cs"]));
        Assert.False(File.Exists(dir["Game.Shared/YetiPackages.g.cs"]));
        Assert.Equal(Server, File.ReadAllText(dir["Game.Server/Game.Server.csproj"])); // through the shared project
    }

    [Fact]
    public void A_hand_edited_project_file_is_followed_and_kept_as_written()
    {
        using var dir = new TempDir();
        Make(dir, json: Projects.Json().Replace("\"startupScene\"", "\"packages\": [ { \"id\":\"tiled\" } ], // maps\n  \"startupScene\""));
        var json = File.ReadAllText(dir[YetiProject.FileName]);
        Assert.True(Open(dir).Sync().Apply());
        Assert.Contains("Yeti.Tiled", File.ReadAllText(dir["Game.Shared/Game.Shared.csproj"]));
        Assert.True(File.Exists(dir["Game.Shared/YetiPackages.g.cs"]));
        Assert.Equal(json, File.ReadAllText(dir[YetiProject.FileName]));
    }

    [Fact]
    public void A_project_without_packages_is_left_alone()
    {
        using var dir = new TempDir();
        Make(dir);
        Assert.False(Open(dir).Sync().Apply());
    }

    [Fact]
    public void Someone_elses_file_with_the_generated_name_is_not_overwritten()
    {
        using var dir = new TempDir();
        Make(dir);
        File.WriteAllText(dir["Game.Shared/YetiPackages.g.cs"], "class Mine { }");
        Assert.False(Open(dir).Sync().Apply());
        Assert.Contains("isn't one it wrote", Assert.Throws<InvalidDataException>(() => Open(dir).Add(Yeti("tiled"))).Message);
    }

    [Theory]
    [InlineData("<PackageReference Include=\"Yeti.Core\" Version=\"1.2.0\" />", "<PackageReference Include=\"Yeti.AI\" Version=\"1.2.0\" />")]
    [InlineData("<ProjectReference Include=\"..\\..\\src\\Yeti.Core\\Yeti.Core.csproj\" />", "<ProjectReference Include=\"..\\..\\src\\Yeti.AI\\Yeti.AI.csproj\" />")]
    public void References_follow_the_projects_own_style(string reference, string expected)
    {
        var xml = $"<Project>\r\n\t<ItemGroup>\r\n\t\t{reference}\r\n\t</ItemGroup>\r\n</Project>";
        var like = ProjectFileText.References(xml).Single();
        var added = ProjectFileText.Add(xml, "Yeti.AI", like, "/x", "/x", null);
        Assert.Equal(xml.Replace(reference, reference + "\r\n\t\t" + expected), added);
        Assert.Equal(xml, ProjectFileText.Remove(added, "Yeti.AI"));
    }

    [Fact]
    public void A_project_with_no_references_gets_a_group_that_goes_with_the_last_one()
    {
        const string xml = "<Project Sdk=\"Microsoft.NET.Sdk\">\n</Project>\n";
        var like = ProjectFileText.References(Shared).Single();
        var added = ProjectFileText.Add(xml, "Yeti.AI", like, "/x", "/y", null);
        Assert.Equal("<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n    <YetiReference Include=\"Yeti.AI\" />\n  </ItemGroup>\n</Project>\n", added);
        Assert.Equal(xml, ProjectFileText.Remove(added, "Yeti.AI"));
    }

    [Theory]
    [InlineData("{\n  \"a\": 1 // one\n}\n", "{\n  \"a\": 1, // one\n  \"p\": [1, 2]\n}\n")]
    [InlineData("{\n  \"a\": 1, // one\n}\n", "{\n  \"a\": 1, // one\n  \"p\": [1, 2],\n}\n")]
    [InlineData("{ \"a\": 1 }", "{ \"a\": 1,\n  \"p\": [1, 2]\n}")]
    [InlineData("{\n  \"p\": 3, /* é */\n  \"a\": 1\n}", "{\n  \"p\": [1, 2], /* é */\n  \"a\": 1\n}")]
    public void A_json_property_is_set_in_place(string json, string expected) =>
        Assert.Equal(expected, JsonText.Set(json, "p", new JsonArray(1, 2)));

    [Fact]
    public void The_uses_of_a_package_are_found_in_assets_and_code()
    {
        using var dir = new TempDir();
        var project = Make(dir);
        File.WriteAllText(dir["assets/levels/one.scene.json"], "{ \"entities\": [ {\n \"components\": { \"Yeti.Physics3D.RigidBody3D\": {}, \"Yeti.Name\": {} } } ] }");
        File.WriteAllText(dir["assets/map.tmx"], "<map/>");
        File.WriteAllText(dir["Game.Shared/A.cs"], "// Yeti.Physics3D\nusing System;\nusing Yeti.Physics3D;\n");
        Directory.CreateDirectory(dir["Game.Shared/obj"]);
        File.WriteAllText(dir["Game.Shared/obj/B.cs"], "using Yeti.Physics3D;");
        var uses = PackageUsage.Find(project, [typeof(global::Yeti.Physics3D.RigidBody3D).Assembly], [".tmx"]);
        Assert.Equal([new("assets/levels/one.scene.json", 2, "RigidBody3D"), new("assets/map.tmx", 0, "its own file type"), new("Game.Shared/A.cs", 3, "Yeti.Physics3D")], uses);
    }

    [Fact]
    public void The_form_shows_property_ranges_and_help_and_refuses_what_the_plugin_refuses()
    {
        var form = new SettingsForm(typeof(global::Yeti.Physics3D.Physics3DConfig), """{ "SubSteps": 8 }""");
        var config = (global::Yeti.Physics3D.Physics3DConfig)form.Value;
        Assert.Equal(8, config.SubSteps);
        var schema = global::Yeti.Scenes.SettingsSchema.For(form.Type);
        var hints = FieldHints.For(schema.Meta.ByName["SleepThreshold"].Field);
        Assert.Equal((0d, "SleepThreshold"), (hints.Min, hints.CodeName));
        Assert.StartsWith("How slow a body must move to start falling asleep", hints.Tooltip);
        Assert.True(hints.IsShown(config));
        config.EnableSleep = false;
        Assert.False(hints.IsShown(config));
        Assert.Equal("Sub steps", FieldEditor.LabelOf(schema.Meta.ByName["SubSteps"].Field));

        Assert.Null(PackageHost.Problem(typeof(global::Yeti.Physics3D.Physics3DPlugin), config));
        config.ContactEndDistance = 0;
        Assert.Contains("ContactEndDistance", PackageHost.Problem(typeof(global::Yeti.Physics3D.Physics3DPlugin), config));
        Assert.DoesNotContain(global::Yeti.Scenes.SettingsSchema.For(typeof(global::Yeti.Net.NetServerConfig)).Children, c => c.Name == "Security"); // keys don't belong in a form
    }

    [Fact]
    public void Build_errors_are_kept_short_for_the_panel()
    {
        var log = new OutputLog { EchoToConsole = false };
        log.Add(@"C:\g\A.csproj : error NU1101: Unable to find package Yeti.AI. No packages exist with this id [C:\g\A.csproj]");
        log.Add(@"C:\g\A.cs(3,4): error CS0246: The type 'X' could not be found [C:\g\A.csproj]");
        Assert.Equal(["NU1101: Unable to find package Yeti.AI. No packages exist with this id", "CS0246: The type 'X' could not be found"], log.ErrorTexts());
        log.ResetErrorCount();
        Assert.Empty(log.ErrorTexts());
    }
}

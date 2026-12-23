using Yeti.EditorApp;

namespace Yeti.Editor.Tests;

/// <summary>A minimal valid project folder on disk.</summary>
internal static class Projects
{
    public static string Make(string folder, string? json = null)
    {
        Directory.CreateDirectory(Path.Combine(folder, "Game.Shared"));
        Directory.CreateDirectory(Path.Combine(folder, "assets", "levels"));
        Directory.CreateDirectory(Path.Combine(folder, "Game.Client"));
        File.WriteAllText(Path.Combine(folder, "Game.Shared", "Game.Shared.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(folder, "Game.Client", "Game.Client.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(folder, "assets", "main.scene.json"), "{}");
        File.WriteAllText(Path.Combine(folder, YetiProject.FileName), json ?? Json());
        return Path.Combine(folder, YetiProject.FileName);
    }

    public static string Json(string gameplay = "Game.Shared/Game.Shared.csproj", string assets = "assets", string? scene = "main.scene.json",
        string? client = "Game.Client/Game.Client.csproj", string? server = null, string? editorProject = null)
    {
        static string Str(string? s) => s == null ? "null" : System.Text.Json.JsonSerializer.Serialize(s);
        var editor = editorProject == null ? "" : $", \"editorPlugins\": {{ \"project\": {Str(editorProject)}, \"types\": [\"Game.Editor.P\"] }}";
        return $$"""
            {
              // comments and trailing commas are allowed
              "name": "Game",
              "gameplayProject": {{Str(gameplay)}},
              "gamePlugin": "Game.GamePlugin",
              "assets": {{Str(assets)}},
              "startupScene": {{Str(scene)}},
              "clientProject": {{Str(client)}},
              "serverProject": {{Str(server)}}{{editor}},
            }
            """;
    }
}

/// <summary><c>yeti.project.json</c> paths must stay inside the project folder (README "The project file").</summary>
public sealed class ProjectPathTests
{
    [Fact]
    public void A_valid_project_loads_from_its_folder_or_its_file()
    {
        using var dir = new TempDir();
        var file = Projects.Make(dir["Game"]);
        var byFolder = YetiProject.Load(dir["Game"]);
        var byFile = YetiProject.Load(" \"" + file + "\" "); // pasted with quotes and spaces
        Assert.Equal(file, byFolder.FilePath);
        Assert.Equal(file, byFile.FilePath);
        Assert.Equal(Path.Combine(dir["Game"], "Game.Shared", "Game.Shared.csproj"), byFolder.GameplayProjectPath);
        Assert.Equal(byFolder.GameplayProjectPath, byFolder.BuildProjectPath);
        Assert.Equal(Path.Combine(dir["Game"], ".yeti"), byFolder.StateDirectory);
    }

    [Fact]
    public void A_missing_or_broken_project_file_says_so()
    {
        using var dir = new TempDir();
        Assert.Throws<FileNotFoundException>(() => YetiProject.Load(dir.Path));
        File.WriteAllText(dir[YetiProject.FileName], "{ not json");
        Assert.Contains("not valid JSON", Assert.Throws<InvalidDataException>(() => YetiProject.Load(dir.Path)).Message);
    }

    public static TheoryData<string, string> Outside()
    {
        var abs = OperatingSystem.IsWindows() ? @"C:\Windows\System32\x.csproj" : "/etc/x.csproj";
        return new TheoryData<string, string>
        {
            { Projects.Json(gameplay: "../Other/Other.csproj"), "gameplayProject" },
            { Projects.Json(gameplay: "Game.Shared/../../Other.csproj"), "gameplayProject" },
            { Projects.Json(gameplay: abs), "gameplayProject" },
            { Projects.Json(gameplay: "../GameEvil/Game.Shared.csproj"), "gameplayProject" }, // a sibling whose name starts the same
            { Projects.Json(assets: ".."), "assets" },
            { Projects.Json(assets: "../assets"), "assets" },
            { Projects.Json(client: "../Client/Client.csproj"), "clientProject" },
            { Projects.Json(server: "../../Server/Server.csproj"), "serverProject" },
            { Projects.Json(editorProject: "../Editor/Editor.csproj"), "editorPlugins.project" },
        };
    }

    [Theory]
    [MemberData(nameof(Outside))]
    public void Paths_that_leave_the_project_folder_are_refused(string json, string key)
    {
        using var dir = new TempDir();
        Projects.Make(dir["Game"], json);
        var e = Assert.Throws<InvalidDataException>(() => YetiProject.Load(dir["Game"]));
        Assert.Contains($"\"{key}\"", e.Message);
        Assert.Contains("outside the project folder", e.Message);
    }

    [Theory]
    [InlineData("../main.scene.json")]
    [InlineData("levels/../../yeti.project.json")]
    public void A_startup_scene_outside_the_asset_folder_is_refused(string scene)
    {
        using var dir = new TempDir();
        Projects.Make(dir["Game"], Projects.Json(scene: scene));
        Assert.Contains("\"startupScene\"", Assert.Throws<InvalidDataException>(() => YetiProject.Load(dir["Game"])).Message);
    }

    [Theory]
    [InlineData("levels/../main.scene.json")]
    [InlineData("levels/one.scene.json")]
    public void Paths_that_stay_inside_are_fine(string scene)
    {
        using var dir = new TempDir();
        Projects.Make(dir["Game"], Projects.Json(scene: scene, gameplay: "Game.Client/../Game.Shared/Game.Shared.csproj"));
        Assert.NotNull(YetiProject.Load(dir["Game"]));
    }

    [Fact]
    public void A_link_inside_the_project_that_points_out_of_it_is_refused()
    {
        using var dir = new TempDir();
        Projects.Make(dir["Game"], Projects.Json(assets: "linked"));
        var outside = Directory.CreateDirectory(dir["outside-assets"]).FullName;
        try { Directory.CreateSymbolicLink(Path.Combine(dir["Game"], "linked"), outside); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("Creating symbolic links needs Developer Mode or admin rights on Windows: " + e.Message);
        }
        var error = Assert.Throws<InvalidDataException>(() => YetiProject.Load(dir["Game"]));
        Assert.Contains("is a link to", error.Message);
    }

    [Fact]
    public void Missing_pieces_are_named()
    {
        using var dir = new TempDir();
        Projects.Make(dir["Game"], Projects.Json(client: "Nope/Nope.csproj"));
        Assert.Contains("client project", Assert.Throws<InvalidDataException>(() => YetiProject.Load(dir["Game"])).Message);
        Projects.Make(dir["Game2"], Projects.Json(editorProject: "Game.Client/Game.Client.csproj").Replace("[\"Game.Editor.P\"]", "[]"));
        Assert.Contains("\"types\"", Assert.Throws<InvalidDataException>(() => YetiProject.Load(dir["Game2"])).Message);
    }
}

/// <summary>The hub's trust prompt answers, kept in <c>trusted.json</c> (README "Hub").</summary>
[Collection(ProcessStateCollection.Name)]
public sealed class TrustTests : IDisposable
{
    private readonly TempDir _data = new();
    private readonly TempDir _projects = new();

    public TrustTests() => EditorPaths.UserDirectoryOverride = _data.Path;

    public void Dispose()
    {
        EditorPaths.UserDirectoryOverride = null;
        _data.Dispose();
        _projects.Dispose();
    }

    private YetiProject Project(string name)
    {
        Projects.Make(_projects[name]);
        return YetiProject.Load(_projects[name]);
    }

    [Fact]
    public void Trust_is_remembered_across_loads()
    {
        var a = Project("A");
        var b = Project("B");
        Assert.False(TrustedProjects.Load().IsTrusted(a));

        TrustedProjects.Load().Trust(a);
        Assert.True(File.Exists(Path.Combine(_data.Path, "trusted.json")));
        var reloaded = TrustedProjects.Load(); // a new editor process
        Assert.True(reloaded.IsTrusted(a));
        Assert.False(reloaded.IsTrusted(b));

        reloaded.Trust(a); // no duplicates
        reloaded.Trust(b.Directory + Path.DirectorySeparatorChar); // a folder, with a trailing separator
        var json = File.ReadAllText(Path.Combine(_data.Path, "trusted.json"));
        Assert.Equal(2, System.Text.Json.JsonSerializer.Deserialize<List<string>>(json)!.Count);
        Assert.True(TrustedProjects.Load().IsTrusted(b));
    }

    [Fact]
    public void Trust_covers_one_folder_not_its_parent_children_or_siblings()
    {
        var parent = Project("P");
        Projects.Make(_projects[Path.Combine("P", "Child")]);
        var child = YetiProject.Load(_projects[Path.Combine("P", "Child")]);
        var sibling = Project("P2");
        var trusted = TrustedProjects.Load();
        trusted.Trust(parent);
        Assert.False(trusted.IsTrusted(child));
        Assert.False(trusted.IsTrusted(sibling));
    }

    [Fact]
    public void Folder_names_compare_like_the_file_system()
    {
        var a = Project("CaseGame");
        var trusted = TrustedProjects.Load();
        trusted.Trust(a.Directory.ToUpperInvariant());
        // Windows and macOS file systems ignore case; Linux doesn't.
        Assert.Equal(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), trusted.IsTrusted(a));
    }

    [Fact]
    public void An_unreadable_trust_file_trusts_nothing_and_is_replaced_on_the_next_answer()
    {
        var a = Project("A");
        File.WriteAllText(Path.Combine(_data.Path, "trusted.json"), "{ broken");
        var trusted = TrustedProjects.Load();
        Assert.False(trusted.IsTrusted(a));
        trusted.Trust(a);
        Assert.True(TrustedProjects.Load().IsTrusted(a));
    }

    [Fact]
    public void Recent_projects_keep_the_newest_first_without_duplicates()
    {
        var recent = RecentProjects.Load();
        var a = Project("A");
        var b = Project("B");
        recent.Touch(a);
        recent.Touch(b);
        recent.Touch(a);
        var reloaded = RecentProjects.Load();
        Assert.Equal([a.FilePath, b.FilePath], reloaded.Entries.Select(e => e.Path));
        for (var i = 0; i < RecentProjects.Max + 3; i++) reloaded.Touch(Project("R" + i));
        Assert.Equal(RecentProjects.Max, RecentProjects.Load().Entries.Count);
    }

    [Fact]
    public void The_data_folder_follows_YETI_EDITOR_DATA_when_it_is_a_full_path()
    {
        EditorPaths.UserDirectoryOverride = null;
        var before = Environment.GetEnvironmentVariable(EditorPaths.UserDirectoryVariable);
        try
        {
            Environment.SetEnvironmentVariable(EditorPaths.UserDirectoryVariable, _data["env"]);
            Assert.Equal(_data["env"], EditorPaths.UserDirectory);
            Assert.True(Directory.Exists(_data["env"]));
            Environment.SetEnvironmentVariable(EditorPaths.UserDirectoryVariable, "relative");
            Assert.NotEqual("relative", EditorPaths.UserDirectory);
            Assert.EndsWith(Path.Combine("Yeti", "editor"), EditorPaths.UserDirectory);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EditorPaths.UserDirectoryVariable, before);
            EditorPaths.UserDirectoryOverride = _data.Path;
        }
    }
}

/// <summary>Game &gt; Add Tests.</summary>
public sealed class GameTestsTests
{
    [Fact]
    public void It_makes_a_test_project_beside_the_game_and_adds_it_to_the_solution()
    {
        using var dir = new TempDir();
        Projects.Make(dir.Path);
        File.WriteAllText(dir["Game.slnx"], """
            <Solution>
              <Project Path="Game.Client/Game.Client.csproj" />
            </Solution>
            """);
        var project = YetiProject.Load(dir.Path);
        var test = GameTests.Create(project);
        Assert.Equal(Path.GetFullPath(dir["Game.Tests/GameTests.cs"]), Path.GetFullPath(test));
        var csproj = File.ReadAllText(GameTests.PathFor(project));
        Assert.Contains("""<ProjectReference Include="../Game.Shared/Game.Shared.csproj" />""", csproj);
        Assert.Contains("""Include="../assets/**/*" """.TrimEnd(), csproj);
        Assert.Contains("AddPlugin<Game.GamePlugin>()", File.ReadAllText(test));
        var paths = System.Xml.Linq.XDocument.Load(dir["Game.slnx"]).Root!.Elements("Project").Select(static p => (string?)p.Attribute("Path"));
        Assert.Equal(["Game.Client/Game.Client.csproj", "Game.Tests/Game.Tests.csproj"], paths);
    }
}

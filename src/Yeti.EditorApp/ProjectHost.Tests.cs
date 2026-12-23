using System.Xml.Linq;

namespace Yeti.EditorApp;

/// <summary>
/// Game &gt; Add Tests: a test project beside the game's, with a first test that runs the first scene; and Run Tests, which shows
/// the result in Output. The project is the game's own from then on.
/// </summary>
internal sealed partial class ProjectHost
{
    private void DrawTestMenuItems()
    {
        var project = GameTests.PathFor(_project);
        if (!File.Exists(project))
        {
            if (ImGuiNET.ImGui.MenuItem("Add Tests")) AddTests();
            if (ImGuiNET.ImGui.IsItemHovered()) ImGuiNET.ImGui.SetTooltip("Make a test project for the game, with a first test.");
        }
        else if (ImGuiNET.ImGui.MenuItem("Run Tests", "", false, !_runBusy && !Publishing)) RunTests(project);
    }

    private void AddTests()
    {
        try
        {
            var test = GameTests.Create(_project);
            _log.Add($"Made {test}: Game > Run Tests runs it.");
            _context?.SetStatus($"Made {Path.GetRelativePath(_project.Directory, test)}. Game > Run Tests runs it.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _context?.SetStatus("Could not add tests: " + e.Message);
        }
    }

    private void RunTests(string project)
    {
        _runBusy = true;
        _state.ShowPanel("Output");
        _ = Task.Run(async () =>
        {
            try
            {
                _pendingStatus = "Building the tests...";
                if (await Dotnet.BuildAsync(project, _log) != 0) { _pendingStatus = "The tests don't build: see Output"; return; }
                _pendingStatus = "Running the tests...";
                _pendingStatus = await Dotnet.RunAsync(Path.GetDirectoryName(project)!, _log, "run", "--no-build", "--project", project) == 0
                    ? "All tests passed" : "Some tests failed: see Output";
            }
            finally { _runBusy = false; }
        });
    }
}

/// <summary>Writes a game's test project.</summary>
internal static class GameTests
{
    private const string XunitVersion = "4.0.4";

    /// <summary>Where the tests of a project are, or would be: <c>MyGame.Tests/MyGame.Tests.csproj</c>.</summary>
    public static string PathFor(YetiProject project)
    {
        var name = NameOf(project) + ".Tests";
        return Path.Combine(project.Directory, name, name + ".csproj");
    }

    private static string NameOf(YetiProject project)
    {
        var name = Path.GetFileNameWithoutExtension(project.GameplayProjectPath);
        return name.EndsWith(".Shared", StringComparison.Ordinal) ? name[..^".Shared".Length] : name;
    }

    /// <summary>Makes the project and its first test, adds it to the solution, and returns the test file.</summary>
    public static string Create(YetiProject project)
    {
        var path = PathFor(project);
        var folder = Path.GetDirectoryName(path)!;
        var plugin = project.GamePlugin; // Forest.ForestPlugin
        var space = plugin.LastIndexOf('.') is > 0 and var dot ? plugin[..dot] : NameOf(project);
        Directory.CreateDirectory(folder);
        File.WriteAllText(path, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <!-- The game's tests, without a window: Game > Run Tests in YetiEditor, or dotnet run. -->
              <PropertyGroup>
                <OutputType>Exe</OutputType>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="{Path.GetRelativePath(folder, project.GameplayProjectPath).Replace(Path.DirectorySeparatorChar, '/')}" />
                <YetiReference Include="Yeti.Testing" />
                <PackageReference Include="xunit.v3" Version="{XunitVersion}" />
              </ItemGroup>
              <ItemGroup>
                <None Include="{Path.GetRelativePath(folder, project.AssetsPath).Replace(Path.DirectorySeparatorChar, '/')}/**/*" LinkBase="assets" CopyToOutputDirectory="PreserveNewest" />
              </ItemGroup>
            </Project>

            """);
        var test = Path.Combine(folder, "GameTests.cs");
        File.WriteAllText(test, $$"""
            using Xunit;
            using Yeti;
            using Yeti.Testing;

            namespace {{space}}.Tests;

            /// <summary>Tests of the game's rules. They run without a window, and time only passes when a test says so.</summary>
            public class GameTests
            {
                /// <summary>The game with its first scene, as it is after the first step.</summary>
                private static TestApp Start()
                {
                    var assets = Path.Combine(AppContext.BaseDirectory, "assets");
                    var test = TestApp.Create(new TestAppOptions { AssetDirectory = assets }, app => app.AddPlugin<{{plugin}}>());
                    test.SpawnAll(test.Scenes.Load("{{project.StartupScene ?? "main.scene.json"}}"));
                    return test.Step();
                }

                [Fact]
                public void The_first_scene_runs()
                {
                    using var test = Start();
                    test.StepSeconds(1);
                    test.Log.AssertNoErrors();
                }
            }

            """);
        AddToSolution(project, path);
        return test;
    }

    private static void AddToSolution(YetiProject project, string path)
    {
        if (Directory.GetFiles(project.Directory, "*.slnx") is not [var solution]) return;
        var xml = File.ReadAllText(solution);
        var entry = Path.GetRelativePath(project.Directory, path).Replace(Path.DirectorySeparatorChar, '/');
        var end = xml.LastIndexOf("</Solution>", StringComparison.Ordinal);
        if (end < 0 || XDocument.Parse(xml).Descendants("Project").Any(p => (string?)p.Attribute("Path") == entry)) return;
        File.WriteAllText(solution, xml[..end] + $"  <Project Path=\"{entry}\" />\n" + xml[end..]);
    }
}

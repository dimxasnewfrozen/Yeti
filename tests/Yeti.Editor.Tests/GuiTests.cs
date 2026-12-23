using System.Runtime.InteropServices;

namespace Yeti.Editor.Tests;

/// <summary>
/// Whether the GUI tests run: they open windows and need OpenGL 3.3, so only with <c>YETI_GUI_TESTS=1</c> (CI's
/// <c>editor</c> job sets it under <c>xvfb-run</c> with Mesa's software renderer).
/// </summary>
public static class Gui
{
    public static bool Enabled => Environment.GetEnvironmentVariable("YETI_GUI_TESTS") == "1";

    /// <summary>Scales every GUI timeout (CI's software renderer is slower): <c>YETI_GUI_TIMEOUT_SCALE</c>, default 1.</summary>
    public static double TimeoutScale =>
        double.TryParse(Environment.GetEnvironmentVariable("YETI_GUI_TIMEOUT_SCALE"), System.Globalization.CultureInfo.InvariantCulture, out var s) && s > 0 ? s : 1;

    public static TimeSpan Timeout(double seconds) => TimeSpan.FromSeconds(seconds * TimeoutScale);

    public static string CurrentRid =>
        (OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux") + "-" + RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
}

/// <summary>GUI tests run one at a time: they compete for the display, the CPU and the engine's build output.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GuiCollection
{
    public const string Name = "gui";
}

/// <summary>
/// The editor self-checks (tools/Yeti.Editor.Checks) in the Debug builds of the 2D and 3D samples: each must exit 0 and
/// log <c>&lt;Check&gt; done: PASS</c>. The two samples cover each other's skipped steps (2D: UI resize; 3D: triangle
/// picking and physics after Stop), so those steps are required here.
/// </summary>
[Collection(GuiCollection.Name)]
public sealed class EditorCheckTests
{
    public static TheoryData<string, string, string, string[]> Checks => new()
    {
        { "Platformer", "--editor-playtest 1", "Playtest", ["paused state restored"] },
        { "Platformer", "--editor-undotest", "Undotest", ["undo of the move applies to the restored entity"] },
        { "Platformer", "--editor-leveltest", "Leveltest", ["the delta is snapped to the grid", "redo paste"] },
        { "Platformer", "--editor-m8test", "M8test", ["Shift-resize keeps the aspect", "two undos restore the rect"] },
        { "Platformer", "--editor-reftest", "Reftest", ["undo delete camera: DefaultCamera alive"] },
        { "Sandbox3D", "--editor-playtest 1", "Playtest", ["selection restored in place"] },
        { "Sandbox3D", "--editor-undotest", "Undotest", ["undo of the move applies to the restored entity"] },
        { "Sandbox3D", "--editor-leveltest", "Leveltest", ["the delta is snapped to the grid", "aligning again moves nothing"] },
        { "Sandbox3D", "--editor-m8test", "M8test", ["triangle picking finds the box behind the sphere's bounds", "a raycast right after Stop hits the restored body"] },
        { "Sandbox3D", "--editor-reftest", "Reftest", ["paste strips SceneSettings"] },
        { "Sandbox3D", "--editor-m17test", "M17test", ["the graph runs on the character (TryGetLayerState)", "undo removes it", "the mask bone tree covers the skeleton"] },
        { "Sandbox3D", "--editor-m25test", "M25test", ["the scene's look applies", "Stop gives the authored look back", "as one undo step"] },
        { "Sandbox3D", "--editor-prefabtest", "Prefabtest", ["one override goes into the prefab", "and undo brings it back", "the selection followed the reload"] },
    };

    [Theory]
    [MemberData(nameof(Checks))]
    public void Editor_check_passes(string sample, string flags, string check, string[] required)
    {
        Assert.SkipUnless(Gui.Enabled, "GUI test: set YETI_GUI_TESTS=1 (opens a window, needs OpenGL 3.3)");
        Assert.SkipUnless(Repo.Configuration == "Debug", "The editor checks exist in Debug builds only");
        var folder = Path.Combine(Repo.Root, "samples", sample + ".Client");
        var dll = Path.Combine(folder, "bin", "Debug", "net10.0", sample + ".Client.dll");
        Assert.True(File.Exists(dll), $"{dll} isn't built (dotnet build -c Debug)");

        var result = Run.Dotnet(folder, Gui.Timeout(180), [dll, .. flags.Split(' '), "--editor-check-timeout", (120 * Gui.TimeoutScale).ToString(System.Globalization.CultureInfo.InvariantCulture)]);

        Assert.False(result.TimedOut, result.ToString());
        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains($"{check} done: PASS", result.Output);
        Assert.DoesNotContain(": FAIL", result.Output);
        foreach (var step in required)
            Assert.True(result.Output.Contains($"{check} check {step}: PASS", StringComparison.Ordinal), $"'{step}' didn't run or pass; {result}");
    }
}

/// <summary>
/// The YetiEditor smokes (src/Yeti.EditorApp README "Hidden test flags"): a supervised editor creates a project from a
/// template with local engine source, opens it and runs one scripted flow, and exits 0 with <c>SMOKE PASS</c>. Each run
/// gets its own folder and its own editor data folder (<c>YETI_EDITOR_DATA</c>), so the user's recent and trusted
/// projects are never touched.
/// </summary>
[Collection(GuiCollection.Name)]
public sealed class YetiEditorSmokeTests
{
    private static RunResult Smoke(TempDir dir, double timeoutSeconds, params string[] flags) => Smoke(dir, "yeti-2d", timeoutSeconds, flags);

    private static RunResult Smoke(TempDir dir, string template, double timeoutSeconds, params string[] flags)
    {
        Assert.True(File.Exists(Repo.Editor), $"{Repo.Editor} is missing");
        return Run.Dotnet(dir.Path, Gui.Timeout(timeoutSeconds), [Repo.Editor, "--smoke", "2", "--smoke-new", template, .. flags],
            new Dictionary<string, string?> { ["YETI_EDITOR_DATA"] = dir["editor-data"] });
    }

    private static void AssertPassed(RunResult result, params string[] expected)
    {
        Assert.False(result.TimedOut, result.ToString());
        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.DoesNotContain("SMOKE FAIL", result.Output);
        foreach (var e in expected) Assert.True(result.Output.Contains(e, StringComparison.Ordinal), $"no '{e}'; {result}");
    }

    [Fact]
    public void New_project_authoring_then_a_crash_with_server_and_clients_running_leaves_no_orphans()
    {
        Assert.SkipUnless(Gui.Enabled, "GUI test: set YETI_GUI_TESTS=1");
        using var dir = new TempDir();
        var result = Smoke(dir, 900, "--smoke-authoring");
        // The last step kills the editor process with a server and a client running; the supervisor checks for orphans
        // (Windows: the job object; Linux: .yeti/children.json).
        AssertPassed(result, "SMOKE PASS: editor crash with Server + Clients running");
        Assert.Contains(OperatingSystem.IsWindows() ? "0 game process(es) left after the crash" : "recorded process(es) killed by the supervisor, 0 game process(es) left", result.Output);
    }

    [Fact]
    public void Rebuild_and_reload_keeps_the_world_and_registers_new_types()
    {
        Assert.SkipUnless(Gui.Enabled, "GUI test: set YETI_GUI_TESTS=1");
        using var dir = new TempDir();
        AssertPassed(Smoke(dir, 600, "--smoke-reload"), "SMOKE PASS", "is registered and the world", "the selection and undo history came back");
    }

    [Fact]
    public void A_project_using_navigation_reloads_bakes_and_shows_the_gameplay_tools()
    {
        Assert.SkipUnless(Gui.Enabled, "GUI test: set YETI_GUI_TESTS=1");
        using var dir = new TempDir();
        var result = Smoke(dir, "yeti-3d", 900, "--smoke-gameplay");
        AssertPassed(result, "SMOKE PASS: gameplay packages");
        var project = Directory.GetDirectories(dir.Path, "SmokeNew*").Single();
        Assert.True(File.Exists(Path.Combine(project, "assets", "main.navmesh")), "no main.navmesh next to the scene");
        Assert.Empty(Directory.GetFiles(project, "YetiEditorSmokeGameplay.cs", SearchOption.AllDirectories));
    }

    [Fact]
    public void The_3d_template_starter_scene_is_lit()
    {
        // The starter scene (a sun, a green ground and a blue cube from yeti:mesh/, which have no vertex colours) once
        // rendered black on the GL device: it left vertexColor at the context's current value, (0,0,0,1), where raylib's
        // DrawMesh had set white. Samples didn't show it, because raylib's mesh loading sets that value as it uploads.
        Assert.SkipUnless(Gui.Enabled, "GUI test: set YETI_GUI_TESTS=1");
        using var dir = new TempDir();
        AssertPassed(Smoke(dir, "yeti-3d", 600), "SMOKE PASS: project opened");
        var shot = Yeti.Tools.CompareShots.Png.Load(Path.Combine(dir.Path, "yeti-editor-project.png"));
        var green = 0;
        for (var i = 0; i < shot.Pixels.Length; i += 4)
        {
            int r = shot.Pixels[i], g = shot.Pixels[i + 1], b = shot.Pixels[i + 2];
            if (g > 120 && g > r + 40 && g > b + 40) green++;
        }
        // The lit ground covers about a third of the window; black geometry gives none.
        var fraction = green / (double)(shot.Width * shot.Height);
        Assert.True(fraction > 0.05, $"only {fraction:P1} of the project screenshot is the ground's green: the starter scene isn't lit");
    }

    [Fact]
    public void The_close_button_asks_about_unsaved_changes()
    {
        Assert.SkipUnless(Gui.Enabled, "GUI test: set YETI_GUI_TESTS=1");
        using var dir = new TempDir();
        AssertPassed(Smoke(dir, 600, "--smoke-close"), "SMOKE PASS: the close button asks about unsaved changes");
    }

    [Fact]
    public void A_failed_rebuild_restarts_nothing()
    {
        Assert.SkipUnless(Gui.Enabled, "GUI test: set YETI_GUI_TESTS=1");
        using var dir = new TempDir();
        var result = Smoke(dir, 600, "--smoke-reload-fail");
        AssertPassed(result, "SMOKE PASS: a failed rebuild");
        // The supervisor started exactly two editor processes: the hub, then the project. No restart after the build.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(result.Output, "YetiEditor: restarting"));
        Assert.Empty(Directory.GetFiles(dir.Path, "YetiEditorSmokeBroken.cs", SearchOption.AllDirectories));
    }

    [Fact]
    public void Publish_from_the_editor_writes_the_client_with_a_pack_and_the_server()
    {
        Assert.SkipUnless(Gui.Enabled, "GUI test: set YETI_GUI_TESTS=1");
        using var dir = new TempDir();
        var rid = Gui.CurrentRid;
        var result = Smoke(dir, 900, "--smoke-publish", rid);
        AssertPassed(result, "SMOKE PASS");
        var dist = Path.Combine(Directory.GetDirectories(dir.Path, "SmokeNew*").Single(), "dist");
        var folders = Directory.GetDirectories(dist).Select(Path.GetFileName).ToList();
        var client = folders.SingleOrDefault(f => f!.EndsWith("-0.0.1-smoke-" + rid, StringComparison.Ordinal) && !f.Contains(".Server-", StringComparison.Ordinal));
        Assert.True(client != null, "no client folder in " + string.Join(", ", folders));
        Assert.True(File.Exists(Path.Combine(dist, client, "assets.yetipak")), $"{client} has no assets.yetipak");
        Assert.False(Directory.Exists(Path.Combine(dist, client, "assets")), $"{client} still has loose assets");
        Assert.Contains(folders, f => f!.Contains(".Server-0.0.1-smoke-" + rid, StringComparison.Ordinal));
    }
}

using Yeti.EditorApp;

namespace Yeti.Editor.Tests;

/// <summary>
/// The supervisor's relaunch handoff (README "The reload model" and "Crashes"): an editor process writes the next command
/// line to a file in a per-user private folder and exits with 75; the supervisor reads it back.
/// </summary>
[Collection(ProcessStateCollection.Name)]
public sealed class RelaunchTests
{
    private static readonly string[] Awkward =
    [
        "--project", @"C:\Users\Zoë Q\My Games\Game (1)\yeti.project.json", "/home/u/a b/c's \"quoted\"",
        "--error", "The editor stopped:\nline two\r\nline three", @"trailing\", @"\n is not a newline", "", "  spaced  ",
        "--name", "Big Bob", "tab\there", "ünïcödé ✓",
    ];

    [Fact]
    public void Relaunch_args_round_trip_through_the_next_file_and_ask_for_exit_code_75()
    {
        using var dir = new TempDir();
        var next = dir["next-1.txt"];
        var before = Environment.GetEnvironmentVariable(Supervisor.NextFileVariable);
        try
        {
            Environment.SetEnvironmentVariable(Supervisor.NextFileVariable, next);
            Supervisor.RequestRelaunch(Awkward);
            Assert.Equal(Supervisor.RelaunchCode, Environment.ExitCode);
            Assert.Equal(75, Supervisor.RelaunchCode);
            Assert.True(File.Exists(next));
            Assert.Equal(Awkward.Length, File.ReadAllLines(next).Length); // one argument per line, line breaks escaped

            var back = Supervisor.ReadRelaunch(next);
            Assert.Equal(Awkward, back);
            Assert.False(File.Exists(next)); // read once, then gone
        }
        finally
        {
            Environment.ExitCode = 0;
            Environment.SetEnvironmentVariable(Supervisor.NextFileVariable, before);
        }
    }

    [Fact]
    public void Relaunch_writes_a_new_file_and_never_writes_through_a_link_left_in_its_place()
    {
        using var dir = new TempDir();
        var next = dir["next-2.txt"];
        var victim = dir["victim.txt"];
        File.WriteAllText(victim, "untouched");
        try { File.CreateSymbolicLink(next, victim); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("Creating symbolic links needs Developer Mode or admin rights on Windows: " + e.Message);
        }
        var before = Environment.GetEnvironmentVariable(Supervisor.NextFileVariable);
        try
        {
            Environment.SetEnvironmentVariable(Supervisor.NextFileVariable, next);
            Supervisor.RequestRelaunch(["--project", "x"]);
            Assert.Equal("untouched", File.ReadAllText(victim));
            Assert.Null(new FileInfo(next).LinkTarget);
            Assert.Equal(["--project", "x"], Supervisor.ReadRelaunch(next));
        }
        finally
        {
            Environment.ExitCode = 0;
            Environment.SetEnvironmentVariable(Supervisor.NextFileVariable, before);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("plain")]
    [InlineData(@"C:\a\b")]
    [InlineData("a\nb\rc\r\n")]
    [InlineData(@"\\server\share\n")]
    [InlineData("\\")]
    public void Line_escaping_round_trips_and_never_leaves_a_line_break(string arg)
    {
        var line = Supervisor.EscapeLine(arg);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);
        Assert.Equal(arg, Supervisor.UnescapeLine(line));
    }

    [Fact]
    public void Run_directory_on_Windows_is_a_real_folder_under_local_app_data()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only");
        var dir = Supervisor.RunDirectory();
        Assert.True(Directory.Exists(dir));
        Assert.Null(new DirectoryInfo(dir).LinkTarget);
        Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), dir, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(Path.Combine("Yeti", "editor", "run"), dir, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void Run_directory_on_Unix_is_owner_only_under_XDG_RUNTIME_DIR()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix only");
        using var dir = new TempDir();
        var before = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        try
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", dir.Path);
            var run = Supervisor.RunDirectory();
            Assert.Equal(Path.Combine(dir.Path, "yeti-editor"), run);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(run));

            // A folder someone else loosened is made owner-only again.
            File.SetUnixFileMode(run, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            Supervisor.RunDirectory();
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(run));
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", before);
        }
    }

    [Fact]
    public void Run_directory_refuses_a_symbolic_link_in_its_place()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix only: on Windows the folder is under the user's own LocalApplicationData");
        using var dir = new TempDir();
        var elsewhere = Directory.CreateDirectory(dir["planted"]).FullName;
        var xdg = Directory.CreateDirectory(dir["xdg"]).FullName;
        Directory.CreateSymbolicLink(Path.Combine(xdg, "yeti-editor"), elsewhere);
        var before = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        try
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", xdg);
            var e = Assert.Throws<IOException>(Supervisor.RunDirectory);
            Assert.Contains("symbolic link", e.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", before);
        }
    }

    [Fact]
    public void Run_directory_ignores_a_relative_or_missing_XDG_RUNTIME_DIR()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix only");
        var before = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        try
        {
            foreach (var value in new[] { "relative/dir", "/no/such/folder/yeti-test" })
            {
                Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", value);
                var run = Supervisor.RunDirectory();
                Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), run, StringComparison.Ordinal);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", before);
        }
    }

    [Fact]
    public void Options_parse_every_flag_and_pass_the_smoke_flags_on()
    {
        var o = EditorOptions.Parse(["--child", "--smoke", "2.5", "--smoke-reload", "--smoke-reload-fail", "--smoke-authoring",
            "--smoke-multiplayer", "3", "--smoke-publish", "linux-x64", "--smoke-new", "yeti-2d", "my project"]);
        Assert.True(o.IsChild);
        Assert.Equal(2.5, o.Smoke);
        Assert.Equal("my project", o.Open);
        Assert.Equal("yeti-2d", o.SmokeNew);
        Assert.Equal(["--smoke", "2.5", "--smoke-reload", "--smoke-reload-fail", "--smoke-authoring", "--smoke-multiplayer", "3", "--smoke-publish", "linux-x64"],
            o.SmokeArgs());

        var project = EditorOptions.Parse(["--project", "p/yeti.project.json", "--game-dll", "g.dll", "--editor-dll", "e.dll", "--restore"]);
        Assert.Equal(("p/yeti.project.json", "g.dll", "e.dll", true), (project.Project, project.GameDll, project.EditorDll, project.Restore));
    }

    [Theory]
    [InlineData("--bogus")]
    [InlineData("--project")]
    [InlineData("--smoke")]
    public void Options_refuse_unknown_flags_and_missing_values(string arg) =>
        Assert.Throws<ArgumentException>(() => EditorOptions.Parse([arg]));

    [Theory]
    [InlineData("raylib", "raylib")] // M23b B0a: on request only (the default is the engine's)
    [InlineData("SDL3", "sdl3")]
    [InlineData("Vulkan", "vulkan")] // M23: the native Vulkan backend
    public void The_backend_flag_names_the_editor_windows_backend(string value, string? backend)
    {
        var o = EditorOptions.Parse(["--backend", value]);
        Assert.Equal(value.ToLowerInvariant(), o.Backend);
        Assert.Equal(backend, o.CreateBackend()?.Name);
        Assert.Throws<ArgumentException>(() => EditorOptions.Parse(["--backend", "d3d12"]));
    }
}

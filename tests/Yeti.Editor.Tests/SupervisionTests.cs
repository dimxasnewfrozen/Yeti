using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Yeti.EditorApp;

namespace Yeti.Editor.Tests;

/// <summary>
/// Games started from the editor never outlive it (README "Crashes"). The editor's <see cref="ProcessTracker"/> records
/// each game in <c>.yeti/children.json</c> (pid and start time); after an editor process exits, however it exits, the
/// supervisor kills what is recorded and still runs (<see cref="ChildProcesses.KillRecorded"/>). That record is the
/// Linux path; Windows also has Job Objects. The stand-in games are Sleeper processes that, like <c>dotnet run</c>,
/// start the real game as a child.
/// </summary>
public sealed class SupervisionTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly List<int> _pids = [];

    public void Dispose()
    {
        foreach (var pid in _pids) Run.Kill(pid); // never leave a stand-in game running
        _dir.Dispose();
    }

    private static List<string> Lines(OutputLog log)
    {
        var lines = new List<OutputLine>();
        log.CopyTo(lines);
        return lines.ConvertAll(l => l.Text);
    }

    private string Record => ChildProcesses.RecordPath(_dir[".yeti"]);

    /// <summary>Starts a stand-in game through the tracker; returns it and the pid of its own child.</summary>
    private (Process Game, int Child) StartGame(ProcessTracker tracker, string name, OutputLog log)
    {
        var p = tracker.Start(null, name, _dir.Path, Repo.Sleeper, "120", "spawn");
        Assert.NotNull(p);
        _pids.Add(p.Id);
        var child = 0;
        Assert.True(Run.Until(() =>
        {
            foreach (var line in Lines(log))
                if (line.StartsWith($"[{name}] child ", StringComparison.Ordinal))
                    child = int.Parse(line[$"[{name}] child ".Length..], CultureInfo.InvariantCulture);
            return child != 0 && Lines(log).Contains($"[{name}] ready");
        }, TimeSpan.FromSeconds(30)), $"{name} didn't start:\n{string.Join('\n', Lines(log))}");
        _pids.Add(child);
        return (p, child);
    }

    [Fact]
    public void The_tracker_records_each_game_and_StopAll_stops_them_with_their_children()
    {
        var log = new OutputLog { EchoToConsole = false };
        using var tracker = new ProcessTracker(log, Record);
        var (server, serverChild) = StartGame(tracker, "server", log);
        var (client, clientChild) = StartGame(tracker, "client 1", log);

        var entries = JsonSerializer.Deserialize<List<ChildProcesses.Entry>>(File.ReadAllText(Record), YetiProject.Json)!;
        Assert.Equal(["server", "client 1"], entries.Select(e => e.Name));
        Assert.Equal([server.Id, client.Id], entries.Select(e => e.Pid));
        Assert.All(entries, e => Assert.True(Math.Abs(Process.GetProcessById(e.Pid).StartTime.ToUniversalTime().Ticks - e.StartedUtcTicks) < TimeSpan.TicksPerSecond));
        Assert.Equal(2, tracker.RunningCount);

        var pids = new[] { server.Id, serverChild, client.Id, clientChild }; // StopAll disposes the Process objects
        tracker.StopAll();
        Assert.Equal(0, tracker.RunningCount);
        Assert.False(File.Exists(Record)); // nothing left to clean up
        foreach (var pid in pids)
            Assert.True(Run.Until(() => !Run.Alive(pid), TimeSpan.FromSeconds(10)), $"pid {pid} still runs");
    }

    [Fact]
    public void After_an_editor_crash_with_a_server_and_clients_running_the_supervisor_leaves_no_orphans()
    {
        var log = new OutputLog { EchoToConsole = false };
        // The editor process: starts a server and two clients, then "crashes" (its tracker is abandoned, never stopped).
        var tracker = new ProcessTracker(log, Record);
        var games = new[] { StartGame(tracker, "server", log), StartGame(tracker, "client 1", log), StartGame(tracker, "client 2", log) };
        Assert.True(File.Exists(Record));

        // The supervisor, after the editor process exited: kills what's recorded and still running.
        var killed = ChildProcesses.KillRecorded(Record);

        Assert.Equal(3, killed);
        Assert.False(File.Exists(Record));
        foreach (var (game, child) in games)
        {
            Assert.True(Run.Until(() => !Run.Alive(game.Id), TimeSpan.FromSeconds(10)), $"game {game.Id} still runs");
            Assert.True(Run.Until(() => !Run.Alive(child), TimeSpan.FromSeconds(10)), $"the game's child {child} still runs (orphan)");
        }
        Assert.Equal(0, ChildProcesses.KillRecorded(Record)); // a second pass finds nothing
    }

    [Fact]
    public void A_recorded_pid_that_now_belongs_to_another_process_is_left_alone()
    {
        // A process the editor never started, with the pid of a recorded game but a different start time (pid reuse).
        var psi = new ProcessStartInfo(Run.DotnetHost) { UseShellExecute = false, RedirectStandardOutput = true };
        psi.ArgumentList.Add(Repo.Sleeper);
        psi.ArgumentList.Add("120");
        using var stranger = Process.Start(psi)!;
        _pids.Add(stranger.Id);
        var started = stranger.StartTime.ToUniversalTime().Ticks;
        ChildProcesses.Write(Record, [new ChildProcesses.Entry(stranger.Id, started - TimeSpan.TicksPerMinute, "server")]);

        Assert.Equal(0, ChildProcesses.KillRecorded(Record));
        Assert.True(Run.Alive(stranger.Id));
        Assert.False(File.Exists(Record));
    }

    [Fact]
    public void Gone_processes_and_unreadable_records_are_tolerated()
    {
        ChildProcesses.Write(Record, [new ChildProcesses.Entry(int.MaxValue - 7, DateTime.UtcNow.Ticks, "ghost")]);
        Assert.Equal(0, ChildProcesses.KillRecorded(Record));
        Assert.False(File.Exists(Record));

        Directory.CreateDirectory(Path.GetDirectoryName(Record)!);
        File.WriteAllText(Record, "[{ broken");
        Assert.Equal(0, ChildProcesses.KillRecorded(Record));
        Assert.False(File.Exists(Record));

        Assert.Equal(0, ChildProcesses.KillRecorded(Record)); // no record at all
    }

    [Fact]
    public void An_empty_record_is_deleted_not_written()
    {
        ChildProcesses.Write(Record, [new ChildProcesses.Entry(1, 1, "x")]);
        Assert.True(File.Exists(Record));
        ChildProcesses.Write(Record, []);
        Assert.False(File.Exists(Record));
        Assert.False(File.Exists(Record + ".tmp"));
    }

    [Fact]
    public void A_start_after_StopAll_is_cancelled()
    {
        var log = new OutputLog { EchoToConsole = false };
        using var tracker = new ProcessTracker(log, Record);
        var generation = tracker.Generation;
        tracker.StopAll(); // Stop Running Games while a build was under way
        Assert.Null(tracker.Start(generation, "server", _dir.Path, Repo.Sleeper, "120"));
        Assert.Equal(0, tracker.RunningCount);
        Assert.False(File.Exists(Record));
    }

    [Theory]
    [InlineData("", new string[0])]
    [InlineData("--name \"Big Bob\" --fast", new[] { "--name", "Big Bob", "--fast" })]
    [InlineData("a  \"\"  b", new[] { "a", "", "b" })]
    [InlineData("say \\\"hi\\\"", new[] { "say", "\"hi\"" })]
    [InlineData("C:\\path\\x \"C:\\Program Files\\y\"", new[] { "C:\\path\\x", "C:\\Program Files\\y" })]
    public void Extra_client_arguments_split_like_a_shell(string text, string[] expected) =>
        Assert.Equal(expected, ProjectHost.SplitArgs(text));
}

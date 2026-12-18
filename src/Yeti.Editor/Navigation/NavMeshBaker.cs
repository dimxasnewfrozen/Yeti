using System.Diagnostics;
using Yeti.Assets;

namespace Yeti.Editor;

/// <summary>What <see cref="NavMeshBaker"/> is doing.</summary>
internal enum NavBakeState { Idle, Running, Saved, Failed }

/// <summary>
/// The Navigation panel's Bake command, without UI: sets the bake settings, runs <c>NavMesh3D.BakeAsync()</c> (the
/// navmesh picks the result up itself in its next update), then writes the data to <c>&lt;scene&gt;.navmesh</c> next
/// to the scene, and can make the navmesh follow that file ("Use this navmesh").
/// </summary>
internal sealed class NavMeshBaker(NavBridge nav, AssetServer assets)
{
    private readonly Stopwatch _clock = new();
    private NavBakeJobView? _job;

    public NavBakeState State { get; private set; }

    /// <summary>The asset path the last bake writes to.</summary>
    public string? TargetPath { get; private set; }

    /// <summary>What happened (counts and timing, or the error).</summary>
    public string? Message { get; private set; }

    /// <summary>The running bake's task (tests wait on it).</summary>
    public Task? Task => _job?.Task;

    /// <summary>Seconds since the running bake started.</summary>
    public double Elapsed => _clock.Elapsed.TotalSeconds;

    /// <summary>The <c>.navmesh</c> path for a scene: <c>levels/a.scene.json</c> → <c>levels/a.navmesh</c>.</summary>
    public static string PathFor(string scenePath)
    {
        var p = scenePath.Replace('\\', '/');
        foreach (var suffix in (ReadOnlySpan<string>)[".scene.json", ".prefab.json", ".json"])
            if (p.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return p[..^suffix.Length] + ".navmesh";
        return p + ".navmesh";
    }

    /// <summary>Starts a bake with <paramref name="settings"/> for <paramref name="scenePath"/>; false (with <see cref="Message"/>) if it can't.</summary>
    public bool Start(string scenePath, in NavBakeSettings settings)
    {
        if (State == NavBakeState.Running) return false;
        if (string.IsNullOrWhiteSpace(scenePath))
        {
            Fail("Save the scene first: the navmesh is written next to it.");
            return false;
        }
        if (nav.SourceCount == 0)
        {
            Fail("Nothing to bake from: add NavigationPhysics3DPlugin (static colliders), keep NavigationConfig.IncludeTerrain (terrains) or add a geometry source to NavMesh3D.Sources.");
            return false;
        }
        try
        {
            nav.SetSettings(settings);
            TargetPath = PathFor(scenePath);
            _job = nav.BakeAsync();
            _clock.Restart();
            State = NavBakeState.Running;
            Message = null;
            return true;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Fail((e as System.Reflection.TargetInvocationException)?.InnerException?.Message ?? e.Message);
            return false;
        }
    }

    /// <summary>Checks a running bake (once per frame); when it finished, saves it. Returns the state.</summary>
    public NavBakeState Poll()
    {
        if (State != NavBakeState.Running || _job is not { IsCompleted: true } job) return State;
        _clock.Stop();
        if (!job.Succeeded)
        {
            Fail(job.Error ?? "The bake was cancelled.");
            return State;
        }
        try
        {
            var file = Path.Combine(assets.Root, TargetPath!);
            Directory.CreateDirectory(Path.GetDirectoryName(file) ?? assets.Root);
            using (var stream = File.Create(file)) job.Save(stream);
            var (polygons, tiles) = job.Counts();
            State = NavBakeState.Saved;
            Message = $"Baked {polygons} polygons in {tiles} tile(s) in {Elapsed:0.0} s; saved {TargetPath}.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.Reflection.TargetInvocationException)
        {
            Fail("Baked, but couldn't save: " + ((e as System.Reflection.TargetInvocationException)?.InnerException?.Message ?? e.Message));
        }
        return State;
    }

    /// <summary>Stops a running bake.</summary>
    public void Cancel()
    {
        if (State != NavBakeState.Running) return;
        _job?.Cancel();
    }

    /// <summary>Whether <paramref name="path"/> (relative to the asset root) exists on disk.</summary>
    public bool Exists(string? path) => path != null && File.Exists(Path.Combine(assets.Root, path));

    /// <summary>Makes the navmesh follow the saved file (it reloads when the file changes); false with <see cref="Message"/> on failure.</summary>
    public bool Use(string path)
    {
        try
        {
            using (var stream = File.OpenRead(Path.Combine(assets.Root, path))) nav.ReadPolygonCount(stream); // reads back, or throws
            nav.Use(assets, path);
            Message = $"Using {path}.";
            return true;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Fail($"Couldn't load {path}: " + ((e as System.Reflection.TargetInvocationException)?.InnerException?.Message ?? e.Message));
            return false;
        }
    }

    private void Fail(string message)
    {
        State = NavBakeState.Failed;
        Message = message;
    }
}

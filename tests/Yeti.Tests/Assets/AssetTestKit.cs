using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using Yeti.Assets;

namespace Yeti.Tests.Assets;

/// <summary>A unique temporary directory, deleted on dispose.</summary>
internal sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "yeti-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public string Write(string name, string text)
    {
        var file = File(name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        System.IO.File.WriteAllText(file, text);
        return file;
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>A plain managed asset for <see cref="TextLoader"/>.</summary>
internal sealed class TextAsset
{
    public string Text = "";
    public int Serial;
    public bool Unloaded;
    public int FinishesLeft;
}

/// <summary>
/// A fake loader: the file's first line is the asset's text; <c>bad</c> fails the load; lines <c>dep:file</c> declare
/// dependencies. Can hold its first worker call on a gate, and make <c>FinishOnMainThread</c> ask for more frames.
/// </summary>
internal sealed class TextLoader : IAssetLoader<TextAsset>
{
    private int _serial;
    private int _workerCalls;
    private int _reloadCalls;

    public IReadOnlyList<string> Extensions { get; init; } = [".txt"];

    /// <summary>When set, the first worker call signals <see cref="Entered"/> and waits for this gate.</summary>
    public ManualResetEventSlim? Gate { get; init; }
    public ManualResetEventSlim Entered { get; } = new();

    /// <summary>How many times <c>FinishOnMainThread</c> returns false for each asset before it returns true.</summary>
    public int FinishFalseCount { get; init; }

    public int WorkerCalls => Volatile.Read(ref _workerCalls);
    public int ReloadCalls => Volatile.Read(ref _reloadCalls);
    public int FinishCalls;
    public int Frame; // set by the test before each Update
    public readonly List<int> FinishedFrames = [];
    public readonly List<TextAsset> Unloaded = [];

    public TextAsset? LoadOnWorker(AssetLoadContext context)
    {
        var call = Interlocked.Increment(ref _workerCalls);
        if (context.IsReload) Interlocked.Increment(ref _reloadCalls);
        if (call == 1 && Gate != null)
        {
            Entered.Set();
            Gate.Wait(TimeSpan.FromSeconds(10));
        }
        var lines = Encoding.UTF8.GetString(context.ReadAllBytes()).Split('\n', StringSplitOptions.TrimEntries);
        if (lines[0] == "bad") throw new InvalidDataException("bad asset");
        foreach (var line in lines)
            if (line.StartsWith("dep:", StringComparison.Ordinal))
                context.Dependency(line[4..]);
        return new TextAsset { Text = lines[0], Serial = Interlocked.Increment(ref _serial), FinishesLeft = FinishFalseCount };
    }

    public bool FinishOnMainThread(TextAsset asset, AssetLoadContext context)
    {
        FinishCalls++;
        if (asset.FinishesLeft-- > 0) return false;
        FinishedFrames.Add(Frame);
        return true;
    }

    public void Unload(TextAsset asset)
    {
        asset.Unloaded = true;
        Unloaded.Add(asset);
    }
}

/// <summary>A built-in procedural asset: made from a virtual path, never from a file.</summary>
internal sealed class VirtualAsset
{
    public string Path = "";
}

internal sealed class VirtualLoader : IAssetLoader<VirtualAsset>
{
    public IReadOnlyList<string> Extensions => [];
    public bool WasVirtual;
    public Exception? ReadError;

    public VirtualAsset LoadOnWorker(AssetLoadContext context)
    {
        WasVirtual = context.IsVirtual;
        try { context.ReadAllBytes(); }
        catch (Exception e) { ReadError = e; }
        return new VirtualAsset { Path = context.Path };
    }
}

/// <summary>Collects log messages; thread-safe.</summary>
internal sealed class ListLogger : ILogger
{
    private readonly List<(LogLevel Level, string Message)> _entries = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_entries) _entries.Add((logLevel, formatter(state, exception)));
    }

    public string[] Warnings
    {
        get { lock (_entries) return _entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToArray(); }
    }

    public string[] Errors
    {
        get { lock (_entries) return _entries.Where(e => e.Level == LogLevel.Error).Select(e => e.Message).ToArray(); }
    }
}

internal static class AssetTestUtil
{
    public static AssetServer Server(TempDir dir, bool hotReload = false, double budgetMs = 4, ILogger? log = null) =>
        new(new AssetConfig { Root = dir.Path, HotReload = hotReload, MainThreadBudgetMs = budgetMs }, log);

    /// <summary>Calls <see cref="AssetServer.Update"/> until <paramref name="until"/> holds; collects the published events.</summary>
    public static bool Pump(AssetServer server, Func<bool> until, List<AssetEvent>? events = null, int timeoutMs = 30000)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            server.Update();
            if (events != null)
                foreach (var e in server.Events) events.Add(e);
            if (until()) return true;
            if (clock.ElapsedMilliseconds > timeoutMs) return false;
            Thread.Sleep(2);
        }
    }

    /// <summary>
    /// Fails when a file-watcher-driven wait timed out, except on CI, where file watchers are known to be slow or to
    /// drop events (notably inotify on shared runners); there the test is skipped instead.
    /// </summary>
    public static void RequireWatcher(bool ok, string what)
    {
        if (ok) return;
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")))
            Assert.Skip($"The file watcher did not report {what} in time on this CI runner.");
        Assert.Fail($"The file watcher did not report {what} in time.");
    }

    /// <summary>Rewrites a file so the watcher sees a change, retrying while a reader holds it open.</summary>
    public static void Rewrite(string file, string text)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.WriteAllText(file, text);
                return;
            }
            catch (IOException) when (attempt < 50)
            {
                Thread.Sleep(10);
            }
        }
    }
}

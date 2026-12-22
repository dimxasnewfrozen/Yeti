using Microsoft.Extensions.Logging;

namespace Yeti.Testing;

/// <summary>One message logged by a <see cref="TestApp"/>.</summary>
/// <param name="Level">The level.</param>
/// <param name="Category">The logger category (usually a type name).</param>
/// <param name="Message">The formatted message.</param>
/// <param name="Exception">The exception logged with it, if any.</param>
public readonly record struct TestLogEntry(LogLevel Level, string Category, string Message, Exception? Exception);

/// <summary>
/// Collects everything a <see cref="TestApp"/> logs, instead of printing it, so tests can check for warnings and
/// errors. Thread-safe (asset loads log from workers).
/// </summary>
public sealed class TestLog
{
    private readonly object _lock = new();
    private readonly List<TestLogEntry> _entries = [];

    /// <summary>Everything logged so far, in order.</summary>
    public IReadOnlyList<TestLogEntry> Entries
    {
        get
        {
            lock (_lock) return _entries.ToArray();
        }
    }

    /// <summary>The messages logged at <see cref="LogLevel.Warning"/>.</summary>
    public IReadOnlyList<string> Warnings => Messages(LogLevel.Warning);

    /// <summary>The messages logged at <see cref="LogLevel.Error"/> or above.</summary>
    public IReadOnlyList<string> Errors
    {
        get
        {
            lock (_lock) return _entries.Where(e => e.Level >= LogLevel.Error).Select(e => e.Message).ToArray();
        }
    }

    /// <summary>Whether any message at <paramref name="level"/> or above contains <paramref name="text"/> (ordinal).</summary>
    public bool Contains(string text, LogLevel level = LogLevel.Trace)
    {
        lock (_lock) return _entries.Any(e => e.Level >= level && e.Message.Contains(text, StringComparison.Ordinal));
    }

    /// <summary>Forgets every entry.</summary>
    public void Clear()
    {
        lock (_lock) _entries.Clear();
    }

    /// <summary>Throws <see cref="TestAssertionException"/> listing the errors, if any were logged.</summary>
    public void AssertNoErrors()
    {
        var errors = Errors;
        if (errors.Count > 0)
            throw new TestAssertionException($"Expected no logged errors, but {errors.Count} were logged:\n  " + string.Join("\n  ", errors));
    }

    private IReadOnlyList<string> Messages(LogLevel level)
    {
        lock (_lock) return _entries.Where(e => e.Level == level).Select(e => e.Message).ToArray();
    }

    internal void Add(TestLogEntry entry)
    {
        lock (_lock) _entries.Add(entry);
    }

    /// <summary>Sends an app's log messages to a <see cref="TestLog"/>.</summary>
    internal sealed class Provider(TestLog log, bool echo) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Logger(log, categoryName, echo);

        public void Dispose() { }
    }

    /// <summary>Records one category's messages, and echoes them to the console if asked.</summary>
    private sealed class Logger(TestLog log, string category, bool echo) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            log.Add(new TestLogEntry(logLevel, category, message, exception));
            if (echo) Console.WriteLine($"[{logLevel}] {category}: {message}");
        }
    }
}

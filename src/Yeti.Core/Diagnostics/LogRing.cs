using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Yeti.Diagnostics;

/// <summary>
/// The last <see cref="Capacity"/> log entries, kept for crash reports (<see cref="CrashReportConfig.LogLines"/>). Its
/// arrays are allocated once; adding an entry stores references to the message string the logger already made, so it
/// adds no allocation to logging. Lines are formatted only when a report is written. Thread-safe.
/// </summary>
internal sealed class LogRing
{
    private readonly Lock _lock = new();
    private readonly long[] _ticks;
    private readonly LogLevel[] _levels;
    private readonly string[] _categories;
    private readonly string[] _messages;
    private readonly Exception?[] _exceptions;
    private readonly TimeProvider _clock;
    private long _written;

    public LogRing(int capacity, TimeProvider? clock = null)
    {
        Capacity = Math.Max(0, capacity);
        _ticks = new long[Capacity];
        _levels = new LogLevel[Capacity];
        _categories = new string[Capacity];
        _messages = new string[Capacity];
        _exceptions = new Exception?[Capacity];
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>How many entries it keeps; 0 keeps none.</summary>
    public int Capacity { get; }

    /// <summary>Entries ever added (the ring holds the last <see cref="Capacity"/> of them).</summary>
    public long Written => Volatile.Read(ref _written);

    /// <summary>
    /// Called with each formatted line as it is added (CR3's memory-mapped mirror), under the ring's lock. Set it before
    /// logging starts.
    /// </summary>
    public Action<long, LogLevel, string, string, Exception?>? Mirror { get; set; }

    public void Add(string category, LogLevel level, string message, Exception? exception)
    {
        var ticks = _clock.GetUtcNow().UtcTicks;
        lock (_lock)
        {
            if (Capacity > 0)
            {
                var slot = (int)(_written % Capacity);
                _ticks[slot] = ticks;
                _levels[slot] = level;
                _categories[slot] = category;
                _messages[slot] = message;
                _exceptions[slot] = exception;
            }
            _written++;
            Mirror?.Invoke(ticks, level, category, message, exception);
        }
    }

    /// <summary>The kept entries as text lines, oldest first (an exception adds its full text on the following lines).</summary>
    public string[] FormatLines()
    {
        lock (_lock)
        {
            var count = (int)Math.Min(_written, Capacity);
            var lines = new string[count];
            var first = _written - count;
            var builder = new StringBuilder();
            for (var i = 0; i < count; i++)
            {
                var slot = (int)((first + i) % Capacity);
                builder.Clear();
                AppendLine(builder, _ticks[slot], _levels[slot], _categories[slot], _messages[slot]);
                if (_exceptions[slot] is { } exception) builder.Append('\n').Append(exception);
                lines[i] = Privacy.Shorten(builder.ToString());
            }
            return lines;
        }
    }

    /// <summary>Formats one entry: <c>HH:mm:ss.fff lvl category: message</c>, time in UTC.</summary>
    public static void AppendLine(StringBuilder builder, long utcTicks, LogLevel level, string category, string message) =>
        builder.Append(new DateTime(utcTicks, DateTimeKind.Utc).ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture))
            .Append(' ').Append(LevelName(level)).Append(' ').Append(category).Append(": ").Append(message);

    /// <summary>The console logger's four-letter level names.</summary>
    public static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Trace => "trce",
        LogLevel.Debug => "dbug",
        LogLevel.Information => "info",
        LogLevel.Warning => "warn",
        LogLevel.Error => "fail",
        LogLevel.Critical => "crit",
        _ => "none",
    };
}

/// <summary>Feeds every log message into a <see cref="LogRing"/>. Added to the app's logger factory by <see cref="CrashReportPlugin"/>.</summary>
internal sealed class LogRingProvider(LogRing ring) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new RingLogger(ring, categoryName);

    public void Dispose() { }

    private sealed class RingLogger(LogRing ring, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.None) return;
            ring.Add(category, logLevel, formatter(state, exception), exception);
        }
    }
}

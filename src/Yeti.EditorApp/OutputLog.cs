using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Yeti.EditorApp;

/// <summary>What an output line is, which picks its colour and filter.</summary>
internal enum OutputKind { Info, Warning, Error, Process }

/// <summary>One line of the Output panel. Build errors and warnings carry their source location.</summary>
internal sealed class OutputLine(string text, OutputKind kind, string? file = null, int line = 0, int column = 0)
{
    public readonly string Text = text;
    public readonly OutputKind Kind = kind;
    public readonly string? File = file;
    public readonly int Line = line;
    public readonly int Column = column;
}

/// <summary>
/// The editor's log, build output and child-process output, shown by the Output panel. Thread-safe: build and process
/// output arrive on worker threads. Keeps the newest <see cref="MaxLines"/> lines.
/// </summary>
internal sealed partial class OutputLog
{
    public const int MaxLines = 20_000;

    private readonly object _lock = new();
    private readonly List<OutputLine> _lines = [];
    private int _version;
    private int _errors;

    /// <summary>Changes whenever a line is added or the log is cleared.</summary>
    public int Version => Volatile.Read(ref _version);

    /// <summary>Build errors added since the last <see cref="ResetErrorCount"/>.</summary>
    public int ErrorCount => Volatile.Read(ref _errors);

    public void ResetErrorCount()
    {
        Volatile.Write(ref _errors, 0);
        lock (_lock) _errorTexts.Clear();
    }

    private readonly List<string> _errorTexts = [];

    /// <summary>The first few build errors since the last <see cref="ResetErrorCount"/>, without their paths; also those without a source line (a package that can't be restored).</summary>
    public string[] ErrorTexts()
    {
        lock (_lock) return [.. _errorTexts];
    }

    /// <summary>Also echo every line to the console (the supervisor's terminal).</summary>
    public bool EchoToConsole { get; set; } = true;

    /// <summary>Adds a line; MSBuild <c>file(line,col): error CODE: message</c> lines become clickable errors and warnings.</summary>
    public void Add(string text, OutputKind kind = OutputKind.Info, bool echo = true)
    {
        OutputLine line;
        var m = MsBuildDiagnostic().Match(text);
        if (m.Success)
        {
            var isError = m.Groups["sev"].Value == "error";
            if (isError) Interlocked.Increment(ref _errors);
            line = new OutputLine(text, isError ? OutputKind.Error : OutputKind.Warning, m.Groups["file"].Value.Trim(),
                int.Parse(m.Groups["line"].Value, CultureInfo.InvariantCulture), m.Groups["col"].Success ? int.Parse(m.Groups["col"].Value, CultureInfo.InvariantCulture) : 0);
        }
        else line = new OutputLine(text, kind);
        var error = BuildError().Match(text);
        lock (_lock)
        {
            if (error.Success && _errorTexts.Count < 3 && !_errorTexts.Contains(error.Groups["what"].Value)) _errorTexts.Add(error.Groups["what"].Value);
            _lines.Add(line);
            if (_lines.Count > MaxLines) _lines.RemoveRange(0, _lines.Count - MaxLines + MaxLines / 10);
            _version++;
        }
        if (echo && EchoToConsole) Console.WriteLine(text);
    }

    public void Clear()
    {
        lock (_lock)
        {
            _lines.Clear();
            _version++;
        }
    }

    /// <summary>Copies the lines into <paramref name="into"/> (cleared first) and returns the version copied.</summary>
    public int CopyTo(List<OutputLine> into)
    {
        lock (_lock)
        {
            into.Clear();
            into.AddRange(_lines);
            return _version;
        }
    }

    /// <summary>How many lines added so far contain both <paramref name="a"/> and <paramref name="b"/> (smoke checks).</summary>
    public int CountContaining(string a, string b)
    {
        lock (_lock)
        {
            var n = 0;
            foreach (var l in _lines)
                if (l.Text.Contains(a, StringComparison.Ordinal) && l.Text.Contains(b, StringComparison.Ordinal)) n++;
            return n;
        }
    }

    // C:\x\Foo.cs(12,5): error CS0103: The name 'x' does not exist ... [C:\x\Foo.csproj]
    [GeneratedRegex(@"^\s*(?<file>[^:(]?:?[^(]+?)\((?<line>\d+)(,(?<col>\d+))?(,\d+,\d+)?\)\s*:\s*(?<sev>error|warning)\s+\w+\s*:", RegexOptions.CultureInvariant)]
    private static partial Regex MsBuildDiagnostic();

    // ... : error NU1101: Unable to find package X. [C:\x\Foo.csproj]
    [GeneratedRegex(@":\s*error\s+(?<what>\w+\s*:.*?)(\s*\[[^\]]*\])?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex BuildError();
}

/// <summary>Sends the app's log (engine, game, editor) to an <see cref="OutputLog"/>.</summary>
internal sealed class OutputLoggerProvider(OutputLog output) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Logger(output);

    public void Dispose() { }

    /// <summary>Sends the editor's own log messages to the output panel.</summary>
    private sealed class Logger(OutputLog output) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var text = formatter(state, exception);
            if (exception != null) text += " " + exception.Message;
            output.Add(text, logLevel >= LogLevel.Error ? OutputKind.Error : logLevel == LogLevel.Warning ? OutputKind.Warning : OutputKind.Info, echo: false); // the app's console logger prints it
        }
    }
}

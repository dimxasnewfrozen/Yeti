using System.Globalization;
using System.Text.Json;

namespace Yeti.Diagnostics;

/// <summary>What kind of event a <see cref="CrashReport"/> records.</summary>
public enum CrashKind
{
    /// <summary>An exception nobody caught, on the main thread or any other (<c>"unhandled-exception"</c>). The process ends.</summary>
    UnhandledException,
    /// <summary>A report the game wrote itself with <see cref="CrashReports.WriteReport"/>, e.g. for a fatal error it caught (<c>"reported"</c>).</summary>
    Reported,
    /// <summary>
    /// The previous session didn't exit cleanly and left no report: a native crash, the process being killed (out of
    /// memory, Task Manager, a debugger stop) or power loss (<c>"abnormal-exit"</c>). Found at the next launch; it has
    /// no stack, only the log lines that survived.
    /// </summary>
    AbnormalExit,
}

/// <summary>
/// One crash report: a folder under <see cref="CrashReports.Folder"/> named <c>yyyyMMdd-HHmmss-&lt;pid&gt;</c> (UTC),
/// holding <c>report.json</c>, <c>log.txt</c> and, when one was written, a dump. The game reads these from
/// <see cref="CrashReports.Pending"/> at the next launch and uploads them if it wants to.
/// </summary>
public sealed class CrashReport
{
    /// <summary>The report's file name inside <see cref="Folder"/>.</summary>
    public const string ReportFileName = "report.json";

    /// <summary>The log's file name inside <see cref="Folder"/>.</summary>
    public const string LogFileName = "log.txt";

    internal const string HandledFileName = "handled";
    internal const int FormatVersion = 1;

    internal CrashReport(string folder) => Folder = folder;

    /// <summary>The report's folder: send it whole (report, log and dump) when uploading.</summary>
    public string Folder { get; }

    /// <summary>The folder's name, unique per report (<c>yyyyMMdd-HHmmss-&lt;pid&gt;</c>, UTC).</summary>
    public string Id => Path.GetFileName(Folder);

    /// <summary>The report file, <c>report.json</c>.</summary>
    public string ReportFile => Path.Combine(Folder, ReportFileName);

    /// <summary>The recent log lines, <c>log.txt</c>, oldest first.</summary>
    public string LogFile => Path.Combine(Folder, LogFileName);

    /// <summary>What happened.</summary>
    public CrashKind Kind { get; init; }

    /// <summary>A short reason, e.g. <c>"unhandled exception"</c> or the text given to <see cref="CrashReports.WriteReport"/>.</summary>
    public string Reason { get; init; } = "";

    /// <summary>When the report was written (UTC). For <see cref="CrashKind.AbnormalExit"/>, when it was found.</summary>
    public DateTimeOffset Time { get; init; }

    /// <summary>The game's name (<see cref="AppConfig.Name"/>).</summary>
    public string App { get; init; } = "";

    /// <summary>The game's version: its entry assembly's informational version (<c>-p:YetiAppVersion</c> when published with Yeti.Build).</summary>
    public string AppVersion { get; init; } = "";

    /// <summary>The exception's type name; <c>null</c> for <see cref="CrashKind.AbnormalExit"/>.</summary>
    public string? ExceptionType { get; init; }

    /// <summary>The exception's message (paths under the user's home folder shortened to <c>~</c>).</summary>
    public string? Message { get; init; }

    /// <summary>The exception's full text: type, message, stack and inner exceptions (home paths shortened).</summary>
    public string? ExceptionText { get; init; }

    /// <summary>The phase whose system threw, when a system did (e.g. <c>"FixedUpdate"</c>).</summary>
    public string? Phase { get; init; }

    /// <summary>The full type name of the system that threw, when a system did.</summary>
    public string? FailedSystem { get; init; }

    /// <summary>The name of the thread that threw (<c>null</c> when it had none).</summary>
    public string? Thread { get; init; }

    /// <summary>Whether the exception was thrown on the app's thread (the one that called <see cref="App.Run"/>); <c>null</c> when unknown.</summary>
    public bool? MainThread { get; init; }

    /// <summary>The dump file's full path, when one was written.</summary>
    public string? DumpFile { get; init; }

    /// <summary>Why no dump was written, when one was asked for and couldn't be.</summary>
    public string? DumpError { get; init; }

    /// <summary>The game's <see cref="CrashReports.AddContext"/> values and the client's device details.</summary>
    public IReadOnlyDictionary<string, string> Context { get; init; } = new Dictionary<string, string>();

    /// <summary>Whether the game called <see cref="CrashReports.MarkHandled"/> on it (a <c>handled</c> file in the folder).</summary>
    public bool IsHandled => File.Exists(Path.Combine(Folder, HandledFileName));

    /// <inheritdoc />
    public override string ToString() =>
        Kind == CrashKind.AbnormalExit ? $"{Id}: abnormal exit" : $"{Id}: {ExceptionType}: {Message}";

    /// <summary>Reads a report folder written by <see cref="CrashReports"/>; <c>null</c> if it has no readable <c>report.json</c>.</summary>
    internal static CrashReport? Load(string folder)
    {
        try
        {
            using var stream = File.OpenRead(Path.Combine(folder, ReportFileName));
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            var context = new Dictionary<string, string>();
            if (root.TryGetProperty("context", out var ctx) && ctx.ValueKind == JsonValueKind.Object)
                foreach (var property in ctx.EnumerateObject())
                    // Yeti writes strings; anything else (a hand edit, another tool) is kept as its JSON text, never thrown on:
                    // a report that can't be read must not stop the game launching.
                    context[property.Name] = property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString() ?? ""
                        : property.Value.GetRawText();
            root.TryGetProperty("app", out var app);
            root.TryGetProperty("exception", out var exception);
            root.TryGetProperty("thread", out var thread);
            root.TryGetProperty("dump", out var dump);
            var dumpFile = Str(dump, "file");
            return new CrashReport(folder)
            {
                Kind = ParseKind(Str(root, "kind")),
                Reason = Str(root, "reason") ?? "",
                Time = DateTimeOffset.TryParse(Str(root, "time"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : default,
                App = Str(app, "name") ?? "",
                AppVersion = Str(app, "version") ?? "",
                ExceptionType = Str(exception, "type"),
                Message = Str(exception, "message"),
                ExceptionText = Str(exception, "text"),
                Phase = Str(root, "phase"),
                FailedSystem = Str(root, "system"),
                Thread = Str(thread, "name"),
                MainThread = thread.ValueKind == JsonValueKind.Object && thread.TryGetProperty("main", out var main)
                    && main.ValueKind is JsonValueKind.True or JsonValueKind.False ? main.GetBoolean() : null,
                DumpFile = ContainedDump(folder, dumpFile),
                DumpError = Str(dump, "error"),
                Context = context,
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
            or FormatException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// The dump's path inside its own report folder, or <c>null</c>: only the file name from <c>report.json</c> is used, so a
    /// tampered report can't point an upload hook at another file on the machine.
    /// </summary>
    private static string? ContainedDump(string folder, string? dumpFile)
    {
        var name = string.IsNullOrEmpty(dumpFile) ? null : Path.GetFileName(dumpFile);
        if (string.IsNullOrEmpty(name) || name is "." or "..") return null;
        var root = Path.GetFullPath(folder);
        var path = Path.GetFullPath(Path.Combine(root, name));
        return string.Equals(Path.GetDirectoryName(path), root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ? path : null;
    }

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    internal static string KindName(CrashKind kind) => kind switch
    {
        CrashKind.UnhandledException => "unhandled-exception",
        CrashKind.Reported => "reported",
        _ => "abnormal-exit",
    };

    private static CrashKind ParseKind(string? name) => name switch
    {
        "unhandled-exception" => CrashKind.UnhandledException,
        "reported" => CrashKind.Reported,
        _ => CrashKind.AbnormalExit,
    };

    /// <summary>
    /// Writes <c>report.json</c> (format 1). Deterministic: everything comes from <paramref name="report"/> and
    /// <paramref name="info"/>, nothing is read here.
    /// </summary>
    internal static void WriteJson(Utf8JsonWriter json, CrashReport report, SystemInfo info, string? dumpKind)
    {
        json.WriteStartObject();
        json.WriteNumber("format", FormatVersion);
        json.WriteString("kind", KindName(report.Kind));
        json.WriteString("reason", report.Reason);
        json.WriteString("time", report.Time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));

        json.WriteStartObject("app");
        json.WriteString("name", report.App);
        json.WriteString("version", report.AppVersion);
        json.WriteString("yeti", info.YetiVersion);
        json.WriteString("dotnet", info.DotNet);
        json.WriteEndObject();

        json.WriteStartObject("os");
        json.WriteString("description", info.Os);
        json.WriteString("architecture", info.OsArchitecture);
        json.WriteString("processArchitecture", info.ProcessArchitecture);
        json.WriteEndObject();

        json.WriteStartObject("machine");
        json.WriteString("cpu", info.Cpu);
        json.WriteNumber("cores", info.Cores);
        json.WriteNumber("memoryBytes", info.MemoryBytes);
        json.WriteEndObject();

        json.WriteStartObject("process");
        json.WriteNumber("pid", info.ProcessId);
        json.WriteNumber("uptimeSeconds", Math.Round(info.UptimeSeconds, 3));
        json.WriteNumber("workingSetBytes", info.WorkingSetBytes);
        json.WriteEndObject();

        json.WriteStartObject("frame");
        json.WriteNumber("frame", info.Frame);
        json.WriteNumber("fixedTick", info.FixedTick);
        json.WriteStartArray("scenes");
        foreach (var scene in info.Scenes) json.WriteStringValue(scene);
        json.WriteEndArray();
        json.WriteEndObject();

        if (report.Thread != null || report.MainThread != null)
        {
            json.WriteStartObject("thread");
            if (report.Thread != null) json.WriteString("name", report.Thread);
            else json.WriteNull("name");
            if (report.MainThread is { } main) json.WriteBoolean("main", main);
            json.WriteEndObject();
        }
        if (report.Phase != null) json.WriteString("phase", report.Phase);
        if (report.FailedSystem != null) json.WriteString("system", report.FailedSystem);

        if (report.ExceptionType != null)
        {
            json.WriteStartObject("exception");
            json.WriteString("type", report.ExceptionType);
            json.WriteString("message", report.Message);
            json.WriteString("text", report.ExceptionText);
            json.WriteEndObject();
        }

        if (dumpKind != null)
        {
            json.WriteStartObject("dump");
            json.WriteString("kind", dumpKind);
            if (report.DumpFile != null) json.WriteString("file", Path.GetFileName(report.DumpFile));
            if (report.DumpError != null) json.WriteString("error", report.DumpError);
            json.WriteEndObject();
        }

        json.WriteStartObject("context");
        foreach (var pair in report.Context.OrderBy(p => p.Key, StringComparer.Ordinal))
            json.WriteString(pair.Key, pair.Value);
        json.WriteEndObject();
        json.WriteEndObject();
    }
}

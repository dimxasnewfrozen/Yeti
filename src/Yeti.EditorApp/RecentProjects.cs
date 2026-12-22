using System.Reflection;
using System.Text.Json;

namespace Yeti.EditorApp;

/// <summary>Where the editor keeps its own files, and what this build knows about the engine it came from.</summary>
internal static class EditorPaths
{
    /// <summary>Environment variable naming another folder for <see cref="UserDirectory"/> (a full path): test runs and CI use it.</summary>
    public const string UserDirectoryVariable = "YETI_EDITOR_DATA";

    /// <summary>
    /// The per-user editor folder: <c>%APPDATA%/Yeti/editor</c> on Windows, <c>~/.config/Yeti/editor</c> on Linux, or
    /// <c>$YETI_EDITOR_DATA</c> when that is a full path.
    /// </summary>
    public static string UserDirectory
    {
        get
        {
            var dir = UserDirectoryOverride
                ?? (Environment.GetEnvironmentVariable(UserDirectoryVariable) is { Length: > 0 } custom && Path.IsPathFullyQualified(custom) ? custom : null)
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "Yeti", "editor");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>Tests only: another folder for <see cref="UserDirectory"/>, so they never touch the user's files.</summary>
    internal static string? UserDirectoryOverride { get; set; }

    /// <summary>The <c>dotnet new</c> templates shipped next to the app.</summary>
    public static string Templates => Path.Combine(AppContext.BaseDirectory, "templates");

    /// <summary>
    /// The editor's private <c>dotnet new</c> template store (<c>--debug:custom-hive</c>), in
    /// <see cref="UserDirectory"/>: the hub installs and uses its templates there, never in the user's global store.
    /// </summary>
    public static string TemplateHive => Path.Combine(UserDirectory, "templates-hive");

    /// <summary>The default folder for new projects: <c>Documents/YetiProjects</c> (the home folder on Linux).</summary>
    public static string DefaultProjectsFolder
    {
        get
        {
            var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrEmpty(docs)) docs = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(docs, "YetiProjects");
        }
    }

    /// <summary>
    /// The engine source folder (<c>src/</c>) this editor was built from, if it still exists: new projects can use project
    /// references to it instead of packages (engine development).
    /// </summary>
    public static string? EngineSource
    {
        get
        {
            var dir = Metadata("YetiSource");
            return dir != null && File.Exists(Path.Combine(dir, "Yeti.Core", "Yeti.Core.csproj")) ? dir : null;
        }
    }

    /// <summary>The engine version this editor was built with; new projects reference this package version.</summary>
    public static string EngineVersion => Metadata("YetiVersion") ?? "0.1.0-preview.1";

    private static string? Metadata(string key)
    {
        foreach (var a in typeof(EditorPaths).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            if (a.Key == key) return a.Value;
        return null;
    }
}

/// <summary>Recently opened projects, newest first, in <c>recent.json</c> in <see cref="EditorPaths.UserDirectory"/>.</summary>
internal sealed class RecentProjects
{
    public const int Max = 12;

    /// <summary>A project opened before.</summary>
    public sealed record Entry(string Name, string Path, DateTime Opened);

    public List<Entry> Entries { get; private set; } = [];

    private static string FilePath => Path.Combine(EditorPaths.UserDirectory, "recent.json");

    public static RecentProjects Load()
    {
        var recent = new RecentProjects();
        try
        {
            if (File.Exists(FilePath))
                recent.Entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(FilePath), YetiProject.Json) ?? [];
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Yeti editor: ignoring unreadable {FilePath}: {e.Message}");
        }
        return recent;
    }

    /// <summary>Moves (or adds) <paramref name="project"/> to the top and saves.</summary>
    public void Touch(YetiProject project)
    {
        Entries.RemoveAll(e => SamePath(e.Path, project.FilePath));
        Entries.Insert(0, new Entry(project.Name, project.FilePath, DateTime.Now));
        if (Entries.Count > Max) Entries.RemoveRange(Max, Entries.Count - Max);
        Save();
    }

    public void Remove(Entry entry)
    {
        Entries.Remove(entry);
        Save();
    }

    private void Save()
    {
        try
        {
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Entries, YetiProject.Json));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Yeti editor: could not save {FilePath}: {e.Message}");
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

/// <summary>
/// Project folders the user trusts to build and run (opening a project builds and runs its code), in
/// <c>trusted.json</c> next to <c>recent.json</c>. The hub asks before the first open of any other path; projects it
/// creates are trusted automatically.
/// </summary>
internal sealed class TrustedProjects
{
    private List<string> _folders = [];

    private static string FilePath => Path.Combine(EditorPaths.UserDirectory, "trusted.json");

    private static StringComparison Comparison => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static TrustedProjects Load()
    {
        var trusted = new TrustedProjects();
        try
        {
            if (File.Exists(FilePath))
                trusted._folders = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(FilePath), YetiProject.Json) ?? [];
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Yeti editor: ignoring unreadable {FilePath}: {e.Message}");
        }
        return trusted;
    }

    /// <summary>Whether <paramref name="project"/>'s folder is trusted.</summary>
    public bool IsTrusted(YetiProject project) => _folders.Any(f => string.Equals(f, Key(project), Comparison));

    /// <summary>Trusts <paramref name="project"/>'s folder and saves.</summary>
    public void Trust(YetiProject project) => Trust(project.Directory);

    /// <summary>Trusts <paramref name="folder"/> and saves.</summary>
    public void Trust(string folder)
    {
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (_folders.Any(f => string.Equals(f, key, Comparison))) return;
        _folders.Add(key);
        try
        {
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_folders, YetiProject.Json));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Yeti editor: could not save {FilePath}: {e.Message}");
        }
    }

    private static string Key(YetiProject project) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.Directory));
}

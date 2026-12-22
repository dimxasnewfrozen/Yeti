using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yeti.EditorApp;

/// <summary>
/// <c>yeti.project.json</c>: what the editor needs to open a game. Paths are relative to the file's folder.
/// </summary>
/// <remarks>
/// <code>
/// {
///   "name": "MyGame",
///   "gameplayProject": "MyGame.Shared/MyGame.Shared.csproj",
///   "gamePlugin": "MyGame.MyGamePlugin",
///   "assets": "assets",
///   "startupScene": "main.scene.json",
///   "clientProject": "MyGame.Client/MyGame.Client.csproj",
///   "serverProject": "MyGame.Server/MyGame.Server.csproj",
///   "editorPlugins": { "project": "MyGame.Editor/MyGame.Editor.csproj", "types": ["MyGame.Editor.MyGameEditorPlugin"] },
///   "packages": [{ "id": "physics3d", "settings": { "Yeti.Physics3D.Physics3DConfig": { "SubSteps": 8 } } }]
/// }
/// </code>
/// </remarks>
internal sealed class YetiProject
{
    public const string FileName = "yeti.project.json";

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Display name; the window title.</summary>
    public string Name { get; set; } = "";

    /// <summary>The gameplay library (<c>*.Shared.csproj</c>) the editor builds and loads.</summary>
    public string GameplayProject { get; set; } = "";

    /// <summary>Full name of the gameplay library's <c>IPlugin</c> (parameterless constructor).</summary>
    public string GamePlugin { get; set; } = "";

    /// <summary>The source asset folder (the editor's asset root, so saves land in source, not in <c>bin/</c>).</summary>
    public string Assets { get; set; } = "assets";

    /// <summary>The scene opened in edit mode, relative to <see cref="Assets"/>.</summary>
    public string? StartupScene { get; set; }

    /// <summary>The windowed game (Build &amp; Run). Optional.</summary>
    public string? ClientProject { get; set; }

    /// <summary>The headless server (Run Server + Clients). Optional.</summary>
    public string? ServerProject { get; set; }

    /// <summary>
    /// The game's editor extensions for YetiEditor. Optional: a class library referencing <c>Yeti.Editor</c> and the
    /// gameplay project, built and loaded with the game, and the <c>IPlugin</c> types in it to add after the editor.
    /// </summary>
    public EditorPluginsEntry? EditorPlugins { get; set; }

    /// <summary>The <c>editorPlugins</c> entry of <c>yeti.project.json</c>.</summary>
    public sealed class EditorPluginsEntry
    {
        /// <summary>The editor extension project (<c>*.Editor.csproj</c>), relative to the project file.</summary>
        public string Project { get; set; } = "";

        /// <summary>Full names of the <c>IPlugin</c> types to add (parameterless constructors), in order.</summary>
        public List<string> Types { get; set; } = [];
    }

    /// <summary>The packages added in the Packages panel, and their settings (<see cref="PackageProject"/>). Optional.</summary>
    public List<PackageEntry>? Packages { get; set; }

    /// <summary>The project file's full path (not saved).</summary>
    [JsonIgnore] public string FilePath { get; private set; } = "";

    /// <summary>The project folder (not saved).</summary>
    [JsonIgnore] public string Directory => Path.GetDirectoryName(FilePath)!;

    public string GameplayProjectPath => Resolve(GameplayProject);
    public string AssetsPath => Resolve(Assets);
    public string? ClientProjectPath => string.IsNullOrWhiteSpace(ClientProject) ? null : Resolve(ClientProject);
    public string? ServerProjectPath => string.IsNullOrWhiteSpace(ServerProject) ? null : Resolve(ServerProject);
    public string? EditorPluginsProjectPath => string.IsNullOrWhiteSpace(EditorPlugins?.Project) ? null : Resolve(EditorPlugins.Project);

    /// <summary>
    /// What the editor builds before it loads the game: the editor plugins' project when there is one (it references the
    /// gameplay project, so that builds too), else the gameplay project.
    /// </summary>
    public string BuildProjectPath => EditorPluginsProjectPath ?? GameplayProjectPath;

    /// <summary>The editor's per-project working folder (layout, reload session); the templates git-ignore it.</summary>
    public string StateDirectory => Path.Combine(Directory, ".yeti");

    private string Resolve(string relative) => Path.GetFullPath(relative, Directory);

    /// <summary>A message when <paramref name="value"/> (the <paramref name="key"/> setting) resolves outside the project folder, else null.</summary>
    private string? Outside(string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var full = Resolve(value);
        if (!IsInside(Directory, full))
            return $"\"{key}\" ({value}) resolves to {full}, outside the project folder {Directory}. Project paths must stay inside the project.";
        // A link inside the project that points out of it counts as outside too.
        try
        {
            FileSystemInfo info = System.IO.Directory.Exists(full) ? new DirectoryInfo(full) : new FileInfo(full);
            if (info.Exists && info.ResolveLinkTarget(returnFinalTarget: true) is { } target && !IsInside(Directory, target.FullName))
                return $"\"{key}\" ({value}) is a link to {target.FullName}, outside the project folder {Directory}. Project paths must stay inside the project.";
        }
        catch (IOException) { } // a broken link: the existence checks below report it
        return null;
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="folder"/> or inside it (both full paths).</summary>
    private static bool IsInside(string folder, string path)
    {
        var relative = Path.GetRelativePath(folder, path);
        return relative == "." || (!Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !relative.StartsWith("../", StringComparison.Ordinal));
    }

    /// <summary>
    /// Loads <paramref name="path"/>: a <c>yeti.project.json</c> or a folder holding one. Throws with a readable
    /// message when it is missing or invalid.
    /// </summary>
    public static YetiProject Load(string path)
    {
        path = Path.GetFullPath(path.Trim().Trim('"'));
        if (System.IO.Directory.Exists(path)) path = Path.Combine(path, FileName);
        if (!File.Exists(path)) throw new FileNotFoundException($"No {FileName} at {path}.");
        YetiProject? project;
        try { project = JsonSerializer.Deserialize<YetiProject>(File.ReadAllText(path), Json); }
        catch (JsonException e) { throw new InvalidDataException($"{path} is not valid JSON: {e.Message}"); }
        if (project == null) throw new InvalidDataException($"{path} is empty.");
        project.FilePath = path;
        var problem = project.Validate();
        if (problem != null) throw new InvalidDataException($"{path}: {problem}");
        return project;
    }

    /// <summary>The first problem that stops the project from opening, or null.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Name)) return "\"name\" is missing.";
        if (string.IsNullOrWhiteSpace(GameplayProject)) return "\"gameplayProject\" is missing.";
        // Every path stays inside the project folder: the editor builds, runs and writes what they name.
        var outside = Outside("gameplayProject", GameplayProject) ?? Outside("assets", Assets) ?? Outside("clientProject", ClientProject)
            ?? Outside("serverProject", ServerProject) ?? Outside("editorPlugins.project", EditorPlugins?.Project);
        if (outside != null) return outside;
        if (StartupScene is { Length: > 0 } scene && !IsInside(AssetsPath, Path.GetFullPath(scene, AssetsPath)))
            return $"\"startupScene\" ({scene}) is outside the asset folder; it must name a scene inside it.";
        if (!File.Exists(GameplayProjectPath)) return $"the gameplay project {GameplayProjectPath} doesn't exist.";
        if (string.IsNullOrWhiteSpace(GamePlugin)) return "\"gamePlugin\" (the gameplay IPlugin's full type name) is missing.";
        if (!System.IO.Directory.Exists(AssetsPath)) return $"the asset folder {AssetsPath} doesn't exist.";
        if (ClientProjectPath is { } c && !File.Exists(c)) return $"the client project {c} doesn't exist.";
        if (ServerProjectPath is { } s && !File.Exists(s)) return $"the server project {s} doesn't exist.";
        if (EditorPlugins != null)
        {
            if (EditorPluginsProjectPath is not { } e) return "\"editorPlugins\" needs a \"project\" (the editor extension .csproj).";
            if (!File.Exists(e)) return $"the editor plugins project {e} doesn't exist.";
            if (EditorPlugins.Types.Count == 0 || EditorPlugins.Types.Any(string.IsNullOrWhiteSpace))
                return "\"editorPlugins\" needs \"types\": the full names of the IPlugin types to add.";
        }
        return null;
    }
}

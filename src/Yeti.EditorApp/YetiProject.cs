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
///   "serverProject": "MyGame.Server/MyGame.Server.csproj"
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

    /// <summary>The project file's full path (not saved).</summary>
    [JsonIgnore] public string FilePath { get; private set; } = "";

    /// <summary>The project folder (not saved).</summary>
    [JsonIgnore] public string Directory => Path.GetDirectoryName(FilePath)!;

    public string GameplayProjectPath => Resolve(GameplayProject);
    public string AssetsPath => Resolve(Assets);
    public string? ClientProjectPath => string.IsNullOrWhiteSpace(ClientProject) ? null : Resolve(ClientProject);
    public string? ServerProjectPath => string.IsNullOrWhiteSpace(ServerProject) ? null : Resolve(ServerProject);

    /// <summary>The editor's per-project working folder (layout, reload session); the templates git-ignore it.</summary>
    public string StateDirectory => Path.Combine(Directory, ".yeti");

    private string Resolve(string relative) => Path.GetFullPath(relative, Directory);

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
        if (!File.Exists(GameplayProjectPath)) return $"the gameplay project {GameplayProjectPath} doesn't exist.";
        if (string.IsNullOrWhiteSpace(GamePlugin)) return "\"gamePlugin\" (the gameplay IPlugin's full type name) is missing.";
        if (!System.IO.Directory.Exists(AssetsPath)) return $"the asset folder {AssetsPath} doesn't exist.";
        if (ClientProjectPath is { } c && !File.Exists(c)) return $"the client project {c} doesn't exist.";
        if (ServerProjectPath is { } s && !File.Exists(s)) return $"the server project {s} doesn't exist.";
        return null;
    }
}

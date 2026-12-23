using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Yeti.EditorApp;

/// <summary>Which of a game's projects a part of a package goes into.</summary>
internal enum PackageSide
{
    /// <summary>The gameplay library: the client, the server and YetiEditor all run it.</summary>
    Shared,
    /// <summary>The windowed game.</summary>
    Client,
    /// <summary>The dedicated server.</summary>
    Server,
    /// <summary>YetiEditor itself, and the in-game editor of the client's Debug build.</summary>
    Editor,
}

/// <summary>One assembly of a package, where it goes and what it adds there (docs/design/packages.md).</summary>
internal sealed class PackagePart
{
    /// <summary>The NuGet package, which is also the assembly's name.</summary>
    public string Package { get; set; } = "";

    public PackageSide In { get; set; }

    /// <summary>Ids of packages that must be in the project too, for a bridge between two features.</summary>
    public List<string> With { get; set; } = [];

    /// <summary>The full name of the <c>IPlugin</c> to add, or null for a part that is only referenced.</summary>
    public string? Plugin { get; set; }

    /// <summary>Plugins the app must have, as <c>"type, assembly"</c>.</summary>
    public List<string> Needs { get; set; } = [];

    /// <summary>The full names of the settings types.</summary>
    public List<string> Settings { get; set; } = [];

    /// <summary>Settings to write when the package is added, by settings type.</summary>
    public Dictionary<string, JsonObject> Initial { get; set; } = [];

    /// <summary>A client part that YetiEditor adds too, so Play shows it.</summary>
    public bool Preview { get; set; }

    /// <summary>A type of this part's assembly, or null when it isn't loaded.</summary>
    public Type? Find(string fullName) => Type.GetType($"{fullName}, {Package}", throwOnError: false);
}

/// <summary>A feature a project can add: what a <c>yeti.package.json</c> says about it.</summary>
internal sealed class PackageInfo
{
    /// <summary>Its name in <c>yeti.project.json</c>.</summary>
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>What it is for, in a sentence or two.</summary>
    public string Summary { get; set; } = "";

    /// <summary>The guide's file name, without its extension.</summary>
    public string? Guide { get; set; }

    /// <summary>Ids of packages it can't work without.</summary>
    public List<string> Requires { get; set; } = [];

    /// <summary>Extensions of asset files that only this package reads.</summary>
    public List<string> Files { get; set; } = [];

    public List<PackagePart> Parts { get; set; } = [];
}

/// <summary>The packages the panel lists: Yeti's own, from the descriptions built into the editor.</summary>
internal static class PackageCatalog
{
    private const string Prefix = "yeti.package/";

    private static readonly JsonSerializerOptions Json = new(YetiProject.Json) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    private static readonly Lazy<IReadOnlyList<PackageInfo>> LazyYeti = new(Load);

    /// <summary>Yeti's optional packages, by name.</summary>
    public static IReadOnlyList<PackageInfo> Yeti => LazyYeti.Value;

    public static PackageInfo Parse(string json) => JsonSerializer.Deserialize<PackageInfo>(json, Json) ?? throw new InvalidDataException("The package description is empty.");

    private static List<PackageInfo> Load()
    {
        var assembly = typeof(PackageCatalog).Assembly;
        var packages = new List<PackageInfo>();
        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            packages.Add(Parse(reader.ReadToEnd()));
        }
        packages.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return packages;
    }
}

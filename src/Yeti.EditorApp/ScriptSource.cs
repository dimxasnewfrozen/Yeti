using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Yeti.EditorApp;

/// <summary>
/// The game's script files: new ones from a starter, copies of ones from elsewhere, and finding the file a script is in. They
/// live in the <c>Scripts</c> folder of the gameplay project, which compiles every C# file under it.
/// </summary>
internal static partial class ScriptSource
{
    private static readonly HashSet<string> Keywords =
    [
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const", "continue", "decimal", "default",
        "delegate", "do", "double", "else", "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for", "foreach", "goto",
        "if", "implicit", "in", "int", "interface", "internal", "is", "lock", "long", "namespace", "new", "null", "object", "operator", "out",
        "override", "params", "private", "protected", "public", "readonly", "record", "ref", "return", "sbyte", "sealed", "short", "sizeof",
        "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe",
        "ushort", "using", "virtual", "void", "volatile", "while",
    ];

    /// <summary>Names the starter script itself uses.</summary>
    private static readonly HashSet<string> Used = ["Script", "Entity", "World", "App", "Time", "Resources", "Vector3", "Quaternion", "Transform3D", "Yeti", "System"];

    /// <summary>The folder scripts go into.</summary>
    public static string Folder(YetiProject project) => Path.Combine(Path.GetDirectoryName(project.GameplayProjectPath)!, "Scripts");

    /// <summary>The game's namespace: its plugin's, else the gameplay project's root namespace, else the project's name made valid.</summary>
    public static string NamespaceOf(YetiProject project)
    {
        var dot = project.GamePlugin.LastIndexOf('.');
        if (dot > 0) return project.GamePlugin[..dot];
        try
        {
            if (XDocument.Load(project.GameplayProjectPath).Descendants().FirstOrDefault(static e => e.Name.LocalName == "RootNamespace")?.Value.Trim() is { Length: > 0 } root) return root;
        }
        catch (Exception e) when (e is XmlException or IOException) { } // fall back to the file's name
        return string.Join('.', Path.GetFileNameWithoutExtension(project.GameplayProjectPath).Split('.').Select(static part =>
        {
            var name = NotInNames().Replace(part, "_");
            return name.Length == 0 || char.IsDigit(name[0]) || Keywords.Contains(name) ? "_" + name : name;
        }));
    }

    /// <summary>Why a new script can't have this name, or null.</summary>
    /// <param name="project">The game.</param>
    /// <param name="name">The class's and the file's name.</param>
    /// <param name="isTaken">Whether the game has a type with this full name already.</param>
    public static string? CheckName(YetiProject project, string name, Func<string, bool> isTaken)
    {
        if (name.Length == 0) return "Give it a name.";
        if (char.IsDigit(name[0])) return "A name can't start with a digit.";
        if (!name.All(static c => char.IsLetterOrDigit(c) || c == '_')) return "Use only letters, digits and _, without spaces: DoorOpener.";
        if (name.Length > 80) return "That name is too long.";
        if (Keywords.Contains(name)) return $"\"{name}\" is a word of the C# language.";
        if (Used.Contains(name)) return $"Scripts already use the name {name} for something: pick another.";
        if (File.Exists(Path.Combine(Folder(project), name + ".cs"))) return $"There is a Scripts/{name}.cs already.";
        return isTaken($"{NamespaceOf(project)}.{name}") ? $"The game already has something called {name}." : null;
    }

    /// <summary>Writes a starter script and returns its path. Never writes over a file.</summary>
    /// <exception cref="IOException">The file exists, or can't be written.</exception>
    public static string Create(YetiProject project, string name)
    {
        var path = Path.Combine(Folder(project), name + ".cs");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write));
        writer.Write(Starter(NamespaceOf(project), name));
        return path;
    }

    // No fields of its own: scenes save them, and would warn about them once the reader writes their own class over it.
    internal static string Starter(string @namespace, string name) => $$"""
        using Yeti;
        using Yeti.Scripting;
        using Yeti.Transforms;

        namespace {{@namespace}};

        /// <summary>What this script does. The inspector shows this text as its help.</summary>
        public sealed class {{name}} : Script
        {
            // Public fields show in the inspector, and each object keeps its own value:
            // public float Speed = 1f;

            /// <summary>Runs once, before the first update.</summary>
            public override void OnStart()
            {
            }

            /// <summary>Runs every frame. Delta is the time since the last one, in seconds.</summary>
            public override void OnUpdate()
            {
                // To move the object, for example:
                // Entity.Get<Transform3D>().Position.Y += 1f * Delta;
            }
        }

        """;

    /// <summary>Copies a script file into <c>Scripts</c> and returns the copy's path.</summary>
    /// <param name="project">The game.</param>
    /// <param name="file">The file to copy.</param>
    /// <param name="replace">Whether to write over a file with that name.</param>
    /// <exception cref="IOException">There is a file with that name and <paramref name="replace"/> is off, or it can't be copied.</exception>
    public static string Import(YetiProject project, string file, bool replace)
    {
        var target = Path.Combine(Folder(project), Path.GetFileName(file));
        if (string.Equals(Path.GetFullPath(file), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) return target;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(file, target, replace);
        return target;
    }

    /// <summary>The full names of the script classes a C# file declares, by its text.</summary>
    public static List<string> ScriptsIn(string text)
    {
        var @namespace = NamespaceLine().Match(text) is { Success: true } n ? n.Groups[1].Value + "." : "";
        return [.. ScriptClass().Matches(text).Select(m => @namespace + m.Groups[1].Value)];
    }

    /// <summary>The C# file of the gameplay project that declares <paramref name="type"/>, or null.</summary>
    public static string? FindFile(YetiProject project, Type type)
    {
        var root = Path.GetDirectoryName(project.GameplayProjectPath)!;
        var declares = new Regex($@"\bclass\s+{Regex.Escape(type.Name)}\b", RegexOptions.CultureInvariant);
        try
        {
            // The file named after it first, then any.
            return Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                .Where(static f => !IsBuildOutput(f))
                .OrderBy(f => !Path.GetFileNameWithoutExtension(f).Equals(type.Name, StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault(f => declares.IsMatch(File.ReadAllText(f)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool IsBuildOutput(string file)
    {
        var path = file.Replace('\\', '/');
        return path.Contains("/obj/", StringComparison.OrdinalIgnoreCase) || path.Contains("/bin/", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"[^\p{L}\p{Nd}_]")]
    private static partial Regex NotInNames();

    [GeneratedRegex(@"^\s*namespace\s+([\w.]+)", RegexOptions.Multiline)]
    private static partial Regex NamespaceLine();

    [GeneratedRegex(@"\bclass\s+(\w+)\s*:\s*(?:[\w.]+\.)?Script\b")]
    private static partial Regex ScriptClass();
}

/// <summary>
/// Scripts to attach once the game that has them is built: kept in <c>.yeti/pending-scripts.json</c>, so they survive the
/// reload, and a build that fails in between.
/// </summary>
internal static class PendingScripts
{
    /// <summary>A script waiting for its objects.</summary>
    public sealed class Entry
    {
        /// <summary>The script's full name.</summary>
        public string Script { get; set; } = "";

        /// <summary>Its file; the entry is dropped when it is gone.</summary>
        public string File { get; set; } = "";

        /// <summary>The scene the objects are in.</summary>
        public string Scene { get; set; } = "";

        /// <summary>The objects, by their id in the scene.</summary>
        public List<int> Objects { get; set; } = [];
    }

    private static string PathFor(YetiProject project) => Path.Combine(project.StateDirectory, "pending-scripts.json");

    public static List<Entry> Load(YetiProject project)
    {
        try { return File.Exists(PathFor(project)) ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(PathFor(project)), YetiProject.Json) ?? [] : []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    public static void Save(YetiProject project, List<Entry> entries)
    {
        if (entries.Count == 0)
        {
            if (File.Exists(PathFor(project))) File.Delete(PathFor(project));
            return;
        }
        Directory.CreateDirectory(project.StateDirectory);
        File.WriteAllText(PathFor(project), JsonSerializer.Serialize(entries, YetiProject.Json));
    }
}

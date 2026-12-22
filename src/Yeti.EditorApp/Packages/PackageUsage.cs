using System.Reflection;
using System.Text.RegularExpressions;
using Yeti.Editor;

namespace Yeti.EditorApp;

/// <summary>Finds the scenes, prefabs, data assets and code of a project that use a package.</summary>
internal static partial class PackageUsage
{
    /// <summary>A file that uses the package.</summary>
    /// <param name="File">Relative to the project folder.</param>
    /// <param name="Line">The first line that does; 0 for a file of the package's own type.</param>
    /// <param name="What">What it uses there: type names, or a namespace.</param>
    public sealed record Use(string File, int Line, string What);

    /// <summary>The files that use <paramref name="assemblies"/> or have one of <paramref name="extensions"/>, by path.</summary>
    public static List<Use> Find(YetiProject project, IReadOnlyList<Assembly> assemblies, IReadOnlyList<string> extensions)
    {
        var names = assemblies.SelectMany(PackageHost.FileNames).ToHashSet(StringComparer.Ordinal);
        var namespaces = assemblies.SelectMany(static a => a.GetExportedTypes()).Select(static t => t.Namespace).OfType<string>().Distinct().ToArray();
        var code = namespaces.Length > 0 ? new Regex($@"\b({string.Join('|', namespaces.Select(Regex.Escape))})\b", RegexOptions.CultureInvariant) : null;
        var uses = new List<Use>();
        foreach (var file in Files(project.AssetsPath))
        {
            if (extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) uses.Add(new Use(Relative(file), 0, "its own file type"));
            else if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) Search(file, TypesIn);
        }
        foreach (var file in code == null ? [] : Files(project.Directory))
            if (file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(file) != PackageCode.FileName) Search(file, NamespacesIn);
        uses.Sort(static (a, b) => string.Compare(a.File, b.File, StringComparison.OrdinalIgnoreCase));
        return uses;

        string Relative(string file) => Path.GetRelativePath(project.Directory, file).Replace('\\', '/');

        IEnumerable<string> TypesIn(string line) => Quoted().Matches(line).Select(static m => m.Groups[1].Value).Where(names.Contains).Select(static n => n[(n.LastIndexOf('.') + 1)..]);

        IEnumerable<string> NamespacesIn(string line) => line.TrimStart().StartsWith("//", StringComparison.Ordinal) ? [] : code!.Matches(line).Select(static m => m.Value);

        void Search(string file, Func<string, IEnumerable<string>> find)
        {
            var (first, number) = (0, 0);
            var found = new List<string>();
            foreach (var line in File.ReadLines(file))
            {
                number++;
                foreach (var name in find(line))
                {
                    if (first == 0) first = number;
                    if (!found.Contains(name)) found.Add(name);
                }
            }
            if (first > 0) uses.Add(new Use(Relative(file), first, string.Join(", ", found.Take(3)) + (found.Count > 3 ? ", ..." : "")));
        }
    }

    /// <summary>The files under a folder, without build output, the editor's own folder and other hidden ones.</summary>
    private static IEnumerable<string> Files(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder)) yield return file;
        foreach (var inner in Directory.EnumerateDirectories(folder))
        {
            var name = Path.GetFileName(inner);
            if (name is "bin" or "obj" or "dist" || name.StartsWith('.')) continue;
            foreach (var file in Files(inner)) yield return file;
        }
    }

    [GeneratedRegex("\"([\\w.+]+)\"")]
    private static partial Regex Quoted();
}

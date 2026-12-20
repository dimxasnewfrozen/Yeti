using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yeti.EditorApp;

/// <summary>
/// Housekeeping for the editor's private <c>dotnet new</c> hive (<see cref="EditorPaths.TemplateHive"/>). Every editor
/// build that created a project registered its own <c>templates</c> folder there, so builds from deleted worktrees and
/// temp folders leave stale entries, and several folders with the same template identities make <c>dotnet new</c> warn.
/// </summary>
internal static class TemplateHive
{
    /// <summary>The hive's list of installed template packages.</summary>
    public const string PackagesFile = "packages.json";

    /// <summary>
    /// Removes from <paramref name="hive"/>'s <c>packages.json</c> every package whose folder or file no longer exists, and
    /// every template folder whose template identities are already provided by <paramref name="bundled"/> (the editor's
    /// own templates, which win) or by a folder listed earlier. Drops the hive's template caches when it changed anything,
    /// so <c>dotnet new</c> rebuilds them. Returns how many entries it removed; a missing or unreadable file removes none.
    /// </summary>
    public static int Prune(string hive, string bundled)
    {
        var file = Path.Combine(hive, PackagesFile);
        if (!File.Exists(file)) return 0;
        JsonObject? root;
        try { root = JsonNode.Parse(File.ReadAllText(file)) as JsonObject; }
        catch (Exception e) when (e is JsonException or IOException) { return 0; }
        if (root?["Packages"] is not JsonArray packages) return 0;

        var bundledPath = Normalize(bundled);
        var seen = new HashSet<string>(Identities(bundled), StringComparer.OrdinalIgnoreCase);
        var removed = 0;
        for (var i = 0; i < packages.Count; i++)
        {
            var uri = packages[i]?["MountPointUri"]?.GetValue<string>();
            if (string.IsNullOrEmpty(uri)) continue;
            bool drop;
            if (!Directory.Exists(uri)) drop = !File.Exists(uri); // a deleted folder or package
            else if (string.Equals(Normalize(uri), bundledPath, PathComparison)) drop = false;
            else
            {
                var ids = Identities(uri);
                drop = ids.Count > 0 && ids.Any(seen.Contains);
                if (!drop) seen.UnionWith(ids);
            }
            if (!drop) continue;
            packages.RemoveAt(i--);
            removed++;
        }
        if (removed == 0) return 0;

        File.WriteAllText(file, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        var caches = Path.Combine(hive, "dotnetcli");
        if (Directory.Exists(caches))
            foreach (var cache in Directory.EnumerateFiles(caches, "templatecache.json", SearchOption.AllDirectories))
            {
                try { File.Delete(cache); }
                catch (IOException) { } // dotnet new rebuilds it when it can
            }
        return removed;
    }

    /// <summary>The template identities (<c>identity</c> in each <c>.template.config/template.json</c>) under a folder, up to three levels down.</summary>
    internal static List<string> Identities(string folder)
    {
        var ids = new List<string>();
        if (!Directory.Exists(folder)) return ids;
        foreach (var config in Directory.EnumerateDirectories(folder, ".template.config", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, AttributesToSkip = 0 }))
        {
            var json = Path.Combine(config, "template.json");
            if (!File.Exists(json)) continue;
            try
            {
                if (JsonNode.Parse(File.ReadAllText(json))?["identity"]?.GetValue<string>() is { Length: > 0 } id) ids.Add(id);
            }
            catch (Exception e) when (e is JsonException or IOException or InvalidOperationException) { }
        }
        return ids;
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}

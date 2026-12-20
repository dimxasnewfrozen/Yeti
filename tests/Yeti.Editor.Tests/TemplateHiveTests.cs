using System.Text.Json.Nodes;
using Yeti.EditorApp;

namespace Yeti.Editor.Tests;

/// <summary>The editor's template hive drops registrations of deleted folders and duplicates of its own templates.</summary>
public class TemplateHiveTests
{
    private static string TemplateFolder(string root, params string[] identities)
    {
        foreach (var id in identities)
        {
            var config = Path.Combine(root, id.ToLowerInvariant(), ".template.config");
            Directory.CreateDirectory(config);
            File.WriteAllText(Path.Combine(config, "template.json"), $$"""{ "identity": "{{id}}", "shortName": "x" }""");
        }
        return root;
    }

    private static void WritePackages(string hive, params string[] mountPoints)
    {
        var packages = new JsonArray();
        foreach (var m in mountPoints)
            packages.Add(new JsonObject { ["InstallerId"] = "f01dea33-e89c-46d1-89c2-1ca1f394c5aa", ["LastChangeTime"] = "2026-12-18T00:06:14Z", ["MountPointUri"] = m });
        Directory.CreateDirectory(hive);
        File.WriteAllText(Path.Combine(hive, TemplateHive.PackagesFile), new JsonObject { ["Packages"] = packages }.ToJsonString());
    }

    private static List<string> MountPoints(string hive) =>
        [.. ((JsonArray)JsonNode.Parse(File.ReadAllText(Path.Combine(hive, TemplateHive.PackagesFile)))!["Packages"]!).Select(p => p!["MountPointUri"]!.GetValue<string>())];

    [Fact]
    public void Prune_drops_missing_folders_and_duplicates_of_the_bundled_templates()
    {
        using var dir = new TempDir();
        var bundled = TemplateFolder(dir["editor/templates"], "Yeti.Templates.2DGame", "Yeti.Templates.3DGame");
        var oldBuild = TemplateFolder(dir["old-worktree/templates"], "Yeti.Templates.2DGame", "Yeti.Templates.3DGame");
        var other = TemplateFolder(dir["other/templates"], "Acme.Templates.Thing");
        var otherCopy = TemplateFolder(dir["other-copy/templates"], "Acme.Templates.Thing");
        var nupkg = dir["packages/Some.Templates.1.0.0.nupkg"];
        Directory.CreateDirectory(dir["packages"]);
        File.WriteAllText(nupkg, "");
        var hive = dir["hive"];
        var deleted = dir["deleted-scratchpad/templates"];
        WritePackages(hive, deleted, oldBuild, bundled, other, otherCopy, nupkg);
        var cache = Path.Combine(hive, "dotnetcli", "11.0.101", "templatecache.json");
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        File.WriteAllText(cache, "{}");

        Assert.Equal(3, TemplateHive.Prune(hive, bundled));
        // Kept: the editor's own folder, the first folder with other identities, and an existing package file.
        Assert.Equal([bundled, other, nupkg], MountPoints(hive));
        Assert.False(File.Exists(cache)); // dotnet new rebuilds its cache

        Assert.Equal(0, TemplateHive.Prune(hive, bundled)); // nothing left to do
    }

    [Fact]
    public void Prune_leaves_a_missing_or_unreadable_hive_alone()
    {
        using var dir = new TempDir();
        Assert.Equal(0, TemplateHive.Prune(dir["no-hive"], dir["templates"]));
        Directory.CreateDirectory(dir["hive"]);
        File.WriteAllText(dir["hive/packages.json"], "not json");
        Assert.Equal(0, TemplateHive.Prune(dir["hive"], dir["templates"]));
        Assert.Equal("not json", File.ReadAllText(dir["hive/packages.json"]));
    }

    [Fact]
    public void Identities_come_from_the_shipped_templates()
    {
        var ids = TemplateHive.Identities(Path.Combine(Repo.Root, "templates", "content"));
        Assert.Contains("Yeti.Templates.2DGame", ids);
        Assert.Contains("Yeti.Templates.3DGame", ids);
        Assert.Contains("Yeti.Templates.NetworkedGame", ids);
    }
}

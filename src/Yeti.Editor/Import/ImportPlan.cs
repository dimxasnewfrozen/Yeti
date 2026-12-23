using System.Text.Json;

namespace Yeti.Editor;

/// <summary>What to do with a file whose name is taken in the project.</summary>
internal enum ImportConflict
{
    /// <summary>Write over the project's file.</summary>
    Replace,

    /// <summary>Copy it under a free name.</summary>
    KeepBoth,
}

/// <summary>
/// Copying files from anywhere on the disk into the project: which files come along (a <c>.gltf</c>'s buffers and textures, an
/// <c>.obj</c>'s materials), where they go, what is in the way, and what Yeti can't use. Nothing is written until
/// <see cref="Copy"/>.
/// </summary>
internal sealed class ImportPlan
{
    /// <summary>A file to import with the files it needs, whose places relative to it are kept.</summary>
    /// <param name="Source">The file's full path.</param>
    /// <param name="Target">Where it goes, relative to the asset root.</param>
    /// <param name="Needs">The files it refers to: full path, and path relative to it.</param>
    public sealed record Item(string Source, string Target, IReadOnlyList<(string Source, string Relative)> Needs);

    private readonly string _root;

    private ImportPlan(string root) => _root = Path.GetFullPath(root);

    /// <summary>The files to copy.</summary>
    public List<Item> Items { get; } = [];

    /// <summary>Files that can't be imported, and why.</summary>
    public List<(string File, string Why)> Refused { get; } = [];

    /// <summary>C# files, which go into the game's code instead.</summary>
    public List<string> Scripts { get; } = [];

    /// <summary>Plans the import of <paramref name="files"/> (files or whole folders) into <paramref name="folder"/> under the asset root.</summary>
    /// <param name="files">Full paths.</param>
    /// <param name="root">The asset root.</param>
    /// <param name="folder">The folder to put them in, relative to the root; empty for the root.</param>
    /// <param name="isKnown">Whether some loader reads files with this extension (with its dot, lower case).</param>
    public static ImportPlan Make(IEnumerable<string> files, string root, string folder, Func<string, bool> isKnown)
    {
        var plan = new ImportPlan(root);
        var chosen = new List<(string Source, string Target)>();
        foreach (var file in files)
        {
            if (Directory.Exists(file))
            {
                var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(file));
                foreach (var inside in Directory.EnumerateFiles(file, "*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
                    chosen.Add((inside, Combine(folder, name + "/" + Path.GetRelativePath(file, inside).Replace('\\', '/'))));
            }
            else if (File.Exists(file)) chosen.Add((Path.GetFullPath(file), Combine(folder, Path.GetFileName(file))));
            else plan.Refused.Add((file, "It doesn't exist."));
        }
        // What a chosen file brings along isn't imported a second time by itself.
        var brought = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new List<Item>();
        foreach (var (source, target) in chosen)
        {
            var extension = Path.GetExtension(source).ToLowerInvariant();
            if (extension == ".cs")
            {
                plan.Scripts.Add(source);
                continue;
            }
            var needs = extension is ".gltf" or ".obj" or ".fnt" ? NeedsOf(source, plan.Refused) : [];
            foreach (var (needed, _) in needs) brought.Add(needed);
            items.Add(new Item(source, target, needs));
        }
        foreach (var item in items)
        {
            if (brought.Contains(item.Source)) continue;
            if (WhyNot(item.Source, isKnown) is { } why) plan.Refused.Add((item.Source, why));
            else plan.Items.Add(item);
        }
        return plan;
    }

    /// <summary>Why Yeti can't use a file of this kind, with what to do instead; null when it can.</summary>
    internal static string? WhyNot(string file, Func<string, bool> isKnown)
    {
        var extension = Path.GetExtension(file).ToLowerInvariant();
        if (extension.Length > 0 && isKnown(extension)) return null;
        if (Backend.ImageFiles.WhyUnsupported(file) is { } image) return image;
        return extension switch
        {
            ".blend" => "Yeti doesn't read Blender files. In Blender, choose File > Export > glTF 2.0, keep the format on glTF Binary (.glb), and import that.",
            ".fbx" => "Yeti doesn't read FBX files directly. Open it in Blender and export a .glb, or convert it with yeti-import (see the FBX guide).",
            ".max" or ".ma" or ".mb" or ".c4d" or ".skp" or ".3ds" or ".dae" or ".stl" or ".usd" or ".usdz" or ".ply" => $"Yeti doesn't read {extension} models. Export a .glb from the program it was made in, or from Blender.",
            ".bin" or ".mtl" => $"A {extension} file belongs to a model. Import the model, and it comes along.",
            ".aac" or ".m4a" or ".wma" or ".aiff" => $"Yeti doesn't play {extension} files. Save it as .ogg or .wav.",
            "" => "It has no extension, so Yeti can't tell what it is.",
            _ => $"Yeti has no use for {extension} files.",
        };
    }

    /// <summary>The project's files that this import would change: other files with the same names.</summary>
    public List<string> Conflicts()
    {
        var found = new List<string>();
        foreach (var item in Items)
            foreach (var (source, target) in FilesOf(item, item.Target))
                if (IsTaken(source, target)) found.Add(target);
        return found;
    }

    /// <summary>
    /// Copies everything and returns the imported files, relative to the asset root (without what they brought along). Files that
    /// are in the project already, or there with the same contents, are left as they are.
    /// </summary>
    /// <exception cref="IOException">A file couldn't be read or written.</exception>
    public List<string> Copy(ImportConflict onConflict)
    {
        var imported = new List<string>();
        foreach (var item in Items)
        {
            if (RelativeToRoot(item.Source) is { } inside)
            {
                imported.Add(inside); // it was in the project all along
                continue;
            }
            var target = item.Target;
            if (onConflict == ImportConflict.KeepBoth && FilesOf(item, target).Any(f => IsTaken(f.Source, f.Target))) target = Free(item);
            foreach (var (source, to) in FilesOf(item, target))
            {
                var full = Path.Combine(_root, to);
                if (File.Exists(full) && Same(source, full)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.Copy(source, full, overwrite: true);
            }
            imported.Add(target);
        }
        return imported;
    }

    /// <summary>
    /// A free place: "tree-2.glb", or for a file with others, whose names it refers to, a folder: "tree-2/tree.gltf".
    /// </summary>
    private string Free(Item item)
    {
        var slash = item.Target.LastIndexOf('/');
        var folder = slash < 0 ? "" : item.Target[..slash];
        var name = item.Target[(slash + 1)..];
        var dot = name.IndexOf('.');
        var (stem, ending) = dot > 0 ? (name[..dot], name[dot..]) : (name, "");
        for (var i = 2; ; i++)
        {
            var target = Combine(folder, item.Needs.Count > 0 ? $"{stem}-{i}/{name}" : $"{stem}-{i}{ending}");
            if (!FilesOf(item, target).Any(f => IsTaken(f.Source, f.Target))) return target;
        }
    }

    private static IEnumerable<(string Source, string Target)> FilesOf(Item item, string target)
    {
        yield return (item.Source, target);
        var slash = target.LastIndexOf('/');
        var folder = slash < 0 ? "" : target[..slash];
        foreach (var (source, relative) in item.Needs) yield return (source, Combine(folder, relative));
    }

    private bool IsTaken(string source, string target)
    {
        var full = Path.Combine(_root, target);
        return File.Exists(full) && !string.Equals(Path.GetFullPath(source), Path.GetFullPath(full), StringComparison.OrdinalIgnoreCase) && !Same(source, full);
    }

    private static bool Same(string a, string b)
    {
        if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
        using var x = File.OpenRead(a);
        using var y = File.OpenRead(b);
        var bx = new byte[81920];
        var by = new byte[81920];
        while (true)
        {
            var n = x.ReadAtLeast(bx, bx.Length, throwOnEndOfStream: false);
            if (n != y.ReadAtLeast(by, by.Length, throwOnEndOfStream: false) || !bx.AsSpan(0, n).SequenceEqual(by.AsSpan(0, n))) return false;
            if (n == 0) return true;
        }
    }

    /// <summary>The path relative to the asset root of a file inside it, or null.</summary>
    private string? RelativeToRoot(string file)
    {
        var relative = Path.GetRelativePath(_root, file).Replace('\\', '/');
        return relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? null : relative;
    }

    private static string Combine(string folder, string name) => folder.Length == 0 ? name : folder.TrimEnd('/') + "/" + name;

    // ---------------------------------------------------------------- what a file needs

    /// <summary>The files a model or bitmap font refers to, with their places beside it. One that is missing is reported.</summary>
    private static List<(string Source, string Relative)> NeedsOf(string file, List<(string, string)> refused)
    {
        var folder = Path.GetDirectoryName(file)!;
        var needs = new List<(string, string)>();
        try
        {
            switch (Path.GetExtension(file).ToLowerInvariant())
            {
                case ".gltf":
                    foreach (var uri in GltfUris(File.ReadAllBytes(file))) Add(uri);
                    break;
                case ".obj":
                    foreach (var material in Values(file, "mtllib"))
                        if (Add(material) is { } library)
                            foreach (var texture in Values(library, "map_", "bump", "disp", "decal", "norm", "refl")) Add(LastWord(texture), Path.GetDirectoryName(library));
                    break;
                case ".fnt":
                    foreach (var line in File.ReadLines(file))
                        if (line.StartsWith("page ", StringComparison.Ordinal) && line.Split("file=\"") is [_, var rest]) Add(rest.Split('"')[0]);
                    break;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { refused.Add((file, "It couldn't be read to find the files it needs: " + e.Message)); }
        return needs;

        string? Add(string reference, string? relativeTo = null)
        {
            if (reference.Length == 0) return null;
            var source = Path.GetFullPath(Path.Combine(relativeTo ?? folder, reference.Replace('\\', '/')));
            var relative = Path.GetRelativePath(folder, source).Replace('\\', '/');
            if (needs.Exists(n => string.Equals(n.Item1, source, StringComparison.OrdinalIgnoreCase))) return source;
            if (!File.Exists(source) || Path.IsPathRooted(relative) || relative.StartsWith("../", StringComparison.Ordinal))
            {
                refused.Add((Path.GetFileName(file), $"It needs {reference}, which isn't beside it, so it may look wrong."));
                return null;
            }
            needs.Add((source, relative));
            return source;
        }
    }

    private static IEnumerable<string> GltfUris(byte[] json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        foreach (var list in (string[])["buffers", "images"])
        {
            if (!document.RootElement.TryGetProperty(list, out var entries) || entries.ValueKind != JsonValueKind.Array) continue;
            foreach (var entry in entries.EnumerateArray())
                if (entry.TryGetProperty("uri", out var uri) && uri.GetString() is { } text && !text.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    yield return Uri.UnescapeDataString(text);
        }
    }

    /// <summary>What follows any of the keywords at the start of a text file's lines.</summary>
    private static IEnumerable<string> Values(string file, params string[] keywords)
    {
        foreach (var raw in File.ReadLines(file))
        {
            var line = raw.Trim();
            var space = line.IndexOfAny([' ', '\t']);
            if (space > 0 && keywords.Any(k => line.StartsWith(k, StringComparison.OrdinalIgnoreCase))) yield return line[space..].Trim();
        }
    }

    /// <summary>A texture's name after its options ("-bm 0.5 bark normal.png" can't be told apart, so names with spaces work only without options).</summary>
    private static string LastWord(string value) => value.StartsWith('-') ? value[(value.LastIndexOf(' ') + 1)..] : value;
}

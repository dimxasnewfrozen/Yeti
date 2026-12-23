using System.Text.Json.Nodes;

namespace Yeti.EditorApp;

/// <summary>An entry of <c>"packages"</c> in <c>yeti.project.json</c>.</summary>
internal sealed class PackageEntry
{
    /// <summary>The package's id (<see cref="PackageInfo.Id"/>).</summary>
    public string Id { get; set; } = "";

    /// <summary>The game's code references the package and adds its plugin: only the settings are the panel's.</summary>
    public bool InCode { get; set; }

    /// <summary>The values that differ from the defaults, by settings type.</summary>
    public Dictionary<string, JsonObject>? Settings { get; set; }

    public PackageEntry Copy() => new() { Id = Id, InCode = InCode, Settings = Settings?.ToDictionary(static s => s.Key, static s => (JsonObject)s.Value.DeepClone()) };
}

/// <summary>Whether a project has a package, and who added it.</summary>
internal enum PackageState
{
    NotAdded,
    /// <summary>Added in the panel.</summary>
    Added,
    /// <summary>The game's projects reference it, or its code adds the plugin, without the panel.</summary>
    InCode,
}

/// <summary>
/// The packages of a project: reads what it has, and works out the edits to its files that add, set up or remove one
/// (docs/design/packages.md). It changes nothing itself: the methods return a <see cref="ProjectChange"/> to apply.
/// </summary>
internal sealed class PackageProject
{
    private const string EditorPackage = "Yeti.Editor";

    private static readonly PackageSide[] Projects = [PackageSide.Shared, PackageSide.Client, PackageSide.Server];

    private readonly YetiProject _project;
    private readonly Func<PackagePart, bool> _isAddedInCode;
    private readonly Dictionary<PackageSide, HashSet<string>> _referenced = [];

    /// <param name="project">The project, whose files are read now.</param>
    /// <param name="catalog">The packages there are.</param>
    /// <param name="isAddedInCode">Whether the running game's own code added a part's plugin.</param>
    public PackageProject(YetiProject project, IReadOnlyList<PackageInfo> catalog, Func<PackagePart, bool>? isAddedInCode = null)
    {
        _project = project;
        Catalog = catalog;
        _isAddedInCode = isAddedInCode ?? (static _ => false);
        var files = new ProjectChange();
        foreach (var side in Projects)
            _referenced[side] = PathOf(side) is { } path && files.Read(path) is { } xml
                ? ReferencesIn(path, xml).Select(static r => r.Package).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : [];
    }

    public IReadOnlyList<PackageInfo> Catalog { get; }

    /// <summary>The project's entries, as saved.</summary>
    public IReadOnlyList<PackageEntry> Entries => _project.Packages ?? [];

    /// <summary>Entries of packages this editor doesn't know (from a newer version, say). They are kept.</summary>
    public IEnumerable<PackageEntry> Unknown => Entries.Where(e => Find(e.Id) == null);

    public PackageInfo? Find(string id) => Catalog.FirstOrDefault(p => p.Id == id);

    public PackageEntry? EntryOf(PackageInfo package) => Entries.FirstOrDefault(e => e.Id == package.Id);

    public PackageState StateOf(PackageInfo package) =>
        EntryOf(package) is { InCode: false } ? PackageState.Added : IsInCode(package) ? PackageState.InCode : PackageState.NotAdded;

    /// <summary>The package with a part in the assembly called <paramref name="assembly"/>, or null.</summary>
    public PackageInfo? OwnerOf(string? assembly) => Catalog.FirstOrDefault(p => p.Parts.Exists(part => part.Package == assembly));

    private bool IsInCode(PackageInfo package) => package.Parts.Exists(p => p.With.Count == 0
        && ((_referenced.TryGetValue(p.In, out var names) && names.Contains(p.Package)) || (p.Plugin != null && _isAddedInCode(p))));

    /// <summary>The project a side's parts go into, or null when the game has none.</summary>
    public string? PathOf(PackageSide side) => side switch
    {
        PackageSide.Shared => _project.GameplayProjectPath,
        PackageSide.Client => _project.ClientProjectPath,
        PackageSide.Server => _project.ServerProjectPath,
        _ => null,
    };

    // ------------------------------------------------------------------ what a change involves

    /// <summary>What adding <paramref name="package"/> adds: the packages it requires that the project doesn't have, then itself.</summary>
    public List<PackageInfo> AddedWith(PackageInfo package)
    {
        var list = new List<PackageInfo>();
        Visit(package, []);
        return list;

        void Visit(PackageInfo p, HashSet<PackageInfo> seen)
        {
            if (!seen.Add(p) || StateOf(p) != PackageState.NotAdded) return;
            foreach (var id in p.Requires) Visit(Find(id) ?? throw new InvalidDataException($"{p.Name} requires the package \"{id}\", which this editor doesn't know."), seen);
            list.Add(p);
        }
    }

    /// <summary>The packages added in the panel that require <paramref name="package"/>, so it can't go before them.</summary>
    public List<PackageInfo> Dependents(PackageInfo package) =>
        [.. Catalog.Where(p => p.Requires.Contains(package.Id) && StateOf(p) == PackageState.Added)];

    /// <summary>The assemblies that would no longer be used without <paramref name="package"/>: its own, and its bridges.</summary>
    public List<string> AssembliesOnlyFor(PackageInfo package)
    {
        var left = Active(Without(package)).Select(static p => p.Part.Package).ToHashSet();
        return [.. Active(Copy()).Select(static p => p.Part.Package).Where(a => !left.Contains(a)).Distinct()];
    }

    /// <summary>The parts YetiEditor itself adds: editor panels, and client parts that Play shows.</summary>
    public IEnumerable<PackagePart> PartsForEditor() =>
        Active(Copy()).Where(static p => !p.Entry.InCode && (p.Part.In == PackageSide.Editor || p.Part.Preview)).Select(static p => p.Part);

    // ------------------------------------------------------------------ changes

    /// <summary>The edits that add a package, with what it requires and its bridges to the packages already there.</summary>
    public ProjectChange Add(PackageInfo package) => Add([package]);

    /// <summary>The edits that add several packages at once.</summary>
    public ProjectChange Add(IReadOnlyList<PackageInfo> packages)
    {
        var entries = Copy();
        foreach (var added in packages.SelectMany(AddedWith).Distinct())
        {
            var entry = new PackageEntry { Id = added.Id };
            foreach (var (type, json) in added.Parts.SelectMany(static p => p.Initial))
            {
                var values = (JsonObject)json.DeepClone();
                foreach (var name in values.Select(static p => p.Key).ToArray())
                    if (values[name] is JsonValue v && v.TryGetValue<string>(out var text)) values[name] = text.Replace("{project}", _project.Name, StringComparison.Ordinal);
                (entry.Settings ??= [])[type] = values;
            }
            entries.RemoveAll(e => e.Id == added.Id);
            entries.Add(entry);
        }
        return Plan(entries);
    }

    /// <summary>The edits that remove a package the panel added: its references, its code and its settings.</summary>
    public ProjectChange Remove(PackageInfo package) => Plan(Without(package));

    /// <summary>The edits that save a package's settings. A package added in code gets an entry with just those.</summary>
    /// <param name="package">The package.</param>
    /// <param name="settings">The values that differ from the defaults, by settings type; null for none.</param>
    public ProjectChange SaveSettings(PackageInfo package, IReadOnlyDictionary<string, JsonObject?> settings)
    {
        var entries = Copy();
        var entry = entries.Find(e => e.Id == package.Id);
        if (entry == null) entries.Add(entry = new PackageEntry { Id = package.Id, InCode = true });
        entry.Settings ??= [];
        foreach (var (type, json) in settings)
        {
            if (json == null) entry.Settings.Remove(type);
            else entry.Settings[type] = json;
        }
        if (entry.Settings.Count == 0) entry.Settings = null;
        if (entry is { InCode: true, Settings: null }) entries.Remove(entry);
        return Plan(entries);
    }

    /// <summary>The edits that bring the project's files in line with <c>yeti.project.json</c>, after it was edited by hand or merged.</summary>
    public ProjectChange Sync() => Plan(Copy());

    private List<PackageEntry> Copy() => [.. Entries.Select(static e => e.Copy())];

    private List<PackageEntry> Without(PackageInfo package) => [.. Copy().Where(e => e.Id != package.Id)];

    /// <summary>The parts in use with these entries. A bridge is in use while the packages on its other side are in the project, whoever added them.</summary>
    private List<(PackageEntry Entry, PackagePart Part)> Active(List<PackageEntry> entries)
    {
        var active = new List<(PackageEntry, PackagePart)>();
        foreach (var entry in entries)
            foreach (var part in Find(entry.Id)?.Parts ?? [])
                if (part.With.TrueForAll(Has)) active.Add((entry, part));
        return active;

        bool Has(string id) => entries.Exists(e => e.Id == id && !e.InCode) || (Find(id) is { } other && StateOf(other) == PackageState.InCode);
    }

    private ProjectChange Plan(List<PackageEntry> entries)
    {
        var change = new ProjectChange();
        var before = Active(Copy());
        var after = Active(entries);

        foreach (var side in (ReadOnlySpan<PackageSide>)[.. Projects, PackageSide.Editor])
        {
            // The in-game editor is part of the client project, if it has one.
            if (PathOf(side == PackageSide.Editor ? PackageSide.Client : side) is not { } path || change.Read(path) is not { } xml) continue;
            var editor = side == PackageSide.Editor ? ReferencesIn(path, xml).Find(static r => r.Package == EditorPackage) : null;
            if (side == PackageSide.Editor && editor == null) continue;

            var wanted = ReferencesFor(after, side);
            foreach (var package in ReferencesFor(before, side))
                if (!wanted.Contains(package)) xml = ProjectFileText.Remove(xml, package);
            foreach (var package in wanted)
            {
                if (ReferencesIn(path, xml).Exists(r => r.Package.Equals(package, StringComparison.OrdinalIgnoreCase))) continue;
                // The client and the server get what the shared project references through it.
                if (side is PackageSide.Client or PackageSide.Server
                    && (ReferencesFor(after, PackageSide.Shared).Contains(package) || _referenced[PackageSide.Shared].Contains(package))) continue;
                var (like, from) = Style(change, path, xml);
                xml = ProjectFileText.Add(xml, package, like, Path.GetDirectoryName(from)!, Path.GetDirectoryName(path)!, editor?.Condition);
            }
            change.Write(path, xml);
        }

        foreach (var side in Projects)
        {
            if (PathOf(side) is not { } path) continue;
            var file = Path.Combine(Path.GetDirectoryName(path)!, PackageCode.FileName);
            var existing = change.Read(file);
            var hasEditor = side == PackageSide.Client && ReferencesIn(path, change.Read(path)!).Exists(static r => r.Package == EditorPackage);
            var code = CodeFor(side, after, hasEditor);
            if (existing != null && !PackageCode.IsGenerated(existing))
            {
                if (code == null) continue;
                throw new InvalidDataException($"The editor needs the name {file} for the project's packages, but that file isn't one it wrote. Rename it.");
            }
            change.Write(file, code);
        }

        // Entries that say the same stay as they are written, so a hand-made layout is kept.
        if (!JsonNode.DeepEquals(ToJson(entries), ToJson(Copy())))
            change.Write(_project.FilePath, JsonText.Set(change.Read(_project.FilePath)!, "packages", ToJson(entries)));
        return change;
    }

    private static HashSet<string> ReferencesFor(List<(PackageEntry Entry, PackagePart Part)> parts, PackageSide side) =>
        [.. parts.Where(p => !p.Entry.InCode && p.Part.In == side).Select(static p => p.Part.Package)];

    private static string? CodeFor(PackageSide side, List<(PackageEntry Entry, PackagePart Part)> parts, bool hasEditor)
    {
        var settings = new List<(string, string)>();
        var plugins = new List<PackageCode.Plugin>();
        foreach (var (entry, part) in parts)
        {
            if (part.In == side)
                foreach (var type in part.Settings)
                    if (entry.Settings?.GetValueOrDefault(type) is { Count: > 0 } json) settings.Add((type, json.ToJsonString()));
            if (entry.InCode || part.Plugin == null) continue;
            if (part.In == side || (part.In == PackageSide.Editor && hasEditor))
                plugins.Add(new PackageCode.Plugin(part.Plugin, part.Needs, Debug: part.In == PackageSide.Editor));
        }
        return PackageCode.Write(side, settings, plugins);
    }

    private static JsonArray? ToJson(List<PackageEntry> entries)
    {
        if (entries.Count == 0) return null;
        var list = new JsonArray();
        foreach (var entry in entries)
        {
            var json = new JsonObject { ["id"] = entry.Id };
            if (entry.InCode) json["inCode"] = true;
            if (entry.Settings is { Count: > 0 } settings)
            {
                var values = new JsonObject();
                foreach (var (type, value) in settings) values[type] = value.DeepClone();
                json["settings"] = values;
            }
            list.Add((JsonNode)json);
        }
        return list;
    }

    /// <summary>A Yeti reference to write new ones like, and the project it is in: this one's, else the shared, client or server project's.</summary>
    private (ProjectFileText.Reference Like, string Path) Style(ProjectChange change, string path, string xml)
    {
        if (YetiReference(path, xml) is { } own) return (own, path);
        foreach (var side in Projects)
            if (PathOf(side) is { } other && change.Read(other) is { } text && YetiReference(other, text) is { } like) return (like, other);
        throw new InvalidDataException($"No project of this game references a Yeti package, so the editor can't tell how to add one. Reference Yeti.Core in {Path.GetFileName(_project.GameplayProjectPath)} first.");

        static ProjectFileText.Reference? YetiReference(string path, string xml) =>
            ReferencesIn(path, xml).Find(static r => r.Package.StartsWith("Yeti.", StringComparison.Ordinal));
    }

    private static List<ProjectFileText.Reference> ReferencesIn(string path, string xml)
    {
        try { return ProjectFileText.References(xml); }
        catch (InvalidDataException e) { throw new InvalidDataException($"{path}: {e.Message}", e); }
    }
}

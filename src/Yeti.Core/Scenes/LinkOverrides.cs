using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Assets;
using Yeti.Scripting;

namespace Yeti.Scenes;

/// <summary>
/// Applies, records, checks and reverts <see cref="SceneOverrides"/> (docs/design/prefab-overrides.md). One per
/// <see cref="AssetServer"/>, which the static spawn code reaches it through.
/// </summary>
internal sealed class LinkOverrides
{
    private static readonly ConditionalWeakTable<AssetServer, LinkOverrides> Table = [];
    private static readonly StructMeta ScriptsMeta = SceneSchema.GetStruct(typeof(Scripts)), DataMeta = SceneSchema.GetStruct(typeof(ScriptData)),
        ScriptFieldMeta = SceneSchema.GetStruct(typeof(ScriptField));
    private const string ScriptsName = "yeti.scripts";

    private readonly AssetServer _assets;
    private readonly ILogger _log;
    private readonly Dictionary<int, Source> _sources = [];
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);

    /// <summary>A clean spawn of a source scene in a world of its own, to compare instances with.</summary>
    private sealed record Source(Entity Root, Dictionary<string, Entity> Index, (int Scene, int Revision)[] Versions);

    private LinkOverrides(AssetServer assets) => (_assets, _log) = (assets, assets.Log);

    public static LinkOverrides For(AssetServer assets) => Table.GetValue(assets, static a => new LinkOverrides(a));

    /// <summary>Drops every clean spawn (a game assembly is being unloaded, and they may hold its components).</summary>
    public static void ForgetSources()
    {
        foreach (var (_, overrides) in Table) overrides._sources.Clear();
    }

    // ---------------------------------------------------------------- targets

    /// <summary>The root that owns the overrides of <paramref name="entity"/>: the outermost linked instance it is part of, or the null entity.</summary>
    public static Entity OwnerOf(Entity entity)
    {
        for (var p = entity; p.IsAlive; p = p.Parent)
        {
            if (p.HasTag<SceneLinkContent>()) continue;
            return p.Has<SceneLink>() ? p : default;
        }
        return default;
    }

    /// <summary>The linked root whose source holds <paramref name="content"/>, or the null entity.</summary>
    public static Entity OuterLink(Entity content)
    {
        if (!content.TryGet<SceneLinkPart>(out var part)) return default;
        var p = content.Parent;
        while (p.IsAlive && !(p.TryGet<SceneLink>(out var link) && link.Scene.Id == part.Scene)) p = p.Parent;
        return p;
    }

    /// <summary><paramref name="entity"/> as a <see cref="SceneOverride.Target"/> of <paramref name="root"/>, or null if it isn't part of it.</summary>
    public static string? PathOf(Entity entity, Entity root)
    {
        string? path = null;
        while (entity != root)
        {
            var outer = OuterLink(entity);
            if (!outer.IsAlive) return null;
            var id = entity.Get<SceneLinkPart>().Id.ToString(CultureInfo.InvariantCulture);
            path = path == null ? id : id + "/" + path;
            entity = outer;
        }
        return path;
    }

    /// <summary>One linked root around the entity being indexed.</summary>
    private sealed record Frame(int Scene, string Prefix, Frame? Outer);

    /// <summary>The content of <paramref name="root"/> by <see cref="SceneOverride.Target"/>, nested instances included.</summary>
    public static Dictionary<string, Entity> Index(Entity root)
    {
        var index = new Dictionary<string, Entity>(StringComparer.Ordinal);
        if (root.TryGet<SceneLink>(out var link)) AddContent(root, new Frame(link.Scene.Id, "", null), index);
        return index;
    }

    private static void AddContent(Entity at, Frame frame, Dictionary<string, Entity> index)
    {
        foreach (var child in at.Children)
        {
            if (!child.TryGet<SceneLinkPart>(out var part)) continue; // the scene's own child of an instance root
            var home = frame;
            while (home != null && home.Scene != part.Scene) home = home.Outer;
            if (home == null) continue;
            var path = home.Prefix + part.Id.ToString(CultureInfo.InvariantCulture);
            index[path] = child;
            AddContent(child, child.TryGet<SceneLink>(out var link) ? new Frame(link.Scene.Id, path + "/", frame) : frame, index);
        }
    }

    /// <summary>
    /// Before <paramref name="root"/> is unlinked: gives the instances nested in it, which become their own owners, the
    /// overrides that reach into them.
    /// </summary>
    public static void HandDown(Entity root)
    {
        if (!root.TryGet<SceneOverrides>(out var mine)) return;
        foreach (var (path, nested) in Index(root))
        {
            if (path.Contains('/') || !nested.Has<SceneLink>()) continue;
            var items = nested.TryGet<SceneOverrides>(out var own) ? own.Items?.ToList() ?? [] : [];
            var any = false;
            foreach (var item in mine.Items ?? [])
            {
                if (item.Target?.StartsWith(path + "/", StringComparison.Ordinal) != true) continue;
                var moved = item with { Target = item.Target[(path.Length + 1)..] };
                items.RemoveAll(i => i.SameKey(moved));
                items.Add(moved);
                any = true;
            }
            if (any) SetItems(nested, Sorted(items));
        }
        root.Remove<SceneOverrides>();
    }

    private static void SetItems(Entity root, SceneOverride[] items)
    {
        if (root.Has<SceneOverrides>()) root.Get<SceneOverrides>().Items = items;
        else root.Add(new SceneOverrides { Items = items });
    }

    private static SceneOverride[] ItemsOf(Entity root) => root.TryGet<SceneOverrides>(out var o) ? o.Items ?? [] : [];

    private static SceneOverride[] Sorted(List<SceneOverride> items)
    {
        items.Sort(static (a, b) =>
        {
            var c = CompareTargets(a.Target ?? "", b.Target ?? "");
            if (c == 0) c = string.CompareOrdinal(a.Component, b.Component);
            if (c == 0) c = string.CompareOrdinal(a.Script, b.Script);
            return c != 0 ? c : string.CompareOrdinal(a.Field, b.Field);
        });
        return [.. items];
    }

    /// <summary>Paths by their ids as numbers.</summary>
    private static int CompareTargets(string a, string b)
    {
        string[] x = a.Split('/'), y = b.Split('/');
        for (var i = 0; i < x.Length && i < y.Length; i++)
        {
            var c = int.TryParse(x[i], out var m) && int.TryParse(y[i], out var n) ? m.CompareTo(n) : string.CompareOrdinal(x[i], y[i]);
            if (c != 0) return c;
        }
        return x.Length.CompareTo(y.Length);
    }

    // ---------------------------------------------------------------- applying

    /// <summary>Applies the overrides of <paramref name="root"/>; only those of targets below <paramref name="within"/> when given.</summary>
    public void Apply(Entity root, string? within = null)
    {
        var items = ItemsOf(root);
        if (items.Length == 0) return;
        var index = Index(root);
        foreach (var item in items)
            if (within == null || item.Target?.StartsWith(within, StringComparison.Ordinal) == true)
                Report(root, item, ApplyItem(item, index, apply: true));
    }

    public List<(SceneOverride, SceneOverrideState)> Check(Entity root)
    {
        var index = Index(root);
        var result = new List<(SceneOverride, SceneOverrideState)>();
        foreach (var item in ItemsOf(root)) result.Add((item, ApplyItem(item, index, apply: false)));
        return result;
    }

    /// <summary>Says once why an override does nothing.</summary>
    private void Report(Entity root, in SceneOverride item, SceneOverrideState state)
    {
        if (state == SceneOverrideState.Applied) return;
        if (state == SceneOverrideState.MissingEntity && item.Target?.Contains('/') == true) return; // the nested scene may still be loading; CheckOverrides tells
        var source = _assets.GetPath(root.Get<SceneLink>().Scene.Id) ?? "";
        if (!_warned.Add($"{source}|{item.Target}|{item.Component}|{item.Script}|{item.Field}")) return;
        _log.LogWarning("An override of linked scene {Scene} has no effect and is kept ({State}): {Override}", SceneLinks.Short(source), state, item.ToString());
    }

    /// <summary>Applies one override, or with <paramref name="apply"/> false only says whether it could be.</summary>
    private SceneOverrideState ApplyItem(in SceneOverride item, Dictionary<string, Entity> index, bool apply)
    {
        if (item.Target == null || !index.TryGetValue(item.Target, out var entity)) return SceneOverrideState.MissingEntity;
        try
        {
            if (item.Component == ScriptsName) return ApplyScript(item, entity, index, apply);
            if (item.Component == null || SceneSchema.Find(item.Component) is not { Transient: false } meta) return SceneOverrideState.UnknownType;
            var has = meta.Has(entity);
            switch (item.Kind)
            {
                case SceneOverrideKind.Remove:
                    if (apply && has) meta.Remove(entity);
                    return SceneOverrideState.Applied;
                case SceneOverrideKind.Add:
                {
                    if (meta.IsTag)
                    {
                        if (apply && !has) meta.Add(entity, null);
                        return SceneOverrideState.Applied;
                    }
                    var box = Activator.CreateInstance(meta.Type)!;
                    if (!meta.Marker) ReadFields(meta.Struct, item, box, index);
                    if (!apply) return SceneOverrideState.Applied;
                    if (has) meta.Set!(entity.Handle, box);
                    else meta.Add(entity, box);
                    break;
                }
                default:
                {
                    if (!has || meta.IsTag || meta.Marker) return SceneOverrideState.MissingComponent;
                    if (FindField(meta, item.Field) is not { } fields) return SceneOverrideState.MissingField;
                    var box = SceneSchema.CopyStruct(meta.Struct, meta.Get!(entity.Handle));
                    ReadField(fields, item, box, index);
                    if (apply) meta.Set!(entity.Handle, box);
                    break;
                }
            }
            if (apply) Scenes.ResetInterpolation(entity);
            return SceneOverrideState.Applied;
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or JsonException)
        {
            _log.LogWarning("Override {Override}: {Reason}", item.ToString(), e.Message);
            return SceneOverrideState.MissingField;
        }
    }

    /// <summary>The fields from the component to <paramref name="path"/> ("Material.Roughness"), or null if there is none.</summary>
    public static FieldMeta[]? FindField(ComponentMeta meta, string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var names = path.Split('.');
        var fields = new FieldMeta[names.Length];
        var at = meta.Struct;
        for (var i = 0; i < names.Length; i++)
        {
            if (at == null || !at.ByName.TryGetValue(names[i], out var field)) return null;
            fields[i] = field;
            at = field.Value.Struct;
        }
        return fields;
    }

    private SceneReader Reader(SceneOverride item, Dictionary<string, Entity> index) => new("override", _log, static (_, _) => { })
    {
        EntityByText = text => text.StartsWith('@') ? index.GetValueOrDefault(text[1..])
            : text.StartsWith('#') && int.TryParse(text[1..], out var i) && (uint)i < (uint)(item.Entities?.Length ?? 0) ? item.Entities![i]
            : default,
    };

    private void ReadField(FieldMeta[] fields, in SceneOverride item, object box, Dictionary<string, Entity> index)
    {
        using var doc = JsonDocument.Parse(item.Value ?? "null");
        var reader = Reader(item, index);
        reader.ReadField(fields, doc.RootElement, box, item.ToString());
        LoadAssets(reader.CollectedAssets);
    }

    private void ReadFields(StructMeta meta, in SceneOverride item, object box, Dictionary<string, Entity> index)
    {
        if (item.Value == null) return;
        using var doc = JsonDocument.Parse(item.Value);
        var reader = Reader(item, index);
        reader.ReadFields(meta, doc.RootElement, box, item.ToString());
        LoadAssets(reader.CollectedAssets);
    }

    /// <summary>
    /// Writes the handles of an override's assets into its value. The scene that holds the override has them loaded; one
    /// recorded since is held by whatever set it. Anything else is loaded here and stays loaded.
    /// </summary>
    private void LoadAssets(AssetRef[] refs)
    {
        foreach (var asset in refs)
        {
            var type = asset.Ops.AssetType;
            if (!_assets.HasLoader(type)) continue;
            if (!_assets.TryGetId(type, asset.AssetPath, out var id) || _assets.GetState(id) == LoadState.NotLoaded)
            {
                try
                {
                    id = _assets.Load(type, asset.AssetPath);
                }
                catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException)
                {
                    _log.LogWarning("Override: could not load {Asset} as {Type}: {Reason}", asset.AssetPath, type.Name, e.Message);
                    continue;
                }
            }
            SceneSchema.SetPath(asset.TargetBox, asset.FieldPath, 0, asset.Ops.FromId(id));
        }
    }

    /// <summary>The assets the overrides' values name, for the scene that holds them to load.</summary>
    public static List<(Type Type, string Path)> AssetsOf(SceneOverride[]? items)
    {
        var found = new List<(Type, string)>();
        foreach (var item in items ?? [])
        {
            if (item.Value == null) continue;
            try
            {
                using var doc = JsonDocument.Parse(item.Value);
                if (item.Component == ScriptsName)
                {
                    ScriptAssets(item, doc.RootElement, found);
                    continue;
                }
                if (item.Component == null || SceneSchema.Find(item.Component) is not { IsTag: false, Marker: false, Transient: false } meta) continue;
                var fields = FindField(meta, item.Field);
                if (item.Field != null && fields == null) continue;
                var box = Activator.CreateInstance(meta.Type)!;
                var reader = new SceneReader("override", NullLogger.Instance, static (_, _) => { }) { EntityByText = static _ => default };
                if (fields != null) reader.ReadField(fields, doc.RootElement, box, "");
                else reader.ReadFields(meta.Struct, doc.RootElement, box, "");
                foreach (var asset in reader.CollectedAssets) found.Add((asset.Ops.AssetType, asset.AssetPath));
            }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException or JsonException)
            {
                // Applying it says so.
            }
        }
        return found;
    }

    private static void ScriptAssets(in SceneOverride item, JsonElement json, List<(Type, string)> found)
    {
        if (json.ValueKind != JsonValueKind.Object || ScriptType(item.Script) is not { } type) return;
        var info = SerializedType.For(type);
        if (item.Field != null) Add(item.Field, json);
        else if (json.TryGetProperty("Fields", out var fields) && fields.ValueKind == JsonValueKind.Array)
            foreach (var field in fields.EnumerateArray())
                if (field.TryGetProperty("Name", out var name) && name.GetString() is { } text) Add(text, field);

        void Add(string name, JsonElement field)
        {
            if (info.Find(name)?.AssetType is { } asset && field.TryGetProperty("Asset", out var path) && path.GetString() is { Length: > 0 } file)
                found.Add((asset, file));
        }
    }

    // ---------------------------------------------------------------- scripts

    private static Type? ScriptType(string? key)
    {
        var name = key?.Split('#')[0];
        return name != null && GameTypes.Resolve(name) is { IsAbstract: false } type && typeof(Script).IsAssignableFrom(type) ? type : null;
    }

    /// <summary>What names a script among its entity's: its type, with a number from the second of the same type on.</summary>
    internal static string ScriptKey(ScriptData[] items, int at)
    {
        var n = 1;
        for (var i = 0; i < at; i++)
            if (items[i].Type == items[at].Type) n++;
        return n == 1 ? items[at].Type ?? "" : $"{items[at].Type}#{n}";
    }

    private static int FindScript(ScriptData[] items, string? key)
    {
        for (var i = 0; i < items.Length; i++)
            if (ScriptKey(items, i) == key) return i;
        return -1;
    }

    private static ScriptData[] ScriptsOf(Entity e) => e.TryGet<Scripts>(out var s) ? s.Items ?? [] : [];

    private SceneOverrideState ApplyScript(in SceneOverride item, Entity entity, Dictionary<string, Entity> index, bool apply)
    {
        if (string.IsNullOrEmpty(item.Script)) return SceneOverrideState.UnknownType;
        var items = ((Scripts)SceneSchema.CopyStruct(ScriptsMeta, new Scripts { Items = ScriptsOf(entity) })).Items!;
        var at = FindScript(items, item.Script);
        switch (item.Kind)
        {
            case SceneOverrideKind.Remove:
                if (at >= 0) items = [.. items[..at], .. items[(at + 1)..]];
                break;
            case SceneOverrideKind.Add:
            {
                object box = new ScriptData();
                ReadFields(DataMeta, item, box, index);
                var data = (ScriptData)box with { Type = item.Script.Split('#')[0] };
                if (at >= 0) items[at] = data;
                else items = [.. items, data];
                break;
            }
            default:
            {
                if (at < 0) return SceneOverrideState.MissingComponent;
                if (item.Field == SceneOverride.DisabledField)
                {
                    items[at].Disabled = item.Value == "true";
                    break;
                }
                if (string.IsNullOrEmpty(item.Field) || (ScriptType(item.Script) is { } type && SerializedType.For(type).Find(item.Field) == null))
                    return SceneOverrideState.MissingField;
                object box = new ScriptField();
                ReadFields(ScriptFieldMeta, item, box, index);
                var field = (ScriptField)box with { Name = item.Field };
                var fields = items[at].Fields ?? [];
                var f = Array.FindIndex(fields, x => x.Name == field.Name);
                if (f >= 0) fields[f] = field;
                else fields = [.. fields, field];
                items[at].Fields = fields;
                break;
            }
        }
        if (!apply) return SceneOverrideState.Applied;
        if (items.Length == 0)
        {
            if (entity.Has<Scripts>()) entity.Remove<Scripts>();
        }
        else if (entity.Has<Scripts>()) entity.Get<Scripts>().Items = items; // a new array: the runner makes the scripts again
        else entity.Add(new Scripts { Items = items });
        return SceneOverrideState.Applied;
    }

    // ---------------------------------------------------------------- comparing

    /// <summary>The clean spawn of <paramref name="scene"/>, made again when it or a scene nested in it was reloaded.</summary>
    private Source SourceOf(SceneHandle scene)
    {
        if (_sources.TryGetValue(scene.Id, out var source) && Current(source.Versions)) return source;
        if (_sources.Count >= 32) _sources.Clear();
        var root = new World().CreateEntity(new SceneLink { Scene = scene });
        SceneLinks.Expand(root, scene, _assets, authored: false);
        var index = Index(root);
        var versions = new List<(int, int)> { (scene.Id, _assets.GetRevision(scene.Id)) };
        foreach (var e in index.Values)
            if (e.TryGet<SceneLink>(out var link) && link.Scene.Id > 0) versions.Add((link.Scene.Id, _assets.GetRevision(link.Scene.Id)));
        return _sources[scene.Id] = new Source(root, index, [.. versions]);
    }

    private bool Current((int Scene, int Revision)[] versions)
    {
        foreach (var (scene, revision) in versions)
            if (_assets.GetRevision(scene) != revision) return false;
        return true;
    }

    /// <summary>Whether the instance was spawned from the loaded versions of its source and of the scenes nested in it.</summary>
    private bool IsCurrent(Entity root, Dictionary<string, Entity> index)
    {
        if (!root.TryGet<SceneLink>(out var link) || !_assets.TryGet<Scene>(link.Scene.Id, out _) || link.Revision != _assets.GetRevision(link.Scene.Id)) return false;
        foreach (var e in index.Values)
            if (e.TryGet<SceneLink>(out var nested) && _assets.TryGet<Scene>(nested.Scene.Id, out _) && nested.Revision != _assets.GetRevision(nested.Scene.Id)) return false;
        return true;
    }

    /// <summary>Rewrites the overrides of <paramref name="root"/> from how it differs from its source now; returns whether they changed.</summary>
    public bool Capture(Entity root, IReadOnlySet<Entity>? touched)
    {
        var live = Index(root);
        if (!IsCurrent(root, live)) return false;
        var source = SourceOf(root.Get<SceneLink>().Scene);
        var found = new List<SceneOverride>();
        foreach (var (path, entity) in live)
            if (source.Index.TryGetValue(path, out var clean) && (touched == null || touched.Contains(entity)))
                Compare(path, new Side(entity, root), new Side(clean, source.Root), found);

        var old = ItemsOf(root);
        var count = found.Count;
        foreach (var item in old)
        {
            if (item.Target != null && live.TryGetValue(item.Target, out var entity) && source.Index.TryGetValue(item.Target, out var clean)
                && (touched == null || touched.Contains(entity))
                && !Stays(item, new Side(entity, root), new Side(clean, source.Root), found, count)) continue;
            if (!found.Exists(f => f.SameKey(item))) found.Add(item);
        }
        var items = Sorted(found);
        if (Same(items, old)) return false;
        SetItems(root, items);
        return true;
    }

    private static bool Same(SceneOverride[] a, SceneOverride[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
            if (!a[i].SameKey(b[i]) || a[i].Kind != b[i].Kind || Canonical(a[i].Value) != Canonical(b[i].Value)
                || !(a[i].Entities ?? []).AsSpan().SequenceEqual(b[i].Entities ?? [])) return false;
        return true;
    }

    private static string Canonical(string? json) => json == null ? "null" : JsonLayout.OneLine(json);

    /// <summary>An entity of an instance (or of the clean spawn), and the root its values' entities are named from.</summary>
    private readonly record struct Side(Entity Entity, Entity Root);

    /// <summary>
    /// Whether a recorded override that isn't a difference now stays: it still has its value (the source caught up with it), or
    /// what it is about can't be told (an unknown type, something the source no longer has).
    /// </summary>
    private bool Stays(in SceneOverride item, Side live, Side clean, List<SceneOverride> found, int count)
    {
        bool inLive, inClean;
        string? now = null;
        if (item.Component == ScriptsName)
        {
            var scripts = ScriptsOf(live.Entity);
            var at = FindScript(scripts, item.Script);
            inLive = at >= 0;
            inClean = FindScript(ScriptsOf(clean.Entity), item.Script) >= 0;
            if (inLive && item.Kind == SceneOverrideKind.Set)
            {
                if (item.Field != SceneOverride.DisabledField && ScriptType(item.Script) is { } type && SerializedType.For(type).Find(item.Field ?? "") == null) return true;
                now = ScriptValue(scripts[at], item.Field ?? "", live, out _);
            }
        }
        else
        {
            if (item.Component == null || SceneSchema.Find(item.Component) is not { Transient: false } meta) return true;
            inLive = meta.Has(live.Entity);
            inClean = meta.Has(clean.Entity);
            if (inLive && item.Kind == SceneOverrideKind.Set)
            {
                if (meta.IsTag || meta.Marker || FindField(meta, item.Field) is not { } fields) return true;
                var key = item.Field + ".";
                for (var i = 0; i < count; i++) // its parts are differences of their own now
                    if (found[i].Target == item.Target && found[i].Component == item.Component && found[i].Field?.StartsWith(key, StringComparison.Ordinal) == true) return false;
                now = Json(fields[^1].Value, Get(meta, live.Entity, fields), live, out _);
            }
        }
        if (!inLive && !inClean) return item.Kind != SceneOverrideKind.Add; // the source lost it: kept; an addition taken away again: not
        return item.Kind == SceneOverrideKind.Set && inLive && inClean && now == Canonical(item.Value);
    }

    private static object? Get(ComponentMeta meta, Entity entity, FieldMeta[] fields)
    {
        var value = meta.Get!(entity.Handle);
        foreach (var field in fields) value = field.Field.GetValue(value);
        return value;
    }

    /// <summary>The components compared field by field; scripts have their own rules, and the link's own bookkeeping isn't content.</summary>
    private static bool Comparable(ComponentMeta meta) =>
        !meta.Transient && meta.Type != typeof(SceneLink) && meta.Type != typeof(SceneOverrides) && meta.Type != typeof(Authored) && meta.Type != typeof(Scripts);

    private void Compare(string path, Side live, Side clean, List<SceneOverride> into)
    {
        foreach (var type in live.Entity.Handle.Archetype.ComponentTypes)
        {
            if (SceneSchema.ForType(type.Type) is not { } meta || !Comparable(meta)) continue;
            if (!meta.Has(clean.Entity)) into.Add(Added(path, meta, live));
            else if (!meta.Marker) Compare(path, meta, meta.Struct, meta.Get!(live.Entity.Handle), meta.Get!(clean.Entity.Handle), "", live, clean, into);
        }
        foreach (var type in clean.Entity.Handle.Archetype.ComponentTypes)
            if (SceneSchema.ForType(type.Type) is { } meta && Comparable(meta) && !meta.Has(live.Entity))
                into.Add(new SceneOverride { Target = path, Component = meta.Name, Kind = SceneOverrideKind.Remove });
        foreach (var tag in live.Entity.Handle.Tags)
            if (SceneSchema.ForType(tag.Type) is { Transient: false } meta && !meta.Has(clean.Entity))
                into.Add(new SceneOverride { Target = path, Component = meta.Name, Kind = SceneOverrideKind.Add });
        foreach (var tag in clean.Entity.Handle.Tags)
            if (SceneSchema.ForType(tag.Type) is { Transient: false } meta && !meta.Has(live.Entity))
                into.Add(new SceneOverride { Target = path, Component = meta.Name, Kind = SceneOverrideKind.Remove });
        CompareScripts(path, live, clean, into);
    }

    private SceneOverride Added(string path, ComponentMeta meta, Side side)
    {
        var item = new SceneOverride { Target = path, Component = meta.Name, Kind = SceneOverrideKind.Add };
        if (!meta.IsTag && !meta.Marker) item.Value = Json(meta.Struct, meta.Get!(side.Entity.Handle), side, out item.Entities);
        return item;
    }

    private void Compare(string path, ComponentMeta meta, StructMeta fields, object a, object b, string prefix, Side live, Side clean, List<SceneOverride> into)
    {
        foreach (var field in fields.Fields)
        {
            if (a is ISelectiveFields x && !x.Saves(field.Name) && b is ISelectiveFields y && !y.Saves(field.Name)) continue; // unused in both
            object? va = field.Field.GetValue(a), vb = field.Field.GetValue(b);
            if (field.Value.Kind == ValueKind.Struct)
            {
                Compare(path, meta, field.Value.Struct!, va!, vb!, prefix + field.Name + ".", live, clean, into);
                continue;
            }
            if (field.Value.Kind != ValueKind.Entity && Equals(va, vb)) continue; // arrays and lists are compared as text
            var json = Json(field.Value, va, live, out var entities);
            if (entities == null && json == Json(field.Value, vb, clean, out _)) continue;
            into.Add(new SceneOverride { Target = path, Component = meta.Name, Field = prefix + field.Name, Value = json == "null" ? null : json, Entities = entities });
        }
    }

    private void CompareScripts(string path, Side live, Side clean, List<SceneOverride> into)
    {
        ScriptData[] a = ScriptsOf(live.Entity), b = ScriptsOf(clean.Entity);
        for (var i = 0; i < a.Length; i++)
        {
            var key = ScriptKey(a, i);
            var item = new SceneOverride { Target = path, Component = ScriptsName, Script = key };
            var at = FindScript(b, key);
            if (at < 0)
            {
                into.Add(AddedScript(item, a[i], live));
                continue;
            }
            if (a[i].Disabled != b[at].Disabled) into.Add(item with { Field = SceneOverride.DisabledField, Value = a[i].Disabled ? "true" : "false" });
            var names = (a[i].Fields ?? []).Concat(b[at].Fields ?? []).Select(f => f.Name).Where(n => n != null).Distinct();
            foreach (var name in names)
            {
                var value = ScriptValue(a[i], name!, live, out var entities);
                if (entities != null || value != ScriptValue(b[at], name!, clean, out _))
                    into.Add(item with { Field = name, Value = value, Entities = entities });
            }
        }
        for (var i = 0; i < b.Length; i++)
            if (FindScript(a, ScriptKey(b, i)) < 0)
                into.Add(new SceneOverride { Target = path, Component = ScriptsName, Script = ScriptKey(b, i), Kind = SceneOverrideKind.Remove });
    }

    private SceneOverride AddedScript(SceneOverride item, ScriptData data, Side side)
    {
        item.Kind = SceneOverrideKind.Add;
        item.Value = Without("Type", Json(DataMeta, data, side, out item.Entities)); // Script names it
        return item;
    }

    /// <summary>
    /// A script field as an override stores it: the <see cref="ScriptField"/> without its name. A field the data doesn't list
    /// has the class's initial value.
    /// </summary>
    private string ScriptValue(in ScriptData data, string name, Side side, out Entity[]? entities)
    {
        entities = null;
        if (name == SceneOverride.DisabledField) return data.Disabled ? "true" : "false";
        var field = new ScriptField { Name = name };
        var listed = false;
        foreach (var f in data.Fields ?? [])
            if (f.Name == name) (field, listed) = (f, true);
        if (ScriptType(data.Type) is { } type && SerializedType.For(type).Find(name) is { } info && !SceneSchema.HasReferences(info.Meta.Value))
        {
            try
            {
                // Through the field's type, so 2.50 in a file and 2.5 from a live script are the same.
                var value = listed ? info.FromJson(field.Value ?? "null") : Activator.CreateInstance(type) is { } fresh ? info.GetValue(fresh) : null;
                field.Value = info.ToJson(value, _assets);
            }
            catch (Exception e) when (e is InvalidDataException or JsonException or System.Reflection.TargetInvocationException or MissingMethodException)
            {
                // As it is written.
            }
        }
        return Without("Name", Json(ScriptFieldMeta, field, side, out entities));
    }

    private static string Without(string property, string json)
    {
        var node = (JsonObject)JsonNode.Parse(json)!;
        node.Remove(property);
        return JsonLayout.OneLine(node);
    }

    private string Json(ValueMeta meta, object? value, Side side, out Entity[]? entities)
    {
        var outside = new List<Entity>();
        var json = Writer(side, outside).ValueToJson(meta, value, "override");
        entities = outside.Count > 0 ? [.. outside] : null;
        return json;
    }

    private string Json(StructMeta meta, object box, Side side, out Entity[]? entities)
    {
        var outside = new List<Entity>();
        var json = Writer(side, outside).StructToJson(meta, box, "override");
        entities = outside.Count > 0 ? [.. outside] : null;
        return json;
    }

    private SceneWriter Writer(Side side, List<Entity> outside) => new(_assets, _log)
    {
        EntityText = e =>
        {
            if (!e.IsAlive) return "0";
            if (e != side.Root && PathOf(e, side.Root) is { } path) return $"\"@{path}\"";
            outside.Add(e);
            return $"\"#{outside.Count - 1}\"";
        },
    };

    // ---------------------------------------------------------------- reverting, applying to the source

    public int Revert(Entity root, Func<SceneOverride, bool> which)
    {
        var index = Index(root);
        var source = IsCurrent(root, index) ? SourceOf(root.Get<SceneLink>().Scene) : null;
        var rest = new List<SceneOverride>();
        var reverted = 0;
        foreach (var item in ItemsOf(root))
        {
            if (!which(item))
            {
                rest.Add(item);
                continue;
            }
            reverted++;
            if (source != null && item.Target != null && source.Index.TryGetValue(item.Target, out var clean) && Inverse(item, new Side(clean, source.Root)) is { } inverse)
                ApplyItem(inverse, index, apply: true);
        }
        if (reverted > 0) SetItems(root, [.. rest]);
        return reverted;
    }

    /// <summary>The override that gives an entity what the source has where <paramref name="item"/> changed it.</summary>
    private SceneOverride? Inverse(in SceneOverride item, Side clean)
    {
        if (item.Component == ScriptsName)
        {
            var scripts = ScriptsOf(clean.Entity);
            var at = FindScript(scripts, item.Script);
            if (item.Kind != SceneOverrideKind.Set)
                return at < 0 ? item with { Kind = SceneOverrideKind.Remove, Value = null, Entities = null } : AddedScript(item, scripts[at], clean);
            if (at < 0) return null;
            return item with { Value = ScriptValue(scripts[at], item.Field ?? "", clean, out _), Entities = null };
        }
        if (item.Component == null || SceneSchema.Find(item.Component) is not { Transient: false } meta) return null;
        var has = meta.Has(clean.Entity);
        if (item.Kind != SceneOverrideKind.Set)
            return has ? Added(item.Target!, meta, clean) : item with { Kind = SceneOverrideKind.Remove, Value = null, Entities = null };
        if (!has || meta.IsTag || meta.Marker || FindField(meta, item.Field) is not { } fields) return null;
        return item with { Value = Json(fields[^1].Value, Get(meta, clean.Entity, fields), clean, out _), Entities = null };
    }

    /// <summary>
    /// The source file of <paramref name="root"/> with the chosen overrides applied to it, in the canonical layout; the ones
    /// it can't take, and those not chosen, are in <paramref name="rest"/>.
    /// </summary>
    public byte[] BuildSource(Entity root, Func<SceneOverride, bool> which, out string file, out SceneOverride[] rest)
    {
        var handle = root.Get<SceneLink>().Scene;
        if (!_assets.TryGet<Scene>(handle.Id, out var scene) || !File.Exists(scene.Path))
            throw new InvalidOperationException($"{_assets.GetPath(handle.Id) ?? "The linked scene"} isn't loaded from a file on disk, so nothing can be applied to it.");
        file = scene.Path;
        var world = new World();
        var created = Scenes.Instantiate(scene, world, authored: true);
        var index = new Dictionary<string, Entity>(StringComparer.Ordinal);
        for (var i = 0; i < created.Length; i++)
        {
            var id = scene.Entities[i].LocalId.ToString(CultureInfo.InvariantCulture);
            index[id] = created[i];
            if (!created[i].Has<SceneLink>()) continue;
            foreach (var (path, content) in Index(created[i])) index[id + "/" + path] = content;
        }
        var kept = new List<SceneOverride>();
        var nested = new HashSet<Entity>();
        foreach (var item in ItemsOf(root))
        {
            if (!which(item) || item.Entities is { Length: > 0 } || NamesNested(item) || ApplyItem(item, index, apply: true) != SceneOverrideState.Applied)
            {
                kept.Add(item);
                continue;
            }
            if (item.Target!.Contains('/')) nested.Add(index[item.Target.Split('/')[0]]);
        }
        foreach (var instance in nested) Capture(instance, null); // its overrides in the source's own file
        rest = [.. kept];
        return new SceneWriter(_assets, _log, SceneSaveOptions.Editor)
            .Write(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(Scenes.RootsOf(world)), scene.Path, _assets.GetPath(handle.Id));
    }

    /// <summary>Whether a value in the source's own entities names an entity of a scene nested in it, which its file can't.</summary>
    private static bool NamesNested(in SceneOverride item)
    {
        if (item.Value == null || item.Target!.Contains('/')) return false;
        for (var at = item.Value.IndexOf("\"@", StringComparison.Ordinal); at >= 0; at = item.Value.IndexOf("\"@", at + 2, StringComparison.Ordinal))
            if (item.Value.IndexOf('/', at) is >= 0 and var slash && slash < item.Value.IndexOf('"', at + 2)) return true;
        return false;
    }
}

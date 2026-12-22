using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Yeti.Assets;

namespace Yeti.Scenes;

/// <summary>
/// Writes entities to scene JSON (format version <see cref="SceneFormat.Version"/>), in the diff-friendly layout: one
/// entity object per block, one component per line (<see cref="JsonLayout"/>), components sorted by name, fields in
/// declaration order, and entity ids taken from <see cref="Authored.Id"/> when present so they stay stable.
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The writer is created and disposed per Write call (using).")]
internal sealed class SceneWriter(AssetServer assets, ILogger log, SceneSaveOptions? options = null)
{
    private readonly SceneSaveOptions _options = options ?? SceneSaveOptions.Default;
    private readonly List<Entity> _order = [];
    private readonly Dictionary<Entity, int> _ids = new();
    private readonly List<(ComponentMeta Meta, object? Box)> _components = [];
    private readonly List<string> _tags = [];
    private readonly ArrayBufferWriter<byte> _buffer = new();
    private Utf8JsonWriter _json = null!;
    private string _path = "";
    private string _where = "";

    /// <summary>Writes the roots and their subtrees.</summary>
    /// <param name="roots">The entities to save, with their subtrees.</param>
    /// <param name="displayPath">The name used in messages.</param>
    /// <param name="targetKey">The asset key of the file being written, to refuse a scene that would contain itself; null for streams.</param>
    public byte[] Write(ReadOnlySpan<Entity> roots, string displayPath, string? targetKey = null)
    {
        _path = displayPath;
        Collect(roots);
        if (targetKey != null) CheckNoSelfLinks(targetKey);
        AssignIds();

        using var stream = new MemoryStream();
        using (var main = new Utf8JsonWriter(stream, JsonLayout.Indented))
        {
            main.WriteStartObject();
            main.WriteNumber("version", SceneFormat.Version);
            main.WriteStartArray("entities");
            foreach (var entity in _order)
                WriteEntity(main, entity);
            main.WriteEndArray();
            main.WriteEndObject();
        }
        stream.WriteByte((byte)'\n');
        return stream.ToArray();
    }

    // ---------------------------------------------------------------- what is saved

    private bool Includes(Entity entity) => !_options.AuthoredOnly || entity.Has<Authored>();

    private bool LinksAsReferences => _options.NestedScenes == NestedSceneSaveMode.Reference;

    /// <summary>
    /// Orders the roots and their subtrees depth-first, parents before children, in hierarchy order. Entities that aren't
    /// saved (runtime ones in an authored-only save, linked content) are skipped; an authored-only save still visits the
    /// children of a skipped runtime entity, which become roots.
    /// </summary>
    private void Collect(ReadOnlySpan<Entity> roots)
    {
        // A root inside another root's subtree is saved with that ancestor, wherever it is in the list, so parents
        // always come before their children even when roots are passed child-first.
        var given = new HashSet<Entity>();
        foreach (var root in roots)
            if (root.IsAlive) given.Add(root);

        var sorted = new List<Entity>(roots.Length);
        foreach (var root in roots)
            if (root.IsAlive && !HasAncestorIn(root, given)) sorted.Add(root);
        // Authored roots in file-id order, so a re-save doesn't depend on runtime entity ids; then the rest, as given.
        var stable = sorted.Select((e, i) => (Entity: e, Index: i))
            .OrderBy(x => x.Entity.TryGet<Authored>(out var a) && a.Id > 0 ? 0 : 1)
            .ThenBy(x => x.Entity.TryGet<Authored>(out var a) ? a.Id : 0)
            .ThenBy(x => x.Index)
            .Select(x => x.Entity)
            .ToList();

        var visited = new HashSet<Entity>();
        var stack = new Stack<(Entity Entity, bool IsRoot)>();
        foreach (var root in stable)
        {
            stack.Push((root, true));
            while (stack.Count > 0)
            {
                var (entity, isRoot) = stack.Pop();
                if (!visited.Add(entity)) continue;
                // Linked content belongs to its source file; a root given explicitly is still written (a flat copy).
                if (!isRoot && LinksAsReferences && entity.HasTag<SceneLinkContent>()) continue;
                if (Includes(entity)) _order.Add(entity);
                var children = entity.Children;
                for (var i = children.Count - 1; i >= 0; i--)
                {
                    var child = children[i];
                    // Children of a linked instance: its own extras are saved, its content only when flattening.
                    if (LinksAsReferences && child.HasTag<SceneLinkContent>() && entity.Has<SceneLink>()) continue;
                    stack.Push((child, false));
                }
            }
        }
    }

    private static bool HasAncestorIn(Entity entity, HashSet<Entity> set)
    {
        for (var p = entity.Parent; p.IsAlive; p = p.Parent)
            if (set.Contains(p)) return true;
        return false;
    }

    /// <summary>
    /// Ids: an entity's <see cref="Authored.Id"/> when it has one that is still free, else one above the highest. New and
    /// duplicate authored entities have their fresh id written back, so the next save keeps it.
    /// </summary>
    private void AssignIds()
    {
        var used = new HashSet<int>();
        foreach (var entity in _order)
            if (entity.TryGet<Authored>(out var a) && a.Id > 0 && used.Add(a.Id))
                _ids[entity] = a.Id;
        var next = used.Count > 0 ? used.Max() : 0;
        foreach (var entity in _order)
        {
            if (_ids.ContainsKey(entity)) continue;
            _ids[entity] = ++next;
            if (entity.Has<Authored>()) entity.Get<Authored>().Id = next;
        }
    }

    /// <summary>Refuses to write a linked instance of the file being written, directly or through other scenes.</summary>
    private void CheckNoSelfLinks(string targetKey)
    {
        foreach (var entity in _order)
        {
            if (!entity.TryGet<SceneLink>(out var link) || !link.Scene.IsValid) continue;
            var chain = new List<string>();
            if (SceneLinks.Reaches(assets, link.Scene.Id, targetKey, chain))
                throw new InvalidOperationException(
                    $"Can't save {_path}: it would contain itself through a linked scene ({SceneLinks.Short(targetKey)} → {string.Join(" → ", chain)}). Make that instance local or remove it.");
        }
    }

    // ---------------------------------------------------------------- entities

    private void WriteEntity(Utf8JsonWriter main, Entity entity)
    {
        var id = _ids[entity];
        var parent = entity.Parent;
        main.WriteStartObject();
        main.WriteNumber("id", id);
        main.WriteNumber("parent", parent.IsAlive && _ids.TryGetValue(parent, out var parentId) ? parentId : 0);

        _components.Clear();
        foreach (var type in entity.Handle.Archetype.ComponentTypes)
        {
            var meta = SceneSchema.ForType(type.Type);
            if (meta == null || meta.Transient) continue;
            if (_options.AuthoredOnly && meta.Type == typeof(Authored)) continue; // implied by the file
            if (!LinksAsReferences && (meta.Type == typeof(SceneLink) || meta.Type == typeof(SceneOverrides))) continue; // flattened: the content is written instead
            if (meta.Type == typeof(SceneOverrides) && entity.Get<SceneOverrides>().Items is not { Length: > 0 }) continue;
            if (_options.ComponentFilter is { } filter && !filter(entity, meta.Type)) continue;
            _components.Add((meta, meta.Marker ? null : meta.Get!(entity.Handle)));
        }
        _components.Sort(static (a, b) => string.CompareOrdinal(a.Meta.Name, b.Meta.Name));

        main.WriteStartObject("components");
        foreach (var (meta, box) in _components)
        {
            main.WritePropertyName(meta.Name);
            if (box == null)
            {
                main.WriteRawValue("{}");
                continue;
            }
            _where = $"scene entity {id}, {meta.Name}";
            main.WriteRawValue(JsonLayout.Component(meta.Name, OneLine(() => WriteStruct(meta.Struct, box))));
        }
        main.WriteEndObject();

        _tags.Clear();
        foreach (var tag in entity.Handle.Tags)
            if (SceneSchema.ForType(tag.Type) is { Transient: false } meta
                && (_options.ComponentFilter is not { } filter || filter(entity, meta.Type)))
                _tags.Add(meta.Name);
        if (_tags.Count > 0)
        {
            _tags.Sort(StringComparer.Ordinal);
            main.WritePropertyName("tags");
            main.WriteRawValue(OneLine(() =>
            {
                _json.WriteStartArray();
                foreach (var tag in _tags) _json.WriteStringValue(tag);
                _json.WriteEndArray();
            }));
        }
        main.WriteEndObject();
    }

    /// <summary>Runs <paramref name="write"/> against a compact writer and returns its output as one canonical line.</summary>
    private string OneLine(Action write)
    {
        _buffer.ResetWrittenCount();
        using (_json = new Utf8JsonWriter(_buffer, JsonLayout.Compact))
            write();
        return JsonLayout.OneLine(_buffer.WrittenSpan);
    }

    // ---------------------------------------------------------------- standalone values (scripts, data assets)

    /// <summary>
    /// One value as a canonical JSON line, by the scene rules. Entity values are written as null (there are no file ids
    /// here); asset handles as paths.
    /// </summary>
    public string ValueToJson(ValueMeta meta, object? value, string where)
    {
        _where = where;
        return OneLine(() => WriteValue(meta, value, ""));
    }

    /// <summary>
    /// Writes the fields of <paramref name="box"/> as a JSON object on <paramref name="main"/>, one field per line with
    /// one-line values (data asset files).
    /// </summary>
    public void WriteFieldsPerLine(Utf8JsonWriter main, StructMeta meta, object box, string where)
    {
        _where = where;
        main.WriteStartObject();
        foreach (var field in meta.Fields)
        {
            var value = field.Field.GetValue(box);
            if (IsLeftOut(field, box, value)) continue;
            main.WritePropertyName(field.Name);
            main.WriteRawValue(OneLine(() => WriteValue(field.Value, value, field.Name)));
        }
        main.WriteEndObject();
    }

    /// <summary>A struct's saved fields as one canonical JSON line (see <see cref="ValueToJson"/>).</summary>
    public string StructToJson(StructMeta meta, object box, string where)
    {
        _where = where;
        return OneLine(() => WriteStruct(meta, box));
    }

    /// <summary>Writes entities as this JSON instead of as file ids (overrides of a linked instance).</summary>
    public Func<Entity, string>? EntityText { get; init; }

    // ---------------------------------------------------------------- values

    private void WriteStruct(StructMeta meta, object box)
    {
        _json.WriteStartObject();
        foreach (var field in meta.Fields)
        {
            var value = field.Field.GetValue(box);
            if (IsLeftOut(field, box, value)) continue;
            _json.WritePropertyName(field.Name);
            WriteValue(field.Value, value, field.Name);
        }
        _json.WriteEndObject();
    }

    private static bool IsLeftOut(FieldMeta field, object box, object? value) =>
        (field.OmitDefault && IsDefault(field, value)) || (box is ISelectiveFields some && !some.Saves(field.Name));

    private static bool IsDefault(FieldMeta field, object? value) =>
        value == null
        || field.Value.Kind != ValueKind.Nullable // a nullable's 0 or false was set, and only its null is the default
        && (value is Array { Length: 0 } || value is ValueType && value.Equals(Activator.CreateInstance(value.GetType())));

    private void WriteValue(ValueMeta meta, object? value, string field)
    {
        switch (meta.Kind)
        {
            case ValueKind.Bool: _json.WriteBooleanValue((bool)value!); break;
            case ValueKind.Byte: _json.WriteNumberValue((byte)value!); break;
            case ValueKind.SByte: _json.WriteNumberValue((sbyte)value!); break;
            case ValueKind.Int16: _json.WriteNumberValue((short)value!); break;
            case ValueKind.UInt16: _json.WriteNumberValue((ushort)value!); break;
            case ValueKind.Int32: _json.WriteNumberValue((int)value!); break;
            case ValueKind.UInt32: _json.WriteNumberValue((uint)value!); break;
            case ValueKind.Int64: _json.WriteNumberValue((long)value!); break;
            case ValueKind.UInt64: _json.WriteNumberValue((ulong)value!); break;
            case ValueKind.Single: _json.WriteRawValue(F((float)value!)); break;
            case ValueKind.Double: _json.WriteRawValue(D((double)value!)); break;
            case ValueKind.Decimal: _json.WriteNumberValue((decimal)value!); break;
            case ValueKind.Char: _json.WriteStringValue(((char)value!).ToString()); break;
            case ValueKind.String:
                if (value == null) _json.WriteNullValue();
                else _json.WriteStringValue((string)value);
                break;
            case ValueKind.RawJson:
                if (value is not string { Length: > 0 } raw) _json.WriteNullValue();
                else _json.WriteRawValue(raw);
                break;
            case ValueKind.Enum: _json.WriteStringValue(value!.ToString()); break;
            case ValueKind.Vector2: { var v = (Vector2)value!; _json.WriteRawValue($"[{F(v.X)}, {F(v.Y)}]"); break; }
            case ValueKind.Vector3: { var v = (Vector3)value!; _json.WriteRawValue($"[{F(v.X)}, {F(v.Y)}, {F(v.Z)}]"); break; }
            case ValueKind.Vector4: { var v = (Vector4)value!; _json.WriteRawValue($"[{F(v.X)}, {F(v.Y)}, {F(v.Z)}, {F(v.W)}]"); break; }
            case ValueKind.Quaternion: { var v = (Quaternion)value!; _json.WriteRawValue($"[{F(v.X)}, {F(v.Y)}, {F(v.Z)}, {F(v.W)}]"); break; }
            case ValueKind.Color: _json.WriteStringValue("#" + ((Color)value!).ToRgba().ToString("X8", CultureInfo.InvariantCulture)); break;
            case ValueKind.Entity:
                if (EntityText != null) _json.WriteRawValue(EntityText((Entity)value!));
                else _json.WriteNumberValue(EntityId((Entity)value!, field));
                break;
            case ValueKind.AssetHandle:
                if (AssetPath(meta, value!, field) is { } path) _json.WriteStringValue(path);
                else _json.WriteNullValue();
                break;
            case ValueKind.Struct: WriteStruct(meta.Struct!, value!); break;
            case ValueKind.Nullable:
                if (value == null) _json.WriteNullValue();
                else WriteValue(meta.Inner!, value, field);
                break;
            case ValueKind.Array or ValueKind.List:
                if (value == null)
                {
                    _json.WriteNullValue();
                    break;
                }
                _json.WriteStartArray();
                foreach (var item in (System.Collections.IList)value)
                    WriteValue(meta.Element!, item, field);
                _json.WriteEndArray();
                break;
            case ValueKind.Custom:
                meta.Converter!.Write(_json, value);
                break;
        }
    }

    private int EntityId(Entity entity, string field)
    {
        if (entity == default) return 0;
        if (_ids.TryGetValue(entity, out var id)) return id;
        log.LogWarning("Scene {Path}: {Where}.{Field} refers to world entity {Entity}, which isn't being saved; it is saved as null",
            _path, _where, field, entity.Id);
        return 0;
    }

    private string? AssetPath(ValueMeta meta, object handle, string field)
    {
        var id = meta.Handle!.GetId(handle);
        if (id == 0) return null; // no asset
        var key = id > 0 ? assets.GetPath(id) : null;
        if (key == null)
        {
            log.LogWarning("Scene {Path}: {Where}.{Field} holds a {Type} that has no path (made in code?); it is saved as empty",
                _path, _where, field, meta.Type.Name);
            return null;
        }
        return RelativeAssetPath(assets.Root, key);
    }

    /// <summary>An asset key as files store it: relative to <paramref name="root"/> when under it, so the game folder can move.</summary>
    internal static string RelativeAssetPath(string root, string key)
    {
        if (AssetServer.IsVirtualPath(key)) return key;
        var prefix = AssetServer.ToKey(root).TrimEnd('/') + "/";
        return key.StartsWith(prefix, AssetServer.FilePathsIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            ? key[prefix.Length..]
            : key;
    }

    private static string F(float f) =>
        float.IsFinite(f) ? f.ToString(CultureInfo.InvariantCulture) : $"\"{f.ToString(CultureInfo.InvariantCulture)}\"";

    private static string D(double d) =>
        double.IsFinite(d) ? d.ToString(CultureInfo.InvariantCulture) : $"\"{d.ToString(CultureInfo.InvariantCulture)}\"";
}

/// <summary>Scene file format constants.</summary>
internal static class SceneFormat
{
    /// <summary>
    /// The version this engine writes and the newest it reads. Still 1: linked scenes are ordinary components
    /// (<see cref="SceneLink"/>) and the one-component-per-line layout and stable ids change only whitespace and id
    /// values, so every version-1 file reads as before.
    /// </summary>
    public const int Version = 1;
}

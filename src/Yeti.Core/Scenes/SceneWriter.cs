using System.Globalization;
using System.Numerics;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Yeti.Assets;

namespace Yeti.Scenes;

/// <summary>Writes entities to scene JSON (format version <see cref="SceneFormat.Version"/>).</summary>
internal sealed class SceneWriter(AssetServer assets, ILogger log)
{
    private readonly List<Entity> _order = [];
    private readonly Dictionary<Entity, int> _ids = new();
    private readonly List<(ComponentMeta Meta, object? Box)> _components = [];
    private readonly List<string> _tags = [];
    private Utf8JsonWriter _json = null!;
    private string _path = "";
    private string _where = "";

    public byte[] Write(ReadOnlySpan<Entity> roots, string displayPath)
    {
        _path = displayPath;
        Collect(roots);

        using var stream = new MemoryStream();
        using (_json = new Utf8JsonWriter(stream, new JsonWriterOptions
               {
                   Indented = true,
                   NewLine = "\n", // the same bytes on every OS, for clean diffs
                   Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // keep non-ASCII text readable
               }))
        {
            _json.WriteStartObject();
            _json.WriteNumber("version", SceneFormat.Version);
            _json.WriteStartArray("entities");
            foreach (var entity in _order)
                WriteEntity(entity);
            _json.WriteEndArray();
            _json.WriteEndObject();
        }
        stream.WriteByte((byte)'\n');
        return stream.ToArray();
    }

    /// <summary>Numbers the roots and their subtrees depth-first, parents before children, in hierarchy order.</summary>
    private void Collect(ReadOnlySpan<Entity> roots)
    {
        // A root inside another root's subtree is saved with that ancestor, wherever it is in the list, so parents
        // always come before their children even when roots are passed child-first.
        var given = new HashSet<Entity>();
        foreach (var root in roots)
            if (root.IsAlive) given.Add(root);

        var stack = new Stack<Entity>();
        foreach (var root in roots)
        {
            if (!root.IsAlive || _ids.ContainsKey(root) || HasAncestorIn(root, given)) continue;
            stack.Push(root);
            while (stack.Count > 0)
            {
                var entity = stack.Pop();
                if (_ids.ContainsKey(entity)) continue;
                _order.Add(entity);
                _ids[entity] = _order.Count;
                var children = entity.Children;
                for (var i = children.Count - 1; i >= 0; i--)
                    stack.Push(children[i]);
            }
        }
    }

    private static bool HasAncestorIn(Entity entity, HashSet<Entity> set)
    {
        for (var p = entity.Parent; p.IsAlive; p = p.Parent)
            if (set.Contains(p)) return true;
        return false;
    }

    private void WriteEntity(Entity entity)
    {
        var id = _ids[entity];
        var parent = entity.Parent;
        _json.WriteStartObject();
        _json.WriteNumber("id", id);
        _json.WriteNumber("parent", parent.IsAlive && _ids.TryGetValue(parent, out var parentId) ? parentId : 0);

        _components.Clear();
        foreach (var type in entity.Handle.Archetype.ComponentTypes)
        {
            var meta = SceneSchema.ForType(type.Type);
            if (meta == null || meta.Transient) continue;
            _components.Add((meta, meta.Marker ? null : meta.Get!(entity.Handle)));
        }
        _components.Sort(static (a, b) => string.CompareOrdinal(a.Meta.Name, b.Meta.Name));

        _json.WriteStartObject("components");
        foreach (var (meta, box) in _components)
        {
            _json.WritePropertyName(meta.Name);
            if (box == null)
            {
                _json.WriteStartObject();
                _json.WriteEndObject();
                continue;
            }
            _where = $"scene entity {id}, {meta.Name}";
            WriteStruct(meta.Struct, box);
        }
        _json.WriteEndObject();

        _tags.Clear();
        foreach (var tag in entity.Handle.Tags)
            if (SceneSchema.ForType(tag.Type) is { Transient: false } meta)
                _tags.Add(meta.Name);
        if (_tags.Count > 0)
        {
            _tags.Sort(StringComparer.Ordinal);
            _json.WriteStartArray("tags");
            foreach (var tag in _tags) _json.WriteStringValue(tag);
            _json.WriteEndArray();
        }
        _json.WriteEndObject();
    }

    private void WriteStruct(StructMeta meta, object box)
    {
        _json.WriteStartObject();
        foreach (var field in meta.Fields)
        {
            _json.WritePropertyName(field.Name);
            WriteValue(field.Value, field.Field.GetValue(box), field.Name);
        }
        _json.WriteEndObject();
    }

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
            case ValueKind.Enum: _json.WriteStringValue(value!.ToString()); break;
            case ValueKind.Vector2: { var v = (Vector2)value!; _json.WriteRawValue($"[{F(v.X)}, {F(v.Y)}]"); break; }
            case ValueKind.Vector3: { var v = (Vector3)value!; _json.WriteRawValue($"[{F(v.X)}, {F(v.Y)}, {F(v.Z)}]"); break; }
            case ValueKind.Vector4: { var v = (Vector4)value!; _json.WriteRawValue($"[{F(v.X)}, {F(v.Y)}, {F(v.Z)}, {F(v.W)}]"); break; }
            case ValueKind.Quaternion: { var v = (Quaternion)value!; _json.WriteRawValue($"[{F(v.X)}, {F(v.Y)}, {F(v.Z)}, {F(v.W)}]"); break; }
            case ValueKind.Color: _json.WriteStringValue("#" + ((Color)value!).ToRgba().ToString("X8", CultureInfo.InvariantCulture)); break;
            case ValueKind.Entity: _json.WriteNumberValue(EntityId((Entity)value!, field)); break;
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
        if (AssetServer.IsVirtualPath(key)) return key;
        // Under the asset root: relative, so the scene still works when the game folder moves.
        var root = AssetServer.ToKey(assets.Root).TrimEnd('/') + "/";
        return key.StartsWith(root, AssetServer.FilePathsIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            ? key[root.Length..]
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
    /// <summary>The version this engine writes and the newest it reads.</summary>
    public const int Version = 1;
}

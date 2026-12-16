using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Yeti.Scenes;

/// <summary>
/// Parses scene JSON into a <see cref="Scene"/>: entities with boxed component templates, entity references as
/// scene indices, and asset references to load on the main thread. Runs on an asset worker.
/// </summary>
internal sealed class SceneReader(string path, ILogger log, Action<string> warnOnce)
{
    private readonly List<FieldInfo> _fieldPath = [];
    private readonly List<(EntityRef Ref, int LocalId)> _entityRefs = [];
    private readonly List<AssetRef> _assets = [];
    private ComponentTemplate _current = null!;
    private string _where = "";

    public Scene Read(byte[] utf8)
    {
        using var doc = JsonDocument.Parse(utf8, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var versionElement) || !versionElement.TryGetInt32(out var version))
            throw new InvalidDataException($"{path} is not a scene file: expected an object with a \"version\" number.");
        if (version < 1 || version > SceneFormat.Version)
            throw new NotSupportedException($"{path} is scene format version {version}; this engine reads up to {SceneFormat.Version}.");
        if (!root.TryGetProperty("entities", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"{path}: missing the \"entities\" array.");

        var entities = new SceneEntity[list.GetArrayLength()];
        var indexById = new Dictionary<int, int>(entities.Length);
        var parentIds = new int[entities.Length];
        var templates = new List<ComponentTemplate>();

        var index = 0;
        foreach (var element in list.EnumerateArray())
        {
            var entity = entities[index] = new SceneEntity();
            if (!element.TryGetProperty("id", out var idElement) || !idElement.TryGetInt32(out entity.LocalId) || entity.LocalId <= 0)
                throw new InvalidDataException($"{path}: entity #{index + 1} needs a positive \"id\".");
            if (!indexById.TryAdd(entity.LocalId, index))
                throw new InvalidDataException($"{path}: entity id {entity.LocalId} is used twice.");
            parentIds[index] = element.TryGetProperty("parent", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;

            templates.Clear();
            if (element.TryGetProperty("components", out var components))
            {
                foreach (var property in components.EnumerateObject())
                {
                    var meta = SceneSchema.Find(property.Name);
                    if (meta == null || meta.IsTag)
                    {
                        warnOnce(property.Name);
                        continue;
                    }
                    entity.Types.Add(meta.ComponentTypes);
                    templates.Add(ReadComponent(meta, property.Value, entity.LocalId));
                }
            }
            entity.Components = templates.ToArray();

            if (element.TryGetProperty("tags", out var tags))
            {
                foreach (var tag in tags.EnumerateArray())
                {
                    var name = tag.GetString() ?? "";
                    var meta = SceneSchema.Find(name);
                    if (meta is not { IsTag: true })
                    {
                        warnOnce(name);
                        continue;
                    }
                    entity.Tags.Add(meta.Tags);
                }
            }
            index++;
        }

        // Second pass: ids to indices, now that every entity is known.
        for (var i = 0; i < entities.Length; i++)
        {
            if (parentIds[i] == 0) continue;
            if (!indexById.TryGetValue(parentIds[i], out var parentIndex) || parentIndex == i)
                throw new InvalidDataException($"{path}: entity {entities[i].LocalId} has an unknown parent {parentIds[i]}.");
            entities[i].ParentIndex = parentIndex;
        }
        CheckNoCycles(entities);

        ResolveEntityRefs(entities, indexById);

        return new Scene(path, version, entities, _assets.ToArray());
    }

    private void CheckNoCycles(SceneEntity[] entities)
    {
        for (var i = 0; i < entities.Length; i++)
        {
            var steps = 0;
            for (var p = entities[i].ParentIndex; p >= 0; p = entities[p].ParentIndex)
                if (++steps > entities.Length)
                    throw new InvalidDataException($"{path}: entity {entities[i].LocalId} is its own ancestor.");
        }
    }

    private void ResolveEntityRefs(SceneEntity[] entities, Dictionary<int, int> indexById)
    {
        foreach (var entity in entities)
        {
            foreach (var template in entity.Components)
            {
                if (template.EntityRefs == null) continue;
                for (var r = 0; r < template.EntityRefs.Length; r++)
                {
                    var reference = template.EntityRefs[r]; // TargetIndex still holds the scene-local id
                    var target = -1;
                    if (indexById.TryGetValue(reference.TargetIndex, out var targetIndex))
                        target = targetIndex;
                    else
                        log.LogWarning("Scene {Path}: a reference to entity {Id}, which isn't in the scene, is loaded as null", path, reference.TargetIndex);
                    template.EntityRefs[r] = reference with { TargetIndex = target };
                }
            }
        }
    }

    private ComponentTemplate ReadComponent(ComponentMeta meta, JsonElement value, int entityId)
    {
        _where = $"scene entity {entityId}, {meta.Name}";
        var box = Activator.CreateInstance(meta.Type)!; // runs a parameterless constructor (e.g. Transform2D's unit scale)
        _current = new ComponentTemplate(meta, box);
        var firstRef = _entityRefs.Count;
        if (!meta.Marker)
        {
            if (value.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"{path}: {_where}: expected an object.");
            _fieldPath.Clear();
            ReadStruct(meta.Struct, value, box);
        }
        if (_entityRefs.Count > firstRef)
        {
            var refs = new EntityRef[_entityRefs.Count - firstRef];
            for (var i = 0; i < refs.Length; i++)
                refs[i] = _entityRefs[firstRef + i].Ref with { TargetIndex = _entityRefs[firstRef + i].LocalId }; // local id until resolved
            _current.EntityRefs = refs;
        }
        return _current;
    }

    private void ReadStruct(StructMeta meta, JsonElement json, object box)
    {
        foreach (var property in json.EnumerateObject())
        {
            if (!meta.ByName.TryGetValue(property.Name, out var field))
            {
                warnOnce($"{meta.Type.FullName}.{property.Name}");
                continue;
            }
            _fieldPath.Add(field.Field);
            try
            {
                var current = field.Value.Kind == ValueKind.Struct ? field.Field.GetValue(box) : null;
                field.Field.SetValue(box, ReadValue(field.Value, property.Value, current));
            }
            catch (Exception e) when (e is InvalidOperationException or FormatException or OverflowException or ArgumentException or KeyNotFoundException)
            {
                throw new InvalidDataException($"{path}: {_where}.{field.Name}: {e.Message}", e);
            }
            _fieldPath.RemoveAt(_fieldPath.Count - 1);
        }
    }

    private object? ReadValue(ValueMeta meta, JsonElement json, object? current)
    {
        switch (meta.Kind)
        {
            case ValueKind.Bool: return json.GetBoolean();
            case ValueKind.Byte: return json.GetByte();
            case ValueKind.SByte: return json.GetSByte();
            case ValueKind.Int16: return json.GetInt16();
            case ValueKind.UInt16: return json.GetUInt16();
            case ValueKind.Int32: return json.GetInt32();
            case ValueKind.UInt32: return json.GetUInt32();
            case ValueKind.Int64: return json.GetInt64();
            case ValueKind.UInt64: return json.GetUInt64();
            case ValueKind.Single: return F(json);
            case ValueKind.Double:
                return json.ValueKind == JsonValueKind.String ? double.Parse(json.GetString()!, CultureInfo.InvariantCulture) : json.GetDouble();
            case ValueKind.Decimal: return json.GetDecimal();
            case ValueKind.Char:
                return json.GetString() is { Length: 1 } c ? c[0] : throw new FormatException("expected a one-character string");
            case ValueKind.String:
                return json.ValueKind == JsonValueKind.Null ? null : json.GetString();
            case ValueKind.Enum:
                return json.ValueKind == JsonValueKind.Number
                    ? Enum.ToObject(meta.Type, json.GetInt64())
                    : Enum.Parse(meta.Type, json.GetString()!);
            case ValueKind.Vector2: { var a = Floats(json, 2); return new Vector2(a[0], a[1]); }
            case ValueKind.Vector3: { var a = Floats(json, 3); return new Vector3(a[0], a[1], a[2]); }
            case ValueKind.Vector4: { var a = Floats(json, 4); return new Vector4(a[0], a[1], a[2], a[3]); }
            case ValueKind.Quaternion: { var a = Floats(json, 4); return new Quaternion(a[0], a[1], a[2], a[3]); }
            case ValueKind.Color: return Color.FromHex(json.GetString() ?? throw new FormatException("expected a hex color string"));
            case ValueKind.Entity:
            {
                var id = json.ValueKind == JsonValueKind.Null ? 0 : json.GetInt32();
                if (id != 0) _entityRefs.Add((new EntityRef(_fieldPath.ToArray(), 0), id));
                return default(Entity);
            }
            case ValueKind.AssetHandle:
            {
                if (json.ValueKind != JsonValueKind.Null && json.GetString() is { Length: > 0 } assetPath)
                    _assets.Add(new AssetRef(_current, _fieldPath.ToArray(), meta.Handle!, assetPath));
                return Activator.CreateInstance(meta.Type); // empty until the scene finishes loading
            }
            case ValueKind.Struct:
            {
                if (json.ValueKind != JsonValueKind.Object) throw new FormatException("expected an object");
                var box = current ?? Activator.CreateInstance(meta.Type)!;
                ReadStruct(meta.Struct!, json, box);
                return box;
            }
            case ValueKind.Nullable:
                return json.ValueKind == JsonValueKind.Null ? null : ReadValue(meta.Inner!, json, null);
            default:
                throw new FormatException($"unsupported kind {meta.Kind}");
        }
    }

    private static float F(JsonElement json) =>
        json.ValueKind == JsonValueKind.String ? float.Parse(json.GetString()!, CultureInfo.InvariantCulture) : json.GetSingle();

    private static float[] Floats(JsonElement json, int count)
    {
        if (json.ValueKind != JsonValueKind.Array || json.GetArrayLength() != count)
            throw new FormatException($"expected an array of {count} numbers");
        var result = new float[count];
        var i = 0;
        foreach (var item in json.EnumerateArray()) result[i++] = F(item);
        return result;
    }
}

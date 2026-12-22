using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Yeti.Scenes;

/// <summary>
/// Parses scene JSON into a <see cref="Scene"/>: entities with boxed component templates, entity references as
/// scene indices, and asset references to load on the main thread. Runs on an asset worker.
/// </summary>
internal sealed class SceneReader(string path, ILogger log, Action<string, bool> warnOnce)
{
    private readonly List<PathStep> _fieldPath = [];
    private readonly List<(EntityRef Ref, int LocalId)> _entityRefs = [];
    private readonly List<AssetRef> _assets = [];
    private ComponentTemplate _current = null!;
    private object _currentBox = null!;
    private bool _standalone;
    private string _where = "";

    /// <summary>The asset references collected by <see cref="ReadFields"/>, to resolve once on the main thread.</summary>
    public AssetRef[] CollectedAssets => _assets.ToArray();

    /// <summary>
    /// Reads a JSON object into the fields of <paramref name="box"/> (a data asset: a class instance or a boxed
    /// struct) by the scene rules, outside any scene. Asset paths are collected in <see cref="CollectedAssets"/>;
    /// <see cref="Entity"/> fields are rejected, since there are no entities to point at.
    /// </summary>
    /// <exception cref="InvalidDataException">The JSON doesn't match; the message names the file and field.</exception>
    public void ReadFields(StructMeta meta, JsonElement json, object box, string where)
    {
        _standalone = true;
        _where = where;
        _currentBox = box;
        _fieldPath.Clear();
        if (json.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"{path}: {where}: expected an object.");
        ReadStruct(meta, json, box);
    }

    /// <summary>
    /// Reads one value by the scene rules, outside any scene (a script field). It must not contain entity or asset
    /// references; callers handle those themselves.
    /// </summary>
    /// <exception cref="InvalidDataException">The JSON doesn't match the type.</exception>
    public object? ReadStandaloneValue(ValueMeta meta, JsonElement json, string where)
    {
        _standalone = true;
        _where = where;
        _fieldPath.Clear();
        try
        {
            return ReadValue(meta, json, null);
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or OverflowException or ArgumentException or KeyNotFoundException or JsonException)
        {
            throw new InvalidDataException($"{path}: {where}: {e.Message}", e);
        }
    }

    /// <summary>Reads the text <see cref="SceneWriter.EntityText"/> wrote for an entity (overrides of a linked instance).</summary>
    public Func<string, Entity>? EntityByText { get; init; }

    /// <summary>
    /// Reads one value into the field at <paramref name="fields"/> of the component box <paramref name="box"/>. Asset paths
    /// are collected in <see cref="CollectedAssets"/>, to write into the box.
    /// </summary>
    /// <exception cref="InvalidDataException">The JSON doesn't match the field.</exception>
    public void ReadField(FieldMeta[] fields, JsonElement json, object box, string where)
    {
        _standalone = true;
        _where = where;
        _currentBox = box;
        _fieldPath.Clear();
        foreach (var field in fields) _fieldPath.Add(field.Field);
        var steps = _fieldPath.ToArray();
        try
        {
            SceneSchema.SetPath(box, steps, 0, ReadValue(fields[^1].Value, json, null));
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or OverflowException or ArgumentException or KeyNotFoundException or JsonException)
        {
            throw new InvalidDataException($"{path}: {where}: {e.Message}", e);
        }
    }

    /// <summary>Parses a scene file.</summary>
    /// <exception cref="InvalidDataException">The JSON is malformed or doesn't have the scene structure; the message names the file.</exception>
    /// <exception cref="NotSupportedException">The format version is too new, or a component has an unsupported field type.</exception>
    public Scene Read(byte[] utf8)
    {
        try
        {
            return ReadDocument(utf8);
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or OverflowException
                                      or KeyNotFoundException or ArgumentException or IndexOutOfRangeException)
        {
            // System.Text.Json reports a wrong element kind as InvalidOperationException; keep the documented contract.
            throw new InvalidDataException($"{path} is not a valid scene file: {e.Message}", e);
        }
    }

    private Scene ReadDocument(byte[] utf8)
    {
        using var doc = JsonDocument.Parse(utf8, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var versionElement)
            || versionElement.ValueKind != JsonValueKind.Number || !versionElement.TryGetInt32(out var version))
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
            if (element.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"{path}: entity #{index + 1} is not an object.");
            var entity = entities[index] = new SceneEntity();
            if (!element.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.Number
                || !idElement.TryGetInt32(out entity.LocalId) || entity.LocalId <= 0)
                throw new InvalidDataException($"{path}: entity #{index + 1} needs a positive integer \"id\".");
            if (!indexById.TryAdd(entity.LocalId, index))
                throw new InvalidDataException($"{path}: entity id {entity.LocalId} is used twice.");
            if (element.TryGetProperty("parent", out var p) && p.ValueKind != JsonValueKind.Null)
            {
                if (p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out parentIds[index]) || parentIds[index] < 0)
                    throw new InvalidDataException($"{path}: entity {entity.LocalId} has a \"parent\" that isn't an entity id or 0.");
            }

            templates.Clear();
            if (element.TryGetProperty("components", out var components) && components.ValueKind != JsonValueKind.Null)
            {
                if (components.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"{path}: entity {entity.LocalId}: \"components\" must be an object of name: fields.");
                foreach (var property in components.EnumerateObject())
                {
                    var meta = SceneSchema.Find(property.Name);
                    if (meta == null || meta.IsTag || meta.Transient)
                    {
                        warnOnce(property.Name, meta is { Transient: true });
                        continue;
                    }
                    entity.Types.Add(meta.ComponentTypes);
                    templates.Add(ReadComponent(meta, property.Value, entity.LocalId));
                }
            }
            entity.Components = templates.ToArray();

            if (element.TryGetProperty("tags", out var tags) && tags.ValueKind != JsonValueKind.Null)
            {
                if (tags.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException($"{path}: entity {entity.LocalId}: \"tags\" must be an array of names.");
                foreach (var tag in tags.EnumerateArray())
                {
                    if (tag.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException($"{path}: entity {entity.LocalId}: every tag must be a name string.");
                    var name = tag.GetString()!;
                    var meta = SceneSchema.Find(name);
                    if (meta is not { IsTag: true } || meta.Transient)
                    {
                        warnOnce(name, meta is { Transient: true });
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

    /// <summary>Throws if a parent chain loops. Linear: each entity is walked once, by colouring (0 new, 1 on the current path, 2 known acyclic).</summary>
    private void CheckNoCycles(SceneEntity[] entities)
    {
        var state = new byte[entities.Length];
        for (var i = 0; i < entities.Length; i++)
        {
            if (state[i] != 0) continue;
            var p = i;
            while (p >= 0 && state[p] == 0)
            {
                state[p] = 1;
                p = entities[p].ParentIndex;
            }
            if (p >= 0 && state[p] == 1)
                throw new InvalidDataException($"{path}: entity {entities[p].LocalId} is its own ancestor.");
            for (p = i; p >= 0 && state[p] == 1; p = entities[p].ParentIndex) state[p] = 2;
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
        _currentBox = box;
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
                warnOnce($"{meta.Type.FullName}.{property.Name}", false);
                continue;
            }
            _fieldPath.Add(field.Field);
            try
            {
                var current = field.Value.Kind == ValueKind.Struct ? field.Field.GetValue(box) : null;
                field.Field.SetValue(box, ReadValue(field.Value, property.Value, current));
            }
            catch (Exception e) when (e is InvalidOperationException or FormatException or OverflowException or ArgumentException or KeyNotFoundException or JsonException)
            {
                throw new InvalidDataException($"{path}: {_where}.{field.Name}: {e.Message}", e);
            }
            _fieldPath.RemoveAt(_fieldPath.Count - 1);
        }
    }

    private object? ReadValue(ValueMeta meta, JsonElement json, object? current)
    {
        if (meta.Kind == ValueKind.Struct && current == null && json.ValueKind == JsonValueKind.Object)
            current = Activator.CreateInstance(meta.Type); // collection elements start from the struct's constructor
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
            case ValueKind.RawJson:
                return json.ValueKind == JsonValueKind.Null ? null : json.GetRawText();
            case ValueKind.Entity:
            {
                if (EntityByText != null && json.ValueKind == JsonValueKind.String) return EntityByText(json.GetString()!);
                if (_standalone)
                {
                    if (json.ValueKind == JsonValueKind.Null || json.ValueKind == JsonValueKind.Number && json.GetInt32() == 0) return default(Entity);
                    throw new FormatException("entity references can only be stored in scenes");
                }
                var id = json.ValueKind == JsonValueKind.Null ? 0 : json.GetInt32();
                if (id != 0) _entityRefs.Add((new EntityRef(_fieldPath.ToArray(), 0), id));
                return default(Entity);
            }
            case ValueKind.AssetHandle:
            {
                if (json.ValueKind != JsonValueKind.Null && json.GetString() is { Length: > 0 } assetPath)
                    _assets.Add(new AssetRef(_currentBox, _fieldPath.ToArray(), meta.Handle!, assetPath));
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
            case ValueKind.Array:
            {
                if (json.ValueKind == JsonValueKind.Null) return null;
                if (json.ValueKind != JsonValueKind.Array) throw new FormatException("expected an array");
                var array = Array.CreateInstance(meta.Element!.Type, json.GetArrayLength());
                var i = 0;
                foreach (var item in json.EnumerateArray())
                {
                    _fieldPath.Add(new PathStep(null, i));
                    array.SetValue(ReadValue(meta.Element, item, null), i++);
                    _fieldPath.RemoveAt(_fieldPath.Count - 1);
                }
                return array;
            }
            case ValueKind.List:
            {
                if (json.ValueKind == JsonValueKind.Null) return null;
                if (json.ValueKind != JsonValueKind.Array) throw new FormatException("expected an array");
                var list = (System.Collections.IList)Activator.CreateInstance(meta.Type, json.GetArrayLength())!;
                foreach (var item in json.EnumerateArray())
                {
                    _fieldPath.Add(new PathStep(null, list.Count));
                    list.Add(ReadValue(meta.Element!, item, null));
                    _fieldPath.RemoveAt(_fieldPath.Count - 1);
                }
                return list;
            }
            case ValueKind.Custom:
                return meta.Converter!.Read(json);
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

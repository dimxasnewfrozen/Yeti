using System.Text.Json;
using System.Text.Json.Nodes;
using Yeti.Scenes;

namespace Yeti.Assets;

/// <summary>What <see cref="AssetReferences.Rewrite(string, string, string, IEnumerable{string})"/> did.</summary>
/// <param name="ChangedFiles">The files that were rewritten (absolute paths).</param>
/// <param name="References">How many references were changed, over all files.</param>
/// <param name="Warnings">Places that couldn't be checked (a component or data type that isn't loaded, an unreadable file), for the editor to show.</param>
public sealed record AssetRewriteResult(IReadOnlyList<string> ChangedFiles, int References, IReadOnlyList<string> Warnings);

/// <summary>
/// Keeps asset references valid when an asset is renamed or moved: rewrites the paths stored in scenes, prefabs and
/// data assets. An editor calls it after moving the file.
/// </summary>
/// <remarks>
/// <para>
/// <b>Safe, not textual.</b> Each file is parsed, and only values the scene rules say are asset references are changed:
/// asset handle fields (including <see cref="SceneLink"/> sources and asset fields of data assets), string fields marked
/// <see cref="AssetPathAttribute"/> (e.g. script asset fields in <see cref="Scripting.ScriptField.Asset"/>), inside
/// structs, nullables, arrays and lists. Then the file is written again in the canonical layout. A string that merely
/// looks like the path is never touched.
/// </para>
/// <para>
/// <b>Matching.</b> Paths compare the way the <see cref="AssetServer"/> does (relative to the asset root, case-insensitive
/// on Windows and macOS). Renaming a folder rewrites everything under it. A rewritten reference keeps its style: relative
/// to the root if it was, absolute if it was.
/// </para>
/// <para>
/// <b>Limits.</b> Components and data types must be loaded to be understood; files using unknown ones are still
/// rewritten where possible, and each unknown name is reported in <see cref="AssetRewriteResult.Warnings"/> if its JSON
/// contains the old path. Values of <see cref="SceneValueConverters"/> types are opaque and not rewritten. A file with
/// JSON comments (hand-written) that holds a reference is not rewritten, since rewriting would drop the comments: it is
/// listed in <see cref="AssetRewriteResult.Warnings"/>, to be fixed by hand.
/// </para>
/// </remarks>
public static class AssetReferences
{
    private static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = false };
    private static readonly JsonDocumentOptions DocOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>
    /// Rewrites references to <paramref name="oldPath"/> (a file or folder) into <paramref name="newPath"/> in every file
    /// of <paramref name="files"/> that is a scene, prefab or data asset; other files are skipped. Unchanged files aren't
    /// written.
    /// </summary>
    /// <param name="assetRoot">The asset root that relative paths resolve against (<see cref="AssetServer.Root"/>).</param>
    /// <param name="oldPath">The asset's old path, relative to <paramref name="assetRoot"/> or absolute.</param>
    /// <param name="newPath">Its new path.</param>
    /// <param name="files">The files to update, e.g. <see cref="FindFiles"/>.</param>
    public static AssetRewriteResult Rewrite(string assetRoot, string oldPath, string newPath, IEnumerable<string> files)
    {
        ArgumentException.ThrowIfNullOrEmpty(assetRoot);
        ArgumentException.ThrowIfNullOrEmpty(oldPath);
        ArgumentException.ThrowIfNullOrEmpty(newPath);
        ArgumentNullException.ThrowIfNull(files);
        var root = Path.GetFullPath(assetRoot);
        var job = new Job(root, Key(root, oldPath), Key(root, newPath));
        var changed = new List<string>();
        foreach (var file in files)
        {
            var full = Path.GetFullPath(file, root);
            try
            {
                if (job.RewriteFile(full)) changed.Add(full);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
            {
                job.Warnings.Add($"{full}: not rewritten: {e.Message}");
            }
        }
        return new AssetRewriteResult(changed, job.Count, job.Warnings);
    }

    /// <summary><see cref="Rewrite(string, string, string, IEnumerable{string})"/> with <paramref name="assets"/>' root.</summary>
    public static AssetRewriteResult Rewrite(AssetServer assets, string oldPath, string newPath, IEnumerable<string> files)
    {
        ArgumentNullException.ThrowIfNull(assets);
        return Rewrite(assets.Root, oldPath, newPath, files);
    }

    /// <summary>
    /// The files of <paramref name="files"/> that refer to <paramref name="path"/> (a file or folder), each with how often: scenes,
    /// prefabs and data assets, understood as <see cref="Rewrite(string, string, string, IEnumerable{string})"/> does. Changes
    /// nothing.
    /// </summary>
    /// <param name="assetRoot">The asset root that relative paths resolve against.</param>
    /// <param name="path">The asset, relative to <paramref name="assetRoot"/> or absolute.</param>
    /// <param name="files">The files to look in, e.g. <see cref="FindFiles"/>.</param>
    public static IReadOnlyList<(string File, int Count)> Find(string assetRoot, string path, IEnumerable<string> files)
    {
        ArgumentException.ThrowIfNullOrEmpty(assetRoot);
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(files);
        var root = Path.GetFullPath(assetRoot);
        var job = new Job(root, Key(root, path), Key(root, path)) { CountOnly = true };
        var found = new List<(string, int)>();
        foreach (var file in files)
        {
            var full = Path.GetFullPath(file, root);
            var before = job.Count;
            try
            {
                job.RewriteFile(full);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException or NotSupportedException)
            {
                continue; // unreadable: nothing to find
            }
            if (job.Count > before) found.Add((full, job.Count - before));
        }
        return found;
    }

    /// <summary>Every <c>.json</c> file under <paramref name="assetRoot"/> (scenes, prefabs, data assets and others; Rewrite skips the others).</summary>
    public static IEnumerable<string> FindFiles(string assetRoot) =>
        Directory.Exists(assetRoot)
            ? Directory.EnumerateFiles(assetRoot, "*.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            : [];

    private static string Key(string root, string path) =>
        AssetServer.IsVirtualPath(path) ? path : AssetServer.ToKey(Path.GetFullPath(path, root));

    /// <summary>One rename: rewrites the files that name the old path.</summary>
    private sealed class Job(string root, string oldKey, string newKey)
    {
        public readonly List<string> Warnings = [];
        public int Count;

        /// <summary>Counts the references and writes nothing (<see cref="Find"/>).</summary>
        public bool CountOnly { get; init; }

        private string _file = "";

        private static StringComparison Comparison =>
            AssetServer.FilePathsIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        public bool RewriteFile(string file)
        {
            _file = file;
            var text = File.ReadAllText(file);
            JsonNode? node;
            try { node = JsonNode.Parse(text, NodeOptions, DocOptions); }
            catch (JsonException) { return false; } // not JSON we understand: not ours
            if (node is not JsonObject doc) return false;

            var before = Count;
            byte[] bytes;
            if (doc["entities"] is JsonArray entities && doc["version"] is JsonValue)
            {
                foreach (var entity in entities)
                    if (entity?["components"] is JsonObject components)
                        RewriteComponents(components);
                if (Count == before || CountOnly) return false;
                bytes = WriteScene(doc);
            }
            else if (doc["type"] is JsonValue typeNode && typeNode.TryGetValue<string>(out var typeName) && doc["data"] is JsonObject data)
            {
                var type = GameTypes.Resolve(typeName);
                if (type == null)
                {
                    if (Mentions(data)) Warnings.Add($"{file}: data type '{typeName}' isn't loaded, so its references weren't checked");
                    return false;
                }
                RewriteStruct(SceneSchema.GetStruct(type), data);
                if (Count == before || CountOnly) return false;
                bytes = WriteData(doc);
            }
            else
            {
                return false;
            }

            if (HasComments(text))
            {
                Warnings.Add($"{file}: has JSON comments, so its {Count - before} reference(s) weren't rewritten (that would drop the comments); update them by hand");
                Count = before;
                return false;
            }

            var temp = file + ".tmp";
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, file, overwrite: true);
            return true;
        }

        private static bool HasComments(string text)
        {
            if (!text.Contains("//", StringComparison.Ordinal) && !text.Contains("/*", StringComparison.Ordinal)) return false;
            var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(text),
                new JsonReaderOptions { CommentHandling = JsonCommentHandling.Allow, AllowTrailingCommas = true });
            try
            {
                while (reader.Read())
                    if (reader.TokenType == JsonTokenType.Comment) return true;
            }
            catch (JsonException) { return true; } // unreadable here, so don't risk losing anything
            return false;
        }

        private void RewriteComponents(JsonObject components)
        {
            foreach (var (name, value) in components.ToList())
            {
                var meta = SceneSchema.Find(name);
                if (meta == null || meta.IsTag || meta.Marker)
                {
                    if (meta == null && Mentions(value)) Warnings.Add($"{_file}: component '{name}' isn't a loaded type, so its references weren't checked");
                    continue;
                }
                if (value is JsonObject fields) RewriteStruct(meta.Struct, fields);
                if (meta.Type == typeof(SceneOverrides) && value?["Items"] is JsonArray overrides)
                    foreach (var item in overrides)
                        if (item is JsonObject o) RewriteOverride(o);
            }
        }

        /// <summary>The asset references in the value of a linked instance's override, which is written by the rules of the field it sets.</summary>
        private void RewriteOverride(JsonObject item)
        {
            if (item["Value"] is not { } value) return;
            var component = item["Component"]?.GetValue<string>();
            var field = item["Field"]?.GetValue<string>();
            if (item["Script"] != null)
            {
                if (value is JsonObject data)
                    RewriteStruct(SceneSchema.GetStruct(field == null ? typeof(Scripting.ScriptData) : typeof(Scripting.ScriptField)), data);
                return;
            }
            if (component == null || SceneSchema.Find(component) is not { IsTag: false, Marker: false } meta)
            {
                if (Mentions(value)) Warnings.Add($"{_file}: an override of '{component}', which isn't a loaded type, wasn't checked");
                return;
            }
            if (field == null)
            {
                if (value is JsonObject whole) RewriteStruct(meta.Struct, whole);
            }
            else if (LinkOverrides.FindField(meta, field) is { } path)
            {
                var replaced = path[^1].IsAssetPath ? Rewritten(value) : Rewrite(path[^1].Value, value);
                if (replaced != null) item["Value"] = replaced;
            }
        }

        private void RewriteStruct(StructMeta meta, JsonObject json)
        {
            foreach (var field in meta.Fields)
            {
                if (!json.TryGetPropertyValue(field.Name, out var child) || child == null) continue;
                if (field.IsAssetPath)
                {
                    if (Rewritten(child) is { } path) json[field.Name] = path;
                    continue;
                }
                if (Rewrite(field.Value, child) is { } replaced) json[field.Name] = replaced;
            }
        }

        /// <summary>Rewrites inside <paramref name="node"/>; returns a replacement when the node itself must change.</summary>
        private JsonNode? Rewrite(ValueMeta meta, JsonNode node)
        {
            switch (meta.Kind)
            {
                case ValueKind.AssetHandle:
                    return Rewritten(node);
                case ValueKind.Struct when node is JsonObject obj:
                    RewriteStruct(meta.Struct!, obj);
                    return null;
                case ValueKind.Nullable:
                    return Rewrite(meta.Inner!, node);
                case ValueKind.Array or ValueKind.List when node is JsonArray array:
                    for (var i = 0; i < array.Count; i++)
                        if (array[i] is { } item && Rewrite(meta.Element!, item) is { } replaced)
                            array[i] = replaced;
                    return null;
                default:
                    return null;
            }
        }

        /// <summary>The new reference for a string node that names the old path (or something under it), or null.</summary>
        private JsonNode? Rewritten(JsonNode node)
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out var reference) || string.IsNullOrEmpty(reference)) return null;
            string key;
            try { key = Key(root, reference); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }

            string newRefKey;
            if (string.Equals(key, oldKey, Comparison)) newRefKey = newKey;
            else if (key.StartsWith(oldKey.TrimEnd('/') + "/", Comparison)) newRefKey = newKey.TrimEnd('/') + key[oldKey.TrimEnd('/').Length..];
            else return null;

            Count++;
            var relative = !AssetServer.IsVirtualPath(reference) && !Path.IsPathRooted(reference);
            return JsonValue.Create(relative ? SceneWriter.RelativeAssetPath(root, newRefKey) : newRefKey);
        }

        /// <summary>Whether any string inside mentions the old path (for warnings about types that can't be checked).</summary>
        private bool Mentions(JsonNode? node) => node switch
        {
            JsonObject o => o.Any(p => Mentions(p.Value)),
            JsonArray a => a.Any(Mentions),
            JsonValue v when v.TryGetValue<string>(out var s) => !string.IsNullOrEmpty(s) && IsOldPath(s),
            _ => false,
        };

        private bool IsOldPath(string reference)
        {
            try
            {
                var key = Key(root, reference);
                return string.Equals(key, oldKey, Comparison) || key.StartsWith(oldKey.TrimEnd('/') + "/", Comparison);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }
    }

    // ---------------------------------------------------------------- canonical layouts (same bytes as the writers)

    private static byte[] WriteScene(JsonObject doc)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, JsonLayout.Indented))
        {
            w.WriteStartObject();
            foreach (var (name, value) in doc)
            {
                w.WritePropertyName(name);
                if (name == "entities" && value is JsonArray entities)
                {
                    w.WriteStartArray();
                    foreach (var entity in entities)
                    {
                        if (entity is not JsonObject e)
                        {
                            w.WriteRawValue(JsonLayout.OneLine(entity));
                            continue;
                        }
                        w.WriteStartObject();
                        foreach (var (key, item) in e)
                        {
                            w.WritePropertyName(key);
                            if (key == "components" && item is JsonObject components)
                            {
                                w.WriteStartObject();
                                foreach (var (component, fields) in components)
                                {
                                    w.WritePropertyName(component);
                                    w.WriteRawValue(JsonLayout.Component(component, JsonLayout.OneLine(fields)));
                                }
                                w.WriteEndObject();
                            }
                            else
                            {
                                w.WriteRawValue(JsonLayout.OneLine(item));
                            }
                        }
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
                else
                {
                    w.WriteRawValue(JsonLayout.OneLine(value));
                }
            }
            w.WriteEndObject();
        }
        stream.WriteByte((byte)'\n');
        return stream.ToArray();
    }

    private static byte[] WriteData(JsonObject doc)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, JsonLayout.Indented))
        {
            w.WriteStartObject();
            foreach (var (name, value) in doc)
            {
                w.WritePropertyName(name);
                if (name == "data" && value is JsonObject fields)
                {
                    w.WriteStartObject();
                    foreach (var (field, fieldValue) in fields)
                    {
                        w.WritePropertyName(field);
                        w.WriteRawValue(JsonLayout.OneLine(fieldValue));
                    }
                    w.WriteEndObject();
                }
                else
                {
                    w.WriteRawValue(JsonLayout.OneLine(value));
                }
            }
            w.WriteEndObject();
        }
        stream.WriteByte((byte)'\n');
        return stream.ToArray();
    }
}

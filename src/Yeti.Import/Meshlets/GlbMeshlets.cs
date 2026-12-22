using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yeti.Import.Meshlets;

/// <summary>
/// The meshlet stream in Yeti's processed model format: a GLB with the root extension <c>YETI_meshlets</c>,
/// listed in <c>extensionsUsed</c> but not required, so every glTF reader still loads the model and readers that know it
/// draw the meshlets. Version 1:
/// <code>
/// "extensions": { "YETI_meshlets": { "version": 1, "maxVertices": 64, "maxTriangles": 124,
///   "primitives": [ { "mesh": 0, "primitive": 0, "vertexCount": 2400, "indexCount": 12000, "meshletCount": 40,
///                     "meshlets": 7, "vertices": 8, "triangles": 9 } ] } }
/// </code>
/// <c>meshlets</c>, <c>vertices</c> and <c>triangles</c> are buffer views of buffer 0 (the GLB's BIN chunk):
/// <see cref="MeshletRecord"/>s (48 bytes each), the meshlets' vertex indices (<c>uint</c>, indices of the primitive's
/// vertices in glTF order) and their triangles (<c>uint</c>, three local corners as bytes 0–2). Bounds are in the
/// primitive's own space. <c>vertexCount</c> and <c>indexCount</c> let a reader reject a stream that doesn't match the
/// primitive it loaded. The reader is <c>Yeti.Backend.Sdl3.GltfImporter</c>.
/// </summary>
internal static class GlbMeshlets
{
    /// <summary>The extension's name.</summary>
    public const string Extension = "YETI_meshlets";

    /// <summary>The stream's format version.</summary>
    public const int FormatVersion = 1;

    private const uint Magic = 0x46546C67, JsonChunk = 0x4E4F534A, BinChunk = 0x004E4942;

    /// <summary>
    /// Returns <paramref name="glb"/> with meshlets for every indexed or plain triangle primitive of at least
    /// <see cref="MeshletOptions.MinTriangles"/> triangles; null when no primitive gets any (the model ships as it is).
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// The file isn't a valid GLB, already has the extension, or its JSON has a value of the wrong type or out of range.
    /// </exception>
    public static byte[]? Embed(ReadOnlySpan<byte> glb, MeshletOptions options, ICollection<string>? warnings, out string note)
    {
        options.Validate();
        var (root, bin) = Read(glb);
        try
        {
            return Embed(root, bin, options, warnings, out note);
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or OverflowException or ArgumentException)
        {
            // JsonNode throws these for a wrong-typed value (a string count, an object where an array belongs) or a
            // number out of range: the file is malformed, which the import reports for this asset alone.
            throw new InvalidDataException($"the GLB's JSON is malformed: {e.Message}", e);
        }
    }

    // Builds each triangle primitive's meshlets, appends them to a copy of the BIN chunk as new buffer views, and points at
    // them from the root's extension. The file's own data isn't touched, so other glTF readers still load it.
    private static byte[]? Embed(JsonObject root, byte[] bin, MeshletOptions options, ICollection<string>? warnings, out string note)
    {
        if (root["extensions"] is JsonObject existing && existing.ContainsKey(Extension))
            throw new InvalidDataException($"the GLB already has {Extension}");
        var buffers = root["buffers"] as JsonArray;
        if (buffers is { Count: > 0 } && buffers[0] is JsonObject first && first.ContainsKey("uri"))
        {
            note = "buffer 0 is an external file, so there's no BIN chunk for meshlets";
            warnings?.Add($"no meshlets: {note}");
            return null;
        }

        var accessors = root["accessors"] as JsonArray ?? [];
        var views = root["bufferViews"] as JsonArray ?? [];
        var meshes = root["meshes"] as JsonArray ?? [];
        var output = new MemoryStream();
        output.Write(bin);
        var entries = new JsonArray();
        long meshletTotal = 0, triangleTotal = 0;
        for (var m = 0; m < meshes.Count; m++)
        {
            if (meshes[m]?["primitives"] is not JsonArray primitives) continue;
            for (var p = 0; p < primitives.Count; p++)
            {
                if (primitives[p] is not JsonObject primitive) continue;
                if ((primitive["mode"]?.GetValue<int>() ?? 4) != 4) continue;
                if (primitive["attributes"]?["POSITION"] is not JsonValue positionIndex) continue;
                var where = string.Create(CultureInfo.InvariantCulture, $"mesh {m} primitive {p}");
                if (!TryReadPositions(accessors, views, bin, positionIndex.GetValue<int>(), out var positions, out var vertexCount, out var problem)
                    || !TryReadIndices(accessors, views, bin, primitive, vertexCount, out var indices, out problem))
                {
                    warnings?.Add($"no meshlets for {where}: {problem}");
                    continue;
                }
                if (indices.Length / 3 < options.MinTriangles) continue;
                var set = MeshletBuilder.Build(positions, 3, vertexCount, indices, options);
                if (set.Meshlets.Length == 0) continue;
                var meshletView = AddView(views, output, MemoryMarshal.AsBytes(set.Meshlets.AsSpan()));
                var vertexView = AddView(views, output, MemoryMarshal.AsBytes(set.Vertices.AsSpan()));
                var triangleView = AddView(views, output, MemoryMarshal.AsBytes(set.Triangles.AsSpan()));
                entries.Add(new JsonObject
                {
                    ["mesh"] = m,
                    ["primitive"] = p,
                    ["vertexCount"] = vertexCount,
                    ["indexCount"] = indices.Length,
                    ["meshletCount"] = set.Meshlets.Length,
                    ["meshlets"] = meshletView,
                    ["vertices"] = vertexView,
                    ["triangles"] = triangleView,
                });
                meshletTotal += set.Meshlets.Length;
                triangleTotal += set.TriangleCount;
            }
        }
        if (entries.Count == 0)
        {
            note = "no primitive is large enough for meshlets";
            return null;
        }

        root["bufferViews"] = views;
        if (buffers is not { Count: > 0 })
        {
            buffers = [new JsonObject()];
            root["buffers"] = buffers;
        }
        buffers[0]!["byteLength"] = output.Length;
        var extensions = root["extensions"] as JsonObject ?? [];
        extensions[Extension] = new JsonObject
        {
            ["version"] = FormatVersion,
            ["maxVertices"] = options.MaxVertices,
            ["maxTriangles"] = options.MaxTriangles,
            ["primitives"] = entries,
        };
        root["extensions"] = extensions;
        var used = root["extensionsUsed"] as JsonArray ?? [];
        if (!used.Any(e => e?.GetValue<string>() == Extension)) used.Add(Extension);
        root["extensionsUsed"] = used;

        note = string.Create(CultureInfo.InvariantCulture, $"{meshletTotal} meshlets of {triangleTotal} triangles in {entries.Count} primitive(s)");
        return Write(root, output.ToArray());
    }

    /// <summary>The JSON and the BIN chunk (empty when there is none) of a GLB.</summary>
    internal static (JsonObject Root, byte[] Bin) Read(ReadOnlySpan<byte> glb)
    {
        if (glb.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian(glb) != Magic) throw new InvalidDataException("not a GLB file");
        if (BinaryPrimitives.ReadUInt32LittleEndian(glb[4..]) != 2) throw new InvalidDataException("not a glTF 2.0 GLB");
        var total = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(glb[8..]), (uint)glb.Length);
        JsonObject? root = null;
        byte[] bin = [];
        var at = 12;
        while (at + 8 <= total)
        {
            var length = BinaryPrimitives.ReadUInt32LittleEndian(glb[at..]);
            var type = BinaryPrimitives.ReadUInt32LittleEndian(glb[(at + 4)..]);
            if (length > (uint)(total - at - 8)) throw new InvalidDataException("a GLB chunk runs past the end of the file");
            var chunk = glb.Slice(at + 8, (int)length);
            if (type == JsonChunk && root == null)
            {
                try
                {
                    root = JsonNode.Parse(chunk.ToArray()) as JsonObject;
                }
                catch (JsonException e)
                {
                    throw new InvalidDataException($"the GLB's JSON is invalid: {e.Message}", e);
                }
            }
            else if (type == BinChunk && bin.Length == 0) bin = chunk.ToArray();
            at += 8 + (int)length;
        }
        return (root ?? throw new InvalidDataException("the GLB has no JSON chunk"), bin);
    }

    /// <summary>Writes a GLB: header, JSON chunk (space-padded) and BIN chunk (zero-padded).</summary>
    internal static byte[] Write(JsonObject root, byte[] bin)
    {
        var json = Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        var jsonPadded = (json.Length + 3) & ~3;
        var binPadded = (bin.Length + 3) & ~3;
        var total = 12 + 8 + jsonPadded + (bin.Length > 0 ? 8 + binPadded : 0);
        var glb = new byte[total];
        var s = glb.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(s, Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..], 2);
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..], (uint)total);
        BinaryPrimitives.WriteUInt32LittleEndian(s[12..], (uint)jsonPadded);
        BinaryPrimitives.WriteUInt32LittleEndian(s[16..], JsonChunk);
        json.CopyTo(s[20..]);
        s.Slice(20 + json.Length, jsonPadded - json.Length).Fill((byte)' ');
        if (bin.Length > 0)
        {
            var chunk = s[(20 + jsonPadded)..];
            BinaryPrimitives.WriteUInt32LittleEndian(chunk, (uint)binPadded);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk[4..], BinChunk);
            bin.CopyTo(chunk[8..]);
        }
        return glb;
    }

    private static int AddView(JsonArray views, MemoryStream output, ReadOnlySpan<byte> data)
    {
        while (output.Length % 4 != 0) output.WriteByte(0);
        var offset = output.Length;
        output.Write(data);
        views.Add(new JsonObject { ["buffer"] = 0, ["byteOffset"] = offset, ["byteLength"] = data.Length });
        return views.Count - 1;
    }

    /// <summary>An accessor's bytes in buffer 0: its view's span, offset, stride, count and component type.</summary>
    private static bool TryView(JsonArray accessors, JsonArray views, byte[] bin, int index, out ReadOnlySpan<byte> data, out int stride,
        out int count, out int component, out string type, out string? problem)
    {
        data = default;
        stride = count = component = 0;
        type = "";
        if ((uint)index >= (uint)accessors.Count || accessors[index] is not JsonObject accessor)
        {
            problem = $"accessor {index} doesn't exist";
            return false;
        }
        if (accessor.ContainsKey("sparse"))
        {
            problem = $"accessor {index} is sparse";
            return false;
        }
        count = accessor["count"]?.GetValue<int>() ?? 0;
        component = accessor["componentType"]?.GetValue<int>() ?? 0;
        type = accessor["type"]?.GetValue<string>() ?? "";
        if (accessor["bufferView"] is not JsonValue viewIndex || (uint)viewIndex.GetValue<int>() >= (uint)views.Count || views[viewIndex.GetValue<int>()] is not JsonObject view)
        {
            problem = $"accessor {index} has no buffer view";
            return false;
        }
        if ((view["buffer"]?.GetValue<int>() ?? 0) != 0)
        {
            problem = $"accessor {index} isn't in the GLB's BIN chunk";
            return false;
        }
        var viewOffset = view["byteOffset"]?.GetValue<long>() ?? 0;
        var viewLength = view["byteLength"]?.GetValue<long>() ?? 0;
        var offset = accessor["byteOffset"]?.GetValue<long>() ?? 0;
        var size = component switch { 5120 or 5121 => 1, 5122 or 5123 => 2, _ => 4 } * type switch { "SCALAR" => 1, "VEC2" => 2, "VEC3" => 3, _ => 4 };
        if (view["byteStride"] is { } byteStride)
        {
            // glTF: 4..252 bytes; anything below one element would read elements over each other (or backwards).
            stride = byteStride.GetValue<int>();
            if (stride < 1 || stride < size)
            {
                problem = $"accessor {index}'s buffer view has an invalid byteStride ({stride})";
                return false;
            }
        }
        else stride = size;
        if (count < 0)
        {
            problem = $"accessor {index} has a negative count";
            return false;
        }
        if (count < 0 || viewOffset < 0 || viewLength < 0 || offset < 0 || viewOffset + viewLength > bin.Length
            || count > 0 && offset + (long)(count - 1) * stride + size > viewLength)
        {
            problem = $"accessor {index} runs past its buffer view";
            return false;
        }
        data = bin.AsSpan((int)(viewOffset + offset), (int)(viewLength - offset));
        problem = null;
        return true;
    }

    private static bool TryReadPositions(JsonArray accessors, JsonArray views, byte[] bin, int index, out float[] positions,
        out int vertexCount, out string? problem)
    {
        positions = [];
        vertexCount = 0;
        if (!TryView(accessors, views, bin, index, out var data, out var stride, out var count, out var component, out var type, out problem)) return false;
        if (component != 5126 || type != "VEC3" || count == 0)
        {
            problem = "its positions aren't float VEC3";
            return false;
        }
        positions = new float[count * 3];
        for (var v = 0; v < count; v++)
            for (var c = 0; c < 3; c++)
                positions[v * 3 + c] = BinaryPrimitives.ReadSingleLittleEndian(data[(v * stride + c * 4)..]);
        vertexCount = count;
        return true;
    }

    private static bool TryReadIndices(JsonArray accessors, JsonArray views, byte[] bin, JsonObject primitive, int vertexCount, out uint[] indices, out string? problem)
    {
        indices = [];
        problem = null;
        if (primitive["indices"] is not JsonValue indexAccessor)
        {
            // An unindexed list: the runtime draws vertices in order.
            if (vertexCount % 3 != 0)
            {
                problem = "an unindexed primitive whose vertex count isn't a multiple of 3";
                return false;
            }
            indices = new uint[vertexCount];
            for (var i = 0; i < vertexCount; i++) indices[i] = (uint)i;
            return true;
        }
        if (!TryView(accessors, views, bin, indexAccessor.GetValue<int>(), out var data, out var stride, out var count, out var component, out var type, out problem)) return false;
        if (type != "SCALAR" || component is not (5121 or 5123 or 5125) || count % 3 != 0)
        {
            problem = "its indices aren't an unsigned scalar triangle list";
            return false;
        }
        indices = new uint[count];
        for (var i = 0; i < count; i++)
        {
            var s = data[(i * stride)..];
            var value = component switch { 5121 => s[0], 5123 => BinaryPrimitives.ReadUInt16LittleEndian(s), _ => BinaryPrimitives.ReadUInt32LittleEndian(s) };
            if (value >= (uint)vertexCount)
            {
                problem = $"index {value} is past its {vertexCount} vertices";
                return false;
            }
            indices[i] = value;
        }
        return true;
    }
}

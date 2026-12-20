using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yeti.Import.Fbx;

/// <summary>
/// A minimal glTF 2.0 binary (GLB) writer: one buffer, one buffer view per accessor (4-byte aligned), JSON through
/// <see cref="JsonObject"/>. Enough for meshes, skins, animations and materials, which is all the FBX converter makes.
/// </summary>
internal sealed class GlbBuilder
{
    public const int Float = 5126, UnsignedShort = 5123, UnsignedInt = 5125;
    private const int ArrayBuffer = 34962, ElementArrayBuffer = 34963;

    private readonly ArrayBufferWriter<byte> _bin = new();
    private readonly JsonArray _views = [];
    private readonly JsonArray _accessors = [];

    public JsonArray Nodes { get; } = [];
    public JsonArray Meshes { get; } = [];
    public JsonArray Skins { get; } = [];
    public JsonArray Animations { get; } = [];
    public JsonArray Materials { get; } = [];
    public JsonArray Textures { get; } = [];
    public JsonArray Images { get; } = [];
    public JsonArray Samplers { get; } = [];
    public JsonArray SceneNodes { get; } = [];

    /// <summary>Appends bytes as a new buffer view; returns its index.</summary>
    public int AddView(ReadOnlySpan<byte> bytes, int? target = null)
    {
        Pad();
        var view = new JsonObject { ["buffer"] = 0, ["byteOffset"] = _bin.WrittenCount, ["byteLength"] = bytes.Length };
        if (target is { } t) view["target"] = t;
        _bin.Write(bytes);
        _views.Add(view);
        return _views.Count - 1;
    }

    /// <summary>Adds a float accessor (<paramref name="type"/> SCALAR, VEC2, VEC3, VEC4 or MAT4).</summary>
    public int AddFloats(ReadOnlySpan<float> data, string type, bool minMax = false, bool vertexData = true)
    {
        var components = Components(type);
        var count = data.Length / components;
        var view = AddView(MemoryMarshal.AsBytes(data), vertexData ? ArrayBuffer : null);
        var accessor = new JsonObject { ["bufferView"] = view, ["componentType"] = Float, ["count"] = count, ["type"] = type };
        if (minMax)
        {
            var min = new float[components];
            var max = new float[components];
            Array.Fill(min, float.MaxValue);
            Array.Fill(max, float.MinValue);
            for (var i = 0; i < count; i++)
                for (var c = 0; c < components; c++)
                {
                    var v = data[i * components + c];
                    if (v < min[c]) min[c] = v;
                    if (v > max[c]) max[c] = v;
                }
            accessor["min"] = ToArray(min);
            accessor["max"] = ToArray(max);
        }
        _accessors.Add(accessor);
        return _accessors.Count - 1;
    }

    /// <summary>Adds an unsigned short VEC4 accessor (JOINTS_0).</summary>
    public int AddJoints(ReadOnlySpan<ushort> data)
    {
        var view = AddView(MemoryMarshal.AsBytes(data), ArrayBuffer);
        _accessors.Add(new JsonObject { ["bufferView"] = view, ["componentType"] = UnsignedShort, ["count"] = data.Length / 4, ["type"] = "VEC4" });
        return _accessors.Count - 1;
    }

    /// <summary>Adds an index accessor: 16-bit when every index fits, else 32-bit.</summary>
    public int AddIndices(ReadOnlySpan<uint> indices, int vertexCount)
    {
        int view;
        int componentType;
        if (vertexCount <= ushort.MaxValue)
        {
            var shorts = new ushort[indices.Length];
            for (var i = 0; i < shorts.Length; i++) shorts[i] = (ushort)indices[i];
            view = AddView(MemoryMarshal.AsBytes(shorts.AsSpan()), ElementArrayBuffer);
            componentType = UnsignedShort;
        }
        else
        {
            view = AddView(MemoryMarshal.AsBytes(indices), ElementArrayBuffer);
            componentType = UnsignedInt;
        }
        _accessors.Add(new JsonObject { ["bufferView"] = view, ["componentType"] = componentType, ["count"] = indices.Length, ["type"] = "SCALAR" });
        return _accessors.Count - 1;
    }

    public static JsonArray ToArray(ReadOnlySpan<float> values)
    {
        var array = new JsonArray();
        foreach (var v in values) array.Add(v);
        return array;
    }

    private static int Components(string type) => type switch
    {
        "SCALAR" => 1,
        "VEC2" => 2,
        "VEC3" => 3,
        "VEC4" => 4,
        "MAT4" => 16,
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    /// <summary>Writes the GLB: header, JSON chunk (space-padded) and BIN chunk (zero-padded).</summary>
    public byte[] Build(string generator)
    {
        var root = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0", ["generator"] = generator },
            ["scene"] = 0,
            ["scenes"] = new JsonArray(new JsonObject { ["nodes"] = SceneNodes }),
        };
        void Put(string name, JsonArray array)
        {
            if (array.Count > 0) root[name] = array;
        }
        Put("nodes", Nodes);
        Put("meshes", Meshes);
        Put("skins", Skins);
        Put("animations", Animations);
        Put("materials", Materials);
        Put("textures", Textures);
        Put("images", Images);
        Put("samplers", Samplers);
        Put("accessors", _accessors);
        Put("bufferViews", _views);
        Pad();
        if (_bin.WrittenCount > 0) root["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = _bin.WrittenCount });

        var json = Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        var jsonPadded = (json.Length + 3) & ~3;
        var binLength = _bin.WrittenCount;
        var total = 12 + 8 + jsonPadded + (binLength > 0 ? 8 + binLength : 0);
        var glb = new byte[total];
        var s = glb.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(s, 0x46546C67);       // "glTF"
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..], 2);
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..], (uint)total);
        BinaryPrimitives.WriteUInt32LittleEndian(s[12..], (uint)jsonPadded);
        BinaryPrimitives.WriteUInt32LittleEndian(s[16..], 0x4E4F534A); // "JSON"
        json.CopyTo(s[20..]);
        s.Slice(20 + json.Length, jsonPadded - json.Length).Fill((byte)' ');
        if (binLength > 0)
        {
            var bin = s[(20 + jsonPadded)..];
            BinaryPrimitives.WriteUInt32LittleEndian(bin, (uint)binLength);
            BinaryPrimitives.WriteUInt32LittleEndian(bin[4..], 0x004E4942); // "BIN\0"
            _bin.WrittenSpan.CopyTo(bin[8..]);
        }
        return glb;
    }

    private void Pad()
    {
        var padding = (4 - _bin.WrittenCount % 4) % 4;
        if (padding > 0) _bin.Write(new byte[padding]);
    }
}

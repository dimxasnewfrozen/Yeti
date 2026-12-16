using System.Buffers.Binary;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti.Net;

/// <summary>
/// Writes replicated component fields on the server. Entity references become <see cref="NetId"/> values and asset
/// handles become indices into the server's string table.
/// </summary>
internal sealed class FieldWriter(ByteBuffer buffer, StringTable strings, AssetServer? assets)
{
    public readonly ByteBuffer Buffer = buffer;

    public void Write(bool v) => Buffer.Reserve(1)[0] = v ? (byte)1 : (byte)0;
    public void Write(byte v) => Buffer.Reserve(1)[0] = v;
    public void Write(sbyte v) => Buffer.Reserve(1)[0] = (byte)v;
    public void Write(short v) => BinaryPrimitives.WriteInt16LittleEndian(Buffer.Reserve(2), v);
    public void Write(ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(Buffer.Reserve(2), v);
    public void Write(char v) => BinaryPrimitives.WriteUInt16LittleEndian(Buffer.Reserve(2), v);
    public void Write(int v) => BinaryPrimitives.WriteInt32LittleEndian(Buffer.Reserve(4), v);
    public void Write(uint v) => BinaryPrimitives.WriteUInt32LittleEndian(Buffer.Reserve(4), v);
    public void Write(long v) => BinaryPrimitives.WriteInt64LittleEndian(Buffer.Reserve(8), v);
    public void Write(ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(Buffer.Reserve(8), v);
    public void Write(float v) => BinaryPrimitives.WriteSingleLittleEndian(Buffer.Reserve(4), v);
    public void Write(double v) => BinaryPrimitives.WriteDoubleLittleEndian(Buffer.Reserve(8), v);

    public void Write(decimal v)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(v, bits);
        foreach (var b in bits) Write(b);
    }

    public void Write(string? v) => new NetWriter(Buffer).Write(v);

    public void WriteRaw<T>(T v) where T : unmanaged => MemoryMarshal.Write(Buffer.Reserve(Unsafe.SizeOf<T>()), in v);

    public void WriteEntity(Entity e)
    {
        uint id = 0;
        if (e.IsAlive && e.HasTag<Replicated>() && e.TryGet<NetId>(out var netId)) id = netId.Value;
        Varint.Write(Buffer, id);
    }

    public void WriteAsset(int assetId)
    {
        var path = assetId == 0 ? null : assets?.GetPath(assetId);
        Varint.Write(Buffer, path == null ? 0u : (uint)strings.GetOrAdd(path) + 1);
    }
}

/// <summary>
/// Reads replicated component fields on the client. Entity references resolve to mirror entities and asset paths
/// load through the client's <see cref="AssetServer"/>. Anything not resolvable yet sets <see cref="Unresolved"/>
/// so the component is applied again with the next snapshot.
/// </summary>
internal sealed class FieldReader(Func<uint, Entity> resolveEntity, Func<uint, Type, int> resolveAsset)
{
    private byte[] _data = [];
    private int _pos;
    private int _end;

    public bool Unresolved;

    public void Reset(byte[] data, int start, int length)
    {
        _data = data;
        _pos = start;
        _end = start + length;
    }

    public bool AtEnd => _pos == _end;

    private ReadOnlySpan<byte> Take(int n)
    {
        if (n > _end - _pos) throw new InvalidDataException("Replicated component ended early.");
        var s = new ReadOnlySpan<byte>(_data, _pos, n);
        _pos += n;
        return s;
    }

    public bool ReadBool() => Take(1)[0] != 0;
    public byte ReadByte() => Take(1)[0];
    public sbyte ReadSByte() => (sbyte)Take(1)[0];
    public short ReadInt16() => BinaryPrimitives.ReadInt16LittleEndian(Take(2));
    public ushort ReadUInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    public char ReadChar() => (char)BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    public int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
    public uint ReadUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    public long ReadInt64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
    public ulong ReadUInt64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
    public float ReadSingle() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));
    public double ReadDouble() => BinaryPrimitives.ReadDoubleLittleEndian(Take(8));

    public decimal ReadDecimal()
    {
        Span<int> bits = stackalloc int[4];
        for (var i = 0; i < 4; i++) bits[i] = ReadInt32();
        return new decimal(bits);
    }

    public string ReadString()
    {
        var length = ReadUInt16();
        return length == 0 ? string.Empty : Encoding.UTF8.GetString(Take(length));
    }

    public T ReadRaw<T>() where T : unmanaged => MemoryMarshal.Read<T>(Take(Unsafe.SizeOf<T>()));

    public uint ReadVarUInt()
    {
        var value = Varint.Read(_data, ref _pos, _end);
        return (uint)value;
    }

    public Entity ReadEntity()
    {
        var id = ReadVarUInt();
        if (id == 0) return default;
        var e = resolveEntity(id);
        if (!e.IsAlive) Unresolved = true;
        return e;
    }

    public int ReadAsset(Type assetType)
    {
        var index = ReadVarUInt();
        if (index == 0) return 0;
        var id = resolveAsset(index - 1, assetType);
        if (id < 0)
        {
            Unresolved = true;
            return 0;
        }
        return id;
    }
}

/// <summary>Unsigned LEB128 varints.</summary>
internal static class Varint
{
    public static void Write(ByteBuffer buffer, ulong value)
    {
        while (value >= 0x80)
        {
            buffer.Reserve(1)[0] = (byte)(value | 0x80);
            value >>= 7;
        }
        buffer.Reserve(1)[0] = (byte)value;
    }

    public static ulong Read(byte[] data, ref int pos, int end)
    {
        ulong value = 0;
        var shift = 0;
        while (true)
        {
            if (pos >= end || shift > 63) throw new InvalidDataException("Bad varint.");
            var b = data[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) return value;
            shift += 7;
        }
    }
}

/// <summary>Asset paths used by replicated components, numbered in first-use order by the server.</summary>
internal sealed class StringTable
{
    private readonly Dictionary<string, int> _indices = new(StringComparer.Ordinal);
    public readonly List<string> Strings = new();

    public int GetOrAdd(string s)
    {
        if (_indices.TryGetValue(s, out var i)) return i;
        i = Strings.Count;
        Strings.Add(s);
        _indices.Add(s, i);
        return i;
    }
}

internal delegate void WriteFn<T>(ref T value, FieldWriter writer);

internal delegate void ReadFn<T>(ref T target, FieldReader reader);

/// <summary>
/// Compiles a binary writer and reader for a replicated component from Core's scene field metadata
/// (<see cref="SceneSchema.GetStruct"/>): the same fields scenes save, in declaration order, without boxing.
/// </summary>
internal static class ComponentCodec<T> where T : struct
{
    public static readonly StructMeta Meta = SceneSchema.GetStruct(typeof(T));
    public static readonly WriteFn<T> Write = BuildWriter();
    public static readonly ReadFn<T> Read = BuildReader();

    /// <summary>Field names and kinds, folded into the handshake hash so layout differences are rejected.</summary>
    public static string Signature
    {
        get
        {
            var sb = new StringBuilder(typeof(T).FullName);
            AppendSignature(sb, Meta);
            return sb.ToString();
        }
    }

    private static void AppendSignature(StringBuilder sb, StructMeta meta)
    {
        sb.Append('{');
        foreach (var f in meta.Fields)
        {
            sb.Append(f.Name).Append(':').Append(f.Value.Kind);
            if (f.Value.Struct is { } s) AppendSignature(sb, s);
            if (f.Value.Inner is { } inner) sb.Append('<').Append(inner.Kind).Append('>');
            sb.Append(';');
        }
        sb.Append('}');
    }

    private static WriteFn<T> BuildWriter()
    {
        var value = Expression.Parameter(typeof(T).MakeByRefType(), "value");
        var writer = Expression.Parameter(typeof(FieldWriter), "w");
        var body = new List<Expression>();
        foreach (var f in Meta.Fields)
            body.Add(WriteValue(f.Value, Expression.Field(value, f.Field), writer));
        body.Add(Expression.Empty());
        return Expression.Lambda<WriteFn<T>>(Expression.Block(body), value, writer).Compile();
    }

    private static ReadFn<T> BuildReader()
    {
        var target = Expression.Parameter(typeof(T).MakeByRefType(), "target");
        var reader = Expression.Parameter(typeof(FieldReader), "r");
        var body = new List<Expression>();
        foreach (var f in Meta.Fields)
            body.Add(Expression.Assign(Expression.Field(target, f.Field), ReadValue(f.Value, reader)));
        body.Add(Expression.Empty());
        return Expression.Lambda<ReadFn<T>>(Expression.Block(body), target, reader).Compile();
    }

    private static Expression WriteValue(ValueMeta meta, Expression value, ParameterExpression w)
    {
        switch (meta.Kind)
        {
            case ValueKind.Enum:
            {
                var underlying = Enum.GetUnderlyingType(meta.Type);
                return Call(w, "Write", Expression.Convert(value, underlying));
            }
            case ValueKind.Vector2 or ValueKind.Vector3 or ValueKind.Vector4 or ValueKind.Quaternion or ValueKind.Color:
                return Expression.Call(w, typeof(FieldWriter).GetMethod(nameof(FieldWriter.WriteRaw))!.MakeGenericMethod(meta.Type), value);
            case ValueKind.Entity:
                return Expression.Call(w, typeof(FieldWriter).GetMethod(nameof(FieldWriter.WriteEntity))!, value);
            case ValueKind.AssetHandle:
            {
                var id = Expression.Call(typeof(ComponentCodec<T>).GetMethod(nameof(HandleId), BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(meta.Type), value);
                return Expression.Call(w, typeof(FieldWriter).GetMethod(nameof(FieldWriter.WriteAsset))!, id);
            }
            case ValueKind.Struct:
            {
                var block = new List<Expression>();
                foreach (var f in meta.Struct!.Fields)
                    block.Add(WriteValue(f.Value, Expression.Field(value, f.Field), w));
                block.Add(Expression.Empty());
                return Expression.Block(block);
            }
            case ValueKind.Nullable:
            {
                var has = Expression.Property(value, "HasValue");
                return Expression.Block(
                    Call(w, "Write", has),
                    Expression.IfThen(has, WriteValue(meta.Inner!, Expression.Property(value, "Value"), w)));
            }
            default: // primitives, decimal, char, string
                return Call(w, "Write", value);
        }
    }

    private static Expression ReadValue(ValueMeta meta, ParameterExpression r)
    {
        switch (meta.Kind)
        {
            case ValueKind.Bool: return Expression.Call(r, nameof(FieldReader.ReadBool), null);
            case ValueKind.Byte: return Expression.Call(r, nameof(FieldReader.ReadByte), null);
            case ValueKind.SByte: return Expression.Call(r, nameof(FieldReader.ReadSByte), null);
            case ValueKind.Int16: return Expression.Call(r, nameof(FieldReader.ReadInt16), null);
            case ValueKind.UInt16: return Expression.Call(r, nameof(FieldReader.ReadUInt16), null);
            case ValueKind.Int32: return Expression.Call(r, nameof(FieldReader.ReadInt32), null);
            case ValueKind.UInt32: return Expression.Call(r, nameof(FieldReader.ReadUInt32), null);
            case ValueKind.Int64: return Expression.Call(r, nameof(FieldReader.ReadInt64), null);
            case ValueKind.UInt64: return Expression.Call(r, nameof(FieldReader.ReadUInt64), null);
            case ValueKind.Single: return Expression.Call(r, nameof(FieldReader.ReadSingle), null);
            case ValueKind.Double: return Expression.Call(r, nameof(FieldReader.ReadDouble), null);
            case ValueKind.Decimal: return Expression.Call(r, nameof(FieldReader.ReadDecimal), null);
            case ValueKind.Char: return Expression.Call(r, nameof(FieldReader.ReadChar), null);
            case ValueKind.String: return Expression.Call(r, nameof(FieldReader.ReadString), null);
            case ValueKind.Enum:
            {
                var underlying = Enum.GetUnderlyingType(meta.Type);
                var read = ReadValue(new ValueMeta(KindOf(underlying), underlying), r);
                return Expression.Convert(read, meta.Type);
            }
            case ValueKind.Vector2 or ValueKind.Vector3 or ValueKind.Vector4 or ValueKind.Quaternion or ValueKind.Color:
                return Expression.Call(r, typeof(FieldReader).GetMethod(nameof(FieldReader.ReadRaw))!.MakeGenericMethod(meta.Type));
            case ValueKind.Entity:
                return Expression.Call(r, typeof(FieldReader).GetMethod(nameof(FieldReader.ReadEntity))!);
            case ValueKind.AssetHandle:
            {
                var id = Expression.Call(r, typeof(FieldReader).GetMethod(nameof(FieldReader.ReadAsset))!,
                    Expression.Constant(meta.Handle!.AssetType, typeof(Type)));
                return Expression.Call(typeof(ComponentCodec<T>).GetMethod(nameof(HandleFrom), BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(meta.Type), id);
            }
            case ValueKind.Struct:
            {
                var tmp = Expression.Variable(meta.Type, "s");
                var block = new List<Expression> { Expression.Assign(tmp, Expression.Default(meta.Type)) };
                foreach (var f in meta.Struct!.Fields)
                    block.Add(Expression.Assign(Expression.Field(tmp, f.Field), ReadValue(f.Value, r)));
                block.Add(tmp);
                return Expression.Block(meta.Type, [tmp], block);
            }
            case ValueKind.Nullable:
            {
                var inner = ReadValue(meta.Inner!, r);
                return Expression.Condition(
                    Expression.Call(r, nameof(FieldReader.ReadBool), null),
                    Expression.Convert(inner, meta.Type),
                    Expression.Default(meta.Type));
            }
            default:
                throw new NotSupportedException(meta.Kind.ToString());
        }
    }

    private static ValueKind KindOf(Type primitive) => Type.GetTypeCode(primitive) switch
    {
        TypeCode.Byte => ValueKind.Byte,
        TypeCode.SByte => ValueKind.SByte,
        TypeCode.Int16 => ValueKind.Int16,
        TypeCode.UInt16 => ValueKind.UInt16,
        TypeCode.Int32 => ValueKind.Int32,
        TypeCode.UInt32 => ValueKind.UInt32,
        TypeCode.Int64 => ValueKind.Int64,
        TypeCode.UInt64 => ValueKind.UInt64,
        _ => throw new NotSupportedException(primitive.Name),
    };

    private static Expression Call(ParameterExpression w, string name, Expression arg) =>
        Expression.Call(w, typeof(FieldWriter).GetMethod(name, [arg.Type])
            ?? throw new NotSupportedException($"No FieldWriter.{name}({arg.Type.Name})"), arg);

    private static int HandleId<TH>(TH handle) where TH : struct, IAssetHandle<TH> => handle.AssetId;

    private static TH HandleFrom<TH>(int id) where TH : struct, IAssetHandle<TH> => TH.FromAssetId(id);
}

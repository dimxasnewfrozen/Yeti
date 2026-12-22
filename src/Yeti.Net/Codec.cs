using System.Buffers.Binary;
using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Yeti.Assets;
using Yeti.Scenes;
using Yeti.Transforms;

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

    // Quantized values (NetPrecision): fixed-point integers as zigzag varints, angles and quaternions bit-packed.
    public void WriteQ(float v, float step) => Varint.WriteZigZag(Buffer, Quantize.ToFixed(v, step));
    public void WriteQ(double v, double step) => Varint.WriteZigZag(Buffer, Quantize.ToFixed(v, step));

    public void WriteQ(Vector2 v, float step)
    {
        WriteQ(v.X, step);
        WriteQ(v.Y, step);
    }

    public void WriteQ(Vector3 v, float step)
    {
        WriteQ(v.X, step);
        WriteQ(v.Y, step);
        WriteQ(v.Z, step);
    }

    public void WriteQ(Vector4 v, float step)
    {
        WriteQ(v.X, step);
        WriteQ(v.Y, step);
        WriteQ(v.Z, step);
        WriteQ(v.W, step);
    }

    public void WriteAngle(float radians, int bits) => Quantize.WriteBits(Buffer, Quantize.AngleToBits(radians, bits), Quantize.AngleBytes(bits));

    public void WriteQuat(Quaternion q, int bits) => Quantize.WriteBits(Buffer, Quantize.PackQuaternion(q, bits), Quantize.QuaternionBytes(bits));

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

    /// <summary>Takes every byte left (a custom codec reads them with a <see cref="NetReader"/>).</summary>
    public ReadOnlySpan<byte> TakeRest() => Take(_end - _pos);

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

    private long ReadZigZag() => Varint.UnZigZag(Varint.Read(_data, ref _pos, _end));

    public float ReadQSingle(float step) => Quantize.FromFixed(ReadZigZag(), step);
    public double ReadQDouble(double step) => ReadZigZag() * step;
    public Vector2 ReadQVector2(float step) => new(ReadQSingle(step), ReadQSingle(step));
    public Vector3 ReadQVector3(float step) => new(ReadQSingle(step), ReadQSingle(step), ReadQSingle(step));
    public Vector4 ReadQVector4(float step) => new(ReadQSingle(step), ReadQSingle(step), ReadQSingle(step), ReadQSingle(step));

    public float ReadAngle(int bits) => Quantize.BitsToAngle(Quantize.ReadBits(Take(Quantize.AngleBytes(bits))), bits);

    public Quaternion ReadQuat(int bits) => Quantize.UnpackQuaternion(Quantize.ReadBits(Take(Quantize.QuaternionBytes(bits))), bits);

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

/// <summary>Unsigned LEB128 varints, and zigzag for signed values.</summary>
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

    public static void WriteZigZag(ByteBuffer buffer, long value) => Write(buffer, (ulong)((value << 1) ^ (value >> 63)));

    public static long UnZigZag(ulong value) => (long)(value >> 1) ^ -(long)(value & 1);

    public static ulong Read(byte[] data, ref int pos, int end) => Read(new ReadOnlySpan<byte>(data, 0, end), ref pos);

    public static ulong Read(ReadOnlySpan<byte> data, ref int pos)
    {
        ulong value = 0;
        var shift = 0;
        while (true)
        {
            if (pos >= data.Length || shift > 63) throw new InvalidDataException("Bad varint.");
            var b = data[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) return value;
            shift += 7;
        }
    }
}

/// <summary>Fixed-point, angle and smallest-three quaternion quantization (<see cref="NetPrecision"/>).</summary>
internal static class Quantize
{
    /// <summary>Fixed-point values are clamped to ±2^52 so deltas between two of them never overflow.</summary>
    private const double Limit = 4503599627370496d;

    public static long ToFixed(double v, double step)
    {
        var d = Math.Round(v / step);
        if (double.IsNaN(d)) return 0;
        return (long)Math.Clamp(d, -Limit, Limit);
    }

    public static float FromFixed(long q, float step) => (float)(q * (double)step);

    public static int AngleBytes(int bits) => (bits + 7) >> 3;

    public static int QuaternionBytes(int bits) => (2 + 3 * bits + 7) >> 3;

    public static ulong AngleToBits(float radians, int bits)
    {
        var full = 1L << bits;
        var turns = radians / (2 * Math.PI);
        if (!double.IsFinite(turns)) return 0;
        turns -= Math.Floor(turns); // 0..1
        return (ulong)((long)Math.Round(turns * full) & (full - 1));
    }

    /// <summary>The angle in [−π, π).</summary>
    public static float BitsToAngle(ulong k, int bits)
    {
        var full = 1L << bits;
        var v = (long)(k & (ulong)(full - 1));
        if (v >= full / 2) v -= full;
        return (float)(v * (2 * Math.PI) / full);
    }

    private const float InvSqrt2 = 0.70710678f;

    /// <summary>Smallest three: the index of the largest component (2 bits), then the other three, each in ±1/√2.</summary>
    public static ulong PackQuaternion(Quaternion q, int bits)
    {
        var lengthSq = q.LengthSquared();
        q = lengthSq > 1e-12f && float.IsFinite(lengthSq) ? Quaternion.Normalize(q) : Quaternion.Identity;
        Span<float> c = [q.X, q.Y, q.Z, q.W];
        var largest = 0;
        for (var i = 1; i < 4; i++)
            if (MathF.Abs(c[i]) > MathF.Abs(c[largest])) largest = i;
        var sign = c[largest] < 0 ? -1f : 1f;
        var max = (1UL << bits) - 1;
        var packed = (ulong)largest;
        var shift = 2;
        for (var i = 0; i < 4; i++)
        {
            if (i == largest) continue;
            var unit = (c[i] * sign / InvSqrt2 + 1) * 0.5f; // 0..1
            var k = (ulong)Math.Clamp(MathF.Round(unit * max), 0, max);
            packed |= k << shift;
            shift += bits;
        }
        return packed;
    }

    public static Quaternion UnpackQuaternion(ulong packed, int bits)
    {
        var largest = (int)(packed & 3);
        var max = (1UL << bits) - 1;
        Span<float> c = stackalloc float[4];
        var shift = 2;
        var sum = 0f;
        for (var i = 0; i < 4; i++)
        {
            if (i == largest) continue;
            var k = (packed >> shift) & max;
            shift += bits;
            var v = ((float)k / max * 2 - 1) * InvSqrt2;
            c[i] = v;
            sum += v * v;
        }
        c[largest] = MathF.Sqrt(MathF.Max(0, 1 - sum));
        return new Quaternion(c[0], c[1], c[2], c[3]);
    }

    public static void WriteBits(ByteBuffer buffer, ulong value, int bytes)
    {
        var span = buffer.Reserve(bytes);
        for (var i = 0; i < bytes; i++) span[i] = (byte)(value >> (8 * i));
    }

    public static ulong ReadBits(ReadOnlySpan<byte> bytes)
    {
        ulong v = 0;
        for (var i = 0; i < bytes.Length; i++) v |= (ulong)bytes[i] << (8 * i);
        return v;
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

/// <summary>
/// How one encoded value of a replicated component is laid out, so a changed component can be sent as a per-field
/// delta against the client's baseline (<see cref="AtomDelta"/>). A component's encoding is the concatenation of its
/// atoms; every atom is self-delimiting.
/// </summary>
internal enum AtomKind : byte
{
    /// <summary><c>Size</c> raw bytes. Sent whole when changed.</summary>
    Fixed,
    /// <summary>An unsigned varint (entity and asset references). Sent whole when changed.</summary>
    Varint,
    /// <summary>A quantized fixed-point value as a zigzag varint. Sent as the difference from the baseline.</summary>
    ZigZag,
    /// <summary>A <c>ushort</c> length and UTF-8. Sent whole when changed.</summary>
    String,
    /// <summary>An angle in <c>Bits</c> bits (<c>Size</c> bytes). Sent as the wrapped difference from the baseline.</summary>
    Angle,
}

/// <summary>One field's encoding, enough to skip over it without knowing its type.</summary>
internal readonly record struct Atom(AtomKind Kind, int Size = 0, int Bits = 0)
{
    /// <summary>The byte length of this atom's encoding starting at <paramref name="pos"/>.</summary>
    public int Length(ReadOnlySpan<byte> data, int pos)
    {
        int n;
        switch (Kind)
        {
            case AtomKind.Varint or AtomKind.ZigZag:
                n = 0;
                while (true)
                {
                    if (pos + n >= data.Length || n >= 10) throw new InvalidDataException("Bad varint in a replicated component.");
                    if (data[pos + n++] < 0x80) break;
                }
                return n;
            case AtomKind.String:
                if (data.Length - pos < 2) throw new InvalidDataException("Replicated component ended early.");
                n = 2 + BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2));
                break;
            default:
                n = Size;
                break;
        }
        if (n > data.Length - pos) throw new InvalidDataException("Replicated component ended early.");
        return n;
    }
}

/// <summary>
/// Per-field deltas of a component against its baseline encoding: a varint mask of the atoms that changed, then for
/// each changed atom its new bytes, or for quantized numbers and angles just the (zigzag) difference. Both sides
/// rebuild the exact canonical encoding, so the snapshot history stays byte-identical to the server's.
/// </summary>
internal static class AtomDelta
{
    /// <summary>Writes the delta from <paramref name="before"/> to <paramref name="now"/>, both canonical encodings of the same component type.</summary>
    public static void Write(Atom[] atoms, ReadOnlySpan<byte> before, ReadOnlySpan<byte> now, ByteBuffer output)
    {
        ulong mask = 0;
        int pb = 0, pn = 0;
        for (var i = 0; i < atoms.Length; i++)
        {
            var lb = atoms[i].Length(before, pb);
            var ln = atoms[i].Length(now, pn);
            if (!before.Slice(pb, lb).SequenceEqual(now.Slice(pn, ln))) mask |= 1UL << i;
            pb += lb;
            pn += ln;
        }
        Varint.Write(output, mask);
        pb = pn = 0;
        for (var i = 0; i < atoms.Length; i++)
        {
            ref readonly var a = ref atoms[i];
            var lb = a.Length(before, pb);
            var ln = a.Length(now, pn);
            if ((mask & (1UL << i)) != 0)
            {
                switch (a.Kind)
                {
                    case AtomKind.ZigZag:
                    {
                        int x = pn, y = pb;
                        var diff = Varint.UnZigZag(Varint.Read(now, ref x)) - Varint.UnZigZag(Varint.Read(before, ref y));
                        Varint.WriteZigZag(output, diff);
                        break;
                    }
                    case AtomKind.Angle:
                    {
                        var full = 1L << a.Bits;
                        var diff = (long)(Quantize.ReadBits(now.Slice(pn, ln)) - Quantize.ReadBits(before.Slice(pb, lb))) & (full - 1);
                        if (diff >= full / 2) diff -= full; // the short way round the circle
                        Varint.WriteZigZag(output, diff);
                        break;
                    }
                    default:
                        now.Slice(pn, ln).CopyTo(output.Reserve(ln));
                        break;
                }
            }
            pb += lb;
            pn += ln;
        }
    }

    /// <summary>Rebuilds the new encoding from <paramref name="before"/> and a delta. The delta comes off the wire: a malformed one throws <see cref="InvalidDataException"/>.</summary>
    public static void Apply(Atom[] atoms, ReadOnlySpan<byte> before, ReadOnlySpan<byte> delta, ByteBuffer output)
    {
        var pd = 0;
        var mask = Varint.Read(delta, ref pd);
        if (atoms.Length < 64 && mask >> atoms.Length != 0) throw new InvalidDataException("Component delta names fields that don't exist.");
        var pb = 0;
        for (var i = 0; i < atoms.Length; i++)
        {
            ref readonly var a = ref atoms[i];
            var lb = a.Length(before, pb);
            if ((mask & (1UL << i)) == 0)
            {
                before.Slice(pb, lb).CopyTo(output.Reserve(lb));
            }
            else
            {
                switch (a.Kind)
                {
                    case AtomKind.ZigZag:
                    {
                        var y = pb;
                        var value = Varint.UnZigZag(Varint.Read(before, ref y)) + Varint.UnZigZag(Varint.Read(delta, ref pd));
                        Varint.WriteZigZag(output, value);
                        break;
                    }
                    case AtomKind.Angle:
                    {
                        var full = 1L << a.Bits;
                        var value = ((long)Quantize.ReadBits(before.Slice(pb, lb)) + Varint.UnZigZag(Varint.Read(delta, ref pd))) & (full - 1);
                        Quantize.WriteBits(output, (ulong)value, a.Size);
                        break;
                    }
                    default:
                    {
                        var ld = a.Length(delta, pd);
                        delta.Slice(pd, ld).CopyTo(output.Reserve(ld));
                        pd += ld;
                        break;
                    }
                }
            }
            pb += lb;
        }
        if (pd != delta.Length) throw new InvalidDataException("Component delta has trailing bytes.");
    }
}

/// <summary>Writes a component's networked fields.</summary>
internal delegate void WriteFn<T>(ref T value, FieldWriter writer);

/// <summary>Reads a component's networked fields into an existing value.</summary>
internal delegate void ReadFn<T>(ref T target, FieldReader reader);

/// <summary>Whether two values agree within a tolerance (prediction checks); quantized fields add their step.</summary>
internal delegate bool NearFn<T>(ref T a, ref T b, float tolerance);

/// <summary>
/// A compiled binary writer, reader and comparer for a replicated component at one <see cref="NetPrecision"/>, built
/// from Core's scene field metadata (<see cref="SceneSchema.GetStruct"/>): the same fields scenes save, in
/// declaration order, without boxing. Cached per type and precision.
/// </summary>
internal sealed class ComponentCodec<T> where T : struct
{
    private static readonly StructMeta Meta = SceneSchema.GetStruct(typeof(T));
    private static readonly Dictionary<string, ComponentCodec<T>> Cache = new(StringComparer.Ordinal);

    public readonly WriteFn<T> Write;
    public readonly ReadFn<T> Read;
    public readonly NearFn<T> Near;

    /// <summary>The field layout for per-field deltas; null when the encoding isn't flat (nullables) or has over 64 fields.</summary>
    public readonly Atom[]? Atoms;

    /// <summary>Field names, kinds and precision, folded into the handshake hash so layout differences are rejected.</summary>
    public readonly string Signature;

    public static ComponentCodec<T> For(NetPrecision precision)
    {
        var key = precision.CacheKey;
        lock (Cache)
        {
            if (!Cache.TryGetValue(key, out var codec))
                Cache.Add(key, codec = new ComponentCodec<T>(precision));
            return codec;
        }
    }

    /// <summary>
    /// What a field's floats become: exact, fixed-point at a step, an angle in bits, or a smallest-three quaternion;
    /// plus its prediction tolerance (NaN: the client's <see cref="NetClientConfig.PredictionTolerance"/>).
    /// </summary>
    private readonly record struct Quant(float Step, int AngleBits, int QuatBits, float Tolerance = float.NaN);

    private ComponentCodec(NetPrecision precision)
    {
        var key = precision.Key; // the wire precision only: tolerances are the client's business, not the handshake's
        if (precision.Fields != null)
            foreach (var name in precision.Fields.Keys)
                if (!Meta.ByName.ContainsKey(name))
                    throw new ArgumentException($"NetPrecision.Fields names '{name}', which isn't a replicated field of {typeof(T).Name}.", nameof(precision));
        var atoms = new List<Atom>();
        var flat = true;

        var value = Expression.Parameter(typeof(T).MakeByRefType(), "value");
        var writer = Expression.Parameter(typeof(FieldWriter), "w");
        var writes = new List<Expression>();
        var target = Expression.Parameter(typeof(T).MakeByRefType(), "target");
        var reader = Expression.Parameter(typeof(FieldReader), "r");
        var reads = new List<Expression>();
        var a = Expression.Parameter(typeof(T).MakeByRefType(), "a");
        var b = Expression.Parameter(typeof(T).MakeByRefType(), "b");
        var tol = Expression.Parameter(typeof(float), "tol");
        Expression near = Expression.Constant(true);

        foreach (var f in Meta.Fields)
        {
            var q = QuantFor(f, precision);
            writes.Add(WriteValue(f.Value, q, Expression.Field(value, f.Field), writer, atoms, ref flat));
            reads.Add(Expression.Assign(Expression.Field(target, f.Field), ReadValue(f.Value, q, reader)));
            near = Expression.AndAlso(near, NearValue(f.Value, q, Expression.Field(a, f.Field), Expression.Field(b, f.Field), tol));
        }
        writes.Add(Expression.Empty());
        reads.Add(Expression.Empty());
        Write = Expression.Lambda<WriteFn<T>>(Expression.Block(writes), value, writer).Compile();
        Read = Expression.Lambda<ReadFn<T>>(Expression.Block(reads), target, reader).Compile();
        Near = Expression.Lambda<NearFn<T>>(near, a, b, tol).Compile();
        Atoms = flat && atoms.Count <= 64 ? atoms.ToArray() : null;

        var sb = new StringBuilder(typeof(T).FullName);
        AppendSignature(sb, Meta);
        if (key != NetPrecision.Exact.Key) sb.Append('@').Append(key);
        Signature = sb.ToString();
    }

    /// <summary>
    /// The precision of a top-level field. <c>Transform2D</c>/<c>Transform3D</c> get their dedicated settings
    /// (<see cref="NetPrecision.AngleBits"/> for the 2D rotation, <see cref="NetPrecision.ScaleStep"/> for scales);
    /// other components use <see cref="NetPrecision.Step"/> for every float and <see cref="NetPrecision.QuaternionBits"/>
    /// for quaternions.
    /// </summary>
    private static Quant QuantFor(FieldMeta f, NetPrecision p)
    {
        var tolerance = p.Tolerance ?? float.NaN;
        if (p.Fields != null && p.Fields.TryGetValue(f.Name, out var own))
            return new Quant(own.Step, own.AngleBits, own.QuaternionBits, own.Tolerance ?? tolerance);
        var scaleStep = p.ScaleStep > 0 ? p.ScaleStep : p.Step;
        if (typeof(T) == typeof(Transform2D) || typeof(T) == typeof(Transform3D))
        {
            return f.Field.Name switch
            {
                nameof(Transform2D.Rotation) => new Quant(p.Step, p.AngleBits, p.QuaternionBits, tolerance),
                nameof(Transform2D.Scale) => new Quant(scaleStep, 0, 0, tolerance),
                _ => new Quant(p.Step, 0, 0, tolerance),
            };
        }
        return new Quant(p.Step, 0, p.QuaternionBits, tolerance);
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

    private static MethodInfo WriterMethod(string name, params Type[] args) =>
        typeof(FieldWriter).GetMethod(name, args) ?? throw new NotSupportedException($"No FieldWriter.{name}");

    // The code that writes one value, and the atoms (separately comparable pieces) its bytes consist of. An optional value
    // clears flat: its length depends on the data, so the component has no fixed atom list and is never sent as a delta.
    // ReadValue must consume exactly these bytes, case for case.
    private static Expression WriteValue(ValueMeta meta, Quant q, Expression value, ParameterExpression w, List<Atom> atoms, ref bool flat)
    {
        switch (meta.Kind)
        {
            case ValueKind.Single when q.AngleBits > 0:
                atoms.Add(new Atom(AtomKind.Angle, Quantize.AngleBytes(q.AngleBits), q.AngleBits));
                return Expression.Call(w, WriterMethod(nameof(FieldWriter.WriteAngle), typeof(float), typeof(int)), value, Expression.Constant(q.AngleBits));
            case ValueKind.Single when q.Step > 0:
                atoms.Add(new Atom(AtomKind.ZigZag));
                return Expression.Call(w, WriterMethod(nameof(FieldWriter.WriteQ), typeof(float), typeof(float)), value, Expression.Constant(q.Step));
            case ValueKind.Double when q.Step > 0:
                atoms.Add(new Atom(AtomKind.ZigZag));
                return Expression.Call(w, WriterMethod(nameof(FieldWriter.WriteQ), typeof(double), typeof(double)), value, Expression.Constant((double)q.Step));
            case ValueKind.Vector2 or ValueKind.Vector3 or ValueKind.Vector4 when q.Step > 0:
            {
                var n = meta.Kind == ValueKind.Vector2 ? 2 : meta.Kind == ValueKind.Vector3 ? 3 : 4;
                for (var i = 0; i < n; i++) atoms.Add(new Atom(AtomKind.ZigZag));
                return Expression.Call(w, WriterMethod(nameof(FieldWriter.WriteQ), meta.Type, typeof(float)), value, Expression.Constant(q.Step));
            }
            case ValueKind.Quaternion when q.QuatBits > 0:
                atoms.Add(new Atom(AtomKind.Fixed, Quantize.QuaternionBytes(q.QuatBits)));
                return Expression.Call(w, WriterMethod(nameof(FieldWriter.WriteQuat), typeof(Quaternion), typeof(int)), value, Expression.Constant(q.QuatBits));
            case ValueKind.Enum:
            {
                var underlying = Enum.GetUnderlyingType(meta.Type);
                atoms.Add(new Atom(AtomKind.Fixed, SizeOf(underlying)));
                return Call(w, "Write", Expression.Convert(value, underlying));
            }
            case ValueKind.Vector2 or ValueKind.Vector3 or ValueKind.Vector4 or ValueKind.Quaternion or ValueKind.Color:
                atoms.Add(new Atom(AtomKind.Fixed, SizeOf(meta.Type)));
                return Expression.Call(w, typeof(FieldWriter).GetMethod(nameof(FieldWriter.WriteRaw))!.MakeGenericMethod(meta.Type), value);
            case ValueKind.Entity:
                atoms.Add(new Atom(AtomKind.Varint));
                return Expression.Call(w, typeof(FieldWriter).GetMethod(nameof(FieldWriter.WriteEntity))!, value);
            case ValueKind.AssetHandle:
            {
                atoms.Add(new Atom(AtomKind.Varint));
                var id = Expression.Call(typeof(ComponentCodec<T>).GetMethod(nameof(HandleId), BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(meta.Type), value);
                return Expression.Call(w, typeof(FieldWriter).GetMethod(nameof(FieldWriter.WriteAsset))!, id);
            }
            case ValueKind.Struct:
            {
                var inner = q with { AngleBits = 0 };
                var block = new List<Expression>();
                foreach (var f in meta.Struct!.Fields)
                    block.Add(WriteValue(f.Value, inner, Expression.Field(value, f.Field), w, atoms, ref flat));
                block.Add(Expression.Empty());
                return Expression.Block(block);
            }
            case ValueKind.Nullable:
            {
                flat = false;
                var has = Expression.Property(value, "HasValue");
                return Expression.Block(
                    Call(w, "Write", has),
                    Expression.IfThen(has, WriteValue(meta.Inner!, q, Expression.Property(value, "Value"), w, atoms, ref flat)));
            }
            case ValueKind.String:
                atoms.Add(new Atom(AtomKind.String));
                return Call(w, "Write", value);
            default: // primitives, decimal, char
                atoms.Add(new Atom(AtomKind.Fixed, meta.Kind == ValueKind.Bool ? 1 : SizeOf(meta.Type)));
                return Call(w, "Write", value);
        }
    }

    // The code that reads back what WriteValue wrote, case for case.
    private static Expression ReadValue(ValueMeta meta, Quant q, ParameterExpression r)
    {
        switch (meta.Kind)
        {
            case ValueKind.Single when q.AngleBits > 0:
                return Expression.Call(r, nameof(FieldReader.ReadAngle), null, Expression.Constant(q.AngleBits));
            case ValueKind.Single when q.Step > 0:
                return Expression.Call(r, nameof(FieldReader.ReadQSingle), null, Expression.Constant(q.Step));
            case ValueKind.Double when q.Step > 0:
                return Expression.Call(r, nameof(FieldReader.ReadQDouble), null, Expression.Constant((double)q.Step));
            case ValueKind.Vector2 when q.Step > 0:
                return Expression.Call(r, nameof(FieldReader.ReadQVector2), null, Expression.Constant(q.Step));
            case ValueKind.Vector3 when q.Step > 0:
                return Expression.Call(r, nameof(FieldReader.ReadQVector3), null, Expression.Constant(q.Step));
            case ValueKind.Vector4 when q.Step > 0:
                return Expression.Call(r, nameof(FieldReader.ReadQVector4), null, Expression.Constant(q.Step));
            case ValueKind.Quaternion when q.QuatBits > 0:
                return Expression.Call(r, nameof(FieldReader.ReadQuat), null, Expression.Constant(q.QuatBits));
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
                var read = ReadValue(new ValueMeta(KindOf(underlying), underlying), default, r);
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
                var inner = q with { AngleBits = 0 };
                var tmp = Expression.Variable(meta.Type, "s");
                var block = new List<Expression> { Expression.Assign(tmp, Expression.Default(meta.Type)) };
                foreach (var f in meta.Struct!.Fields)
                    block.Add(Expression.Assign(Expression.Field(tmp, f.Field), ReadValue(f.Value, inner, r)));
                block.Add(tmp);
                return Expression.Block(meta.Type, [tmp], block);
            }
            case ValueKind.Nullable:
            {
                var inner = ReadValue(meta.Inner!, q, r);
                return Expression.Condition(
                    Expression.Call(r, nameof(FieldReader.ReadBool), null),
                    Expression.Convert(inner, meta.Type),
                    Expression.Default(meta.Type));
            }
            default:
                throw new NotSupportedException(meta.Kind.ToString());
        }
    }

    /// <summary>
    /// Floats compare within the tolerance plus the field's quantization step (so a quantized server value matches
    /// the client's unquantized prediction); everything else compares exactly. The tolerance is the field's own
    /// (<see cref="NetPrecision.Tolerance"/>) if it has one, else the client's, passed in as <paramref name="tol"/>.
    /// </summary>
    private static Expression NearValue(ValueMeta meta, Quant q, Expression a, Expression b, ParameterExpression tol)
    {
        var step = q.AngleBits > 0 ? (float)(2 * Math.PI / (1L << q.AngleBits)) : q.Step;
        Expression Tol(float extra) => float.IsNaN(q.Tolerance)
            ? extra > 0 ? Expression.Add(tol, Expression.Constant(extra)) : tol
            : Expression.Constant(q.Tolerance + extra);
        MethodInfo Helper(string name) => typeof(NearOps).GetMethod(name, BindingFlags.Public | BindingFlags.Static)!;
        switch (meta.Kind)
        {
            case ValueKind.Single:
                return Expression.Call(Helper(q.AngleBits > 0 ? nameof(NearOps.Angle) : nameof(NearOps.Single)), a, b, Tol(step));
            case ValueKind.Double:
                return Expression.Call(Helper(nameof(NearOps.Double)), a, b, Tol(step));
            case ValueKind.Vector2 or ValueKind.Vector3 or ValueKind.Vector4:
                return Expression.Call(typeof(NearOps).GetMethod(nameof(NearOps.Vector), [meta.Type, meta.Type, typeof(float)])!, a, b, Tol(step));
            case ValueKind.Quaternion:
                return Expression.Call(Helper(nameof(NearOps.Rotation)), a, b,
                    Tol(q.QuatBits > 0 ? 2f / ((1 << q.QuatBits) - 1) : 0));
            case ValueKind.Enum:
            {
                var underlying = Enum.GetUnderlyingType(meta.Type);
                return Expression.Equal(Expression.Convert(a, underlying), Expression.Convert(b, underlying));
            }
            case ValueKind.String:
                return Expression.Call(typeof(string).GetMethod(nameof(string.Equals), [typeof(string), typeof(string)])!, a, b);
            case ValueKind.Color:
                return Expression.Call(typeof(NearOps).GetMethod(nameof(NearOps.Raw))!.MakeGenericMethod(meta.Type), a, b);
            case ValueKind.AssetHandle:
            {
                var id = typeof(ComponentCodec<T>).GetMethod(nameof(HandleId), BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(meta.Type);
                return Expression.Equal(Expression.Call(id, a), Expression.Call(id, b));
            }
            case ValueKind.Struct:
            {
                var inner = q with { AngleBits = 0 };
                Expression all = Expression.Constant(true);
                foreach (var f in meta.Struct!.Fields)
                    all = Expression.AndAlso(all, NearValue(f.Value, inner, Expression.Field(a, f.Field), Expression.Field(b, f.Field), tol));
                return all;
            }
            case ValueKind.Nullable:
            {
                var hasA = Expression.Property(a, "HasValue");
                var hasB = Expression.Property(b, "HasValue");
                return Expression.AndAlso(Expression.Equal(hasA, hasB),
                    Expression.OrElse(Expression.Not(hasA),
                        NearValue(meta.Inner!, q, Expression.Property(a, "Value"), Expression.Property(b, "Value"), tol)));
            }
            default: // primitives, decimal, char, Entity: all have ==
                return Expression.Equal(a, b);
        }
    }

    /// <summary>The managed size of an unmanaged type (bool is written as one byte by the caller).</summary>
    private static int SizeOf(Type type) =>
        (int)typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf))!.MakeGenericMethod(type).Invoke(null, null)!;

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

/// <summary>Tolerance comparisons used by <see cref="ComponentCodec{T}.Near"/>.</summary>
internal static class NearOps
{
    public static bool Single(float a, float b, float tol) => a == b || MathF.Abs(a - b) <= tol || (float.IsNaN(a) && float.IsNaN(b));

    public static bool Double(double a, double b, float tol) => a == b || Math.Abs(a - b) <= tol || (double.IsNaN(a) && double.IsNaN(b));

    public static bool Angle(float a, float b, float tol)
    {
        if (a == b) return true;
        var d = (a - b) % MathF.Tau;
        if (d > MathF.PI) d -= MathF.Tau;
        else if (d < -MathF.PI) d += MathF.Tau;
        return MathF.Abs(d) <= tol;
    }

    public static bool Vector(Vector2 a, Vector2 b, float tol) => Single(a.X, b.X, tol) && Single(a.Y, b.Y, tol);

    public static bool Vector(Vector3 a, Vector3 b, float tol) => Single(a.X, b.X, tol) && Single(a.Y, b.Y, tol) && Single(a.Z, b.Z, tol);

    public static bool Vector(Vector4 a, Vector4 b, float tol) =>
        Single(a.X, b.X, tol) && Single(a.Y, b.Y, tol) && Single(a.Z, b.Z, tol) && Single(a.W, b.W, tol);

    /// <summary>Quaternions q and −q are the same rotation.</summary>
    public static bool Rotation(Quaternion a, Quaternion b, float tol)
    {
        if (Quaternion.Dot(a, b) < 0) b = -b;
        return Single(a.X, b.X, tol) && Single(a.Y, b.Y, tol) && Single(a.Z, b.Z, tol) && Single(a.W, b.W, tol);
    }

    public static bool Raw<TValue>(TValue a, TValue b) where TValue : unmanaged =>
        MemoryMarshal.AsBytes(new ReadOnlySpan<TValue>(in a)).SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<TValue>(in b)));
}

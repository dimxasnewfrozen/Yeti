using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Yeti.Net;

/// <summary>
/// Writes a message's bytes, for messages registered with a custom serializer
/// (<see cref="NetEndpoint.RegisterMessage{T}(NetMessageWriter{T}, NetMessageReader{T})"/>). Values are written
/// little-endian with no padding; read them back in the same order with <see cref="NetReader"/>.
/// </summary>
/// <remarks>The writer is only valid inside the serializer call it was passed to. It writes into a pooled buffer
/// that grows as needed, so writing doesn't allocate once warmed up.</remarks>
public ref struct NetWriter
{
    private readonly ByteBuffer _buffer;

    internal NetWriter(ByteBuffer buffer) => _buffer = buffer;

    /// <summary>Bytes written so far into the packet, including the engine's message header.</summary>
    public readonly int Length => _buffer.Length;

    /// <summary>Writes a bool as one byte.</summary>
    public readonly void Write(bool value) => _buffer.Reserve(1)[0] = value ? (byte)1 : (byte)0;

    /// <summary>Writes a byte.</summary>
    public readonly void Write(byte value) => _buffer.Reserve(1)[0] = value;

    /// <summary>Writes a signed byte.</summary>
    public readonly void Write(sbyte value) => _buffer.Reserve(1)[0] = (byte)value;

    /// <summary>Writes a 16-bit integer.</summary>
    public readonly void Write(short value) => BinaryPrimitives.WriteInt16LittleEndian(_buffer.Reserve(2), value);

    /// <summary>Writes an unsigned 16-bit integer.</summary>
    public readonly void Write(ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(_buffer.Reserve(2), value);

    /// <summary>Writes a 32-bit integer.</summary>
    public readonly void Write(int value) => BinaryPrimitives.WriteInt32LittleEndian(_buffer.Reserve(4), value);

    /// <summary>Writes an unsigned 32-bit integer.</summary>
    public readonly void Write(uint value) => BinaryPrimitives.WriteUInt32LittleEndian(_buffer.Reserve(4), value);

    /// <summary>Writes a 64-bit integer.</summary>
    public readonly void Write(long value) => BinaryPrimitives.WriteInt64LittleEndian(_buffer.Reserve(8), value);

    /// <summary>Writes an unsigned 64-bit integer.</summary>
    public readonly void Write(ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(_buffer.Reserve(8), value);

    /// <summary>Writes a float.</summary>
    public readonly void Write(float value) => BinaryPrimitives.WriteSingleLittleEndian(_buffer.Reserve(4), value);

    /// <summary>Writes a double.</summary>
    public readonly void Write(double value) => BinaryPrimitives.WriteDoubleLittleEndian(_buffer.Reserve(8), value);

    /// <summary>Writes a vector as two floats.</summary>
    public readonly void Write(Vector2 value)
    {
        Write(value.X);
        Write(value.Y);
    }

    /// <summary>Writes a vector as three floats.</summary>
    public readonly void Write(Vector3 value)
    {
        Write(value.X);
        Write(value.Y);
        Write(value.Z);
    }

    /// <summary>Writes a vector as four floats.</summary>
    public readonly void Write(Vector4 value)
    {
        Write(value.X);
        Write(value.Y);
        Write(value.Z);
        Write(value.W);
    }

    /// <summary>Writes a quaternion as four floats.</summary>
    public readonly void Write(Quaternion value)
    {
        Write(value.X);
        Write(value.Y);
        Write(value.Z);
        Write(value.W);
    }

    /// <summary>
    /// Writes a string as a 16-bit byte length followed by UTF-8. Null is written like an empty string.
    /// </summary>
    /// <exception cref="ArgumentException">The UTF-8 encoding is longer than 65535 bytes.</exception>
    public readonly void Write(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            Write((ushort)0);
            return;
        }
        var byteCount = Encoding.UTF8.GetByteCount(value);
        if (byteCount > ushort.MaxValue)
            throw new ArgumentException($"String is {byteCount} bytes as UTF-8; the limit is {ushort.MaxValue}.", nameof(value));
        Write((ushort)byteCount);
        Encoding.UTF8.GetBytes(value, _buffer.Reserve(byteCount));
    }

    /// <summary>Writes raw bytes, without a length. Write the length first if the reader can't know it.</summary>
    public readonly void Write(ReadOnlySpan<byte> bytes) => bytes.CopyTo(_buffer.Reserve(bytes.Length));

    /// <summary>
    /// Writes an unmanaged value as a raw memory copy of its <see cref="Unsafe.SizeOf{T}"/> bytes (native,
    /// little-endian layout on every supported platform).
    /// </summary>
    public readonly void WriteUnmanaged<T>(in T value) where T : unmanaged =>
        MemoryMarshal.Write(_buffer.Reserve(Unsafe.SizeOf<T>()), in value);
}

/// <summary>
/// Reads a message's bytes in a custom deserializer, in the order <see cref="NetWriter"/> wrote them.
/// </summary>
/// <remarks>
/// The reader is only valid inside the deserializer call it was passed to. Reading past the end throws
/// <see cref="InvalidDataException"/>; the engine then drops the message (and, on the server, disconnects the
/// sender with <see cref="DisconnectCause.Error"/>), so deserializers don't need to check lengths themselves.
/// Everything except <see cref="ReadString"/> is allocation-free.
/// </remarks>
public ref struct NetReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _position;

    internal NetReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _position = 0;
    }

    /// <summary>Bytes left to read.</summary>
    public readonly int Remaining => _data.Length - _position;

    /// <summary>Reads a bool written as one byte.</summary>
    public bool ReadBool() => Take(1)[0] != 0;

    /// <summary>Reads a byte.</summary>
    public byte ReadByte() => Take(1)[0];

    /// <summary>Reads a signed byte.</summary>
    public sbyte ReadSByte() => (sbyte)Take(1)[0];

    /// <summary>Reads a 16-bit integer.</summary>
    public short ReadInt16() => BinaryPrimitives.ReadInt16LittleEndian(Take(2));

    /// <summary>Reads an unsigned 16-bit integer.</summary>
    public ushort ReadUInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

    /// <summary>Reads a 32-bit integer.</summary>
    public int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

    /// <summary>Reads an unsigned 32-bit integer.</summary>
    public uint ReadUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

    /// <summary>Reads a 64-bit integer.</summary>
    public long ReadInt64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

    /// <summary>Reads an unsigned 64-bit integer.</summary>
    public ulong ReadUInt64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));

    /// <summary>Reads a float.</summary>
    public float ReadSingle() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));

    /// <summary>Reads a double.</summary>
    public double ReadDouble() => BinaryPrimitives.ReadDoubleLittleEndian(Take(8));

    /// <summary>Reads a vector written as two floats.</summary>
    public Vector2 ReadVector2() => new(ReadSingle(), ReadSingle());

    /// <summary>Reads a vector written as three floats.</summary>
    public Vector3 ReadVector3() => new(ReadSingle(), ReadSingle(), ReadSingle());

    /// <summary>Reads a vector written as four floats.</summary>
    public Vector4 ReadVector4() => new(ReadSingle(), ReadSingle(), ReadSingle(), ReadSingle());

    /// <summary>Reads a quaternion written as four floats.</summary>
    public Quaternion ReadQuaternion() => new(ReadSingle(), ReadSingle(), ReadSingle(), ReadSingle());

    /// <summary>Reads a string written by <see cref="NetWriter.Write(string)"/>. Allocates the string (empty strings excepted).</summary>
    public string ReadString()
    {
        var length = ReadUInt16();
        return length == 0 ? string.Empty : Encoding.UTF8.GetString(Take(length));
    }

    /// <summary>Reads <paramref name="count"/> raw bytes. The span points into the packet; copy it to keep it.</summary>
    public ReadOnlySpan<byte> ReadBytes(int count)
    {
        if (count < 0) throw new InvalidDataException("Negative byte count.");
        return Take(count);
    }

    /// <summary>Reads an unmanaged value written by <see cref="NetWriter.WriteUnmanaged{T}"/>.</summary>
    public T ReadUnmanaged<T>() where T : unmanaged => MemoryMarshal.Read<T>(Take(Unsafe.SizeOf<T>()));

    private ReadOnlySpan<byte> Take(int count)
    {
        if (count > _data.Length - _position)
            throw new InvalidDataException($"Message ended early: wanted {count} more bytes, {_data.Length - _position} left.");
        var span = _data.Slice(_position, count);
        _position += count;
        return span;
    }
}

/// <summary>A growable byte array reused for every outgoing packet.</summary>
internal sealed class ByteBuffer
{
    public byte[] Data = new byte[256];
    public int Length;

    public ReadOnlySpan<byte> Span => new(Data, 0, Length);

    public void Reset() => Length = 0;

    /// <summary>Grows <see cref="Data"/> to at least <paramref name="capacity"/> bytes, keeping its contents.</summary>
    public void EnsureCapacity(int capacity)
    {
        if (Data.Length < capacity) Array.Resize(ref Data, capacity);
    }

    public Span<byte> Reserve(int count)
    {
        if (Length + count > Data.Length)
            Array.Resize(ref Data, Math.Max(Data.Length * 2, Length + count));
        var span = new Span<byte>(Data, Length, count);
        Length += count;
        return span;
    }
}

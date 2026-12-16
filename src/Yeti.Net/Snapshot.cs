using System.Buffers.Binary;
using System.Numerics;

namespace Yeti.Net;

/// <summary>One entity in a <see cref="SnapshotState"/>: which slots it has and where their bytes are.</summary>
internal struct EntityRecord
{
    public uint NetId;
    public ulong Mask;
    public int Start;
    public int Length;
}

/// <summary>
/// The replicated state of the world at one snapshot, sorted by NetId. Each entity's block holds, for every set bit
/// of its slot mask in ascending order, a <c>ushort</c> length and the slot's bytes. Slot 0 is the parent link,
/// slot 1 <see cref="NetOwner"/>, slot 2+ the types registered with <see cref="NetEndpoint.Replicate{T}"/>.
/// Comparing slot bytes is how both sides detect changes, so encoding must be canonical (it is: no padding, no
/// per-connection data).
/// </summary>
internal sealed class SnapshotState
{
    public const int ParentSlot = 0;
    public const int OwnerSlot = 1;
    public const int FirstTypeSlot = 2;
    public const int MaxSlots = 64;

    public uint Seq;
    public uint Tick;
    public EntityRecord[] Records = new EntityRecord[64];
    public int Count;
    public readonly ByteBuffer Data = new();

    private static readonly Comparison<EntityRecord> ByNetId = static (a, b) => a.NetId.CompareTo(b.NetId);

    public void Clear()
    {
        Seq = 0;
        Tick = 0;
        Count = 0;
        Data.Reset();
    }

    /// <summary>Grows the record and byte arrays to hold at least this much, keeping the contents.</summary>
    public void EnsureCapacity(int records, int bytes)
    {
        if (Records.Length < records) Array.Resize(ref Records, records);
        Data.EnsureCapacity(bytes);
    }

    public ReadOnlySpan<byte> Block(in EntityRecord r) => new(Data.Data, r.Start, r.Length);

    public void Add(uint netId, ulong mask, int start, int length)
    {
        if (Count == Records.Length) Array.Resize(ref Records, Count * 2);
        Records[Count++] = new EntityRecord { NetId = netId, Mask = mask, Start = start, Length = length };
    }

    /// <summary>Appends a record, copying its block into <see cref="Data"/>.</summary>
    public void AddCopy(uint netId, ulong mask, ReadOnlySpan<byte> block)
    {
        var start = Data.Length;
        block.CopyTo(Data.Reserve(block.Length));
        Add(netId, mask, start, block.Length);
    }

    public void Sort() => new Span<EntityRecord>(Records, 0, Count).Sort(ByNetId);

    /// <summary>The index of the first record with NetId â‰¥ <paramref name="netId"/>.</summary>
    public int LowerBound(uint netId)
    {
        int lo = 0, hi = Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (Records[mid].NetId < netId) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
}

/// <summary>Walks the slots of an entity block.</summary>
internal static class Slots
{
    public static bool TryGet(ulong mask, ReadOnlySpan<byte> block, int slot, out ReadOnlySpan<byte> bytes)
    {
        var pos = 0;
        var m = mask;
        while (m != 0)
        {
            var s = BitOperations.TrailingZeroCount(m);
            m &= m - 1;
            var len = BinaryPrimitives.ReadUInt16LittleEndian(block.Slice(pos, 2));
            pos += 2;
            if (s == slot)
            {
                bytes = block.Slice(pos, len);
                return true;
            }
            if (s > slot) break;
            pos += len;
        }
        bytes = default;
        return false;
    }

    /// <summary>The byte length of a block with <paramref name="mask"/> starting at <paramref name="data"/>[0].</summary>
    public static int BlockLength(ulong mask, ReadOnlySpan<byte> data)
    {
        var pos = 0;
        for (var m = mask; m != 0; m &= m - 1)
        {
            if (data.Length - pos < 2) throw new InvalidDataException("Snapshot entity block ended early.");
            var len = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2));
            pos += 2 + len;
            if (pos > data.Length) throw new InvalidDataException("Snapshot entity block ended early.");
        }
        return pos;
    }

    /// <summary>Starts a slot: reserves its length prefix. Finish with <see cref="End"/>.</summary>
    public static int Begin(ByteBuffer buffer)
    {
        var at = buffer.Length;
        buffer.Reserve(2);
        return at;
    }

    public static void End(ByteBuffer buffer, int at)
    {
        var len = buffer.Length - at - 2;
        if (len > ushort.MaxValue) throw new InvalidOperationException($"A replicated component serialized to {len} bytes; the limit is {ushort.MaxValue}.");
        BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(buffer.Data, at, 2), (ushort)len);
    }

    public static void Write(ByteBuffer buffer, ReadOnlySpan<byte> slot)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.Reserve(2), (ushort)slot.Length);
        slot.CopyTo(buffer.Reserve(slot.Length));
    }
}

/// <summary>A component type opted into replication.</summary>
internal abstract class ReplicatedType
{
    public int Slot;
    public abstract Type Type { get; }
    public abstract string Signature { get; }
    public abstract bool TryWrite(Entity entity, FieldWriter writer);
    public abstract void Apply(Entity entity, FieldReader reader);
    public abstract void Remove(Entity entity);
}

internal sealed class ReplicatedType<T> : ReplicatedType where T : struct, IComponent
{
    public override Type Type => typeof(T);

    public override string Signature => "repl:" + ComponentCodec<T>.Signature;

    public override bool TryWrite(Entity entity, FieldWriter writer)
    {
        if (!entity.Has<T>()) return false;
        ComponentCodec<T>.Write(ref entity.Get<T>(), writer);
        return true;
    }

    public static void Decode(FieldReader reader, ref T value) => ComponentCodec<T>.Read(ref value, reader);

    public override void Apply(Entity entity, FieldReader reader)
    {
        if (entity.Has<T>())
        {
            ComponentCodec<T>.Read(ref entity.Get<T>(), reader);
            return;
        }
        var value = new T();
        ComponentCodec<T>.Read(ref value, reader);
        entity.Add(value);
    }

    public override void Remove(Entity entity) => entity.Remove<T>();
}

/// <summary>
/// A private pool of byte arrays for packets held across frames (simulated latency, queued snapshot parts). Unlike
/// <c>ArrayPool.Shared</c> it never trims, so the steady state allocates nothing after warm-up.
/// </summary>
internal sealed class BytePool
{
    // One stack per power-of-two size class.
    private readonly Stack<byte[]>?[] _buckets = new Stack<byte[]>?[32];

    public byte[] Rent(int size)
    {
        var rounded = BitOperations.RoundUpToPowerOf2((uint)Math.Max(size, 256));
        var bucket = BitOperations.Log2(rounded);
        if (_buckets[bucket] is { } stack && stack.TryPop(out var array)) return array;
        return new byte[rounded];
    }

    public void Return(byte[] array)
    {
        var bucket = BitOperations.Log2((uint)array.Length);
        (_buckets[bucket] ??= new Stack<byte[]>()).Push(array);
    }
}

using System.Buffers.Binary;
using System.Numerics;

namespace Yeti.Net;

/// <summary>One entity in a <see cref="SnapshotState"/>: which slots it has and where their bytes are.</summary>
internal struct EntityRecord
{
    public uint NetId;

    /// <summary>Server: the entity's id in the world, for relevance checks (fits the padding after NetId). 0 on clients.</summary>
    public int EntityId;
    public ulong Mask;
    public int Start;
    public int Length;
}

/// <summary>
/// The replicated state of the world at one snapshot, sorted by NetId. Each entity's block holds, for every set bit
/// of its slot mask in ascending order, a <c>ushort</c> length and the slot's bytes. Slot 0 is the parent link,
/// slot 1 <see cref="NetOwner"/>, slot 2+ the types registered with <see cref="NetEndpoint.Replicate{T}(NetPrecision)"/>.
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

    public void Add(uint netId, ulong mask, int start, int length, int entityId = 0)
    {
        if (Count == Records.Length) Array.Resize(ref Records, Count * 2);
        Records[Count++] = new EntityRecord { NetId = netId, EntityId = entityId, Mask = mask, Start = start, Length = length };
    }

    /// <summary>Appends a record, copying its block into <see cref="Data"/>.</summary>
    public void AddCopy(uint netId, ulong mask, ReadOnlySpan<byte> block, int entityId = 0)
    {
        var start = Data.Length;
        block.CopyTo(Data.Reserve(block.Length));
        Add(netId, mask, start, block.Length, entityId);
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

    /// <summary>The field layout for per-field deltas, or null to send changed values whole.</summary>
    public abstract Atom[]? Atoms { get; }

    public abstract bool TryWrite(Entity entity, FieldWriter writer);
    public abstract void Apply(Entity entity, FieldReader reader);
    public abstract void Remove(Entity entity);
    public abstract bool IsPresent(Entity entity);

    /// <summary>Client prediction: a ring of this component's value per predicted tick, for one entity.</summary>
    public abstract PredictionRing CreateRing(int size);
}

/// <summary>One component type's predicted values of one entity, indexed by tick modulo the ring size.</summary>
internal abstract class PredictionRing
{
    public abstract void Save(Entity entity, int index);
    public abstract void Restore(Entity entity, int index);

    /// <summary>
    /// Whether the value saved at <paramref name="index"/> agrees with the server's (read from
    /// <paramref name="server"/>, or null when the server's entity lacks the component) within the tolerance.
    /// </summary>
    public abstract bool Matches(int index, FieldReader? server, float tolerance);
}

/// <summary>A replicated component type with its compiled codec.</summary>
internal sealed class ReplicatedType<T> : ReplicatedType where T : struct, IComponent
{
    private readonly WriteFn<T> _write;
    private readonly ReadFn<T> _read;
    private readonly NearFn<T> _near;
    private readonly Atom[]? _atoms;
    private readonly string _signature;

    /// <summary>The field-based codec at <paramref name="precision"/>.</summary>
    public ReplicatedType(NetPrecision precision)
    {
        var codec = ComponentCodec<T>.For(precision);
        (_write, _read, _near, _atoms, _signature) = (codec.Write, codec.Read, codec.Near, codec.Atoms, "repl:" + codec.Signature);
    }

    /// <summary>A game-supplied codec: whole values, compared by their canonical bytes.</summary>
    public ReplicatedType(NetComponentWriter<T> write, NetComponentReader<T> read)
    {
        var scratchA = new ByteBuffer();
        var scratchB = new ByteBuffer();
        _write = (ref T value, FieldWriter w) =>
        {
            var writer = new NetWriter(w.Buffer);
            write(ref writer, in value);
        };
        _read = (ref T target, FieldReader r) =>
        {
            var bytes = r.TakeRest();
            var reader = new NetReader(bytes);
            read(ref reader, out target);
            if (reader.Remaining != 0)
                throw new InvalidDataException($"{typeof(T).Name}'s reader left {reader.Remaining} of {bytes.Length} bytes unread.");
        };
        _near = (ref T a, ref T b, float _) =>
        {
            scratchA.Reset();
            scratchB.Reset();
            var wa = new NetWriter(scratchA);
            write(ref wa, in a);
            var wb = new NetWriter(scratchB);
            write(ref wb, in b);
            return scratchA.Span.SequenceEqual(scratchB.Span);
        };
        _signature = "repl:custom:" + typeof(T).FullName;
    }

    public override Type Type => typeof(T);

    public override string Signature => _signature;

    public override Atom[]? Atoms => _atoms;

    public override bool TryWrite(Entity entity, FieldWriter writer)
    {
        if (!entity.Has<T>()) return false;
        _write(ref entity.Get<T>(), writer);
        return true;
    }

    public void Decode(FieldReader reader, ref T value) => _read(ref value, reader);

    public override void Apply(Entity entity, FieldReader reader)
    {
        if (entity.Has<T>())
        {
            _read(ref entity.Get<T>(), reader);
            return;
        }
        var value = new T();
        _read(ref value, reader);
        entity.Add(value);
    }

    public override void Remove(Entity entity) => entity.Remove<T>();

    public override bool IsPresent(Entity entity) => entity.Has<T>();

    public override PredictionRing CreateRing(int size) => new Ring(_read, _near, size);

    /// <summary>A predicted entity's recent values of the component, one per remembered tick.</summary>
    private sealed class Ring(ReadFn<T> read, NearFn<T> near, int size) : PredictionRing
    {
        private readonly T[] _values = new T[size];
        private readonly bool[] _present = new bool[size];

        public override void Save(Entity entity, int index)
        {
            _present[index] = entity.Has<T>();
            if (_present[index]) _values[index] = entity.Get<T>();
        }

        public override void Restore(Entity entity, int index)
        {
            if (_present[index])
            {
                if (entity.Has<T>()) entity.Get<T>() = _values[index];
                else entity.Add(_values[index]);
            }
            else if (entity.Has<T>())
            {
                entity.Remove<T>();
            }
        }

        public override bool Matches(int index, FieldReader? server, float tolerance)
        {
            if (server == null) return !_present[index];
            if (!_present[index]) return false;
            var value = new T();
            read(ref value, server);
            return near(ref _values[index], ref value, tolerance);
        }
    }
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

using System.Buffers.Binary;
using Friflo.Engine.ECS;
using Yeti.Assets;
using FTags = Friflo.Engine.ECS.Tags;

namespace Yeti.Net;

/// <summary>Per-client replication state on the server.</summary>
/// <remarks>
/// String definitions (asset paths) ride in part 0 of every snapshot until the client acknowledges a snapshot that
/// carried them. Per string, the client keeps the run of consecutive snapshots it was sent in: <c>RunStart</c> to
/// <c>LastSent</c>. An ack of a snapshot inside that run proves the client has the string. The state is a fixed
/// pair of numbers per string table entry, so a client that never acks can't grow server memory.
/// </remarks>
internal sealed class ClientReplication
{
    public uint AckedSeq;

    /// <summary>The first snapshot sequence encoded for this client (0 = none yet).</summary>
    public uint FirstSeq;

    /// <summary>Since when (endpoint clock) the client's acks have been a full history behind; NaN while not behind.</summary>
    public double BehindSince = double.NaN;

    private bool[] _confirmed = [];
    private uint[] _runStart = [];
    private uint[] _lastSent = [];

    /// <summary>Entries tracked per string; grows with the server's string table only.</summary>
    public int TrackedStrings => _confirmed.Length;

    public void Ack(uint seq)
    {
        if (seq <= AckedSeq) return;
        AckedSeq = seq;
        for (var i = 0; i < _confirmed.Length; i++)
        {
            if (_confirmed[i] || _runStart[i] == 0) continue;
            if (_runStart[i] <= seq && seq <= _lastSent[i]) _confirmed[i] = true;
        }
    }

    public bool IsConfirmed(int index) => index < _confirmed.Length && _confirmed[index];

    /// <summary>Records that string <paramref name="index"/> was defined in snapshot <paramref name="seq"/>.</summary>
    public void Sent(int index, uint seq, int tableSize)
    {
        if (index >= _confirmed.Length)
        {
            var size = Math.Max(tableSize, Math.Max(16, _confirmed.Length * 2));
            Array.Resize(ref _confirmed, size);
            Array.Resize(ref _runStart, size);
            Array.Resize(ref _lastSent, size);
        }
        if (_lastSent[index] == seq) return;
        if (_runStart[index] == 0 || _lastSent[index] + 1 != seq) _runStart[index] = seq; // a gap starts a new run
        _lastSent[index] = seq;
    }
}

/// <summary>
/// Gathers the replicated world into a <see cref="SnapshotState"/> and encodes per-client deltas.
/// </summary>
/// <remarks>
/// <para>
/// <b>Delta compression.</b> The server keeps the last <see cref="HistorySize"/> states. Each client is sent the
/// difference between the current state and the last state it acknowledged: spawns with all slots, changed and
/// removed slots of existing entities, and despawns. A client that hasn't acknowledged anything recent (new, or
/// lost more than <see cref="HistorySize"/> snapshots) gets a full state.
/// </para>
/// <para>
/// <b>Packet size.</b> Snapshots are unreliable, because a late snapshot is worthless once a newer one exists and
/// reliable ordered delivery would hold every later snapshot behind a lost one (head-of-line blocking: a 100 ms
/// stall per loss). LiteNetLib doesn't fragment unreliable packets, so a delta is split into MTU-sized parts. Each
/// part covers a NetId range, and together the parts partition all NetIds. A part says everything about its
/// range (entities in it that it doesn't list are unchanged since the baseline), so a client applies each part on
/// its own as it arrives, and a lost part only delays its range until the next snapshot. A client acknowledges a
/// snapshot once all its parts arrived. Only then can it serve as a baseline. A part that can't fit an
/// unreliable packet even alone (one huge entity) is sent reliably instead.
/// </para>
/// </remarks>
internal sealed class ServerReplicator
{
    public const int HistorySize = 32;
    private const int HeaderSize = 26;
    private const int HiOffset = 22;
    private const int CountOffset = 16;

    private readonly NetEndpoint _endpoint;
    private readonly World _world;
    private readonly ArchetypeQuery _all;
    private readonly ArchetypeQuery _unassigned;
    private readonly List<Entity> _scratch = new();
    private readonly SnapshotState[] _history = new SnapshotState[HistorySize];
    private readonly StringTable _strings = new();
    private readonly ByteBuffer _entry = new();
    private readonly List<ByteBuffer> _parts = new();
    private readonly FieldWriter _writer;
    private uint _seq;
    private uint _nextNetId = 1;

    public ServerReplicator(NetEndpoint endpoint, World world, AssetServer? assets)
    {
        _endpoint = endpoint;
        _world = world;
        var tags = FTags.Get<Replicated>();
        _all = world.Store.Query().AllTags(tags);
        _unassigned = world.Store.Query().AllTags(tags).WithoutAllComponents(ComponentTypes.Get<NetId>());
        for (var i = 0; i < HistorySize; i++) _history[i] = new SnapshotState();
        _writer = new FieldWriter(new ByteBuffer(), _strings, assets);
    }

    public SnapshotState Current => _history[_seq % HistorySize];

    public List<ByteBuffer> Parts => _parts;

    public uint Seq => _seq;

    /// <summary>
    /// Whether <paramref name="client"/>'s newest ack is a full history behind the current snapshot, so it can only be
    /// sent full states. A new client counts from its first snapshot.
    /// </summary>
    public bool IsBehind(ClientReplication client) =>
        client.FirstSeq != 0 && _seq - Math.Max(client.AckedSeq, client.FirstSeq) >= HistorySize;

    /// <summary>Assigns NetIds to newly replicated entities and records the current state as a new snapshot.</summary>
    public SnapshotState Gather(uint tick)
    {
        _scratch.Clear();
        foreach (var e in _unassigned.Entities)
            _scratch.Add(new Entity(e));
        foreach (var e in _scratch)
            e.Add(new NetId { Value = _nextNetId++ });

        var state = _history[++_seq % HistorySize];
        state.Clear();
        state.Seq = _seq;
        state.Tick = tick;
        var buffer = _writer.Buffer;
        var types = _endpoint.ReplicatedTypes;

        foreach (var fe in _all.Entities)
        {
            var entity = new Entity(fe);
            if (!entity.TryGet<NetId>(out var netId) || netId.Value == 0) continue;
            buffer.Reset();
            ulong mask = 0;

            var parent = entity.Parent;
            if (parent.IsAlive && parent.HasTag<Replicated>() && parent.TryGet<NetId>(out var parentId) && parentId.Value != 0)
            {
                var at = Slots.Begin(buffer);
                Varint.Write(buffer, parentId.Value);
                Slots.End(buffer, at);
                mask |= 1UL << SnapshotState.ParentSlot;
            }
            if (entity.TryGet<NetOwner>(out var owner))
            {
                var at = Slots.Begin(buffer);
                _writer.Write(owner.Owner.Value);
                Slots.End(buffer, at);
                mask |= 1UL << SnapshotState.OwnerSlot;
            }
            foreach (var type in types)
            {
                var at = Slots.Begin(buffer);
                if (type.TryWrite(entity, _writer))
                {
                    Slots.End(buffer, at);
                    mask |= 1UL << type.Slot;
                }
                else
                {
                    buffer.Length = at; // drop the reserved length prefix
                }
            }
            state.AddCopy(netId.Value, mask, buffer.Span);
        }
        state.Sort();
        return state;
    }

    /// <summary>
    /// Encodes the current snapshot for one client into MTU-sized parts, returning how many. The parts are the first
    /// buffers of <see cref="Parts"/> (reused; valid until the next call).
    /// </summary>
    public int Encode(ClientReplication client, int maxPartSize)
    {
        if (client.FirstSeq == 0) client.FirstSeq = _seq;
        var current = _history[_seq % HistorySize];
        SnapshotState? baseline = null;
        if (client.AckedSeq != 0 && _seq - client.AckedSeq < HistorySize)
        {
            var candidate = _history[client.AckedSeq % HistorySize];
            if (candidate.Seq == client.AckedSeq) baseline = candidate;
        }

        foreach (var p in _parts) p.Reset();
        var partCount = 0;
        var part = StartPart(ref partCount, current, baseline, lo: 0);
        WriteStringDefinitions(part, client, current.Seq, maxPartSize / 2);
        var entriesInPart = 0;

        int ci = 0, bi = 0;
        var baseCount = baseline?.Count ?? 0;
        while (ci < current.Count || bi < baseCount)
        {
            _entry.Reset();
            uint id;
            if (bi >= baseCount || (ci < current.Count && current.Records[ci].NetId < baseline!.Records[bi].NetId))
            {
                ref var r = ref current.Records[ci++];
                id = r.NetId;
                WriteSpawn(current, r);
            }
            else if (ci >= current.Count || baseline!.Records[bi].NetId < current.Records[ci].NetId)
            {
                id = baseline!.Records[bi++].NetId;
                Varint.Write(_entry, id);
                _entry.Reserve(1)[0] = EntryKind.Despawn;
            }
            else
            {
                ref var r = ref current.Records[ci++];
                ref var b = ref baseline.Records[bi++];
                id = r.NetId;
                if (!WriteUpdate(current, r, baseline, b)) continue; // unchanged
            }

            if (entriesInPart > 0 && part.Length + _entry.Length > maxPartSize)
            {
                FinishPart(part, hi: id);
                part = StartPart(ref partCount, current, baseline, lo: id);
                part.Reserve(2).Clear(); // no string definitions: they ride in part 0
                entriesInPart = 0;
            }
            _entry.Span.CopyTo(part.Reserve(_entry.Length));
            entriesInPart++;
        }
        FinishPart(part, hi: 0); // 0 = unbounded

        for (var i = 0; i < partCount; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(_parts[i].Data, CountOffset, 2), (ushort)partCount);
        return partCount;
    }

    private ByteBuffer StartPart(ref int partCount, SnapshotState current, SnapshotState? baseline, uint lo)
    {
        if (partCount == _parts.Count) _parts.Add(new ByteBuffer());
        var part = _parts[partCount];
        part.Reset();
        var w = new NetWriter(part);
        w.Write(Wire.Snapshot);
        w.Write(current.Seq);
        w.Write(baseline?.Seq ?? 0u);
        w.Write(current.Tick);
        w.Write((ushort)partCount); // part index
        w.Write((ushort)0);         // part count, patched
        w.Write(lo);
        w.Write(0u);                // hi, patched
        partCount++;
        return part;
    }

    private static void FinishPart(ByteBuffer part, uint hi) =>
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(part.Data, HiOffset, 4), hi);

    private void WriteStringDefinitions(ByteBuffer part, ClientReplication client, uint seq, int budget)
    {
        var countAt = part.Length;
        part.Reserve(2);
        ushort count = 0;
        var w = new NetWriter(part);
        for (var i = 0; i < _strings.Strings.Count && part.Length < budget; i++)
        {
            if (client.IsConfirmed(i)) continue;
            Varint.Write(part, (uint)i);
            w.Write(_strings.Strings[i]);
            client.Sent(i, seq, _strings.Strings.Count);
            count++;
        }
        BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(part.Data, countAt, 2), count);
    }

    private void WriteSpawn(SnapshotState state, in EntityRecord r)
    {
        Varint.Write(_entry, r.NetId);
        _entry.Reserve(1)[0] = EntryKind.Spawn;
        Varint.Write(_entry, r.Mask);
        state.Block(r).CopyTo(_entry.Reserve(r.Length));
    }

    /// <summary>Writes an update entry; returns false (writing nothing) if nothing changed.</summary>
    private bool WriteUpdate(SnapshotState state, in EntityRecord r, SnapshotState baseline, in EntityRecord b)
    {
        var block = state.Block(r);
        var baseBlock = baseline.Block(b);
        ulong changed = 0;
        for (var m = r.Mask; m != 0; m &= m - 1)
        {
            var slot = System.Numerics.BitOperations.TrailingZeroCount(m);
            Slots.TryGet(r.Mask, block, slot, out var now);
            if (!Slots.TryGet(b.Mask, baseBlock, slot, out var before) || !now.SequenceEqual(before))
                changed |= 1UL << slot;
        }
        var removed = b.Mask & ~r.Mask;
        if (changed == 0 && removed == 0) return false;

        Varint.Write(_entry, r.NetId);
        _entry.Reserve(1)[0] = EntryKind.Update;
        Varint.Write(_entry, changed);
        Varint.Write(_entry, removed);
        for (var m = changed; m != 0; m &= m - 1)
        {
            Slots.TryGet(r.Mask, block, System.Numerics.BitOperations.TrailingZeroCount(m), out var bytes);
            Slots.Write(_entry, bytes);
        }
        return true;
    }
}

internal static class EntryKind
{
    public const byte Spawn = 0;
    public const byte Update = 1;
    public const byte Despawn = 2;
}

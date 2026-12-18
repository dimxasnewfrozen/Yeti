using System.Buffers.Binary;
using Friflo.Engine.ECS;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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

    /// <summary>
    /// Per history slot, which entities of that snapshot this client was sent (interest management): the delta
    /// baseline is the client's view of a snapshot, not the whole snapshot.
    /// </summary>
    public readonly RelevanceRecord[] Relevance = CreateRelevance();

    private static RelevanceRecord[] CreateRelevance()
    {
        var records = new RelevanceRecord[ServerReplicator.HistorySize];
        for (var i = 0; i < records.Length; i++) records[i] = new RelevanceRecord();
        return records;
    }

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

/// <summary>Which records of one snapshot a client was sent: all of them, or those whose bit is set.</summary>
internal sealed class RelevanceRecord
{
    public uint Seq;
    public bool All;
    public ulong[] Bits = [];

    public bool Has(int index) => All || (Bits[index >> 6] & (1UL << index)) != 0;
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
/// <para>
/// <b>Relevance.</b> With an <see cref="IRelevanceFilter"/>, each client sees a subset of each snapshot. The server
/// records that subset per client and snapshot (<see cref="ClientReplication.Relevance"/>) and diffs the client's view
/// of the current snapshot against its view of the baseline: an entity that left the view is a despawn, one that
/// (re)entered it a spawn with every slot, so baselines stay exact.
/// </para>
/// <para>
/// <b>Oversized entities.</b> An entity whose state can't fit one reliable message (more than
/// <see cref="MaxEntityBytes"/>, or a component over 64 KiB) is left out of the snapshot, as if it weren't
/// replicated, with one warning until it fits again. Leaving it out of the state (rather than out of one client's
/// packet) keeps every baseline exact: when it shrinks it simply spawns.
/// </para>
/// </remarks>
internal sealed class ServerReplicator
{
    public const int HistorySize = 32;
    // Part header: id u16, seq u32, baseline distance u8 (0 = none), tick u32, part index u16, part count u16,
    // lo u32, hi u32, the client's applied input tick u32.
    private const int CountOffset = 13;
    private const int HiOffset = 19;

    /// <summary>
    /// Room kept in a reliable part beside one entity's state: the part header, its entry header, slot length
    /// varints and per-field delta masks. A quarter of the limit when that is smaller.
    /// </summary>
    public const int PartOverhead = 1024;

    private readonly NetEndpoint _endpoint;
    private readonly World _world;
    private readonly ArchetypeQuery _all;
    private readonly ArchetypeQuery _unassigned;
    private readonly List<Entity> _scratch = new();
    private readonly SnapshotState[] _history = new SnapshotState[HistorySize];
    private readonly StringTable _strings = new();
    private readonly ByteBuffer _entry = new();
    private readonly ByteBuffer _delta = new();
    private readonly List<ByteBuffer> _parts = new();
    private readonly FieldWriter _writer;
    private readonly ILogger _log;
    private readonly HashSet<uint> _oversized = []; // NetIds warned about; bounded by replicated entities
    private uint _seq;
    private uint _nextNetId = 1;

    public ServerReplicator(NetEndpoint endpoint, World world, AssetServer? assets, int maxReliableBytes = NetLimits.DefaultMaxReliableMessageBytes,
        ILogger? log = null)
    {
        _endpoint = endpoint;
        _world = world;
        _log = log ?? NullLogger.Instance;
        MaxEntityBytes = maxReliableBytes - Math.Min(PartOverhead, maxReliableBytes / 4);
        var tags = FTags.Get<Replicated>();
        _all = world.Store.Query().AllTags(tags);
        _unassigned = world.Store.Query().AllTags(tags).WithoutAllComponents(ComponentTypes.Get<NetId>());
        for (var i = 0; i < HistorySize; i++) _history[i] = new SnapshotState();
        _writer = new FieldWriter(new ByteBuffer(), _strings, assets);
    }

    public SnapshotState Current => _history[_seq % HistorySize];

    /// <summary>The largest state one entity may encode to (its slots and their length prefixes) and still be replicated.</summary>
    public int MaxEntityBytes { get; }

    /// <summary>NetIds currently left out of snapshots for being too large (for tests).</summary>
    internal int OversizedCount => _oversized.Count;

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
            string? tooLarge = null;
            foreach (var type in types)
            {
                var at = Slots.Begin(buffer);
                bool written;
                try
                {
                    written = type.TryWrite(entity, _writer);
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException) // e.g. a string over 64 KiB
                {
                    tooLarge = e.Message;
                    break;
                }
                if (written)
                {
                    if (buffer.Length - at - 2 > ushort.MaxValue)
                    {
                        tooLarge = "a component is over 64 KiB";
                        break;
                    }
                    Slots.End(buffer, at);
                    mask |= 1UL << type.Slot;
                }
                else
                {
                    buffer.Length = at; // drop the reserved length prefix
                }
            }
            if (tooLarge == null && buffer.Length > MaxEntityBytes)
                tooLarge = $"{buffer.Length} bytes, more than the {MaxEntityBytes} that fit one reliable message";
            if (tooLarge != null)
            {
                if (_oversized.Add(netId.Value))
                    _log.LogWarning(
                        "Replicated entity {Entity} (NetId {NetId}) can't be sent ({Reason}); it isn't replicated until it shrinks. Raise MaxReliableMessageBytes on the server and clients, or replicate less of it.",
                        fe.Id, netId.Value, tooLarge);
                continue;
            }
            if (_oversized.Count != 0 && _oversized.Remove(netId.Value))
                _log.LogInformation("Replicated entity {Entity} (NetId {NetId}) fits again and is replicated", fe.Id, netId.Value);
            state.AddCopy(netId.Value, mask, buffer.Span, fe.Id);
        }
        if (_oversized.Count != 0) ForgetDeletedOversized();
        state.Sort();
        return state;
    }

    private readonly List<uint> _forget = [];

    /// <summary>Drops warned NetIds whose entity is gone, so the set stays bounded by live replicated entities.</summary>
    private void ForgetDeletedOversized()
    {
        if (_oversized.Count <= _all.Count) return; // cheap check: only scan when it may hold stale ids
        _forget.Clear();
        foreach (var id in _oversized) _forget.Add(id);
        foreach (var fe in _all.Entities)
            if (new Entity(fe).TryGet<NetId>(out var n)) _forget.Remove(n.Value);
        foreach (var id in _forget) _oversized.Remove(id);
    }

    /// <summary>
    /// Encodes the current snapshot for one client into MTU-sized parts, returning how many. The parts are the first
    /// buffers of <see cref="Parts"/> (reused; valid until the next call). <paramref name="inputTick"/> is the client
    /// tick of the newest input command of this client the server has applied (client prediction compares against it).
    /// </summary>
    /// <remarks>
    /// Each entry starts with one varint: the NetId's distance from the previous entry (or the part's <c>lo</c>)
    /// shifted left by 2, plus the <see cref="EntryKind"/>. Slot payloads carry a varint length. A changed component
    /// whose type has a flat field layout is sent as a per-field delta against the baseline (<see cref="AtomDelta"/>).
    /// </remarks>
    public int Encode(ClientReplication client, int maxPartSize, uint inputTick, IRelevanceFilter? filter = null, ConnectionId connection = default,
        bool ownerAlwaysRelevant = true)
    {
        if (client.FirstSeq == 0) client.FirstSeq = _seq;
        var current = _history[_seq % HistorySize];
        var view = client.Relevance[_seq % HistorySize];
        RecordRelevance(view, current, filter, connection, ownerAlwaysRelevant);
        SnapshotState? baseline = null;
        RelevanceRecord? baseView = null;
        if (client.AckedSeq != 0 && _seq - client.AckedSeq < HistorySize)
        {
            var candidate = _history[client.AckedSeq % HistorySize];
            baseView = client.Relevance[client.AckedSeq % HistorySize];
            if (candidate.Seq == client.AckedSeq && baseView.Seq == client.AckedSeq) baseline = candidate;
        }

        foreach (var p in _parts) p.Reset();
        var partCount = 0;
        var part = StartPart(ref partCount, current, baseline, lo: 0, inputTick);
        // Part 0's string definitions count as content: a large entity then starts its own part instead of adding to them.
        var entriesInPart = WriteStringDefinitions(part, client, current.Seq, maxPartSize / 2) > 0 ? 1 : 0;
        uint previous = 0;

        int ci = 0, bi = 0;
        var baseCount = baseline?.Count ?? 0;
        while (ci < current.Count || bi < baseCount)
        {
            // Entities outside the client's view (now, or at the baseline) don't exist for it.
            if (ci < current.Count && !view.Has(ci))
            {
                ci++;
                continue;
            }
            if (bi < baseCount && !baseView!.Has(bi))
            {
                bi++;
                continue;
            }
            _entry.Reset();
            uint id;
            byte kind;
            if (bi >= baseCount || (ci < current.Count && current.Records[ci].NetId < baseline!.Records[bi].NetId))
            {
                ref var r = ref current.Records[ci++];
                id = r.NetId;
                kind = EntryKind.Spawn;
                WriteSpawn(current, r);
            }
            else if (ci >= current.Count || baseline!.Records[bi].NetId < current.Records[ci].NetId)
            {
                id = baseline!.Records[bi++].NetId;
                kind = EntryKind.Despawn;
            }
            else
            {
                ref var r = ref current.Records[ci++];
                ref var b = ref baseline.Records[bi++];
                id = r.NetId;
                kind = WriteUpdate(current, r, baseline, b);
                if (kind == EntryKind.None) continue; // unchanged
            }

            if (entriesInPart > 0 && part.Length + _entry.Length + 5 > maxPartSize)
            {
                FinishPart(part, hi: id);
                part = StartPart(ref partCount, current, baseline, lo: id, inputTick);
                part.Reserve(2).Clear(); // no string definitions: they ride in part 0
                entriesInPart = 0;
                previous = id;
            }
            Varint.Write(part, ((ulong)(id - previous) << 2) | kind);
            previous = id;
            _entry.Span.CopyTo(part.Reserve(_entry.Length));
            entriesInPart++;
        }
        FinishPart(part, hi: 0); // 0 = unbounded

        for (var i = 0; i < partCount; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(_parts[i].Data, CountOffset, 2), (ushort)partCount);
        return partCount;
    }

    /// <summary>Records which records of <paramref name="state"/> are relevant to <paramref name="connection"/>.</summary>
    private void RecordRelevance(RelevanceRecord view, SnapshotState state, IRelevanceFilter? filter, ConnectionId connection,
        bool ownerAlwaysRelevant)
    {
        view.Seq = state.Seq;
        view.All = filter == null;
        if (filter == null) return;
        var words = (state.Count + 63) >> 6;
        if (view.Bits.Length < words) view.Bits = new ulong[Math.Max(words, view.Bits.Length * 2)];
        Array.Clear(view.Bits, 0, words);
        filter.BeginConnection(connection);
        var store = _world.Store;
        for (var i = 0; i < state.Count; i++)
        {
            var entity = new Entity(store.GetEntityById(state.Records[i].EntityId));
            if (entity.IsAlive && ((ownerAlwaysRelevant && entity.TryGet<NetOwner>(out var owner) && owner.Owner == connection)
                                   || filter.IsRelevant(connection, entity)))
                view.Bits[i >> 6] |= 1UL << i;
        }
    }

    private ByteBuffer StartPart(ref int partCount, SnapshotState current, SnapshotState? baseline, uint lo, uint inputTick)
    {
        if (partCount == _parts.Count) _parts.Add(new ByteBuffer());
        var part = _parts[partCount];
        part.Reset();
        var w = new NetWriter(part);
        w.Write(Wire.Snapshot);
        w.Write(current.Seq);
        w.Write((byte)(baseline == null ? 0 : current.Seq - baseline.Seq)); // < HistorySize
        w.Write(current.Tick);
        w.Write((ushort)partCount); // part index
        w.Write((ushort)0);         // part count, patched
        w.Write(lo);
        w.Write(0u);                // hi, patched
        w.Write(inputTick);
        partCount++;
        return part;
    }

    private static void FinishPart(ByteBuffer part, uint hi) =>
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(part.Data, HiOffset, 4), hi);

    private int WriteStringDefinitions(ByteBuffer part, ClientReplication client, uint seq, int budget)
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
        return count;
    }

    /// <summary>A spawn: the slot mask, then every slot as a varint length and its bytes.</summary>
    private void WriteSpawn(SnapshotState state, in EntityRecord r)
    {
        Varint.Write(_entry, r.Mask);
        var block = state.Block(r);
        var pos = 0;
        for (var m = r.Mask; m != 0; m &= m - 1)
        {
            var len = BinaryPrimitives.ReadUInt16LittleEndian(block.Slice(pos, 2));
            Varint.Write(_entry, len);
            block.Slice(pos + 2, len).CopyTo(_entry.Reserve(len));
            pos += 2 + len;
        }
    }

    /// <summary>
    /// Writes an update entry's body and returns its kind, or <see cref="EntryKind.None"/> (writing nothing) if
    /// nothing changed.
    /// </summary>
    private byte WriteUpdate(SnapshotState state, in EntityRecord r, SnapshotState baseline, in EntityRecord b)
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
        if (changed == 0 && removed == 0) return EntryKind.None;

        Varint.Write(_entry, changed);
        if (removed != 0) Varint.Write(_entry, removed);
        var types = _endpoint.ReplicatedTypes;
        for (var m = changed; m != 0; m &= m - 1)
        {
            var slot = System.Numerics.BitOperations.TrailingZeroCount(m);
            Slots.TryGet(r.Mask, block, slot, out var bytes);
            var atoms = slot >= SnapshotState.FirstTypeSlot ? types[slot - SnapshotState.FirstTypeSlot].Atoms : null;
            if (atoms != null && Slots.TryGet(b.Mask, baseBlock, slot, out var before))
            {
                _delta.Reset();
                AtomDelta.Write(atoms, before, bytes, _delta);
                Varint.Write(_entry, (uint)_delta.Length);
                _delta.Span.CopyTo(_entry.Reserve(_delta.Length));
            }
            else
            {
                Varint.Write(_entry, (uint)bytes.Length);
                bytes.CopyTo(_entry.Reserve(bytes.Length));
            }
        }
        return removed != 0 ? EntryKind.UpdateRemoved : EntryKind.Update;
    }
}

/// <summary>Snapshot entry kinds, the low 2 bits of an entry's header varint.</summary>
internal static class EntryKind
{
    public const byte Spawn = 0;

    /// <summary>Changed slots only.</summary>
    public const byte Update = 1;

    public const byte Despawn = 2;

    /// <summary>Changed slots plus a mask of removed ones.</summary>
    public const byte UpdateRemoved = 3;

    /// <summary>Not on the wire: an unchanged entity, which writes no entry.</summary>
    public const byte None = 255;
}

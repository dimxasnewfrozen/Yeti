using System.Numerics;
using Yeti.Assets;
using Yeti.Transforms;

namespace Yeti.Net;

/// <summary>A client-side mirror of one replicated server entity.</summary>
internal sealed class Mirror(uint netId, Entity entity)
{
    public const int SampleCount = 16;

    public readonly uint NetId = netId;
    public readonly Entity Entity = entity;
    public readonly ByteBuffer Data = new();
    public ulong Mask;
    public bool Dirty;
    public int Seen;
    public int ListIndex;

    /// <summary>Client prediction state, created the first time the mirror is <see cref="Predicted"/>.</summary>
    public PredictionState? Prediction;

    /// <summary>The assets the mirror's replicated slots reference now, one entry per use.</summary>
    public List<(int Slot, int AssetId)>? Assets;

    // Transform samples, oldest first, ticks strictly increasing.
    public Transform2D[]? Samples2D;
    public Transform3D[]? Samples3D;
    public readonly double[] Ticks = new double[SampleCount];
    public int Count;

    public void Push(double tick, in Transform2D t)
    {
        Samples2D ??= new Transform2D[SampleCount];
        var i = Reserve(tick);
        Samples2D[i] = t;
    }

    public void Push(double tick, in Transform3D t)
    {
        Samples3D ??= new Transform3D[SampleCount];
        var i = Reserve(tick);
        Samples3D[i] = t;
    }

    private int Reserve(double tick)
    {
        if (Count > 0 && tick <= Ticks[Count - 1]) return Count - 1; // same or older tick: overwrite the newest
        if (Count == SampleCount)
        {
            Array.Copy(Ticks, 1, Ticks, 0, SampleCount - 1);
            if (Samples2D != null) Array.Copy(Samples2D, 1, Samples2D, 0, SampleCount - 1);
            if (Samples3D != null) Array.Copy(Samples3D, 1, Samples3D, 0, SampleCount - 1);
            Count--;
        }
        Ticks[Count] = tick;
        return Count++;
    }
}

/// <summary>The recorded predicted state of one <see cref="Predicted"/> mirror, per fixed tick.</summary>
internal sealed class PredictionState(PredictionRing[] rings, int size)
{
    /// <summary>Ticks recorded, <see cref="NetClientConfig.PredictionHistory"/>, like the input history.</summary>
    public readonly int Size = size;

    /// <summary>The tick recorded at each index (tick % Size); 0 = none (ticks start at 1).</summary>
    public readonly uint[] Ticks = new uint[size];
    public readonly PredictionRing[] Rings = rings;

    /// <summary>Whether prediction is on: the mirror has <see cref="Predicted"/> and has been rewound to the server once.</summary>
    public bool Active;

    /// <summary>A part with this entity's server state arrived this frame.</summary>
    public bool Fresh;

    /// <summary>The client input tick the server had applied in that state.</summary>
    public uint ServerInputTick;

    /// <summary>
    /// During a replay: the server state applied at the rewind is of this later tick, so the entity holds it (it is
    /// re-applied after each replayed tick) until the replay reaches this tick; 0 = not held.
    /// </summary>
    public uint HoldUntil;

    /// <summary>World position before a rewind, to measure the correction.</summary>
    public Vector3 Before;

    /// <summary>The visual correction still to fade out, added to <c>RenderMatrix</c>.</summary>
    public Vector3 Offset;
}

/// <summary>
/// Rebuilds snapshots from their parts, mirrors replicated entities and interpolates their transforms.
/// </summary>
/// <remarks>
/// Parts are applied to the world as they arrive, as long as they aren't older than the newest part applied
/// ("newest state wins"; an older part arriving late only feeds the baseline history). For each part, every entity
/// of its NetId range is reconstructed from the baseline and the part, compared slot by slot with what the mirror
/// last applied, and only changed slots are written. Mirrors in the range that the part doesn't contain are
/// deleted. Only replicated components are written; anything else the game adds to a mirror stays untouched.
/// </remarks>
internal sealed class ClientReplicator
{
    private const int HistorySize = ServerReplicator.HistorySize;
    private const int MaxBuilders = 6;

    private readonly NetClient _client;
    private readonly World _world;
    private readonly AssetServer? _assets;
    private readonly NetClientConfig _config;
    private readonly SnapshotState[] _history = new SnapshotState[HistorySize];
    private readonly Stack<SnapshotState> _pool = new();
    private readonly List<Builder> _builders = new();
    private readonly Stack<Builder> _builderPool = new();
    private readonly Dictionary<uint, Mirror> _mirrors = new();
    private readonly List<Mirror> _mirrorList = new();
    private readonly List<Mirror> _scratch = new();
    private readonly List<string?> _strings = new();
    private readonly Dictionary<(uint, Type), int> _assetIds = new();
    private readonly Dictionary<int, (int Uses, (uint, Type) Key)> _assetUses = new();
    private readonly List<int> _resolved = new();
    private readonly List<(byte[] Data, int Length)> _pending = new();
    private readonly BytePool _bytes = new();
    private readonly FieldReader _reader;
    private readonly ByteBuffer _block = new();
    private readonly FieldReader _peekReader;
    private readonly ByteBuffer _peekBlock = new();
    private readonly List<Mirror> _predicted = new();
    private readonly List<GameSystem> _predictedSystems;
    private int _stamp;
    private int _presizedRecords;
    private int _presizedBytes;
    private uint _newestLiveSeq;

    public ClientReplicator(NetClient client, World world, AssetServer? assets, NetClientConfig config, List<GameSystem> predictedSystems)
    {
        _predictedSystems = predictedSystems;
        _client = client;
        _world = world;
        _assets = assets;
        _config = config;
        for (var i = 0; i < HistorySize; i++) _history[i] = new SnapshotState();
        // Enough states and builders for the most snapshots ever in flight, so loss bursts don't allocate mid-game.
        for (var i = 0; i < MaxBuilders + 1; i++)
        {
            _pool.Push(new SnapshotState());
            _builderPool.Push(new Builder());
        }
        _reader = new FieldReader(ResolveEntity, ResolveAsset);
        _peekReader = new FieldReader(ResolveEntity, PeekAsset);
    }

    /// <summary>The newest snapshot whose parts all arrived; acknowledged to the server.</summary>
    public uint NewestComplete { get; private set; }

    public int MirrorCount => _mirrorList.Count;

    public int SnapshotsCompleted;
    public long SnapshotBytes;
    public int LastSnapshotBytes;
    public int ExtrapolatedFrames;
    public int PredictionCorrections;

    /// <summary>The newest of this client's input ticks the server had applied, per the snapshots applied so far.</summary>
    public uint AckedInputTick;

    public bool TryGetEntity(uint netId, out Entity entity)
    {
        if (_mirrors.TryGetValue(netId, out var m))
        {
            entity = m.Entity;
            return true;
        }
        entity = default;
        return false;
    }

    /// <summary>Queues a snapshot part received in <see cref="Phase.First"/> for <see cref="Apply"/>.</summary>
    public void Enqueue(ReadOnlySpan<byte> packet)
    {
        var copy = _bytes.Rent(packet.Length);
        packet.CopyTo(copy);
        _pending.Add((copy, packet.Length));
    }

    /// <summary>Applies queued parts (PreUpdate). Throws <see cref="InvalidDataException"/> for malformed parts.</summary>
    public void Apply()
    {
        try
        {
            foreach (var (data, length) in _pending)
                ApplyPart(data, length);
        }
        finally
        {
            foreach (var (data, _) in _pending)
                _bytes.Return(data);
            _pending.Clear();
        }
    }

    /// <summary>Deletes every mirror and forgets all snapshots (on disconnect).</summary>
    public void Reset()
    {
        foreach (var m in _mirrorList)
            if (m.Entity.IsAlive) m.Entity.Delete();
        if (_assets != null)
            foreach (var id in _assetUses.Keys)
                _assets.Release(id);
        _assetUses.Clear();
        _mirrors.Clear();
        _mirrorList.Clear();
        foreach (var b in _builders) Release(b);
        _builders.Clear();
        foreach (var h in _history) h.Clear();
        _strings.Clear();
        _assetIds.Clear();
        foreach (var (data, _) in _pending) _bytes.Return(data);
        _pending.Clear();
        NewestComplete = 0;
        _newestLiveSeq = 0;
        AckedInputTick = 0;
        _predicted.Clear();
    }

    /// <summary>Re-evaluates <see cref="LocallyOwned"/> on every mirror (after the client learns its id).</summary>
    public void RefreshOwnership()
    {
        foreach (var m in _mirrorList)
            UpdateOwnership(m.Entity);
    }

    private void ApplyPart(byte[] data, int length)
    {
        var r = new NetReader(new ReadOnlySpan<byte>(data, 0, length));
        r.ReadUInt16(); // Wire.Snapshot
        var seq = r.ReadUInt32();
        var baseDistance = r.ReadByte();
        var tick = r.ReadUInt32();
        var partIndex = r.ReadUInt16();
        var partCount = r.ReadUInt16();
        var lo = r.ReadUInt32();
        var hi = r.ReadUInt32();
        var inputTick = r.ReadUInt32();
        if (partCount == 0 || partIndex >= partCount) throw new InvalidDataException("Bad snapshot part header.");
        if (baseDistance >= HistorySize || baseDistance > seq) throw new InvalidDataException("Bad snapshot baseline.");
        var baseSeq = baseDistance == 0 ? 0 : seq - baseDistance;

        // Too old to matter, or already complete.
        if (NewestComplete >= seq && (NewestComplete - seq >= HistorySize || _history[seq % HistorySize].Seq == seq)) return;

        SnapshotState? baseline = null;
        if (baseSeq != 0)
        {
            baseline = _history[baseSeq % HistorySize];
            if (baseline.Seq != baseSeq) return; // baseline no longer kept: the server will send a newer delta
        }

        var defs = r.ReadUInt16();
        for (var i = 0; i < defs; i++)
        {
            var index = (int)ReadVar(ref r);
            var s = r.ReadString();
            while (_strings.Count <= index) _strings.Add(null);
            _strings[index] = s;
        }

        var builder = GetBuilder(seq, baseSeq, tick, partCount);
        if (builder == null || builder.Received[partIndex]) return;
        var state = builder.State;
        var first = state.Count;
        var types = _client.ReplicatedTypes;

        // Merge the baseline's records of [lo, hi) with the part's entries.
        var bi = baseline?.LowerBound(lo) ?? 0;
        var baseEnd = baseline == null ? 0 : hi == 0 ? baseline.Count : baseline.LowerBound(hi);
        ulong previous = lo;
        var firstEntry = true;
        while (r.Remaining > 0)
        {
            var header = ReadVar(ref r);
            var kind = (byte)(header & 3);
            var gap = header >> 2;
            if ((gap == 0 && !firstEntry) || previous + gap > uint.MaxValue) throw new InvalidDataException("Snapshot entries out of order.");
            var id = (uint)(previous + gap);
            previous = id;
            firstEntry = false;
            if (id < lo || (hi != 0 && id >= hi)) throw new InvalidDataException("Snapshot entry outside its part's range.");
            while (bi < baseEnd && baseline!.Records[bi].NetId < id)
                CopyRecord(state, baseline, baseline.Records[bi++]);
            var hasBase = bi < baseEnd && baseline!.Records[bi].NetId == id;
            switch (kind)
            {
                case EntryKind.Spawn:
                {
                    var mask = ReadVar(ref r);
                    var start = state.Data.Length;
                    for (var m = mask; m != 0; m &= m - 1)
                        Slots.Write(state.Data, ReadSlot(ref r));
                    state.Add(id, mask, start, state.Data.Length - start);
                    if (hasBase) bi++;
                    break;
                }
                case EntryKind.Update or EntryKind.UpdateRemoved:
                {
                    if (!hasBase) throw new InvalidDataException($"Snapshot update for entity {id}, which the baseline doesn't have.");
                    ref var b = ref baseline!.Records[bi++];
                    var changed = ReadVar(ref r);
                    var removed = kind == EntryKind.UpdateRemoved ? ReadVar(ref r) : 0;
                    var mask = (b.Mask & ~removed) | changed;
                    var start = state.Data.Length;
                    var baseBlock = baseline.Block(b);
                    for (var m = mask; m != 0; m &= m - 1)
                    {
                        var slot = BitOperations.TrailingZeroCount(m);
                        var inBase = Slots.TryGet(b.Mask, baseBlock, slot, out var before);
                        if ((changed & (1UL << slot)) == 0)
                        {
                            Slots.Write(state.Data, before);
                            continue;
                        }
                        var payload = ReadSlot(ref r);
                        var typeIndex = slot - SnapshotState.FirstTypeSlot;
                        var atoms = typeIndex >= 0 && typeIndex < types.Count ? types[typeIndex].Atoms : null;
                        if (atoms != null && inBase)
                        {
                            var at = Slots.Begin(state.Data);
                            AtomDelta.Apply(atoms, before, payload, state.Data);
                            Slots.End(state.Data, at);
                        }
                        else
                        {
                            Slots.Write(state.Data, payload);
                        }
                    }
                    state.Add(id, mask, start, state.Data.Length - start);
                    break;
                }
                default: // Despawn
                    if (hasBase) bi++;
                    break;
            }
        }
        while (bi < baseEnd)
            CopyRecord(state, baseline!, baseline!.Records[bi++]);

        builder.Received[partIndex] = true;
        builder.ReceivedCount++;
        builder.Bytes += length;

        if (seq >= _newestLiveSeq)
        {
            _newestLiveSeq = seq;
            AckedInputTick = Math.Max(AckedInputTick, inputTick);
            ApplyLive(state, first, lo, hi, tick, inputTick);
        }

        if (builder.ReceivedCount == builder.PartCount)
            Complete(builder);
    }

    private static ReadOnlySpan<byte> ReadSlot(ref NetReader r)
    {
        var length = ReadVar(ref r);
        if (length > ushort.MaxValue) throw new InvalidDataException("Snapshot slot too long.");
        return r.ReadBytes((int)length);
    }

    private static ulong ReadVar(ref NetReader r)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            var b = r.ReadByte();
            value |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) return value;
        }
        throw new InvalidDataException("Bad varint.");
    }

    private static void CopyRecord(SnapshotState to, SnapshotState from, in EntityRecord r) =>
        to.AddCopy(r.NetId, r.Mask, from.Block(r));

    private Builder? GetBuilder(uint seq, uint baseSeq, uint tick, int partCount)
    {
        foreach (var b in _builders)
        {
            if (b.State.Seq != seq) continue;
            if (b.BaseSeq != baseSeq || b.PartCount != partCount) return null; // inconsistent; ignore
            return b;
        }
        if (_builders.Count == MaxBuilders)
        {
            // Evict the oldest incomplete snapshot.
            var oldest = 0;
            for (var i = 1; i < _builders.Count; i++)
                if (_builders[i].State.Seq < _builders[oldest].State.Seq) oldest = i;
            Release(_builders[oldest]);
            _builders.RemoveAt(oldest);
        }
        var state = _pool.Count > 0 ? _pool.Pop() : new SnapshotState();
        state.Clear();
        state.Seq = seq;
        state.Tick = tick;
        var builder = _builderPool.Count > 0 ? _builderPool.Pop() : new Builder();
        builder.Reset(state, baseSeq, partCount);
        _builders.Add(builder);
        return builder;
    }

    private void Complete(Builder builder)
    {
        _builders.Remove(builder);
        var state = builder.State;
        _builderPool.Push(builder);
        state.Sort();
        var slot = state.Seq % HistorySize;
        _pool.Push(_history[slot]);
        _history[slot] = state;
        if (state.Seq > NewestComplete) NewestComplete = state.Seq;
        Presize(state);
        SnapshotsCompleted++;
        SnapshotBytes += builder.Bytes;
        LastSnapshotBytes = builder.Bytes;
        // Drop builders that can no longer complete usefully.
        for (var i = _builders.Count - 1; i >= 0; i--)
        {
            if (_builders[i].State.Seq < NewestComplete)
            {
                Release(_builders[i]);
                _builders.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// Grows every snapshot state (history, pool, builders) to the size of the world plus headroom when a completed
    /// snapshot outgrows them. Without it, a state that has never been used can sit deep in the pool and grow to
    /// world size in the middle of a session (a loss burst needing many builders at once). Now that happens in one
    /// go on the first complete snapshot, and again only when the world grows past the headroom.
    /// </summary>
    private void Presize(SnapshotState state)
    {
        if (state.Count <= _presizedRecords && state.Data.Length <= _presizedBytes) return;
        _presizedRecords = Math.Max(_presizedRecords, state.Count + state.Count / 2 + 16);
        _presizedBytes = Math.Max(_presizedBytes, state.Data.Length + state.Data.Length / 2 + 256);
        foreach (var h in _history) h.EnsureCapacity(_presizedRecords, _presizedBytes);
        foreach (var p in _pool) p.EnsureCapacity(_presizedRecords, _presizedBytes);
        foreach (var b in _builders) b.State.EnsureCapacity(_presizedRecords, _presizedBytes);
    }

    private void ApplyLive(SnapshotState state, int first, uint lo, uint hi, uint tick, uint inputTick)
    {
        _stamp++;
        // Pass 1: make sure every entity exists, so entity references inside this part resolve.
        for (var i = first; i < state.Count; i++)
        {
            ref var r = ref state.Records[i];
            if (!_mirrors.TryGetValue(r.NetId, out var m))
            {
                var entity = _world.CreateEntity(new NetId { Value = r.NetId });
                m = new Mirror(r.NetId, entity) { ListIndex = _mirrorList.Count };
                _mirrors.Add(r.NetId, m);
                _mirrorList.Add(m);
            }
            m.Seen = _stamp;
        }
        // Pass 2: apply changed slots.
        for (var i = first; i < state.Count; i++)
        {
            ref var r = ref state.Records[i];
            ApplyMirror(_mirrors[r.NetId], r.Mask, state.Block(r), tick, inputTick);
        }
        // Despawn mirrors of this range that the part no longer has.
        _scratch.Clear();
        foreach (var m in _mirrorList)
            if (m.Seen != _stamp && m.NetId >= lo && (hi == 0 || m.NetId < hi))
                _scratch.Add(m);
        foreach (var m in _scratch)
            Despawn(m);
    }

    private void Despawn(Mirror m)
    {
        _mirrors.Remove(m.NetId);
        var last = _mirrorList[^1];
        _mirrorList[m.ListIndex] = last;
        last.ListIndex = m.ListIndex;
        _mirrorList.RemoveAt(_mirrorList.Count - 1);
        if (m.Entity.IsAlive) m.Entity.Delete();
        ReleaseAssets(m, slot: -1);
    }

    private void ApplyMirror(Mirror m, ulong mask, ReadOnlySpan<byte> block, uint tick, uint inputTick)
    {
        var entity = m.Entity;
        if (!entity.IsAlive) return; // the game deleted the mirror; leave it gone
        var force = m.Dirty;
        // A predicted entity's replicated components belong to the prediction: the server state is only kept (in
        // m.Data) for Reconcile, which compares it and writes it on a rewind. Components it lacks are still added.
        var predicted = m.Prediction is { Active: true } && entity.HasTag<Predicted>();
        _reader.Unresolved = false;
        var oldBlock = m.Data.Span;
        var types = _client.ReplicatedTypes;

        for (var all = mask | m.Mask; all != 0; all &= all - 1)
        {
            var slot = BitOperations.TrailingZeroCount(all);
            var inNew = Slots.TryGet(mask, block, slot, out var now);
            var inOld = Slots.TryGet(m.Mask, oldBlock, slot, out var before);
            var type = slot >= SnapshotState.FirstTypeSlot ? types[slot - SnapshotState.FirstTypeSlot] : null;
            var isTransform = type is ReplicatedType<Transform2D> or ReplicatedType<Transform3D>;

            if (!inNew)
            {
                RemoveSlot(m, slot, type);
                if (slot == SnapshotState.OwnerSlot) predicted = Repredict(m, predicted, ref force);
                continue;
            }
            if (slot == SnapshotState.OwnerSlot)
            {
                // The owner slot comes before every component slot: apply it first, then decide whether this entity's
                // components belong to the prediction, so an ownership change takes effect in this same snapshot.
                if (force || !inOld || !now.SequenceEqual(before)) ApplySlot(m, slot, type, now);
                predicted = Repredict(m, predicted, ref force);
                continue;
            }
            if (predicted && type != null && type.IsPresent(entity)) continue;
            if (isTransform)
            {
                // Always sample, changed or not, so interpolation knows the entity held still.
                PushTransform(m, type!, now, tick);
                continue;
            }
            if (!force && inOld && now.SequenceEqual(before)) continue;
            ApplySlot(m, slot, type, now);
        }

        m.Data.Reset();
        block.CopyTo(m.Data.Reserve(block.Length)); // block lives in a snapshot state, never in m.Data
        m.Mask = mask;
        m.Dirty = _reader.Unresolved;
        if (predicted)
        {
            m.Prediction!.Fresh = true;
            m.Prediction.ServerInputTick = inputTick;
            m.Count = 0; // no interpolation samples while predicted
        }
    }

    /// <summary>
    /// Whether the mirror's components still belong to the prediction after its owner slot changed (the ownership
    /// update may add or remove <see cref="Predicted"/>). An entity that stops being predicted takes every server
    /// value from here on (<paramref name="force"/>), since its components hold predicted values, not the last server
    /// state. One that starts being predicted is activated by the next reconcile, from this state.
    /// </summary>
    private static bool Repredict(Mirror m, bool wasPredicted, ref bool force)
    {
        var predicted = m.Prediction is { Active: true } && m.Entity.HasTag<Predicted>();
        if (wasPredicted && !predicted) force = true;
        return predicted;
    }

    private void ApplySlot(Mirror m, int slot, ReplicatedType? type, ReadOnlySpan<byte> bytes)
    {
        var entity = m.Entity;
        BeginRead(bytes);
        switch (slot)
        {
            case SnapshotState.ParentSlot:
            {
                var parentId = _reader.ReadVarUInt();
                if (_mirrors.TryGetValue(parentId, out var parent) && parent.Entity.IsAlive)
                {
                    if (entity.Parent != parent.Entity) parent.Entity.AddChild(entity);
                }
                else
                {
                    _reader.Unresolved = true;
                }
                break;
            }
            case SnapshotState.OwnerSlot:
                var owner = new NetOwner(new ConnectionId(_reader.ReadInt32()));
                if (entity.Has<NetOwner>()) entity.Get<NetOwner>() = owner;
                else entity.Add(owner);
                UpdateOwnership(entity);
                break;
            default:
                _resolved.Clear();
                try
                {
                    type!.Apply(entity, _reader);
                }
                finally
                {
                    // Take the new references before dropping the old ones, so an asset both use stays loaded.
                    foreach (var id in _resolved) AcquireAsset(m, slot, id);
                    ReleaseAssets(m, slot, keepLast: _resolved.Count);
                }
                break;
        }
    }

    private void RemoveSlot(Mirror m, int slot, ReplicatedType? type)
    {
        var entity = m.Entity;
        switch (slot)
        {
            case SnapshotState.ParentSlot:
                var parent = entity.Parent;
                if (parent.IsAlive) parent.RemoveChild(entity);
                break;
            case SnapshotState.OwnerSlot:
                entity.Remove<NetOwner>();
                entity.RemoveTag<LocallyOwned>();
                break;
            default:
                type!.Remove(entity);
                ReleaseAssets(m, slot);
                if (type is ReplicatedType<Transform2D>) m.Samples2D = null;
                if (type is ReplicatedType<Transform3D>) m.Samples3D = null;
                if (m.Samples2D == null && m.Samples3D == null) m.Count = 0;
                break;
        }
    }

    private void PushTransform(Mirror m, ReplicatedType type, ReadOnlySpan<byte> bytes, uint tick)
    {
        var entity = m.Entity;
        BeginRead(bytes);
        if (type is ReplicatedType<Transform2D> t2D)
        {
            var t = Transform2D.Identity;
            t2D.Decode(_reader, ref t);
            if (!entity.Has<Transform2D>()) entity.Add(t); // spawn: appear at the first sample
            m.Push(tick, t);
        }
        else
        {
            var t = Transform3D.Identity;
            ((ReplicatedType<Transform3D>)type).Decode(_reader, ref t);
            if (!entity.Has<Transform3D>()) entity.Add(t);
            m.Push(tick, t);
        }
    }

    private void BeginRead(ReadOnlySpan<byte> bytes)
    {
        // FieldReader works on arrays; slot spans point into snapshot or mirror buffers, so copy to a scratch array.
        _block.Reset();
        bytes.CopyTo(_block.Reserve(bytes.Length));
        _reader.Reset(_block.Data, 0, bytes.Length);
    }

    private void UpdateOwnership(Entity entity)
    {
        var mine = _client.ConnectionId.IsClient && entity.TryGet<NetOwner>(out var o) && o.Owner == _client.ConnectionId;
        if (mine) entity.AddTag<LocallyOwned>();
        else entity.RemoveTag<LocallyOwned>();
        if (_config.PredictOwned)
        {
            if (mine) entity.AddTag<Predicted>();
            else entity.RemoveTag<Predicted>();
        }
    }

    private Entity ResolveEntity(uint netId) =>
        _mirrors.TryGetValue(netId, out var m) ? m.Entity : default;

    /// <summary>Resolves a replicated asset-path index to a loaded asset of <paramref name="assetType"/>.</summary>
    /// <remarks>
    /// Asset references: the client holds one <see cref="AssetServer"/> reference per asset while any mirror slot
    /// uses it, counting uses itself (<see cref="_assetUses"/>), so entities sharing a path share the reference and
    /// the asset unloads when the last one despawns, drops the slot, or changes to another asset, or on disconnect.
    /// </remarks>
    private int ResolveAsset(uint index, Type assetType)
    {
        if (index >= _strings.Count || _strings[(int)index] is not { } path) return -1;
        if (_assets == null || !_assets.HasLoader(assetType)) return 0;
        if (!_assetIds.TryGetValue((index, assetType), out var id))
        {
            id = _assets.Load(assetType, path); // the client's one reference, dropped when the last use goes
            if (_assetUses.ContainsKey(id))
                _assets.Release(id); // another string resolved to the same asset: it already holds the reference
            else
            {
                _assetIds.Add((index, assetType), id);
                _assetUses.Add(id, (0, (index, assetType)));
            }
        }
        _resolved.Add(id);
        return id;
    }

    private void AcquireAsset(Mirror m, int slot, int id)
    {
        if (!_assetUses.TryGetValue(id, out var use)) return;
        _assetUses[id] = (use.Uses + 1, use.Key);
        (m.Assets ??= new List<(int, int)>()).Add((slot, id));
    }

    /// <summary>
    /// Drops the mirror's uses of <paramref name="slot"/> (every slot if -1), except the last
    /// <paramref name="keepLast"/> entries (just acquired).
    /// </summary>
    private void ReleaseAssets(Mirror m, int slot, int keepLast = 0)
    {
        if (m.Assets is not { Count: > 0 } list) return;
        var end = list.Count - keepLast;
        for (var i = end - 1; i >= 0; i--)
        {
            var (s, id) = list[i];
            if (slot != -1 && s != slot) continue;
            list.RemoveAt(i);
            if (!_assetUses.TryGetValue(id, out var use)) continue;
            if (use.Uses > 1)
            {
                _assetUses[id] = (use.Uses - 1, use.Key);
                continue;
            }
            _assetUses.Remove(id);
            _assetIds.Remove(use.Key);
            _assets!.Release(id);
        }
    }

    /// <summary>
    /// Writes interpolated transforms (PreUpdate, after <see cref="Apply"/>) for render tick
    /// <paramref name="renderTick"/>. Transform and previous transform are both set, like Teleport, so the
    /// engine's fixed-step interpolation reproduces the value exactly.
    /// </summary>
    public void Interpolate(double renderTick, double maxExtrapolationTicks, float snapDistance)
    {
        var extrapolated = false;
        foreach (var m in _mirrorList)
        {
            if (m.Count == 0 || !m.Entity.IsAlive || m.Prediction is { Active: true }) continue;
            var count = m.Count;
            int a, b;
            double t;
            // Two samples around the render tick: before the first, hold it; past the last, extrapolate from the last two.
            if (count == 1 || renderTick <= m.Ticks[0])
            {
                a = b = renderTick <= m.Ticks[0] ? 0 : count - 1;
                t = 0;
            }
            else if (renderTick >= m.Ticks[count - 1])
            {
                a = count - 2;
                b = count - 1;
                var over = Math.Min(renderTick - m.Ticks[b], maxExtrapolationTicks);
                if (over > 1e-6) extrapolated = true;
                t = (m.Ticks[b] - m.Ticks[a] + over) / (m.Ticks[b] - m.Ticks[a]);
            }
            else
            {
                b = 1;
                while (m.Ticks[b] < renderTick) b++;
                a = b - 1;
                t = (renderTick - m.Ticks[a]) / (m.Ticks[b] - m.Ticks[a]);
            }
            var tf = (float)t;

            if (m.Samples2D != null && m.Entity.Has<Transform2D>())
            {
                ref readonly var sa = ref m.Samples2D[a];
                ref readonly var sb = ref m.Samples2D[b];
                Transform2D v;
                if (snapDistance > 0 && Vector2.Distance(sa.Position, sb.Position) > snapDistance)
                    v = tf < 1 && renderTick < m.Ticks[b] ? sa : sb;
                else
                    v = new Transform2D(
                        Vector2.Lerp(sa.Position, sb.Position, tf),
                        sa.Rotation + WrapAngle(sb.Rotation - sa.Rotation) * tf,
                        Vector2.Lerp(sa.Scale, sb.Scale, tf));
                m.Entity.Get<Transform2D>() = v;
                if (m.Entity.Has<PreviousTransform2D>()) m.Entity.Get<PreviousTransform2D>().Value = v;
            }
            if (m.Samples3D != null && m.Entity.Has<Transform3D>())
            {
                ref readonly var sa = ref m.Samples3D[a];
                ref readonly var sb = ref m.Samples3D[b];
                Transform3D v;
                if (snapDistance > 0 && Vector3.Distance(sa.Position, sb.Position) > snapDistance)
                    v = tf < 1 && renderTick < m.Ticks[b] ? sa : sb;
                else
                {
                    v = sa;
                    v.Position = Vector3.Lerp(sa.Position, sb.Position, tf);
                    v.Rotation = tf <= 1 ? Quaternion.Slerp(sa.Rotation, sb.Rotation, tf) : sb.Rotation;
                    v.Scale = Vector3.Lerp(sa.Scale, sb.Scale, tf);
                }
                m.Entity.Get<Transform3D>() = v;
                if (m.Entity.Has<PreviousTransform3D>()) m.Entity.Get<PreviousTransform3D>().Value = v;
            }
        }
        if (extrapolated) ExtrapolatedFrames++;
    }

    /// <summary>
    /// Client prediction, PreUpdate after <see cref="Apply"/> and before <see cref="Interpolate"/>. Activates newly
    /// <see cref="Predicted"/> mirrors (from the newest server state), then checks the server states that arrived this
    /// frame against the recorded prediction of the same input tick. On a mismatch it rewinds every predicted entity
    /// to that tick and replays the recorded commands up to <c>now</c> (the last simulated <c>Time.FixedTick</c>)
    /// through the predicted systems.
    /// </summary>
    public void Reconcile(uint now, float fixedDelta, float tolerance, float snapDistance, bool smooth)
    {
        _predicted.Clear();
        foreach (var m in _mirrorList)
        {
            if (m.Entity.IsAlive && m.Entity.HasTag<Predicted>()) _predicted.Add(m);
            else if (m.Prediction is { Active: true } off) Deactivate(off);
        }
        if (_predicted.Count == 0) return;

        foreach (var m in _predicted)
        {
            var p = m.Prediction ??= CreatePrediction();
            if (p.Active) continue;
            // Start from the newest server state; the first comparison then rewinds and replays to the present.
            EnableInterpolation(m.Entity);
            ApplyServerState(m);
            SnapPrevious(m.Entity);
            Array.Clear(p.Ticks);
            p.Offset = default;
            p.Fresh = false;
            p.Active = true;
            m.Count = 0;
        }

        var any = false;
        var diverged = false;
        var from = uint.MaxValue;
        foreach (var m in _predicted)
        {
            var p = m.Prediction!;
            if (!p.Fresh) continue;
            p.Fresh = false;
            any = true;
            var a = p.ServerInputTick;
            from = Math.Min(from, a);
            if (diverged) continue;
            diverged = a == 0 || a > now || now - a >= (uint)p.Size || p.Ticks[a % (uint)p.Size] != a
                || !Matches(m, p, (int)(a % (uint)p.Size), tolerance);
        }
        if (!any || !diverged) return;
        PredictionCorrections++;

        // Rewind: to the server's state where it is of tick `from` or later, otherwise to the recorded prediction of
        // `from`. Tick 0 is never recorded (ticks start at 1; an empty ring reads as tick 0), so it always takes the
        // server state. An entity whose newest server state is of a later ServerInputTick (its part came from a newer
        // snapshot than another entity's, or it has no record of `from`) takes that state, which may be the very one
        // that diverged, and holds it until the replay reaches its tick, only advancing from there. Restoring its own
        // prediction of `from` instead would replay the divergence and need a second correction.
        var size = (uint)_config.PredictionHistory;
        var index = (int)(from % size);
        foreach (var m in _predicted)
        {
            var p = m.Prediction!;
            p.Before = WorldPositionOf(m.Entity);
            p.HoldUntil = 0;
            if (from == 0 || p.ServerInputTick >= from || p.Ticks[index] != from)
            {
                ApplyServerState(m);
                if (p.ServerInputTick > from) p.HoldUntil = p.ServerInputTick;
            }
            else
            {
                foreach (var ring in p.Rings)
                    ring.Restore(m.Entity, index);
            }
        }

        var inputs = _client.InputTypes;
        var replay = from != 0 && from <= now && now - from < size;
        for (var t = from + 1; replay && t <= now; t++)
            foreach (var input in inputs)
                replay &= input.HasTick(t);
        if (replay)
        {
            foreach (var m in _predicted)
                if (m.Prediction!.HoldUntil == 0) Save(m, from);
            foreach (var input in inputs) input.BeginReplay();
            _client.IsReplaying = true;
            try
            {
                for (var t = from + 1; t <= now; t++)
                {
                    _client.ReplayTick = t;
                    foreach (var input in inputs) input.ReplayTick(t);
                    foreach (var m in _predicted) SnapPrevious(m.Entity); // what the fixed-step transform snapshot does
                    foreach (var system in _predictedSystems)
                        if (system.Enabled) system.Run(fixedDelta);
                    foreach (var m in _predicted)
                    {
                        var p = m.Prediction!;
                        if (p.HoldUntil >= t)
                        {
                            // Not at its server state's tick yet: undo this tick's simulation; record it only on that tick.
                            if (m.Entity.IsAlive) ApplyServerState(m);
                            if (p.HoldUntil != t) continue;
                        }
                        if (m.Entity.IsAlive) Save(m, t);
                    }
                }
            }
            finally
            {
                _client.IsReplaying = false;
                _client.ReplayTick = 0;
                foreach (var input in inputs) input.EndReplay();
                foreach (var m in _predicted) m.Prediction!.HoldUntil = 0;
            }
        }
        else
        {
            // Too far back (or before the server applied any command): take the server's state as the present.
            foreach (var m in _predicted)
            {
                Array.Clear(m.Prediction!.Ticks);
                SnapPrevious(m.Entity);
            }
        }

        // Hide the jump: the rendered position keeps where it was and slides to the corrected one.
        foreach (var m in _predicted)
        {
            var p = m.Prediction!;
            if (!m.Entity.IsAlive) continue;
            p.Offset += p.Before - WorldPositionOf(m.Entity);
            if (!smooth || (snapDistance > 0 && p.Offset.Length() > snapDistance)) p.Offset = default;
        }
    }

    /// <summary>FixedUpdate, last: records every predicted entity's replicated components for <paramref name="tick"/>.</summary>
    public void SavePredicted(uint tick)
    {
        foreach (var m in _predicted)
            if (m.Prediction is { Active: true } && m.Entity.IsAlive && m.Entity.HasTag<Predicted>())
                Save(m, tick);
    }

    /// <summary>
    /// PostUpdate, right after transform propagation: adds each predicted entity's remaining correction offset to its
    /// <c>RenderMatrix</c> (and its descendants'), then decays it with time constant <paramref name="smoothing"/>.
    /// </summary>
    public void SmoothCorrections(float delta, double smoothing)
    {
        if (_predicted.Count == 0) return;
        var decay = smoothing > 0 ? (float)Math.Exp(-delta / smoothing) : 0f;
        foreach (var m in _predicted)
        {
            if (m.Prediction is not { Active: true } p || p.Offset == default || !m.Entity.IsAlive) continue;
            OffsetRender(m.Entity, p.Offset);
            p.Offset *= decay;
            if (p.Offset.LengthSquared() < 1e-8f) p.Offset = default;
        }
    }

    private static void OffsetRender(Entity entity, Vector3 offset)
    {
        if (entity.Has<RenderMatrix>())
        {
            ref var render = ref entity.Get<RenderMatrix>().Value;
            render.M41 += offset.X;
            render.M42 += offset.Y;
            render.M43 += offset.Z;
        }
        var children = entity.Children;
        for (var i = 0; i < children.Count; i++)
            OffsetRender(children[i], offset);
    }

    private PredictionState CreatePrediction()
    {
        var types = _client.ReplicatedTypes;
        var rings = new PredictionRing[types.Count];
        for (var i = 0; i < rings.Length; i++) rings[i] = types[i].CreateRing(_config.PredictionHistory);
        return new PredictionState(rings, _config.PredictionHistory);
    }

    private static void Deactivate(PredictionState p)
    {
        p.Active = false;
        p.Fresh = false;
        p.Offset = default;
        Array.Clear(p.Ticks);
    }

    private static void Save(Mirror m, uint tick)
    {
        var p = m.Prediction!;
        var index = (int)(tick % (uint)p.Size);
        p.Ticks[index] = tick;
        foreach (var ring in p.Rings) ring.Save(m.Entity, index);
    }

    /// <summary>Whether the mirror's newest server state agrees with the prediction recorded at <paramref name="index"/>.</summary>
    private bool Matches(Mirror m, PredictionState p, int index, float tolerance)
    {
        var types = _client.ReplicatedTypes;
        for (var i = 0; i < types.Count; i++)
        {
            FieldReader? server = null;
            if (Slots.TryGet(m.Mask, m.Data.Span, types[i].Slot, out var bytes))
            {
                _peekBlock.Reset();
                bytes.CopyTo(_peekBlock.Reserve(bytes.Length));
                _peekReader.Reset(_peekBlock.Data, 0, bytes.Length);
                server = _peekReader;
            }
            if (!p.Rings[i].Matches(index, server, tolerance)) return false;
        }
        return true;
    }

    /// <summary>Writes the mirror's newest server state into its replicated components.</summary>
    private void ApplyServerState(Mirror m)
    {
        var types = _client.ReplicatedTypes;
        for (var i = 0; i < types.Count; i++)
        {
            var slot = types[i].Slot;
            if (Slots.TryGet(m.Mask, m.Data.Span, slot, out var bytes))
                ApplySlot(m, slot, types[i], bytes);
        }
    }

    private static void EnableInterpolation(Entity e)
    {
        if (e.TryGet<Transform3D>(out var t3) && !e.Has<PreviousTransform3D>()) e.Add(new PreviousTransform3D { Value = t3 });
        if (e.TryGet<Transform2D>(out var t2) && !e.Has<PreviousTransform2D>()) e.Add(new PreviousTransform2D { Value = t2 });
    }

    private static void SnapPrevious(Entity e)
    {
        if (e.Has<PreviousTransform3D>() && e.TryGet<Transform3D>(out var t3)) e.Get<PreviousTransform3D>().Value = t3;
        if (e.Has<PreviousTransform2D>() && e.TryGet<Transform2D>(out var t2)) e.Get<PreviousTransform2D>().Value = t2;
    }

    /// <summary>
    /// The entity's position in world space: its local position through its parent's <see cref="WorldMatrix"/> (as of
    /// the last transform propagation; the parent's own correction isn't in it). The smoothing offset is added to world
    /// matrices, so it must be in world space too. A predicted child of a predicted parent then gets only its own local
    /// correction in its offset, and inherits the parent's through <see cref="OffsetRender"/>, so nothing is applied
    /// twice.
    /// </summary>
    private static Vector3 WorldPositionOf(Entity e)
    {
        var local = e.TryGet<Transform3D>(out var t3) ? t3.Position
            : e.TryGet<Transform2D>(out var t2) ? new Vector3(t2.Position, 0)
            : default;
        var parent = e.Parent;
        return parent.IsAlive && parent.TryGet<WorldMatrix>(out var world) ? Vector3.Transform(local, world.Value) : local;
    }

    /// <summary>Asset resolution for comparisons: only assets already loaded, never loading or counting a use.</summary>
    private int PeekAsset(uint index, Type assetType) => _assetIds.TryGetValue((index, assetType), out var id) ? id : 0;

    private static float WrapAngle(float a)
    {
        a %= MathF.Tau;
        if (a > MathF.PI) a -= MathF.Tau;
        else if (a < -MathF.PI) a += MathF.Tau;
        return a;
    }

    private void Release(Builder b)
    {
        _pool.Push(b.State);
        _builderPool.Push(b);
    }

    /// <summary>A snapshot being assembled from its parts. Pooled.</summary>
    private sealed class Builder
    {
        public SnapshotState State = null!;
        public uint BaseSeq;
        public int PartCount;
        public bool[] Received = new bool[4];
        public int ReceivedCount;
        public int Bytes;

        public void Reset(SnapshotState state, uint baseSeq, int partCount)
        {
            State = state;
            BaseSeq = baseSeq;
            PartCount = partCount;
            if (Received.Length < partCount) Received = new bool[Math.Max(partCount, Received.Length * 2)];
            Array.Clear(Received, 0, partCount);
            ReceivedCount = 0;
            Bytes = 0;
        }
    }
}

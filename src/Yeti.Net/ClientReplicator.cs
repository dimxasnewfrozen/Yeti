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
    private int _stamp;
    private int _presizedRecords;
    private int _presizedBytes;
    private uint _newestLiveSeq;

    public ClientReplicator(NetClient client, World world, AssetServer? assets, NetClientConfig config)
    {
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
    }

    /// <summary>The newest snapshot whose parts all arrived; acknowledged to the server.</summary>
    public uint NewestComplete { get; private set; }

    public int MirrorCount => _mirrorList.Count;

    public int SnapshotsCompleted;
    public long SnapshotBytes;
    public int LastSnapshotBytes;
    public int ExtrapolatedFrames;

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
        var baseSeq = r.ReadUInt32();
        var tick = r.ReadUInt32();
        var partIndex = r.ReadUInt16();
        var partCount = r.ReadUInt16();
        var lo = r.ReadUInt32();
        var hi = r.ReadUInt32();
        if (partCount == 0 || partIndex >= partCount) throw new InvalidDataException("Bad snapshot part header.");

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

        // Merge the baseline's records of [lo, hi) with the part's entries.
        var bi = baseline?.LowerBound(lo) ?? 0;
        var baseEnd = baseline == null ? 0 : hi == 0 ? baseline.Count : baseline.LowerBound(hi);
        while (r.Remaining > 0)
        {
            var id = (uint)ReadVar(ref r);
            var kind = r.ReadByte();
            if (id < lo || (hi != 0 && id >= hi)) throw new InvalidDataException("Snapshot entry outside its part's range.");
            while (bi < baseEnd && baseline!.Records[bi].NetId < id)
                CopyRecord(state, baseline, baseline.Records[bi++]);
            var hasBase = bi < baseEnd && baseline!.Records[bi].NetId == id;
            switch (kind)
            {
                case EntryKind.Spawn:
                {
                    var mask = ReadVar(ref r);
                    var rest = Rest(data, length, r.Remaining);
                    var len = Slots.BlockLength(mask, rest);
                    state.AddCopy(id, mask, rest[..len]);
                    r.ReadBytes(len);
                    if (hasBase) bi++;
                    break;
                }
                case EntryKind.Update:
                {
                    if (!hasBase) throw new InvalidDataException($"Snapshot update for entity {id}, which the baseline doesn't have.");
                    ref var b = ref baseline!.Records[bi++];
                    var changed = ReadVar(ref r);
                    var removed = ReadVar(ref r);
                    var rest = Rest(data, length, r.Remaining);
                    var len = Slots.BlockLength(changed, rest);
                    var changes = rest[..len];
                    r.ReadBytes(len);
                    var mask = (b.Mask & ~removed) | changed;
                    var start = state.Data.Length;
                    var baseBlock = baseline.Block(b);
                    for (var m = mask; m != 0; m &= m - 1)
                    {
                        var slot = BitOperations.TrailingZeroCount(m);
                        ReadOnlySpan<byte> bytes;
                        if ((changed & (1UL << slot)) != 0) Slots.TryGet(changed, changes, slot, out bytes);
                        else Slots.TryGet(b.Mask, baseBlock, slot, out bytes);
                        Slots.Write(state.Data, bytes);
                    }
                    state.Add(id, mask, start, state.Data.Length - start);
                    break;
                }
                case EntryKind.Despawn:
                    if (hasBase) bi++;
                    break;
                default:
                    throw new InvalidDataException($"Unknown snapshot entry kind {kind}.");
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
            ApplyLive(state, first, lo, hi, tick);
        }

        if (builder.ReceivedCount == builder.PartCount)
            Complete(builder);
    }

    private static ReadOnlySpan<byte> Rest(byte[] data, int length, int remaining) =>
        new(data, length - remaining, remaining);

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

    private void ApplyLive(SnapshotState state, int first, uint lo, uint hi, uint tick)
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
            ApplyMirror(_mirrors[r.NetId], r.Mask, state.Block(r), tick);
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

    private void ApplyMirror(Mirror m, ulong mask, ReadOnlySpan<byte> block, uint tick)
    {
        var entity = m.Entity;
        if (!entity.IsAlive) return; // the game deleted the mirror; leave it gone
        var force = m.Dirty;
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
                continue;
            }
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
        if (type is ReplicatedType<Transform2D>)
        {
            var t = Transform2D.Identity;
            ReplicatedType<Transform2D>.Decode(_reader, ref t);
            if (!entity.Has<Transform2D>()) entity.Add(t); // spawn: appear at the first sample
            m.Push(tick, t);
        }
        else
        {
            var t = Transform3D.Identity;
            ReplicatedType<Transform3D>.Decode(_reader, ref t);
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
    }

    private Entity ResolveEntity(uint netId) =>
        _mirrors.TryGetValue(netId, out var m) ? m.Entity : default;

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
            if (m.Count == 0 || !m.Entity.IsAlive) continue;
            var count = m.Count;
            int a, b;
            double t;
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

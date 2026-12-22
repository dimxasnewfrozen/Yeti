using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// The GPU particle simulation (M22 S6, D-076; docs/design/advanced-visuals.md 3.5): one pool of particles shared by
/// every GPU emitter, simulated in compute and drawn with one indirect draw per emitter. Main thread only.
/// </summary>
/// <remarks>
/// <para><b>CPU side.</b> <see cref="Particles"/> keeps each GPU emitter's playback (rate, bursts, loops, prewarm) and
/// turns it into spawn batches (<see cref="AddSpawn"/>); this class gives emitters slots and uploads their settings each
/// frame. Nothing is read back.</para>
/// <para><b>Per frame</b> (<see cref="Simulate"/>, outside render passes): the emitter table and the batches go up, then
/// five compute passes, each its own pass because SDL_gpu orders nothing between dispatches of one pass:
/// <list type="number">
///   <item><c>emit</c>: one thread per spawn pops a dead index and appends to the current alive list;</item>
///   <item><c>args</c>: settles the dead count, writes the simulate dispatch, resets the per-emitter counts;</item>
///   <item><c>simulate</c> (indirect): ages and moves, collides with last frame's depth, frees the dead, appends survivors
///   to the next list with their rank in their emitter;</item>
///   <item><c>prefix</c>: each emitter's start in the draw list, its indexed indirect draw and the scatter dispatch;</item>
///   <item><c>scatter</c> (indirect): the draw list, each emitter's particles one contiguous range.</item>
/// </list>
/// Per camera (<see cref="Sort"/>), when an alpha-blended emitter wants order: keys, a bitonic sort (512 per group in
/// shared memory, the longer strides globally) and an unpack into the draw list. Drawing (<see cref="Draw"/>) binds the
/// particles, emitters, ranges and draw list read-only in the vertex stage.</para>
/// <para><b>SDL_gpu limits (D-076 S1 addendum).</b> The indirect arguments live in their own Storage|Indirect buffers;
/// every buffer a compute pass writes has one graphics use (vertex storage reads, or indirect); storage binds whole.</para>
/// </remarks>
internal sealed class GpuParticles
{
    public const int ParticleStride = 48;
    public const int EmitterFloats = 100;
    public const int EmitterStride = EmitterFloats * 4;
    public const int BatchWords = 12;
    public const int BatchStride = BatchWords * 4;
    public const int Slots = GpuParticleSettings.MaxEmitterSlots;
    private const int Group = 256, LocalSort = 512;

    /// <summary>The emit kernel's workgroup size.</summary>
    internal const int EmitGroup = 64;

    /// <summary>
    /// Vulkan's guaranteed workgroup count per dispatch dimension. The emit dispatch covers at most the pool (at most
    /// <see cref="GpuParticleSettings.MaxCapacity"/>, 39,063 groups), so one dispatch always stays within it.
    /// </summary>
    internal const int MaxDispatchGroups = 65_535;

    // Logical storage slots, shared by the kernels and the draw (particles_*.comp, particles_gpu.vert).
    public const int SlotParticles = 0, SlotDead = 1, SlotAlive = 2, SlotNext = 3, SlotCounters = 4, SlotRanges = 5, SlotEmitters = 6,
        SlotBatches = 7, SlotDispatch = 8, SlotDrawArgs = 9, SlotDrawList = 10, SlotPairs = 11;

    /// <summary>The compute kernels, by file.</summary>
    internal static readonly string[] KernelFiles =
    [
        "particles_emit.comp", "particles_args.comp", "particles_simulate.comp", "particles_prefix.comp", "particles_scatter.comp",
        "particles_keys.comp", "particles_sort.comp", "particles_sort_local.comp", "particles_unpack.comp",
    ];

    /// <summary><c>YETI_DEBUG_NO_V2_PARTICLES=1</c> keeps the GPU particles' kernels and draw on the v1 path on the native device (M23b B5a, A/B runs).</summary>
    public const string NoV2Variable = "YETI_DEBUG_NO_V2_PARTICLES";

    /// <summary>The dispatches the kernels' v2 twins made (M23b B5a; tests and stats).</summary>
    internal int V2Dispatches
    {
        get
        {
            var n = 0;
            foreach (var p in (ReadOnlySpan<Program?>)[_emit, _args, _simulate, _prefix, _scatter, _keys, _sort, _sortLocal, _unpack]) n += p?.V2?.Dispatches ?? 0;
            return n;
        }
    }

    /// <summary>The draw program's files.</summary>
    internal const string VertexFile = "particles_gpu.vert", FragmentFile = "particles_gpu.frag", IncludeFile = "particles_common.glsl";

    private readonly GpuParticleSettings _settings;
    private readonly ParticlePool?[] _slots = new ParticlePool?[Slots];
    private readonly bool[] _retiring = new bool[Slots];
    private readonly bool[] _clearOnce = new bool[Slots];
    private readonly float[] _emitterData = new float[EmitterFloats * Slots];
    private uint[] _batchData = new uint[BatchWords * 64];
    private int _batchCount, _spawnTotal, _batchMarker;
    private bool _simulatedSincePost;

    private IGpuDevice? _device;
    private bool _failed;
    private Program? _emit, _args, _simulate, _prefix, _scatter, _keys, _sort, _sortLocal, _unpack, _draw;
    private GpuBuffer _particles, _dead, _aliveA, _aliveB, _counters, _ranges, _emitters, _batches, _dispatch, _drawArgs, _drawList, _pairs, _quad;
    private int _allocated, _pairCapacity, _batchCapacity;
    private bool _flip;
    private float _time;

    private GpuTexture _depth;
    private long _depthFrame = long.MinValue;
    private Matrix4x4 _depthView, _depthProjection;
    private Vector4 _depthUvRect;
    private Vector2 _depthTexel;

    private readonly StorageBinding[] _binds = new StorageBinding[8];
    private readonly Vector4[] _lightA = new Vector4[GpuParticleSettings.MaxLightsPerEmitter], _lightB = new Vector4[GpuParticleSettings.MaxLightsPerEmitter],
        _lightC = new Vector4[GpuParticleSettings.MaxLightsPerEmitter];

    public GpuParticles(GpuParticleSettings settings) => _settings = settings;

    /// <summary>The quality caps (<see cref="RenderQuality.MaxGpuParticles"/>).</summary>
    public RenderQuality? Quality { get; set; }

    /// <summary>The device to simulate on: the window's (<see cref="GpuInterop"/>) unless a test sets its own.</summary>
    public Func<IGpuDevice?> DeviceSource { get; set; } = static () => GpuInterop.HasDevice ? GpuInterop.Device : null;

    /// <summary>Where problems are reported (a kernel that doesn't compile); null drops them.</summary>
    public Action<string>? Warning { get; set; }

    /// <summary>The frame delta the next <see cref="Simulate"/> advances by (set by <see cref="Particles"/> each frame).</summary>
    public float FrameDelta { get; set; }

    /// <summary>Compute passes recorded in the current or last frame.</summary>
    public int ComputePasses { get; private set; }

    /// <summary>Particles sent to spawn in the last <see cref="Simulate"/>.</summary>
    public int LastSpawned { get; private set; }

    /// <summary>Whether the device can run it at all: compute, storage buffers and indirect draws (SDL3; not GL 3.3).</summary>
    public bool HasCompute => DeviceSource() is { } d && d.Caps.Compute && d.Caps.StorageBuffers && d.Caps.IndirectDraws;

    /// <summary>The pool size: <see cref="GpuParticleSettings.Capacity"/> capped by the quality tier.</summary>
    public int Capacity => Math.Min(_settings.Capacity, Math.Max(0, Quality?.MaxGpuParticles ?? int.MaxValue));

    /// <summary>Whether emitters can simulate here: compute on the device, a capacity, and kernels that compiled.</summary>
    public bool Available => !_failed && Capacity > 0 && HasCompute;

    /// <summary>Whether the kernels failed to compile (logged once; GPU emitters then run on the CPU).</summary>
    public bool Failed => _failed;

    /// <summary>The emitters holding slots.</summary>
    public int EmitterCount
    {
        get
        {
            var n = 0;
            foreach (var s in _slots)
                if (s != null) n++;
            return n;
        }
    }

    /// <summary>The estimated live particles of every GPU emitter.</summary>
    public int EstimatedAlive
    {
        get
        {
            var n = 0;
            foreach (var s in _slots)
                if (s != null) n += s.Count;
            return n;
        }
    }

    /// <summary>Whether an emitter wants depth collisions (the window's cameras then draw through a depth texture).</summary>
    public bool WantsDepth
    {
        get
        {
            if (!_settings.WindowCamerasUsePostBuffer) return false;
            foreach (var s in _slots)
                if (s != null && s.Config.Collision != ParticleCollision.None && s.Config.Space == ParticleSpace.World) return true;
            return false;
        }
    }

    /// <summary>The pending spawn batches (tests).</summary>
    internal int PendingBatches => _batchCount;

    /// <summary>The pending spawns (tests).</summary>
    internal int PendingSpawns => _spawnTotal;

    /// <summary>
    /// The spawns the emit pass runs: the queued ones, capped at the allocated pool (those past it could never find a free
    /// particle), so its dispatch never exceeds <see cref="MaxDispatchGroups"/> however many emitters burst at once.
    /// </summary>
    private int EmitCount => Math.Min(_spawnTotal, _allocated);

    /// <summary>The GPU buffers (tests).</summary>
    internal (GpuBuffer Particles, GpuBuffer Counters, GpuBuffer DrawList, GpuBuffer DrawArgs, GpuBuffer Alive) Buffers =>
        (_particles, _counters, _drawList, _drawArgs, _flip ? _aliveB : _aliveA);

    // ---------------------------------------------------------------- slots and spawns

    /// <summary>Gives <paramref name="pool"/> a free emitter slot; false when <see cref="GpuParticleSettings.MaxEmitters"/> are taken.</summary>
    public bool TryAssign(ParticlePool pool)
    {
        var max = Math.Min(_settings.MaxEmitters, Slots);
        for (var i = 0; i < max; i++)
        {
            if (_slots[i] != null || _retiring[i]) continue;
            _slots[i] = pool;
            _clearOnce[i] = false;
            pool.GpuSlot = i;
            pool.Gpu = this;
            pool.SpawnEntries = 0;
            pool.Count = 0;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Frees <paramref name="pool"/>'s slot: its particles vanish at the next simulation (as the CPU path drops a pool's
    /// particles with it), and the slot is free again after that.
    /// </summary>
    public void Release(ParticlePool pool)
    {
        var slot = pool.GpuSlot;
        if (slot < 0) return;
        DropBatches(slot);
        if (ReferenceEquals(_slots[slot], pool))
        {
            _slots[slot] = null;
            _retiring[slot] = true;
        }
        pool.GpuSlot = -1;
        pool.Gpu = null;
        pool.SpawnEntries = 0;
        pool.Count = 0;
    }

    /// <summary>Kills the slot's live particles at the next simulation (not those spawned after this call).</summary>
    public void Clear(int slot)
    {
        if ((uint)slot >= Slots) return;
        DropBatches(slot);
        _clearOnce[slot] = true;
    }

    /// <summary>
    /// Queues <paramref name="count"/> spawns for <paramref name="slot"/>: around <paramref name="at"/> (simulation space)
    /// or the emitter, born <paramref name="prewarmSteps"/> × 1/30 s ago. Consecutive spawns of one kind merge.
    /// </summary>
    public void AddSpawn(int slot, int count, Vector3? at, int prewarmSteps, uint seed)
    {
        count = Math.Min(count, int.MaxValue - _spawnTotal); // the running total stays an int however much is queued
        if (count <= 0) return;
        if (_batchCount > _batchMarker && at == null) // never into an earlier frame's batch (BeginParticleFrame may drop those)
        {
            var last = (_batchCount - 1) * BatchWords;
            if (_batchData[last] == (uint)slot && _batchData[last + 7] == 0 && _batchData[last + 8] == (uint)prewarmSteps)
            {
                _batchData[last + 2] += (uint)count;
                _spawnTotal += count;
                return;
            }
        }
        if ((_batchCount + 1) * BatchWords > _batchData.Length) Array.Resize(ref _batchData, _batchData.Length * 2);
        var o = _batchCount++ * BatchWords;
        var p = at ?? default;
        _batchData[o] = (uint)slot;
        _batchData[o + 1] = (uint)_spawnTotal;
        _batchData[o + 2] = (uint)count;
        _batchData[o + 3] = seed;
        _batchData[o + 4] = BitConverter.SingleToUInt32Bits(p.X);
        _batchData[o + 5] = BitConverter.SingleToUInt32Bits(p.Y);
        _batchData[o + 6] = BitConverter.SingleToUInt32Bits(p.Z);
        _batchData[o + 7] = at.HasValue ? BitConverter.SingleToUInt32Bits(1f) : 0u;
        _batchData[o + 8] = BitConverter.SingleToUInt32Bits(prewarmSteps);
        _batchData[o + 9] = _batchData[o + 10] = _batchData[o + 11] = 0;
        _spawnTotal += count;
    }

    /// <summary>
    /// Called by <see cref="Particles"/> at the start of its frame: spawns from a frame that was never simulated (no 3D
    /// camera drew) are dropped, so batches don't pile up.
    /// </summary>
    public void BeginParticleFrame()
    {
        if (!_simulatedSincePost && _batchMarker > 0) RemoveBatches(0, _batchMarker);
        _simulatedSincePost = false;
    }

    /// <summary>Called by <see cref="Particles"/> at the end of its frame: marks the batches queued so far.</summary>
    public void EndParticleFrame() => _batchMarker = _batchCount;

    private void DropBatches(int slot)
    {
        var write = 0;
        var total = 0;
        for (var b = 0; b < _batchCount; b++)
        {
            var o = b * BatchWords;
            if (_batchData[o] == (uint)slot)
            {
                if (b < _batchMarker) _batchMarker--;
                continue;
            }
            if (write != b) Array.Copy(_batchData, o, _batchData, write * BatchWords, BatchWords);
            _batchData[write * BatchWords + 1] = (uint)total;
            total += (int)_batchData[write * BatchWords + 2];
            write++;
        }
        _batchCount = write;
        _spawnTotal = total;
    }

    private void RemoveBatches(int start, int count)
    {
        Array.Copy(_batchData, (start + count) * BatchWords, _batchData, start * BatchWords, (_batchCount - start - count) * BatchWords);
        _batchCount -= count;
        _batchMarker = Math.Max(0, _batchMarker - count);
        var total = 0;
        for (var b = 0; b < _batchCount; b++)
        {
            _batchData[b * BatchWords + 1] = (uint)total;
            total += (int)_batchData[b * BatchWords + 2];
        }
        _spawnTotal = total;
    }

    // ---------------------------------------------------------------- simulation

    /// <summary>
    /// Records this frame's simulation on <paramref name="cmd"/> (outside any pass): uploads, then the five compute passes.
    /// Returns false when nothing ran (no device, no GPU emitters, or the kernels failed).
    /// </summary>
    public bool Simulate(ICommandList cmd)
    {
        ComputePasses = 0;
        var device = DeviceSource();
        if (device == null || !Available) return false;
        var top = 0;
        for (var i = 0; i < Slots; i++)
            if (_slots[i] != null || _retiring[i]) top = i + 1;
        if (top == 0)
        {
            DiscardSpawns();
            return false;
        }
        if (!EnsureResources(device, cmd)) return false;
        var dt = MathF.Max(0f, FrameDelta);

        var collisions = false;
        var sorted = false;
        for (var i = 0; i < top; i++)
        {
            var span = _emitterData.AsSpan(i * EmitterFloats, EmitterFloats);
            if (_slots[i] is { } pool)
            {
                WriteEmitter(span, pool, _clearOnce[i]);
                collisions |= pool.Config.Collision != ParticleCollision.None && pool.Config.Space == ParticleSpace.World;
                sorted |= span[96] > 0.5f;
            }
            else
            {
                span.Clear();
                span[97] = 1f; // retiring: every live particle dies
            }
        }
        _sortWanted = sorted;
        cmd.UpdateBuffer(_emitters, 0, MemoryMarshal.AsBytes(_emitterData.AsSpan(0, top * EmitterFloats)));
        var spawning = _spawnTotal > 0;
        if (spawning)
        {
            if (_batchCount > _batchCapacity)
            {
                _device!.Destroy(_batches);
                _batchCapacity = Math.Max(_batchCount, _batchCapacity * 2);
                _batches = device.CreateBuffer(new BufferDesc(_batchCapacity * BatchStride, BufferUsage.Storage, Name: "particle batches"));
            }
            cmd.UpdateBuffer(_batches, 0, MemoryMarshal.AsBytes(_batchData.AsSpan(0, _batchCount * BatchWords)));
        }

        var current = _flip ? _aliveB : _aliveA;
        var next = _flip ? _aliveA : _aliveB;
        _v2 = V2List(cmd); // M23b B5a: the kernels' v2 twins on the full tier
        if (spawning)
        {
            ReadOnlySpan<StorageBinding> emitWrites = [Of(SlotParticles, _particles), Of(SlotAlive, current), Of(SlotCounters, _counters)];
            Begin(cmd, "particles emit", emitWrites);
            var w = _emit!.Begin();
            w.Set(_emit.Find("spawnTotal"), EmitCount);
            w.Set(_emit.Find("batchCount"), _batchCount);
            Dispatch(cmd, _emit, emitWrites, [Of(SlotDead, _dead), Of(SlotEmitters, _emitters), Of(SlotBatches, _batches)], [], w, true,
                (EmitCount + EmitGroup - 1) / EmitGroup);
            cmd.EndComputePass();
        }

        ReadOnlySpan<StorageBinding> argsWrites = [Of(SlotCounters, _counters), Of(SlotRanges, _ranges), Of(SlotDispatch, _dispatch)];
        Begin(cmd, "particles args", argsWrites);
        Dispatch(cmd, _args!, argsWrites, [], [], _args!.Begin(), false, 1);
        cmd.EndComputePass();

        ReadOnlySpan<StorageBinding> simWrites = [Of(SlotParticles, _particles), Of(SlotDead, _dead), Of(SlotNext, next), Of(SlotCounters, _counters),
            Of(SlotRanges, _ranges)];
        Begin(cmd, "particles simulate", simWrites);
        var sim = _simulate!;
        var depthOk = collisions && !_depth.IsNull && _depthFrame == device.Frame - 1;
        var unit = sim.Reflection.FindTexture("sceneDepth");
        {
            var w = sim.Begin();
            w.Set(sim.Find("dt"), dt);
            w.Set(sim.Find("time"), _time);
            w.Set(sim.Find("depthEnabled"), depthOk ? 1 : 0);
            if (depthOk)
            {
                Matrix4x4.Invert(_depthView, out var inverseView);
                Matrix4x4.Invert(_depthProjection, out var inverseProjection);
                w.Set(sim.Find("depthViewProjection"), Matrix4x4.Transpose(_depthView * _depthProjection));
                w.Set(sim.Find("depthView"), Matrix4x4.Transpose(_depthView));
                w.Set(sim.Find("depthInverseProjection"), Matrix4x4.Transpose(inverseProjection));
                w.Set(sim.Find("depthInverseView"), Matrix4x4.Transpose(inverseView));
                w.Set(sim.Find("depthUvRect"), _depthUvRect);
                w.Set(sim.Find("depthTexel"), _depthTexel);
            }
            Dispatch(cmd, sim, simWrites, [Of(SlotAlive, current), Of(SlotEmitters, _emitters)],
                unit >= 0 ? [new TextureBinding(unit, depthOk ? _depth : device.White)] : [], w, true, 0, new BufferSlice(_dispatch, 0, IndirectArgs.DispatchBytes));
        }
        cmd.EndComputePass();

        ReadOnlySpan<StorageBinding> prefixWrites = [Of(SlotCounters, _counters), Of(SlotRanges, _ranges), Of(SlotDispatch, _dispatch), Of(SlotDrawArgs, _drawArgs)];
        Begin(cmd, "particles prefix", prefixWrites);
        Dispatch(cmd, _prefix!, prefixWrites, [], [], _prefix!.Begin(), false, 1);
        cmd.EndComputePass();

        ReadOnlySpan<StorageBinding> scatterWrites = [Of(SlotDrawList, _drawList)];
        Begin(cmd, "particles scatter", scatterWrites);
        Dispatch(cmd, _scatter!, scatterWrites, [Of(SlotNext, next), Of(SlotCounters, _counters), Of(SlotRanges, _ranges)], [], _scatter!.Begin(), false, 0,
            new BufferSlice(_dispatch, IndirectArgs.DispatchBytes, IndirectArgs.DispatchBytes));
        cmd.EndComputePass();

        _flip = !_flip;
        _time += dt;
        LastSpawned = EmitCount;
        DiscardSpawns();
        for (var i = 0; i < Slots; i++)
        {
            _retiring[i] = false;
            _clearOnce[i] = false;
        }
        _simulatedSincePost = true;
        return true;
    }

    private bool _sortWanted;

    /// <summary>Whether the last simulation had an alpha-blended emitter to sort (<see cref="GpuParticleSettings.SortAlpha"/>).</summary>
    public bool SortWanted => _sortWanted;

    /// <summary>
    /// Sorts the draw list back to front for a camera at <paramref name="eye"/> looking along <paramref name="forward"/>
    /// (outside any pass, after <see cref="Simulate"/>), when an alpha-blended emitter wants it. Returns the passes recorded.
    /// </summary>
    public int Sort(ICommandList cmd, Vector3 eye, Vector3 forward)
    {
        if (!_sortWanted || _particles.IsNull || _keys == null) return 0;
        var estimate = Math.Min(EstimatedAlive, _allocated);
        if (estimate <= 0) return 0;
        var n = (int)Math.Min(BitOperations.RoundUpToPowerOf2((uint)Math.Max(estimate, LocalSort)), (uint)_pairCapacity);
        var before = ComputePasses;
        _v2 = V2List(cmd); // M23b B5a

        ReadOnlySpan<StorageBinding> pairs = [Of(SlotPairs, _pairs)];
        Begin(cmd, "particles keys", pairs);
        var w = _keys.Begin();
        w.Set(_keys.Find("eye"), eye);
        w.Set(_keys.Find("forward"), forward);
        w.Set(_keys.Find("count"), n);
        Dispatch(cmd, _keys, pairs, [Of(SlotParticles, _particles), Of(SlotCounters, _counters), Of(SlotEmitters, _emitters), Of(SlotDrawList, _drawList)], [], w,
            true, n / Group);
        cmd.EndComputePass();

        LocalPass(cmd, 0, n);
        for (var k = LocalSort * 2; k <= n; k <<= 1)
        {
            for (var j = k >> 1; j >= LocalSort; j >>= 1)
            {
                Begin(cmd, "particles sort", pairs);
                var s = _sort!.Begin();
                s.Set(_sort.Find("blockSize"), k);
                s.Set(_sort.Find("stride"), j);
                s.Set(_sort.Find("count"), n);
                Dispatch(cmd, _sort, pairs, [], [], s, true, n / 2 / Group);
                cmd.EndComputePass();
            }
            LocalPass(cmd, k, n);
        }

        ReadOnlySpan<StorageBinding> drawList = [Of(SlotDrawList, _drawList)];
        Begin(cmd, "particles unpack", drawList);
        var u = _unpack!.Begin();
        u.Set(_unpack.Find("count"), n);
        Dispatch(cmd, _unpack, drawList, [Of(SlotCounters, _counters), Of(SlotPairs, _pairs)], [], u, true, n / Group);
        cmd.EndComputePass();
        return ComputePasses - before;
    }

    private void LocalPass(ICommandList cmd, int blockSize, int n)
    {
        ReadOnlySpan<StorageBinding> pairs = [Of(SlotPairs, _pairs)];
        Begin(cmd, "particles sort local", pairs);
        var w = _sortLocal!.Begin();
        w.Set(_sortLocal.Find("blockSize"), blockSize);
        w.Set(_sortLocal.Find("count"), n);
        Dispatch(cmd, _sortLocal, pairs, [], [], w, true, n / LocalSort);
        cmd.EndComputePass();
    }

    /// <summary>The list the kernels' v2 twins dispatch through (the native full tier, M23b B5a), or null for the v1 path.</summary>
    private ICommandListV2? V2List(ICommandList cmd)
    {
        if (cmd is not ICommandListV2 { DrawsV2: true } list) return null;
        foreach (var p in (ReadOnlySpan<Program?>)[_emit, _args, _simulate, _prefix, _scatter, _keys, _sort, _sortLocal, _unpack])
            if (p?.V2 == null) return null;
        return list;
    }

    private ICommandListV2? _v2;
    private readonly StorageBinding[] _v2Storage = new StorageBinding[12];

    /// <summary>
    /// One dispatch in the open compute pass (<paramref name="writes"/> its declared writes): on the v2 path the kernel's
    /// twin with a record of its block, <paramref name="writes"/> and <paramref name="reads"/> by heap index; on v1 the
    /// pipeline, the read bindings, the textures and (with <paramref name="push"/>) the uniforms. <paramref name="groups"/>
    /// groups, or the arguments in <paramref name="indirect"/> when it has a buffer.
    /// </summary>
    private void Dispatch(ICommandList cmd, Program p, ReadOnlySpan<StorageBinding> writes, ReadOnlySpan<StorageBinding> reads,
        ReadOnlySpan<TextureBinding> textures, scoped in UniformWriter w, bool push, int groups, BufferSlice indirect = default)
    {
        if (_v2 is { } v2)
        {
            writes.CopyTo(_v2Storage);
            reads.CopyTo(_v2Storage.AsSpan(writes.Length));
            var storage = _v2Storage.AsSpan(0, writes.Length + reads.Length);
            if (!indirect.Buffer.IsNull) p.V2!.DispatchIndirect(cmd, v2, p.Block, textures, storage, writes, indirect, _device!.Frame);
            else p.V2!.Dispatch(cmd, v2, p.Block, textures, storage, writes, groups, 1, 1, _device!.Frame);
            return;
        }
        cmd.BindComputePipeline(p.Pipeline);
        if (!reads.IsEmpty) Read(cmd, reads);
        if (!textures.IsEmpty) cmd.BindTextures(textures);
        if (push) cmd.PushUniforms(w.Done());
        if (!indirect.Buffer.IsNull) cmd.DispatchIndirect(indirect);
        else cmd.Dispatch(groups);
    }

    // ---------------------------------------------------------------- drawing

    /// <summary>The lights and fog of one lit or fogged emitter's draw (see <see cref="ParticleLights"/>).</summary>
    internal struct DrawLighting
    {
        public bool Lit, Fogged;
        public Vector3 Ambient, FogColor;
        public float FogStart, FogEnd;
    }

    /// <summary>
    /// Draws <paramref name="pool"/>'s particles in the open camera of <paramref name="meshes"/>: one indexed indirect draw
    /// of camera-facing quads with <paramref name="texture"/>. <paramref name="source"/> and the light indices give a
    /// lit emitter's lights (at most <see cref="GpuParticleSettings.MaxLightsPerEmitter"/> of each kind are used).
    /// </summary>
    public bool Draw(MeshDraw meshes, ParticlePool pool, GpuTexture texture, Vector3 right, Vector3 up, Vector3 eye, in DrawLighting lighting,
        Renderer3D? source, ReadOnlySpan<int> points, ReadOnlySpan<int> spots)
    {
        if (_draw == null || _drawArgs.IsNull || pool.GpuSlot < 0 || !meshes.Active || meshes.DepthOnly) return false;
        var additive = pool.Config.Blend == ParticleBlend.Additive;
        var desc = meshes.Pipeline(_draw.Shader, VertexLayout.Empty, twoSided: true) with
        {
            Blend = additive ? Batch2D.Blend.Additive : BlendState.Alpha,
            Depth = DepthState.ReadOnly,
        };
        var unit = _draw.Reflection.FindTexture("texture0");
        Span<TextureBinding> textures = [new TextureBinding(Math.Max(0, unit), texture)];
        var quad = new BufferSlice(_quad, 0, 6 * sizeof(uint));
        // M23b B5a: on the native full tier the draw's v2 twin reads its record; nothing is bound but the quad's indices.
        var v2 = _drawV2 is { } shader2 && meshes.BindRawV2(shader2, desc, quad, IndexFormat.UInt32);
        ICommandList? cmd = null;
        var (clusterLights, clusterCells, clusterIndices) = meshes.Clusters;
        var (fogHeader, fogVolume) = meshes.Fog;
        if (fogHeader.IsNull) (fogHeader, fogVolume) = (_fogHeader, _fogVolume);
        if (!v2)
        {
            cmd = meshes.BindCustom(desc, [], quad, IndexFormat.UInt32, unit >= 0 ? textures : Span<TextureBinding>.Empty);
            cmd.BindStorage([Of(SlotParticles, _particles), Of(SlotRanges, _ranges), Of(SlotEmitters, _emitters), Of(SlotDrawList, _drawList)]);
            // M22 S5: the light clusters (yeti_clusters.glsl): the camera's, or a placeholder where it has none.
            if (clusterCells.IsNull) clusterLights = clusterCells = clusterIndices = Placeholder();
            cmd.BindStorage([Of(ClusteredLights.SlotLights, clusterLights), Of(ClusteredLights.SlotCells, clusterCells), Of(ClusteredLights.SlotIndices, clusterIndices)]);
            // M22 S8: the volumetric fog's header and volume (yeti_fog.glsl, with 3D storage): the camera's, or placeholders ("off").
            if (!_fogHeader.IsNull) cmd.BindStorage([Of(FroxelFog.SlotHeader, fogHeader), StorageBinding.Of(FroxelFog.SlotVolume, fogVolume)]);
        }
        var clustered = lighting.Lit && source is { ViewClustered: true } && !meshes.Clusters.Cells.IsNull;

        var view = meshes.View;
        var p = _draw;
        var w = p.Begin();
        w.Set(p.Find("mvp"), RaylibMath.Multiply(view.View, view.Projection));
        w.Set(p.Find("cameraRight"), right);
        w.Set(p.Find("cameraUp"), up);
        w.Set(p.Find("eye"), eye);
        w.Set(p.Find("emitterSlot"), pool.GpuSlot);
        w.Set(p.Find("lit"), lighting.Lit ? 1 : 0);
        w.Set(p.Find("fogged"), lighting.Fogged ? 1 : 0);
        w.Set(p.Find("yetiClustered"), clustered ? 1 : 0);
        if (clustered) w.Set(p.Find("viewForward"), -new Vector3(view.View.M31, view.View.M32, view.View.M33)); // raylib order: row 3 is the back axis
        if (lighting.Lit)
        {
            w.Set(p.Find("ambient"), lighting.Ambient);
            var dirs = 0;
            if (source != null)
            {
                var directions = source.DirectionalDirections;
                var colors = source.DirectionalColors;
                dirs = Math.Min(Math.Min(directions.Length, colors.Length), 4);
                for (var i = 0; i < dirs; i++)
                {
                    _lightA[i] = new Vector4(directions[i], 0);
                    _lightB[i] = new Vector4(colors[i], 0);
                }
                w.SetArray(p.Find("dirDirection"), _lightA.AsSpan(0, dirs));
                w.SetArray(p.Find("dirColor"), _lightB.AsSpan(0, dirs));
            }
            w.Set(p.Find("dirCount"), dirs);
            var pointCount = 0;
            if (source != null && !clustered)
            {
                var all = source.GatheredPointLights;
                pointCount = Math.Min(points.Length, GpuParticleSettings.MaxLightsPerEmitter);
                for (var i = 0; i < pointCount; i++)
                {
                    ref readonly var l = ref all[points[i]];
                    _lightA[i] = new Vector4(l.Position, l.Range);
                    _lightB[i] = new Vector4(l.Color, 0);
                }
                w.SetArray(p.Find("pointPosRange"), _lightA.AsSpan(0, pointCount));
                w.SetArray(p.Find("pointColor"), _lightB.AsSpan(0, pointCount));
            }
            w.Set(p.Find("pointCount"), pointCount);
            var spotCount = 0;
            if (source != null && !clustered)
            {
                var all = source.GatheredSpotLights;
                spotCount = Math.Min(spots.Length, GpuParticleSettings.MaxLightsPerEmitter);
                for (var i = 0; i < spotCount; i++)
                {
                    ref readonly var l = ref all[spots[i]];
                    _lightA[i] = new Vector4(l.Position, l.Range);
                    _lightB[i] = new Vector4(l.Direction, l.Cone.X);
                    _lightC[i] = new Vector4(l.Color, l.Cone.Y);
                }
                w.SetArray(p.Find("spotPosRange"), _lightA.AsSpan(0, spotCount));
                w.SetArray(p.Find("spotDirection"), _lightB.AsSpan(0, spotCount));
                w.SetArray(p.Find("spotColor"), _lightC.AsSpan(0, spotCount));
            }
            w.Set(p.Find("spotCount"), spotCount);
        }
        if (lighting.Fogged)
        {
            w.Set(p.Find("fogColor"), lighting.FogColor);
            w.Set(p.Find("fogRange"), new Vector2(lighting.FogStart, lighting.FogEnd));
        }
        var args = new BufferSlice(_drawArgs, pool.GpuSlot * IndirectArgs.DrawIndexedBytes, IndirectArgs.DrawIndexedBytes);
        if (v2)
        {
            DrawV2(meshes, texture, clusterLights, clusterCells, clusterIndices, fogHeader, fogVolume);
            meshes.DrawRawIndexedIndirectV2(args);
        }
        else
        {
            cmd!.PushUniforms(w.Done());
            cmd.DrawIndexedIndirect(args);
        }
        meshes.CountDraws(1);
        return true;
    }

    /// <summary>
    /// Writes the v2 draw's record (M23b B5a, <see cref="BatchInterface2.ParticleFamily"/>): the draw program's block, the
    /// texture's combined slot, the clusters (0–2), the fog header (3) and the particle buffers (4–7) by heap index, the fog
    /// volume's; and declares what the kernels wrote.
    /// </summary>
    private void DrawV2(MeshDraw meshes, GpuTexture texture, GpuBuffer clusterLights, GpuBuffer clusterCells, GpuBuffer clusterIndices, GpuBuffer fogHeader,
        GpuTexture fogVolume)
    {
        var family = BatchInterface2.ParticleFamily;
        var device = (IGpuDevice2)_device!;
        var record = _drawRecord.AsSpan();
        record.Clear();
        _drawCopy!.Copy(_draw!.Block, record);
        var layout = family.Layout;
        MemoryMarshal.Write(record[layout.OffsetOf("yetiFragCoordFlip")..], new Vector4(1f, 0f, 0f, 0f));
        MemoryMarshal.Write(record[layout.OffsetOf("yetiTextures")..], (int)device.CombinedHeapIndexOf(texture).Value);
        var buffers = MemoryMarshal.Cast<byte, int>(record.Slice(layout.OffsetOf("yetiBuffers"), BatchInterface2.StorageBuffers * 4));
        var uses = 0;
        int Buffer(GpuBuffer b)
        {
            if (b.IsNull) return 0;
            _drawUses[uses++] = HeapUse.Read(b);
            var index = device.HeapIndexOf(b);
            return index.IsValid ? (int)index.Value : 0;
        }
        buffers[0] = Buffer(clusterLights);
        buffers[1] = Buffer(clusterCells);
        buffers[2] = Buffer(clusterIndices);
        buffers[3] = Buffer(fogHeader);
        buffers[4] = Buffer(_particles);
        buffers[5] = Buffer(_ranges);
        buffers[6] = Buffer(_emitters);
        buffers[7] = Buffer(_drawList);
        if (!fogVolume.IsNull)
        {
            MemoryMarshal.Write(record[layout.OffsetOf("yetiFogImage")..], (int)device.HeapIndexOf(fogVolume).Value);
            _drawUses[uses++] = HeapUse.Sampled(fogVolume);
        }
        _drawUses[uses++] = HeapUse.Sampled(texture);
        meshes.RawRecordV2(family, record, _drawUses.AsSpan(0, uses));
    }

    private GpuShader? _drawV2;
    private BlockTranscoder? _drawCopy;
    private byte[] _drawRecord = [];
    private readonly HeapUse[] _drawUses = new HeapUse[12];

    /// <summary>The draw program's name (logs, the seed).</summary>
    internal const string DrawProgramName = "particles gpu";

    /// <summary>
    /// Remembers the open camera's depth texture and matrices for the next frame's collisions, if it can be sampled (not
    /// the window's own depth, not multisampled). The last camera that drew GPU particles wins.
    /// </summary>
    public void CaptureDepth(IGpuDevice device, MeshDraw meshes)
    {
        var depth = meshes.Pass.Depth.Texture;
        if (depth.IsNull || !meshes.Active || meshes.DepthOnly) return;
        var desc = device.Describe(depth);
        if ((desc.Usage & TextureUsage.Sampled) == 0 || desc.SampleCount > 1 || desc.Width <= 0 || desc.Height <= 0) return;
        ref readonly var view = ref meshes.View;
        _depth = depth;
        _depthFrame = device.Frame;
        _depthView = Matrix4x4.Transpose(view.View);
        _depthProjection = Matrix4x4.Transpose(view.Projection);
        var r = view.Viewport;
        _depthUvRect = new Vector4((float)r.X / desc.Width, (float)r.Y / desc.Height, (float)r.Width / desc.Width, (float)r.Height / desc.Height);
        _depthTexel = new Vector2(1f / desc.Width, 1f / desc.Height);
    }

    // ---------------------------------------------------------------- resources

    private void DiscardSpawns()
    {
        _batchCount = 0;
        _spawnTotal = 0;
        _batchMarker = 0;
    }

    private bool EnsureResources(IGpuDevice device, ICommandList cmd)
    {
        if (!ReferenceEquals(device, _device))
        {
            Unload();
            _device = device;
        }
        if (_emit == null && !Compile(device)) return false;
        if (_fogHeader.IsNull && device.Caps.StorageTextures3D)
        {
            // M22 S8: what the draw reads where the camera has no fog (outside passes: the header's zeros are an upload).
            _fogHeader = device.CreateBuffer(new BufferDesc(FroxelFog.HeaderBytes, BufferUsage.Storage, Name: "particle fog placeholder"), new byte[FroxelFog.HeaderBytes]);
            _fogVolume = device.CreateTexture(new TextureDesc(1, 1, FroxelFog.Format, TextureUsage.Storage, Name: "particle fog placeholder", Depth: 2));
        }
        var capacity = Capacity;
        if (capacity == _allocated && !_particles.IsNull) return true;
        var reallocated = !_particles.IsNull;
        FreeBuffers();
        _allocated = capacity;
        _pairCapacity = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(capacity, LocalSort));
        _batchCapacity = Math.Max(64, _batchCount);
        _particles = device.CreateBuffer(new BufferDesc(capacity * ParticleStride, BufferUsage.Storage, Name: "particles"));
        _dead = device.CreateBuffer(new BufferDesc(capacity * sizeof(uint), BufferUsage.Storage, Name: "particle dead list"));
        _aliveA = device.CreateBuffer(new BufferDesc(capacity * 8, BufferUsage.Storage, Name: "particle alive list A"));
        _aliveB = device.CreateBuffer(new BufferDesc(capacity * 8, BufferUsage.Storage, Name: "particle alive list B"));
        _counters = device.CreateBuffer(new BufferDesc(16, BufferUsage.Storage, Name: "particle counters"));
        _ranges = device.CreateBuffer(new BufferDesc(Slots * 2 * sizeof(uint), BufferUsage.Storage, Name: "particle ranges"));
        _emitters = device.CreateBuffer(new BufferDesc(Slots * EmitterStride, BufferUsage.Storage, Name: "particle emitters"));
        _batches = device.CreateBuffer(new BufferDesc(_batchCapacity * BatchStride, BufferUsage.Storage, Name: "particle batches"));
        _dispatch = device.CreateBuffer(new BufferDesc(2 * IndirectArgs.DispatchBytes, BufferUsage.Storage | BufferUsage.Indirect, Name: "particle dispatch args"));
        _drawArgs = device.CreateBuffer(new BufferDesc(Slots * IndirectArgs.DrawIndexedBytes, BufferUsage.Storage | BufferUsage.Indirect, Name: "particle draw args"));
        _drawList = device.CreateBuffer(new BufferDesc(capacity * sizeof(uint), BufferUsage.Storage, Name: "particle draw list"));
        _pairs = device.CreateBuffer(new BufferDesc(_pairCapacity * 8, BufferUsage.Storage, Name: "particle sort pairs"));
        _quad = device.CreateBuffer(new BufferDesc(6 * sizeof(uint), BufferUsage.Index, Name: "particle quad"));
        _flip = false;
        Array.Clear(_retiring);
        Array.Clear(_clearOnce);
        if (reallocated)
        {
            // A new capacity: the old particles are gone, and so are the estimates and the spawns counted against them.
            foreach (var pool in _slots)
                if (pool != null)
                {
                    pool.Count = 0;
                    pool.SpawnEntries = 0;
                }
            DiscardSpawns();
        }

        // Initial contents, as this frame's first writes: every index dead, nothing alive, the quad's indices.
        var dead = new uint[capacity];
        for (var i = 0; i < capacity; i++) dead[i] = (uint)(capacity - 1 - i); // popped from the end: index 0 first
        cmd.UpdateBuffer(_dead, 0, MemoryMarshal.AsBytes(dead.AsSpan()));
        Span<int> counters = [capacity, 0, 0, 0];
        cmd.UpdateBuffer(_counters, 0, MemoryMarshal.AsBytes(counters));
        Span<uint> quad = [0, 1, 2, 0, 2, 3];
        cmd.UpdateBuffer(_quad, 0, MemoryMarshal.AsBytes(quad));
        return true;
    }

    private bool Compile(IGpuDevice device)
    {
        var conventions = device.Conventions;
        var programs = new Program[KernelFiles.Length];
        for (var i = 0; i < KernelFiles.Length; i++)
        {
            var result = device.CreateComputeShader(new ComputeShaderDesc(PrepareKernel(KernelFiles[i], conventions), KernelFiles[i]));
            if (!result.Ok)
            {
                foreach (var p in programs) p?.Release(device);
                return Fail($"The GPU particle kernel {KernelFiles[i]} failed to compile; GPU emitters run on the CPU. {result.Log}");
            }
            programs[i] = new Program(result.Shader, result.Reflection!, device.GetComputePipeline(new ComputePipelineDesc(result.Shader)));
            // M23b B5a: on the native device's full tier the kernels dispatch through their v2 twins (KernelTwin).
            programs[i].V2 = KernelTwin.Create(device, KernelFiles[i], programs[i].Reflection, null, NoV2Variable, Include);
        }
        var (vertex, fragment) = PrepareDraw(conventions, device.Caps.StorageTextures3D);
        var draw = device.CreateShader(new ShaderDesc(vertex, fragment, DrawProgramName));
        if (!draw.Ok)
        {
            foreach (var p in programs) p.Release(device);
            return Fail("The GPU particle draw shader failed to compile; GPU emitters run on the CPU. " + draw.Log);
        }
        (_emit, _args, _simulate, _prefix, _scatter, _keys, _sort, _sortLocal, _unpack) =
            (programs[0], programs[1], programs[2], programs[3], programs[4], programs[5], programs[6], programs[7], programs[8]);
        _draw = new Program(draw.Shader, draw.Reflection!, default);
        CompileDrawV2(device);
        return true;
    }

    /// <summary>
    /// The draw program's v2 twin on the native full tier (M23b B5a; <see cref="BatchInterface2.ParticleFamily"/>): null on
    /// other tiers, while <see cref="NoV2Variable"/> is set, or when it fails (logged: the draw stays on v1).
    /// </summary>
    private void CompileDrawV2(IGpuDevice device)
    {
        if (device is not IGpuDevice2 { Caps2.IsFull: true } device2 || LitInterface2.V2Off(NoV2Variable)) return;
        var family = BatchInterface2.ParticleFamily;
        var result = device2.CreateShader2(new ShaderDesc2(LitShader.ReadResourceRaw(VertexFile), LitShader.ReadResourceRaw(FragmentFile), DrawProgramName + " (v2)",
            LitInterface2.Defines("", false), family.Include));
        if (!result.Ok)
        {
            Warning?.Invoke("The v2 variant of the GPU particle draw failed to compile; it draws on the v1 path. " + result.Log);
            return;
        }
        _drawV2 = result.Shader;
        _drawCopy = new BlockTranscoder(family.Layout, _draw!.Reflection, family.FromBlock);
        _drawRecord = new byte[family.Layout.Size];
    }

    private bool Fail(string message)
    {
        _failed = true;
        Warning?.Invoke(message);
        return false;
    }

    /// <summary>
    /// The engine includes the particle shaders use (M22 S5: and the light clusters, with storage: the particle draw is
    /// SDL3 only); null for other names.
    /// </summary>
    internal static string? Include(string name) => name is IncludeFile or ClusteredLights.IncludeFile ? LitShader.ReadResource(name) : null;

    private GpuBuffer _placeholder, _fogHeader;
    private GpuTexture _fogVolume;

    /// <summary>A small storage buffer bound for the light clusters when the camera has none (never read then).</summary>
    private GpuBuffer Placeholder()
    {
        if (_placeholder.IsNull && _device != null)
            _placeholder = _device.CreateBuffer(new BufferDesc(ClusteredLights.LightStride, BufferUsage.Storage, Name: "particle cluster placeholder"));
        return _placeholder;
    }

    /// <summary>A kernel's source as the device compiles it.</summary>
    internal static string PrepareKernel(string file, in GpuConventions conventions) =>
        ShaderPreprocessor.PrepareCompute(LitShader.ReadResource(file), "", Include, conventions);

    /// <summary>The draw program's stages as the device compiles them.</summary>
    /// <remarks>M22 S8: with <paramref name="fogVolume"/> (a device with <see cref="GpuCaps.StorageTextures3D"/>), the volumetric fog's <c>yeti_fog.glsl</c>; else it is empty.</remarks>
    internal static (string Vertex, string Fragment) PrepareDraw(in GpuConventions conventions, bool fogVolume = true)
    {
        Func<string, string?> include = name => name == FroxelFog.IncludeFile ? (fogVolume ? LitShader.ReadResource(name) : "")
            : name == "yeti_brdf.glsl" ? LitShader.ReadResource(name) : Include(name);
        return (ShaderPreprocessor.Prepare(LitShader.ReadResource(VertexFile), ShaderStage.Vertex, "", include, conventions),
            ShaderPreprocessor.Prepare(LitShader.ReadResource(FragmentFile), ShaderStage.Fragment, "", include, conventions));
    }

    private void FreeBuffers()
    {
        if (_device == null) return;
        foreach (var b in (ReadOnlySpan<GpuBuffer>)[_particles, _dead, _aliveA, _aliveB, _counters, _ranges, _emitters, _batches, _dispatch, _drawArgs, _drawList, _pairs, _quad, _placeholder])
            if (!b.IsNull) _device.Destroy(b);
        _particles = _dead = _aliveA = _aliveB = _counters = _ranges = _emitters = _batches = _dispatch = _drawArgs = _drawList = _pairs = _quad = _placeholder = default;
        _allocated = 0;
    }

    /// <summary>Frees every GPU resource (shutdown, or another device). Emitters keep their slots; their particles are gone.</summary>
    public void Unload()
    {
        FreeBuffers();
        if (_device != null)
        {
            if (!_fogHeader.IsNull) _device.Destroy(_fogHeader);
            if (!_fogVolume.IsNull) _device.Destroy(_fogVolume);
        }
        _fogHeader = default;
        _fogVolume = default;
        if (_device != null)
            foreach (var p in (ReadOnlySpan<Program?>)[_emit, _args, _simulate, _prefix, _scatter, _keys, _sort, _sortLocal, _unpack, _draw])
                p?.Release(_device);
        _emit = _args = _simulate = _prefix = _scatter = _keys = _sort = _sortLocal = _unpack = _draw = null;
        if (_drawV2 is { } v2Shader && _device != null) _device.Destroy(v2Shader);
        _drawV2 = null;
        _drawCopy = null;
        _depth = default;
        _depthFrame = long.MinValue;
        _device = null;
    }

    private void Begin(ICommandList cmd, string name, params ReadOnlySpan<StorageBinding> writes)
    {
        cmd.BeginComputePass(writes, name);
        ComputePasses++;
    }

    private void Read(ICommandList cmd, params ReadOnlySpan<StorageBinding> reads)
    {
        reads.CopyTo(_binds);
        cmd.BindStorage(_binds.AsSpan(0, reads.Length));
    }

    private static StorageBinding Of(int slot, GpuBuffer buffer) => StorageBinding.Of(slot, buffer);

    /// <summary>Fills one emitter slot's settings (the <c>Emitter</c> struct of particles_common.glsl).</summary>
    internal void WriteEmitter(Span<float> f, ParticlePool pool, bool clear)
    {
        ref readonly var c = ref pool.Config;
        ref readonly var m = ref pool.Matrix;
        f.Clear();
        f[0] = m.M11; f[1] = m.M12; f[2] = m.M13; f[3] = m.M14;
        f[4] = m.M21; f[5] = m.M22; f[6] = m.M23; f[7] = m.M24;
        f[8] = m.M31; f[9] = m.M32; f[10] = m.M33; f[11] = m.M34;
        f[12] = m.M41; f[13] = m.M42; f[14] = m.M43; f[15] = m.M44;
        const float rad = MathF.PI / 180f;
        var local = c.Space == ParticleSpace.Local;
        f[16] = (int)c.Shape;
        f[17] = c.Radius;
        f[18] = Math.Clamp(c.ConeAngle, 0f, 180f) * rad;
        f[19] = local ? 1 : 0;
        f[20] = c.BoxSize.X; f[21] = c.BoxSize.Y; f[22] = c.BoxSize.Z;
        var direction = c.Direction.LengthSquared() > 1e-12f ? Vector3.Normalize(c.Direction) : Vector3.UnitY;
        f[24] = direction.X; f[25] = direction.Y; f[26] = direction.Z; f[27] = c.Speed.Min;
        f[28] = c.Lifetime.Min; f[29] = c.Lifetime.Max; f[30] = c.Speed.Max; f[31] = c.Size.Min;
        f[32] = c.Size.Max; f[33] = c.Rotation.Min * rad; f[34] = c.Rotation.Max * rad; f[35] = c.AngularVelocity.Min * rad;
        f[36] = c.AngularVelocity.Max * rad; f[37] = c.Drag; f[38] = Math.Max(1, c.SheetColumns) * Math.Max(1, c.SheetRows); f[39] = c.RandomFrame ? 1 : 0;
        f[40] = c.Gravity.X; f[41] = c.Gravity.Y; f[42] = c.Gravity.Z; f[43] = c.Turbulence;
        f[44] = c.TurbulenceFrequency; f[45] = c.TurbulenceScroll; f[46] = (int)c.Collision; f[47] = c.Bounciness;
        f[48] = MathF.Max(c.CollisionThickness, 0f); f[49] = c.FrameRate; f[50] = Math.Max(1, c.SheetColumns); f[51] = Math.Max(1, c.SheetRows);
        Color(f[52..], c.Tint);
        var gradient = c.ColorOverLifetime;
        f[56] = gradient.Key0.Time; f[57] = gradient.Key1.Time; f[58] = gradient.Key2.Time; f[59] = gradient.Key3.Time;
        Color(f[60..], gradient.Key0.Color);
        Color(f[64..], gradient.Key1.Color);
        Color(f[68..], gradient.Key2.Color);
        Color(f[72..], gradient.Key3.Color);
        Curve(f[76..], c.SizeOverLifetime);
        Curve(f[84..], c.AlphaOverLifetime);
        f[92] = Math.Clamp(gradient.Count, 0, ColorGradient.MaxKeys);
        f[93] = Math.Clamp(c.SizeOverLifetime.Count, 0, ParticleCurve.MaxKeys);
        f[94] = Math.Clamp(c.AlphaOverLifetime.Count, 0, ParticleCurve.MaxKeys);
        f[95] = local ? new Vector3(m.M11, m.M12, m.M13).Length() : 1f;
        f[96] = c.Blend == ParticleBlend.Alpha && _settings.SortAlpha ? 1 : 0;
        f[97] = clear ? 1 : 0;
        f[98] = c.Blend == ParticleBlend.Additive ? 1 : 0;

        static void Color(Span<float> f, Color color)
        {
            f[0] = color.R / 255f;
            f[1] = color.G / 255f;
            f[2] = color.B / 255f;
            f[3] = color.A / 255f;
        }

        static void Curve(Span<float> f, in ParticleCurve curve)
        {
            f[0] = curve.Key0.Time; f[1] = curve.Key1.Time; f[2] = curve.Key2.Time; f[3] = curve.Key3.Time;
            f[4] = curve.Key0.Value; f[5] = curve.Key1.Value; f[6] = curve.Key2.Value; f[7] = curve.Key3.Value;
        }
    }

    /// <summary>A compiled kernel or the draw program, with its uniform block.</summary>
    private sealed class Program(GpuShader shader, ShaderReflection reflection, GpuComputePipeline pipeline)
    {
        public GpuShader Shader { get; } = shader;
        public ShaderReflection Reflection { get; } = reflection;
        public GpuComputePipeline Pipeline { get; } = pipeline;

        /// <summary>The uniform block (what a v2 twin's record copies).</summary>
        public byte[] Block { get; } = new byte[Math.Max(16, reflection.BlockSize)];

        /// <summary>The kernel's v2 twin on the full tier (M23b B5a), or null.</summary>
        public KernelTwin? V2 { get; set; }

        public int Find(string name) => Reflection.Find(name);

        public UniformWriter Begin() => new(Shader, Reflection, Block);

        public void Release(IGpuDevice device)
        {
            if (!Shader.IsNull) device.Destroy(Shader);
            V2?.Release(device);
        }
    }
}

using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// GPU foliage placement and culling (M22 S7, D-076; docs/design/advanced-visuals.md 3.6): every GPU layer's ring is
/// placed, culled and sorted into per-level instance lists in compute, once per camera, and drawn with indexed indirect
/// draws through the lit and depth programs. Main thread only.
/// </summary>
/// <remarks>
/// <para><b>Per frame</b> (<see cref="Prepare"/>, outside passes): the slot table (each draw slot's place in the instance
/// buffer, capacity, tint and pre-transform) and the draw table (each indirect draw's slot and index count) go up when
/// they changed, and each layer's terrain heights, terrain layer weights and density map when they changed.</para>
/// <para><b>Per camera</b> (<see cref="Cull"/>, outside passes), each its own compute pass (SDL_gpu orders nothing
/// between dispatches of one pass): the Hi-Z pyramid from the camera's last depth (one pass per level, a texture each),
/// <c>reset</c> (zero the counters), <c>place</c> (one dispatch per layer: candidates × tiles of its ring), and
/// <c>args</c> (each draw's arguments from its slot's count). Nothing is read back.</para>
/// <para><b>SDL_gpu limits (D-076 S1 addendum).</b> The arguments live in their own Storage|Indirect buffer; the instance
/// lists (Storage|Vertex) have one graphics use, as instance streams; storage binds whole (a draw slot is a range of the
/// vertex binding instead); firstInstance is 0.</para>
/// <para><b>Native full tier (M23b B5a).</b> The kernels dispatch through their v2 twins (<see cref="KernelTwin"/>: one
/// record each, buffers and Hi-Z levels through the heap); the graph's barriers order the passes. The arguments carry each
/// slot's first instance, so every draw binds the whole instance buffer (<see cref="Source"/>).</para>
/// </remarks>
internal sealed class GpuFoliage
{
    public const int InstanceStride = 72;
    public const int SlotFloats = 20;
    public const int SlotStride = SlotFloats * 4;
    private const int Group = 64;

    // Storage slots shared by the kernels (foliage_*.comp).
    public const int SlotHeights = 0, SlotSplat = 1, SlotDensity = 2, SlotSlots = 3, SlotCounters = 4, SlotInstances = 5, SlotDraws = 6, SlotArgs = 7;

    /// <summary>The compute kernels, by file.</summary>
    internal static readonly string[] KernelFiles =
        ["foliage_hiz_depth.comp", "foliage_hiz_reduce.comp", "foliage_reset.comp", "foliage_place.comp", "foliage_args.comp"];

    /// <summary>One draw slot this frame: an instance list.</summary>
    internal struct SlotInfo
    {
        public int Base, Capacity, FirstDraw, DrawCount;
    }

    private readonly FoliageSettings _settings;
    private IGpuDevice? _device;
    private bool _failed;
    private Program? _hizDepth, _hizReduce, _reset, _place, _args;
    private GpuBuffer _instances, _counters, _slots, _draws, _argsBuffer, _dummy;
    private int _instanceCapacity, _counterCapacity, _drawCapacity;
    private static readonly string[] HiZNames = ["foliage hi-z 0", "foliage hi-z 1", "foliage hi-z 2", "foliage hi-z 3", "foliage hi-z 4", "foliage hi-z 5"];
    private readonly GpuTexture[] _hiz = new GpuTexture[FoliageSettings.HiZLevels];
    private GpuTexture _hizDummy;
    private int _hizWidth, _hizHeight;

    private float[] _slotData = new float[SlotFloats * 64];
    private float[] _uploadedSlots = [];
    private uint[] _drawData = new uint[4 * 64];
    private uint[] _uploadedDraws = [];
    private SlotInfo[] _slotInfo = new SlotInfo[64];
    private int _slotCount, _drawCount;
    private readonly List<FoliageLayerState> _layers = [];

    // The camera depth for the next frame's Hi-Z.
    private GpuTexture _depth;
    private long _depthFrame = long.MinValue;
    private int _depthCamera;
    private Matrix4x4 _depthView, _depthProjection;
    private RectI _depthViewport;
    private int _depthWidth, _depthHeight;

    private readonly StorageBinding[] _binds = new StorageBinding[12];
    private readonly Vector4[] _v4 = new Vector4[FoliageSettings.MaxExclusions];

    public GpuFoliage(FoliageSettings settings) => _settings = settings;

    /// <summary>The quality caps (<see cref="RenderQuality.MaxGpuFoliageInstances"/>).</summary>
    public RenderQuality? Quality { get; set; }

    /// <summary>The device: the window's (<see cref="GpuInterop"/>) unless a test sets its own.</summary>
    public Func<IGpuDevice?> DeviceSource { get; set; } = static () => GpuInterop.HasDevice ? GpuInterop.Device : null;

    /// <summary>Where problems are reported (a kernel that doesn't compile); null drops them.</summary>
    public Action<string>? Warning { get; set; }

    /// <summary>Whether the device has compute, storage buffers and indirect draws (SDL3; not GL 3.3).</summary>
    public bool HasCompute => DeviceSource() is { } d && d.Caps.Compute && d.Caps.StorageBuffers && d.Caps.IndirectDraws;

    /// <summary>The instance budget: <see cref="FoliageSettings.MaxGpuInstances"/> capped by the quality tier.</summary>
    public int Budget => Math.Min(_settings.MaxGpuInstances, Math.Max(0, Quality?.MaxGpuFoliageInstances ?? int.MaxValue));

    /// <summary>Whether layers can be placed here: compute, a budget, and kernels that compiled.</summary>
    public bool Available => !_failed && Budget > 0 && HasCompute;

    /// <summary>Compute passes recorded in the current frame.</summary>
    public int ComputePasses { get; private set; }

    /// <summary>The candidates the last <see cref="Cull"/> evaluated.</summary>
    public long Candidates { get; private set; }

    /// <summary>Room in this frame's instance lists.</summary>
    public int Capacity { get; private set; }

    /// <summary>Whether the last <see cref="Cull"/> tested occlusion (Hi-Z).</summary>
    public bool LastHiZ { get; private set; }

    /// <summary>The camera the instance lists were last culled for (its entity id), or 0.</summary>
    public int CulledCamera { get; private set; }

    /// <summary>The slots of this frame (tests and draws).</summary>
    internal ReadOnlySpan<SlotInfo> Slots => _slotInfo.AsSpan(0, _slotCount);

    /// <summary>The draws of this frame.</summary>
    internal int DrawCount => _drawCount;

    /// <summary>The GPU buffers (tests).</summary>
    internal (GpuBuffer Instances, GpuBuffer Counters, GpuBuffer Args) Buffers => (_instances, _counters, _argsBuffer);

    /// <summary>
    /// The instances and arguments of slot <paramref name="slot"/>'s draws (its first; a model's meshes follow): the slot's
    /// range of the instance buffer, or (M23b B5a) the whole buffer when the v2 kernels wrote each draw's first instance.
    /// </summary>
    public IndirectInstances Source(int slot)
    {
        ref readonly var s = ref _slotInfo[slot];
        var instances = FirstInstanceInArgs
            ? new BufferSlice(_instances, 0, Math.Max(1, _instanceCapacity) * InstanceStride)
            : new BufferSlice(_instances, s.Base * InstanceStride, Math.Max(1, s.Capacity) * InstanceStride);
        return new IndirectInstances(instances, new BufferSlice(_argsBuffer, s.FirstDraw * IndirectArgs.DrawIndexedBytes, IndirectArgs.DrawIndexedBytes));
    }

    /// <summary>
    /// Whether the last <see cref="Cull"/> ran the v2 kernels (M23b B5a, the native full tier): the arguments then hold each
    /// slot's first instance and draws bind the whole instance buffer.
    /// </summary>
    public bool FirstInstanceInArgs { get; private set; }

    /// <summary>The dispatches the kernels' v2 twins made (M23b B5a; tests and stats).</summary>
    internal int V2Dispatches
    {
        get
        {
            var n = 0;
            foreach (var p in (ReadOnlySpan<Program?>)[_hizDepth, _hizReduce, _reset, _place, _args]) n += p?.V2?.Dispatches ?? 0;
            return n;
        }
    }

    // ---------------------------------------------------------------- per frame

    /// <summary>
    /// Lays out this frame's draw slots for <paramref name="layers"/> (the GPU ones), sizes the buffers and uploads the
    /// tables and terrain data that changed, on <paramref name="cmd"/> (outside passes). <paramref name="impostorQuad"/>
    /// is the mesh impostors draw. False when nothing can run (no device, no GPU layers, kernels failed).
    /// </summary>
    public bool Prepare(ICommandList cmd, IReadOnlyList<FoliageLayerState> layers, MeshGpu? impostorQuad, Meshes? meshes, Models? models)
    {
        ComputePasses = 0;
        _layers.Clear();
        for (var i = 0; i < layers.Count; i++) // by index: foreach over the interface would box the enumerator every frame
        {
            var l = layers[i];
            if (l.OnGpu && l.ProtoCount > 0) _layers.Add(l);
        }
        _slotCount = _drawCount = 0;
        Capacity = 0;
        var device = DeviceSource();
        if (_layers.Count == 0 || device == null || !Available) return false;
        if (!ReferenceEquals(device, _device))
        {
            Unload();
            _device = device;
        }
        if (_hizDepth == null && !Compile(device)) return false;

        // Slots and their estimated sizes.
        long wanted = 0;
        foreach (var layer in _layers)
        {
            var estimate = FoliageMath.Estimate(layer.Ring, layer.Rules.TileSize, layer.Density);
            for (var p = 0; p < layer.ProtoCount; p++)
            {
                var proto = layer.Protos[p];
                proto.CameraSlot = proto.ShadowSlot = -1;
                if (!proto.Valid) continue;
                var share = (int)Math.Min(estimate * (double)proto.Share * 1.2 + 64, int.MaxValue / 8);
                proto.CameraSlot = AddSlots(proto, share, meshes, models, impostorQuad);
                wanted += (long)share * proto.SlotCount;
                if (proto.Casts)
                {
                    proto.ShadowSlot = AddSlots(proto, share, meshes, models, impostorQuad);
                    wanted += (long)share * proto.SlotCount;
                }
            }
        }
        if (_slotCount == 0) return false;
        var scale = wanted > Budget ? Budget / (double)wanted : 1.0;
        var total = 0;
        for (var i = 0; i < _slotCount; i++)
        {
            ref var s = ref _slotInfo[i];
            s.Capacity = Math.Max(64, (int)(s.Capacity * scale));
            s.Base = total;
            total += s.Capacity;
            var o = i * SlotFloats;
            _slotData[o + 16] = BitConverter.UInt32BitsToSingle((uint)s.Base);
            _slotData[o + 17] = BitConverter.UInt32BitsToSingle((uint)s.Capacity);
        }
        Capacity = total;

        // Buffers.
        if (total > _instanceCapacity)
        {
            if (!_instances.IsNull) device.Destroy(_instances);
            _instanceCapacity = Math.Max(total, _instanceCapacity + _instanceCapacity / 4);
            _instances = device.CreateBuffer(new BufferDesc(_instanceCapacity * InstanceStride, BufferUsage.Storage | BufferUsage.Vertex, Name: "foliage instances"));
        }
        if (_slotCount > _counterCapacity)
        {
            if (!_counters.IsNull) device.Destroy(_counters);
            if (!_slots.IsNull) device.Destroy(_slots);
            _counterCapacity = Math.Max(_slotCount, _counterCapacity * 2);
            _counters = device.CreateBuffer(new BufferDesc(_counterCapacity * 4, BufferUsage.Storage, Name: "foliage counters"));
            _slots = device.CreateBuffer(new BufferDesc(_counterCapacity * SlotStride, BufferUsage.Storage, Name: "foliage slots"));
            _uploadedSlots = [];
        }
        if (Math.Max(_drawCount, 1) > _drawCapacity)
        {
            if (!_draws.IsNull) device.Destroy(_draws);
            if (!_argsBuffer.IsNull) device.Destroy(_argsBuffer);
            _drawCapacity = Math.Max(Math.Max(_drawCount, 1), _drawCapacity * 2);
            _draws = device.CreateBuffer(new BufferDesc(_drawCapacity * 16, BufferUsage.Storage, Name: "foliage draws"));
            _argsBuffer = device.CreateBuffer(new BufferDesc(_drawCapacity * IndirectArgs.DrawIndexedBytes, BufferUsage.Storage | BufferUsage.Indirect,
                Name: "foliage draw args"));
            _uploadedDraws = [];
        }
        if (_dummy.IsNull)
        {
            _dummy = device.CreateBuffer(new BufferDesc(16, BufferUsage.Storage, Name: "foliage empty"));
            cmd.UpdateBuffer(_dummy, 0, new byte[16]);
            _hizDummy = device.CreateTexture(new TextureDesc(1, 1, TextureFormat.R32F, TextureUsage.Storage, Name: "foliage hi-z none"));
        }
        if (!_slotData.AsSpan(0, _slotCount * SlotFloats).SequenceEqual(_uploadedSlots))
        {
            cmd.UpdateBuffer(_slots, 0, MemoryMarshal.AsBytes(_slotData.AsSpan(0, _slotCount * SlotFloats)));
            _uploadedSlots = _slotData.AsSpan(0, _slotCount * SlotFloats).ToArray();
        }
        if (!_drawData.AsSpan(0, _drawCount * 4).SequenceEqual(_uploadedDraws))
        {
            cmd.UpdateBuffer(_draws, 0, MemoryMarshal.AsBytes(_drawData.AsSpan(0, _drawCount * 4)));
            _uploadedDraws = _drawData.AsSpan(0, _drawCount * 4).ToArray();
        }
        foreach (var layer in _layers) UploadTerrain(device, cmd, layer);
        return true;
    }

    /// <summary>Adds the slots of one prototype (its levels, then the impostor) with their draws; returns the first.</summary>
    private int AddSlots(FoliageProto proto, int capacity, Meshes? meshes, Models? models, MeshGpu? quad)
    {
        var first = _slotCount;
        ref readonly var prototype = ref proto.Prototype;
        for (var s = 0; s < proto.SlotCount; s++)
        {
            if (_slotCount == _slotInfo.Length)
            {
                Array.Resize(ref _slotInfo, _slotCount * 2);
                Array.Resize(ref _slotData, _slotInfo.Length * SlotFloats);
            }
            var index = _slotCount++;
            ref var info = ref _slotInfo[index];
            info = new SlotInfo { Capacity = capacity, FirstDraw = _drawCount };
            var pre = Matrix4x4.Identity;
            if (s < proto.MeshLevels)
            {
                var level = prototype.Lod.GetLevel(s);
                if (level.Model.IsValid)
                {
                    if (models != null && models.TryGet(level.Model.Id, out var asset))
                    {
                        pre = asset.Transform;
                        var native = asset.Native;
                        for (var i = 0; i < native.MeshCount; i++)
                            if (asset.InLod(i, s) && native.Meshes[i].Gpu is { } gpu) AddDraw(index, gpu);
                    }
                }
                else if (level.Mesh.IsValid && meshes != null && meshes.TryGet(level.Mesh.Id, out var mesh, out _) && mesh.Gpu is { } gpu) AddDraw(index, gpu);
            }
            else if (quad != null) AddDraw(index, quad);
            info.DrawCount = _drawCount - info.FirstDraw;
            var o = index * SlotFloats;
            // The pre-transform in System.Numerics order (GLSL's column-major view of it is the column-vector matrix).
            MemoryMarshal.Write(MemoryMarshal.AsBytes(_slotData.AsSpan(o, 16)), in pre);
            _slotData[o + 18] = BitConverter.UInt32BitsToSingle(InstanceData.Pack(prototype.Material.Albedo));
            _slotData[o + 19] = 0f;
        }
        return first;
    }

    private void AddDraw(int slot, MeshGpu mesh)
    {
        if ((_drawCount + 1) * 4 > _drawData.Length) Array.Resize(ref _drawData, _drawData.Length * 2);
        var o = _drawCount++ * 4;
        var indexed = mesh.IndexCount > 0;
        _drawData[o] = (uint)slot | (indexed ? 0x80000000u : 0u);
        _drawData[o + 1] = (uint)(indexed ? mesh.IndexCount : mesh.VertexCount);
        _drawData[o + 2] = 0;
        _drawData[o + 3] = 0;
    }

    private void UploadTerrain(IGpuDevice device, ICommandList cmd, FoliageLayerState layer)
    {
        var data = layer.Terrain!;
        var heights = data.SamplesX * data.SamplesZ;
        if (!ReferenceEquals(layer.HeightsOf, data) || layer.HeightsRevision != data.HeightRevision || layer.Heights.IsNull)
        {
            Ensure(device, ref layer.Heights, ref layer.HeightsSize, heights * 4, "foliage terrain heights");
            cmd.UpdateBuffer(layer.Heights, 0, MemoryMarshal.AsBytes(data.Heights));
            layer.HeightsOf = data;
            layer.HeightsRevision = data.HeightRevision;
        }
        var splatLayer = layer.Rules.SplatLayer;
        if (splatLayer >= 0 && (!ReferenceEquals(layer.SplatOf, data) || layer.SplatRevision != data.SplatRevision || layer.SplatLayer != splatLayer || layer.Splat.IsNull))
        {
            var texels = data.SplatWidth * data.SplatDepth;
            Ensure(device, ref layer.Splat, ref layer.SplatSize, texels * 4, "foliage terrain layer");
            var weights = new float[texels]; // only when the splat changes
            for (var z = 0; z < data.SplatDepth; z++)
                for (var x = 0; x < data.SplatWidth; x++) weights[z * data.SplatWidth + x] = data.GetWeight(x, z, splatLayer);
            cmd.UpdateBuffer(layer.Splat, 0, MemoryMarshal.AsBytes(weights.AsSpan()));
            layer.SplatOf = data;
            layer.SplatRevision = data.SplatRevision;
            layer.SplatLayer = splatLayer;
        }
        if (layer.Rules.Map is { } map && (!ReferenceEquals(layer.DensityOf, map) || layer.DensityRevision != map.Revision || layer.DensityBuffer.IsNull))
        {
            Ensure(device, ref layer.DensityBuffer, ref layer.DensitySize, map.Width * map.Depth * 4, "foliage density map");
            cmd.UpdateBuffer(layer.DensityBuffer, 0, MemoryMarshal.AsBytes(map.Values));
            layer.DensityOf = map;
            layer.DensityRevision = map.Revision;
        }
    }

    private static void Ensure(IGpuDevice device, ref GpuBuffer buffer, ref int size, int bytes, string name)
    {
        if (!buffer.IsNull && size == bytes) return;
        if (!buffer.IsNull) device.Destroy(buffer);
        buffer = device.CreateBuffer(new BufferDesc(Math.Max(bytes, 16), BufferUsage.Storage, Name: name));
        size = bytes;
    }

    /// <summary>Frees a layer's buffers (its entity is gone).</summary>
    public void Release(FoliageLayerState layer)
    {
        if (_device != null)
            foreach (var b in (ReadOnlySpan<GpuBuffer>)[layer.Heights, layer.Splat, layer.DensityBuffer])
                if (!b.IsNull) _device.Destroy(b);
        layer.Heights = layer.Splat = layer.DensityBuffer = default;
        layer.HeightsSize = layer.SplatSize = layer.DensitySize = 0;
        layer.HeightsOf = layer.SplatOf = null;
        layer.DensityOf = null;
    }

    // ---------------------------------------------------------------- per camera

    /// <summary>The per-camera inputs of <see cref="Cull"/>.</summary>
    internal struct View
    {
        public int Camera;
        public Vector3 Eye;
        public Matrix4x4 ViewProjection;
        public float ProjScale;
        public bool Orthographic;
        public bool LodEnabled;
        public int ForceLevel;
        public float LodBias;
    }

    /// <summary>
    /// Records one camera's culling on <paramref name="cmd"/> (outside passes): Hi-Z from its last depth when it has one,
    /// then reset, place and args. Returns the compute passes recorded.
    /// </summary>
    public int Cull(ICommandList cmd, in View view)
    {
        if (_slotCount == 0 || _place == null || _device == null) return 0;
        var device = _device;
        var before = ComputePasses;
        // M23b B5a: the v2 twins on the full tier (all five, or none), where indirect draws may start past instance 0.
        var v2 = cmd is ICommandListV2 { DrawsV2: true } list && list.Device2.Caps2.Has(GpuFeatures2.IndirectFirstInstance) && _hizDepth!.V2 != null && _hizReduce!.V2 != null && _reset!.V2 != null && _place.V2 != null
            && _args!.V2 != null ? list : null;
        FirstInstanceInArgs = v2 != null;
        LastHiZ = _settings.HiZCulling && _depthCamera == view.Camera && _depthFrame == device.Frame - 1 && !_depth.IsNull && BuildHiZ(cmd, v2);

        Begin(cmd, "foliage reset", Of(SlotCounters, _counters));
        var r = _reset!.Begin();
        r.Set(_reset.Find("slotCount"), _slotCount);
        if (v2 != null)
        {
            ReadOnlySpan<StorageBinding> counters = [Of(SlotCounters, _counters)];
            _reset.V2!.Dispatch(cmd, v2, _reset.Block, [], counters, counters, (_slotCount + Group - 1) / Group, 1, 1, device.Frame);
        }
        else
        {
            cmd.BindComputePipeline(_reset.Pipeline);
            cmd.PushUniforms(r.Done());
            cmd.Dispatch((_slotCount + Group - 1) / Group);
        }
        cmd.EndComputePass();

        ReadOnlySpan<StorageBinding> placeWrites = [Of(SlotCounters, _counters), Of(SlotInstances, _instances)];
        Begin(cmd, "foliage place", placeWrites);
        var place = _place;
        if (v2 == null) cmd.BindComputePipeline(place.Pipeline);
        long candidates = 0;
        var frustum = Frustum.From(view.ViewProjection);
        Span<Vector4> planes = [frustum.Left, frustum.Right, frustum.Bottom, frustum.Top, frustum.Near, frustum.Far];
        foreach (var layer in _layers)
        {
            var rules = layer.Rules;
            var (gx, gz, cx, cz) = FoliageMath.Grid(view.Eye, layer.Ring, rules.TileSize);
            var tiles = (long)cx * cz;
            var cells = rules.Cells;
            if (tiles <= 0 || tiles > 65535 || layer.Ring <= 0) continue;
            candidates += tiles * cells * cells;
            var n = 0;
            _binds[n++] = Of(SlotHeights, layer.Heights);
            _binds[n++] = Of(SlotSplat, rules.SplatLayer >= 0 && !layer.Splat.IsNull ? layer.Splat : _dummy);
            _binds[n++] = Of(SlotDensity, rules.Map != null && !layer.DensityBuffer.IsNull ? layer.DensityBuffer : _dummy);
            _binds[n++] = Of(SlotSlots, _slots);
            for (var k = 0; k < FoliageSettings.HiZLevels; k++)
                _binds[n++] = StorageBinding.Of(k, LastHiZ && !_hiz[k].IsNull ? _hiz[k] : _hizDummy);
            if (v2 == null) cmd.BindStorage(_binds.AsSpan(0, n));

            var w = place.Begin();
            w.SetArray(place.Find("frustum"), planes);
            w.Set(place.Find("eye"), new Vector4(view.Eye, view.ProjScale));
            w.Set(place.Find("lod"), view.Orthographic ? 1 : 0, view.LodEnabled ? 1 : 0, view.ForceLevel, 0);
            w.Set(place.Find("lodBias"), view.LodBias);
            w.Set(place.Find("grid"), gx, gz, cx, cells);
            w.Set(place.Find("tiling"), new Vector4(rules.TileSize, layer.Ring, rules.Acceptance, 0f));
            w.Set(place.Find("seed"), unchecked((int)rules.Seed));
            var data = rules.Terrain;
            w.Set(place.Find("terrainOrigin"), new Vector4(rules.Origin, 0f));
            w.Set(place.Find("terrainSize"), new Vector4(data.Size, data.CellSize.X, data.CellSize.Y));
            w.Set(place.Find("terrainSamples"), data.SamplesX, data.SamplesZ, data.SplatWidth, data.SplatDepth);
            w.Set(place.Find("splatOn"), rules.SplatLayer >= 0 ? 1 : 0);
            if (rules.Map is { } map)
            {
                w.Set(place.Find("densityOn"), 1);
                w.Set(place.Find("densityRect"), new Vector4(map.Min, map.Size.X, map.Size.Y));
                w.Set(place.Find("densitySize"), map.Width, map.Depth);
            }
            else w.Set(place.Find("densityOn"), 0);
            w.Set(place.Find("heightLimits"), new Vector4(Finite(rules.HeightMin, -1e30f), Finite(rules.HeightMax, 1e30f), rules.CosMin, rules.CosMax));
            w.Set(place.Find("shape"), new Vector4(rules.YawRange, rules.ScaleMin, rules.ScaleMax, rules.Align));
            w.Set(place.Find("offsetUp"), rules.Offset);
            w.Set(place.Find("exclusionCount"), layer.ExclusionCount);
            if (layer.ExclusionCount > 0) w.SetArray(place.Find("exclusions"), layer.ExclusionSpan);
            WritePrototypes(ref w, place, layer);
            w.Set(place.Find("hizOn"), LastHiZ ? 1 : 0);
            if (LastHiZ) WriteHiZ(ref w, place);
            if (v2 != null)
            {
                _binds[n++] = placeWrites[0];
                _binds[n++] = placeWrites[1];
                place.V2!.Dispatch(cmd, v2, place.Block, [], _binds.AsSpan(0, n), placeWrites, (cells * cells + Group - 1) / Group, (int)tiles, 1, device.Frame);
            }
            else
            {
                cmd.PushUniforms(w.Done());
                cmd.Dispatch((cells * cells + Group - 1) / Group, (int)tiles);
            }
        }
        cmd.EndComputePass();
        Candidates = candidates;

        ReadOnlySpan<StorageBinding> argsWrites = [Of(SlotArgs, _argsBuffer)];
        Begin(cmd, "foliage args", argsWrites);
        _binds[0] = Of(SlotSlots, _slots);
        _binds[1] = Of(SlotCounters, _counters);
        _binds[2] = Of(SlotDraws, _draws);
        var a = _args!.Begin();
        a.Set(_args.Find("drawCount"), _drawCount);
        if (v2 != null)
        {
            _binds[3] = argsWrites[0];
            _args.V2!.Dispatch(cmd, v2, _args.Block, [], _binds.AsSpan(0, 4), argsWrites, Math.Max(1, (_drawCount + Group - 1) / Group), 1, 1, device.Frame);
        }
        else
        {
            cmd.BindComputePipeline(_args.Pipeline);
            cmd.BindStorage(_binds.AsSpan(0, 3));
            cmd.PushUniforms(a.Done());
            cmd.Dispatch(Math.Max(1, (_drawCount + Group - 1) / Group));
        }
        cmd.EndComputePass();
        CulledCamera = view.Camera;
        return ComputePasses - before;
    }

    private static float Finite(float value, float fallback) => float.IsFinite(value) ? value : fallback;

    /// <summary>
    /// A prototype's <c>protoThresholdsB</c>: threshold 4, the slot count, the mesh levels, and how far it casts
    /// shadows (its shadow distance, else its draw distance; 1e30 for no limit).
    /// </summary>
    internal static Vector4 ThresholdsB(FoliageProto proto)
    {
        var shadows = proto.Bounds.ShadowDistance > 0f ? proto.Bounds.ShadowDistance : proto.Bounds.DrawDistance;
        return new Vector4(proto.Thresholds[4], proto.SlotCount, proto.MeshLevels, Finite(shadows, 1e30f));
    }

    private void WritePrototypes(ref UniformWriter w, Program place, FoliageLayerState layer)
    {
        var count = layer.ProtoCount;
        Span<float> pick = stackalloc float[8];
        var rules = layer.Rules;
        for (var i = 0; i < 8; i++) pick[i] = i < rules.Prototypes ? rules.Pick[i] : 2f;
        _v4[0] = new Vector4(pick[0], pick[1], pick[2], pick[3]);
        _v4[1] = new Vector4(pick[4], pick[5], pick[6], pick[7]);
        w.SetArray(place.Find("protoPick"), _v4.AsSpan(0, 2));
        w.Set(place.Find("protoCount"), Math.Max(1, rules.Prototypes));
        for (var p = 0; p < count; p++)
        {
            var proto = layer.Protos[p];
            _v4[p] = proto.Valid ? new Vector4(proto.Bounds.Center, proto.Bounds.Radius) : Vector4.Zero;
        }
        w.SetArray(place.Find("protoBounds"), _v4.AsSpan(0, count));
        for (var p = 0; p < count; p++)
        {
            var proto = layer.Protos[p];
            // An invalid prototype (geometry not loaded) gets a negative draw distance: nothing passes.
            _v4[p] = proto.Valid
                ? new Vector4(Finite(proto.Bounds.DrawDistance, 1e30f), Finite(proto.Bounds.FadeStart, 1e30f),
                    proto.Prototype.Lod.Metric == LodMetric.Distance ? 1f : 0f, MathF.Max(proto.Prototype.Lod.FadeBand, 0f))
                : new Vector4(-1f, 0f, 0f, 0f);
        }
        w.SetArray(place.Find("protoDistance"), _v4.AsSpan(0, count));
        for (var p = 0; p < count; p++)
        {
            var t = layer.Protos[p].Thresholds;
            _v4[p] = new Vector4(t[0], t[1], t[2], t[3]);
        }
        w.SetArray(place.Find("protoThresholdsA"), _v4.AsSpan(0, count));
        for (var p = 0; p < count; p++)
        {
            var proto = layer.Protos[p];
            _v4[p] = ThresholdsB(proto);
        }
        w.SetArray(place.Find("protoThresholdsB"), _v4.AsSpan(0, count));
        for (var p = 0; p < count; p++)
        {
            var proto = layer.Protos[p];
            var lod = proto.Prototype.Lod;
            _v4[p] = new Vector4(Math.Max(proto.CameraSlot, 0), proto.ShadowSlot, (int)lod.Shadows,
                lod.ImpostorShadows == ImpostorShadows.None ? 1 : 0);
        }
        w.SetArray(place.Find("protoSlots"), _v4.AsSpan(0, count));
    }

    // ---------------------------------------------------------------- Hi-Z

    /// <summary>
    /// Remembers the open camera's depth texture and matrices for the next frame's occlusion culling, if it can be read
    /// (not the window's own depth, not multisampled). Called after the camera's GPU layers drew.
    /// </summary>
    public void CaptureDepth(IGpuDevice device, MeshDraw meshes, int camera)
    {
        var depth = meshes.Pass.Depth.Texture;
        if (depth.IsNull || !meshes.Active || meshes.DepthOnly) return;
        var desc = device.Describe(depth);
        if ((desc.Usage & TextureUsage.Sampled) == 0 || desc.SampleCount > 1 || desc.Width <= 0 || desc.Height <= 0) return;
        ref readonly var view = ref meshes.View;
        _depth = depth;
        _depthFrame = device.Frame;
        _depthCamera = camera;
        _depthView = Matrix4x4.Transpose(view.View);
        // The projection as drawn (flipped off-screen where the backend flips): its NDC maps to the depth texture's
        // texels as the texture is sampled (checked with walls on a real GPU by FoliageDeviceTests).
        _depthProjection = Matrix4x4.Transpose(view.Projection);
        _depthViewport = view.Viewport;
        _depthWidth = desc.Width;
        _depthHeight = desc.Height;
    }

    private bool BuildHiZ(ICommandList cmd, ICommandListV2? v2)
    {
        var device = _device!;
        var vp = _depthViewport;
        if (vp.Width <= 0 || vp.Height <= 0 || vp.X < 0 || vp.Y < 0 || vp.X + vp.Width > _depthWidth || vp.Y + vp.Height > _depthHeight) return false;
        var w0 = (vp.Width + 3) / 4;
        var h0 = (vp.Height + 3) / 4;
        if (w0 != _hizWidth || h0 != _hizHeight || _hiz[0].IsNull)
        {
            FreeHiZ();
            _hizWidth = w0;
            _hizHeight = h0;
            for (var k = 0; k < _hiz.Length; k++)
            {
                var (w, h) = HiZSize(k);
                _hiz[k] = device.CreateTexture(new TextureDesc(w, h, TextureFormat.R32F, TextureUsage.Storage, Name: HiZNames[k]));
            }
        }
        ReadOnlySpan<StorageBinding> level0 = [StorageBinding.Of(0, _hiz[0])];
        Begin(cmd, HiZNames[0], level0);
        var unit = _hizDepth!.Reflection.FindTexture("sceneDepth");
        if (v2 == null)
        {
            cmd.BindComputePipeline(_hizDepth.Pipeline);
            if (unit >= 0) cmd.BindTextures([new TextureBinding(unit, _depth)]);
        }
        Matrix4x4.Invert(_depthProjection, out var inverse);
        var u = _hizDepth.Begin();
        u.Set(_hizDepth.Find("source"), vp.X, vp.Y, vp.Width, vp.Height);
        u.Set(_hizDepth.Find("size"), w0, h0);
        u.Set(_hizDepth.Find("inverseProjection"), Matrix4x4.Transpose(inverse));
        u.Set(_hizDepth.Find("block"), 4); // M22 S4: the kernels are shared with the reflections' nearest-depth pyramid
        u.Set(_hizDepth.Find("nearest"), 0);
        if (v2 != null)
            _hizDepth.V2!.Dispatch(cmd, v2, _hizDepth.Block, [new TextureBinding(unit, _depth)], level0, level0, (w0 + 7) / 8, (h0 + 7) / 8, 1, device.Frame);
        else
        {
            cmd.PushUniforms(u.Done());
            cmd.Dispatch((w0 + 7) / 8, (h0 + 7) / 8);
        }
        cmd.EndComputePass();
        for (var k = 1; k < _hiz.Length; k++)
        {
            var (sw, sh) = HiZSize(k - 1);
            var (w, h) = HiZSize(k);
            ReadOnlySpan<StorageBinding> level = [StorageBinding.Of(0, _hiz[k])];
            Begin(cmd, HiZNames[k], level);
            _binds[0] = StorageBinding.Of(1, _hiz[k - 1]);
            var r = _hizReduce!.Begin();
            r.Set(_hizReduce.Find("sourceSize"), sw, sh);
            r.Set(_hizReduce.Find("size"), w, h);
            r.Set(_hizReduce.Find("nearest"), 0);
            if (v2 != null)
            {
                _binds[1] = level[0];
                _hizReduce.V2!.Dispatch(cmd, v2, _hizReduce.Block, [], _binds.AsSpan(0, 2), level, (w + 7) / 8, (h + 7) / 8, 1, device.Frame);
            }
            else
            {
                cmd.BindComputePipeline(_hizReduce.Pipeline);
                cmd.BindStorage(_binds.AsSpan(0, 1));
                cmd.PushUniforms(r.Done());
                cmd.Dispatch((w + 7) / 8, (h + 7) / 8);
            }
            cmd.EndComputePass();
        }
        return true;
    }

    /// <summary>Level <paramref name="k"/>'s size: a quarter of the viewport at 0, then halved (rounded down, at least 1).</summary>
    public (int Width, int Height) HiZSize(int k) => (Math.Max(1, _hizWidth >> k), Math.Max(1, _hizHeight >> k));

    private void WriteHiZ(ref UniformWriter w, Program place)
    {
        var vp = _depthViewport;
        w.Set(place.Find("hizLevels"), FoliageSettings.HiZLevels);
        w.Set(place.Find("hizMinRadius"), _settings.HiZMinRadius);
        w.Set(place.Find("hizViewProjection"), Matrix4x4.Transpose(_depthView * _depthProjection));
        w.Set(place.Find("hizView"), Matrix4x4.Transpose(_depthView));
        w.Set(place.Find("hizUvRect"), new Vector4((float)vp.X / _depthWidth, (float)vp.Y / _depthHeight, (float)vp.Width / _depthWidth,
            (float)vp.Height / _depthHeight));
        w.Set(place.Find("hizTexels"), new Vector4(_depthWidth, _depthHeight, vp.X, vp.Y));
        w.Set(place.Find("hizSize0"), _hizWidth, _hizHeight);
    }

    private void FreeHiZ()
    {
        for (var k = 0; k < _hiz.Length; k++)
        {
            if (!_hiz[k].IsNull) _device?.Destroy(_hiz[k]);
            _hiz[k] = default;
        }
        _hizWidth = _hizHeight = 0;
    }

    // ---------------------------------------------------------------- resources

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
                _failed = true;
                Warning?.Invoke($"The GPU foliage kernel {KernelFiles[i]} failed to compile; foliage layers place on the CPU. {result.Log}");
                return false;
            }
            programs[i] = new Program(result.Shader, result.Reflection!, device.GetComputePipeline(new ComputePipelineDesc(result.Shader)));
        }
        // M23b B5a: on the native device's full tier the kernels dispatch through their v2 twins (KernelTwin).
        for (var i = 0; i < programs.Length; i++)
            programs[i].V2 = KernelTwin.Create(device, KernelFiles[i], programs[i].Reflection, null);
        (_hizDepth, _hizReduce, _reset, _place, _args) = (programs[0], programs[1], programs[2], programs[3], programs[4]);
        return true;
    }

    /// <summary>Whether the kernels failed to compile (logged once).</summary>
    public bool Failed => _failed;

    /// <summary>A kernel's source as the device compiles it.</summary>
    internal static string PrepareKernel(string file, in GpuConventions conventions) =>
        ShaderPreprocessor.PrepareCompute(LitShader.ReadResource(file), "", static _ => null, conventions);

    /// <summary>Frees every GPU resource (shutdown, or another device).</summary>
    public void Unload()
    {
        if (_device != null)
        {
            foreach (var b in (ReadOnlySpan<GpuBuffer>)[_instances, _counters, _slots, _draws, _argsBuffer, _dummy])
                if (!b.IsNull) _device.Destroy(b);
            if (!_hizDummy.IsNull) _device.Destroy(_hizDummy);
            FreeHiZ();
            foreach (var p in (ReadOnlySpan<Program?>)[_hizDepth, _hizReduce, _reset, _place, _args]) p?.Release(_device);
        }
        _instances = _counters = _slots = _draws = _argsBuffer = _dummy = default;
        _hizDummy = default;
        _instanceCapacity = _counterCapacity = _drawCapacity = 0;
        _uploadedSlots = [];
        _uploadedDraws = [];
        _hizDepth = _hizReduce = _reset = _place = _args = null;
        _depth = default;
        _depthFrame = long.MinValue;
        _device = null;
    }

    private void Begin(ICommandList cmd, string name, params ReadOnlySpan<StorageBinding> writes)
    {
        cmd.BeginComputePass(writes, name);
        ComputePasses++;
    }

    private static StorageBinding Of(int slot, GpuBuffer buffer) => StorageBinding.Of(slot, buffer);

    /// <summary>A compiled kernel with its uniform block.</summary>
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

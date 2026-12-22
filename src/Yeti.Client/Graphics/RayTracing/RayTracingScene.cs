using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// What an instance's material gives the scene: the base colour (texture and tint), the alpha cutoff (an
/// alpha-tested surface), and whether it is two-sided or blended.
/// </summary>
/// <param name="BaseColor">The base colour texture (default: white).</param>
/// <param name="Tint">The base colour tint.</param>
/// <param name="AlphaCutoff">The alpha cutoff (0: opaque).</param>
/// <param name="TwoSided">Both faces are surfaces.</param>
/// <param name="Transparent">Blended.</param>
/// <param name="Emission">The emitted colour, linear (the GI probes' rays add it; default none).</param>
internal readonly record struct RayTracingSurface(GpuTexture BaseColor, Color Tint, float AlphaCutoff, bool TwoSided, bool Transparent, Vector3 Emission = default)
{
    /// <summary>An opaque white surface.</summary>
    public static RayTracingSurface Opaque => new(default, Color.White, 0f, false, false);
}

/// <summary>
/// The ray-tracing scene (<see cref="RayTracing"/>): once per frame, after the 3D gather, it turns the
/// render queue (every item, not culled per camera: rays leave the view) into acceleration structures on the native
/// device, and hands later passes the top level (<see cref="TopLevel"/>) and the per-instance records
/// (<see cref="Records"/>).
/// </summary>
/// <remarks>
/// <list type="number">
/// <item><b>Compaction</b> of bottom levels whose build has finished on the GPU (no waiting): the copies go before the
/// frame's passes, and the new addresses are what this frame's instances name.</item>
/// <item><b>Instances:</b> each kind adds its items' instances (<see cref="RenderableKind3D.CollectRayTracing"/>); a
/// geometry seen for the first time is queued.</item>
/// <item><b>Bottom levels:</b> the queue builds in one compute pass within <see cref="RayTracing.BuildBudgetTriangles"/>
/// (<see cref="RayTracingPolicy.BuildBatch"/>); meshes rewritten at run time are refitted every frame.</item>
/// <item><b>Top level:</b> the built geometries' instances, kept, refitted or rebuilt (<see cref="RayTracingPolicy.TopLevel"/>)
/// in a second compute pass; the records go into the frame ring every frame.</item>
/// </list>
/// GPU times come from the graph's timestamps of the two passes. Main thread only; a steady frame allocates nothing.
/// </remarks>
internal sealed class RayTracingScene(RayTracing settings)
{
    /// <summary>The bottom-level build pass's name (its GPU time is read back by it).</summary>
    public const string BottomLevelPass = "ray tracing: bottom levels";

    /// <summary>The top-level build pass's name.</summary>
    public const string TopLevelPass = "ray tracing: top level";

    /// <summary>An instance added this frame, drawn into the scene once its geometry is built.</summary>
    private struct Pending
    {
        public RayTracingGeometry Geometry;
        public Matrix4x4 World;
        public RayTracingSurface Surface;
        public byte Mask;
        public int Kind;
    }

    private IGpuDevice? _device;
    private IGpuDevice2? _device2;
    private readonly List<RayTracingGeometry> _queue = [];
    private readonly List<RayTracingGeometry> _built = [];
    private readonly List<RayTracingGeometry> _compacting = [];
    private readonly List<RayTracingGeometry> _dynamic = [];
    private Pending[] _pending = new Pending[256];
    private int _pendingCount;
    private AccelerationStructureInstance[] _instances = new AccelerationStructureInstance[256];
    private AccelerationStructureInstance[] _previous = new AccelerationStructureInstance[256];
    private RayTracingRecord[] _records = new RayTracingRecord[256];
    private int _count, _previousCount;
    private int[] _triangles = new int[64];
    private GpuAccelerationStructure _topLevel;
    private int _capacity, _refits;
    private bool _topBuilt, _warnedOverflow;
    private bool _refittedInstanced; // an instance this frame references a dynamic (refitted) bottom level
    private int _compacted;
    private readonly List<(string Pass, double Milliseconds)> _timings = [];
    private readonly (long Frame, RayTracingTopLevelAction Action)[] _actions = new (long, RayTracingTopLevelAction)[4]; // the device frames' top-level work, for their timings

    /// <summary>Where warnings go (instances over <see cref="RayTracing.MaxInstances"/>, a geometry that can't be built).</summary>
    public Action<string>? Warning { get; set; }

    /// <summary>Where the statistics lines of <see cref="RayTracing.StatisticsVariable"/> go.</summary>
    public Action<string>? Report { get; set; }

    private long _frames;
    private bool _casting = true; // whether the render item being collected casts shadows

    /// <summary>The settings.</summary>
    public RayTracing Settings => settings;

    /// <summary>Whether this frame has a top level to trace (the scene is on and its top level is built).</summary>
    public bool Ready { get; private set; }

    /// <summary>The frame's top level (default when not <see cref="Ready"/>): trace it through <see cref="TopLevelAddress"/>; declare it with <see cref="HeapUse.Traced"/>.</summary>
    public GpuAccelerationStructure TopLevel => Ready ? _topLevel : default;

    /// <summary>The top level's device address (push words for <c>yetiPushTlas</c>).</summary>
    public ulong TopLevelAddress { get; private set; }

    /// <summary>The frame's per-instance records (<see cref="RayTracingRecord"/>, indexed by the instance custom index), in the frame ring.</summary>
    public BufferSlice Records { get; private set; }

    /// <summary>The records' device address.</summary>
    public ulong RecordsAddress { get; private set; }

    /// <summary>The instances in the top level this frame.</summary>
    public int InstanceCount => _count;

    /// <summary>This frame's records (tests).</summary>
    internal ReadOnlySpan<RayTracingRecord> RecordData => _records.AsSpan(0, _count);

    // ------------------------------------------------------------------ the frame

    /// <summary>
    /// Updates the scene from the frame's render queue (<paramref name="items"/>, each kind's items through
    /// <paramref name="kinds"/>), recording its builds on the frame's command list. Off, or on a device without acceleration
    /// structures, it frees what it holds and does nothing.
    /// </summary>
    public void Update(ReadOnlySpan<RenderItem3D> items, ReadOnlySpan<RenderableKind3D> kinds)
    {
        var stats = settings.Stats;
        stats.BuiltTriangles = 0;
        stats.BuiltBottomLevels = stats.RefittedBottomLevels = 0;
        stats.TopLevelAction = RayTracingTopLevelAction.Kept;
        Ready = false;
        if (!settings.Enabled || !GpuInterop.HasDevice || GpuInterop.Device is not IGpuDevice2 device2 || !device2.Caps2.Has(GpuFeatures2.RayQuery | GpuFeatures2.Compute))
        {
            Release();
            stats.Active = false;
            return;
        }
        var device = GpuInterop.Device;
        if (!ReferenceEquals(device, _device)) Release();
        _device = device;
        _device2 = device2;
        if (GpuInterop.Commands(device) is not { } cmd || cmd is not ICommandListV2 { DrawsV2: true } list) return;
        stats.Active = true;
        ReadTimings(device2, stats);
        Compact(device2);

        _pendingCount = 0;
        foreach (ref readonly var item in items)
        {
            _casting = item.CastShadows; // the instances it adds cast ray-traced shadows (RayTracingMask.CastsShadows)
            kinds[item.Kind].CollectRayTracing(item.Payload, this);
        }
        _casting = true;

        BuildBottomLevels(cmd, list, device2, stats);
        WriteInstances(device2);
        BuildTopLevel(cmd, list, device2, stats);
        WriteRecords(cmd, device2);

        long bytes = 0;
        foreach (var g in _built) bytes += (long)g.Bytes;
        stats.BottomLevels = _built.Count;
        stats.PendingBottomLevels = _queue.Count;
        stats.BottomLevelBytes = bytes;
        stats.Compacted = _compacted;
        stats.Instances = _count;
        stats.TopLevelBytes = _topLevel.IsNull ? 0 : (long)device2.Describe(_topLevel).Bytes;
        _frames++;
        if (Report != null && RayTracing.LogStatistics && (stats.BuiltBottomLevels > 0 || _frames % 60 == 0))
            Report(FormattableString.Invariant(
                $"Ray tracing, frame {_frames}: built {stats.BuiltBottomLevels} bottom levels ({stats.BuiltTriangles} triangles, budget {settings.BuildBudgetTriangles}), {stats.RefittedBottomLevels} refitted, {stats.PendingBottomLevels} queued; {stats.BottomLevels} bottom levels, {stats.BottomLevelBytes / 1048576.0:0.0} MB ({stats.Compacted} compacted); top level {stats.TopLevelAction}, {stats.Instances} instances, {stats.TopLevelBytes / 1048576.0:0.00} MB; GPU (last measured) bottom levels {stats.BottomLevelMilliseconds:0.000} ms, top-level rebuild {stats.TopLevelRebuildMilliseconds:0.000} ms, refit {stats.TopLevelRefitMilliseconds:0.000} ms"));
    }

    /// <summary>The GPU times of the two passes in the most recent completed frame that ran them.</summary>
    private void ReadTimings(IGpuDevice2 device, RayTracingStats stats)
    {
        if (GpuInterop.Recorder is not { } recorder) return;
        _timings.Clear();
        if (!recorder.Graph.ReadTimings(device.CompletedTimestamps, _timings)) return;
        var frame = device.CompletedTimestamps[0].Frame;
        var (timedFrame, action) = _actions[(int)(frame & 3)];
        foreach (var (pass, ms) in _timings)
        {
            if (pass == BottomLevelPass) stats.BottomLevelMilliseconds = ms;
            else if (pass == TopLevelPass && timedFrame == frame)
            {
                if (action == RayTracingTopLevelAction.Refitted) stats.TopLevelRefitMilliseconds = ms;
                else stats.TopLevelRebuildMilliseconds = ms;
            }
        }
    }

    /// <summary>Compacts the built bottom levels whose compacted size is known (their build's frame has finished).</summary>
    private void Compact(IGpuDevice2 device)
    {
        for (var i = _compacting.Count - 1; i >= 0; i--)
        {
            var g = _compacting[i];
            if (g.State != RayTracingGeometryState.Built || !settings.Compaction)
            {
                g.AwaitingCompaction = false;
                _compacting.RemoveAt(i);
                continue;
            }
            var shrunk = device.TryCompact(g.BottomLevel);
            if (!shrunk && !device.Describe(g.BottomLevel).Compacted) continue;
            g.Bytes = device.Describe(g.BottomLevel).Bytes;
            g.Address = device.DeviceAddressOf(g.BottomLevel);
            g.AwaitingCompaction = false;
            if (shrunk) _compacted++;
            _compacting.RemoveAt(i);
        }
    }

    // ------------------------------------------------------------------ instances (the kinds call these)

    /// <summary>Adds an instance of <paramref name="mesh"/> placed by <paramref name="world"/> (System.Numerics order) with <paramref name="surface"/>.</summary>
    public void Add(MeshData mesh, in Matrix4x4 world, in RayTracingSurface surface, int kind)
    {
        if (mesh.Gpu is not { } gpu) return;
        var geometry = gpu.RayTracing ??= GeometryOf(gpu);
        if (geometry != null) Add(geometry, world, surface, kind);
    }

    /// <summary>Adds an instance of a geometry the caller made (a terrain's): placed by <paramref name="world"/>, with <paramref name="mask"/> (0: from the surface).</summary>
    public void Add(RayTracingGeometry geometry, in Matrix4x4 world, in RayTracingSurface surface, int kind, byte mask = 0)
    {
        if (geometry.State is RayTracingGeometryState.Failed or RayTracingGeometryState.Released) return;
        if (geometry.State == RayTracingGeometryState.New)
        {
            geometry.State = RayTracingGeometryState.Queued;
            _queue.Add(geometry);
        }
        if (_pendingCount == _pending.Length) Array.Resize(ref _pending, _pending.Length * 2);
        var bits = mask != 0 ? mask : surface.Transparent ? RayTracingMask.Transparent : surface.AlphaCutoff > 0 ? RayTracingMask.AlphaTested : RayTracingMask.Opaque;
        if (_casting && !surface.Transparent) bits |= RayTracingMask.CastsShadows;
        _pending[_pendingCount++] = new Pending { Geometry = geometry, World = world, Surface = surface, Kind = kind, Mask = bits };
    }

    /// <summary>
    /// Adds every mesh of <paramref name="asset"/> that is in LOD level <paramref name="lod"/> (the model's own LOD meshes),
    /// placed by <paramref name="world"/> (its root transform included), with each mesh's material tinted by <paramref name="tint"/>.
    /// </summary>
    public void AddModel(ModelAsset asset, int lod, in Matrix4x4 world, Color tint, float cutoff, bool twoSided, bool transparent, int kind,
        MaterialSlot[]? slots = null, LitShader? shader = null)
    {
        Material scratch = default;
        var model = asset.Native;
        for (var i = 0; i < model.MeshCount; i++)
        {
            if (!asset.InLod(i, lod)) continue;
            var index = ModelRendererKind.MaterialIndex(model, i);
            if (shader != null && MaterialSlot.Find(slots, index) is >= 0 and var at)
            {
                ref readonly var own = ref Materials.Resolve(shader.Materials, slots![at].Material, ref scratch);
                Add(model.Meshes[i], world, new RayTracingSurface(shader.TextureOf(own.Texture).Handle, ModelRendererKind.Multiply(own.Albedo, tint), own.AlphaCutoff,
                    own.TwoSided, transparent, PbrSurface.Of(own, 0).Emission.AsVector3()), kind);
                continue;
            }
            var material = ModelRendererKind.MeshMaterial(model, i);
            ref readonly var albedo = ref material.Maps[DrawMaterial.Albedo];
            var surface = new RayTracingSurface(albedo.Texture, ModelRendererKind.Multiply(albedo.Color, tint), cutoff > 0 ? cutoff : asset.Cutoff(index),
                twoSided || asset.TwoSided(index), transparent, material.Pbr.Emissive);
            Add(model.Meshes[i], world, surface, kind);
        }
    }

    /// <summary>The surface of a <see cref="Material"/> (its texture resolved through <paramref name="textures"/>).</summary>
    public static RayTracingSurface SurfaceOf(in Material material, Textures textures) =>
        new(material.Texture.IsValid ? textures.Resolve(material.Texture.Id).Handle : default, material.Albedo, material.AlphaCutoff, material.TwoSided,
            material.IsTransparent, PbrSurface.Of(material, 0).Emission.AsVector3());

    /// <summary>The geometry of a mesh on the device: its position stream and indices (null when it has no triangles).</summary>
    internal static RayTracingGeometry? GeometryOf(MeshGpu gpu)
    {
        var positions = gpu.Streams[0];
        if (positions.IsNull || gpu.VertexCount < 3) return null;
        var indexed = !gpu.Indices.IsNull && gpu.IndexCount >= 3;
        var triangles = indexed ? gpu.IndexCount / 3 : gpu.VertexCount / 3;
        var indexSize = gpu.IndexFormat == IndexFormat.UInt32 ? 4 : 2;
        return new RayTracingGeometry
        {
            Geometry = new AccelerationStructureGeometry(new BufferSlice(positions, 0, gpu.VertexCount * 12), 12, gpu.VertexCount,
                indexed ? new BufferSlice(gpu.Indices, 0, gpu.IndexCount * indexSize) : default, gpu.IndexFormat, triangles),
            Normals = gpu.Streams[2],
            Texcoords = gpu.Streams[1],
            Dynamic = gpu.Dynamic,
        };
    }

    // ------------------------------------------------------------------ bottom levels

    private void BuildBottomLevels(ICommandList cmd, ICommandListV2 list, IGpuDevice2 device, RayTracingStats stats)
    {
        // Drop what was released while queued or built (every frame, so the statistics stop counting an unloaded mesh even
        // in a frame that builds and refits nothing); then the batch within the budget.
        _queue.RemoveAll(static g => g.State != RayTracingGeometryState.Queued);
        _dynamic.RemoveAll(static g => g.State != RayTracingGeometryState.Built);
        _built.RemoveAll(static g => g.State != RayTracingGeometryState.Built);
        if (_triangles.Length < _queue.Count) _triangles = new int[Math.Max(_queue.Count, _triangles.Length * 2)];
        for (var i = 0; i < _queue.Count; i++) _triangles[i] = _queue[i].Triangles;
        var batch = RayTracingPolicy.BuildBatch(_triangles.AsSpan(0, _queue.Count), settings.BuildBudgetTriangles);
        var refits = _dynamic.Count;
        if (batch == 0 && refits == 0) return;
        cmd.BeginComputePass([], BottomLevelPass);
        try
        {
            for (var i = 0; i < refits; i++) list.BuildBottomLevel(_dynamic[i].BottomLevel, update: true);
            stats.RefittedBottomLevels = refits;
            for (var i = 0; i < batch; i++)
            {
                var g = _queue[i];
                if (!Create(device, g)) continue;
                list.BuildBottomLevel(g.BottomLevel);
                g.State = RayTracingGeometryState.Built;
                _built.Add(g);
                stats.BuiltTriangles += g.Triangles;
                stats.BuiltBottomLevels++;
                if (g.Dynamic) _dynamic.Add(g);
                else if (g.AwaitingCompaction) _compacting.Add(g);
            }
        }
        finally
        {
            cmd.EndComputePass();
        }
        _queue.RemoveRange(0, batch);
    }

    /// <summary>Makes <paramref name="g"/>'s bottom level; false (and the geometry failed, with a warning) when the device refuses it.</summary>
    private bool Create(IGpuDevice2 device, RayTracingGeometry g)
    {
        var compact = settings.Compaction && !g.Dynamic;
        var flags = g.Dynamic ? AccelerationStructureFlags.AllowUpdate | AccelerationStructureFlags.PreferFastBuild
            : compact ? AccelerationStructureFlags.AllowCompaction : AccelerationStructureFlags.None;
        try
        {
            g.BottomLevel = device.CreateAccelerationStructure(AccelerationStructureDesc.Bottom(flags, "mesh (ray tracing)", g.Geometry));
        }
        catch (ArgumentException e)
        {
            g.State = RayTracingGeometryState.Failed;
            Warning?.Invoke("A mesh can't be in the ray-tracing scene: " + e.Message);
            return false;
        }
        g.Address = device.DeviceAddressOf(g.BottomLevel);
        g.Bytes = device.Describe(g.BottomLevel).Bytes;
        g.AwaitingCompaction = compact;
        return true;
    }

    // ------------------------------------------------------------------ the top level

    private void WriteInstances(IGpuDevice2 device)
    {
        _count = 0;
        _refittedInstanced = false;
        var max = settings.MaxInstances;
        if (_instances.Length < Math.Min(_pendingCount, max))
        {
            var size = Math.Min(max, Math.Max(_pendingCount, _instances.Length * 2));
            Array.Resize(ref _instances, size);
            Array.Resize(ref _records, size);
        }
        for (var i = 0; i < _pendingCount; i++)
        {
            ref readonly var p = ref _pending[i];
            var g = p.Geometry;
            if (g.State != RayTracingGeometryState.Built) continue;
            if (_count == max)
            {
                if (!_warnedOverflow) Warning?.Invoke($"The ray-tracing scene holds at most {max} instances (RayTracing.MaxInstances); the rest are left out.");
                _warnedOverflow = true;
                break;
            }
            var s = p.Surface;
            var flags = s.TwoSided ? InstanceFlags.TriangleCullDisable : InstanceFlags.None;
            flags |= s.AlphaCutoff > 0 || s.Transparent ? InstanceFlags.ForceNoOpaque : InstanceFlags.ForceOpaque;
            if (p.World.GetDeterminant() < 0) flags |= InstanceFlags.TriangleFlipFacing;
            _refittedInstanced |= g.Dynamic; // its bottom level was refitted (or built) this frame: the top level takes its new bounds
            _instances[_count] = AccelerationStructureInstance.Create(p.World, g.Address, (uint)_count, p.Mask, flags);
            _records[_count] = Record(device, g, s, p.Kind);
            _count++;
        }
    }

    private static RayTracingRecord Record(IGpuDevice2 device, RayTracingGeometry g, in RayTracingSurface s, int kind)
    {
        var geometry = g.Geometry;
        var flags = !geometry.Indexed ? 0u : geometry.IndexFormat == IndexFormat.UInt32 ? RayTracingRecord.Indices32 : RayTracingRecord.Indices16;
        if (s.AlphaCutoff > 0) flags |= RayTracingRecord.AlphaTested;
        if (s.TwoSided) flags |= RayTracingRecord.TwoSided;
        if (s.Transparent) flags |= RayTracingRecord.Transparent;
        return new RayTracingRecord
        {
            Positions = device.DeviceAddressOf(geometry.Positions.Buffer) + (ulong)geometry.Positions.Offset,
            Normals = g.Normals.IsNull ? 0 : device.DeviceAddressOf(g.Normals),
            Texcoords = g.Texcoords.IsNull ? 0 : device.DeviceAddressOf(g.Texcoords),
            Indices = geometry.Indexed ? device.DeviceAddressOf(geometry.Indices.Buffer) + (ulong)geometry.Indices.Offset : 0,
            Flags = flags,
            BaseColorTexture = s.BaseColor.IsNull ? 0 : device.CombinedHeapIndexOf(s.BaseColor).Value,
            BaseColor = (uint)s.Tint.R | ((uint)s.Tint.G << 8) | ((uint)s.Tint.B << 16) | ((uint)s.Tint.A << 24),
            AlphaCutoff = s.AlphaCutoff,
            VertexCount = (uint)geometry.VertexCount,
            Kind = (uint)kind,
            Emission0 = Half2(s.Emission.X, s.Emission.Y),
            Emission1 = Half2(s.Emission.Z, 0f),
        };
    }

    /// <summary>Two floats as GLSL's <c>packHalf2x16</c> packs them (the first in the low half).</summary>
    internal static uint Half2(float low, float high) =>
        BitConverter.HalfToUInt16Bits((Half)low) | ((uint)BitConverter.HalfToUInt16Bits((Half)high) << 16);

    private void BuildTopLevel(ICommandList cmd, ICommandListV2 list, IGpuDevice2 device, RayTracingStats stats)
    {
        var recreated = false;
        if (_topLevel.IsNull || _capacity < _count)
        {
            if (!_topLevel.IsNull) device.Destroy(_topLevel);
            _capacity = RayTracingPolicy.Capacity(_count, settings.MaxInstances);
            _topLevel = device.CreateAccelerationStructure(AccelerationStructureDesc.Top(_capacity,
                AccelerationStructureFlags.AllowUpdate | AccelerationStructureFlags.PreferFastBuild, "scene (ray tracing)"));
            _topBuilt = false;
            recreated = true;
        }
        var current = _instances.AsSpan(0, _count);
        var action = RayTracingPolicy.TopLevel(current, _previous.AsSpan(0, _previousCount), _topBuilt, recreated, _refits, settings.TopLevelRebuildInterval,
            _refittedInstanced);
        stats.TopLevelAction = action;
        _actions[(int)(device.V1.Frame & 3)] = (device.V1.Frame, action);
        if (action != RayTracingTopLevelAction.Kept)
        {
            var slice = cmd.Transient(Math.Max(1, _count) * AccelerationStructureInstance.Size, BufferUsage.Storage, out var data);
            MemoryMarshal.AsBytes(current).CopyTo(data);
            cmd.BeginComputePass([], TopLevelPass);
            try
            {
                list.BuildTopLevel(_topLevel, slice, _count, update: action == RayTracingTopLevelAction.Refitted);
            }
            finally
            {
                cmd.EndComputePass();
            }
            if (action == RayTracingTopLevelAction.Rebuilt)
            {
                _refits = 0;
                stats.TopLevelRebuilds++;
            }
            else
            {
                _refits++;
                stats.TopLevelRefits++;
            }
            if (_previous.Length < _count) Array.Resize(ref _previous, _instances.Length);
            current.CopyTo(_previous);
            _previousCount = _count;
            _topBuilt = true;
        }
        Ready = _topBuilt;
        TopLevelAddress = device.DeviceAddressOf(_topLevel);
    }

    private void WriteRecords(ICommandList cmd, IGpuDevice2 device)
    {
        var slice = cmd.Transient(Math.Max(1, _count) * RayTracingRecord.Size, BufferUsage.Storage, out var data);
        MemoryMarshal.AsBytes(_records.AsSpan(0, _count)).CopyTo(data);
        Records = slice;
        RecordsAddress = device.DeviceAddressOf(slice.Buffer) + (ulong)slice.Offset;
    }

    // ------------------------------------------------------------------ lifetime

    /// <summary>Frees a geometry's bottom level (its mesh is being destroyed): it stays out of the scene from now on.</summary>
    public static void Release(RayTracingGeometry geometry)
    {
        if (!geometry.BottomLevel.IsNull && GpuInterop.HasDevice && GpuInterop.Device is IGpuDevice2 device) device.Destroy(geometry.BottomLevel);
        geometry.BottomLevel = default;
        geometry.State = RayTracingGeometryState.Released;
    }

    /// <summary>Frees every structure the scene holds (it went off, or the device changed); geometries can join again later.</summary>
    public void Release()
    {
        var device = _device2;
        foreach (var g in _built)
        {
            if (device != null && !g.BottomLevel.IsNull) device.Destroy(g.BottomLevel);
            g.BottomLevel = default;
            if (g.State == RayTracingGeometryState.Built) g.State = RayTracingGeometryState.New;
        }
        foreach (var g in _queue)
            if (g.State == RayTracingGeometryState.Queued) g.State = RayTracingGeometryState.New;
        _built.Clear();
        _queue.Clear();
        _compacting.Clear();
        _dynamic.Clear();
        if (device != null && !_topLevel.IsNull) device.Destroy(_topLevel);
        _topLevel = default;
        _capacity = _count = _previousCount = _refits = _pendingCount = 0;
        _topBuilt = Ready = false;
        _compacted = 0;
        _device = null;
        _device2 = null;
    }
}

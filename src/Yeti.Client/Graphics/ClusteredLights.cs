using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// The GPU side of clustered lighting (M22 S5, D-076; docs/design/advanced-visuals.md 3.4): the frame's light list in a
/// storage buffer, and per camera a compute pass that fills each cluster's light list. Main thread only; nothing is
/// read back in the frame.
/// </summary>
/// <remarks>
/// <para><b>Per frame</b> (<see cref="Upload"/>, outside passes, once): the gathered point and spot lights, strongest
/// first by their brightness at the first 3D camera, at most <see cref="ClusteredLighting.MaxLights"/>, one 64-byte record
/// each (yeti_clusters.glsl's <c>YetiLight</c>).</para>
/// <para><b>Per camera</b> (<see cref="Build"/>, outside passes): one compute pass, one thread per cluster
/// (<c>clusters_build.comp</c>), writing each cluster's first index and light count (<c>cells</c>, after a header with the view, so the lit shaders spend no uniforms on it) and its light indices
/// (<c>indices</c>, a fixed <see cref="ClusteredLighting.MaxLightsPerCluster"/> slots per cluster, so no counter has to be
/// reset and the order is deterministic). Every later camera's pass rewrites them; SDL orders the compute writes after the
/// earlier camera's reads.</para>
/// <para><b>Drawing</b> (<see cref="MeshDraw.SetClusters"/>): the three buffers are bound read-only at storage slots
/// <see cref="SlotLights"/>, <see cref="SlotCells"/> and <see cref="SlotIndices"/> in every camera section. Programs
/// compiled with storage (every <c>yeti_lighting.glsl</c> program on SDL3) read them whether or not the view is clustered,
/// so a view that isn't gets three small placeholder buffers.</para>
/// <para><b>SDL_gpu limits (D-076 S1 addendum).</b> Storage binds whole (the cluster's range is in <c>cells</c>); each
/// buffer has one graphics use, a storage read (fragment for the lit shaders, vertex for GPU particles).</para>
/// </remarks>
internal sealed class ClusteredLights
{
    /// <summary>The graphics storage slots (yeti_clusters.glsl, particles_gpu.vert): above the GPU particles' (0..11).</summary>
    public const int SlotLights = 13, SlotCells = 14, SlotIndices = 15;

    /// <summary>The kernel's storage slots (clusters_build.comp).</summary>
    public const int KernelLights = 0, KernelCells = 1, KernelIndices = 2;

    /// <summary>The kernel and the include.</summary>
    public const string KernelFile = "clusters_build.comp", IncludeFile = "yeti_clusters.glsl";

    /// <summary>One light record: 16 floats, 64 bytes.</summary>
    public const int LightFloats = 16, LightStride = LightFloats * 4;

    /// <summary>
    /// The view header at the start of the cells buffer (yeti_clusters.glsl's <c>YetiClusterView</c>): the view-projection,
    /// the grid, the depth slicing and the shadowed lights, 192 bytes; the cells follow.
    /// </summary>
    public const int HeaderBytes = 192;

    /// <summary>The shadow slots the header maps (spot lights 0..15, point lights 16..23): <see cref="Lighting"/>'s maximums.</summary>
    public const int ShadowSpotSlots = 16, ShadowPointSlots = 8;

    private const int Group = 64;

    private IGpuDevice? _device;
    private bool _failed;
    private GpuShader _shader;
    private ShaderReflection? _reflection;
    private GpuComputePipeline _pipeline;
    private byte[] _block = [];
    private GpuBuffer _lights, _cells, _indices, _placeholder;
    private int _lightCapacity, _cellCapacity, _slotCapacity;

    private float[] _lightData = new float[LightFloats * 64];
    private float[] _scores = new float[64];
    private int[] _order = new int[64];
    private int[] _pointSlot = new int[16], _spotSlot = new int[8];
    private readonly StorageBinding[] _binds = new StorageBinding[3];
    private KernelTwin? _v2;
    private readonly int[] _shadowLights = new int[ShadowSpotSlots + ShadowPointSlots];
    private readonly Vector4[] _shadowVectors = new Vector4[6];

    /// <summary>The device: the window's (<see cref="GpuInterop"/>) unless a test sets its own.</summary>
    public Func<IGpuDevice?> DeviceSource { get; set; } = static () => GpuInterop.HasDevice ? GpuInterop.Device : null;

    /// <summary>Where problems are reported (the kernel not compiling); null drops them.</summary>
    public Action<string>? Warning { get; set; }

    /// <summary>Whether the device can build clusters: compute and storage buffers (SDL3; not GL 3.3).</summary>
    public bool HasCompute => DeviceSource() is { } d && d.Caps.Compute && d.Caps.StorageBuffers;

    /// <summary>Whether clusters can be built here: the device can, and the kernel didn't fail to compile.</summary>
    public bool Available => !_failed && HasCompute;

    /// <summary>Whether the kernel failed to compile (logged once; the lit shaders then keep the uniform path).</summary>
    public bool Failed => _failed;

    /// <summary>The lights uploaded this frame.</summary>
    public int LightCount { get; private set; }

    /// <summary>The settings of the last <see cref="Upload"/>, clamped.</summary>
    public ClusteredLighting Settings { get; private set; }

    /// <summary>The cluster builds (compute passes) recorded since the last <see cref="Upload"/>.</summary>
    public int Builds { get; private set; }

    /// <summary>The view of the last <see cref="Build"/>.</summary>
    public ClusterView View { get; private set; }

    /// <summary>The dispatches the kernel's v2 twin made (M23b B5b; tests and stats).</summary>
    internal int V2Dispatches => _v2?.Dispatches ?? 0;

    /// <summary><c>YETI_DEBUG_NO_V2_CLUSTERS=1</c> keeps the cluster build on the v1 path on the native device (M23b B5b, A/B runs).</summary>
    public const string NoV2Variable = "YETI_DEBUG_NO_V2_CLUSTERS";

    /// <summary>The buffers (tests): the lights, the cells and the indices.</summary>
    internal (GpuBuffer Lights, GpuBuffer Cells, GpuBuffer Indices) Buffers => (_lights, _cells, _indices);

    /// <summary>The light-record index of gathered point light <paramref name="gathered"/> in this frame's upload, or -1 when it was left out.</summary>
    public int PointSlot(int gathered) => (uint)gathered < (uint)_pointSlot.Length ? _pointSlot[gathered] : -1;

    /// <summary>The light-record index of gathered spot light <paramref name="gathered"/>, or -1.</summary>
    public int SpotSlot(int gathered) => (uint)gathered < (uint)_spotSlot.Length ? _spotSlot[gathered] : -1;

    /// <summary>
    /// The buffers the lit programs read (<see cref="SlotLights"/>, <see cref="SlotCells"/>, <see cref="SlotIndices"/>):
    /// the real ones while <paramref name="active"/>, else the placeholder (created on first use). Default handles when
    /// the device has no storage buffers.
    /// </summary>
    public (GpuBuffer Lights, GpuBuffer Cells, GpuBuffer Indices) Bindings(bool active)
    {
        var device = DeviceSource();
        if (device == null || !device.Caps.StorageBuffers) return default;
        if (active && !_cells.IsNull) return (_lights, _cells, _indices);
        if (!ReferenceEquals(device, _device))
        {
            Unload();
            _device = device;
        }
        if (_placeholder.IsNull) _placeholder = device.CreateBuffer(new BufferDesc(HeaderBytes + LightStride, BufferUsage.Storage, Name: "cluster placeholder"));
        return (_placeholder, _placeholder, _placeholder);
    }

    // ---------------------------------------------------------------- per frame

    /// <summary>
    /// Uploads this frame's lights on <paramref name="cmd"/> (outside passes, once per frame): the strongest
    /// <see cref="ClusteredLighting.MaxLights"/> of <paramref name="points"/> and <paramref name="spots"/> as seen from
    /// <paramref name="eye"/>, and sizes the buffers for <paramref name="settings"/>. False when nothing can run (no
    /// device, the kernel failed).
    /// </summary>
    public bool Upload(ICommandList cmd, in ClusteredLighting settings, ReadOnlySpan<LightData> points, ReadOnlySpan<LightData> spots, Vector3 eye)
    {
        Builds = 0;
        LightCount = 0;
        var device = DeviceSource();
        if (device == null || !Available) return false;
        var s = settings.Clamped();
        Settings = s;
        if (!EnsureResources(device, s)) return false;

        var total = points.Length + spots.Length;
        if (_scores.Length < total)
        {
            _scores = new float[Math.Max(total, _scores.Length * 2)];
            _order = new int[_scores.Length];
        }
        if (_pointSlot.Length < points.Length) _pointSlot = new int[Math.Max(points.Length, _pointSlot.Length * 2)];
        if (_spotSlot.Length < spots.Length) _spotSlot = new int[Math.Max(spots.Length, _spotSlot.Length * 2)];
        for (var i = 0; i < points.Length; i++)
        {
            _scores[i] = -LightSelection.Score(points[i], eye);
            _order[i] = i;
            _pointSlot[i] = -1;
        }
        for (var i = 0; i < spots.Length; i++)
        {
            _scores[points.Length + i] = -LightSelection.Score(spots[i], eye);
            _order[points.Length + i] = points.Length + i;
            _spotSlot[i] = -1;
        }
        _scores.AsSpan(0, total).Sort(_order.AsSpan(0, total)); // strongest first (scores negated)

        var count = Math.Min(total, s.MaxLights);
        if (_lightData.Length < count * LightFloats) _lightData = new float[Math.Max(count * LightFloats, _lightData.Length * 2)];
        for (var k = 0; k < count; k++)
        {
            var index = _order[k];
            var spot = index >= points.Length;
            ref readonly var light = ref spot ? ref spots[index - points.Length] : ref points[index];
            if (spot) _spotSlot[index - points.Length] = k;
            else _pointSlot[index] = k;
            Write(_lightData.AsSpan(k * LightFloats, LightFloats), light, spot);
        }
        LightCount = count;
        if (count > 0) cmd.UpdateBuffer(_lights, 0, MemoryMarshal.AsBytes(_lightData.AsSpan(0, count * LightFloats)));
        return true;
    }

    /// <summary>Writes one light record (yeti_clusters.glsl's <c>YetiLight</c>).</summary>
    internal static void Write(Span<float> f, in LightData light, bool spot)
    {
        f.Clear();
        f[0] = light.Position.X; f[1] = light.Position.Y; f[2] = light.Position.Z; f[3] = light.Range;
        f[4] = light.Color.X; f[5] = light.Color.Y; f[6] = light.Color.Z; f[7] = spot ? 1f : 0f;
        f[13] = light.CastShadows ? 1f : 0f; // M23b B2: ray-traced shadows trace every light that casts (extra.y)
        if (!spot) return;
        f[8] = light.Direction.X; f[9] = light.Direction.Y; f[10] = light.Direction.Z; f[11] = light.Cone.X;
        f[12] = light.Cone.Y;
    }

    // ---------------------------------------------------------------- per camera

    /// <summary>
    /// Records one camera's cluster build on <paramref name="cmd"/> (outside passes), after this frame's
    /// <see cref="Upload"/>: the cells, the indices and the view header, with the light records of the view's shadowed spot
    /// and point lights (in shadow-slot order, -1 for none; see <see cref="PointSlot"/>) and the heat-map scale (0 off).
    /// False when nothing was built (no lights, or nothing uploaded).
    /// </summary>
    public bool Build(ICommandList cmd, in ClusterView view, ReadOnlySpan<int> spotShadowLights = default, ReadOnlySpan<int> pointShadowLights = default,
        float heatScale = 0f)
    {
        if (_device == null || _pipeline.IsNull || LightCount == 0 || _cells.IsNull) return false;
        var s = Settings;
        View = view;
        // M23b B5b: on the full tier the kernel dispatches through its v2 twin (one record, the three buffers by heap index;
        // the graph orders it after the lights' upload and before this camera's readers).
        var v2 = cmd is ICommandListV2 { DrawsV2: true } list && _v2 != null ? list : null;
        ReadOnlySpan<StorageBinding> writes = [StorageBinding.Of(KernelCells, _cells), StorageBinding.Of(KernelIndices, _indices)];
        cmd.BeginComputePass(writes, "light clusters");
        _binds[0] = StorageBinding.Of(KernelLights, _lights);
        if (v2 == null)
        {
            cmd.BindComputePipeline(_pipeline);
            cmd.BindStorage(_binds.AsSpan(0, 1));
        }
        var reflection = _reflection!;
        var w = new UniformWriter(_shader, reflection, _block);
        w.Set(reflection.Find("view"), Matrix4x4.Transpose(view.View));
        w.Set(reflection.Find("inverseProjection"), Matrix4x4.Transpose(view.InverseProjection));
        w.Set(reflection.Find("grid"), view.X, view.Y, view.Z, LightCount);
        w.Set(reflection.Find("depth"), new Vector4(view.Near, view.SliceScale, s.MaxLightsPerCluster, heatScale));
        w.Set(reflection.Find("viewProj"), Matrix4x4.Transpose(view.View * view.Projection));
        _shadowLights.AsSpan().Fill(-1);
        spotShadowLights[..Math.Min(spotShadowLights.Length, ShadowSpotSlots)].CopyTo(_shadowLights);
        pointShadowLights[..Math.Min(pointShadowLights.Length, ShadowPointSlots)].CopyTo(_shadowLights.AsSpan(ShadowSpotSlots));
        for (var i = 0; i < 6; i++)
            _shadowVectors[i] = new Vector4(_shadowLights[i * 4], _shadowLights[i * 4 + 1], _shadowLights[i * 4 + 2], _shadowLights[i * 4 + 3]);
        w.SetArray(reflection.Find("shadowLights"), _shadowVectors); // floats, exact for these small indices
        var groups = (view.Count + Group - 1) / Group;
        if (v2 != null)
        {
            _ = w.Done(); // the values stay in the block, which the twin's record copies
            _binds[1] = writes[0];
            _binds[2] = writes[1];
            _v2!.Dispatch(cmd, v2, _block, [], _binds, writes, groups, 1, 1, _device.Frame);
        }
        else
        {
            cmd.PushUniforms(w.Done());
            cmd.Dispatch(groups);
        }
        cmd.EndComputePass();
        Builds++;
        return true;
    }

    /// <summary>The cluster grid of <paramref name="settings"/> for a camera.</summary>
    public static ClusterView ViewOf(in ClusteredLighting settings, in CameraView camera) =>
        new(camera.View, camera.Projection, camera.Near, camera.Far, settings.TilesX, settings.TilesY, settings.Slices);

    // ---------------------------------------------------------------- resources

    private bool EnsureResources(IGpuDevice device, in ClusteredLighting s)
    {
        if (!ReferenceEquals(device, _device))
        {
            Unload();
            _device = device;
        }
        if (_pipeline.IsNull && !Compile(device)) return false;
        var clusters = s.TilesX * s.TilesY * s.Slices;
        var slots = clusters * s.MaxLightsPerCluster;
        if (_lights.IsNull || _lightCapacity != s.MaxLights)
        {
            if (!_lights.IsNull) device.Destroy(_lights);
            _lightCapacity = s.MaxLights;
            _lights = device.CreateBuffer(new BufferDesc(_lightCapacity * LightStride, BufferUsage.Storage, Name: "cluster lights"));
        }
        if (_cells.IsNull || _cellCapacity != clusters || _slotCapacity != slots)
        {
            if (!_cells.IsNull) device.Destroy(_cells);
            if (!_indices.IsNull) device.Destroy(_indices);
            _cellCapacity = clusters;
            _slotCapacity = slots;
            _cells = device.CreateBuffer(new BufferDesc(HeaderBytes + clusters * 8, BufferUsage.Storage, Name: "cluster cells"));
            _indices = device.CreateBuffer(new BufferDesc(slots * sizeof(uint), BufferUsage.Storage, Name: "cluster indices"));
        }
        return true;
    }

    private bool Compile(IGpuDevice device)
    {
        var result = device.CreateComputeShader(new ComputeShaderDesc(PrepareKernel(device.Conventions), KernelFile));
        if (!result.Ok)
        {
            _failed = true;
            Warning?.Invoke("The clustered lighting kernel failed to compile; lit surfaces keep the uniform light arrays. " + result.Log);
            return false;
        }
        _shader = result.Shader;
        _reflection = result.Reflection!;
        _block = new byte[Math.Max(16, _reflection.BlockSize)];
        _pipeline = device.GetComputePipeline(new ComputePipelineDesc(result.Shader));
        // M23b B5b: on the native device's full tier the kernel dispatches through its v2 twin (KernelTwin).
        _v2 = KernelTwin.Create(device, KernelFile, _reflection, null, NoV2Variable);
        return true;
    }

    /// <summary>The kernel's source as the device compiles it.</summary>
    internal static string PrepareKernel(in GpuConventions conventions) =>
        ShaderPreprocessor.PrepareCompute(LitShader.ReadResource(KernelFile), "", static _ => null, conventions);

    /// <summary>Frees every GPU resource (shutdown, or another device).</summary>
    public void Unload()
    {
        if (_device != null)
        {
            foreach (var b in (ReadOnlySpan<GpuBuffer>)[_lights, _cells, _indices, _placeholder])
                if (!b.IsNull) _device.Destroy(b);
            if (!_shader.IsNull) _device.Destroy(_shader);
            _v2?.Release(_device);
        }
        _v2 = null;
        _lights = _cells = _indices = _placeholder = default;
        _lightCapacity = _cellCapacity = _slotCapacity = 0;
        _shader = default;
        _pipeline = default;
        _reflection = null;
        _device = null;
        LightCount = 0;
    }
}

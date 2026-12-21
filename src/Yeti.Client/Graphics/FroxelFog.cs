using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>One <see cref="FogVolume"/> to draw this frame: its component and its world matrix (row vectors).</summary>
internal readonly record struct FogVolumeSource(Matrix4x4 World, FogVolume Volume);

/// <summary>
/// What one camera's fog is lit with (<see cref="FroxelFog.Build"/>): the renderer's directional lights and shadow
/// cascades, the ambient and image-based light, the light clusters, and whether the camera runs temporal anti-aliasing.
/// </summary>
internal ref struct FogLightInputs
{
    /// <summary>The directional lights' travel directions and colours times intensities (display values).</summary>
    public ReadOnlySpan<Vector3> DirDirection, DirColor;

    /// <summary>The shadow-casting directional light's index in <see cref="DirDirection"/>, or -1.</summary>
    public int ShadowLight;

    /// <summary>The camera's fitted cascades, or null when the directional light casts no shadow for it.</summary>
    public ShadowMap? Shadows;

    /// <summary>The ambient from above and below, colour times intensity (display values).</summary>
    public Vector3 AmbientUp, AmbientDown;

    /// <summary>0 hemispheric ambient, 1 the sky's image-based irradiance, 2 that matched to the ambient (<see cref="ImageBasedLighting.MatchAmbient"/>).</summary>
    public int IblMode;

    /// <summary>The IBL's diffuse intensity and atlas rows.</summary>
    public float IblDiffuse, IblRows;

    /// <summary>The IBL atlas (unit 12), or default.</summary>
    public GpuTexture IblAtlas;

    /// <summary>Whether the view lights from its clusters, and the cluster buffers bound either way (placeholders when not).</summary>
    public bool Clustered;

    /// <summary>The cluster buffers (lights, cells, indices).</summary>
    public GpuBuffer ClusterLights, ClusterCells, ClusterIndices;

    /// <summary>Whether the camera runs temporal anti-aliasing (jittered samples, blended with history).</summary>
    public bool Temporal;

    /// <summary>The camera-cut thresholds after which the history is dropped (<see cref="TemporalAntiAliasing.CutDistance"/>, <see cref="TemporalAntiAliasing.CutAngle"/>).</summary>
    public float CutDistance, CutAngle;

    /// <summary>Whether to build at full resolution (else half the tiles).</summary>
    public bool FullResolution;

    /// <summary>The camera's key for its history (the entity id; -1 for none).</summary>
    public int CameraKey;
}

/// <summary>
/// The GPU side of volumetric fog (M22 S8, D-076; docs/design/advanced-visuals.md 3.7): the froxel volumes and per camera
/// three compute passes (inject, scatter, integrate) whose result every lit surface, the sky and GPU particles read
/// (<c>yeti_fog.glsl</c>). Main thread only; nothing is read back in the frame.
/// </summary>
/// <remarks>
/// <para><b>Per frame</b> (<see cref="Upload"/>, outside passes, once): the <see cref="FogVolume"/> records, 112 bytes each.</para>
/// <para><b>Per camera</b> (<see cref="Build"/>, outside passes), each dependent dispatch in its own compute pass (SDL
/// doesn't order dispatches within one, D-076 S1):</para>
/// <list type="number">
/// <item><c>fog_inject.comp</c>: height fog, noise and volumes into the shared material and emissive volumes;</item>
/// <item><c>fog_scatter.comp</c>: lights, shadows, ambient and clustered lights, phase, then the temporal blend with
/// the camera's previous scattering volume (its own pair, flipped each frame) into the current one;</item>
/// <item><c>fog_integrate.comp</c>: front to back into the shared integrated volume, plus the view header.</item>
/// </list>
/// <para><b>Drawing</b> (<see cref="MeshDraw.SetFog"/>): the header (storage buffer <see cref="SlotHeader"/>) and the
/// integrated volume (storage texture <see cref="SlotVolume"/>, read with <c>imageLoad</c>: SDL_gpu can't sample a texture
/// graphics stages also read as storage, and every texture unit is taken) are bound in every camera section; a view
/// without fog gets placeholders whose header says "off". Storage-only volumes have no sampled usage.</para>
/// <para><b>Limits (D-076 S1).</b> 3D textures can't be read back or copied (the device test reads a slice through a
/// compute pass); the scattering volumes are sampled in compute only (the history), never in graphics.</para>
/// </remarks>
internal sealed class FroxelFog
{
    /// <summary>The graphics storage slots (yeti_fog.glsl): buffer 12 for the header, texture 12 for the integrated volume.</summary>
    public const int SlotHeader = 12, SlotVolume = 12;

    /// <summary>The graphics include and the kernels' shared include.</summary>
    public const string IncludeFile = "yeti_fog.glsl", CommonFile = "fog_common.glsl";

    /// <summary>The kernels, in pass order.</summary>
    public static readonly string[] KernelFiles = ["fog_inject.comp", "fog_scatter.comp", "fog_integrate.comp"];

    /// <summary>The header: view-projection, eye, forward, slicing and grid (yeti_fog.glsl's <c>YetiFogView</c>), 144 bytes.</summary>
    public const int HeaderBytes = 144;

    /// <summary>One volume record (fog_inject.comp's <c>FogVolumeRecord</c>): 28 floats, 112 bytes.</summary>
    public const int VolumeFloats = 28, VolumeStride = VolumeFloats * 4;

    /// <summary>The volume format: RGBA16F.</summary>
    public const TextureFormat Format = TextureFormat.Rgba16F;

    /// <summary>Frames a camera's history is kept without being used.</summary>
    private const int StaleFrames = 120;

    private sealed class Kernel(GpuShader shader, ShaderReflection reflection, GpuComputePipeline pipeline)
    {
        public readonly GpuShader Shader = shader;
        public readonly ShaderReflection Reflection = reflection;
        public readonly GpuComputePipeline Pipeline = pipeline;
        public readonly byte[] Block = new byte[Math.Max(16, reflection.BlockSize)];
        public UniformWriter Begin() => new(Shader, Reflection, Block);

        /// <summary>The kernel's v2 twin on the full tier (M23b B5a), or null.</summary>
        public KernelTwin? V2;
    }

    private sealed class CameraState
    {
        public GpuTexture A, B;
        public (int X, int Y, int Z) Grid;
        public bool Flip, HasPrevious;
        public FroxelView Previous;
        public long Frame, LastUsed;
    }

    private IGpuDevice? _device;
    private bool _failed;
    private Kernel? _inject, _scatter, _integrate;
    private GpuTexture _material, _emissive, _integrated, _placeholderVolume;
    private GpuBuffer _volumes, _header, _placeholderHeader;
    private (int X, int Y, int Z) _sharedGrid;
    private int _volumeCapacity;
    private float[] _volumeData = new float[VolumeFloats * 4];
    private FogVolumeSource[] _sorted = new FogVolumeSource[16];
    private float[] _distances = new float[16];
    private readonly Dictionary<int, CameraState> _cameras = [];
    private readonly List<int> _stale = [];
    private readonly StorageBinding[] _binds = new StorageBinding[5];
    private readonly StorageBinding[] _v2Storage = new StorageBinding[8];
    private readonly TextureBinding[] _textures = new TextureBinding[3];
    private readonly Matrix4x4[] _cascadeVP = new Matrix4x4[4];
    private readonly Vector4[] _cascadeRect = new Vector4[4];
    private readonly Vector4[] _dir = new Vector4[4], _dirColor = new Vector4[4];
    private long _frame;

    /// <summary>The device: the window's (<see cref="GpuInterop"/>) unless a test sets its own.</summary>
    public Func<IGpuDevice?> DeviceSource { get; set; } = static () => GpuInterop.HasDevice ? GpuInterop.Device : null;

    /// <summary>Where problems are reported (a kernel not compiling); null drops them.</summary>
    public Action<string>? Warning { get; set; }

    /// <summary>The scaled time the noise drifts with (seconds); the client sets it to <see cref="Time.Elapsed"/>.</summary>
    public Func<double> Clock { get; set; } = static () => 0;

    /// <summary>Whether the device can run the fog: compute, storage buffers and 3D storage textures (SDL3; not GL 3.3).</summary>
    public bool HasCompute => DeviceSource() is { } d && Supported(d.Caps);

    /// <summary>Whether <paramref name="caps"/> can run the fog.</summary>
    public static bool Supported(in GpuCaps caps) => caps.Compute && caps.StorageBuffers && caps.Textures3D && caps.StorageTextures3D;

    /// <summary>Whether fog can be built here: the device can, and no kernel failed to compile.</summary>
    public bool Available => !_failed && HasCompute;

    /// <summary>Whether a kernel failed to compile (logged once; surfaces keep the distance fog).</summary>
    public bool Failed => _failed;

    /// <summary>The settings of the last <see cref="Upload"/>, clamped.</summary>
    public VolumetricFog Settings { get; private set; }

    /// <summary>The volumes uploaded this frame.</summary>
    public int VolumeCount { get; private set; }

    /// <summary>The camera builds recorded since the last <see cref="Upload"/>.</summary>
    public int Builds { get; private set; }

    /// <summary>The view of the last <see cref="Build"/>.</summary>
    public FroxelView View { get; private set; }

    /// <summary>Whether the last <see cref="Build"/> blended with history.</summary>
    public bool LastUsedHistory { get; private set; }

    /// <summary>The shared volumes and buffers (tests): material, emissive, integrated, the header and the volume records.</summary>
    internal (GpuTexture Material, GpuTexture Emissive, GpuTexture Integrated, GpuBuffer Header, GpuBuffer Volumes) Resources =>
        (_material, _emissive, _integrated, _header, _volumes);

    /// <summary>The dispatches the kernels' v2 twins made (M23b B5a; tests and stats).</summary>
    internal int V2Dispatches => (_inject?.V2?.Dispatches ?? 0) + (_scatter?.V2?.Dispatches ?? 0) + (_integrate?.V2?.Dispatches ?? 0);

    /// <summary>The cameras with a scattering history (tests).</summary>
    internal int CameraStates => _cameras.Count;

    /// <summary>
    /// The header and volume the surfaces read (<see cref="SlotHeader"/>, <see cref="SlotVolume"/>): the real ones while
    /// <paramref name="active"/> (after a <see cref="Build"/>), else placeholders (created on first use) whose header says
    /// "off". Default handles when the device has no 3D storage textures.
    /// </summary>
    public (GpuBuffer Header, GpuTexture Volume) Bindings(bool active)
    {
        var device = DeviceSource();
        if (device == null || !device.Caps.StorageBuffers || !device.Caps.StorageTextures3D) return default;
        if (active && !_header.IsNull && !_integrated.IsNull) return (_header, _integrated);
        Bind(device);
        if (_placeholderHeader.IsNull)
            _placeholderHeader = device.CreateBuffer(new BufferDesc(HeaderBytes, BufferUsage.Storage, Name: "fog placeholder header"), new byte[HeaderBytes]);
        if (_placeholderVolume.IsNull)
            _placeholderVolume = device.CreateTexture(new TextureDesc(1, 1, Format, TextureUsage.Storage, Name: "fog placeholder volume", Depth: 2));
        return (_placeholderHeader, _placeholderVolume);
    }

    private void Bind(IGpuDevice device)
    {
        if (ReferenceEquals(device, _device)) return;
        Unload();
        _device = device;
    }

    // ---------------------------------------------------------------- per frame

    /// <summary>
    /// Starts a frame (outside passes, once, before any <see cref="Build"/>): clamps <paramref name="settings"/> and uploads
    /// the <see cref="VolumetricFog.MaxVolumes"/> enabled volumes of <paramref name="volumes"/> nearest to
    /// <paramref name="eye"/>. False when nothing can run (no device, a kernel failed).
    /// </summary>
    public bool Upload(ICommandList cmd, in VolumetricFog settings, ReadOnlySpan<FogVolumeSource> volumes, Vector3 eye)
    {
        Builds = 0;
        VolumeCount = 0;
        _frame++;
        var device = DeviceSource();
        if (device == null || !Available) return false;
        Bind(device);
        if (_inject == null && !Compile(device)) return false;
        var s = settings.Clamped();
        Settings = s;
        PruneCameras();

        // The enabled volumes, nearest first when there are more than the cap.
        if (_sorted.Length < volumes.Length)
        {
            _sorted = new FogVolumeSource[Math.Max(volumes.Length, _sorted.Length * 2)];
            _distances = new float[_sorted.Length];
        }
        var n = 0;
        foreach (var v in volumes)
        {
            if (!v.Volume.Enabled || !(v.Volume.Density > 0f || v.Volume.EmissionIntensity > 0f)) continue;
            _distances[n] = Vector3.DistanceSquared(v.World.Translation, eye);
            _sorted[n++] = v;
        }
        if (n > s.MaxVolumes) _distances.AsSpan(0, n).Sort(_sorted.AsSpan(0, n));
        var count = Math.Min(n, s.MaxVolumes);
        var capacity = Math.Max(4, count);
        if (_volumes.IsNull || _volumeCapacity < capacity)
        {
            if (!_volumes.IsNull) device.Destroy(_volumes);
            _volumeCapacity = Math.Max(capacity, _volumeCapacity * 2);
            _volumes = device.CreateBuffer(new BufferDesc(_volumeCapacity * VolumeStride, BufferUsage.Storage, Name: "fog volumes"));
        }
        if (_volumeData.Length < count * VolumeFloats) _volumeData = new float[Math.Max(count * VolumeFloats, _volumeData.Length * 2)];
        for (var i = 0; i < count; i++) Write(_volumeData.AsSpan(i * VolumeFloats, VolumeFloats), _sorted[i]);
        VolumeCount = count;
        if (count > 0) cmd.UpdateBuffer(_volumes, 0, MemoryMarshal.AsBytes(_volumeData.AsSpan(0, count * VolumeFloats)));
        return true;
    }

    /// <summary>Writes one volume record (fog_inject.comp's <c>FogVolumeRecord</c>; the matrix in memory order, which GLSL reads as its row-vector use).</summary>
    internal static void Write(Span<float> f, in FogVolumeSource source)
    {
        f.Clear();
        var inverse = Matrix4x4.Invert(source.World, out var i) ? i : default; // a degenerate scale: the volume holds nothing
        MemoryMarshal.Write(MemoryMarshal.AsBytes(f[..16]), inverse);
        var v = source.Volume;
        f[16] = Math.Clamp(float.IsFinite(v.Density) ? v.Density : 0f, 0f, 100f);
        f[17] = Math.Clamp(float.IsFinite(v.EdgeFalloff) ? v.EdgeFalloff : 0f, 0f, 1f);
        f[18] = v.Shape == FogVolumeShape.Sphere ? 1f : 0f;
        var albedo = Linear(v.Albedo, 1f);
        f[20] = albedo.X; f[21] = albedo.Y; f[22] = albedo.Z;
        var emission = Linear(v.Emission, Math.Clamp(float.IsFinite(v.EmissionIntensity) ? v.EmissionIntensity : 0f, 0f, 100f));
        f[24] = emission.X; f[25] = emission.Y; f[26] = emission.Z;
    }

    /// <summary>A display colour in linear light (yeti_brdf.glsl's <c>yetiToLinear</c>), times <paramref name="intensity"/>.</summary>
    internal static Vector3 Linear(Color c, float intensity) =>
        new Vector3(MathF.Pow(c.R / 255f, 2.2f), MathF.Pow(c.G / 255f, 2.2f), MathF.Pow(c.B / 255f, 2.2f)) * intensity;

    private void PruneCameras()
    {
        _stale.Clear();
        foreach (var (key, state) in _cameras)
            if (_frame - state.LastUsed > StaleFrames) _stale.Add(key);
        foreach (var key in _stale)
        {
            FreeCamera(_cameras[key]);
            _cameras.Remove(key);
        }
    }

    // ---------------------------------------------------------------- per camera

    /// <summary>The froxel view of <paramref name="camera"/> for the clamped <paramref name="settings"/> at <paramref name="grid"/>.</summary>
    public static FroxelView ViewOf(in VolumetricFog settings, in CameraView camera, (int X, int Y, int Z) grid) =>
        new(camera.View, camera.Projection, camera.Position, camera.Forward, settings.FirstSliceDepth, settings.Distance, grid.X, grid.Y, grid.Z);

    /// <summary>
    /// Records one camera's fog (outside passes), after this frame's <see cref="Upload"/>: the three passes, lit with
    /// <paramref name="inputs"/>. False when nothing was built.
    /// </summary>
    public bool Build(ICommandList cmd, in CameraView camera, in FogLightInputs inputs)
    {
        var device = _device;
        if (device == null || _inject == null || _scatter == null || _integrate == null || _volumes.IsNull) return false;
        var s = Settings;
        var grid = s.Grid(inputs.FullResolution);
        EnsureShared(device, grid);
        var state = Camera(device, inputs.CameraKey, grid);
        var view = ViewOf(s, camera, grid);
        View = view;

        var temporal = inputs.Temporal && s.TemporalBlend > 0f;
        var history = temporal && state.HasPrevious
            && !TemporalMath.IsCut(state.Previous.Eye, state.Previous.Forward, view.Eye, view.Forward, inputs.CutDistance, inputs.CutAngle);
        LastUsedHistory = history;
        var jitter = FroxelMath.Jitter(state.Frame, temporal);
        var current = state.Flip ? state.B : state.A;
        var previous = state.Flip ? state.A : state.B;
        int gx = grid.X, gy = grid.Y, gz = grid.Z;

        // M23b B5a: on the full tier the three kernels dispatch through their v2 twins (one record each, the volumes, buffers
        // and atlases through the heap). Each dependent dispatch keeps its own compute pass: there they are graph passes,
        // and the graph's barriers order them.
        var v2 = cmd is ICommandListV2 { DrawsV2: true } list && _inject.V2 != null && _scatter.V2 != null && _integrate.V2 != null ? list : null;

        // 1. Inject.
        ReadOnlySpan<StorageBinding> injectWrites = [StorageBinding.Of(0, _material), StorageBinding.Of(1, _emissive)];
        cmd.BeginComputePass(injectWrites, "fog inject");
        _binds[0] = StorageBinding.Of(0, _volumes);
        if (v2 == null)
        {
            cmd.BindComputePipeline(_inject.Pipeline);
            cmd.BindStorage(_binds.AsSpan(0, 1));
        }
        var w = _inject.Begin();
        SetView(ref w, _inject.Reflection, view, jitter);
        var r = _inject.Reflection;
        w.Set(r.Find("height"), new Vector4(s.Density, s.HeightFalloff, s.BaseHeight, VolumeCount));
        w.Set(r.Find("albedo"), new Vector4(Linear(s.Albedo, 1f), 0f));
        w.Set(r.Find("noise"), new Vector4(s.NoiseScale, s.NoiseStrength, 0f, 0f));
        w.Set(r.Find("windOffset"), new Vector4(s.Wind * (float)Clock(), 0f));
        if (v2 != null)
        {
            _v2Storage[0] = _binds[0];
            _v2Storage[1] = injectWrites[0];
            _v2Storage[2] = injectWrites[1];
            _inject.V2!.Dispatch(cmd, v2, _inject.Block, [], _v2Storage.AsSpan(0, 3), injectWrites, Groups(gx, 4), Groups(gy, 4), Groups(gz, 4), device.Frame);
        }
        else
        {
            cmd.PushUniforms(w.Done());
            cmd.Dispatch(Groups(gx, 4), Groups(gy, 4), Groups(gz, 4));
        }
        cmd.EndComputePass();

        // 2. Scatter (and the temporal blend).
        ReadOnlySpan<StorageBinding> scatterWrites = [StorageBinding.Of(2, current)];
        cmd.BeginComputePass(scatterWrites, "fog scatter");
        _binds[0] = StorageBinding.Of(0, _material);
        _binds[1] = StorageBinding.Of(1, _emissive);
        _binds[2] = StorageBinding.Of(ClusteredLights.SlotLights, inputs.ClusterLights);
        _binds[3] = StorageBinding.Of(ClusteredLights.SlotCells, inputs.ClusterCells);
        _binds[4] = StorageBinding.Of(ClusteredLights.SlotIndices, inputs.ClusterIndices);
        if (v2 == null)
        {
            cmd.BindComputePipeline(_scatter.Pipeline);
            cmd.BindStorage(_binds.AsSpan(0, inputs.ClusterCells.IsNull ? 2 : 5));
        }
        r = _scatter.Reflection;
        var shadows = s.Shadows && inputs.ShadowLight >= 0 && inputs.Shadows is { Active: true, CascadeCount: > 0 } ? inputs.Shadows : null;
        var n = 0;
        if (v2 == null) AddTexture(ref n, r, "fogHistory", previous); // v2: a 3D heap slot (no combined slot), at image slot 3
        AddTexture(ref n, r, "shadowMap", shadows != null ? shadows.Atlas.Target.Depth : device.White);
        AddTexture(ref n, r, "yetiIbl", inputs.IblMode > 0 && !inputs.IblAtlas.IsNull ? inputs.IblAtlas : device.White);
        if (n > 0 && v2 == null) cmd.BindTextures(_textures.AsSpan(0, n));
        w = _scatter.Begin();
        SetView(ref w, r, view, jitter);
        var dirs = Math.Min(4, Math.Min(inputs.DirDirection.Length, inputs.DirColor.Length));
        for (var i = 0; i < dirs; i++)
        {
            _dir[i] = new Vector4(inputs.DirDirection[i], 0f);
            _dirColor[i] = new Vector4(inputs.DirColor[i], 0f);
        }
        w.Set(r.Find("dirCount"), dirs);
        if (dirs > 0)
        {
            w.SetArray(r.Find("dirDirection"), _dir.AsSpan(0, dirs));
            w.SetArray(r.Find("dirColor"), _dirColor.AsSpan(0, dirs));
        }
        w.Set(r.Find("shadowLight"), shadows != null && inputs.ShadowLight < dirs ? inputs.ShadowLight : -1);
        if (shadows != null)
        {
            var cascades = Math.Min(shadows.CascadeCount, 4);
            var bias = Vector4.Zero;
            for (var k = 0; k < cascades; k++)
            {
                _cascadeVP[k] = Matrix4x4.Transpose(shadows.Cascades[k].LightViewProjection);
                _cascadeRect[k] = ShadowMath.TileRect(k, shadows.Columns, shadows.Rows);
                bias[k] = shadows.Cascades[k].DepthBias;
            }
            w.Set(r.Find("shadowCascades"), cascades);
            w.SetArray(r.Find("cascadeVP"), _cascadeVP.AsSpan(0, cascades));
            w.SetArray(r.Find("cascadeRect"), _cascadeRect.AsSpan(0, cascades));
            w.Set(r.Find("cascadeSplits"), shadows.Splits);
            w.Set(r.Find("cascadeBias"), bias);
            w.Set(r.Find("shadowParams"), new Vector4(shadows.Strength, shadows.Distance, 1f, 0f));
        }
        else
        {
            w.Set(r.Find("shadowCascades"), 0);
            w.Set(r.Find("shadowParams"), Vector4.Zero);
        }
        w.Set(r.Find("ambientUp"), new Vector4(inputs.AmbientUp, inputs.IblAtlas.IsNull ? 0 : inputs.IblMode));
        w.Set(r.Find("ambientDown"), new Vector4(inputs.AmbientDown, MathF.Max(1f, inputs.IblRows)));
        w.Set(r.Find("iblDiffuse"), inputs.IblDiffuse);
        w.Set(r.Find("lightParams"), new Vector4(s.Anisotropy, s.DirectIntensity, s.LocalLightIntensity, s.AmbientIntensity));
        w.Set(r.Find("yetiClustered"), inputs.Clustered && !inputs.ClusterCells.IsNull ? 1 : 0);
        var p = state.Previous;
        w.Set(r.Find("prevViewProj"), Matrix4x4.Transpose(history ? p.ViewProjection : view.ViewProjection));
        w.Set(r.Find("prevEye"), new Vector4(p.Eye, history ? s.TemporalBlend : 0f));
        w.Set(r.Find("prevForward"), new Vector4(p.Forward, 0f));
        w.Set(r.Find("prevSlicing"), new Vector4(p.Near, p.SliceScale, p.FirstBoundary, p.Z));
        if (v2 != null)
        {
            // The clusters at buffer slots 0-2 (yeti_clusters.glsl's v2 branch), the volumes at image slots 0-3; the
            // history is sampled through its 3D heap slot with the sampler in push word 2.
            var k = 0;
            _v2Storage[k++] = StorageBinding.Of(0, _material);
            _v2Storage[k++] = StorageBinding.Of(1, _emissive);
            _v2Storage[k++] = scatterWrites[0];
            _v2Storage[k++] = StorageBinding.Of(3, previous);
            if (!inputs.ClusterCells.IsNull)
            {
                _v2Storage[k++] = StorageBinding.Of(0, inputs.ClusterLights);
                _v2Storage[k++] = StorageBinding.Of(1, inputs.ClusterCells);
                _v2Storage[k++] = StorageBinding.Of(2, inputs.ClusterIndices);
            }
            var d2 = v2.Device2;
            ReadOnlySpan<uint> sampler = [d2.HeapIndexOf(device.GetSampler(Clamped)).Value];
            _scatter.V2!.Dispatch(cmd, v2, _scatter.Block, _textures.AsSpan(0, n), _v2Storage.AsSpan(0, k), scatterWrites, Groups(gx, 4), Groups(gy, 4),
                Groups(gz, 4), device.Frame, sampler);
        }
        else
        {
            cmd.PushUniforms(w.Done());
            cmd.Dispatch(Groups(gx, 4), Groups(gy, 4), Groups(gz, 4));
        }
        cmd.EndComputePass();

        // 3. Integrate (and the header).
        ReadOnlySpan<StorageBinding> integrateWrites = [StorageBinding.Of(1, _integrated), StorageBinding.Of(0, _header)];
        cmd.BeginComputePass(integrateWrites, "fog integrate");
        _binds[0] = StorageBinding.Of(0, current);
        if (v2 == null)
        {
            cmd.BindComputePipeline(_integrate.Pipeline);
            cmd.BindStorage(_binds.AsSpan(0, 1));
        }
        w = _integrate.Begin();
        r = _integrate.Reflection;
        SetView(ref w, r, view, Vector3.Zero);
        w.Set(r.Find("viewProj"), Matrix4x4.Transpose(view.ViewProjection));
        if (v2 != null)
        {
            _v2Storage[0] = _binds[0];
            _v2Storage[1] = integrateWrites[0];
            _v2Storage[2] = integrateWrites[1];
            _integrate.V2!.Dispatch(cmd, v2, _integrate.Block, [], _v2Storage.AsSpan(0, 3), integrateWrites, Groups(gx, 8), Groups(gy, 8), 1, device.Frame);
        }
        else
        {
            cmd.PushUniforms(w.Done());
            cmd.Dispatch(Groups(gx, 8), Groups(gy, 8));
        }
        cmd.EndComputePass();

        state.Previous = view;
        state.HasPrevious = true;
        state.Flip = !state.Flip;
        state.Frame++;
        state.LastUsed = _frame;
        Builds++;
        return true;
    }

    private void AddTexture(ref int n, ShaderReflection reflection, string name, GpuTexture texture)
    {
        var unit = reflection.FindTexture(name);
        if (unit >= 0) _textures[n++] = new TextureBinding(unit, texture);
    }

    private void SetView(ref UniformWriter w, ShaderReflection r, in FroxelView view, Vector3 jitter)
    {
        w.Set(r.Find("invViewProj"), Matrix4x4.Transpose(view.InverseViewProjection));
        w.Set(r.Find("eye"), new Vector4(view.Eye, (float)Clock()));
        w.Set(r.Find("forward"), new Vector4(view.Forward, view.Far));
        w.Set(r.Find("slicing"), new Vector4(view.Near, view.SliceScale, view.FirstBoundary, 0f));
        w.Set(r.Find("grid"), view.X, view.Y, view.Z, 0);
        w.Set(r.Find("jitter"), new Vector4(jitter, 0f));
    }

    private static int Groups(int size, int group) => (size + group - 1) / group;

    // ---------------------------------------------------------------- resources

    private void EnsureShared(IGpuDevice device, (int X, int Y, int Z) grid)
    {
        if (_header.IsNull) _header = device.CreateBuffer(new BufferDesc(HeaderBytes, BufferUsage.Storage, Name: "fog header"));
        // The shared volumes only grow (cameras at different resolutions share them; each pass covers its own grid from
        // the origin, and the surfaces clamp to the grid in the header).
        if (!_material.IsNull && grid.X <= _sharedGrid.X && grid.Y <= _sharedGrid.Y && grid.Z <= _sharedGrid.Z) return;
        foreach (var t in (ReadOnlySpan<GpuTexture>)[_material, _emissive, _integrated])
            if (!t.IsNull) device.Destroy(t);
        grid = (Math.Max(grid.X, _sharedGrid.X), Math.Max(grid.Y, _sharedGrid.Y), Math.Max(grid.Z, _sharedGrid.Z));
        _sharedGrid = grid;
        _material = Volume(device, grid, TextureUsage.Storage, "fog material");
        _emissive = Volume(device, grid, TextureUsage.Storage, "fog emissive");
        _integrated = Volume(device, grid, TextureUsage.Storage, "fog integrated");
    }

    private CameraState Camera(IGpuDevice device, int key, (int X, int Y, int Z) grid)
    {
        if (!_cameras.TryGetValue(key, out var state))
        {
            state = new CameraState();
            _cameras[key] = state;
        }
        if (state.A.IsNull || state.Grid != grid)
        {
            FreeCamera(state);
            state.Grid = grid;
            state.A = Volume(device, grid, TextureUsage.Storage | TextureUsage.Sampled, "fog scattering A");
            state.B = Volume(device, grid, TextureUsage.Storage | TextureUsage.Sampled, "fog scattering B");
            state.HasPrevious = false;
            device.SetTextureSampler(state.A, Clamped);
            device.SetTextureSampler(state.B, Clamped);
        }
        return state;
    }

    private static readonly SamplerDesc Clamped = SamplerDesc.ClampedLinear; // the history: bilinear in each slice and between slices, clamped

    private static GpuTexture Volume(IGpuDevice device, (int X, int Y, int Z) grid, TextureUsage usage, string name) =>
        device.CreateTexture(new TextureDesc(grid.X, grid.Y, Format, usage, Name: name, Depth: Math.Max(2, grid.Z)));

    private void FreeCamera(CameraState state)
    {
        if (_device != null)
            foreach (var t in (ReadOnlySpan<GpuTexture>)[state.A, state.B])
                if (!t.IsNull) _device.Destroy(t);
        state.A = state.B = default;
    }

    private bool Compile(IGpuDevice device)
    {
        var kernels = new Kernel[KernelFiles.Length];
        for (var i = 0; i < KernelFiles.Length; i++)
        {
            var result = device.CreateComputeShader(new ComputeShaderDesc(PrepareKernel(KernelFiles[i], device.Conventions), KernelFiles[i]));
            if (!result.Ok)
            {
                for (var j = 0; j < i; j++) device.Destroy(kernels[j].Shader);
                _failed = true;
                Warning?.Invoke($"The volumetric fog kernel {KernelFiles[i]} failed to compile; surfaces keep the distance fog. {result.Log}");
                return false;
            }
            kernels[i] = new Kernel(result.Shader, result.Reflection!, device.GetComputePipeline(new ComputePipelineDesc(result.Shader)));
        }
        // M23b B5a: on the native device's full tier the kernels dispatch through their v2 twins (KernelTwin).
        foreach (var (k, file) in kernels.Zip(KernelFiles))
            k.V2 = KernelTwin.Create(device, file, k.Reflection, null, NoV2Variable, KernelInclude);
        (_inject, _scatter, _integrate) = (kernels[0], kernels[1], kernels[2]);
        return true;
    }

    /// <summary><c>YETI_DEBUG_NO_V2_FOG=1</c> keeps the fog kernels on the v1 path on the native device (M23b B5a, A/B runs).</summary>
    public const string NoV2Variable = "YETI_DEBUG_NO_V2_FOG";

    /// <summary>The includes the kernels use: the shared fog math, the BRDF helpers and the light clusters.</summary>
    internal static string? KernelInclude(string name) =>
        name is CommonFile or "yeti_brdf.glsl" or ClusteredLights.IncludeFile ? LitShader.ReadResource(name) : null;

    /// <summary>A kernel's source as the device compiles it.</summary>
    internal static string PrepareKernel(string file, in GpuConventions conventions) =>
        ShaderPreprocessor.PrepareCompute(LitShader.ReadResource(file), "", KernelInclude, conventions);

    /// <summary>Frees every GPU resource (shutdown, or another device).</summary>
    public void Unload()
    {
        if (_device != null)
        {
            foreach (var t in (ReadOnlySpan<GpuTexture>)[_material, _emissive, _integrated, _placeholderVolume])
                if (!t.IsNull) _device.Destroy(t);
            foreach (var b in (ReadOnlySpan<GpuBuffer>)[_volumes, _header, _placeholderHeader])
                if (!b.IsNull) _device.Destroy(b);
            foreach (var state in _cameras.Values) FreeCamera(state);
            foreach (var k in (ReadOnlySpan<Kernel?>)[_inject, _scatter, _integrate])
                if (k != null)
                {
                    _device.Destroy(k.Shader);
                    k.V2?.Release(_device);
                }
        }
        _cameras.Clear();
        _material = _emissive = _integrated = _placeholderVolume = default;
        _volumes = _header = _placeholderHeader = default;
        _sharedGrid = default;
        _volumeCapacity = 0;
        _inject = _scatter = _integrate = null;
        _device = null;
        VolumeCount = 0;
    }
}

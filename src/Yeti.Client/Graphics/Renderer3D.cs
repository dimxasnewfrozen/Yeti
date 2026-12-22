using System.Numerics;
using Yeti.Backend;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>One 3D thing to draw this frame. Culling and sorting only look at this struct.</summary>
internal struct RenderItem3D
{
    /// <summary>Opaque batch key: kind (6 bits) | state (e.g. unlit, texture) | mesh/model id.</summary>
    public ulong SortKey;

    /// <summary>Gather index, the tie-breaker for a stable order.</summary>
    public int Sequence;

    /// <summary>Index of the <see cref="RenderableKind3D"/>.</summary>
    public int Kind;

    /// <summary>Index into the kind's payload.</summary>
    public int Payload;

    /// <summary><c>1u &lt;&lt; layer</c>, tested against the camera's layer mask.</summary>
    public uint LayerBit;

    /// <summary>Whether it draws in the transparent pass (back to front).</summary>
    public bool Transparent;

    /// <summary>Whether it draws into the shadow map (opaque casters only).</summary>
    public bool CastShadows;

    /// <summary>World-space bounding sphere, for frustum culling.</summary>
    public Vector3 Center;

    public float Radius;

    /// <summary>Distance along the camera's forward axis; set per camera for transparent sorting.</summary>
    public float Depth;
}

/// <summary>The frame's gathered 3D items. Reused across frames.</summary>
internal sealed class RenderQueue3D
{
    private RenderItem3D[] _items = new RenderItem3D[256];

    public int Count { get; private set; }

    public ReadOnlySpan<RenderItem3D> Items => _items.AsSpan(0, Count);

    public void Clear() => Count = 0;

    public void Add(int kind, int payload, int layer, ulong batch, bool transparent, Vector3 center, float radius, bool castShadows = false)
    {
        if (Count == _items.Length) Array.Resize(ref _items, _items.Length * 2);
        _items[Count] = new RenderItem3D
        {
            SortKey = ((ulong)(uint)kind << 58) | (batch & ((1UL << 58) - 1)),
            Sequence = Count,
            Kind = kind,
            Payload = payload,
            LayerBit = 1u << Math.Clamp(layer, 0, 31),
            Transparent = transparent,
            CastShadows = castShadows && !transparent,
            Center = center,
            Radius = radius,
        };
        Count++;
    }

    /// <summary>
    /// Opaque order: batch key, then gather order. A cached delegate, because <c>Span.Sort</c> allocates one per call for
    /// any <see cref="IComparer{T}"/>, and boxes a struct comparer as well.
    /// </summary>
    public static readonly Comparison<RenderItem3D> OpaqueOrder = static (x, y) =>
    {
        var c = x.SortKey.CompareTo(y.SortKey);
        return c != 0 ? c : x.Sequence.CompareTo(y.Sequence);
    };

    /// <summary>Transparent order: far to near, then gather order (cached as <see cref="OpaqueOrder"/> is).</summary>
    public static readonly Comparison<RenderItem3D> TransparentOrder = static (x, y) =>
    {
        var c = y.Depth.CompareTo(x.Depth);
        return c != 0 ? c : x.Sequence.CompareTo(y.Sequence);
    };

    /// <summary>
    /// How much a row-vector matrix stretches any direction at most (its 3x3 spectral norm), for scaling bounding
    /// radii. Exact for any rotation and scale combination, including a rotated child of a non-uniformly scaled
    /// parent, where the largest row length would underestimate. Closed-form largest eigenvalue of M·Mᵀ; no allocation.
    /// </summary>
    public static float MaxScale(in Matrix4x4 m)
    {
        // B = M·Mᵀ (symmetric); |v·M|² = v·B·vᵀ, so the max stretch is sqrt(λmax(B)).
        var b11 = (double)m.M11 * m.M11 + (double)m.M12 * m.M12 + (double)m.M13 * m.M13;
        var b22 = (double)m.M21 * m.M21 + (double)m.M22 * m.M22 + (double)m.M23 * m.M23;
        var b33 = (double)m.M31 * m.M31 + (double)m.M32 * m.M32 + (double)m.M33 * m.M33;
        var b12 = (double)m.M11 * m.M21 + (double)m.M12 * m.M22 + (double)m.M13 * m.M23;
        var b13 = (double)m.M11 * m.M31 + (double)m.M12 * m.M32 + (double)m.M13 * m.M33;
        var b23 = (double)m.M21 * m.M31 + (double)m.M22 * m.M32 + (double)m.M23 * m.M33;

        var p1 = b12 * b12 + b13 * b13 + b23 * b23;
        double lambda;
        if (p1 <= 1e-12 * (b11 * b11 + b22 * b22 + b33 * b33))
        {
            lambda = Math.Max(b11, Math.Max(b22, b33)); // already diagonal
        }
        else
        {
            var q = (b11 + b22 + b33) / 3;
            var p2 = (b11 - q) * (b11 - q) + (b22 - q) * (b22 - q) + (b33 - q) * (b33 - q) + 2 * p1;
            var p = Math.Sqrt(p2 / 6);
            double c11 = (b11 - q) / p, c22 = (b22 - q) / p, c33 = (b33 - q) / p;
            double c12 = b12 / p, c13 = b13 / p, c23 = b23 / p;
            var det = c11 * (c22 * c33 - c23 * c23) - c12 * (c12 * c33 - c23 * c13) + c13 * (c12 * c23 - c22 * c13);
            var phi = Math.Acos(Math.Clamp(det / 2, -1, 1)) / 3;
            lambda = q + 2 * p * Math.Cos(phi);
        }
        // A hair of margin so float rounding never shrinks a culling sphere.
        return (float)(Math.Sqrt(Math.Max(lambda, 0)) * 1.000001);
    }
}

/// <summary>Six inward-facing planes (xyz normal, w distance) from an OpenGL-style view-projection matrix.</summary>
internal struct Frustum
{
    public Vector4 Left, Right, Bottom, Top, Near, Far;

    public static Frustum From(in Matrix4x4 m)
    {
        // Row-vector convention: clip = v * M, so clip component j uses column j.
        var c1 = new Vector4(m.M11, m.M21, m.M31, m.M41);
        var c2 = new Vector4(m.M12, m.M22, m.M32, m.M42);
        var c3 = new Vector4(m.M13, m.M23, m.M33, m.M43);
        var c4 = new Vector4(m.M14, m.M24, m.M34, m.M44);
        return new Frustum
        {
            Left = Normalize(c4 + c1),
            Right = Normalize(c4 - c1),
            Bottom = Normalize(c4 + c2),
            Top = Normalize(c4 - c2),
            Near = Normalize(c4 + c3),
            Far = Normalize(c4 - c3),
        };
    }

    private static Vector4 Normalize(Vector4 p)
    {
        var length = new Vector3(p.X, p.Y, p.Z).Length();
        return length > 0 ? p / length : p;
    }

    /// <summary>Whether a sphere is at least partly inside.</summary>
    public readonly bool Intersects(Vector3 c, float r) =>
        Distance(Left, c) >= -r && Distance(Right, c) >= -r && Distance(Bottom, c) >= -r &&
        Distance(Top, c) >= -r && Distance(Near, c) >= -r && Distance(Far, c) >= -r;

    private static float Distance(Vector4 p, Vector3 c) => p.X * c.X + p.Y * c.Y + p.Z * c.Z + p.W;
}

/// <summary>
/// A kind of 3D renderable. Each frame with a 3D camera, <see cref="Gather"/> runs once; then, per 3D camera,
/// <see cref="Draw"/> runs for each sorted run of this kind's visible items.
/// </summary>
internal abstract class RenderableKind3D
{
    public int Id { get; internal set; }

    public abstract void Attach(App app, LitShader shader);

    public abstract void Gather(RenderQueue3D queue);

    /// <summary>
    /// Called at the start of each 3D camera's shadow passes and again before its lit pass: kinds that decide per camera
    /// (LOD) read the camera here. The default does nothing.
    /// </summary>
    public virtual void BeginView(in CameraView view) { }

    /// <summary>
    /// Called once per 3D camera before any of its passes (shadow atlases included), outside render passes: for compute
    /// work that depends on the camera (M22 S6: sorting GPU particles). The default does nothing.
    /// </summary>
    public virtual void PrepareView(in CameraView view) { }

    /// <summary>
    /// Draws a run of items in the camera's pass on the device (<see cref="MeshDraw"/>, <see cref="Batch3D"/>), with the
    /// lit shader's view uniforms set.
    /// </summary>
    public abstract void Draw(ReadOnlySpan<RenderItem3D> run);

    /// <summary>Draws a run of shadow casters into the shadow atlas pass on the device (depth programs, geometry only).</summary>
    public abstract void DrawDepth(ReadOnlySpan<RenderItem3D> run);

    /// <summary>
    /// Adds payload <paramref name="payload"/>'s instances to the ray-tracing scene (M23b B1; <see cref="RayTracingScene.Add(MeshData, in Matrix4x4, in RayTracingSurface, int)"/>):
    /// called once per frame for every queued item of the kind while the scene is on, not per camera. The default adds
    /// nothing (particles, trails, foliage and skinned models stay out of the scene).
    /// </summary>
    public virtual void CollectRayTracing(int payload, RayTracingScene scene) { }

    /// <summary>
    /// Reports the textures payload <paramref name="payload"/> draws with to <paramref name="streaming"/> (M21 CT4, M24 A7):
    /// <paramref name="pixelsPerUnit"/> is the camera's pixels per world unit at the nearest point of the item's bounds, or 0
    /// when it isn't in view and only claims them. Kinds that pick a level per instance only claim here and report as they
    /// draw. The default does nothing: textures only such kinds use load in full.
    /// </summary>
    public virtual void ReportTextures(int payload, TextureStreaming streaming, float pixelsPerUnit) { }
}

/// <inheritdoc cref="RenderableKind3D"/>
internal abstract class RenderableKind3D<TPayload> : RenderableKind3D
    where TPayload : struct
{
    private TPayload[] _payload = new TPayload[256];
    private int _count;

    protected ref readonly TPayload Payload(int index) => ref _payload[index];

    /// <summary>This frame's payloads, by index.</summary>
    protected ReadOnlySpan<TPayload> Payloads => _payload.AsSpan(0, _count);

    protected void ClearPayload() => _count = 0;

    protected int AddPayload(in TPayload payload)
    {
        if (_count == _payload.Length) Array.Resize(ref _payload, _payload.Length * 2);
        _payload[_count] = payload;
        return _count++;
    }
}

/// <summary>
/// Draws the 3D world through one <see cref="Camera3D"/> at a time, called by <see cref="RenderSystem"/> in camera
/// order: render the camera's shadow maps (<see cref="RenderShadows"/>, before any surface is bound: the directional
/// cascades, then the shadowed spot and point lights), then (<see cref="DrawView"/>) clear depth (and color), set up
/// the camera, cull against the frustum, sort, draw the renderables with the lit shaders, then replay the 3D
/// <see cref="Graphics.Draw"/> commands. Game hooks (<see cref="RenderPipeline.AddPass"/>) run before and after the scene,
/// inside the camera's 3D mode.
/// </summary>
internal sealed class Renderer3D(Lighting lighting, LitShader shader, RenderPipeline pipeline, IReadOnlyList<RenderableKind3D> kinds)
{
    private readonly RenderQueue3D _queue = new();

    /// <summary>The quality caps (M21): shadow resolution, cascades and distance, and the cull distance scale.</summary>
    public RenderQuality? Quality { get; init; }

    private float CullScale => Quality?.CullScale ?? 1f;

    private readonly ShadowMap _shadows = new();
    private readonly LocalShadows _local = new();
    private readonly ContactShadowDepth _contactDepth = new(); // M24 A4
    private RenderableKind3D[] _kinds = [];
    private RenderItem3D[] _opaque = new RenderItem3D[256];
    private RenderItem3D[] _transparent = new RenderItem3D[64];
    private RenderItem3D[] _casters = new RenderItem3D[256], _tileCasters = new RenderItem3D[256];
    private int _casterCount;
    private App _app = null!;
    private CameraOccluders? _occluders;
    private int _pipelineVersion = -1;

    private Query<RenderMatrix, DirectionalLight> _directional = null!;
    private Query<RenderMatrix, PointLight> _points = null!;
    private Query<RenderMatrix, SpotLight> _spots = null!;
    private int _maxDirectional, _maxPoint, _maxSpot, _maxShadowedSpot, _maxShadowedPoint;
    private Vector3[] _dirDirection = [], _dirColor = [];
    private int _dirCount;
    private int _shadowLight = -1; // index into _dirDirection of the shadow-casting light
    private LightData[] _allPoints = new LightData[16];
    private int _allPointCount;
    private LightData[] _allSpots = new LightData[8];
    private int _allSpotCount;
    private Vector3[] _pointPosition = [], _pointColor = [];
    private float[] _pointRange = [], _pointScore = [];
    private Vector3[] _spotPosition = [], _spotDirection = [], _spotColor = [];
    private float[] _spotRange = [], _spotScore = [];
    private Vector2[] _spotCone = [];
    private int[] _pointPicked = [], _spotPicked = [];

    // The current view's light selection (SelectLights).
    private int _selectedPoints, _selectedSpots, _shadowedPoints, _shadowedSpots;

    /// <summary>The shared lit shaders, for kinds and render passes.</summary>
    public LitShader Shader => shader;

    // M18 (sky, decals): optional stages around the scene, set by ClientPlugin. Additive only.
    /// <summary>Draws a camera's <see cref="Graphics.Sky"/> right after it clears; null for none.</summary>
    internal SkyRenderer? Sky { get; set; }

    /// <summary>The ray-tracing scene (M23b B1), updated once a frame after the gather; null for none.</summary>
    internal RayTracingScene? RayTracing { get; set; }

    /// <summary>The ray-tracing debug view (M23b B1, <c>YETI_DEBUG_RT_VIEW=1</c>); null without the switch.</summary>
    internal RayTracingDebugView? RayTracingDebug { get; set; }

    /// <summary>The frame's ray-traced effects (M23b B2): shadows here, occlusion and reflections in the post-processor; null for none.</summary>
    internal RayTracedFrame? RayTraced { get; set; }

    /// <summary>Variable-rate shading's rate images (M23b B4), built before each camera's pass; null for none.</summary>
    internal ShadingRateImages? VariableRate { get; set; }

    /// <summary>Draws the variable-rate shading debug view of <paramref name="view"/> over <paramref name="output"/> (after the camera, outside any pass).</summary>
    internal void DrawVariableRateDebug(in CameraView view, in RenderSurface output, Batch2D batch) => VariableRate?.DrawDebug(view, output, batch);

    /// <summary>
    /// What a ray-traced reflection's hit is lit by (M23b B2): the shadow-casting directional light (else the first),
    /// towards it, and the ambient from above and below, all linear (the lit shaders' display values decoded).
    /// </summary>
    internal RayTracedFrame.HitLighting ReflectionLighting()
    {
        var sun = _shadowLight >= 0 ? _shadowLight : _dirCount > 0 ? 0 : -1;
        var ambient = lighting.Ambient;
        var ground = lighting.GroundAmbient ?? ambient;
        return new RayTracedFrame.HitLighting(sun >= 0 ? -_dirDirection[sun] : Vector3.UnitY, sun >= 0 ? ToLinear(_dirColor[sun]) : Vector3.Zero,
            ToLinear(LitShader.ToVector(ambient.Color, ambient.Intensity)), ToLinear(LitShader.ToVector(ground.Color, ground.Intensity)));

        static Vector3 ToLinear(Vector3 c) => new(MathF.Pow(MathF.Max(c.X, 0f), 2.2f), MathF.Pow(MathF.Max(c.Y, 0f), 2.2f), MathF.Pow(MathF.Max(c.Z, 0f), 2.2f));
    }

    /// <summary>Draws the ray-tracing debug view of <paramref name="view"/> over <paramref name="output"/> (after the camera, outside any pass).</summary>
    internal void DrawRayTracingDebug(in CameraView view, in RenderSurface output, Batch2D batch)
    {
        if (RayTracingDebug != null && RayTracing != null) RayTracingDebug.Draw(view, output, batch, RayTracing);
    }

    /// <summary>
    /// Updates the ray-tracing scene from this frame's queue (M23b B1): after <see cref="Gather"/>, outside any pass, before
    /// the cameras (their ray-traced passes trace it). Does nothing without a scene or while it is off.
    /// </summary>
    public void UpdateRayTracing()
    {
        RayTracing?.Update(_queue.Items, _kinds);
        RayTraced?.BeginFrame(); // M23b B2: which ray-traced effects run this frame
        VariableRate?.BeginFrame(); // M23b B4: whether variable-rate shading runs this frame
    }

    /// <summary>The 3D batch for the sky, debug shapes, billboards and ribbons on the device (M19 S7d); null: they aren't drawn.</summary>
    internal Batch3D? Batch3D { get; set; }

    /// <summary>Draws decals between the opaque geometry that receives them and the rest; null for none.</summary>
    internal DecalRenderer? Decals { get; set; }

    // M22 S2: image-based lighting and reflection probes.
    /// <summary>The image-based lighting bakes and atlas; null for none (the hemispheric ambient only).</summary>
    internal IblRenderer? Ibl { get; set; }

    /// <summary>The reflection probes to bake and use; null for none.</summary>
    internal ReflectionProbes? Probes { get; set; }

    // M22 S5: clustered lighting.
    /// <summary>The light clusters (SDL3); null for none (the uniform light arrays only).</summary>
    internal ClusteredLights? Clusters { get; set; }

    /// <summary>Where the one "clustered lighting isn't supported here" warning goes; null drops it.</summary>
    internal Action<string>? ClusterWarning { get; set; }

    private bool _clusteredFrame, _clustersUploaded, _viewClustered, _clusterWarned;
    private ClusterView _clusterView;
    private readonly int[] _spotShadowLights = new int[16], _pointShadowLights = new int[8];

    /// <summary>Whether the view being drawn lights from its light clusters (GPU particles light from them too).</summary>
    internal bool ViewClustered => _viewClustered;

    /// <summary>
    /// Whether this frame lights from clusters: <see cref="Lighting.Clustered"/> asks for it (On, or Auto with the quality
    /// tier's <see cref="RenderQuality.ClusteredLighting"/>) and the device can build them. On, on a device that can't,
    /// warns once.
    /// </summary>
    private bool ClustersWanted() =>
        DecideClusters(lighting.Clustered.Mode, Quality?.ClusteredLighting ?? true, Clusters is { Available: true }, Clusters?.Failed ?? false, ref _clusterWarned,
            ClusterWarning);

    /// <summary>
    /// The clustered-lighting decision: <paramref name="mode"/> asks for it (On; Auto when <paramref name="tierAllows"/>)
    /// and the device can (<paramref name="available"/>). On where it can't warns once through <paramref name="warning"/>
    /// (not when the kernel failed to compile: that was logged already).
    /// </summary>
    internal static bool DecideClusters(ClusteredLightingMode mode, bool tierAllows, bool available, bool failed, ref bool warned, Action<string>? warning)
    {
        var wanted = mode switch
        {
            ClusteredLightingMode.On => true,
            ClusteredLightingMode.Auto => tierAllows,
            _ => false,
        };
        if (!wanted) return false;
        if (available) return true;
        if (mode == ClusteredLightingMode.On && !warned && !failed)
        {
            warned = true;
            warning?.Invoke("Lighting.Clustered is On, but this device has no compute or storage buffers (D-076: clustered lighting is SDL3 only); "
                + "lit surfaces keep the uniform light arrays (Lighting.MaxPointLights, MaxSpotLights).");
        }
        return false;
    }

    // M22 S8: volumetric fog.
    /// <summary>The volumetric fog (SDL3 with 3D storage textures); null for none (the distance fog only).</summary>
    internal FroxelFog? Fog { get; set; }

    /// <summary>Where the one "volumetric fog isn't supported here" warning goes; null drops it.</summary>
    internal Action<string>? FogWarning { get; set; }

    private bool _fogFrame, _fogUploaded, _viewFog, _fogWarned;
    private Query<RenderMatrix, FogVolume> _fogVolumes = null!;
    private FogVolumeSource[] _fogSources = new FogVolumeSource[8];

    /// <summary>Whether the view being drawn has volumetric fog (its surfaces read the volume instead of the distance fog).</summary>
    internal bool ViewFogged => _viewFog;

    /// <summary>
    /// The volumetric fog decision: <paramref name="mode"/> asks for it (On; Auto when <paramref name="tierAllows"/>) and
    /// the device can (<paramref name="available"/>). On where it can't warns once through <paramref name="warning"/>
    /// (not when a kernel failed to compile: that was logged already).
    /// </summary>
    internal static bool DecideFog(VolumetricFogMode mode, bool tierAllows, bool available, bool failed, ref bool warned, Action<string>? warning)
    {
        var wanted = mode switch
        {
            VolumetricFogMode.On => true,
            VolumetricFogMode.Auto => tierAllows,
            _ => false,
        };
        if (!wanted) return false;
        if (available) return true;
        if (mode == VolumetricFogMode.On && !warned && !failed)
        {
            warned = true;
            warning?.Invoke("Lighting.VolumetricFog is On, but this device has no compute or 3D storage textures (D-076: volumetric fog is SDL3 only); "
                + "surfaces keep the distance fog (Lighting.Fog).");
        }
        return false;
    }

    private bool FogWanted() =>
        DecideFog(lighting.VolumetricFog.Mode, Quality?.VolumetricFog ?? true, Fog is { Available: true }, Fog?.Failed ?? false, ref _fogWarned, FogWarning);

    /// <summary>Whether the fog builds at full resolution: <see cref="VolumetricFog.Resolution"/>, Auto by the quality tier.</summary>
    internal static bool FogFullResolution(VolumetricFogResolution resolution, RenderQuality? quality) => resolution switch
    {
        VolumetricFogResolution.Full => true,
        VolumetricFogResolution.Half => false,
        _ => quality?.VolumetricFogFullResolution ?? false,
    };

    private Query<RenderMatrix, ReflectionProbe> _probeQuery = null!;
    private long _frame;
    private bool _bakingProbe;
    private Vector4 _iblParams;
    private readonly Vector4[] _probeMin = new Vector4[ReflectionProbes.MaxPerView];
    private readonly Vector4[] _probeMax = new Vector4[ReflectionProbes.MaxPerView];
    private readonly Vector4[] _probeCenter = new Vector4[ReflectionProbes.MaxPerView];
    private readonly float[] _probeScore = new float[ReflectionProbes.MaxPerView];
    private readonly HashSet<int> _liveProbes = [];
    private readonly List<int> _staleProbes = [];
    private int _probeCount;

    /// <summary>The layers whose renderables receive decals (<see cref="Graphics.Decals.ReceiverLayers"/>).</summary>
    internal Func<uint> DecalReceivers { get; set; } = static () => uint.MaxValue;

    /// <summary>
    /// Whether a window 3D camera without post-processing must draw into a framebuffer whose depth is a texture this
    /// frame: decals exist and <see cref="Graphics.Decals.WindowCamerasUsePostBuffer"/> is on (the default).
    /// </summary>
    internal bool NeedsSceneDepth => Decals is { WantsWindowDepth: true } || (ParticlesWantDepth?.Invoke() ?? false);

    /// <summary>M22 S6: whether a GPU particle emitter collides with the scene depth (<see cref="GpuParticleSettings.WindowCamerasUsePostBuffer"/>).</summary>
    internal Func<bool>? ParticlesWantDepth { get; set; }

    // M16 (client, lit particles): read-only views of the lights gathered this frame, valid after Gather. Additive only.
    /// <summary>The directional lights used this frame (direction of travel), including the default light.</summary>
    internal ReadOnlySpan<Vector3> DirectionalDirections => _dirDirection.AsSpan(0, _dirCount);
    /// <summary>Their colors times intensities, aligned with <see cref="DirectionalDirections"/>.</summary>
    internal ReadOnlySpan<Vector3> DirectionalColors => _dirColor.AsSpan(0, _dirCount);
    /// <summary>Every enabled point light this frame, before per-camera selection.</summary>
    internal ReadOnlySpan<LightData> GatheredPointLights => _allPoints.AsSpan(0, _allPointCount);
    /// <summary>Every enabled spot light this frame, before per-camera selection.</summary>
    internal ReadOnlySpan<LightData> GatheredSpotLights => _allSpots.AsSpan(0, _allSpotCount);

    public void Attach(App app)
    {
        _app = app;
        app.Resources.TryGet(out _occluders);
        lighting.LimitsFrozen = true; // compiled into the shaders from here on
        _maxDirectional = lighting.MaxDirectionalLights;
        _maxPoint = lighting.MaxPointLights;
        _maxSpot = lighting.MaxSpotLights;
        _maxShadowedSpot = Math.Min(lighting.MaxShadowedSpotLights, _maxSpot);
        _maxShadowedPoint = Math.Min(lighting.MaxShadowedPointLights, _maxPoint);
        _dirDirection = new Vector3[_maxDirectional];
        _dirColor = new Vector3[_maxDirectional];
        _pointPosition = new Vector3[_maxPoint];
        _pointColor = new Vector3[_maxPoint];
        _pointRange = new float[_maxPoint];
        _pointScore = new float[_maxPoint];
        _spotPosition = new Vector3[_maxSpot];
        _spotDirection = new Vector3[_maxSpot];
        _spotColor = new Vector3[_maxSpot];
        _spotRange = new float[_maxSpot];
        _spotScore = new float[_maxSpot];
        _spotCone = new Vector2[_maxSpot];
        _pointPicked = new int[_maxPoint];
        _spotPicked = new int[_maxSpot];
        _local.Allocate(_maxShadowedSpot, _maxShadowedPoint);
        shader.Load(app.Log);
        _directional = app.World.Query<RenderMatrix, DirectionalLight>();
        _points = app.World.Query<RenderMatrix, PointLight>();
        _spots = app.World.Query<RenderMatrix, SpotLight>();
        _probeQuery = app.World.Query<RenderMatrix, ReflectionProbe>();
        _fogVolumes = app.World.Query<RenderMatrix, FogVolume>();
        _kinds = [];
        foreach (var kind in kinds) AddKind(kind);
        SyncCustomKinds();
    }

    private void AddKind(RenderableKind3D kind)
    {
        if (_kinds.Length >= 63) throw new InvalidOperationException("At most 63 kinds of 3D renderables can be registered.");
        Array.Resize(ref _kinds, _kinds.Length + 1);
        kind.Id = _kinds.Length - 1;
        _kinds[^1] = kind;
        kind.Attach(_app, shader);
    }

    /// <summary>Adds kinds the game registered on <see cref="RenderPipeline"/> since the last frame.</summary>
    private void SyncCustomKinds()
    {
        if (_pipelineVersion == pipeline.Version) return;
        _pipelineVersion = pipeline.Version;
        foreach (var custom in pipeline.Renderables3D)
            if (Array.IndexOf(_kinds, custom.Kind) < 0) AddKind(custom.Kind);
    }

    public void Unload()
    {
        RayTracing?.Release();
        RayTracingDebug?.Unload();
        RayTraced?.Release();
        VariableRate?.Release();
        _contactDepth.Release();
        Ibl?.Unload();
        Clusters?.Unload();
        Fog?.Unload();
        Sky?.Unload();
        Decals?.Unload();
        _shadows.Unload();
        _local.Unload();
        shader.Unload();
    }

    /// <summary>The world wind (M24 A3) the v2 draws carry; null: none.</summary>
    internal Wind? Wind { get; set; }

    /// <summary>The clock the wind's time comes from (M24 A3, <see cref="Time.Elapsed"/>); null: none.</summary>
    internal Time? Clock { get; set; }

    private float _lastWindTime = float.NaN;

    /// <summary>Gives the mesh draws this frame's world wind (M24 A3): its values, the time and the step since last frame's.</summary>
    private void PrepareWind()
    {
        if (Wind == null || Clock == null) return;
        var time = (float)(Clock.Elapsed % 100_000.0);
        var step = float.IsNaN(_lastWindTime) ? 0f : time - _lastWindTime;
        _lastWindTime = time;
        var (wind, gust, wave) = WindMath.Frame(Wind, time, step);
        shader.MeshDraw.SetWindFrame(wind, gust, wave);
        shader.MeshDraw.WindDefaultHeight = Wind.DefaultHeight;
    }

    /// <summary>Once per frame, whatever draws: frees the contact shadows' depth of cameras that stopped using it.</summary>
    internal void EvictContactDepth()
    {
        if (GpuInterop.HasDevice) _contactDepth.Evict(GpuInterop.Device);
    }

    /// <summary>Gathers renderables and lights once per frame (only when a 3D camera exists).</summary>
    public void Gather()
    {
        SyncCustomKinds();
        PrepareWind();
        _queue.Clear();
        foreach (var kind in _kinds)
            kind.Gather(_queue);
        if (Streaming is { Reporting: true } streaming) streaming.Gathered(_queue.Items);

        _dirCount = 0;
        _shadowLight = -1;
        foreach (var chunk in _directional.Chunks)
        {
            var ms = chunk.Span1; var ls = chunk.Span2;
            for (var i = 0; i < ms.Length && _dirCount < _maxDirectional; i++)
            {
                if (!(ls[i].Intensity > 0)) continue;
                ref readonly var m = ref ms[i].Value;
                var forward = -new Vector3(m.M31, m.M32, m.M33);
                if (forward.LengthSquared() < 1e-12f) continue;
                if (ls[i].CastShadows && _shadowLight < 0) _shadowLight = _dirCount;
                _dirDirection[_dirCount] = Vector3.Normalize(forward);
                _dirColor[_dirCount] = LitShader.ToVector(ls[i].Color, ls[i].Intensity);
                _dirCount++;
            }
        }

        _clusteredFrame = ClustersWanted();
        _clustersUploaded = false;
        _fogFrame = FogWanted();
        _fogUploaded = false;
        _allPointCount = 0;
        if (_maxPoint > 0 || _clusteredFrame)
            foreach (var chunk in _points.Chunks)
            {
                var ms = chunk.Span1; var ls = chunk.Span2;
                for (var i = 0; i < ms.Length; i++)
                {
                    ref readonly var light = ref ls[i];
                    if (!(light.Intensity > 0) || !(light.Range > 0)) continue;
                    if (_allPointCount == _allPoints.Length) Array.Resize(ref _allPoints, _allPoints.Length * 2);
                    _allPoints[_allPointCount++] = new LightData
                    {
                        Position = ms[i].Value.Translation,
                        Color = LitShader.ToVector(light.Color, light.Intensity),
                        Range = light.Range,
                        Intensity = light.Intensity,
                        CastShadows = light.CastShadows,
                    };
                }
            }

        _allSpotCount = 0;
        if (_maxSpot > 0 || _clusteredFrame)
            foreach (var chunk in _spots.Chunks)
            {
                var ms = chunk.Span1; var ls = chunk.Span2;
                for (var i = 0; i < ms.Length; i++)
                {
                    ref readonly var light = ref ls[i];
                    if (!(light.Intensity > 0) || !(light.Range > 0)) continue;
                    ref readonly var m = ref ms[i].Value;
                    var forward = -new Vector3(m.M31, m.M32, m.M33);
                    if (forward.LengthSquared() < 1e-12f) continue;
                    if (_allSpotCount == _allSpots.Length) Array.Resize(ref _allSpots, _allSpots.Length * 2);
                    _allSpots[_allSpotCount++] = new LightData
                    {
                        Position = m.Translation,
                        Direction = Vector3.Normalize(forward),
                        Color = LitShader.ToVector(light.Color, light.Intensity),
                        Range = light.Range,
                        Intensity = light.Intensity,
                        Cone = LightSelection.SpotCone(light.InnerAngle, light.OuterAngle),
                        CastShadows = light.CastShadows,
                        Spot = true,
                    };
                }
            }

        if (_dirCount == 0 && _allPointCount == 0 && _allSpotCount == 0 && lighting.UseDefaultLight)
        {
            var d = lighting.DefaultLightDirection;
            _dirDirection[0] = d.LengthSquared() > 0 ? Vector3.Normalize(d) : -Vector3.UnitY;
            _dirColor[0] = Vector3.One;
            _dirCount = 1;
        }
    }

    /// <summary>
    /// Renders <paramref name="view"/>'s shadow maps if it wants shadows: the directional cascades if a light casts them,
    /// and the shadowed spot and point lights it selects. Call after <see cref="Gather"/> and before binding the surface
    /// the view draws into (they use their own framebuffers).
    /// </summary>
    public void RenderShadows(in CameraView view)
    {
        RenderShadowMaps(view);
        PrepareFog(view); // M22 S8: after the cascades, which shadow the fog; outside any pass
        PrepareGlobalIllumination(view); // M23b B3a: outside any pass
    }

    /// <summary>
    /// Updates the ray-traced global illumination's probe volume once per frame, at the first 3D camera that draws (M23b
    /// B3a; outside any pass). PBR only: Classic surfaces have no use for it. Reflection probe bakes don't update it.
    /// </summary>
    private void PrepareGlobalIllumination(in CameraView view)
    {
        if (RayTraced is not { GlobalIllumination: true } traced || _bakingProbe || !view.Is3D || lighting.Model != LightingModel.Pbr) return;
        if (!GpuInterop.HasDevice || GpuInterop.Commands(GpuInterop.Device) is not { } cmd) return;
        var sky = IblActive
            ? new RayTracedFrame.SkyLighting(shader.MeshDraw.Ibl, lighting.Ibl.MatchAmbient ? 2 : 1, Positive(lighting.Ibl.Intensity), Ibl!.Rows)
            : default;
        traced.UpdateGlobalIllumination(cmd, view.Position, ReflectionLighting(), sky);
    }

    private void RenderShadowMaps(in CameraView view)
    {
        _shadows.Active = false;
        _local.SpotCount = _local.PointCount = 0;
        _occluders?.BeginView(view.Entity, view.IgnoreOccluderFades); // M18: this camera's occluder fades
        foreach (var kind in _kinds) kind.PrepareView(view); // M22: outside any pass
        foreach (var kind in _kinds) kind.BeginView(view);
        PrepareClusters(view); // M22 S5: outside any pass
        var settings = Quality != null ? Quality.Cap(lighting.Shadows) : lighting.Shadows; // M21: the quality tier's caps
        if (!view.Shadows || !settings.Enabled || !(settings.Strength > 0) || !shader.Depth.Ok) return;

        // Every caster the camera's layers include, in batch order; each tile then keeps those in its frustum.
        var items = _queue.Items;
        if (_casters.Length < items.Length) _casters = new RenderItem3D[Math.Max(items.Length, _casters.Length * 2)];
        _casterCount = 0;
        foreach (ref readonly var item in items)
            if (item.CastShadows && (item.LayerBit & view.LayerMask) != 0
                && DistanceCulling.Visible(view.LayerCullDistances, item.LayerBit, view.Position, item.Center, item.Radius, CullScale)) // M18
                _casters[_casterCount++] = item;
        _casters.AsSpan(0, _casterCount).Sort(RenderQueue3D.OpaqueOrder);

        if (_shadowLight >= 0 && _shadows.Fit(view, _dirDirection[_shadowLight], settings, items))
            RenderCascades(view);
        if (_maxShadowedSpot + _maxShadowedPoint > 0)
        {
            SelectLights(view, Frustum.From(view.CullingViewProjection));
            if (_shadowedSpots + _shadowedPoints > 0 && _local.Ensure(settings)) RenderLocal(view, settings);
        }
    }

    /// <summary>
    /// Builds <paramref name="view"/>'s light clusters when this frame lights from them (outside any pass): the frame's
    /// lights go up at the first camera, then this camera's compute pass. Reflection probe bakes keep the uniform path.
    /// </summary>
    private void PrepareClusters(in CameraView view)
    {
        _viewClustered = false;
        var clusters = Clusters;
        if (!_clusteredFrame || _bakingProbe || clusters == null || !view.Is3D || GpuInterop.Commands(clusters.DeviceSource()) is not { } cmd) return;
        var settings = lighting.Clustered;
        if (!_clustersUploaded)
        {
            _clustersUploaded = true;
            clusters.Upload(cmd, settings, _allPoints.AsSpan(0, _allPointCount), _allSpots.AsSpan(0, _allSpotCount), view.Position);
            shader.Stats.ClusteredLights = clusters.LightCount;
        }
        _clusterView = ClusteredLights.ViewOf(clusters.Settings, view);
        // The shadowed lights as the lit pass will pick them (deterministic), as light records for the header.
        SelectLights(view, Frustum.From(view.CullingViewProjection));
        var spots = Math.Min(_shadowedSpots, _spotShadowLights.Length);
        for (var i = 0; i < spots; i++) _spotShadowLights[i] = clusters.SpotSlot(_spotPicked[i]);
        var points = Math.Min(_shadowedPoints, _pointShadowLights.Length);
        for (var i = 0; i < points; i++) _pointShadowLights[i] = clusters.PointSlot(_pointPicked[i]);
        var heat = settings.DebugHeatmap ? 1f / clusters.Settings.HeatmapMaxLights : 0f;
        _viewClustered = clusters.Build(cmd, _clusterView, _spotShadowLights.AsSpan(0, spots), _pointShadowLights.AsSpan(0, points), heat);
        if (_viewClustered) shader.Stats.ClusteredViews++;
    }

    /// <summary>
    /// Builds <paramref name="view"/>'s volumetric fog when this frame has it (outside any pass, after its shadow maps):
    /// the frame's fog volumes on the first camera, then the camera's three passes. Creates the placeholders every
    /// camera section binds otherwise.
    /// </summary>
    private void PrepareFog(in CameraView view)
    {
        _viewFog = false;
        var fog = Fog;
        if (fog == null) return;
        fog.Bindings(active: false); // the placeholders, created outside any pass
        if (!_fogFrame || _bakingProbe || !view.Is3D || GpuInterop.Commands(fog.DeviceSource()) is not { } cmd) return;
        var settings = lighting.VolumetricFog;
        if (!_fogUploaded)
        {
            _fogUploaded = true;
            var n = 0;
            foreach (var chunk in _fogVolumes.Chunks)
            {
                var ms = chunk.Span1; var vs = chunk.Span2;
                for (var i = 0; i < ms.Length; i++)
                {
                    if (n == _fogSources.Length) Array.Resize(ref _fogSources, n * 2);
                    _fogSources[n++] = new FogVolumeSource(ms[i].Value, vs[i]);
                }
            }
            if (!fog.Upload(cmd, settings, _fogSources.AsSpan(0, n), view.Position)) return;
        }
        var temporal = default(TemporalAntiAliasing);
        var taa = false;
        if (view.Entity.IsAlive && view.Entity.TryGet<PostProcess>(out var post) && post.Enabled && post.TemporalAntiAliasing.Enabled && (Quality?.Taa ?? true))
        {
            taa = true;
            temporal = post.TemporalAntiAliasing;
        }
        var ambient = lighting.Ambient;
        var ground = lighting.GroundAmbient ?? ambient;
        var iblMode = IblActive ? (lighting.Ibl.MatchAmbient ? 2 : 1) : 0;
        var clusters = Clusters?.Bindings(_viewClustered) ?? default;
        var inputs = new FogLightInputs
        {
            DirDirection = _dirDirection.AsSpan(0, _dirCount),
            DirColor = _dirColor.AsSpan(0, _dirCount),
            ShadowLight = _shadowLight,
            Shadows = _shadows.Active ? _shadows : null,
            AmbientUp = LitShader.ToVector(ambient.Color, ambient.Intensity),
            AmbientDown = LitShader.ToVector(ground.Color, ground.Intensity),
            IblMode = iblMode,
            IblDiffuse = iblMode > 0 ? Positive(lighting.Ibl.Intensity) : 0f,
            IblRows = iblMode > 0 ? Ibl!.Rows : 1,
            IblAtlas = iblMode > 0 ? shader.MeshDraw.Ibl : default,
            Clustered = _viewClustered,
            ClusterLights = clusters.Lights,
            ClusterCells = clusters.Cells,
            ClusterIndices = clusters.Indices,
            Temporal = taa,
            CutDistance = temporal.CutDistance,
            CutAngle = temporal.CutAngle,
            FullResolution = FogFullResolution(settings.Resolution, Quality),
            CameraKey = view.Entity.IsAlive ? view.Entity.Id : -1,
        };
        _viewFog = fog.Build(cmd, view, inputs);
        if (_viewFog) shader.Stats.FogViews++;
    }

    private void RenderCascades(in CameraView view)
    {
        BeginAtlas(_shadows.Atlas);
        var size = _shadows.TileResolution;
        for (var k = 0; k < _shadows.CascadeCount; k++)
        {
            ref readonly var c = ref _shadows.Cascades[k];
            DrawCasters(view, c.View, c.Projection, c.LightViewProjection, ShadowAtlasPass.Tile(k, _shadows.Columns, size), default, 0f);
        }
        EndAtlas();
        _shadows.Active = true;
    }

    private void RenderLocal(in CameraView view, in ShadowSettings settings)
    {
        BeginAtlas(_local.Atlas);
        var size = _local.TileResolution;
        var columns = _local.Columns;
        for (var i = 0; i < _shadowedSpots; i++)
        {
            ref readonly var light = ref _allSpots[_spotPicked[i]];
            var fit = ShadowMath.Spot(light.Position, light.Direction, light.Cone.Y, light.Range, settings.LocalNear, size);
            fit.Tile = i;
            _local.Spots[i] = fit;
            DrawCasters(view, fit.View, fit.Projection, fit.ViewProjection, ShadowAtlasPass.Tile(i, columns, size), light.Position, light.Range);
        }
        for (var i = 0; i < _shadowedPoints; i++)
        {
            ref readonly var light = ref _allPoints[_pointPicked[i]];
            var first = _local.PointTile(i);
            for (var face = 0; face < 6; face++)
            {
                var fit = ShadowMath.PointFace(light.Position, face, light.Range, settings.LocalNear, size);
                fit.Tile = first;
                if (face == 0) _local.Points[i] = fit;
                var tile = first + face;
                DrawCasters(view, fit.View, fit.Projection, fit.ViewProjection, ShadowAtlasPass.Tile(tile, columns, size), light.Position, light.Range);
            }
        }
        EndAtlas();
        _local.SpotCount = _shadowedSpots;
        _local.PointCount = _shadowedPoints;
    }

    // M19 S7b: whether the atlas pass is open on the device (ShadowAtlasPass).
    private bool _atlasOnDevice;

    /// <summary>
    /// Starts drawing a shadow atlas: one depth-only pass on the device that clears it (S7b). Without a device frame
    /// nothing is drawn.
    /// </summary>
    private void BeginAtlas(DepthAtlas atlas)
    {
        var depth = atlas.Target.Depth;
        _atlasOnDevice = !depth.IsNull && GpuInterop.HasDevice && ShadowAtlasPass.Begin(shader.MeshDraw, GpuInterop.Device, depth);
    }

    private void EndAtlas()
    {
        if (!_atlasOnDevice) return;
        shader.MeshDraw.EndCamera();
        _atlasOnDevice = false;
    }

    /// <summary>
    /// Draws one shadow tile: the casters in the light camera's frustum (and, with a <paramref name="rangeRadius"/>,
    /// within that light's range) into the atlas square <paramref name="tile"/>, a viewport of the atlas pass (S7b).
    /// </summary>
    private void DrawCasters(in CameraView view, in Matrix4x4 lightView, in Matrix4x4 lightProjection, in Matrix4x4 lightViewProjection,
        RectI tile, Vector3 rangeCenter, float rangeRadius)
    {
        if (!_atlasOnDevice) return;
        ShadowAtlasPass.SetTile(shader.MeshDraw, lightView, lightProjection, tile);

        var frustum = Frustum.From(lightViewProjection);
        if (_tileCasters.Length < _casterCount) _tileCasters = new RenderItem3D[Math.Max(_casterCount, _tileCasters.Length * 2)];
        var count = 0;
        var ranged = rangeRadius > 0;
        for (var i = 0; i < _casterCount; i++)
        {
            ref readonly var item = ref _casters[i];
            if (!frustum.Intersects(item.Center, item.Radius)) continue;
            if (ranged && Vector3.DistanceSquared(item.Center, rangeCenter) > (rangeRadius + item.Radius) * (rangeRadius + item.Radius)) continue;
            _tileCasters[count++] = item; // still in batch order
        }
        shader.Depth.BeginPass();
        shader.Stats.ShadowPasses++;
        var pass = pipeline.Pass;
        pass.BeginShadow(view, lightView, lightProjection, frustum);
        try
        {
            var casters = _tileCasters.AsSpan(0, count);
            var start = 0;
            for (var i = 1; i <= casters.Length; i++)
            {
                if (i < casters.Length && casters[i].Kind == casters[start].Kind) continue;
                _kinds[casters[start].Kind].DrawDepth(casters[start..i]);
                start = i;
            }
        }
        finally
        {
            pass.End();
        }
    }

    /// <remarks>
    /// M22 S4: with <paramref name="temporal"/> active, the camera's G-buffer-lite targets attach to its passes and the
    /// lit programs get last frame's view and reflections.
    /// </remarks>
    public void DrawView(in CameraView view, in RenderSurface surface, Draw draw, in TemporalFrame temporal = default)
    {
        if (view.ViewportWidth <= 0 || view.ViewportHeight <= 0) return;

        // M19 S7a: the camera draws in render passes on the device, with its view in a ViewState. They load the target,
        // and the first clears the viewport with a scissored ClearRect (color + depth, or depth only).
        var meshes = shader.MeshDraw;
        var pixels = surface.GlRect(view.ViewportX, view.ViewportY, view.ViewportWidth, view.ViewportHeight);
        if (!DeviceTarget(surface, out var color, out var depth)) return;
        var shadowed = _shadows.Active;
        var localShadowed = _local.SpotCount + _local.PointCount > 0;
        PrepareVariableRate(view, surface, pixels, color, depth, temporal); // M23b B4: outside any pass
        if (!BeginDevicePass(view, surface, pixels, color, depth, shadowed, localShadowed, temporal.GBuffer, out var viewState)) return;
        if (RayTraced is { Shadows: true } traced && !_bakingProbe)
        {
            // M23b B2: the lit and terrain twins trace their shadows (the directional light where its cascades are on).
            var shadowSettings = Quality != null ? Quality.Cap(lighting.Shadows) : lighting.Shadows;
            var local = view.Shadows && shadowSettings.Enabled && shadowSettings.Strength > 0;
            meshes.SetRayTracedShadows(traced.ShadowView(shadowed, local, shadowSettings.Strength));
        }
        if (RayTraced is { GlobalIllumination: true } gi && !_bakingProbe && lighting.Model == LightingModel.Pbr)
            meshes.SetRayTracedGlobalIllumination(gi.GlobalIlluminationView()); // M23b B3a: the probes' diffuse light
        // M24 A4: the sun's contact shadows march through this camera's depth of last frame (copied after it drew).
        var contact = _contactDepth.Effective(lighting.ContactShadows, Quality);
        var contactCamera = contact.Active && !_bakingProbe && view.Entity.IsAlive ? view.Entity.Id : -1;
        if (contactCamera >= 0) meshes.SetContactShadows(_contactDepth.View(contactCamera, viewState.Viewport, contact, temporal.Active));

        var projection = surface.Projection(view.Projection);
        var viewMatrix = view.View;
        meshes.SetDrawShadingRate(meshes.SkyShadingRate); // M23b B4: the sky's own rate (nothing unless the camera runs VRS)
        DrawSky(view, viewMatrix, projection); // M18: the background, before anything else
        meshes.ResetDrawShadingRate();

        var frustum = Frustum.From(view.CullingViewProjection); // once per camera: lights and items cull against it
        BeginLights(view, frustum, viewState.FlipY);
        if (temporal.Active) meshes.SetReflections(temporal.Reflections); // M22 S4: last frame's reflections
        var pass = pipeline.Pass;
        pass.Begin3D(view, surface, RenderStage.BeforeScene);
        try
        {
            pipeline.RunPasses(RenderStage.BeforeScene, pass); // logs a throwing hook and goes on
            _occluders?.BeginView(view.Entity, view.IgnoreOccluderFades);
            foreach (var kind in _kinds) kind.BeginView(view);
            DrawItems(view, frustum, surface, viewMatrix * projection);
            if (Batch3D != null)
            {
                meshes.SetDrawShadingRate(ShadingRate.Rate1x1, ShadingRateCombiner.Keep); // M23b B4: debug shapes, billboards and text stay sharp
                draw.Execute3D(view.LayerMask, Batch3D, meshes); // M19 S7d: in the camera's pass
                meshes.ResetDrawShadingRate();
            }
            pass.Stage = RenderStage.AfterScene;
            pipeline.RunPasses(RenderStage.AfterScene, pass);
        }
        finally
        {
            // Also when a custom renderable throws: don't leave the pass active or the camera open for the next one.
            pass.End();
            meshes.EndCamera();
        }
        if (contactCamera >= 0) _contactDepth.Capture(GpuInterop.Device, contactCamera, depth, viewState); // M24 A4: for next frame (outside any pass)
    }

    /// <summary>
    /// M23b B4: builds the camera's shading-rate image (outside any pass) and hands it to the next camera on the device, for
    /// off-screen 3D cameras while variable-rate shading runs (not probe bakes, not the window).
    /// </summary>
    private void PrepareVariableRate(in CameraView view, in RenderSurface surface, RectI pixels, GpuTexture color, GpuTexture depth, in TemporalFrame temporal)
    {
        var meshes = shader.MeshDraw;
        var vrs = VariableRate;
        if (vrs is not { Active: true } || _bakingProbe || color.IsNull || GpuInterop.Commands(GpuInterop.Device) is not { } cmd)
        {
            meshes.SetNextCameraShadingRate(default, false);
            return;
        }
        var settings = vrs.Settings;
        meshes.SkyShadingRate = VariableRateShading.RateOf(settings.SkyRate);
        meshes.ParticleShadingRate = VariableRateShading.RateOf(settings.ParticleRate);
        var (header, volume) = _viewFog && Fog != null ? Fog.Bindings(true) : default;
        var inputs = new ShadingRateImages.Inputs(color, temporal.Active ? temporal.GBuffer.Velocity : default, depth, header, volume);
        var drawn = view.View * surface.Projection(view.Projection);
        var rates = vrs.Build(cmd, view, surface.PixelWidth, surface.PixelHeight, pixels, inputs, drawn);
        meshes.SetNextCameraShadingRate(rates, true);
    }

    /// <summary>
    /// Starts the camera on the device (<see cref="MeshDraw.BeginCamera"/>) on the window or the surface's off-screen
    /// target, keeping the first section open for the sky and the scene. False when there is no GPU device frame.
    /// </summary>
    private bool BeginDevicePass(in CameraView view, in RenderSurface surface, RectI pixels, GpuTexture color, GpuTexture depth,
        bool shadowed, bool localShadowed, in GBufferTargets gbuffer, out ViewState state)
    {
        var device = GpuInterop.Device;
        state = ViewState.Create(view.View, view.Projection, surface.FlipY, device.Conventions, pixels, view.FullWindow ? null : pixels);
        var meshes = shader.MeshDraw;
        // M23b B0: each camera entity keeps its own meshlet occlusion history (not the probe bakes' six faces).
        meshes.OcclusionKey = !_bakingProbe && view.Entity.IsAlive ? view.Entity.Id : -1;
        meshes.AntiAliasCutouts = lighting.AntiAliasCutouts; // M24 A1
        var ok = meshes.BeginCamera(device, color, depth, new RectI(0, 0, surface.PixelWidth, surface.PixelHeight), state, view.FullWindow, view.ClearColor,
            surface.Clear, color.IsNull ? default : gbuffer);
        if (ok) meshes.SetShadowMaps(shadowed ? _shadows.Atlas.Target.Depth : default, localShadowed ? _local.Atlas.Target.Depth : default);
        if (ok && Clusters != null)
        {
            var (lights, cells, indices) = Clusters.Bindings(_viewClustered); // M22 S5: placeholders when not clustered
            meshes.SetClusters(lights, cells, indices);
        }
        if (ok && Fog != null)
        {
            var (header, volume) = Fog.Bindings(_viewFog); // M22 S8: placeholders when the view has no fog
            meshes.SetFog(header, volume);
        }
        return ok;
    }

    /// <summary>
    /// The device textures of the surface the camera draws on (the window, or the surface's off-screen target, M19 S8);
    /// false without a device or for an off-screen surface without a colour texture.
    /// </summary>
    private static bool DeviceTarget(in RenderSurface surface, out GpuTexture color, out GpuTexture depth)
    {
        color = surface.Color;
        depth = surface.Depth;
        if (!GpuInterop.HasDevice) return false;
        return !surface.Offscreen || !color.IsNull;
    }

    /// <summary>Whether PBR surfaces take their indirect light from the baked sky this frame (the model, the settings and the quality tier allow it).</summary>
    private bool IblActive => Ibl is { Ok: true, SkyReady: true } && lighting.Model == LightingModel.Pbr && lighting.Ibl.Enabled && (Quality?.Ibl ?? true);

    /// <summary>
    /// Once per frame, after <see cref="Gather"/> and before any camera (M22 S2): steps the image-based lighting bake of
    /// the first camera in <paramref name="views"/> that has a <see cref="Graphics.Sky"/> (the global sky, as for
    /// <see cref="Sky.FogFromSky"/>), and the reflection probe bakes, whose six views draw the scene like a camera
    /// (through <paramref name="draw"/>'s 3D commands too). Everything here records outside render passes.
    /// </summary>
    public void PrepareEnvironment(ReadOnlySpan<CameraView> views, Draw draw)
    {
        _frame++;
        var ibl = Ibl;
        if (ibl == null || !ibl.Ok || Sky == null || !GpuInterop.HasDevice || GpuInterop.Commands(GpuInterop.Device) is not { } cmd)
        {
            shader.MeshDraw.SetIbl(default);
            return;
        }
        var device = GpuInterop.Device;
        var settings = lighting.Ibl;
        var wanted = lighting.Model == LightingModel.Pbr && settings.Enabled && (Quality?.Ibl ?? true);
        CameraView skyView = default;
        Graphics.Sky sky = default;
        var hasSky = false;
        foreach (ref readonly var v in views)
        {
            if (!v.Is3D || !v.Entity.IsAlive || !v.Entity.TryGet(out sky) || !sky.Enabled) continue;
            skyView = v;
            hasSky = true;
            break;
        }
        if (!wanted || !hasSky)
        {
            if (!hasSky) ibl.DropSky();
            shader.MeshDraw.SetIbl(default);
            return;
        }
        var probes = Probes;
        ibl.Ensure(device, probes?.MaxProbes ?? 0);
        var sun = _shadowLight >= 0 ? _shadowLight : _dirCount > 0 ? 0 : -1;
        var hasSun = sun >= 0;
        var sunTravel = hasSun ? _dirDirection[sun] : default;
        var sunColor = hasSun ? _dirColor[sun] : default;
        var fog = lighting.Fog;
        var hash = Sky.CaptureHash(sky, hasSun, sunTravel, sunColor, fog);
        ibl.StepSky(cmd, device, _frame, hash, settings.MinFramesBetweenBakes, out var captureInto);
        if (!captureInto.IsNull && Sky.Capture(cmd, device, captureInto, IblAtlas.EnvironmentSize, sky, hasSun, sunTravel, sunColor, fog))
            ibl.SkyCaptured(hash, _frame);
        if (probes != null) StepProbes(cmd, device, ibl, probes, skyView, draw);
        shader.MeshDraw.SetIbl(ibl.SkyReady ? ibl.Atlas : default);
    }

    /// <summary>One frame of the probe bakes: finish last frame's capture, or capture the next queued probe.</summary>
    private void StepProbes(ICommandList cmd, IGpuDevice device, IblRenderer ibl, ReflectionProbes probes, in CameraView skyView, Draw draw)
    {
        if (probes.ClearRequested)
        {
            probes.ClearRequested = false;
            probes.Baked.Clear();
        }
        // Forget probes whose entity is gone (their rows become free).
        _liveProbes.Clear();
        var all = probes.TakeAll();
        foreach (var chunk in _probeQuery.Chunks)
        {
            var ps = chunk.Span2;
            var ids = chunk.Entities.Ids;
            for (var i = 0; i < ps.Length; i++)
            {
                _liveProbes.Add(ids[i]);
                if (all && ps[i].Enabled) probes.Enqueue(ids[i]);
            }
        }
        _staleProbes.Clear();
        foreach (var id in probes.Baked.Keys)
            if (!_liveProbes.Contains(id)) _staleProbes.Add(id);
        foreach (var id in _staleProbes) probes.Baked.Remove(id);

        if (ibl.PendingProbeRow > 0)
        {
            var row = ibl.StepProbe(cmd, device);
            if (row > 0 && probes.Running >= 0) probes.Baked[probes.Running] = row;
            probes.Running = -1;
            return;
        }
        probes.Running = -1;
        SharpenProbes(probes);
        if (!ibl.SkyReady) return; // the probe's views light their surfaces with the sky's IBL: wait for its first bake
        for (var id = probes.Dequeue(); id >= 0; id = probes.Dequeue())
        {
            if (!FindProbe(id, out var position, out var probe) || !probe.Enabled) continue;
            var row = probes.Baked.TryGetValue(id, out var existing) ? existing : FreeRow(probes);
            if (row <= 0) continue; // every row is taken: bake again after removing a probe (or raise MaxProbes)
            RenderProbeFaces(device, ibl, probes, skyView, position + probe.CaptureOffset, draw);
            ibl.CaptureProbe(cmd, device, row);
            probes.Running = id;
            if (!_sharpening && Streaming is { Reporting: true } && !_coarseProbes.Contains(id)) _coarseProbes.Add(id);
            return;
        }
        _sharpening = false; // the queue is empty
    }

    private readonly List<int> _coarseProbes = []; // baked while textures may have lacked mips, to bake once more
    private bool _sharpening;
    private int _settledFrames;

    /// <summary>
    /// A probe is baked when the game asks, once, but texture streaming only learns which mips it shows by drawing it (M24
    /// A7): when streaming has settled after the bake, the probe is baked a second time.
    /// </summary>
    private void SharpenProbes(ReflectionProbes probes)
    {
        if (_coarseProbes.Count == 0) return;
        _settledFrames = Streaming is { Settled: true } ? _settledFrames + 1 : 0;
        if (_settledFrames < 4) return; // a frame for the bake's reports, one for the plan that follows, and some for assets still loading
        foreach (var id in _coarseProbes) probes.Enqueue(id);
        _coarseProbes.Clear();
        _settledFrames = 0;
        _sharpening = true;
    }

    private bool FindProbe(int id, out Vector3 position, out ReflectionProbe probe)
    {
        foreach (var chunk in _probeQuery.Chunks)
        {
            var ms = chunk.Span1;
            var ps = chunk.Span2;
            var ids = chunk.Entities.Ids;
            for (var i = 0; i < ps.Length; i++)
            {
                if (ids[i] != id) continue;
                position = ms[i].Value.Translation;
                probe = ps[i];
                return true;
            }
        }
        position = default;
        probe = default;
        return false;
    }

    private static int FreeRow(ReflectionProbes probes)
    {
        for (var row = 1; row <= probes.MaxProbes; row++)
            if (!probes.Baked.ContainsValue(row)) return row;
        return -1;
    }

    /// <summary>
    /// Draws the six 90° views around <paramref name="position"/> into the probe faces target (a 3 × 2 grid, the faces of
    /// <see cref="ShadowMath.FaceDirection"/>), each like a camera: shadows, sky, every renderable, without reflection
    /// probes (no feedback).
    /// </summary>
    private void RenderProbeFaces(IGpuDevice device, IblRenderer ibl, ReflectionProbes probes, in CameraView skyView, Vector3 position, Draw draw)
    {
        var size = probes.CaptureResolution;
        var (color, depth) = ibl.Faces(device, size);
        var surface = RenderSurface.Target(color, depth, 3 * size, 2 * size, 3 * size, 2 * size);
        var near = probes.CaptureNear > 0 ? probes.CaptureNear : 0.1f;
        var far = probes.CaptureFar > near ? probes.CaptureFar : near + 500f;
        var projection = CameraView.GlPerspective(MathF.PI * 0.5f, 1f, near, far);
        _bakingProbe = true;
        try
        {
            for (var face = 0; face < 6; face++)
            {
                var forward = ShadowMath.FaceDirection(face);
                var up = ShadowMath.FaceUp(face);
                var view = Matrix4x4.CreateLookAt(position, position + forward, up);
                var v = new CameraView
                {
                    Entity = skyView.Entity, // the sky it shows
                    LayerMask = probes.LayerMask,
                    ClearColor = new Color(0, 0, 0, 255),
                    ViewportX = face % 3 * size,
                    ViewportY = face / 3 * size,
                    ViewportWidth = size,
                    ViewportHeight = size,
                    Zoom = 1f,
                    Is3D = true,
                    Shadows = true,
                    Near = near,
                    Far = far,
                    IgnoreOccluderFades = true,
                    Position = position,
                    Forward = forward,
                    Up = up,
                    View = view,
                    Projection = projection,
                    ViewProjection = view * projection,
                };
                RenderShadows(v);
                DrawView(v, face == 0 ? surface.WithClear(new Color(0, 0, 0, 255)) : surface, draw);
            }
        }
        finally
        {
            _bakingProbe = false;
        }
    }

    /// <summary>
    /// The view's image-based lighting uniforms: <c>yetiIblParams</c>, and the baked probes nearest to the camera
    /// (smallest box first), none while a probe bakes.
    /// </summary>
    private void PrepareViewEnvironment(in CameraView view)
    {
        _probeCount = 0;
        if (!IblActive)
        {
            _iblParams = Vector4.Zero;
            return;
        }
        var settings = lighting.Ibl;
        var specular = settings.Specular && (Quality?.IblSpecular ?? true) ? Positive(settings.SpecularIntensity) : 0f;
        _iblParams = new Vector4(settings.MatchAmbient ? 2f : 1f, specular, Positive(settings.Intensity), Ibl!.Rows);
        var probes = Probes;
        if (probes == null || !probes.Enabled || _bakingProbe || probes.Baked.Count == 0 || !(Quality?.ReflectionProbes ?? true)) return;
        foreach (var chunk in _probeQuery.Chunks)
        {
            var ms = chunk.Span1;
            var ps = chunk.Span2;
            var ids = chunk.Entities.Ids;
            for (var i = 0; i < ps.Length; i++)
            {
                ref readonly var p = ref ps[i];
                if (!p.Enabled || !probes.Baked.TryGetValue(ids[i], out var row)) continue;
                var center = ms[i].Value.Translation;
                var half = Vector3.Abs(p.Size) * 0.5f;
                var min = center - half;
                var max = center + half;
                // Nearest to the camera first: the distance to the box (0 inside), then the smaller box.
                var distance = Vector3.Distance(Vector3.Clamp(view.Position, min, max), view.Position);
                var score = distance * 1e4f + half.X * half.Y * half.Z;
                var slot = _probeCount;
                if (slot == _probeMin.Length)
                {
                    if (score >= _probeScore[slot - 1]) continue;
                    slot--;
                }
                else _probeCount++;
                while (slot > 0 && _probeScore[slot - 1] > score)
                {
                    _probeScore[slot] = _probeScore[slot - 1];
                    _probeMin[slot] = _probeMin[slot - 1];
                    _probeMax[slot] = _probeMax[slot - 1];
                    _probeCenter[slot] = _probeCenter[slot - 1];
                    slot--;
                }
                _probeScore[slot] = score;
                _probeMin[slot] = new Vector4(min, row);
                _probeMax[slot] = new Vector4(max, MathF.Max(0f, p.BlendDistance));
                _probeCenter[slot] = new Vector4(center + p.CaptureOffset, Positive(p.Intensity));
            }
        }
        // Where boxes overlap the shader blends in order, so the smaller (more local) box goes first.
        SortBySize(_probeCount);
    }

    private void SortBySize(int count)
    {
        for (var i = 1; i < count; i++)
            for (var j = i; j > 0 && Volume(j) < Volume(j - 1); j--)
            {
                (_probeMin[j], _probeMin[j - 1]) = (_probeMin[j - 1], _probeMin[j]);
                (_probeMax[j], _probeMax[j - 1]) = (_probeMax[j - 1], _probeMax[j]);
                (_probeCenter[j], _probeCenter[j - 1]) = (_probeCenter[j - 1], _probeCenter[j]);
            }

        float Volume(int k)
        {
            var d = new Vector3(_probeMax[k].X - _probeMin[k].X, _probeMax[k].Y - _probeMin[k].Y, _probeMax[k].Z - _probeMin[k].Z);
            return d.X * d.Y * d.Z;
        }
    }

    private static float Positive(float v) => float.IsFinite(v) && v > 0f ? v : 0f;

    /// <summary>Draws the camera entity's <see cref="Graphics.Sky"/>, its sun from the shadow-casting (else first) directional light.</summary>
    private void DrawSky(in CameraView view, in Matrix4x4 viewMatrix, in Matrix4x4 projection)
    {
        if (Sky == null || Batch3D == null || !view.Entity.IsAlive || !view.Entity.TryGet<Graphics.Sky>(out var sky) || !sky.Enabled) return;
        var sun = _shadowLight >= 0 ? _shadowLight : _dirCount > 0 ? 0 : -1;
        Sky.Draw(sky, viewMatrix, projection, sun >= 0, sun >= 0 ? _dirDirection[sun] : default, sun >= 0 ? _dirColor[sun] : default,
            Batch3D, shader.MeshDraw, lighting.Fog);
    }

    /// <summary>
    /// Picks this camera's lights: the strongest visible point and spot lights, the shadow-casting ones (up to the
    /// shadowed limits) first, so light <c>i</c> uses shadow slot <c>i</c>. Fills the per-camera light arrays.
    /// Deterministic, so <see cref="RenderShadows"/> and <see cref="DrawView"/> agree.
    /// </summary>
    private void SelectLights(in CameraView view, in Frustum frustum)
    {
        var points = LightSelection.Select(_allPoints.AsSpan(0, _allPointCount), frustum, view.Position, _pointPicked, _pointScore);
        _shadowedPoints = LightSelection.ShadowedFirst(_allPoints.AsSpan(0, _allPointCount), _pointPicked.AsSpan(0, points), _maxShadowedPoint);
        for (var i = 0; i < points; i++)
        {
            ref readonly var p = ref _allPoints[_pointPicked[i]];
            _pointPosition[i] = p.Position;
            _pointColor[i] = p.Color;
            _pointRange[i] = p.Range;
        }
        var spots = LightSelection.Select(_allSpots.AsSpan(0, _allSpotCount), frustum, view.Position, _spotPicked, _spotScore);
        _shadowedSpots = LightSelection.ShadowedFirst(_allSpots.AsSpan(0, _allSpotCount), _spotPicked.AsSpan(0, spots), _maxShadowedSpot);
        for (var i = 0; i < spots; i++)
        {
            ref readonly var p = ref _allSpots[_spotPicked[i]];
            _spotPosition[i] = p.Position;
            _spotDirection[i] = p.Direction;
            _spotColor[i] = p.Color;
            _spotRange[i] = p.Range;
            _spotCone[i] = p.Cone;
        }
        _selectedPoints = points;
        _selectedSpots = spots;
    }

    /// <summary>Selects this camera's lights and starts the shader pass.</summary>
    private void BeginLights(in CameraView view, in Frustum frustum, bool offscreen)
    {
        SelectLights(view, frustum);
        var ambient = lighting.Ambient;
        var localShadowed = _local.SpotCount + _local.PointCount > 0;
        shader.BeginView(view.Position, view.Forward, LitShader.ToVector(ambient.Color, ambient.Intensity),
            _dirDirection, _dirColor, _dirCount,
            _pointPosition, _pointColor, _pointRange, _selectedPoints,
            _spotPosition, _spotDirection, _spotColor, _spotRange, _spotCone, _selectedSpots,
            lighting.Fog, _shadowLight, _shadows.Active ? _shadows : null, localShadowed ? _local : null, offscreen);
        PrepareViewEnvironment(view); // M22 S2
        shader.SetEnvironment(lighting.Model, _iblParams, _probeMin.AsSpan(0, _probeCount), _probeMax.AsSpan(0, _probeCount), _probeCenter.AsSpan(0, _probeCount));
        SetViewClusters();
    }

    /// <summary>Whether the view's programs light from its clusters (M22 S5; the rest of the view is in the cells' header).</summary>
    private void SetViewClusters() => shader.SetClusters(_viewClustered);



    private void DrawItems(in CameraView view, in Frustum frustum, in RenderSurface surface, in Matrix4x4 viewProjection)
    {
        var items = _queue.Items;
        if (_opaque.Length < items.Length) _opaque = new RenderItem3D[Math.Max(items.Length, _opaque.Length * 2)];
        int opaque = 0, transparent = 0;
        var streaming = Streaming is { Reporting: true } s ? s : null;
        var claim = streaming is { Unclaimed: true };
        foreach (ref readonly var item in items)
        {
            if (!Visible(item, view, frustum, CullScale))
            {
                if (claim) _kinds[item.Kind].ReportTextures(item.Payload, streaming!, 0f);
                continue;
            }
            if (streaming != null) _kinds[item.Kind].ReportTextures(item.Payload, streaming, TextureStreaming.PixelsPerUnit(view, item.Center, item.Radius));
            if (!item.Transparent)
            {
                _opaque[opaque++] = item;
                continue;
            }
            if (transparent == _transparent.Length) Array.Resize(ref _transparent, _transparent.Length * 2);
            _transparent[transparent] = item;
            _transparent[transparent++].Depth = Vector3.Dot(item.Center - view.Position, view.Forward);
        }

        var opaqueSpan = _opaque.AsSpan(0, opaque);
        if (Decals != null && Decals.Prepare(view, frustum) > 0)
        {
            // M18: receivers, then the decals over them, then the opaque geometry that doesn't receive them.
            var split = PartitionByLayer(opaqueSpan, DecalReceivers());
            opaqueSpan[..split].Sort(RenderQueue3D.OpaqueOrder);
            opaqueSpan[split..].Sort(RenderQueue3D.OpaqueOrder);
            DrawRuns(opaqueSpan[..split]);
            shader.MeshDraw.FinishOcclusion(); // M23b B0: the receivers' late meshlets, before the decals read the depth
            Decals.Draw(view, surface, viewProjection); // M19 S7d: on the device, the depth copied between sections
            DrawRuns(opaqueSpan[split..]);
        }
        else
        {
            opaqueSpan.Sort(RenderQueue3D.OpaqueOrder);
            DrawRuns(opaqueSpan);
        }
        shader.MeshDraw.FinishOcclusion(); // M23b B0: the late meshlet pass, before the transparent geometry
        var transparentSpan = _transparent.AsSpan(0, transparent);
        transparentSpan.Sort(RenderQueue3D.TransparentOrder);
        DrawRuns(transparentSpan);
    }

    /// <summary>Texture streaming, told which textures visible items draw with (null: none).</summary>
    public TextureStreaming? Streaming { get; init; }

    /// <summary>
    /// The diameter in pixels a bounding sphere covers on the camera's viewport: perspective by its distance (never
    /// closer than the near plane), orthographic by the projection's scale.
    /// </summary>
    internal static float ProjectedDiameter(in CameraView view, Vector3 center, float radius)
    {
        var scale = view.Projection.M22 * view.ViewportHeight * 0.5f; // pixels per unit at distance 1 (perspective) or per unit (ortho)
        if (view.Projection.M44 == 1f) return 2f * radius * scale; // orthographic
        var distance = Math.Max(Vector3.Distance(center, view.Position) - radius, Math.Max(view.Near, 1e-3f));
        return 2f * radius * scale / distance;
    }

    /// <summary>
    /// Whether a queued item draws for a camera: on one of its layers, in its frustum, and within its layer's
    /// <see cref="Camera3D.LayerCullDistances"/> (M18). The same test for every kind: meshes, terrain chunks, scatter chunks.
    /// </summary>
    internal static bool Visible(in RenderItem3D item, in CameraView view, in Frustum frustum, float cullScale = 1f) =>
        (item.LayerBit & view.LayerMask) != 0 && frustum.Intersects(item.Center, item.Radius)
        && DistanceCulling.Visible(view.LayerCullDistances, item.LayerBit, view.Position, item.Center, item.Radius, cullScale);

    /// <summary>Moves the items on <paramref name="layers"/> to the front; returns how many there are. Order isn't kept (sort after).</summary>
    internal static int PartitionByLayer(Span<RenderItem3D> items, uint layers)
    {
        var front = 0;
        for (var i = 0; i < items.Length; i++)
        {
            if ((items[i].LayerBit & layers) == 0) continue;
            if (i != front) (items[front], items[i]) = (items[i], items[front]);
            front++;
        }
        return front;
    }

    private void DrawRuns(ReadOnlySpan<RenderItem3D> items)
    {
        var start = 0;
        for (var i = 1; i <= items.Length; i++)
        {
            if (i < items.Length && items[i].Kind == items[start].Kind) continue;
            _kinds[items[start].Kind].Draw(items[start..i]);
            start = i;
        }
    }
}

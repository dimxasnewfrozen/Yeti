namespace Yeti.Graphics;

/// <summary>Whether the 3D renderer keeps a ray-tracing scene (<see cref="RayTracing.Mode"/>).</summary>
public enum RayTracingMode
{
    /// <summary>Never (the default): no acceleration structures are built and nothing traces rays.</summary>
    Off,

    /// <summary>
    /// On the native Vulkan backend when the GPU has acceleration structures and ray queries: the renderer keeps a
    /// bottom-level acceleration structure per mesh and rebuilds or refits the scene's top level every frame, for ray-traced
    /// effects to trace. Elsewhere (SDL3, raylib, GPUs without ray tracing) quietly nothing, and effects keep their
    /// fallbacks.
    /// </summary>
    Auto,
}

/// <summary>
/// The ray-tracing scene (docs/design/native-vulkan.md), a resource the client plugin adds (insert
/// your own before <c>ClientPlugin</c> to change the defaults). When it is on, the 3D renderer turns the frame's render
/// queue into acceleration structures each frame, once for the world (not per camera): every mesh, model, LOD group,
/// scatter field and terrain gets a bottom level, built when it first appears, a few per frame within
/// <see cref="BuildBudgetTriangles"/> so loading doesn't hitch, then compacted; and a top level of their instances, refitted
/// when only transforms moved and rebuilt when the set of instances changed. Each instance's custom index names a
/// per-instance record (its geometry's buffer addresses and its material's base colour), so later passes find what a ray hit.
/// </summary>
/// <remarks>
/// <para>Not in the scene: skinned (animated) models, dense foliage (grass; sparse layers such as trees are in it, see
/// <see cref="FoliageMaxDensity"/>), particles, trails and decals. Skinning runs in the vertex shader, so there is no
/// skinned vertex buffer to build from; effects keep their raster fallback for those.</para>
/// <para>Costs: GPU memory per bottom level (about 66 MB per million triangles before compaction, roughly half after),
/// and GPU time for the builds (bounded by <see cref="BuildBudgetTriangles"/>) and the top level each frame
/// (<see cref="Stats"/>).</para>
/// <para>The debug switch <c>YETI_DEBUG_RT_VIEW=1</c> turns it on and draws each 3D camera's view as traced by ray
/// queries (instances in flat colours, shaded by their faces), to compare with the raster scene.</para>
/// </remarks>
public sealed class RayTracing
{
    private long _budget = 250_000;
    private int _maxInstances = 65536, _rebuildInterval = 30, _lodLevel, _terrainStep = 1;

    /// <summary>Whether the renderer keeps the scene (default <see cref="RayTracingMode.Off"/>: it costs memory and GPU time, and nothing traces rays until ray-traced effects are on).</summary>
    public RayTracingMode Mode { get; set; } = RayTracingMode.Off;

    /// <summary>
    /// Triangles of new bottom levels built per frame at most (default 250,000: about 2 ms of GPU time on an RTX 4060 laptop GPU), so a level that loads many meshes
    /// spreads their builds over frames instead of hitching. A mesh larger than the budget still builds, alone in its
    /// frame. Instances of meshes not built yet are left out of the scene until they are.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Not positive.</exception>
    public long BuildBudgetTriangles
    {
        get => _budget;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _budget = value;
        }
    }

    /// <summary>Compact bottom levels once built (default true): about half the memory, for one copy each a frame or two after the build.</summary>
    public bool Compaction { get; set; } = true;

    /// <summary>The most instances the top level holds (default 65,536); instances past it are left out, with one warning.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not positive, or more than 16,777,215 (24-bit custom indices).</exception>
    public int MaxInstances
    {
        get => _maxInstances;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 16_777_215);
            _maxInstances = value;
        }
    }

    /// <summary>
    /// When only transforms change, the top level is refitted, which traces slower as instances drift; it is rebuilt after
    /// this many refits in a row (default 30), and whenever instances are added, removed or change mesh.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative.</exception>
    public int TopLevelRebuildInterval
    {
        get => _rebuildInterval;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _rebuildInterval = value;
        }
    }

    /// <summary>The LOD level LOD groups and scatter prototypes put in the scene (default 0, the most detailed; higher saves memory and build time). Impostors are never in it.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative.</exception>
    public int LodLevel
    {
        get => _lodLevel;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _lodLevel = value;
        }
    }

    /// <summary>
    /// Foliage layers this sparse or sparser (instances per square meter, default 0.05: trees, not grass) are placed whole on
    /// the CPU for the scene, by the same rules as on the GPU; denser layers (grass) stay out. 0: no foliage.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative.</exception>
    public float FoliageMaxDensity
    {
        get => _foliageDensity;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _foliageDensity = value;
        }
    }

    private float _foliageDensity = 0.05f;

    /// <summary>A terrain's bottom level takes every this many height samples on each side (default 1: all of them; 2 has a quarter of the triangles).</summary>
    /// <exception cref="ArgumentOutOfRangeException">Less than 1.</exception>
    public int TerrainSampleStep
    {
        get => _terrainStep;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _terrainStep = value;
        }
    }

    /// <summary>What the scene holds and what it cost, updated every frame it is on.</summary>
    public RayTracingStats Stats { get; } = new();

    /// <summary>
    /// Whether this device can trace rays: the native Vulkan backend on a GPU with ray queries. Known once the
    /// window is open (from the client plugin's startup on); a game can hide ray-tracing options where it is false.
    /// </summary>
    public bool Supported { get; internal set; }

    /// <summary>Ray-traced shadows: the shadow maps' replacement in the built-in lit and terrain shaders while the scene is on.</summary>
    public RayTracedShadows Shadows { get; } = new();

    /// <summary>Ray-traced ambient occlusion: GTAO's replacement for cameras with ambient occlusion while the scene is on.</summary>
    public RayTracedAmbientOcclusion AmbientOcclusion { get; } = new();

    /// <summary>Ray-traced reflections: the screen-space reflections' replacement for cameras with them while the scene is on.</summary>
    public RayTracedReflections Reflections { get; } = new();

    /// <summary>Ray-traced global illumination: irradiance probes in place of the image-based diffuse ambient while the scene is on.</summary>
    public RayTracedGlobalIllumination GlobalIllumination { get; } = new();

    /// <summary>
    /// An A/B switch's environment variable: <c>YETI_DEBUG_RT_EFFECTS=shadows,ao,reflections,gi</c> (any subset, or
    /// <c>all</c>, or <c>none</c>) turns the scene on and sets those effects' modes to <see cref="RayTracedEffectMode.On"/> and
    /// the others to <see cref="RayTracedEffectMode.Off"/> at startup, for screenshots and measurements of a game that leaves them off.
    /// </summary>
    public const string EffectsVariable = "YETI_DEBUG_RT_EFFECTS";

    /// <summary>Applies <see cref="EffectsVariable"/>'s value (null or empty: nothing) to these settings.</summary>
    internal void ApplyEffectsSwitch(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var all = value.Contains("all", StringComparison.OrdinalIgnoreCase);
        bool Has(string name) => all || value.Contains(name, StringComparison.OrdinalIgnoreCase);
        Mode = RayTracingMode.Auto;
        Shadows.Mode = Has("shadow") ? RayTracedEffectMode.On : RayTracedEffectMode.Off;
        AmbientOcclusion.Mode = Has("ao") || Has("occlusion") ? RayTracedEffectMode.On : RayTracedEffectMode.Off;
        Reflections.Mode = Has("reflection") ? RayTracedEffectMode.On : RayTracedEffectMode.Off;
        GlobalIllumination.Mode = HasWord("gi") || Has("illumination") ? RayTracedEffectMode.On : RayTracedEffectMode.Off;

        bool HasWord(string name)
        {
            if (all) return true;
            foreach (var part in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                if (part.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }

    /// <summary>The debug switch's environment variable: <c>YETI_DEBUG_RT_VIEW=1</c> turns the scene on and draws each 3D camera as ray queries see it.</summary>
    public const string DebugViewVariable = "YETI_DEBUG_RT_VIEW";

    /// <summary>
    /// An A/B switch's environment variable: <c>YETI_DEBUG_RAY_TRACING=1</c> sets <see cref="Mode"/> to
    /// <see cref="RayTracingMode.Auto"/> at startup, for measuring the scene's cost in a game that leaves it off.
    /// </summary>
    public const string EnableVariable = "YETI_DEBUG_RAY_TRACING";

    /// <summary>
    /// A profiling switch's environment variable: <c>YETI_DEBUG_RT_STATS=1</c> logs the scene's <see cref="Stats"/> every
    /// frame that builds bottom levels and every 60th frame otherwise (with the GPU times of the build passes).
    /// </summary>
    public const string StatisticsVariable = "YETI_DEBUG_RT_STATS";

    /// <summary>Whether <see cref="StatisticsVariable"/> was set to 1 when the process first asked.</summary>
    internal static bool LogStatistics { get; } = Environment.GetEnvironmentVariable(StatisticsVariable) == "1";

    /// <summary>Whether <see cref="DebugViewVariable"/> was set to 1 when the process first asked.</summary>
    internal static bool DebugView { get; } = Environment.GetEnvironmentVariable(DebugViewVariable) == "1";

    /// <summary>The quality caps and the player's choice, which win over <see cref="Mode"/>.</summary>
    internal RenderQuality? Quality { get; set; }

    /// <summary>Whether the scene is wanted (<see cref="Mode"/> where <see cref="RenderQuality.RayTracing"/> allows it, or the debug view).</summary>
    internal bool Enabled => Mode != RayTracingMode.Off && (Quality?.RayTracing ?? true) || DebugView;
}

/// <summary>What the ray-tracing scene holds and cost (<see cref="RayTracing.Stats"/>), updated each frame it is on.</summary>
public sealed class RayTracingStats
{
    /// <summary>Whether the scene was kept this frame (on, and the GPU has acceleration structures).</summary>
    public bool Active { get; internal set; }

    /// <summary>Bottom levels built (meshes and terrains in the scene).</summary>
    public int BottomLevels { get; internal set; }

    /// <summary>Bottom levels waiting for their build (the budget spreads them over frames).</summary>
    public int PendingBottomLevels { get; internal set; }

    /// <summary>The bottom levels' GPU memory, in bytes (after compaction where it happened).</summary>
    public long BottomLevelBytes { get; internal set; }

    /// <summary>Bottom levels compacted so far.</summary>
    public int Compacted { get; internal set; }

    /// <summary>Triangles of the bottom levels built this frame (at most the budget, unless one mesh is larger).</summary>
    public long BuiltTriangles { get; internal set; }

    /// <summary>Bottom levels built this frame.</summary>
    public int BuiltBottomLevels { get; internal set; }

    /// <summary>Bottom levels refitted this frame (meshes rewritten at run time).</summary>
    public int RefittedBottomLevels { get; internal set; }

    /// <summary>Instances in the top level this frame.</summary>
    public int Instances { get; internal set; }

    /// <summary>The top level's GPU memory, in bytes.</summary>
    public long TopLevelBytes { get; internal set; }

    /// <summary>What happened to the top level this frame.</summary>
    public RayTracingTopLevelAction TopLevelAction { get; internal set; }

    /// <summary>Top-level rebuilds since the scene started.</summary>
    public long TopLevelRebuilds { get; internal set; }

    /// <summary>Top-level refits since the scene started.</summary>
    public long TopLevelRefits { get; internal set; }

    /// <summary>The GPU time of the bottom-level builds of the most recent completed frame that had any, in milliseconds (GPU timestamps; 0 before).</summary>
    public double BottomLevelMilliseconds { get; internal set; }

    /// <summary>The GPU time of the most recent measured top-level rebuild, in milliseconds.</summary>
    public double TopLevelRebuildMilliseconds { get; internal set; }

    /// <summary>The GPU time of the most recent measured top-level refit, in milliseconds.</summary>
    public double TopLevelRefitMilliseconds { get; internal set; }
}

/// <summary>What the renderer did with the top level in a frame.</summary>
public enum RayTracingTopLevelAction
{
    /// <summary>Nothing changed (or the scene is off): the last top level stands.</summary>
    Kept,

    /// <summary>Only transforms changed: updated in place.</summary>
    Refitted,

    /// <summary>Built from scratch: the instances changed, or after <see cref="RayTracing.TopLevelRebuildInterval"/> refits.</summary>
    Rebuilt,
}

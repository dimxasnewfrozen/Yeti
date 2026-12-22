namespace Yeti.Graphics;

/// <summary>When the 3D renderer draws static meshes as GPU-culled meshlets (<see cref="MeshletRendering.Mode"/>).</summary>
public enum MeshletRenderingMode
{
    /// <summary>Never: every mesh draws through the classic vertex path. The default until meshlets are tuned (Hi-Z culling).</summary>
    Off,

    /// <summary>
    /// On the native Vulkan backend's full tier when the GPU has mesh shaders, or else draw counts from buffers (M23b B0: a
    /// compute pass culls the meshlets and the classic vertex path draws the survivors with <c>drawIndexedIndirectCount</c>)
    /// (D-077): static, opaque meshes of at least
    /// <see cref="MeshletRendering.MinTriangles"/> triangles drawn with the built-in lit and shadow shaders are culled per
    /// meshlet on the GPU. Elsewhere (SDL3, raylib, GPUs below that) quietly the classic path. Opt-in: set it
    /// before meshes upload.
    /// </summary>
    Auto,
}

/// <summary>
/// GPU-driven meshlet rendering (M23 A7, D-077; docs/design/native-vulkan.md, step A7), a resource the client plugin adds
/// (insert your own before <c>ClientPlugin</c> to change the defaults before any mesh loads). Meshes are cut into meshlets
/// of up to 64 vertices and 124 triangles, each with a bounding sphere and a normal cone: at import by meshoptimizer
/// (<c>Yeti.Import</c>'s meshlet processor, stored in the model file), or at load by a simpler builder for meshes without
/// that stream. A task shader culls them against the view frustum, where back faces are culled by their normal cone, and
/// in cameras against a Hi-Z pyramid of the camera's depth (two passes: last frame's visible meshlets first, then the
/// ones that became visible, M23b B0); a mesh shader draws the rest with the lit (or shadow) fragment shader the classic path uses, so the pixels are the same.
/// </summary>
/// <remarks>
/// <para>Not drawn as meshlets: skinned meshes, blended (transparent) materials, custom shaders, meshes rewritten at run
/// time, and every mesh on a backend or GPU without mesh shaders. The A/B switch <c>YETI_DEBUG_NO_MESHLETS=1</c> turns
/// the path off for a run.</para>
/// <para>The meshlet buffers (each mesh's meshlets and a copy of the vertex attributes the mesh shader reads) are made
/// when a mesh is uploaded: changing <see cref="Mode"/> or <see cref="MinTriangles"/> applies to meshes loaded after it.
/// Turning <see cref="Mode"/> off later stops drawing through them at once.</para>
/// </remarks>
public sealed class MeshletRendering
{
    private int _minTriangles = 256;

    /// <summary>
    /// When meshes draw as meshlets (default <see cref="MeshletRenderingMode.Off"/>: without Hi-Z occlusion culling, meshlets
    /// can cost more GPU time than the classic path on dense scenes). Read when meshes upload: set it before they load, then
    /// <see cref="MeshletRenderingMode.Off"/> and back switch already uploaded meshes at run time.
    /// </summary>
    public MeshletRenderingMode Mode { get; set; } = MeshletRenderingMode.Off;

    /// <summary>
    /// Make the meshlet buffers and the mesh-shader variants at upload even while <see cref="Mode"/> is
    /// <see cref="MeshletRenderingMode.Off"/> (M23b B6; default false). Drawing still follows <see cref="Mode"/>, so with it
    /// a game can switch meshlets on at run time for meshes already loaded (an options menu, an A/B comparison); without
    /// it, turning <see cref="Mode"/> on applies only to meshes loaded afterwards. Costs the meshlet buffers' memory and
    /// the variants' compile time on GPUs that draw meshlets; nothing elsewhere.
    /// </summary>
    public bool BuildWhileOff { get; set; }

    /// <summary>
    /// Meshes with fewer triangles keep the classic path (default 256: a couple of meshlets gain nothing from culling and
    /// cost a meshlet buffer). Read when a mesh is uploaded.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative.</exception>
    public int MinTriangles
    {
        get => _minTriangles;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _minTriangles = value;
        }
    }

    /// <summary>Cull meshlets outside the view frustum (default true).</summary>
    public bool FrustumCulling { get; set; } = true;

    /// <summary>Cull meshlets whose triangles all face away from the camera, where the material culls back faces (default true).</summary>
    public bool ConeCulling { get; set; } = true;

    /// <summary>
    /// Cull meshlets hidden behind nearer geometry (M23b B0): two-pass Hi-Z occlusion in the cameras' passes (not in shadow
    /// atlases), from a per-camera history of which meshlets were visible, so nothing pops (default true).
    /// </summary>
    public bool OcclusionCulling { get; set; } = true;

    /// <summary>
    /// A camera's late pass builds and tests the Hi-Z pyramid only when its meshlet draws hold at least this many meshlets
    /// (× instances) this frame (default 2048): below that the pyramid costs more than it culls, and the late pass draws
    /// what the early pass didn't without testing (so nothing pops). 0: always.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative.</exception>
    public int OcclusionMinMeshlets
    {
        get => _occlusionMin;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _occlusionMin = value;
        }
    }

    private int _occlusionMin = 2048;

    /// <summary>
    /// A camera that moves further than this in one frame (m) has cut: its occlusion history is dropped and every meshlet
    /// draws in the early pass that frame (default 10, as <see cref="TemporalAntiAliasing.CutDistance"/>). A stale history
    /// never hides anything (the late pass draws what it missed); dropping it only saves the late pass's work.
    /// </summary>
    public float CutDistance { get; set; } = 10f;

    /// <summary>A camera that turns more than this in one frame (degrees) has cut (default 45, as <see cref="TemporalAntiAliasing.CutAngle"/>).</summary>
    public float CutAngle { get; set; } = 45f;

    /// <summary>
    /// Count culled meshlets on the CPU with the task shader's tests (frustum and cone) into <see cref="RenderStats"/>, for
    /// profiling: no readback, but it costs CPU time per meshlet. Default false.
    /// </summary>
    public bool CpuStatistics { get; set; }

    /// <summary>
    /// Count drawn and culled meshlets on the GPU (M23b B0: early and late draws, occlusion, frustum and cone culls) with
    /// atomic counters in the task stage, for profiling; read back only for the frame report (<c>YETI_DEBUG_FRAME_GRAPH=N</c>).
    /// Costs GPU time. Default false.
    /// </summary>
    public bool GpuStatistics { get; set; }

    /// <summary>
    /// The opposite A/B switch's environment variable (M23b B0): <c>YETI_DEBUG_MESHLETS=1</c> sets <see cref="Mode"/> to
    /// <see cref="MeshletRenderingMode.Auto"/> at startup, for measuring a game that leaves meshlets off.
    /// </summary>
    public const string EnableVariable = "YETI_DEBUG_MESHLETS";

    /// <summary>
    /// A test switch's environment variable (M23b B0): <c>YETI_DEBUG_MESHLET_FALLBACK=1</c> draws meshlets through the
    /// compute + <c>drawIndexedIndirectCount</c> fallback even on a GPU with mesh shaders (read once).
    /// </summary>
    public const string FallbackVariable = "YETI_DEBUG_MESHLET_FALLBACK";

    /// <summary>Whether <see cref="FallbackVariable"/> was set to 1 when the process first asked.</summary>
    internal static bool FallbackForced { get; set; } = Environment.GetEnvironmentVariable(FallbackVariable) == "1";

    /// <summary>The A/B switch's environment variable: <c>YETI_DEBUG_NO_MESHLETS=1</c> keeps every mesh on the classic path.</summary>
    public const string DisableVariable = "YETI_DEBUG_NO_MESHLETS";

    /// <summary>
    /// A profiling switch's environment variable: <c>YETI_DEBUG_MESHLET_STATS=1</c> turns <see cref="CpuStatistics"/> and
    /// <see cref="GpuStatistics"/> on (and <c>YETI_DEBUG_FRAME_GRAPH=N</c> then logs frame N's meshlet counters).
    /// </summary>
    public const string StatisticsVariable = "YETI_DEBUG_MESHLET_STATS";

    /// <summary>Whether meshlets are on for this process (<see cref="Mode"/>, and the A/B switch isn't set).</summary>
    internal bool Enabled => Mode != MeshletRenderingMode.Off && !SwitchedOff;

    /// <summary>Whether uploads make meshlet buffers and variants: <see cref="Enabled"/>, or <see cref="BuildWhileOff"/> without the A/B switch.</summary>
    internal bool Builds => (Mode != MeshletRenderingMode.Off || BuildWhileOff) && !SwitchedOff;

    /// <summary>Whether <see cref="DisableVariable"/> was set to 1 when the process first asked (read once: draws check it).</summary>
    internal static bool SwitchedOff { get; } = Environment.GetEnvironmentVariable(DisableVariable) == "1";
}

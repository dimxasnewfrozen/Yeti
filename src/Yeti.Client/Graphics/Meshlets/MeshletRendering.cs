namespace Yeti.Graphics;

/// <summary>When the 3D renderer draws static meshes as GPU-culled meshlets (<see cref="MeshletRendering.Mode"/>).</summary>
public enum MeshletRenderingMode
{
    /// <summary>Never: every mesh draws through the classic vertex path. The default until meshlets are tuned (Hi-Z culling).</summary>
    Off,

    /// <summary>
    /// On the native Vulkan backend's full tier when the GPU has mesh shaders (D-077): static, opaque meshes of at least
    /// <see cref="MeshletRendering.MinTriangles"/> triangles drawn with the built-in lit and shadow shaders are culled per
    /// meshlet on the GPU. Elsewhere (SDL3, raylib, GPUs without mesh shaders) quietly the classic path. Opt-in: set it
    /// before meshes upload.
    /// </summary>
    Auto,
}

/// <summary>
/// GPU-driven meshlet rendering (M23 A7, D-077; docs/design/native-vulkan.md, step A7), a resource the client plugin adds
/// (insert your own before <c>ClientPlugin</c> to change the defaults before any mesh loads). Meshes are cut into meshlets
/// of up to 64 vertices and 124 triangles, each with a bounding sphere and a normal cone: at import by meshoptimizer
/// (<c>Yeti.Import</c>'s meshlet processor, stored in the model file), or at load by a simpler builder for meshes without
/// that stream. A task shader culls them against the view frustum and, where back faces are culled, by their normal cone;
/// a mesh shader draws the rest with the lit (or shadow) fragment shader the classic path uses, so the pixels are the same.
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
    /// Count culled meshlets on the CPU with the task shader's tests (frustum and cone) into <see cref="RenderStats"/>, for
    /// profiling: no readback, but it costs CPU time per meshlet. Default false.
    /// </summary>
    public bool CpuStatistics { get; set; }

    /// <summary>The A/B switch's environment variable: <c>YETI_DEBUG_NO_MESHLETS=1</c> keeps every mesh on the classic path.</summary>
    public const string DisableVariable = "YETI_DEBUG_NO_MESHLETS";

    /// <summary>
    /// A profiling switch's environment variable: <c>YETI_DEBUG_MESHLET_STATS=1</c> turns <see cref="CpuStatistics"/> on
    /// (and <c>YETI_DEBUG_FRAME_GRAPH=N</c> then logs frame N's meshlet counters).
    /// </summary>
    public const string StatisticsVariable = "YETI_DEBUG_MESHLET_STATS";

    /// <summary>Whether meshlets are on for this process (<see cref="Mode"/>, and the A/B switch isn't set).</summary>
    internal bool Enabled => Mode != MeshletRenderingMode.Off && !SwitchedOff;

    /// <summary>Whether <see cref="DisableVariable"/> was set to 1 when the process first asked (read once: draws check it).</summary>
    internal static bool SwitchedOff { get; } = Environment.GetEnvironmentVariable(DisableVariable) == "1";
}

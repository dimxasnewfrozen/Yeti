namespace Yeti.Backend;

/// <summary>
/// The tier a device implements contract v2 at (D-077; docs/design/native-vulkan.md D1, D3, D4).
/// </summary>
internal enum GpuTier
{
    /// <summary>
    /// v2 on a v1 device through the generic portable adapter (<see cref="PortableGpuDevice"/>): SDL3 (SDL_gpu) and
    /// raylib/GL 3.3. No barriers to record (the v1 device orders its own work), GL's framebuffer layout, standard depth,
    /// compute passes split per dependent dispatch for SDL_gpu, no blits, timestamps only where the v1 device has them.
    /// </summary>
    Portable,

    /// <summary>
    /// The native Vulkan device: direct recording with barriers derived by the render graph, Vulkan-native conventions
    /// (Y-down, top row first, reverse-Z), GPU timestamps around every graph pass, blits.
    /// </summary>
    Full,
}

/// <summary>What a v2 device can do beyond its tier's guarantees (design D4's <c>GpuCaps2</c> table).</summary>
[Flags]
internal enum GpuFeatures2
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>Compute passes (v1 <see cref="GpuCaps.Compute"/>): GL 3.3 has none.</summary>
    Compute = 1 << 0,

    /// <summary>Storage buffers (v1 <see cref="GpuCaps.StorageBuffers"/>).</summary>
    StorageBuffers = 1 << 1,

    /// <summary>Indirect draws and dispatches (v1 <see cref="GpuCaps.IndirectDraws"/>).</summary>
    IndirectDraws = 1 << 2,

    /// <summary>3D textures (v1 <see cref="GpuCaps.Textures3D"/>).</summary>
    Textures3D = 1 << 3,

    /// <summary>GPU timestamps: the graph brackets every pass (D9).</summary>
    Timestamps = 1 << 4,

    /// <summary><see cref="ICommandEncoder.BlitTexture"/>: scaled, flipped copies between textures (full tier).</summary>
    Blit = 1 << 5,

    /// <summary>A texture may be sampled while it is the read-only depth attachment of the same pass (full tier; SDL_gpu forbids it).</summary>
    DepthReadOnlySampling = 1 << 6,

    /// <summary>The global bindless heap (descriptor indexing, design D4; filled from step A5). Baseline on the full tier.</summary>
    Bindless = 1 << 7,

    /// <summary>Buffer device addresses (baseline on the full tier).</summary>
    DeviceAddress = 1 << 8,

    /// <summary>Draw counts read from a buffer (<c>drawIndirectCount</c>; baseline on the full tier).</summary>
    DrawIndirectCount = 1 << 9,

    /// <summary>Task and mesh shaders (<c>VK_EXT_mesh_shader</c>; optional).</summary>
    MeshShaders = 1 << 10,

    /// <summary>Acceleration structures and ray queries (optional).</summary>
    RayQuery = 1 << 11,

    /// <summary>Ray tracing pipelines (optional).</summary>
    RayTracingPipeline = 1 << 12,

    /// <summary>Variable-rate shading with an attachment (optional; lavapipe has none).</summary>
    VariableRateShading = 1 << 13,
}

/// <summary>
/// What a contract v2 device can do (design D4, Capabilities): its tier, its feature flags and its real limits.
/// </summary>
/// <param name="Tier">The tier.</param>
/// <param name="Features">The feature flags.</param>
/// <param name="MaxTextureSize">The largest texture edge.</param>
/// <param name="MaxMsaa">The largest render-target sample count.</param>
/// <param name="TimestampsPerFrame">
/// Timestamp queries a frame may hold (two per timed graph pass); 0 without <see cref="GpuFeatures2.Timestamps"/>. The
/// native device's is <see cref="DeviceOptions.TimestampsPerFrame"/>.
/// </param>
/// <param name="FramesInFlight">How many frames the GPU may lag behind the CPU.</param>
/// <param name="MaxPushConstantBytes">The push constants every pipeline layout has (<see cref="PushConstants.Bytes"/> on the full tier; 0 on the portable one, where they become members of the v1 uniform block from A5).</param>
internal readonly record struct GpuCaps2(
    GpuTier Tier, GpuFeatures2 Features, int MaxTextureSize, int MaxMsaa, int TimestampsPerFrame, int FramesInFlight, int MaxPushConstantBytes)
{
    /// <summary>Whether every flag in <paramref name="features"/> is set.</summary>
    public bool Has(GpuFeatures2 features) => (Features & features) == features;

    /// <summary>Whether the device is the native full tier.</summary>
    public bool IsFull => Tier == GpuTier.Full;

    /// <summary>
    /// The portable tier on a v1 device with <paramref name="caps"/>: its compute, storage, indirect and 3D flags carry
    /// over, timestamps where the v1 device has them (GL; not SDL3), and nothing of the full tier.
    /// </summary>
    public static GpuCaps2 Portable(in GpuCaps caps)
    {
        var features = GpuFeatures2.None;
        if (caps.Compute) features |= GpuFeatures2.Compute;
        if (caps.StorageBuffers) features |= GpuFeatures2.StorageBuffers;
        if (caps.IndirectDraws) features |= GpuFeatures2.IndirectDraws;
        if (caps.Textures3D) features |= GpuFeatures2.Textures3D;
        if (caps.TimestampQueries) features |= GpuFeatures2.Timestamps;
        return new GpuCaps2(GpuTier.Portable, features, caps.MaxTextureSize, caps.MaxMsaa,
            caps.TimestampQueries ? DeviceOptions.DefaultTimestampsPerFrame : 0, Math.Max(1, caps.FramesInFlight), 0);
    }
}

/// <summary>
/// The push constants of contract v2's one pipeline layout (design D4, Binding model): the guaranteed minimum,
/// carrying the per-draw words (a draw index or address, a material index, pass parameters). Filled from step A5.
/// </summary>
internal static class PushConstants
{
    /// <summary>Bytes of push constants every v2 pipeline has: 128, Vulkan's guaranteed <c>maxPushConstantsSize</c>.</summary>
    public const int Bytes = 128;
}

/// <summary>
/// A texture's or buffer's 32-bit index in the global bindless heap (design D4, Binding model): materials and per-draw
/// records hold these instead of texture units. The heap and its free list come with step A5; until then no resource has
/// one (<see cref="None"/>).
/// </summary>
/// <param name="Value">The heap slot.</param>
internal readonly record struct HeapIndex(uint Value)
{
    /// <summary>No heap slot.</summary>
    public static HeapIndex None => new(uint.MaxValue);

    /// <summary>Whether this names a heap slot.</summary>
    public bool IsValid => Value != uint.MaxValue;
}

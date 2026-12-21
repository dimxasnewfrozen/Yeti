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

    /// <summary>The global bindless heap (descriptor indexing, design D4, step A5): one draw may index any heap texture. Baseline on the full tier.</summary>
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

    /// <summary>
    /// Variable-rate shading (optional; lavapipe has none; M23b B4): a render pass may attach a shading-rate image
    /// (<see cref="RenderPassDesc.ShadingRate"/>, <see cref="GraphPassBuilder.ShadingRate"/>) and draws may set their own rate
    /// (<see cref="ICommandEncoder.SetShadingRate"/>). <see cref="GpuCaps2.ShadingRateTexelSize"/> and
    /// <see cref="GpuCaps2.ShadingRates"/> say how.
    /// </summary>
    VariableRateShading = 1 << 13,

    /// <summary>
    /// Indirect draw arguments may start past instance 0 (<c>drawIndirectFirstInstance</c>; M23b B5a: GPU foliage draws its
    /// slots from one instance buffer). SDL_gpu's indirect draws start at 0.
    /// </summary>
    IndirectFirstInstance = 1 << 14,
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
/// <param name="MaxPushConstantBytes">
/// The push constants v2 programs have: <see cref="PushConstants.Bytes"/> on both tiers (the portable tier writes them
/// into the v1 uniform block, step A5).
/// </param>
/// <param name="HeapTextures">
/// How many heap textures a v2 program can reach: the whole heap on the full tier (one draw may index any of them), the
/// units one draw binds on the portable tier (<see cref="ShaderInterface2.PortableTextures"/>).
/// </param>
/// <param name="ShadingRateTexelSize">
/// M23b B4: the pixels on a side of the tile one shading-rate image texel covers (a power of two the device supports, 16
/// where it can; 0 without <see cref="GpuFeatures2.VariableRateShading"/>).
/// </param>
/// <param name="ShadingRates">The fragment sizes the device supports on single-sampled targets (None without VRS).</param>
/// <param name="ShadingRateMinMax">
/// Whether a draw's rate and the image's combine with <see cref="ShadingRateCombiner.Min"/>/<see cref="ShadingRateCombiner.Max"/>
/// (<c>fragmentShadingRateNonTrivialCombinerOps</c>); without it they become <see cref="ShadingRateCombiner.Replace"/>.
/// </param>
internal readonly record struct GpuCaps2(
    GpuTier Tier, GpuFeatures2 Features, int MaxTextureSize, int MaxMsaa, int TimestampsPerFrame, int FramesInFlight, int MaxPushConstantBytes,
    int HeapTextures = 0, int ShadingRateTexelSize = 0, ShadingRateSet ShadingRates = ShadingRateSet.None, bool ShadingRateMinMax = false)
{
    /// <summary>Whether every flag in <paramref name="features"/> is set.</summary>
    public bool Has(GpuFeatures2 features) => (Features & features) == features;

    /// <summary>Whether the device is the native full tier.</summary>
    public bool IsFull => Tier == GpuTier.Full;

    /// <summary>
    /// Timestamp marks the portable tier leaves to the renderer's own (the profiler's six), out of the v1 device's
    /// <see cref="GpuCaps.TimestampCapacity"/>: GL holds 64 a frame and drops the rest.
    /// </summary>
    public const int ReservedTimestamps = 8;

    /// <summary>
    /// The portable tier on a v1 device with <paramref name="caps"/>: its compute, storage, indirect and 3D flags carry
    /// over, timestamps where the v1 device has them (GL; not SDL3) up to its real capacity less
    /// <see cref="ReservedTimestamps"/>, and nothing of the full tier.
    /// </summary>
    public static GpuCaps2 Portable(in GpuCaps caps)
    {
        var features = GpuFeatures2.None;
        if (caps.Compute) features |= GpuFeatures2.Compute;
        if (caps.StorageBuffers) features |= GpuFeatures2.StorageBuffers;
        if (caps.IndirectDraws) features |= GpuFeatures2.IndirectDraws;
        if (caps.Textures3D) features |= GpuFeatures2.Textures3D;
        var timestamps = Math.Max(0, caps.TimestampCapacity - ReservedTimestamps);
        if (timestamps >= 2) features |= GpuFeatures2.Timestamps;
        else timestamps = 0;
        return new GpuCaps2(GpuTier.Portable, features, caps.MaxTextureSize, caps.MaxMsaa,
            timestamps, Math.Max(1, caps.FramesInFlight), PushConstants.Bytes, ShaderInterface2.PortableTextures);
    }
}

/// <summary>
/// The push constants of contract v2's one pipeline layout (design D4, Binding model): the guaranteed minimum,
/// carrying the per-draw words (a draw index or address, a material index, pass parameters): <see cref="ICommandEncoder.PushConstants"/>.
/// </summary>
internal static class PushConstants
{
    /// <summary>Bytes of push constants every v2 pipeline has: 128, Vulkan's guaranteed <c>maxPushConstantsSize</c>.</summary>
    public const int Bytes = 128;
}

/// <summary>
/// A texture's or buffer's 32-bit index in the global bindless heap (design D4, Binding model): materials and per-draw
/// records hold these instead of texture units. The device gives them out (<see cref="IGpuDevice2.HeapIndexOf(GpuTexture)"/>,
/// step A5); slot 0 of each heap array is a placeholder (white, a nearest sampler, a zeroed buffer).
/// </summary>
/// <param name="Value">The heap slot.</param>
internal readonly record struct HeapIndex(uint Value)
{
    /// <summary>No heap slot.</summary>
    public static HeapIndex None => new(uint.MaxValue);

    /// <summary>Whether this names a heap slot.</summary>
    public bool IsValid => Value != uint.MaxValue;
}

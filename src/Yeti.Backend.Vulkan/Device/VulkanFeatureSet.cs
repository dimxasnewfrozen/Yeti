namespace Yeti.Backend.Vulkan;

/// <summary>What kind of GPU a physical device is (<c>VkPhysicalDeviceType</c>), in the order the device pick prefers.</summary>
internal enum GpuKind
{
    /// <summary>Anything else (<c>VK_PHYSICAL_DEVICE_TYPE_OTHER</c>).</summary>
    Other,

    /// <summary>A software rasterizer such as lavapipe.</summary>
    Cpu,

    /// <summary>A GPU in a virtual machine.</summary>
    Virtual,

    /// <summary>A GPU that shares the CPU's memory (an iGPU).</summary>
    Integrated,

    /// <summary>A GPU with its own memory: preferred (design D7).</summary>
    Discrete,
}

/// <summary>
/// Everything the native backend needs to know about one physical device, read once at start-up (design D4, D7): the
/// identity, the Vulkan version, the baseline features, the optional ones and the limits the caps report. Plain data,
/// so the baseline decision (<see cref="VulkanBaseline"/>), the caps (<see cref="VulkanCaps"/>) and the device pick
/// (<see cref="DevicePicker"/>) are pure functions the tests feed by hand.
/// </summary>
internal sealed record VulkanFeatureSet
{
    /// <summary>The device's name (<c>deviceName</c>).</summary>
    public string Name { get; init; } = "";

    /// <summary>The device type.</summary>
    public GpuKind Kind { get; init; }

    /// <summary>The Vulkan version the device supports, packed as <c>VK_MAKE_API_VERSION</c>.</summary>
    public uint ApiVersion { get; init; }

    /// <summary>The driver's name and version (<c>driverName driverInfo</c>), for logs.</summary>
    public string Driver { get; init; } = "";

    /// <summary>The PCI vendor id.</summary>
    public uint VendorId { get; init; }

    /// <summary>The largest device-local memory heap, in bytes.</summary>
    public ulong DeviceLocalBytes { get; init; }

    /// <summary>The queue family with graphics and compute (and present, when there is a surface); -1 when there is none.</summary>
    public int GraphicsQueueFamily { get; init; } = -1;

    /// <summary>Whether that family can present to the window's surface (always true without a surface).</summary>
    public bool CanPresent { get; init; } = true;

    /// <summary>Whether <c>VK_KHR_swapchain</c> is available.</summary>
    public bool Swapchain { get; init; }

    // ---- Vulkan 1.2: descriptor indexing (bindless, design D4)

    /// <summary><c>descriptorIndexing</c>: the umbrella feature the device enables (Vulkan 1.2's features struct).</summary>
    public bool DescriptorIndexing { get; init; }

    /// <summary><c>runtimeDescriptorArray</c>.</summary>
    public bool RuntimeDescriptorArray { get; init; }

    /// <summary><c>descriptorBindingPartiallyBound</c>.</summary>
    public bool PartiallyBound { get; init; }

    /// <summary><c>descriptorBindingSampledImageUpdateAfterBind</c>.</summary>
    public bool SampledImageUpdateAfterBind { get; init; }

    /// <summary><c>descriptorBindingStorageImageUpdateAfterBind</c>.</summary>
    public bool StorageImageUpdateAfterBind { get; init; }

    /// <summary><c>descriptorBindingStorageBufferUpdateAfterBind</c>.</summary>
    public bool StorageBufferUpdateAfterBind { get; init; }

    /// <summary><c>shaderSampledImageArrayNonUniformIndexing</c>.</summary>
    public bool SampledImageNonUniformIndexing { get; init; }

    /// <summary><c>descriptorBindingVariableDescriptorCount</c> (optional; enabled when present).</summary>
    public bool VariableDescriptorCount { get; init; }

    /// <summary><c>shaderStorageBufferArrayNonUniformIndexing</c> (M23 A5: the heap's buffers).</summary>
    public bool StorageBufferNonUniformIndexing { get; init; }

    /// <summary><c>shaderStorageImageArrayNonUniformIndexing</c> (M23 A5: the heap's storage images).</summary>
    public bool StorageImageNonUniformIndexing { get; init; }

    /// <summary><c>descriptorBindingUpdateUnusedWhilePending</c> (M23 A5: heap slots are written while earlier frames are in flight).</summary>
    public bool UpdateUnusedWhilePending { get; init; }

    // ---- Vulkan 1.2: the rest of the baseline

    /// <summary><c>bufferDeviceAddress</c>.</summary>
    public bool BufferDeviceAddress { get; init; }

    /// <summary><c>drawIndirectCount</c>.</summary>
    public bool DrawIndirectCount { get; init; }

    /// <summary><c>drawIndirectFirstInstance</c> (core, optional; M23b B5a: indirect arguments may start past instance 0).</summary>
    public bool DrawIndirectFirstInstance { get; init; }

    /// <summary><c>timelineSemaphore</c>.</summary>
    public bool TimelineSemaphore { get; init; }

    /// <summary><c>scalarBlockLayout</c> (optional; enabled when present).</summary>
    public bool ScalarBlockLayout { get; init; }

    /// <summary>
    /// <c>uniformBufferStandardLayout</c> (baseline since M23b B0a; required by Vulkan 1.3): std430 uniform blocks, the
    /// layout of the draw records the vertex and fragment stages read as uniforms.
    /// </summary>
    public bool UniformBufferStandardLayout { get; init; }

    // ---- Vulkan 1.3

    /// <summary><c>dynamicRendering</c>.</summary>
    public bool DynamicRendering { get; init; }

    /// <summary><c>synchronization2</c>.</summary>
    public bool Synchronization2 { get; init; }

    /// <summary><c>maintenance4</c>.</summary>
    public bool Maintenance4 { get; init; }

    // ---- Optional extensions (caps flags)

    /// <summary><c>VK_EXT_mesh_shader</c> with task and mesh shaders.</summary>
    public bool MeshShader { get; init; }

    /// <summary><c>VK_KHR_acceleration_structure</c> (with <c>VK_KHR_deferred_host_operations</c>).</summary>
    public bool AccelerationStructure { get; init; }

    /// <summary><c>VK_KHR_ray_query</c>.</summary>
    public bool RayQuery { get; init; }

    /// <summary><c>VK_KHR_ray_tracing_pipeline</c>.</summary>
    public bool RayTracingPipeline { get; init; }

    /// <summary>
    /// <c>VK_KHR_fragment_shading_rate</c> with pipeline and attachment rates, and R8_UINT images usable as shading-rate
    /// attachments and storage (M23b B4).
    /// </summary>
    public bool FragmentShadingRate { get; init; }

    /// <summary><c>VK_EXT_memory_budget</c>.</summary>
    public bool MemoryBudget { get; init; }

    // ---- Limits

    /// <summary><c>timestampComputeAndGraphics</c>.</summary>
    public bool TimestampComputeAndGraphics { get; init; }

    /// <summary>The graphics family's <c>timestampValidBits</c> (0: no timestamps on that queue).</summary>
    public uint TimestampValidBits { get; init; }

    /// <summary><c>timestampPeriod</c>: nanoseconds per timestamp tick.</summary>
    public float TimestampPeriod { get; init; }

    /// <summary><c>maxImageDimension2D</c>.</summary>
    public uint MaxImageDimension2D { get; init; }

    /// <summary><c>framebufferColorSampleCounts</c> (a <c>VkSampleCountFlags</c> mask).</summary>
    public uint ColorSampleCounts { get; init; }

    /// <summary><c>framebufferDepthSampleCounts</c> (a <c>VkSampleCountFlags</c> mask).</summary>
    public uint DepthSampleCounts { get; init; }

    /// <summary><c>maxPushConstantsSize</c> (the guaranteed minimum is 128 bytes).</summary>
    public uint MaxPushConstantsSize { get; init; }

    /// <summary>The bindless heap's texture limit: <c>maxDescriptorSetUpdateAfterBindSampledImages</c> and its per-stage limit, the smaller.</summary>
    public uint MaxBindlessSampledImages { get; init; }

    /// <summary>The heap's storage image limit (the set and per-stage update-after-bind limits, the smaller; M23 A5).</summary>
    public uint MaxBindlessStorageImages { get; init; }

    /// <summary>The heap's storage buffer limit (the set and per-stage update-after-bind limits, the smaller; M23 A5).</summary>
    public uint MaxBindlessStorageBuffers { get; init; }

    /// <summary>The heap's sampler limit (the set and per-stage update-after-bind limits, the smaller; M23 A5).</summary>
    public uint MaxBindlessSamplers { get; init; }

    /// <summary><c>maxPerStageUpdateAfterBindResources</c>: every heap descriptor one stage can reach, all kinds together (M23 A5).</summary>
    public uint MaxBindlessResources { get; init; }

    /// <summary><c>maxMeshOutputVertices</c> (0 without mesh shaders).</summary>
    public uint MaxMeshOutputVertices { get; init; }

    /// <summary><c>maxMeshOutputPrimitives</c> (0 without mesh shaders).</summary>
    public uint MaxMeshOutputPrimitives { get; init; }

    /// <summary><c>shaderGroupHandleSize</c> (0 without RT pipelines).</summary>
    public uint RayTracingHandleSize { get; init; }

    /// <summary>The largest shading-rate attachment texel edge (0 without VRS).</summary>
    public uint ShadingRateTexelSize { get; init; }

    /// <summary>The smallest shading-rate attachment texel edge (0 without VRS, or unknown: then the largest is used).</summary>
    public uint ShadingRateTexelMinimum { get; init; }

    /// <summary><c>fragmentShadingRateNonTrivialCombinerOps</c>: MIN and MAX combiners (M23b B4).</summary>
    public bool ShadingRateCombinerMinMax { get; init; }

    /// <summary>The fragment sizes supported at one sample, as a mask (bit <c>log2(w) &lt;&lt; 2 | log2(h)</c>; M23b B4).</summary>
    public uint ShadingRates { get; init; }

    /// <summary>The API version's major and minor numbers.</summary>
    public (int Major, int Minor) Version => ((int)((ApiVersion >> 22) & 0x7F), (int)((ApiVersion >> 12) & 0x3FF));

    /// <summary>The API version as text, such as <c>1.3.280</c>.</summary>
    public string VersionText => $"{Version.Major}.{Version.Minor}.{ApiVersion & 0xFFF}";

    /// <summary>Packs a Vulkan version the way <c>VK_MAKE_API_VERSION(0, major, minor, patch)</c> does.</summary>
    public static uint MakeVersion(int major, int minor, int patch = 0) => ((uint)major << 22) | ((uint)minor << 12) | (uint)patch;
}

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vma;

namespace Yeti.Backend.Vulkan;

/// <summary>How the native device is made.</summary>
internal sealed record VulkanDeviceOptions
{
    /// <summary>The window to present to, or null for a device without one (tests, off-screen work).</summary>
    public IVulkanWindow? Window { get; init; }

    /// <summary>Debug builds: the validation layer and the debug messenger, when installed.</summary>
    public bool Debug { get; init; }

    /// <summary>Synchronization validation too (with <see cref="Debug"/> and the layer).</summary>
    public bool SyncValidation { get; init; }

    /// <summary>The app's name, for the driver.</summary>
    public string AppName { get; init; } = "Yeti";

    /// <summary>The GPU to prefer (<see cref="DevicePicker.Variable"/>): an index or part of a name; null for the automatic pick.</summary>
    public string? PreferredGpu { get; init; }

    /// <summary>Where the device logs (validation messages, the pick, fallbacks).</summary>
    public ILogger Log { get; init; } = NullLogger.Instance;

    /// <summary>Timestamp queries per frame (<see cref="VulkanDevice.WriteTimestamp"/>); more are dropped with one warning.</summary>
    public int TimestampsPerFrame { get; init; } = DeviceOptions.DefaultTimestampsPerFrame;

    /// <summary>
    /// The file the persistent <c>VkPipelineCache</c> is loaded from at creation and saved to at disposal (design D4,
    /// Pipelines), or null for an in-memory cache only. A file written by another GPU or driver is ignored.
    /// </summary>
    public string? PipelineCacheFile { get; init; }

    /// <summary>
    /// Tests only: called right after <c>vkCreateDevice</c>, to inject a failure there (the surface must still be
    /// destroyed before the instance, so the SDL3 fallback can claim the window).
    /// </summary>
    internal Action<VulkanDevice>? AfterLogicalDevice { get; init; }

    /// <summary>Options from the process environment: <c>YETI_GPU</c> and <c>YETI_VK_SYNC_VALIDATION</c>.</summary>
    public static VulkanDeviceOptions FromEnvironment(IVulkanWindow? window, bool debug, string? appName, ILogger log) => new()
    {
        Window = window,
        Debug = debug,
        SyncValidation = Environment.GetEnvironmentVariable(VulkanInstance.SyncValidationVariable) == "1",
        AppName = string.IsNullOrEmpty(appName) ? "Yeti" : appName,
        PreferredGpu = Environment.GetEnvironmentVariable(DevicePicker.Variable),
        Log = log,
    };
}

/// <summary>One frame being recorded on the native device.</summary>
/// <param name="Commands">The frame's primary command buffer (recording).</param>
/// <param name="Slot">The frame slot (0 or 1).</param>
/// <param name="Number">The frame's number.</param>
/// <param name="ImageIndex">The acquired swapchain image's index, or -1 without a window.</param>
/// <param name="Image">The swapchain image (null without a window).</param>
/// <param name="View">Its colour view.</param>
/// <param name="Extent">Its size.</param>
/// <param name="Format">Its format.</param>
/// <param name="Pre">
/// The frame's "pre" command buffer (recording), submitted before <paramref name="Commands"/> in the same submit: in-frame
/// uploads go there (design D4, Command encoding), legal under D-073's write-once rule.
/// </param>
internal readonly record struct VulkanFrame(VkCommandBuffer Commands, int Slot, long Number, int ImageIndex, VkImage Image, VkImageView View,
    VkExtent2D Extent, VkFormat Format, VkCommandBuffer Pre = default)
{
    /// <summary>Whether the frame has a swapchain image to present.</summary>
    public bool HasImage => ImageIndex >= 0;
}

/// <summary>Where a buffer's memory lives.</summary>
internal enum BufferMemory
{
    /// <summary>GPU memory, written by uploads and the GPU.</summary>
    DeviceLocal,

    /// <summary>Mapped memory the CPU writes in order and the GPU reads (uploads, per-frame rings).</summary>
    Upload,

    /// <summary>Mapped memory the GPU writes and the CPU reads (readback).</summary>
    Readback,
}

/// <summary>A buffer with its VMA allocation.</summary>
/// <param name="Handle">The buffer.</param>
/// <param name="Allocation">Its memory.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="Mapped">The CPU address of mapped memory (<see cref="BufferMemory.Upload"/>, <see cref="BufferMemory.Readback"/>), else 0.</param>
/// <param name="Address">Its GPU address when made with <c>ShaderDeviceAddress</c>, else 0.</param>
internal readonly record struct VulkanBuffer(VkBuffer Handle, VmaAllocation Allocation, ulong Size, nint Mapped, ulong Address);

/// <summary>A 2D image with its VMA allocation and a view of the whole image.</summary>
/// <param name="Handle">The image.</param>
/// <param name="Allocation">Its memory.</param>
/// <param name="View">A view of every mip and layer.</param>
/// <param name="Format">Its format.</param>
/// <param name="Width">Its width.</param>
/// <param name="Height">Its height.</param>
internal readonly record struct VulkanImage(VkImage Handle, VmaAllocation Allocation, VkImageView View, VkFormat Format, uint Width, uint Height);

/// <summary>
/// The native Vulkan device core (M23 step A2; docs/design/native-vulkan.md D4, D7): instance and physical-device pick,
/// caps probe, logical device and graphics queue, VMA, the timeline semaphore with <see cref="FramePacing.FramesInFlight"/>
/// frames in flight, the swapchain on the SDL3 window, a command pool per frame, synchronization2 barriers and dynamic
/// rendering, GPU timestamps read the frame after they complete with no wait, and destruction deferred until the
/// timeline passes the objects' last use.
/// </summary>
/// <remarks>
/// Main thread only. <see cref="VulkanGpuDevice"/> (A3) implements <c>IGpuDevice</c> on top of this: frames
/// through <see cref="BeginFrame"/>/<see cref="EndFrame"/> (each with a "pre" command buffer for in-frame uploads, and
/// <see cref="SwapchainPresented"/> once the present graph has handed the swapchain image over), resources through <see cref="CreateBuffer"/> and the deferred
/// <c>Destroy</c> overloads, load-time batches through <see cref="SubmitBatch"/>, timestamps through
/// <see cref="WriteTimestamp"/> and <see cref="CompletedTimestamps"/>, idle cleanup through <see cref="CollectIdle"/>.
/// Nothing in a frame allocates managed memory (rule 7): create infos are stack structs, and Vortice calls through
/// function pointers.
/// </remarks>
internal sealed unsafe class VulkanDevice : IDisposable
{
    private enum ReleaseKind : byte { Buffer, Image, ImageView, QueryPool, Pipeline, PipelineLayout, ShaderModule, AccelerationStructure }

    private readonly record struct Release(ReleaseKind Kind, ulong Handle, nint Allocation);

    private struct FrameSlot
    {
        public VkCommandPool Pool;
        public VkCommandBuffer Commands;
        public VkCommandBuffer Pre;
        public VkSemaphore Acquire;
        public VkQueryPool Queries;
        public int QueryCount;
        public int[] QueryIds;
        public long Frame;
    }

    private readonly ILogger _log;
    private readonly FramePacing _pacing = new();
    private readonly DeferredQueue<Release> _deferred = new();
    private readonly FrameSlot[] _slots = new FrameSlot[FramePacing.FramesInFlight];
    private readonly GpuTimestamp[] _completed;
    private readonly int _timestampCapacity;
    private int _completedCount;
    private ulong _completedValue;
    private VkSemaphore _timeline;
    private VkCommandPool _oncePool;
    private VkCommandBuffer _onceCommands;
    private VulkanSwapchain? _swapchain;
    private VkSurfaceKHR _surface;
    private bool _inFrame;
    private VulkanFrame _frame;
    private VkImageLayout _imageLayout;
    private VkPipelineStageFlags2 _imageStage;
    private VkAccessFlags2 _imageAccess;
    private VkPipelineStageFlags2 _acquireStage;
    private string? _pipelineCacheFile;
    private bool _timestampOverflowWarned;
    private bool _disposed;
    private int _deviceLocalHeap;

    private VulkanDevice(VulkanInstance instance, VulkanDeviceOptions options)
    {
        Instance = instance;
        _log = options.Log;
        _timestampCapacity = Math.Max(2, options.TimestampsPerFrame);
        _completed = new GpuTimestamp[_timestampCapacity];
    }

    /// <summary>The instance.</summary>
    public VulkanInstance Instance { get; }

    /// <summary>The instance's function table.</summary>
    public VkInstanceApi InstanceApi => Instance.Api;

    /// <summary>The chosen GPU.</summary>
    public VkPhysicalDevice PhysicalDevice { get; private set; }

    /// <summary>The logical device.</summary>
    public VkDevice Handle { get; private set; }

    /// <summary>The device's function table.</summary>
    public VkDeviceApi Api { get; private set; } = null!;

    /// <summary>The graphics and compute queue (also presents).</summary>
    public VkQueue Queue { get; private set; }

    /// <summary>Its family.</summary>
    public uint QueueFamily { get; private set; }

    /// <summary>The memory allocator.</summary>
    public VmaAllocator Allocator { get; private set; }

    /// <summary>What the chosen GPU has (the caps probe's input).</summary>
    public VulkanFeatureSet Features { get; private set; } = new();

    /// <summary>The device's caps (design D4's <c>GpuCaps2</c>).</summary>
    public VulkanCaps Caps { get; private set; }

    /// <summary>Why the GPU was chosen.</summary>
    public string PickReason { get; private set; } = "";

    /// <summary>The GPU's name.</summary>
    public string Name => Features.Name;

    /// <summary>Whether <c>multiDrawIndirect</c> is on: indirect draws take a draw count (otherwise one call per draw).</summary>
    public bool MultiDrawIndirect { get; private set; }

    /// <summary>The device's limits (<c>VkPhysicalDeviceLimits</c>): uniform offset alignment, ranges.</summary>
    public VkPhysicalDeviceLimits Limits { get; private set; }

    /// <summary>
    /// The most anisotropy a sampler may use: <c>maxSamplerAnisotropy</c> when the device has (and so enabled) the
    /// <c>samplerAnisotropy</c> feature, else 1 (off).
    /// </summary>
    public float MaxSamplerAnisotropy { get; private set; } = 1;

    /// <summary>The persistent pipeline cache every pipeline is created through (design D4, Pipelines).</summary>
    public VkPipelineCache PipelineCache { get; private set; }

    /// <summary>The timeline value of the last submit (a frame or a batch); 0 before any.</summary>
    public ulong LastSubmitted => _pacing.LastSignalled;

    /// <summary>The GPU, its kind, the Vulkan version and the driver, for logs and crash reports.</summary>
    public string Description => $"{Features.Name} ({Features.Kind}, Vulkan {Features.VersionText}{(Features.Driver.Length > 0 ? ", " + Features.Driver : "")})";

    /// <summary>The swapchain, or null for a device without a window.</summary>
    public VulkanSwapchain? Swapchain => _swapchain;

    /// <summary>Frames submitted so far.</summary>
    public long Frame => _pacing.Frame;

    /// <summary>The timeline bookkeeping, for tests.</summary>
    internal FramePacing Pacing => _pacing;

    /// <summary>Whether a frame is being recorded.</summary>
    public bool InFrame => _inFrame;

    /// <summary>Timestamp queries one frame may record (<see cref="VulkanDeviceOptions.TimestampsPerFrame"/>).</summary>
    public int TimestampsPerFrame => _timestampCapacity;

    /// <summary>Tests: whether <see cref="Dispose"/> destroyed a surface no swapchain had taken.</summary>
    internal bool SurfaceDestroyed { get; private set; }

    /// <summary>Whether the window's surface was created (until disposal).</summary>
    internal bool HasSurface => _surface.IsNotNull;

    /// <summary>Destroyed objects not released yet.</summary>
    public int PendingReleases => _deferred.Count;

    /// <summary>The result of the last present (<c>VK_SUCCESS</c>, <c>VK_SUBOPTIMAL_KHR</c>, or out of date).</summary>
    public VkResult LastPresent { get; private set; }

    /// <summary>
    /// The timestamps of the frame that completed most recently in the slot just reused (design D4, Queries: read the
    /// frame after the timeline passes it, with no wait). Each carries that frame's number and the caller's query id.
    /// </summary>
    public ReadOnlySpan<GpuTimestamp> CompletedTimestamps => _completed.AsSpan(0, _completedCount);

    /// <summary>Creates the device, on <see cref="VulkanDeviceOptions.Window"/> when there is one.</summary>
    /// <exception cref="VulkanUnsupportedException">No loader, a loader below 1.3, or no GPU that meets the baseline (with every GPU's reason).</exception>
    /// <exception cref="InvalidOperationException">The driver refused a call that should work.</exception>
    public static VulkanDevice Create(VulkanDeviceOptions options)
    {
        var window = options.Window;
        var surfaceExtensions = window?.InstanceExtensions() ?? [];
        if (window != null && surfaceExtensions.Length == 0) throw new VulkanUnsupportedException("SDL reports no Vulkan surface extensions for the window");
        VulkanInstance instance;
        try
        {
            instance = VulkanInstance.Create(options.AppName, surfaceExtensions, options.Debug, options.SyncValidation, options.Log);
        }
        finally
        {
            // The default backend's probe kept its instance so the drivers weren't unloaded and loaded again; now this one
            // holds them (or creating it failed, and nothing native follows).
            VulkanSupport.ReleaseProbeInstance();
        }
        var device = new VulkanDevice(instance, options);
        try
        {
            device.Initialize(options);
            return device;
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    private void Initialize(VulkanDeviceOptions options)
    {
        if (options.Window != null) _surface = new VkSurfaceKHR(options.Window.CreateSurface(Instance.Handle.Handle));

        var physical = VulkanProbe.Enumerate(Instance);
        var probed = new VulkanFeatureSet[physical.Length];
        for (var i = 0; i < physical.Length; i++) probed[i] = VulkanProbe.Read(Instance, physical[i], _surface);
        var choice = DevicePicker.Pick(probed, options.Window != null, options.PreferredGpu);
        if (choice.Index < 0) throw new VulkanUnsupportedException("no GPU meets the native baseline: " + choice.Reason);
        PhysicalDevice = physical[choice.Index];
        Features = probed[choice.Index];
        Caps = VulkanCaps.From(Features);
        PickReason = choice.Reason;
        QueueFamily = (uint)Features.GraphicsQueueFamily;

        CreateLogicalDevice(options.Window != null);
        options.AfterLogicalDevice?.Invoke(this);
        CreateAllocator();
        CreateSync();
        CreatePipelineCache(options.PipelineCacheFile);
        if (options.Window != null) _swapchain = new VulkanSwapchain(this, options.Window, _surface);
        _log.LogInformation("Native Vulkan device: {Device}, chosen as {Reason}; caps {Caps}; validation {Validation}.",
            Description, PickReason, Caps.FlagsText(), Instance.Validation ? Instance.SyncValidation ? "on with synchronization" : "on" : "off");
    }

    private void CreateLogicalDevice(bool present)
    {
        var f = Features;
        var extensions = Extensions(f, present);
        using var names = new Utf8Strings(extensions);

        // The core and 1.1 features worth having where supported (what SDL_gpu enables, which the engine's shaders were written against).
        var supported11 = new VkPhysicalDeviceVulkan11Features();
        var supported = new VkPhysicalDeviceFeatures2 { pNext = &supported11 };
        InstanceApi.vkGetPhysicalDeviceFeatures2(PhysicalDevice, &supported);
        ref readonly var core = ref supported.features;
        var features = new VkPhysicalDeviceFeatures2();
        features.features.imageCubeArray = core.imageCubeArray;
        features.features.independentBlend = core.independentBlend;
        features.features.multiDrawIndirect = core.multiDrawIndirect;
        MultiDrawIndirect = core.multiDrawIndirect;
        VkPhysicalDeviceProperties properties;
        InstanceApi.vkGetPhysicalDeviceProperties(PhysicalDevice, &properties);
        Limits = properties.limits;
        features.features.drawIndirectFirstInstance = core.drawIndirectFirstInstance;
        features.features.depthClamp = core.depthClamp;
        features.features.fillModeNonSolid = core.fillModeNonSolid;
        features.features.samplerAnisotropy = core.samplerAnisotropy;
        MaxSamplerAnisotropy = core.samplerAnisotropy ? Math.Max(1f, Limits.maxSamplerAnisotropy) : 1f;
        features.features.textureCompressionBC = core.textureCompressionBC;
        features.features.vertexPipelineStoresAndAtomics = core.vertexPipelineStoresAndAtomics;
        features.features.fragmentStoresAndAtomics = core.fragmentStoresAndAtomics;
        features.features.shaderStorageImageReadWithoutFormat = core.shaderStorageImageReadWithoutFormat;
        features.features.shaderStorageImageWriteWithoutFormat = core.shaderStorageImageWriteWithoutFormat;
        features.features.shaderClipDistance = core.shaderClipDistance;
        features.features.shaderInt64 = core.shaderInt64;

        var f11 = new VkPhysicalDeviceVulkan11Features { shaderDrawParameters = supported11.shaderDrawParameters };
        var f12 = new VkPhysicalDeviceVulkan12Features
        {
            descriptorIndexing = true, // probed: part of the baseline (VulkanCaps.HasBindless)
            runtimeDescriptorArray = true,
            descriptorBindingPartiallyBound = true,
            descriptorBindingSampledImageUpdateAfterBind = true,
            descriptorBindingStorageImageUpdateAfterBind = true,
            descriptorBindingStorageBufferUpdateAfterBind = true,
            shaderSampledImageArrayNonUniformIndexing = true,
            // M23 A5: the bindless heap's buffers and storage images, written while earlier frames are in flight.
            shaderStorageBufferArrayNonUniformIndexing = true,
            shaderStorageImageArrayNonUniformIndexing = true,
            descriptorBindingUpdateUnusedWhilePending = true,
            descriptorBindingVariableDescriptorCount = f.VariableDescriptorCount,
            bufferDeviceAddress = true,
            drawIndirectCount = true,
            timelineSemaphore = true,
            scalarBlockLayout = f.ScalarBlockLayout,
            uniformBufferStandardLayout = true, // M23b B0a: baseline (std430 draw records as uniforms)
        };
        // M23b B2: demote (core and required in 1.3) keeps ray-traced shadows' cut-out pixels in their quads.
        var f13 = new VkPhysicalDeviceVulkan13Features { dynamicRendering = true, synchronization2 = true, maintenance4 = true, shaderDemoteToHelperInvocation = true };
        var mesh = new VkPhysicalDeviceMeshShaderFeaturesEXT { taskShader = true, meshShader = true };
        var accel = new VkPhysicalDeviceAccelerationStructureFeaturesKHR { accelerationStructure = true };
        var rayQuery = new VkPhysicalDeviceRayQueryFeaturesKHR { rayQuery = true };
        var rtPipeline = new VkPhysicalDeviceRayTracingPipelineFeaturesKHR { rayTracingPipeline = true };
        var vrs = new VkPhysicalDeviceFragmentShadingRateFeaturesKHR { pipelineFragmentShadingRate = true, attachmentFragmentShadingRate = true };
        features.pNext = &f11;
        f11.pNext = &f12;
        f12.pNext = &f13;
        void* tail = null;
        if (Caps.Has(NativeCaps.MeshShaders)) { mesh.pNext = tail; tail = &mesh; }
        if (Caps.Has(NativeCaps.RayQuery) || Caps.Has(NativeCaps.RayTracingPipeline)) { accel.pNext = tail; tail = &accel; }
        if (Caps.Has(NativeCaps.RayQuery)) { rayQuery.pNext = tail; tail = &rayQuery; }
        if (Caps.Has(NativeCaps.RayTracingPipeline)) { rtPipeline.pNext = tail; tail = &rtPipeline; }
        if (Caps.Has(NativeCaps.VariableRateShading)) { vrs.pNext = tail; tail = &vrs; }
        f13.pNext = tail;

        var priority = 1f;
        var queue = new VkDeviceQueueCreateInfo { queueFamilyIndex = QueueFamily, queueCount = 1, pQueuePriorities = &priority };
        var create = new VkDeviceCreateInfo
        {
            pNext = &features,
            queueCreateInfoCount = 1,
            pQueueCreateInfos = &queue,
            enabledExtensionCount = names.Count,
            ppEnabledExtensionNames = names.Pointers,
        };
        VkDevice device;
        Check(InstanceApi.vkCreateDevice(PhysicalDevice, &create, &device), "vkCreateDevice");
        Handle = device;
        Api = new VkDeviceApi(InstanceApi, in device);
        VkQueue q;
        Api.vkGetDeviceQueue(QueueFamily, 0, &q);
        Queue = q;
    }

    /// <summary>The device extensions to enable for <paramref name="f"/>: the swapchain with a window, and each optional feature it has.</summary>
    internal static List<string> Extensions(VulkanFeatureSet f, bool present)
    {
        var caps = VulkanCaps.From(f);
        var list = new List<string>();
        if (present) list.Add(VulkanProbe.Swapchain);
        if (f.MemoryBudget) list.Add(VulkanProbe.MemoryBudget);
        if (caps.Has(NativeCaps.MeshShaders)) list.Add(VulkanProbe.MeshShader);
        if (caps.Has(NativeCaps.RayQuery) || caps.Has(NativeCaps.RayTracingPipeline))
        {
            list.Add(VulkanProbe.AccelerationStructure);
            list.Add(VulkanProbe.DeferredHostOperations);
        }
        if (caps.Has(NativeCaps.RayQuery)) list.Add(VulkanProbe.RayQuery);
        if (caps.Has(NativeCaps.RayTracingPipeline)) list.Add(VulkanProbe.RayTracingPipeline);
        if (caps.Has(NativeCaps.VariableRateShading)) list.Add(VulkanProbe.FragmentShadingRate);
        return list;
    }

    private void CreateAllocator()
    {
        var info = new VmaAllocatorCreateInfo
        {
            flags = VmaAllocatorCreateFlags.BufferDeviceAddress | (Caps.Has(NativeCaps.MemoryBudget) ? VmaAllocatorCreateFlags.EXTMemoryBudget : 0),
            physicalDevice = PhysicalDevice,
            device = Handle,
            instance = Instance.Handle,
            vulkanApiVersion = VkVersion.Version_1_3,
        };
        Check(vmaCreateAllocator(in info, out var allocator), "vmaCreateAllocator");
        Allocator = allocator;

        VkPhysicalDeviceMemoryProperties memory;
        InstanceApi.vkGetPhysicalDeviceMemoryProperties(PhysicalDevice, &memory);
        var heaps = new ReadOnlySpan<VkMemoryHeap>(&memory.memoryHeaps, (int)memory.memoryHeapCount);
        ulong largest = 0;
        for (var i = 0; i < heaps.Length; i++)
        {
            if ((heaps[i].flags & VkMemoryHeapFlags.DeviceLocal) == 0 || heaps[i].size <= largest) continue;
            largest = heaps[i].size;
            _deviceLocalHeap = i;
        }
    }

    private void CreateSync()
    {
        Check(Api.vkCreateTypedSemaphore(VkSemaphoreType.Timeline, 0, out _timeline), "vkCreateSemaphore (timeline)");
        for (var i = 0; i < _slots.Length; i++)
        {
            ref var slot = ref _slots[i];
            (slot.Pool, slot.Commands) = CreateCommands();
            slot.Pre = AllocateCommands(slot.Pool);
            var binary = new VkSemaphoreCreateInfo();
            VkSemaphore acquire;
            Check(Api.vkCreateSemaphore(&binary, &acquire), "vkCreateSemaphore (acquire)");
            slot.Acquire = acquire;
            slot.QueryIds = new int[_timestampCapacity];
            slot.Frame = -1;
            if (Caps.Has(NativeCaps.Timestamps))
            {
                var queries = new VkQueryPoolCreateInfo { queryType = VkQueryType.Timestamp, queryCount = (uint)_timestampCapacity };
                VkQueryPool pool;
                Check(Api.vkCreateQueryPool(&queries, &pool), "vkCreateQueryPool");
                slot.Queries = pool;
            }
        }
        (_oncePool, _onceCommands) = CreateCommands();
    }

    /// <summary>A transient command pool with one primary command buffer (the caller destroys the pool).</summary>
    internal (VkCommandPool Pool, VkCommandBuffer Commands) CreateCommands()
    {
        var poolInfo = new VkCommandPoolCreateInfo { flags = VkCommandPoolCreateFlags.Transient, queueFamilyIndex = QueueFamily };
        VkCommandPool pool;
        Check(Api.vkCreateCommandPool(&poolInfo, &pool), "vkCreateCommandPool");
        return (pool, AllocateCommands(pool));
    }

    private VkCommandBuffer AllocateCommands(VkCommandPool pool)
    {
        var allocate = new VkCommandBufferAllocateInfo { commandPool = pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1 };
        VkCommandBuffer commands;
        Check(Api.vkAllocateCommandBuffers(&allocate, &commands), "vkAllocateCommandBuffers");
        return commands;
    }

    /// <summary>
    /// The persistent pipeline cache: the file's data when its header names this GPU and driver (vendor, device and the
    /// driver's cache UUID; Vulkan ignores a mismatch too, this avoids the warning), else empty.
    /// </summary>
    private void CreatePipelineCache(string? file)
    {
        _pipelineCacheFile = file;
        byte[]? data = null;
        if (file != null)
        {
            try
            {
                if (File.Exists(file)) data = File.ReadAllBytes(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log.LogDebug("Native Vulkan: the pipeline cache {File} could not be read ({Error}); starting empty.", file, e.Message);
            }
            if (data != null && !PipelineCacheHeader.Matches(data, PipelineCacheHeader.Of(InstanceApi, PhysicalDevice)))
            {
                _log.LogInformation("Native Vulkan: the pipeline cache {File} belongs to another GPU or driver; starting empty.", file);
                data = null;
            }
        }
        VkPipelineCache cache;
        VkResult result;
        fixed (byte* bytes = data)
        {
            var info = new VkPipelineCacheCreateInfo { initialDataSize = (nuint)(data?.Length ?? 0), pInitialData = bytes };
            result = Api.vkCreatePipelineCache(&info, &cache);
        }
        if (result != VkResult.Success && data != null)
        {
            // A body the driver rejects (corrupt, truncated) must not cost the device: start empty, as with no file.
            _log.LogWarning("Native Vulkan: the driver rejected the pipeline cache {File} ({Result}); starting empty.", file, result);
            PipelineCacheRejected = true;
            var empty = new VkPipelineCacheCreateInfo();
            result = Api.vkCreatePipelineCache(&empty, &cache);
        }
        Check(result, "vkCreatePipelineCache");
        PipelineCache = cache;
    }

    /// <summary>Tests: whether the pipeline cache file's data was rejected by the driver at creation (the device started empty).</summary>
    internal bool PipelineCacheRejected { get; private set; }

    /// <summary>The temporary file the pipeline cache is written to before the rename: per process, so two running games never share one.</summary>
    internal static string TemporaryCacheFile(string file) => $"{file}.{Environment.ProcessId}.tmp";

    /// <summary>Writes the pipeline cache to its file (next to the shader cache); failures are logged, never thrown.</summary>
    private void SavePipelineCache()
    {
        if (_pipelineCacheFile == null || PipelineCache.IsNull) return;
        try
        {
            nuint size = 0;
            if (Api.vkGetPipelineCacheData(PipelineCache, &size, null) != VkResult.Success || size == 0) return;
            var data = new byte[(int)size];
            fixed (byte* p = data)
                if (Api.vkGetPipelineCacheData(PipelineCache, &size, p) != VkResult.Success) return;
            var directory = Path.GetDirectoryName(_pipelineCacheFile);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temporary = TemporaryCacheFile(_pipelineCacheFile);
            File.WriteAllBytes(temporary, data.AsSpan(0, (int)size).ToArray());
            File.Move(temporary, _pipelineCacheFile, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogDebug("Native Vulkan: the pipeline cache {File} could not be saved ({Error}).", _pipelineCacheFile, e.Message);
        }
    }

    // ------------------------------------------------------------------ frames

    /// <summary>
    /// Starts a frame of <paramref name="width"/>×<paramref name="height"/> pixels (the window's drawable size): waits
    /// until the GPU is done with this frame slot's previous frame (at most <see cref="FramePacing.FramesInFlight"/> − 1
    /// frames ago), reads that frame's timestamps, releases what the GPU has finished with, acquires the next swapchain
    /// image and begins the command buffer. Null when there is nothing to draw to (minimised); call
    /// <see cref="CollectIdle"/> then.
    /// </summary>
    public VulkanFrame? BeginFrame(int width, int height)
    {
        if (_inFrame) throw new InvalidOperationException("BeginFrame: a frame is already being recorded.");
        if (_swapchain != null && !_swapchain.Ensure(width, height)) return null;
        var slotIndex = _pacing.Slot;
        WaitFor(_pacing.WaitValue);
        ref var slot = ref _slots[slotIndex];
        ReadTimestamps(ref slot);
        Collect(CompletedValue());

        var imageIndex = -1;
        if (_swapchain != null)
        {
            imageIndex = Acquire(slot.Acquire);
            if (imageIndex < 0) return null;
        }

        Check(Api.vkResetCommandPool(slot.Pool, VkCommandPoolResetFlags.None), "vkResetCommandPool");
        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        Check(Api.vkBeginCommandBuffer(slot.Pre, &begin), "vkBeginCommandBuffer (pre)");
        Check(Api.vkBeginCommandBuffer(slot.Commands, &begin), "vkBeginCommandBuffer");
        slot.QueryCount = 0;
        slot.Frame = _pacing.Frame;
        if (slot.Queries.IsNotNull) Api.vkCmdResetQueryPool(slot.Commands, slot.Queries, 0, (uint)_timestampCapacity);

        _inFrame = true;
        _imageLayout = VkImageLayout.Undefined;
        _imageStage = VkPipelineStageFlags2.ColorAttachmentOutput;
        _imageAccess = VkAccessFlags2.None;
        _acquireStage = VkPipelineStageFlags2.ColorAttachmentOutput;
        _frame = _swapchain != null
            ? new VulkanFrame(slot.Commands, slotIndex, _pacing.Frame, imageIndex, _swapchain.Images[imageIndex], _swapchain.Views[imageIndex],
                _swapchain.Extent, _swapchain.Format, slot.Pre)
            : new VulkanFrame(slot.Commands, slotIndex, _pacing.Frame, -1, default, default, new VkExtent2D(Math.Max(width, 1), Math.Max(height, 1)), VkFormat.Undefined,
                slot.Pre);
        return _frame;
    }

    /// <summary>Acquires the next image, re-creating an out-of-date swapchain once; -1 when there is still none.</summary>
    private int Acquire(VkSemaphore acquire)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            uint index;
            var result = Api.vkAcquireNextImageKHR(_swapchain!.Handle, ulong.MaxValue, acquire, default, &index);
            if (result is VkResult.Success) return (int)index;
            if (result is VkResult.SuboptimalKHR)
            {
                _swapchain.Invalidate(); // still presentable: re-created after this frame
                return (int)index;
            }
            if (result is not VkResult.ErrorOutOfDateKHR) Check(result, "vkAcquireNextImageKHR");
            _swapchain.Invalidate();
            if (!_swapchain.Ensure(0, 0)) return -1;
        }
        return -1;
    }

    /// <summary>
    /// Clears the frame's swapchain image to a colour with dynamic rendering (the minimal path that clears and presents;
    /// the window pass comes with VulkanGpuDevice). The image goes from undefined to a colour attachment through a
    /// synchronization2 barrier that waits for the acquire.
    /// </summary>
    public void ClearSwapchain(in VulkanFrame frame, float r, float g, float b, float a)
    {
        if (!frame.HasImage) return;
        var cmd = frame.Commands;
        ImageBarrier(cmd, frame.Image, VkImageLayout.Undefined, VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.None, VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);
        var attachment = new VkRenderingAttachmentInfo
        {
            imageView = frame.View,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.Clear,
            storeOp = VkAttachmentStoreOp.Store,
            clearValue = new VkClearValue(r, g, b, a),
        };
        var rendering = new VkRenderingInfo
        {
            renderArea = new VkRect2D(VkOffset2D.Zero, frame.Extent),
            layerCount = 1,
            colorAttachmentCount = 1,
            pColorAttachments = &attachment,
        };
        Api.vkCmdBeginRendering(cmd, &rendering);
        Api.vkCmdEndRendering(cmd);
        (_imageLayout, _imageStage, _imageAccess) = (VkImageLayout.ColorAttachmentOptimal, VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);
    }

    /// <summary>
    /// The frame's swapchain image was handed to presentation by someone else's barrier (VulkanGpuDevice's present graph, D-077
    /// A4): it is in <c>PRESENT_SRC</c> now, and the acquire semaphore is waited for at <paramref name="acquireStage"/>, the
    /// stage of the image's first use, which that barrier's first scope includes.
    /// </summary>
    public void SwapchainPresented(VkPipelineStageFlags2 acquireStage)
    {
        (_imageLayout, _imageStage, _imageAccess) = (VkImageLayout.PresentSrcKHR, VkPipelineStageFlags2.None, VkAccessFlags2.None);
        _acquireStage = acquireStage;
    }

    /// <summary>
    /// Records a GPU timestamp after all earlier commands of the frame (<c>vkCmdWriteTimestamp2</c>); its result appears
    /// in <see cref="CompletedTimestamps"/> once the GPU has finished the frame and its slot comes round again. Without
    /// timestamps (caps), or past <see cref="VulkanDeviceOptions.TimestampsPerFrame"/>, it records nothing.
    /// </summary>
    public void WriteTimestamp(int query)
    {
        if (!_inFrame) throw new InvalidOperationException("WriteTimestamp outside a frame.");
        ref var slot = ref _slots[_frame.Slot];
        if (slot.Queries.IsNull) return;
        if (slot.QueryCount == _timestampCapacity)
        {
            if (!_timestampOverflowWarned) _log.LogWarning("Native Vulkan: more than {Count} timestamps in a frame; the rest are dropped.", _timestampCapacity);
            _timestampOverflowWarned = true;
            return;
        }
        Api.vkCmdWriteTimestamp2(slot.Commands, VkPipelineStageFlags2.AllCommands, slot.Queries, (uint)slot.QueryCount);
        slot.QueryIds[slot.QueryCount++] = query;
    }

    /// <summary>
    /// Ends the frame: moves the swapchain image to the present layout, submits the "pre" command buffer and then the
    /// frame's (waiting for the acquire at the stage that first touches the image, signalling the image's present
    /// semaphore and the frame's timeline value) and presents. Returns the frame's timeline value (wait for it to read
    /// the frame's results back).
    /// </summary>
    public ulong EndFrame()
    {
        if (!_inFrame) throw new InvalidOperationException("EndFrame without BeginFrame.");
        var frame = _frame;
        var cmd = frame.Commands;
        if (frame.HasImage && _imageLayout != VkImageLayout.PresentSrcKHR)
        {
            ImageBarrier(cmd, frame.Image, _imageLayout, VkImageLayout.PresentSrcKHR,
                _imageStage, _imageAccess, VkPipelineStageFlags2.None, VkAccessFlags2.None);
        }
        _inFrame = false;
        Check(Api.vkEndCommandBuffer(frame.Pre), "vkEndCommandBuffer (pre)");
        Check(Api.vkEndCommandBuffer(cmd), "vkEndCommandBuffer");

        var value = _pacing.NextValue;
        var commandInfos = stackalloc VkCommandBufferSubmitInfo[2];
        commandInfos[0] = new VkCommandBufferSubmitInfo { commandBuffer = frame.Pre };
        commandInfos[1] = new VkCommandBufferSubmitInfo { commandBuffer = cmd };
        var wait = new VkSemaphoreSubmitInfo { semaphore = _slots[frame.Slot].Acquire, stageMask = _acquireStage };
        var signals = stackalloc VkSemaphoreSubmitInfo[2];
        signals[0] = new VkSemaphoreSubmitInfo { semaphore = _timeline, value = value, stageMask = VkPipelineStageFlags2.AllCommands };
        if (frame.HasImage)
            signals[1] = new VkSemaphoreSubmitInfo { semaphore = _swapchain!.PresentSemaphores[frame.ImageIndex], stageMask = VkPipelineStageFlags2.AllCommands };
        var submit = new VkSubmitInfo2
        {
            waitSemaphoreInfoCount = frame.HasImage ? 1u : 0u,
            pWaitSemaphoreInfos = &wait,
            commandBufferInfoCount = 2,
            pCommandBufferInfos = commandInfos,
            signalSemaphoreInfoCount = frame.HasImage ? 2u : 1u,
            pSignalSemaphoreInfos = signals,
        };
        Check(Api.vkQueueSubmit2(Queue, 1, &submit, default), "vkQueueSubmit2");
        _pacing.SubmitFrame();

        if (frame.HasImage)
        {
            var swapchain = _swapchain!.Handle;
            var present = _swapchain.PresentSemaphores[frame.ImageIndex];
            var index = (uint)frame.ImageIndex;
            var info = new VkPresentInfoKHR { waitSemaphoreCount = 1, pWaitSemaphores = &present, swapchainCount = 1, pSwapchains = &swapchain, pImageIndices = &index };
            var result = Api.vkQueuePresentKHR(Queue, &info);
            LastPresent = result;
            if (result is VkResult.ErrorOutOfDateKHR or VkResult.SuboptimalKHR) _swapchain.Invalidate();
            else Check(result, "vkQueuePresentKHR");
        }
        return value;
    }

    /// <summary>A synchronization2 image layout transition of a whole colour image.</summary>
    internal void ImageBarrier(VkCommandBuffer cmd, VkImage image, VkImageLayout from, VkImageLayout to,
        VkPipelineStageFlags2 srcStage, VkAccessFlags2 srcAccess, VkPipelineStageFlags2 dstStage, VkAccessFlags2 dstAccess)
    {
        var barrier = new VkImageMemoryBarrier2
        {
            srcStageMask = srcStage,
            srcAccessMask = srcAccess,
            dstStageMask = dstStage,
            dstAccessMask = dstAccess,
            oldLayout = from,
            newLayout = to,
            srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            image = image,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, VK_REMAINING_MIP_LEVELS, 0, VK_REMAINING_ARRAY_LAYERS),
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        Api.vkCmdPipelineBarrier2(cmd, &dependency);
    }

    private const uint VK_QUEUE_FAMILY_IGNORED = ~0u;
    private const uint VK_REMAINING_MIP_LEVELS = ~0u;
    private const uint VK_REMAINING_ARRAY_LAYERS = ~0u;

    // ------------------------------------------------------------------ load-time work

    /// <summary>
    /// Records and submits one command buffer outside the frame loop (load-time uploads, readbacks, tests) and waits for
    /// it. It signals the next timeline value, so deferred destruction and frame slots stay ordered with it. Allocates (the
    /// delegate), so never per frame.
    /// </summary>
    public void Submit(Action<VkCommandBuffer> record)
    {
        if (_inFrame) throw new InvalidOperationException("Submit inside a frame: record into the frame's command buffer instead.");
        Check(Api.vkResetCommandPool(_oncePool, VkCommandPoolResetFlags.None), "vkResetCommandPool");
        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        Check(Api.vkBeginCommandBuffer(_onceCommands, &begin), "vkBeginCommandBuffer");
        record(_onceCommands);
        Check(Api.vkEndCommandBuffer(_onceCommands), "vkEndCommandBuffer");
        var value = _pacing.NextValue;
        var commandInfo = new VkCommandBufferSubmitInfo { commandBuffer = _onceCommands };
        var signal = new VkSemaphoreSubmitInfo { semaphore = _timeline, value = value, stageMask = VkPipelineStageFlags2.AllCommands };
        var submit = new VkSubmitInfo2 { commandBufferInfoCount = 1, pCommandBufferInfos = &commandInfo, signalSemaphoreInfoCount = 1, pSignalSemaphoreInfos = &signal };
        Check(Api.vkQueueSubmit2(Queue, 1, &submit, default), "vkQueueSubmit2");
        _pacing.SubmitBatch();
        WaitFor(value);
        Collect(CompletedValue());
    }

    /// <summary>
    /// Submits a recorded (ended) command buffer outside the frame loop without waiting (load-time upload batches): it
    /// signals the next timeline value, which this returns; the command buffer and what it uses stay alive until the
    /// timeline reaches it. Queue order puts it before the next frame.
    /// </summary>
    public ulong SubmitBatch(VkCommandBuffer commands)
    {
        if (_inFrame) throw new InvalidOperationException("SubmitBatch inside a frame: record into the frame's pre command buffer instead.");
        var value = _pacing.NextValue;
        var commandInfo = new VkCommandBufferSubmitInfo { commandBuffer = commands };
        var signal = new VkSemaphoreSubmitInfo { semaphore = _timeline, value = value, stageMask = VkPipelineStageFlags2.AllCommands };
        var submit = new VkSubmitInfo2 { commandBufferInfoCount = 1, pCommandBufferInfos = &commandInfo, signalSemaphoreInfoCount = 1, pSignalSemaphoreInfos = &signal };
        Check(Api.vkQueueSubmit2(Queue, 1, &submit, default), "vkQueueSubmit2 (batch)");
        _pacing.SubmitBatch();
        return value;
    }

    /// <summary>Waits until the GPU reaches timeline <paramref name="value"/> (a frame's or a batch's), then frees what it finished with.</summary>
    public void WaitForValue(ulong value)
    {
        WaitFor(value);
        Collect(CompletedValue());
    }

    // ------------------------------------------------------------------ resources

    /// <summary>Creates a buffer of <paramref name="size"/> bytes through VMA.</summary>
    public VulkanBuffer CreateBuffer(ulong size, VkBufferUsageFlags usage, BufferMemory memory)
    {
        var info = new VkBufferCreateInfo { size = size, usage = usage, sharingMode = VkSharingMode.Exclusive };
        var allocation = new VmaAllocationCreateInfo
        {
            usage = VmaMemoryUsage.Auto,
            flags = memory switch
            {
                BufferMemory.Upload => VmaAllocationCreateFlags.HostAccessSequentialWrite | VmaAllocationCreateFlags.Mapped,
                BufferMemory.Readback => VmaAllocationCreateFlags.HostAccessRandom | VmaAllocationCreateFlags.Mapped,
                _ => VmaAllocationCreateFlags.None,
            },
        };
        VkBuffer buffer;
        VmaAllocation memoryHandle;
        VmaAllocationInfo allocated;
        Check(vmaCreateBuffer(Allocator, &info, &allocation, &buffer, &memoryHandle, &allocated), $"vmaCreateBuffer ({size} bytes)");
        ulong address = 0;
        if ((usage & VkBufferUsageFlags.ShaderDeviceAddress) != 0)
        {
            var addressInfo = new VkBufferDeviceAddressInfo { buffer = buffer };
            address = Api.vkGetBufferDeviceAddress(&addressInfo);
        }
        return new VulkanBuffer(buffer, memoryHandle, size, (nint)allocated.pMappedData, address);
    }

    /// <summary>Creates a 2D image with one mip and layer through VMA, in GPU memory, and a view of it.</summary>
    public VulkanImage CreateImage(uint width, uint height, VkFormat format, VkImageUsageFlags usage)
    {
        var info = new VkImageCreateInfo
        {
            imageType = VkImageType.Image2D,
            format = format,
            extent = new VkExtent3D(width, height, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = usage,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };
        var allocation = new VmaAllocationCreateInfo { usage = VmaMemoryUsage.Auto };
        VkImage image;
        VmaAllocation memoryHandle;
        VmaAllocationInfo allocated;
        Check(vmaCreateImage(Allocator, &info, &allocation, &image, &memoryHandle, &allocated), $"vmaCreateImage ({width}x{height} {format})");
        var viewInfo = new VkImageViewCreateInfo
        {
            image = image,
            viewType = VkImageViewType.Image2D,
            format = format,
            components = VkComponentMapping.Identity,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };
        VkImageView view;
        Check(Api.vkCreateImageView(&viewInfo, &view), "vkCreateImageView");
        return new VulkanImage(image, memoryHandle, view, format, width, height);
    }

    /// <summary>Creates a timestamp query pool of <paramref name="count"/> queries (released with <see cref="Destroy(VkQueryPool)"/>).</summary>
    public VkQueryPool CreateTimestampPool(int count)
    {
        var info = new VkQueryPoolCreateInfo { queryType = VkQueryType.Timestamp, queryCount = (uint)count };
        VkQueryPool pool;
        Check(Api.vkCreateQueryPool(&info, &pool), "vkCreateQueryPool");
        return pool;
    }

    /// <summary>Destroys <paramref name="buffer"/> once the GPU is done with every frame or batch recorded so far.</summary>
    public void Destroy(in VulkanBuffer buffer)
    {
        if (buffer.Handle.IsNull) return;
        _deferred.Enqueue(ReleaseValue, new Release(ReleaseKind.Buffer, buffer.Handle.Handle, buffer.Allocation.Handle));
    }

    /// <summary>Destroys <paramref name="image"/> and its view once the GPU is done with them.</summary>
    public void Destroy(in VulkanImage image)
    {
        if (image.Handle.IsNull) return;
        _deferred.Enqueue(ReleaseValue, new Release(ReleaseKind.ImageView, image.View.Handle, 0));
        _deferred.Enqueue(ReleaseValue, new Release(ReleaseKind.Image, image.Handle.Handle, image.Allocation.Handle));
    }

    /// <summary>Destroys a query pool once the GPU is done with it.</summary>
    public void Destroy(VkQueryPool pool)
    {
        if (pool.IsNull) return;
        _deferred.Enqueue(ReleaseValue, new Release(ReleaseKind.QueryPool, pool.Handle, 0));
    }

    /// <summary>Destroys an image view once the GPU is done with it.</summary>
    public void Destroy(VkImageView view)
    {
        if (view.IsNull) return;
        _deferred.Enqueue(ReleaseValue, new Release(ReleaseKind.ImageView, view.Handle, 0));
    }

    /// <summary>Destroys a pipeline once the GPU is done with it.</summary>
    public void Destroy(VkPipeline pipeline)
    {
        if (pipeline.IsNull) return;
        _deferred.Enqueue(ReleaseValue, new Release(ReleaseKind.Pipeline, pipeline.Handle, 0));
    }

    /// <summary>Destroys a pipeline layout once the GPU is done with it.</summary>
    public void Destroy(VkPipelineLayout layout)
    {
        if (layout.IsNull) return;
        _deferred.Enqueue(ReleaseValue, new Release(ReleaseKind.PipelineLayout, layout.Handle, 0));
    }

    /// <summary>Destroys an acceleration structure (not its buffer) once the GPU is done with it (M23b B1).</summary>
    public void Destroy(VkAccelerationStructureKHR structure)
    {
        if (structure.IsNull) return;
        _deferred.Enqueue(ReleaseValue, new Release(ReleaseKind.AccelerationStructure, structure.Handle, 0));
    }

    /// <summary>Destroys a shader module once the GPU is done with it.</summary>
    public void Destroy(VkShaderModule module)
    {
        if (module.IsNull) return;
        _deferred.Enqueue(ReleaseValue, new Release(ReleaseKind.ShaderModule, module.Handle, 0));
    }

    /// <summary>
    /// The timeline value an object destroyed now waits for: the frame being recorded (it may use the object), or else
    /// the last submit. The bindless heap frees its slots against it too (M23 A5).
    /// </summary>
    internal ulong ReleaseValue => _inFrame ? _pacing.NextValue : _pacing.LastSignalled;

    /// <summary>Device-local memory in use and the budget (VMA; <c>VK_EXT_memory_budget</c> where available, else estimates).</summary>
    public (ulong Usage, ulong Budget) DeviceLocalBudget()
    {
        var budgets = stackalloc VmaBudget[16]; // VK_MAX_MEMORY_HEAPS
        vmaGetHeapBudgets(Allocator, budgets);
        return (budgets[_deviceLocalHeap].usage, budgets[_deviceLocalHeap].budget);
    }

    // ------------------------------------------------------------------ the timeline

    /// <summary>The timeline value the GPU has reached.</summary>
    public ulong CompletedValue()
    {
        ulong value;
        Check(Api.vkGetSemaphoreCounterValue(_timeline, &value), "vkGetSemaphoreCounterValue");
        _completedValue = Math.Max(_completedValue, value);
        return _completedValue;
    }

    private void WaitFor(ulong value)
    {
        if (value == 0 || value <= _completedValue) return;
        var semaphore = _timeline;
        var info = new VkSemaphoreWaitInfo { semaphoreCount = 1, pSemaphores = &semaphore, pValues = &value };
        Check(Api.vkWaitSemaphores(&info, ulong.MaxValue), "vkWaitSemaphores");
        _completedValue = Math.Max(_completedValue, value);
    }

    /// <summary>
    /// Frees what was destroyed and the GPU has finished with, without waiting (the runner calls it while minimised, when
    /// there are no frames; D-075 <c>IGpuDevice.CollectIdle</c>).
    /// </summary>
    public void CollectIdle() => Collect(CompletedValue());

    /// <summary>Waits until the GPU has finished all work submitted, then frees everything destroyed.</summary>
    public void WaitIdle()
    {
        if (Handle.IsNull) return;
        Check(Api.vkDeviceWaitIdle(), "vkDeviceWaitIdle");
        if (_timeline.IsNotNull) Collect(CompletedValue());
    }

    private void Collect(ulong completed)
    {
        while (_deferred.TryDequeue(completed, out var item)) Free(item);
    }

    private void Free(in Release item)
    {
        switch (item.Kind)
        {
            case ReleaseKind.Buffer:
                vmaDestroyBuffer(Allocator, new VkBuffer(item.Handle), new VmaAllocation(item.Allocation));
                break;
            case ReleaseKind.Image:
                vmaDestroyImage(Allocator, new VkImage(item.Handle), new VmaAllocation(item.Allocation));
                break;
            case ReleaseKind.ImageView:
                Api.vkDestroyImageView(new VkImageView(item.Handle));
                break;
            case ReleaseKind.QueryPool:
                Api.vkDestroyQueryPool(new VkQueryPool(item.Handle));
                break;
            case ReleaseKind.Pipeline:
                Api.vkDestroyPipeline(new VkPipeline(item.Handle));
                break;
            case ReleaseKind.PipelineLayout:
                Api.vkDestroyPipelineLayout(new VkPipelineLayout(item.Handle));
                break;
            case ReleaseKind.ShaderModule:
                Api.vkDestroyShaderModule(new VkShaderModule(item.Handle));
                break;
            case ReleaseKind.AccelerationStructure:
                Api.vkDestroyAccelerationStructureKHR(new VkAccelerationStructureKHR(item.Handle));
                break;
        }
    }

    private void ReadTimestamps(ref FrameSlot slot)
    {
        // The latest completed frame's timestamps stay until a newer frame with timestamps is in (the v1 contract).
        var count = slot.QueryCount;
        if (count == 0 || slot.Queries.IsNull) return;
        var results = stackalloc ulong[count];
        var result = Api.vkGetQueryPoolResults(slot.Queries, 0, (uint)count, (nuint)(count * sizeof(ulong)), results, sizeof(ulong), VkQueryResultFlags.Bit64);
        if (result != VkResult.Success) return; // not ready can't happen once the timeline passed the frame; report nothing rather than wait
        for (var i = 0; i < count; i++)
            _completed[i] = new GpuTimestamp(slot.Frame, slot.QueryIds[i], TimestampMath.ToNanoseconds(results[i], Caps.TimestampValidBits, Caps.TimestampPeriod));
        _completedCount = count;
        slot.QueryCount = 0;
    }

    internal static void Check(VkResult result, string call)
    {
        if (result != VkResult.Success) throw new InvalidOperationException($"{call} failed: {result}");
    }

    /// <inheritdoc />
    /// <remarks>Waits for the GPU, frees everything, and destroys the swapchain and surface first, so another device can claim the window.</remarks>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (Handle.IsNotNull)
        {
            _ = Api.vkDeviceWaitIdle();
            Collect(ulong.MaxValue);
            SavePipelineCache();
            if (PipelineCache.IsNotNull) Api.vkDestroyPipelineCache(PipelineCache);
            PipelineCache = default;
            if (_swapchain != null)
            {
                _swapchain.Dispose(); // it owns the surface: destroyed with it
                _swapchain = null;
                _surface = default;
            }
            foreach (ref var slot in _slots.AsSpan())
            {
                if (slot.Pool.IsNotNull) Api.vkDestroyCommandPool(slot.Pool);
                if (slot.Acquire.IsNotNull) Api.vkDestroySemaphore(slot.Acquire);
                if (slot.Queries.IsNotNull) Api.vkDestroyQueryPool(slot.Queries);
                slot = default;
            }
            if (_oncePool.IsNotNull) Api.vkDestroyCommandPool(_oncePool);
            if (_timeline.IsNotNull) Api.vkDestroySemaphore(_timeline);
            if (Allocator.IsNotNull) vmaDestroyAllocator(Allocator);
            Api.vkDestroyDevice();
            Handle = default;
        }
        if (_surface.IsNotNull) // no swapchain took it (a failure after vkCreateDevice): it must go before the instance
        {
            InstanceApi.vkDestroySurfaceKHR(_surface);
            SurfaceDestroyed = true;
        }
        _surface = default;
        Instance.Dispose();
    }
}

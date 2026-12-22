using Vortice.Vulkan;
using Yeti.Backend.Vulkan;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23 A2 (D-077; docs/design/native-vulkan.md D4, D7): the native backend's baseline decision, caps and device pick,
/// fed hand-made feature sets (no GPU).
/// </summary>
public class VulkanCapsTests
{
    /// <summary>An RTX 4060-like device: the baseline and every optional feature (the prototype's numbers, design 2.4).</summary>
    internal static VulkanFeatureSet Full(string name = "RTX", GpuKind kind = GpuKind.Discrete, ulong memory = 8UL << 30) => new()
    {
        Name = name,
        Kind = kind,
        ApiVersion = VulkanFeatureSet.MakeVersion(1, 3, 280),
        DeviceLocalBytes = memory,
        GraphicsQueueFamily = 0,
        CanPresent = true,
        Swapchain = true,
        DescriptorIndexing = true,
        RuntimeDescriptorArray = true,
        PartiallyBound = true,
        SampledImageUpdateAfterBind = true,
        StorageImageUpdateAfterBind = true,
        StorageBufferUpdateAfterBind = true,
        SampledImageNonUniformIndexing = true,
        StorageBufferNonUniformIndexing = true,
        StorageImageNonUniformIndexing = true,
        UpdateUnusedWhilePending = true,
        BufferDeviceAddress = true,
        DrawIndirectCount = true,
        UniformBufferStandardLayout = true,
        TimelineSemaphore = true,
        DynamicRendering = true,
        Synchronization2 = true,
        Maintenance4 = true,
        MeshShader = true,
        AccelerationStructure = true,
        RayQuery = true,
        RayTracingPipeline = true,
        FragmentShadingRate = true,
        MemoryBudget = true,
        TimestampComputeAndGraphics = true,
        TimestampValidBits = 64,
        TimestampPeriod = 1,
        MaxImageDimension2D = 32768,
        ColorSampleCounts = 0b1111,
        DepthSampleCounts = 0b11111,
        MaxPushConstantsSize = 256,
        MaxBindlessSampledImages = 1_048_576,
        MaxBindlessStorageImages = 1_048_576,
        MaxBindlessStorageBuffers = 1_048_576,
        MaxBindlessSamplers = 1_048_576,
        MaxBindlessResources = 4_194_304,
        MaxMeshOutputVertices = 256,
        MaxMeshOutputPrimitives = 256,
        RayTracingHandleSize = 32,
        ShadingRateTexelSize = 16,
    };

    [Fact]
    public void A_device_with_every_baseline_feature_meets_it()
    {
        Assert.Empty(VulkanBaseline.Missing(Full(), present: true));
        Assert.True(VulkanBaseline.Meets(Full() with { MeshShader = false, RayQuery = false, FragmentShadingRate = false }, present: true));
    }

    [Theory]
    [InlineData("version", "Vulkan 1.3 (it has 1.2.0)")]
    [InlineData("dynamicRendering", "dynamicRendering")]
    [InlineData("synchronization2", "synchronization2")]
    [InlineData("timeline", "timelineSemaphore")]
    [InlineData("maintenance4", "maintenance4")]
    [InlineData("bda", "bufferDeviceAddress")]
    [InlineData("indirectCount", "drawIndirectCount")]
    [InlineData("uboStd430", "uniformBufferStandardLayout")] // M23b B0a: draw records as std430 uniforms
    [InlineData("partiallyBound", "descriptor indexing (runtime arrays, partially bound, update-after-bind, non-uniform indexing)")]
    [InlineData("nonUniform", "descriptor indexing (runtime arrays, partially bound, update-after-bind, non-uniform indexing)")]
    [InlineData("pending", "descriptor indexing (runtime arrays, partially bound, update-after-bind, non-uniform indexing)")] // M23 A5: the heap writes slots while earlier frames are in flight
    [InlineData("storageNonUniform", "descriptor indexing (runtime arrays, partially bound, update-after-bind, non-uniform indexing)")] // M23 A5: the heap's buffers and storage images
    [InlineData("umbrella", "descriptor indexing (runtime arrays, partially bound, update-after-bind, non-uniform indexing)")] // the descriptorIndexing feature the device enables
    [InlineData("queue", "a graphics and compute queue")]
    [InlineData("swapchain", "VK_KHR_swapchain")]
    [InlineData("present", "presenting to the window")]
    public void Each_missing_baseline_feature_is_named(string drop, string expected)
    {
        var device = drop switch
        {
            "version" => Full() with { ApiVersion = VulkanFeatureSet.MakeVersion(1, 2) },
            "dynamicRendering" => Full() with { DynamicRendering = false },
            "synchronization2" => Full() with { Synchronization2 = false },
            "timeline" => Full() with { TimelineSemaphore = false },
            "maintenance4" => Full() with { Maintenance4 = false },
            "bda" => Full() with { BufferDeviceAddress = false },
            "indirectCount" => Full() with { DrawIndirectCount = false },
            "uboStd430" => Full() with { UniformBufferStandardLayout = false },
            "partiallyBound" => Full() with { PartiallyBound = false },
            "nonUniform" => Full() with { SampledImageNonUniformIndexing = false },
            "pending" => Full() with { UpdateUnusedWhilePending = false },
            "storageNonUniform" => Full() with { StorageBufferNonUniformIndexing = false },
            "umbrella" => Full() with { DescriptorIndexing = false },
            "queue" => Full() with { GraphicsQueueFamily = -1 },
            "swapchain" => Full() with { Swapchain = false },
            _ => Full() with { CanPresent = false },
        };
        Assert.Equal([expected], VulkanBaseline.Missing(device, present: true));
        Assert.False(VulkanBaseline.Meets(device, present: true));
    }

    [Fact]
    public void Without_a_window_the_swapchain_and_presenting_are_not_required()
    {
        var headless = Full() with { Swapchain = false, CanPresent = false };
        Assert.True(VulkanBaseline.Meets(headless, present: false));
        Assert.False(VulkanBaseline.Meets(headless, present: true));
    }

    [Fact]
    public void Caps_carry_every_flag_and_the_real_limits()
    {
        var caps = VulkanCaps.From(Full());
        Assert.Equal(NativeCaps.Bindless | NativeCaps.DeviceAddress | NativeCaps.DrawIndirectCount | NativeCaps.MeshShaders | NativeCaps.RayQuery
                     | NativeCaps.RayTracingPipeline | NativeCaps.VariableRateShading | NativeCaps.Timestamps | NativeCaps.MemoryBudget, caps.Flags);
        Assert.Equal(32768, caps.MaxTextureSize);
        Assert.Equal(8, caps.MaxMsaa); // colour 1..8, depth 1..16: both
        Assert.Equal((64, 1f), (caps.TimestampValidBits, caps.TimestampPeriod));
        Assert.Equal((256, 256, 32, 16), (caps.MaxMeshOutputVertices, caps.MaxMeshOutputPrimitives, caps.RayTracingHandleSize, caps.ShadingRateTexelSize));
        Assert.Equal("Bindless, DeviceAddress, DrawIndirectCount, MeshShaders, RayQuery, RayTracingPipeline, VariableRateShading, Timestamps, MemoryBudget", caps.FlagsText());
    }

    [Fact]
    public void Lavapipe_has_no_variable_rate_shading_and_optional_flags_follow_their_requirements()
    {
        // Mesa 26.2 lavapipe (design section 4): everything but VRS.
        Assert.False(VulkanCaps.From(Full("llvmpipe", GpuKind.Cpu) with { FragmentShadingRate = false }).Has(NativeCaps.VariableRateShading));
        // Ray query and RT pipelines need acceleration structures, and those need device addresses.
        var noAs = VulkanCaps.From(Full() with { AccelerationStructure = false });
        Assert.False(noAs.Has(NativeCaps.RayQuery) || noAs.Has(NativeCaps.RayTracingPipeline));
        Assert.True(VulkanCaps.From(Full() with { RayTracingPipeline = false }).Has(NativeCaps.RayQuery));
        Assert.False(VulkanCaps.From(Full() with { BufferDeviceAddress = false }).Has(NativeCaps.RayQuery));
        // Timestamps need the limit, valid bits on the graphics queue and a period.
        Assert.False(VulkanCaps.From(Full() with { TimestampValidBits = 0 }).Has(NativeCaps.Timestamps));
        Assert.False(VulkanCaps.From(Full() with { TimestampComputeAndGraphics = false }).Has(NativeCaps.Timestamps));
        Assert.Equal(0, VulkanCaps.From(Full() with { TimestampValidBits = 0 }).TimestampValidBits);
    }

    [Fact]
    public void The_highest_common_sample_count_is_the_msaa_limit()
    {
        Assert.Equal(1, VulkanCaps.MaxSamples(0));
        Assert.Equal(1, VulkanCaps.MaxSamples(0b1));
        Assert.Equal(4, VulkanCaps.MaxSamples(0b0111));
        Assert.Equal(64, VulkanCaps.MaxSamples(0b1111111));
    }

    [Fact]
    public void The_discrete_gpu_is_preferred_over_the_integrated_one()
    {
        var devices = new[] { Full("Intel UHD", GpuKind.Integrated, 16UL << 30), Full("RTX", GpuKind.Discrete, 8UL << 30), Full("llvmpipe", GpuKind.Cpu) };
        var choice = DevicePicker.Pick(devices, present: true, preferred: null);
        Assert.Equal(1, choice.Index);
        Assert.Contains("discrete", choice.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Ties_go_to_the_bigger_heap_then_to_the_enumeration_order()
    {
        Assert.Equal(1, DevicePicker.Pick([Full("A", memory: 4UL << 30), Full("B", memory: 8UL << 30)], true, null).Index);
        Assert.Equal(0, DevicePicker.Pick([Full("A"), Full("B")], true, null).Index);
    }

    [Fact]
    public void A_better_device_below_the_baseline_loses_to_a_lesser_one_that_meets_it()
    {
        var devices = new[] { Full("Old discrete") with { ApiVersion = VulkanFeatureSet.MakeVersion(1, 2) }, Full("iGPU", GpuKind.Integrated) };
        Assert.Equal(1, DevicePicker.Pick(devices, true, null).Index);
    }

    [Fact]
    public void YETI_GPU_picks_by_index_or_name_but_never_a_device_below_the_baseline()
    {
        var devices = new[] { Full("RTX 4060", GpuKind.Discrete), Full("Intel UHD", GpuKind.Integrated), Full("Old") with { DrawIndirectCount = false } };
        Assert.Equal(new DevicePicker.Choice(1, "YETI_GPU=1"), DevicePicker.Pick(devices, true, "1"));
        Assert.Equal(1, DevicePicker.Pick(devices, true, "intel").Index);
        var old = DevicePicker.Pick(devices, true, "old");
        Assert.Equal(0, old.Index);
        Assert.Contains("below the baseline (drawIndirectCount)", old.Reason, StringComparison.Ordinal);
        var none = DevicePicker.Pick(devices, true, "radeon");
        Assert.Equal(0, none.Index);
        Assert.StartsWith("YETI_GPU=radeon matches no device", none.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void With_no_device_at_the_baseline_the_pick_fails_with_each_devices_reason()
    {
        var choice = DevicePicker.Pick([Full("Kepler") with { ApiVersion = VulkanFeatureSet.MakeVersion(1, 2, 199) }, Full("Other") with { Maintenance4 = false }], true, null);
        Assert.Equal(-1, choice.Index);
        Assert.Equal("Kepler lacks Vulkan 1.3 (it has 1.2.199); Other lacks maintenance4", choice.Reason);
        Assert.Equal(-1, DevicePicker.Pick([], true, null).Index);
    }

    [Fact]
    public void The_device_enables_the_swapchain_with_a_window_and_each_optional_extension_it_has()
    {
        Assert.Equal(["VK_KHR_swapchain", "VK_EXT_memory_budget", "VK_EXT_mesh_shader", "VK_KHR_acceleration_structure", "VK_KHR_deferred_host_operations",
            "VK_KHR_ray_query", "VK_KHR_ray_tracing_pipeline", "VK_KHR_fragment_shading_rate"], VulkanDevice.Extensions(Full(), present: true));
        var plain = Full() with { MemoryBudget = false, MeshShader = false, AccelerationStructure = false, FragmentShadingRate = false };
        Assert.Empty(VulkanDevice.Extensions(plain, present: false));
    }

    [Fact]
    public void The_version_text_unpacks_the_api_version()
    {
        var device = Full();
        Assert.Equal("1.3.280", device.VersionText);
        Assert.Equal((1, 3), device.Version);
    }

    [Theory]
    [InlineData(VkResult.ErrorIncompatibleDriver, true)]
    [InlineData(VkResult.ErrorInitializationFailed, true)]
    [InlineData(VkResult.ErrorExtensionNotPresent, true)]
    [InlineData(VkResult.ErrorOutOfHostMemory, false)]
    [InlineData(VkResult.ErrorLayerNotPresent, false)]
    public void A_machine_without_a_vulkan_driver_is_unsupported_so_the_app_falls_back(VkResult result, bool noDriver) =>
        Assert.Equal(noDriver, VulkanInstance.MeansNoDriver(result));
    [Fact]
    public void The_bindless_heap_takes_its_defaults_within_the_gpus_limits()
    {
        // M23 A5: 16,384 textures (sampled and storage share an index), 256 samplers, 4,096 buffers by default.
        Assert.Equal(new HeapCapacity(HeapCapacity.DefaultTextures, HeapCapacity.DefaultSamplers, HeapCapacity.DefaultBuffers), HeapCapacity.For(Full()));
        Assert.Equal(new HeapCapacity(64, 8, 16), HeapCapacity.For(Full(), textures: 64, samplers: 8, buffers: 16));
        // Each array is clamped to its own update-after-bind limit; the texture slots to the smaller of sampled and storage images.
        // M23b B0a: the fixed combined image-sampler slots count as sampled images and as samplers first.
        var tight = Full() with
        {
            MaxBindlessSampledImages = 500_000,
            MaxBindlessStorageImages = 1000,
            MaxBindlessSamplers = HeapCapacity.Combined + 100,
            MaxBindlessStorageBuffers = 2000,
        };
        Assert.Equal(new HeapCapacity(1000, 100, 2000), HeapCapacity.For(tight));
        Assert.Equal(500, HeapCapacity.For(Full() with { MaxBindlessSampledImages = HeapCapacity.Combined + 500 }).Textures);
    }

    [Fact]
    public void A_heap_past_the_per_stage_resource_limit_is_scaled_down_to_fit()
    {
        var limited = Full() with { MaxBindlessResources = HeapCapacity.Combined + 10_000 };

        var capacity = HeapCapacity.For(limited);

        Assert.True(capacity.Descriptors <= HeapCapacity.Combined + 10_000, capacity.ToString()); // the combined slots stay whole
        Assert.True(capacity.Textures > capacity.Buffers && capacity.Buffers > capacity.Samplers); // the proportions are kept
    }
}

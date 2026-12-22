using Vortice.Vulkan;

namespace Yeti.Backend.Vulkan;

/// <summary>
/// Reads each physical device into a <see cref="VulkanFeatureSet"/> (design D4's caps probe): version, features of 1.2
/// and 1.3, the optional extensions and their limits, the graphics queue and, with a surface, whether it can present.
/// Start-up only.
/// </summary>
internal static unsafe class VulkanProbe
{
    /// <summary>Extension names the probe and the device creation use.</summary>
    internal const string Swapchain = "VK_KHR_swapchain";
    internal const string MeshShader = "VK_EXT_mesh_shader";
    internal const string AccelerationStructure = "VK_KHR_acceleration_structure";
    internal const string DeferredHostOperations = "VK_KHR_deferred_host_operations";
    internal const string RayQuery = "VK_KHR_ray_query";
    internal const string RayTracingPipeline = "VK_KHR_ray_tracing_pipeline";
    internal const string FragmentShadingRate = "VK_KHR_fragment_shading_rate";
    internal const string MemoryBudget = "VK_EXT_memory_budget";

    /// <summary>The instance's physical devices, in Vulkan's order.</summary>
    public static VkPhysicalDevice[] Enumerate(VulkanInstance instance)
    {
        uint count = 0;
        instance.Api.vkEnumeratePhysicalDevices(&count, null);
        var devices = new VkPhysicalDevice[count];
        if (count == 0) return devices;
        fixed (VkPhysicalDevice* p = devices) instance.Api.vkEnumeratePhysicalDevices(&count, p);
        return devices;
    }

    /// <summary>The device's extensions.</summary>
    public static HashSet<string> Extensions(VulkanInstance instance, VkPhysicalDevice device)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        uint count = 0;
        instance.Api.vkEnumerateDeviceExtensionProperties(device, null, &count, null);
        if (count == 0) return names;
        var extensions = new VkExtensionProperties[count];
        fixed (VkExtensionProperties* p = extensions)
        {
            instance.Api.vkEnumerateDeviceExtensionProperties(device, null, &count, p);
            for (var i = 0; i < count; i++) names.Add(Utf8Strings.Read(p[i].extensionName));
        }
        return names;
    }

    /// <summary>
    /// M23b B4: the fragment sizes <paramref name="device"/> supports on single-sampled targets, as a <c>ShadingRateSet</c>
    /// mask (bit <c>log2(width) &lt;&lt; 2 | log2(height)</c>).
    /// </summary>
    private static int ShadingRateMask(VkInstanceApi api, VkPhysicalDevice device)
    {
        uint count = 0;
        if (api.vkGetPhysicalDeviceFragmentShadingRatesKHR(device, &count, null) != VkResult.Success || count == 0) return 0;
        var rates = stackalloc VkPhysicalDeviceFragmentShadingRateKHR[(int)count];
        for (var i = 0; i < count; i++) rates[i] = new VkPhysicalDeviceFragmentShadingRateKHR();
        if (api.vkGetPhysicalDeviceFragmentShadingRatesKHR(device, &count, rates) != VkResult.Success) return 0;
        var mask = 0;
        for (var i = 0; i < count; i++)
        {
            var size = rates[i].fragmentSize;
            if (((uint)rates[i].sampleCounts & (uint)VkSampleCountFlags.Count1) == 0 || size.width is 0 or > 4 || size.height is 0 or > 4) continue;
            mask |= 1 << (System.Numerics.BitOperations.Log2(size.width) << 2 | System.Numerics.BitOperations.Log2(size.height));
        }
        return mask;
    }

    /// <summary>Reads <paramref name="device"/>; <paramref name="surface"/> is the window's (null without a window).</summary>
    public static VulkanFeatureSet Read(VulkanInstance instance, VkPhysicalDevice device, VkSurfaceKHR surface)
    {
        var api = instance.Api;
        var extensions = Extensions(instance, device);

        // Properties: the core set first, to know which structs the version allows in the chains.
        var basic = new VkPhysicalDeviceProperties2();
        api.vkGetPhysicalDeviceProperties2(device, &basic);
        var version = basic.properties.apiVersion.Value;
        var is12 = version >= VulkanFeatureSet.MakeVersion(1, 2);
        var is13 = version >= VulkanFeatureSet.MakeVersion(1, 3);

        var mesh = extensions.Contains(MeshShader);
        var accel = extensions.Contains(AccelerationStructure) && extensions.Contains(DeferredHostOperations);
        var rayQuery = accel && extensions.Contains(RayQuery);
        var rtPipeline = accel && extensions.Contains(RayTracingPipeline);
        var vrs = extensions.Contains(FragmentShadingRate);

        var props12 = new VkPhysicalDeviceVulkan12Properties();
        var meshProps = new VkPhysicalDeviceMeshShaderPropertiesEXT();
        var rtProps = new VkPhysicalDeviceRayTracingPipelinePropertiesKHR();
        var vrsProps = new VkPhysicalDeviceFragmentShadingRatePropertiesKHR();
        var props = new VkPhysicalDeviceProperties2();
        void* next = null;
        if (is12) { props12.pNext = next; next = &props12; }
        if (mesh) { meshProps.pNext = next; next = &meshProps; }
        if (rtPipeline) { rtProps.pNext = next; next = &rtProps; }
        if (vrs) { vrsProps.pNext = next; next = &vrsProps; }
        props.pNext = next;
        api.vkGetPhysicalDeviceProperties2(device, &props);

        // Features, chained the same way.
        var f12 = new VkPhysicalDeviceVulkan12Features();
        var f13 = new VkPhysicalDeviceVulkan13Features();
        var meshFeatures = new VkPhysicalDeviceMeshShaderFeaturesEXT();
        var accelFeatures = new VkPhysicalDeviceAccelerationStructureFeaturesKHR();
        var rayQueryFeatures = new VkPhysicalDeviceRayQueryFeaturesKHR();
        var rtFeatures = new VkPhysicalDeviceRayTracingPipelineFeaturesKHR();
        var vrsFeatures = new VkPhysicalDeviceFragmentShadingRateFeaturesKHR();
        var features = new VkPhysicalDeviceFeatures2();
        next = null;
        if (is12) { f12.pNext = next; next = &f12; }
        if (is13) { f13.pNext = next; next = &f13; }
        if (mesh) { meshFeatures.pNext = next; next = &meshFeatures; }
        if (accel) { accelFeatures.pNext = next; next = &accelFeatures; }
        if (rayQuery) { rayQueryFeatures.pNext = next; next = &rayQueryFeatures; }
        if (rtPipeline) { rtFeatures.pNext = next; next = &rtFeatures; }
        if (vrs) { vrsFeatures.pNext = next; next = &vrsFeatures; }
        features.pNext = next;
        api.vkGetPhysicalDeviceFeatures2(device, &features);

        // The graphics + compute family (that can present, with a surface), and its timestamp bits.
        uint familyCount = 0;
        api.vkGetPhysicalDeviceQueueFamilyProperties(device, &familyCount, null);
        var families = new VkQueueFamilyProperties[familyCount];
        var family = -1;
        var canPresent = surface.IsNull;
        uint timestampBits = 0;
        fixed (VkQueueFamilyProperties* f = families)
        {
            api.vkGetPhysicalDeviceQueueFamilyProperties(device, &familyCount, f);
            for (var i = 0; i < familyCount; i++)
            {
                if ((f[i].queueFlags & (VkQueueFlags.Graphics | VkQueueFlags.Compute)) != (VkQueueFlags.Graphics | VkQueueFlags.Compute)) continue;
                var presents = true;
                if (surface.IsNotNull)
                {
                    VkBool32 supported;
                    presents = api.vkGetPhysicalDeviceSurfaceSupportKHR(device, (uint)i, surface, &supported) == VkResult.Success && supported;
                }
                if (family < 0 || (presents && !canPresent))
                {
                    family = i;
                    canPresent = presents;
                    timestampBits = f[i].timestampValidBits;
                }
                if (canPresent) break;
            }
        }

        VkPhysicalDeviceMemoryProperties memory;
        api.vkGetPhysicalDeviceMemoryProperties(device, &memory);
        ulong deviceLocal = 0;
        var heaps = new ReadOnlySpan<VkMemoryHeap>(&memory.memoryHeaps, (int)memory.memoryHeapCount);
        foreach (var heap in heaps)
            if ((heap.flags & VkMemoryHeapFlags.DeviceLocal) != 0) deviceLocal = Math.Max(deviceLocal, heap.size);

        // M23b B4: VRS needs pipeline and attachment rates, and R8_UINT images the compute pass can write and the rasterizer read.
        var vrsUsable = false;
        var rates = 0;
        if (vrs && vrsFeatures.attachmentFragmentShadingRate && vrsFeatures.pipelineFragmentShadingRate)
        {
            VkFormatProperties r8;
            api.vkGetPhysicalDeviceFormatProperties(device, VkFormat.R8Uint, &r8);
            const VkFormatFeatureFlags needed = VkFormatFeatureFlags.FragmentShadingRateAttachmentKHR | VkFormatFeatureFlags.StorageImage | VkFormatFeatureFlags.SampledImage;
            vrsUsable = (r8.optimalTilingFeatures & needed) == needed;
            rates = ShadingRateMask(api, device);
        }
        ref readonly var limits = ref props.properties.limits;
        return new VulkanFeatureSet
        {
            Name = Utf8Strings.Read(props.properties.deviceName),
            Kind = props.properties.deviceType switch
            {
                VkPhysicalDeviceType.DiscreteGpu => GpuKind.Discrete,
                VkPhysicalDeviceType.IntegratedGpu => GpuKind.Integrated,
                VkPhysicalDeviceType.VirtualGpu => GpuKind.Virtual,
                VkPhysicalDeviceType.Cpu => GpuKind.Cpu,
                _ => GpuKind.Other,
            },
            ApiVersion = version,
            Driver = is12 ? (Utf8Strings.Read(props12.driverName) + " " + Utf8Strings.Read(props12.driverInfo)).Trim() : "",
            VendorId = props.properties.vendorID,
            DeviceLocalBytes = deviceLocal,
            GraphicsQueueFamily = family,
            CanPresent = canPresent,
            Swapchain = extensions.Contains(Swapchain),
            DescriptorIndexing = is12 && f12.descriptorIndexing,
            RuntimeDescriptorArray = is12 && f12.runtimeDescriptorArray,
            PartiallyBound = is12 && f12.descriptorBindingPartiallyBound,
            SampledImageUpdateAfterBind = is12 && f12.descriptorBindingSampledImageUpdateAfterBind,
            StorageImageUpdateAfterBind = is12 && f12.descriptorBindingStorageImageUpdateAfterBind,
            StorageBufferUpdateAfterBind = is12 && f12.descriptorBindingStorageBufferUpdateAfterBind,
            SampledImageNonUniformIndexing = is12 && f12.shaderSampledImageArrayNonUniformIndexing,
            VariableDescriptorCount = is12 && f12.descriptorBindingVariableDescriptorCount,
            StorageBufferNonUniformIndexing = is12 && f12.shaderStorageBufferArrayNonUniformIndexing,
            StorageImageNonUniformIndexing = is12 && f12.shaderStorageImageArrayNonUniformIndexing,
            UpdateUnusedWhilePending = is12 && f12.descriptorBindingUpdateUnusedWhilePending,
            BufferDeviceAddress = is12 && f12.bufferDeviceAddress,
            DrawIndirectCount = is12 && f12.drawIndirectCount,
            DrawIndirectFirstInstance = features.features.drawIndirectFirstInstance,
            TimelineSemaphore = is12 && f12.timelineSemaphore,
            ScalarBlockLayout = is12 && f12.scalarBlockLayout,
            UniformBufferStandardLayout = is12 && f12.uniformBufferStandardLayout,
            DynamicRendering = is13 && f13.dynamicRendering,
            Synchronization2 = is13 && f13.synchronization2,
            Maintenance4 = is13 && f13.maintenance4,
            MeshShader = mesh && meshFeatures.taskShader && meshFeatures.meshShader,
            AccelerationStructure = accel && accelFeatures.accelerationStructure,
            RayQuery = rayQuery && rayQueryFeatures.rayQuery,
            RayTracingPipeline = rtPipeline && rtFeatures.rayTracingPipeline,
            FragmentShadingRate = vrsUsable,
            ShadingRateTexelMinimum = vrsUsable ? Math.Max(vrsProps.minFragmentShadingRateAttachmentTexelSize.width, vrsProps.minFragmentShadingRateAttachmentTexelSize.height) : 0,
            ShadingRateCombinerMinMax = vrsUsable && vrsProps.fragmentShadingRateNonTrivialCombinerOps,
            ShadingRates = vrsUsable ? (uint)rates : 0,
            MemoryBudget = extensions.Contains(MemoryBudget),
            TimestampComputeAndGraphics = limits.timestampComputeAndGraphics,
            TimestampValidBits = timestampBits,
            TimestampPeriod = limits.timestampPeriod,
            MaxImageDimension2D = limits.maxImageDimension2D,
            ColorSampleCounts = (uint)limits.framebufferColorSampleCounts,
            DepthSampleCounts = (uint)limits.framebufferDepthSampleCounts,
            MaxPushConstantsSize = limits.maxPushConstantsSize,
            MaxBindlessSampledImages = is12 ? Math.Min(props12.maxDescriptorSetUpdateAfterBindSampledImages, props12.maxPerStageDescriptorUpdateAfterBindSampledImages) : 0,
            MaxBindlessStorageImages = is12 ? Math.Min(props12.maxDescriptorSetUpdateAfterBindStorageImages, props12.maxPerStageDescriptorUpdateAfterBindStorageImages) : 0,
            MaxBindlessStorageBuffers = is12 ? Math.Min(props12.maxDescriptorSetUpdateAfterBindStorageBuffers, props12.maxPerStageDescriptorUpdateAfterBindStorageBuffers) : 0,
            MaxBindlessSamplers = is12 ? Math.Min(props12.maxDescriptorSetUpdateAfterBindSamplers, props12.maxPerStageDescriptorUpdateAfterBindSamplers) : 0,
            MaxBindlessResources = is12 ? props12.maxPerStageUpdateAfterBindResources : 0,
            MaxMeshOutputVertices = mesh ? meshProps.maxMeshOutputVertices : 0,
            MaxMeshOutputPrimitives = mesh ? meshProps.maxMeshOutputPrimitives : 0,
            RayTracingHandleSize = rtPipeline ? rtProps.shaderGroupHandleSize : 0,
            ShadingRateTexelSize = vrsUsable ? Math.Min(vrsProps.maxFragmentShadingRateAttachmentTexelSize.width, vrsProps.maxFragmentShadingRateAttachmentTexelSize.height) : 0,
        };
    }
}

using System.Numerics;
using System.Text;

namespace Yeti.Backend.Vulkan;

/// <summary>
/// The native backend's baseline (D-077 defaults; design D7): what a device must have for the native backend to run on
/// it at all. Below it the backend reports the device unsupported, and the app falls back to SDL3.
/// </summary>
internal static class VulkanBaseline
{
    /// <summary>The lowest Vulkan version the native backend runs on.</summary>
    public static readonly uint MinimumVersion = VulkanFeatureSet.MakeVersion(1, 3);

    /// <summary>
    /// What <paramref name="device"/> lacks of the baseline, one short phrase each; empty when it meets it.
    /// <paramref name="present"/> adds the swapchain and presenting to the window's surface.
    /// </summary>
    public static List<string> Missing(VulkanFeatureSet device, bool present)
    {
        var missing = new List<string>();
        if (device.ApiVersion < MinimumVersion) missing.Add($"Vulkan 1.3 (it has {device.VersionText})");
        if (device.GraphicsQueueFamily < 0) missing.Add("a graphics and compute queue");
        if (present && !device.Swapchain) missing.Add("VK_KHR_swapchain");
        if (present && !device.CanPresent) missing.Add("presenting to the window");
        if (!device.DynamicRendering) missing.Add("dynamicRendering");
        if (!device.Synchronization2) missing.Add("synchronization2");
        if (!device.TimelineSemaphore) missing.Add("timelineSemaphore");
        if (!device.Maintenance4) missing.Add("maintenance4");
        if (!VulkanCaps.HasBindless(device))
            missing.Add("descriptor indexing (runtime arrays, partially bound, update-after-bind, non-uniform indexing)");
        if (!device.BufferDeviceAddress) missing.Add("bufferDeviceAddress");
        if (!device.DrawIndirectCount) missing.Add("drawIndirectCount");
        if (!device.UniformBufferStandardLayout) missing.Add("uniformBufferStandardLayout");
        return missing;
    }

    /// <summary>Whether <paramref name="device"/> meets the baseline.</summary>
    public static bool Meets(VulkanFeatureSet device, bool present) => Missing(device, present).Count == 0;
}

/// <summary>
/// The native device's capability flags (design D4's <c>GpuCaps2</c> table), probed at device creation. Everything in
/// the baseline is always on for a native device; the rest are optional and turn features on or off.
/// </summary>
[Flags]
internal enum NativeCaps
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>Descriptor indexing at the design D4 level: the global bindless heap (baseline).</summary>
    Bindless = 1 << 0,

    /// <summary><c>bufferDeviceAddress</c> (baseline).</summary>
    DeviceAddress = 1 << 1,

    /// <summary>Vulkan 1.2 <c>drawIndirectCount</c> (baseline).</summary>
    DrawIndirectCount = 1 << 2,

    /// <summary><c>VK_EXT_mesh_shader</c>, task and mesh.</summary>
    MeshShaders = 1 << 3,

    /// <summary><c>VK_KHR_acceleration_structure</c> + <c>VK_KHR_ray_query</c>.</summary>
    RayQuery = 1 << 4,

    /// <summary>Ray query's requirements plus <c>VK_KHR_ray_tracing_pipeline</c>.</summary>
    RayTracingPipeline = 1 << 5,

    /// <summary><c>VK_KHR_fragment_shading_rate</c> with a shading-rate attachment.</summary>
    VariableRateShading = 1 << 6,

    /// <summary><c>timestampComputeAndGraphics</c> and timestamp bits on the graphics queue.</summary>
    Timestamps = 1 << 7,

    /// <summary><c>VK_EXT_memory_budget</c>, through VMA's budget queries.</summary>
    MemoryBudget = 1 << 8,

    /// <summary><c>drawIndirectFirstInstance</c> (M23b B5a).</summary>
    IndirectFirstInstance = 1 << 9,
}

/// <summary>
/// What a native device can do (design D4: <c>GpuCaps2</c>): the flags and the real limits, where SDL3 had to guess
/// (8192 textures). Derived from a <see cref="VulkanFeatureSet"/> by <see cref="From"/>, so tests feed it by hand.
/// </summary>
/// <param name="Flags">The capability flags.</param>
/// <param name="MaxTextureSize">The largest 2D texture edge (<c>maxImageDimension2D</c>).</param>
/// <param name="MaxMsaa">The highest sample count usable for both colour and depth targets.</param>
/// <param name="TimestampPeriod">Nanoseconds per timestamp tick (0 without timestamps).</param>
/// <param name="TimestampValidBits">The graphics queue's valid timestamp bits (0 without timestamps).</param>
/// <param name="MaxPushConstantBytes">The push-constant limit (the contract uses the guaranteed 128).</param>
/// <param name="MaxBindlessTextures">How many sampled images the bindless heap may hold.</param>
/// <param name="MaxMeshOutputVertices">Per mesh workgroup (0 without mesh shaders).</param>
/// <param name="MaxMeshOutputPrimitives">Per mesh workgroup (0 without mesh shaders).</param>
/// <param name="RayTracingHandleSize">The shader group handle size (0 without RT pipelines).</param>
/// <param name="ShadingRateTexelSize">
/// The shading-rate attachment texel edge the device uses (M23b B4: 16 clamped to the device's range; 0 without VRS).
/// </param>
/// <param name="DeviceLocalBytes">The largest device-local heap.</param>
/// <param name="ShadingRates">The fragment sizes supported at one sample (M23b B4).</param>
/// <param name="ShadingRateMinMax">MIN and MAX shading-rate combiners (M23b B4).</param>
internal readonly record struct VulkanCaps(
    NativeCaps Flags, int MaxTextureSize, int MaxMsaa, float TimestampPeriod, int TimestampValidBits, int MaxPushConstantBytes,
    int MaxBindlessTextures, int MaxMeshOutputVertices, int MaxMeshOutputPrimitives, int RayTracingHandleSize, int ShadingRateTexelSize,
    ulong DeviceLocalBytes, ShadingRateSet ShadingRates = ShadingRateSet.None, bool ShadingRateMinMax = false)
{
    /// <summary>Whether every flag in <paramref name="caps"/> is set.</summary>
    public bool Has(NativeCaps caps) => (Flags & caps) == caps;

    /// <summary>The caps of <paramref name="device"/>: the baseline flags when it meets the baseline, plus each optional one it has.</summary>
    public static VulkanCaps From(VulkanFeatureSet device)
    {
        var flags = NativeCaps.None;
        if (HasBindless(device)) flags |= NativeCaps.Bindless;
        if (device.BufferDeviceAddress) flags |= NativeCaps.DeviceAddress;
        if (device.DrawIndirectCount) flags |= NativeCaps.DrawIndirectCount;
        if (device.DrawIndirectFirstInstance) flags |= NativeCaps.IndirectFirstInstance;
        if (device.MeshShader) flags |= NativeCaps.MeshShaders;
        // Both RT flags need acceleration structures, and AS building needs device addresses.
        var accel = device.AccelerationStructure && device.BufferDeviceAddress;
        if (accel && device.RayQuery) flags |= NativeCaps.RayQuery;
        if (accel && device.RayTracingPipeline) flags |= NativeCaps.RayTracingPipeline;
        var texel = ShadingRateTexel(device.ShadingRateTexelMinimum, device.ShadingRateTexelSize);
        if (device.FragmentShadingRate && texel > 0) flags |= NativeCaps.VariableRateShading;
        var vrs = (flags & NativeCaps.VariableRateShading) != 0;
        var timestamps = device.TimestampComputeAndGraphics && device.TimestampValidBits > 0 && device.TimestampPeriod > 0;
        if (timestamps) flags |= NativeCaps.Timestamps;
        if (device.MemoryBudget) flags |= NativeCaps.MemoryBudget;
        return new VulkanCaps(flags, (int)device.MaxImageDimension2D, MaxSamples(device.ColorSampleCounts & device.DepthSampleCounts),
            timestamps ? device.TimestampPeriod : 0, timestamps ? (int)device.TimestampValidBits : 0, (int)device.MaxPushConstantsSize,
            (int)Math.Min(device.MaxBindlessSampledImages, int.MaxValue), (int)device.MaxMeshOutputVertices, (int)device.MaxMeshOutputPrimitives,
            (int)device.RayTracingHandleSize, vrs ? texel : 0, device.DeviceLocalBytes,
            vrs ? (ShadingRateSet)(device.ShadingRates == 0 ? (uint)ShadingRateSet.All : device.ShadingRates & (uint)ShadingRateSet.All) | ShadingRateSet.Rate1x1 : ShadingRateSet.None,
            vrs && device.ShadingRateCombinerMinMax);
    }

    /// <summary>
    /// M23b B4: the shading-rate texel edge to use with a device's range [<paramref name="minimum"/>, <paramref name="maximum"/>]
    /// (minimum 0: unknown, the maximum alone): 16, clamped to the range, as a power of two; 0 when the range is below 8 (the
    /// rate kernel's workgroup covers 8×8 pixels at least).
    /// </summary>
    internal static int ShadingRateTexel(uint minimum, uint maximum)
    {
        if (maximum < 8) return 0;
        var lo = minimum == 0 ? maximum : minimum;
        var texel = (int)Math.Clamp(16u, Math.Max(lo, 8u), maximum);
        return System.Numerics.BitOperations.IsPow2(texel) ? texel : (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)texel);
    }

    /// <summary>
    /// Descriptor indexing at the design D4 level (the bindless heap, M23 A5): the <c>descriptorIndexing</c> umbrella
    /// feature the device enables, runtime arrays, partially bound,
    /// update-after-bind for sampled images (and samplers), storage images and storage buffers, updates of unused
    /// descriptors while earlier frames are pending, and non-uniform indexing of sampled images, storage images and
    /// storage buffers. Every baseline GPU class (Turing, RDNA, Xe) and lavapipe has all of them.
    /// </summary>
    public static bool HasBindless(VulkanFeatureSet device) =>
        device.DescriptorIndexing && device.RuntimeDescriptorArray && device.PartiallyBound && device.SampledImageUpdateAfterBind && device.StorageImageUpdateAfterBind
        && device.StorageBufferUpdateAfterBind && device.UpdateUnusedWhilePending && device.SampledImageNonUniformIndexing
        && device.StorageBufferNonUniformIndexing && device.StorageImageNonUniformIndexing;

    /// <summary>The highest sample count in a <c>VkSampleCountFlags</c> mask (1 for an empty mask).</summary>
    internal static int MaxSamples(uint mask) => mask == 0 ? 1 : 1 << (31 - BitOperations.LeadingZeroCount(mask));

    /// <summary>The flags as text, such as <c>Bindless, DeviceAddress, Timestamps</c>, for logs and the self-test.</summary>
    public string FlagsText()
    {
        if (Flags == NativeCaps.None) return "none";
        var text = new StringBuilder();
        foreach (var flag in Enum.GetValues<NativeCaps>())
        {
            if (flag == NativeCaps.None || (Flags & flag) == 0) continue;
            if (text.Length > 0) text.Append(", ");
            text.Append(flag);
        }
        return text.ToString();
    }
}

/// <summary>
/// Picks the physical device (design D7): among the devices that meet the baseline, a discrete GPU first, then an
/// integrated one, a virtual one, a CPU rasterizer; ties go to the bigger device-local heap, then to the enumeration
/// order. <c>YETI_GPU</c> overrides the pick with an index or part of a device's name, when that device meets the baseline.
/// </summary>
internal static class DevicePicker
{
    /// <summary>The environment variable that names the GPU to use: an index into Vulkan's device list, or part of a name.</summary>
    public const string Variable = "YETI_GPU";

    /// <summary>The pick.</summary>
    /// <param name="Index">The chosen device's index, or -1 when no device meets the baseline.</param>
    /// <param name="Reason">Why: the rule that chose it, or, with no device, what each one lacks.</param>
    public readonly record struct Choice(int Index, string Reason);

    /// <summary>Chooses among <paramref name="devices"/> (in Vulkan's enumeration order).</summary>
    /// <param name="devices">Every physical device.</param>
    /// <param name="present">Whether the device must present to the window.</param>
    /// <param name="preferred">The <see cref="Variable"/> value, or null.</param>
    public static Choice Pick(IReadOnlyList<VulkanFeatureSet> devices, bool present, string? preferred)
    {
        if (devices.Count == 0) return new Choice(-1, "Vulkan lists no physical device");
        var note = "";
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            var match = Find(devices, preferred.Trim());
            if (match < 0) note = $"{Variable}={preferred} matches no device; ";
            else if (!VulkanBaseline.Meets(devices[match], present))
                note = $"{Variable}={preferred} names {devices[match].Name}, below the baseline ({string.Join(", ", VulkanBaseline.Missing(devices[match], present))}); ";
            else return new Choice(match, $"{Variable}={preferred}");
        }

        var best = -1;
        for (var i = 0; i < devices.Count; i++)
        {
            if (!VulkanBaseline.Meets(devices[i], present)) continue;
            if (best < 0 || Better(devices[i], devices[best])) best = i;
        }
        if (best >= 0) return new Choice(best, note + $"the best {Describe(devices[best].Kind)} GPU that meets the baseline");

        var reasons = new StringBuilder(note);
        for (var i = 0; i < devices.Count; i++)
        {
            if (i > 0) reasons.Append("; ");
            reasons.Append(devices[i].Name).Append(" lacks ").Append(string.Join(", ", VulkanBaseline.Missing(devices[i], present)));
        }
        return new Choice(-1, reasons.ToString());
    }

    private static bool Better(VulkanFeatureSet a, VulkanFeatureSet b) =>
        a.Kind != b.Kind ? a.Kind > b.Kind : a.DeviceLocalBytes > b.DeviceLocalBytes;

    /// <summary>The device <paramref name="preferred"/> names: a whole-number index, else the first name containing it (any case).</summary>
    private static int Find(IReadOnlyList<VulkanFeatureSet> devices, string preferred)
    {
        if (int.TryParse(preferred, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index))
            return index < devices.Count ? index : -1;
        for (var i = 0; i < devices.Count; i++)
            if (devices[i].Name.Contains(preferred, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    private static string Describe(GpuKind kind) => kind switch
    {
        GpuKind.Discrete => "discrete",
        GpuKind.Integrated => "integrated",
        GpuKind.Virtual => "virtual",
        GpuKind.Cpu => "software (CPU)",
        _ => "other",
    };
}

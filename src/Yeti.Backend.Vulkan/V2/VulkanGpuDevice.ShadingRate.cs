using Vortice.Vulkan;

namespace Yeti.Backend.Vulkan;

/// <summary>
/// Variable-rate shading on the native device (M23b B4, D-077; <c>VK_KHR_fragment_shading_rate</c>): a graph render pass
/// may attach a shading-rate image (<see cref="GraphRenderPass.ShadingRate"/>), and every graphics pipeline takes its rate
/// as dynamic state, set at the start of each pass (1×1, the image's rate where there is one) and by
/// <see cref="SetShadingRate"/>. The first combiner always keeps the draw's rate (no primitive rates); the second combines
/// it with the image (<see cref="ShadingRates.Effective"/>).
/// </summary>
internal sealed unsafe partial class VulkanGpuDevice
{
    private NativeTexture? _passRates; // the open pass's shading-rate image (graph passes only)
    private ShadingRate _rate;
    private ShadingRateCombiner _rateCombiner = ShadingRateCombiner.Max;

    /// <summary>Whether VRS is on (the device enabled the extension, and every pipeline has the dynamic rate).</summary>
    private bool VrsOn => Caps2.Has(GpuFeatures2.VariableRateShading);

    /// <inheritdoc cref="ICommandListV2.SetShadingRate" />
    public void SetShadingRate(ShadingRate rate, ShadingRateCombiner combiner = ShadingRateCombiner.Max)
    {
        if (!_inPass) throw new InvalidOperationException("SetShadingRate outside a render pass.");
        if (!VrsOn) return;
        (_rate, _rateCombiner) = (rate, combiner);
        if (_begun) ApplyShadingRate();
    }

    /// <summary>A pass starts at 1×1, combined with the pass's image by MAX (its rate).</summary>
    private void ResetShadingRate()
    {
        (_rate, _rateCombiner) = (ShadingRate.Rate1x1, ShadingRateCombiner.Max);
        ApplyShadingRate();
    }

    /// <summary>Records the current rate (<c>vkCmdSetFragmentShadingRateKHR</c>); the pass must have begun on the GPU.</summary>
    private void ApplyShadingRate()
    {
        if (!VrsOn) return;
        var (w, h) = _rate.Size();
        var size = new VkExtent2D((uint)w, (uint)h);
        var ops = stackalloc VkFragmentShadingRateCombinerOpKHR[2];
        ops[0] = VkFragmentShadingRateCombinerOpKHR.Keep;
        ops[1] = ShadingRates.Effective(_rateCombiner, _passRates != null, Caps2.ShadingRateMinMax) switch
        {
            ShadingRateCombiner.Replace => VkFragmentShadingRateCombinerOpKHR.Replace,
            ShadingRateCombiner.Min => VkFragmentShadingRateCombinerOpKHR.Min,
            ShadingRateCombiner.Max => VkFragmentShadingRateCombinerOpKHR.Max,
            _ => VkFragmentShadingRateCombinerOpKHR.Keep,
        };
        _api.vkCmdSetFragmentShadingRateKHR(_cmd, &size, ops);
    }
}

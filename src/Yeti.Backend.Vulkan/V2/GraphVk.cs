using Vortice.Vulkan;

namespace Yeti.Backend.Vulkan;

/// <summary>
/// The render graph's backend-agnostic synchronization (<see cref="GraphStage"/>, <see cref="GraphAccess"/>,
/// <see cref="GraphLayout"/>) as synchronization2 flags and image layouts: one to one, so the graph's barriers are
/// exactly what the native device records.
/// </summary>
internal static class GraphVk
{
    /// <summary>
    /// The synchronization2 stages of <paramref name="stage"/>; with <paramref name="meshShaders"/> (M23 A7) the vertex
    /// shader stage also covers the task and mesh shaders, which read the same heap resources in mesh-shader draws.
    /// </summary>
    public static VkPipelineStageFlags2 Stage(GraphStage stage, bool meshShaders = false)
    {
        if ((stage & GraphStage.AllCommands) != 0) return VkPipelineStageFlags2.AllCommands;
        var flags = VkPipelineStageFlags2.None;
        if ((stage & GraphStage.DrawIndirect) != 0) flags |= VkPipelineStageFlags2.DrawIndirect;
        if ((stage & GraphStage.VertexInput) != 0) flags |= VkPipelineStageFlags2.VertexInput;
        if ((stage & GraphStage.VertexShader) != 0)
            flags |= VkPipelineStageFlags2.VertexShader | (meshShaders ? VkPipelineStageFlags2.TaskShaderEXT | VkPipelineStageFlags2.MeshShaderEXT : 0);
        if ((stage & GraphStage.FragmentShader) != 0) flags |= VkPipelineStageFlags2.FragmentShader;
        if ((stage & GraphStage.EarlyFragmentTests) != 0) flags |= VkPipelineStageFlags2.EarlyFragmentTests;
        if ((stage & GraphStage.LateFragmentTests) != 0) flags |= VkPipelineStageFlags2.LateFragmentTests;
        if ((stage & GraphStage.ColorAttachmentOutput) != 0) flags |= VkPipelineStageFlags2.ColorAttachmentOutput;
        if ((stage & GraphStage.ComputeShader) != 0) flags |= VkPipelineStageFlags2.ComputeShader;
        if ((stage & GraphStage.Transfer) != 0) flags |= VkPipelineStageFlags2.AllTransfer;
        if ((stage & GraphStage.AccelerationStructureBuild) != 0) flags |= VkPipelineStageFlags2.AccelerationStructureBuildKHR;
        if ((stage & GraphStage.FragmentShadingRateAttachment) != 0) flags |= VkPipelineStageFlags2.FragmentShadingRateAttachmentKHR;
        return flags;
    }

    /// <summary>The synchronization2 accesses of <paramref name="access"/>.</summary>
    public static VkAccessFlags2 Access(GraphAccess access)
    {
        var flags = VkAccessFlags2.None;
        if ((access & GraphAccess.IndirectRead) != 0) flags |= VkAccessFlags2.IndirectCommandRead;
        if ((access & GraphAccess.IndexRead) != 0) flags |= VkAccessFlags2.IndexRead;
        if ((access & GraphAccess.VertexAttributeRead) != 0) flags |= VkAccessFlags2.VertexAttributeRead;
        if ((access & GraphAccess.UniformRead) != 0) flags |= VkAccessFlags2.UniformRead;
        if ((access & GraphAccess.ShaderSampledRead) != 0) flags |= VkAccessFlags2.ShaderSampledRead;
        if ((access & GraphAccess.ShaderStorageRead) != 0) flags |= VkAccessFlags2.ShaderStorageRead;
        if ((access & GraphAccess.ShaderStorageWrite) != 0) flags |= VkAccessFlags2.ShaderStorageWrite;
        if ((access & GraphAccess.ColorAttachmentRead) != 0) flags |= VkAccessFlags2.ColorAttachmentRead;
        if ((access & GraphAccess.ColorAttachmentWrite) != 0) flags |= VkAccessFlags2.ColorAttachmentWrite;
        if ((access & GraphAccess.DepthStencilRead) != 0) flags |= VkAccessFlags2.DepthStencilAttachmentRead;
        if ((access & GraphAccess.DepthStencilWrite) != 0) flags |= VkAccessFlags2.DepthStencilAttachmentWrite;
        if ((access & GraphAccess.TransferRead) != 0) flags |= VkAccessFlags2.TransferRead;
        if ((access & GraphAccess.TransferWrite) != 0) flags |= VkAccessFlags2.TransferWrite;
        if ((access & GraphAccess.MemoryRead) != 0) flags |= VkAccessFlags2.MemoryRead;
        if ((access & GraphAccess.MemoryWrite) != 0) flags |= VkAccessFlags2.MemoryWrite;
        if ((access & GraphAccess.AccelerationStructureRead) != 0) flags |= VkAccessFlags2.AccelerationStructureReadKHR;
        if ((access & GraphAccess.AccelerationStructureWrite) != 0) flags |= VkAccessFlags2.AccelerationStructureWriteKHR;
        if ((access & GraphAccess.ShaderRead) != 0) flags |= VkAccessFlags2.ShaderRead;
        if ((access & GraphAccess.FragmentShadingRateAttachmentRead) != 0) flags |= VkAccessFlags2.FragmentShadingRateAttachmentReadKHR;
        return flags;
    }

    /// <summary>The image layout of <paramref name="layout"/>.</summary>
    public static VkImageLayout Layout(GraphLayout layout) => layout switch
    {
        GraphLayout.General => VkImageLayout.General,
        GraphLayout.ColorAttachment => VkImageLayout.ColorAttachmentOptimal,
        GraphLayout.DepthAttachment => VkImageLayout.DepthStencilAttachmentOptimal,
        GraphLayout.DepthReadOnly => VkImageLayout.DepthStencilReadOnlyOptimal,
        GraphLayout.ShaderReadOnly => VkImageLayout.ShaderReadOnlyOptimal,
        GraphLayout.TransferSource => VkImageLayout.TransferSrcOptimal,
        GraphLayout.TransferDestination => VkImageLayout.TransferDstOptimal,
        GraphLayout.Present => VkImageLayout.PresentSrcKHR,
        GraphLayout.ShadingRateAttachment => VkImageLayout.FragmentShadingRateAttachmentOptimalKHR,
        _ => VkImageLayout.Undefined,
    };

    /// <summary>
    /// The full tier's caps for a native device with <paramref name="caps"/>, <paramref name="timestamps"/> queries per frame
    /// and <paramref name="heapTextures"/> texture slots in its bindless heap.
    /// </summary>
    public static GpuCaps2 Caps(in VulkanCaps caps, int maxMsaa, int timestamps, int framesInFlight, int heapTextures = 0)
    {
        var features = GpuFeatures2.Compute | GpuFeatures2.StorageBuffers | GpuFeatures2.IndirectDraws | GpuFeatures2.Textures3D | GpuFeatures2.Blit
            | GpuFeatures2.DepthReadOnlySampling;
        if (caps.Has(NativeCaps.Bindless)) features |= GpuFeatures2.Bindless;
        if (caps.Has(NativeCaps.DeviceAddress)) features |= GpuFeatures2.DeviceAddress;
        if (caps.Has(NativeCaps.DrawIndirectCount)) features |= GpuFeatures2.DrawIndirectCount;
        if (caps.Has(NativeCaps.IndirectFirstInstance)) features |= GpuFeatures2.IndirectFirstInstance;
        if (caps.Has(NativeCaps.Timestamps)) features |= GpuFeatures2.Timestamps;
        if (caps.Has(NativeCaps.MeshShaders)) features |= GpuFeatures2.MeshShaders;
        if (caps.Has(NativeCaps.RayQuery)) features |= GpuFeatures2.RayQuery;
        if (caps.Has(NativeCaps.RayTracingPipeline)) features |= GpuFeatures2.RayTracingPipeline;
        if (caps.Has(NativeCaps.VariableRateShading)) features |= GpuFeatures2.VariableRateShading;
        var vrs = caps.Has(NativeCaps.VariableRateShading);
        return new GpuCaps2(GpuTier.Full, features, caps.MaxTextureSize, maxMsaa, caps.Has(NativeCaps.Timestamps) ? timestamps : 0, framesInFlight,
            PushConstants.Bytes, heapTextures, vrs ? caps.ShadingRateTexelSize : 0, vrs ? caps.ShadingRates : ShadingRateSet.None, vrs && caps.ShadingRateMinMax);
    }
}

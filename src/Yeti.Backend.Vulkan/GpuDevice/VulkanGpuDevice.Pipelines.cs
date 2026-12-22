using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vortice.Vulkan;
using Yeti.Backend.Sdl3;

namespace Yeti.Backend.Vulkan;

/// <summary>Shaders and pipelines (created through the device's persistent pipeline cache, with contract v2's one layout).</summary>
internal sealed unsafe partial class VulkanGpuDevice
{
    /// <inheritdoc />
    /// <remarks>
    /// M23b B5c part 2: the native device has no v1 drawing path. A v1 program is compiled by the SDL3 toolchain (the
    /// embedded seed, the per-user disk cache, then glslang, shared with the SDL3 backend) for its reflection only: the
    /// engine's v2 twins and user shaders' twins copy their records from the v1 program's uniform block, whose layout this
    /// gives. Its draws are skipped, with a warning (<see cref="SkippedPrograms"/>).
    /// </remarks>
    public ShaderResult CreateShader(in ShaderDesc desc)
    {
        var result = _compiler.Compile(desc);
        if (!result.Ok) return new ShaderResult(default, null, result.Log);
        var reflection = result.Program!.Reflection;
        return new ShaderResult(new GpuShader(_shaders.Add(new NativeProgram { Reflection = reflection, Name = desc.Name ?? "" })), reflection, "");
    }

    /// <inheritdoc />
    /// <remarks>As <see cref="CreateShader"/>: compiled for its reflection only (the v2 kernel twins plan their records from it); its dispatches are skipped.</remarks>
    public ShaderResult CreateComputeShader(in ComputeShaderDesc desc)
    {
        var result = _compiler.CompileCompute(desc);
        if (!result.Ok) return new ShaderResult(default, null, result.Log);
        var compute = result.Shader!;
        var program = new NativeProgram { Compute = compute, ComputeDesc = desc, Reflection = compute.Reflection, Name = desc.Name ?? "" };
        return new ShaderResult(new GpuShader(_shaders.Add(program)), compute.Reflection, "");
    }

    /// <summary>The fragment module of a v2 program, with what <see cref="FragmentModule"/> needs to make variants of it.</summary>
    private void SetFragment(NativeProgram program, byte[] code)
    {
        program.Fragment = CreateModule(code);
        program.FragmentCode = code;
        program.FragmentOutputCount = FragmentOutputs.Count(MemoryMarshal.Cast<byte, uint>(code));
    }

    /// <summary>
    /// The fragment module for a pipeline with <paramref name="colorCount"/> colour attachments (M23 A7b): the program's
    /// own, or, when it writes more locations than that (the G-buffer-lite outputs in passes without the G-buffer), a
    /// variant whose extra outputs write nowhere, made once per count (<see cref="FragmentOutputs"/>).
    /// </summary>
    private VkShaderModule FragmentModule(NativeProgram program, int colorCount)
    {
        if (colorCount >= program.FragmentOutputCount || program.FragmentCode == null || colorCount >= program.FragmentsByCount.Length) return program.Fragment;
        ref var variant = ref program.FragmentsByCount[colorCount];
        if (variant.IsNotNull) return variant;
        var pruned = FragmentOutputs.Prune(MemoryMarshal.Cast<byte, uint>(program.FragmentCode), colorCount);
        variant = pruned == null ? program.Fragment : CreateModule(MemoryMarshal.AsBytes(pruned.AsSpan()).ToArray());
        return variant;
    }

    /// <summary>
    /// A shader module from SPIR-V (the native toolchain's, whose output needs no layout repair; M23b B5c part 2 dropped
    /// <see cref="SpirvLayout.Fix(uint[])"/>, which only the SDL3 toolchain's v1 kernels needed). Load time only.
    /// </summary>
    private VkShaderModule CreateModule(byte[] code)
    {
        fixed (byte* pCode = code)
        {
            var info = new VkShaderModuleCreateInfo { codeSize = (nuint)code.Length, pCode = (uint*)pCode };
            VkShaderModule module;
            VulkanDevice.Check(_api.vkCreateShaderModule(&info, &module), "vkCreateShaderModule");
            return module;
        }
    }

    private void ReleaseProgram(NativeProgram program)
    {
        _device.Destroy(program.Vertex);
        _device.Destroy(program.Fragment);
        foreach (var variant in program.FragmentsByCount)
            if (variant.IsNotNull && variant != program.Fragment) _device.Destroy(variant);
        _device.Destroy(program.Task);
        _device.Destroy(program.Mesh);
    }

    /// <inheritdoc />
    /// <remarks>A v1 program's pipeline has no Vulkan pipeline (M23b B5c part 2): its draws are skipped.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public GpuPipeline GetPipeline(in PipelineDesc desc)
    {
        if (!_shaders.TryGet(desc.Shader.Value, out var program)) throw new ArgumentException("The pipeline's shader is not a live handle.", nameof(desc));
        if (program.Compute != null) throw new ArgumentException("GetPipeline with a compute shader: use GetComputePipeline.", nameof(desc));
        if (program.V2) throw new ArgumentException("GetPipeline with a v2 program: use GetPipeline2.", nameof(desc));
        return _pipelines.Get(desc);
    }

    /// <inheritdoc />
    /// <remarks>A v1 compute shader's pipeline has no Vulkan pipeline (M23b B5c part 2): its dispatches are skipped.</remarks>
    public GpuComputePipeline GetComputePipeline(in ComputePipelineDesc desc)
    {
        if (_computeByDesc.TryGetValue(desc, out var existing)) return existing;
        if (!_shaders.TryGet(desc.Shader.Value, out var program) || program.Compute == null)
            throw new ArgumentException("The compute pipeline's shader is not a live compute shader.", nameof(desc));
        if (!program.V2)
        {
            var none = new GpuComputePipeline(_computePipelines.Add(new NativeCompute(desc, program, default)));
            _computeByDesc.Add(desc, none);
            return none;
        }
        fixed (byte* main = "main"u8)
        {
            var info = new VkComputePipelineCreateInfo
            {
                stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = program.Vertex, pName = main },
                layout = _layout2,
            };
            VkPipeline native;
            VulkanDevice.Check(_api.vkCreateComputePipelines(_device.PipelineCache, 1, &info, &native), $"vkCreateComputePipelines ('{program.ComputeDesc.Name}')");
            var handle = new GpuComputePipeline(_computePipelines.Add(new NativeCompute(desc, program, native)));
            _computeByDesc.Add(desc, handle);
            return handle;
        }
    }

    private NativePipeline CreatePipelineRecord(PipelineDesc desc)
    {
        var record = new NativePipeline(desc, _shaders.Get(desc.Shader.Value));
        if (record.Program.V2) PipelineNative(record, Math.Max(1, desc.SampleCount)); // created now: GetPipeline2 is the warm-up point
        return record;
    }

    private void ReleasePipelineRecord(NativePipeline record)
    {
        for (var i = 0; i < record.Natives.Length; i++)
        {
            _device.Destroy(record.Natives[i]);
            record.Natives[i] = default;
        }
    }

    /// <summary>
    /// The pipeline for <paramref name="record"/> (a v2 program's) at <paramref name="samples"/> (the pass's count: window
    /// passes declare 1 but the back buffer may be multisampled), created on first use with dynamic rendering and the
    /// persistent cache. Shader inputs no stream feeds read the defaults stream (stride 0), as on SDL3.
    /// </summary>
    private VkPipeline PipelineNative(NativePipeline record, int samples)
    {
        var index = NativeFormats.SampleIndex(samples);
        if (record.Natives[index].IsNotNull) return record.Natives[index];
        var desc = record.Desc;
        var program = record.Program;
        var streams = program.MeshProgram ? VertexLayout.Empty.Streams : desc.Layout.Streams; // M23 A7: mesh programs fetch their own vertices

        const int maxLocations = 32;
        var bindings = stackalloc VkVertexInputBindingDescription[VertexLayout.MaxStreams + 1];
        var attributes = stackalloc VkVertexInputAttributeDescription[maxLocations];
        uint bindingCount = 0, attributeCount = 0;
        Span<bool> fed = stackalloc bool[maxLocations];
        // M23 A7b: only the locations the vertex shader reads get attributes (a stream may carry more, e.g. normals for a
        // depth-only program), which the validation layers report as a performance warning otherwise.
        Span<bool> consumed = stackalloc bool[maxLocations];
        foreach (var input in program.MeshProgram ? [] : program.Reflection.Inputs)
        {
            var columns = input.Location == AttributeLocations.InstanceTransform ? 4 : 1;
            for (var column = 0; column < columns; column++)
                if ((uint)(input.Location + column) < maxLocations) consumed[input.Location + column] = true;
        }
        for (var s = 0; s < streams.Count; s++)
        {
            var stream = streams[s];
            bindings[bindingCount++] = new VkVertexInputBindingDescription
            {
                binding = (uint)s, stride = (uint)stream.Stride, inputRate = stream.PerInstance ? VkVertexInputRate.Instance : VkVertexInputRate.Vertex,
            };
            foreach (var a in stream.Attributes)
            {
                if ((uint)a.Location >= maxLocations || fed[a.Location] || !consumed[a.Location]) continue;
                attributes[attributeCount++] = new VkVertexInputAttributeDescription
                {
                    location = (uint)a.Location, binding = (uint)s, format = NativeFormats.Vertex(a.Format), offset = (uint)a.Offset,
                };
                fed[a.Location] = true;
            }
        }
        var defaultsSlot = streams.Count;
        var usesDefaults = false;
        foreach (var input in program.MeshProgram ? [] : program.Reflection.Inputs)
        {
            if ((uint)input.Location >= maxLocations || fed[input.Location]) continue;
            var integer = input.Name is "vertexBoneIndices" or "vertexBoneIds"; // uvec4 inputs (Sdl3ShaderRewrites)
            // A mat4 input takes four locations, each needing an attribute (VUID-...-Input-07904); the engine's one matrix
            // input is the instance transform at 10..13 (AttributeLocations), fed column by column, as on SDL3.
            var columns = input.Location == AttributeLocations.InstanceTransform ? 4 : 1;
            for (var column = 0; column < columns; column++)
            {
                var location = input.Location + column;
                if ((uint)location >= maxLocations || fed[location]) continue;
                attributes[attributeCount++] = new VkVertexInputAttributeDescription
                {
                    location = (uint)location,
                    binding = (uint)defaultsSlot,
                    format = integer ? VkFormat.R32G32B32A32Uint : VkFormat.R32G32B32A32Sfloat,
                    offset = integer ? 16u : location == AttributeLocations.Color ? 32u : 0u, // see the defaults buffer
                };
                fed[location] = true;
                usesDefaults = true;
            }
        }
        if (usesDefaults)
        {
            bindings[bindingCount++] = new VkVertexInputBindingDescription { binding = (uint)defaultsSlot, stride = 0, inputRate = VkVertexInputRate.Vertex };
            record.DefaultsSlot = defaultsSlot;
        }

        var colorFormats = stackalloc VkFormat[4];
        var blends = stackalloc VkPipelineColorBlendAttachmentState[4];
        uint colorCount = 0;
        foreach (var format in (ReadOnlySpan<TextureFormat>)[desc.Targets.Color0, desc.Targets.Color1, desc.Targets.Color2, desc.Targets.Color3])
        {
            if (format == TextureFormat.None) continue;
            colorFormats[colorCount] = NativeFormats.Texture(format, _depth24);
            blends[colorCount] = NativeFormats.BlendAttachment(desc.Blend, desc.ColorWrite);
            colorCount++;
        }
        var rendering = new VkPipelineRenderingCreateInfo
        {
            colorAttachmentCount = colorCount,
            pColorAttachmentFormats = colorFormats,
            depthAttachmentFormat = desc.Targets.Depth == TextureFormat.None ? VkFormat.Undefined : NativeFormats.Texture(desc.Targets.Depth, _depth24),
        };
        var vertexInput = new VkPipelineVertexInputStateCreateInfo
        {
            vertexBindingDescriptionCount = bindingCount,
            pVertexBindingDescriptions = bindings,
            vertexAttributeDescriptionCount = attributeCount,
            pVertexAttributeDescriptions = attributes,
        };
        var assembly = new VkPipelineInputAssemblyStateCreateInfo { topology = NativeFormats.Topology(desc.Primitive) };
        var viewport = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
        var rasterization = new VkPipelineRasterizationStateCreateInfo
        {
            polygonMode = VkPolygonMode.Fill,
            cullMode = NativeFormats.Cull(desc.Cull),
            frontFace = NativeFormats.FrontFace(desc.FrontCcw),
            depthClampEnable = false,
            lineWidth = 1f,
        };
        var multisample = new VkPipelineMultisampleStateCreateInfo
        {
            rasterizationSamples = NativeFormats.Samples(samples),
            alphaToCoverageEnable = desc.AlphaToCoverage && samples > 1, // M24 A1
        };
        var depth = new VkPipelineDepthStencilStateCreateInfo
        {
            depthTestEnable = desc.Depth.Test,
            depthWriteEnable = desc.Depth.Test && desc.Depth.Write, // GL writes depth only while the test is on
            // v2 programs' compares are already in the full tier's conventions (GetPipeline2's callers).
            depthCompareOp = desc.Depth.Test ? NativeFormats.Compare(desc.Depth.Compare) : VkCompareOp.Always,
        };
        var blend = new VkPipelineColorBlendStateCreateInfo { attachmentCount = colorCount, pAttachments = blends };
        // M23b B4: with VRS every pipeline takes its fragment shading rate per draw and may draw in a pass with a shading-rate image.
        var dynamicStates = stackalloc VkDynamicState[3] { VkDynamicState.Viewport, VkDynamicState.Scissor, VkDynamicState.FragmentShadingRateKHR };
        var dynamic = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = VrsOn ? 3u : 2u, pDynamicStates = dynamicStates };
        VkPipeline native;
        fixed (byte* main = "main"u8)
        {
            var stages = stackalloc VkPipelineShaderStageCreateInfo[3];
            uint stageCount = 0;
            if (program.MeshProgram)
            {
                // M23 A7: task (optional) and mesh stages instead of the vertex stage; no vertex input or input assembly.
                if (program.Task.IsNotNull) stages[stageCount++] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.TaskEXT, module = program.Task, pName = main };
                stages[stageCount++] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.MeshEXT, module = program.Mesh, pName = main };
            }
            else stages[stageCount++] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = program.Vertex, pName = main };
            stages[stageCount++] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = FragmentModule(program, (int)colorCount), pName = main };
            var info = new VkGraphicsPipelineCreateInfo
            {
                pNext = &rendering,
                stageCount = stageCount,
                pStages = stages,
                pVertexInputState = program.MeshProgram ? null : &vertexInput,
                pInputAssemblyState = program.MeshProgram ? null : &assembly,
                pViewportState = &viewport,
                pRasterizationState = &rasterization,
                pMultisampleState = &multisample,
                pDepthStencilState = &depth,
                pColorBlendState = &blend,
                pDynamicState = &dynamic,
                layout = _layout2,
                flags = VrsOn ? VkPipelineCreateFlags.RenderingFragmentShadingRateAttachmentKHR : 0,
            };
            var result = _api.vkCreateGraphicsPipelines(_device.PipelineCache, 1, &info, &native);
            if (result != VkResult.Success)
                throw new InvalidOperationException($"vkCreateGraphicsPipelines failed: {result} ({desc.Primitive}, {desc.Targets}, {samples}x)");
        }
        return record.Natives[index] = native;
    }
}

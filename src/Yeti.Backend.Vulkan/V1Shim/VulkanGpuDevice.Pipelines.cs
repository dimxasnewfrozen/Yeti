using System.Runtime.CompilerServices;
using Vortice.Vulkan;
using Yeti.Backend.Sdl3;

namespace Yeti.Backend.Vulkan;

/// <summary>Shaders, descriptor and pipeline layouts, and pipelines (created through the device's persistent pipeline cache).</summary>
internal sealed unsafe partial class VulkanGpuDevice
{
    /// <inheritdoc />
    /// <remarks>
    /// The SDL3 toolchain (<see cref="Sdl3ShaderCompiler"/>): the embedded seed, then the per-user disk cache, then glslang,
    /// exactly as on SDL3, so both backends share compiled programs; then one shader module per stage, and the layouts
    /// for SDL's set convention.
    /// </remarks>
    public ShaderResult CreateShader(in ShaderDesc desc)
    {
        var result = _compiler.Compile(desc);
        if (!result.Ok) return new ShaderResult(default, null, result.Log);
        var compiled = result.Program!;
        var program = new ShimProgram
        {
            Program = compiled,
            Reflection = compiled.Reflection,
            UniformBytes = Math.Max(compiled.Vertex.UniformBytes, compiled.Fragment.UniformBytes),
            Shadow = new byte[Math.Max(16, compiled.Reflection.BlockSize)],
            Shapes = ShimLayouts.Graphics(compiled),
        };
        var flip = compiled.Reflection.Find("yetiFragCoordFlip");
        if (flip >= 0) program.FragCoordFlipOffset = compiled.Reflection.Members[flip].Offset;
        program.Vertex = CreateModule(compiled.Vertex.Code);
        program.Fragment = CreateModule(compiled.Fragment.Code);
        CreateLayouts(program);
        return new ShaderResult(new GpuShader(_shaders.Add(program)), compiled.Reflection, "");
    }

    /// <inheritdoc />
    /// <remarks>The toolchain's compute path (the disk cache, then glslang); the pipeline is made by <see cref="GetComputePipeline"/>.</remarks>
    public ShaderResult CreateComputeShader(in ComputeShaderDesc desc)
    {
        var result = _compiler.CompileCompute(desc);
        if (!result.Ok) return new ShaderResult(default, null, result.Log);
        var compute = result.Shader!;
        var program = new ShimProgram
        {
            Compute = compute,
            ComputeDesc = desc,
            Reflection = compute.Reflection,
            UniformBytes = compute.UniformBytes,
            Shadow = new byte[Math.Max(16, compute.Reflection.BlockSize)],
            Shapes = ShimLayouts.Compute(compute),
        };
        program.Vertex = CreateModule(compute.Code);
        CreateLayouts(program);
        return new ShaderResult(new GpuShader(_shaders.Add(program)), compute.Reflection, "");
    }

    private VkShaderModule CreateModule(byte[] code)
    {
        fixed (byte* words = code)
        {
            var info = new VkShaderModuleCreateInfo { codeSize = (nuint)code.Length, pCode = (uint*)words };
            VkShaderModule module;
            VulkanDevice.Check(_api.vkCreateShaderModule(&info, &module), "vkCreateShaderModule");
            return module;
        }
    }

    private void CreateLayouts(ShimProgram program)
    {
        var sets = new VkDescriptorSetLayout[program.Shapes.Length];
        for (var i = 0; i < sets.Length; i++) sets[i] = SetLayout(program.Shapes[i]);
        program.SetLayouts = sets;
        fixed (VkDescriptorSetLayout* layouts = sets)
        {
            var info = new VkPipelineLayoutCreateInfo { setLayoutCount = (uint)sets.Length, pSetLayouts = layouts };
            VkPipelineLayout layout;
            VulkanDevice.Check(_api.vkCreatePipelineLayout(&info, &layout), "vkCreatePipelineLayout");
            program.Layout = layout;
        }
    }

    /// <summary>The descriptor set layout of <paramref name="shape"/>, created on first use and shared by every program with that shape.</summary>
    private VkDescriptorSetLayout SetLayout(in SetShape shape)
    {
        if (_setLayouts.TryGetValue(shape, out var existing)) return existing;
        var count = shape.BindingCount;
        var bindings = stackalloc VkDescriptorSetLayoutBinding[Math.Max(1, count)];
        for (var i = 0; i < count; i++)
            bindings[i] = new VkDescriptorSetLayoutBinding { binding = (uint)i, descriptorType = shape.TypeOf(i), descriptorCount = 1, stageFlags = shape.Stages };
        var info = new VkDescriptorSetLayoutCreateInfo { bindingCount = (uint)count, pBindings = bindings };
        VkDescriptorSetLayout layout;
        VulkanDevice.Check(_api.vkCreateDescriptorSetLayout(&info, &layout), "vkCreateDescriptorSetLayout");
        _setLayouts.Add(shape, layout);
        return layout;
    }

    private void ReleaseProgram(ShimProgram program)
    {
        _device.Destroy(program.Vertex);
        _device.Destroy(program.Fragment);
        _device.Destroy(program.Task);
        _device.Destroy(program.Mesh);
        if (!program.V2) _device.Destroy(program.Layout); // v2 programs share contract v2's one layout
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public GpuPipeline GetPipeline(in PipelineDesc desc)
    {
        if (!_shaders.TryGet(desc.Shader.Value, out var program)) throw new ArgumentException("The pipeline's shader is not a live handle.", nameof(desc));
        if (program.Compute != null) throw new ArgumentException("GetPipeline with a compute shader: use GetComputePipeline.", nameof(desc));
        if (program.V2) throw new ArgumentException("GetPipeline with a v2 program: use GetPipeline2.", nameof(desc));
        return _pipelines.Get(desc);
    }

    /// <inheritdoc />
    public GpuComputePipeline GetComputePipeline(in ComputePipelineDesc desc)
    {
        if (_computeByDesc.TryGetValue(desc, out var existing)) return existing;
        if (!_shaders.TryGet(desc.Shader.Value, out var program) || program.Compute == null)
            throw new ArgumentException("The compute pipeline's shader is not a live compute shader.", nameof(desc));
        fixed (byte* main = "main"u8)
        {
            var info = new VkComputePipelineCreateInfo
            {
                stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = program.Vertex, pName = main },
                layout = program.Layout,
            };
            VkPipeline native;
            VulkanDevice.Check(_api.vkCreateComputePipelines(_device.PipelineCache, 1, &info, &native), $"vkCreateComputePipelines ('{program.ComputeDesc.Name}')");
            var handle = new GpuComputePipeline(_computePipelines.Add(new ShimCompute(desc, program, native)));
            _computeByDesc.Add(desc, handle);
            return handle;
        }
    }

    private ShimPipeline CreatePipelineRecord(PipelineDesc desc)
    {
        var record = new ShimPipeline(desc, _shaders.Get(desc.Shader.Value));
        PipelineNative(record, Math.Max(1, desc.SampleCount), upright: record.Program.V2); // created now: GetPipeline is the warm-up point (v2 programs draw in v2 passes only)
        return record;
    }

    private void ReleasePipelineRecord(ShimPipeline record)
    {
        for (var i = 0; i < record.Natives.Length; i++)
        {
            _device.Destroy(record.Natives[i]);
            record.Natives[i] = default;
        }
    }

    /// <summary>
    /// The pipeline for <paramref name="record"/> at <paramref name="samples"/> (the pass's count: window passes declare 1
    /// but the back buffer may be multisampled), created on first use with dynamic rendering and the persistent cache.
    /// Shader inputs no stream feeds read the defaults stream (stride 0), as on SDL3. <paramref name="upright"/>: the
    /// variant for v2 graph passes, whose viewports aren't flipped, so triangles wind the other way on screen and the front
    /// face is the opposite of v1's.
    /// </summary>
    private VkPipeline PipelineNative(ShimPipeline record, int samples, bool upright)
    {
        var index = ShimFormats.SampleIndex(samples) + (upright ? 4 : 0);
        if (record.Natives[index].IsNotNull) return record.Natives[index];
        var desc = record.Desc;
        var program = record.Program;
        var streams = program.MeshProgram ? VertexLayout.Empty.Streams : desc.Layout.Streams; // M23 A7: mesh programs fetch their own vertices

        const int maxLocations = 32;
        var bindings = stackalloc VkVertexInputBindingDescription[VertexLayout.MaxStreams + 1];
        var attributes = stackalloc VkVertexInputAttributeDescription[maxLocations];
        uint bindingCount = 0, attributeCount = 0;
        Span<bool> fed = stackalloc bool[maxLocations];
        for (var s = 0; s < streams.Count; s++)
        {
            var stream = streams[s];
            bindings[bindingCount++] = new VkVertexInputBindingDescription
            {
                binding = (uint)s, stride = (uint)stream.Stride, inputRate = stream.PerInstance ? VkVertexInputRate.Instance : VkVertexInputRate.Vertex,
            };
            foreach (var a in stream.Attributes)
            {
                if ((uint)a.Location >= maxLocations || fed[a.Location]) continue;
                attributes[attributeCount++] = new VkVertexInputAttributeDescription
                {
                    location = (uint)a.Location, binding = (uint)s, format = ShimFormats.Vertex(a.Format), offset = (uint)a.Offset,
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
            colorFormats[colorCount] = ShimFormats.Texture(format, _depth24);
            blends[colorCount] = ShimFormats.BlendAttachment(desc.Blend, desc.ColorWrite);
            colorCount++;
        }
        var rendering = new VkPipelineRenderingCreateInfo
        {
            colorAttachmentCount = colorCount,
            pColorAttachmentFormats = colorFormats,
            depthAttachmentFormat = desc.Targets.Depth == TextureFormat.None ? VkFormat.Undefined : ShimFormats.Texture(desc.Targets.Depth, _depth24),
        };
        var vertexInput = new VkPipelineVertexInputStateCreateInfo
        {
            vertexBindingDescriptionCount = bindingCount,
            pVertexBindingDescriptions = bindings,
            vertexAttributeDescriptionCount = attributeCount,
            pVertexAttributeDescriptions = attributes,
        };
        var assembly = new VkPipelineInputAssemblyStateCreateInfo { topology = ShimFormats.Topology(desc.Primitive) };
        var viewport = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
        var rasterization = new VkPipelineRasterizationStateCreateInfo
        {
            polygonMode = VkPolygonMode.Fill,
            cullMode = ShimFormats.Cull(desc.Cull),
            // FrontCcw means counter-clockwise on screen (GL's meaning). In an unflipped (v2) viewport the framebuffer is
            // Y-down, where Vulkan's counter-clockwise is clockwise on screen: both v1 SPIR-V (clip Y negated, so drawn
            // upright) and v2 programs (M23 A5, Y-down clip space) take the opposite face.
            frontFace = ShimFormats.FrontFace(desc.FrontCcw ^ upright),
            depthClampEnable = false,
            lineWidth = 1f,
        };
        var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = ShimFormats.Samples(samples) };
        var depth = new VkPipelineDepthStencilStateCreateInfo
        {
            depthTestEnable = desc.Depth.Test,
            depthWriteEnable = desc.Depth.Test && desc.Depth.Write, // GL writes depth only while the test is on
            // v1 programs get reverse-Z in every pass (A6b; D-077 A5 answer 1): the compare flips with the inverted depth
            // range; v2 programs' compares are already in the full tier's conventions (GetPipeline2's callers).
            depthCompareOp = desc.Depth.Test ? ShimFormats.DepthCompare(desc.Depth.Compare, reverseZ: Conventions.ReverseZ && !program.V2) : VkCompareOp.Always,
        };
        var blend = new VkPipelineColorBlendStateCreateInfo { attachmentCount = colorCount, pAttachments = blends };
        var dynamicStates = stackalloc VkDynamicState[2] { VkDynamicState.Viewport, VkDynamicState.Scissor };
        var dynamic = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 2, pDynamicStates = dynamicStates };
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
            stages[stageCount++] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = program.Fragment, pName = main };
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
                layout = program.Layout,
            };
            var result = _api.vkCreateGraphicsPipelines(_device.PipelineCache, 1, &info, &native);
            if (result != VkResult.Success)
                throw new InvalidOperationException($"vkCreateGraphicsPipelines failed: {result} ({desc.Primitive}, {desc.Targets}, {samples}x)");
        }
        return record.Natives[index] = native;
    }
}

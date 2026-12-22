using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
            Name = desc.Name ?? "",
        };
        var flip = compiled.Reflection.Find("yetiFragCoordFlip");
        if (flip >= 0) program.FragCoordFlipOffset = compiled.Reflection.Members[flip].Offset;
        program.Vertex = CreateModule(compiled.Vertex.Code);
        SetFragment(program, compiled.Fragment.Code);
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
            Name = desc.Name ?? "",
        };
        program.Vertex = CreateModule(compute.Code);
        CreateLayouts(program);
        return new ShaderResult(new GpuShader(_shaders.Add(program)), compute.Reflection, "");
    }

    /// <summary>The fragment module of <paramref name="program"/>, with what <see cref="FragmentModule"/> needs to make variants of it.</summary>
    private void SetFragment(ShimProgram program, byte[] code)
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
    private VkShaderModule FragmentModule(ShimProgram program, int colorCount)
    {
        if (colorCount >= program.FragmentOutputCount || program.FragmentCode == null || colorCount >= program.FragmentsByCount.Length) return program.Fragment;
        ref var variant = ref program.FragmentsByCount[colorCount];
        if (variant.IsNotNull) return variant;
        var pruned = FragmentOutputs.Prune(MemoryMarshal.Cast<byte, uint>(program.FragmentCode), colorCount);
        variant = pruned == null ? program.Fragment : CreateModule(MemoryMarshal.AsBytes(pruned.AsSpan()).ToArray());
        return variant;
    }

    /// <summary>
    /// A shader module from SPIR-V. M23 A7b: arrays glslang gave a block's explicit layout in storage that may not have one
    /// (shared memory in v1 kernels from the SDL3 toolchain, which SDL3 hands to its driver as they are) are repaired first
    /// (<see cref="SpirvLayout.Fix(uint[])"/>; the native toolchain's own output already is), so the validation layers'
    /// spirv-val accepts every module. Load time only.
    /// </summary>
    private VkShaderModule CreateModule(byte[] code)
    {
        var words = SpirvLayout.Fix(MemoryMarshal.Cast<byte, uint>(code).ToArray());
        fixed (uint* pCode = words)
        {
            var info = new VkShaderModuleCreateInfo { codeSize = (nuint)(words.Length * 4), pCode = pCode };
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
        foreach (var variant in program.FragmentsByCount)
            if (variant.IsNotNull && variant != program.Fragment) _device.Destroy(variant);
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
                layout = program.Layout,
                flags = VrsOn ? VkPipelineCreateFlags.RenderingFragmentShadingRateAttachmentKHR : 0,
            };
            var result = _api.vkCreateGraphicsPipelines(_device.PipelineCache, 1, &info, &native);
            if (result != VkResult.Success)
                throw new InvalidOperationException($"vkCreateGraphicsPipelines failed: {result} ({desc.Primitive}, {desc.Targets}, {samples}x)");
        }
        return record.Natives[index] = native;
    }
}

using System.Runtime.InteropServices;
using Vortice.SPIRV;
using Vortice.SpirvCross;
using static Vortice.SpirvCross.SpirvCrossApi;

namespace Yeti.Backend.Sdl3;

/// <summary>A sampler a stage declares: its SPIR-V name and where its set and binding literals are in the words.</summary>
/// <param name="Name">The name in the SPIR-V (a split array element is <c>name_k</c>).</param>
/// <param name="SetWord">The word index of its <c>DescriptorSet</c> literal.</param>
/// <param name="BindingWord">The word index of its <c>Binding</c> literal.</param>
internal readonly record struct SpirvSampler(string Name, int SetWord, int BindingWord);

/// <summary>
/// A storage buffer or image a stage statically uses: its name, the slot its <c>layout(binding = N)</c> gave, whether
/// it is written (no <c>NonWritable</c> decoration; a read-only image is a separate sampled image, never written), and
/// where its set and binding literals are in the words.
/// </summary>
internal readonly record struct SpirvStorage(string Name, int Binding, bool Texture, bool Writable, int SetWord, int BindingWord);

/// <summary>
/// A descriptor a stage statically uses, with its set and binding as the source declared them (the native
/// toolchain checks contract v2's fixed layout with these; the SDL3 toolchain patches its own).
/// </summary>
/// <param name="Name">The variable's name (a block's instance or type name).</param>
/// <param name="Kind">What it is.</param>
/// <param name="Set">Its <c>DescriptorSet</c>.</param>
/// <param name="Binding">Its <c>Binding</c>.</param>
internal readonly record struct SpirvBinding(string Name, ResourceType Kind, int Set, int Binding);

/// <summary>A stage input or output and its location.</summary>
internal readonly record struct SpirvVariable(string Name, int Location);

/// <summary>
/// What SPIRV-Cross reports about the resources one stage's SPIR-V statically uses (docs/design/sdl3-backend.md 2.6, 2.7): the default uniform block
/// (members with offsets and strides, declared size, the active byte range, where its set and binding literals are),
/// the samplers, and the stage inputs and outputs with their locations.
/// </summary>
internal sealed class SpirvStageInfo
{
    /// <summary>The block's members (types Yeti can write; others still count in <see cref="BlockSize"/>).</summary>
    public List<UniformMember> Members { get; } = [];

    /// <summary>The block's declared size in bytes; 0 without a block.</summary>
    public int BlockSize { get; set; }

    /// <summary>The end of the last byte range the stage reads in the block; 0 if none.</summary>
    public int ActiveBytes { get; set; }

    /// <summary>The word index of the block's DescriptorSet literal; -1 without a block.</summary>
    public int BlockSetWord { get; set; } = -1;

    /// <summary>The word index of the block's Binding literal; -1 without a block.</summary>
    public int BlockBindingWord { get; set; } = -1;

    /// <summary>The number of uniform blocks found (the toolchain expects at most one).</summary>
    public int BlockCount { get; set; }

    /// <summary>Block members of types Yeti can't write (structs, <c>mat2</c>, ...): left out of the reflection, as GL leaves them unsettable.</summary>
    public List<string> Unsupported { get; } = [];

    /// <summary>Resources SDL3 programs can't use (separate samplers, texel buffers, read-only storage images), by name.</summary>
    public List<string> UnsupportedResources { get; } = [];

    /// <summary>The storage buffers and images: buffers, then separate images (read-only storage textures), then storage images.</summary>
    public List<SpirvStorage> Storage { get; } = [];

    /// <summary>A compute stage's workgroup size (<c>LocalSize</c>); (0, 0, 0) for other stages.</summary>
    public (int X, int Y, int Z) WorkgroupSize { get; set; }

    /// <summary>The samplers, in SPIR-V order.</summary>
    public List<SpirvSampler> Samplers { get; } = [];

    /// <summary>Every descriptor the stage statically uses, with its declared set and binding.</summary>
    public List<SpirvBinding> Bindings { get; } = [];

    /// <summary>The bytes of the push-constant block the stage declares (its declared size), 0 without one.</summary>
    public int PushConstantBytes { get; set; }

    /// <summary>The stage inputs.</summary>
    public List<SpirvVariable> Inputs { get; } = [];

    /// <summary>The stage outputs.</summary>
    public List<SpirvVariable> Outputs { get; } = [];
}

/// <summary>SPIR-V reflection through SPIRV-Cross's C API (Vortice.SpirvCross), reflection only (no cross-compiling).</summary>
internal static unsafe class SpirvReflector
{
    /// <summary>Reflects one stage's SPIR-V words.</summary>
    /// <exception cref="InvalidDataException">SPIRV-Cross can't parse the words.</exception>
    public static SpirvStageInfo Reflect(uint[] words)
    {
        var info = new SpirvStageInfo();
        spvc_context context;
        Check(spvc_context_create(&context), "create a context");
        try
        {
            spvc_parsed_ir ir;
            fixed (uint* p = words)
                Check(spvc_context_parse_spirv(context, p, (nuint)words.Length, &ir), "parse the SPIR-V", context);
            spvc_compiler compiler;
            Check(spvc_context_create_compiler(context, Vortice.SpirvCross.Backend.None, ir, CaptureMode.TakeOwnership, &compiler), "create a reflection compiler", context);
            // Only what the entry point statically uses, as GL reports active uniforms and inputs: a declared but
            // unused sampler takes no slot, and Vulkan ignores resources a stage doesn't use.
            spvc_set active;
            Check(spvc_compiler_get_active_interface_variables(compiler, &active), "find the active variables", context);
            spvc_resources resources;
            Check(spvc_compiler_create_shader_resources_for_active_variables(compiler, &resources, active), "list the resources", context);

            var blocks = spvc_resources_get_resource_list_for_type(resources, ResourceType.UniformBuffer);
            info.BlockCount = blocks.Length;
            if (blocks.Length > 0) ReflectBlock(compiler, blocks[0], info);

            foreach (var s in spvc_resources_get_resource_list_for_type(resources, ResourceType.SampledImage))
                info.Samplers.Add(new SpirvSampler(NameOf(s), Offset(compiler, s.id, SpvDecoration.DescriptorSet), Offset(compiler, s.id, SpvDecoration.Binding)));
            // Inputs are the exception: Vulkan needs a vertex attribute for every input the entry point declares, used or
            // not (VUID-VkGraphicsPipelineCreateInfo-Input-07904, caught by lavapipe on an unused instanceColor), so the
            // device's defaults stream must see all of them.
            spvc_resources all;
            Check(spvc_compiler_create_shader_resources(compiler, &all), "list all the resources", context);
            foreach (var v in spvc_resources_get_resource_list_for_type(all, ResourceType.StageInput))
                info.Inputs.Add(new SpirvVariable(NameOf(v), Location(compiler, v.id)));
            foreach (var v in spvc_resources_get_resource_list_for_type(resources, ResourceType.StageOutput))
                info.Outputs.Add(new SpirvVariable(NameOf(v), Location(compiler, v.id)));
            // Loose uniforms of opaque types SDL can't bind (separate images and samplers, storage) are rejected by the
            // compiler from these counts.
            info.UnsupportedResources.AddRange(Names(resources, ResourceType.SeparateSamplers));
            foreach (var r in spvc_resources_get_resource_list_for_type(resources, ResourceType.StorageBuffer))
                info.Storage.Add(StorageOf(compiler, r, texture: false));
            // SDL_gpu binds a read-only storage texture as a sampled image (VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, HLSL's
            // Texture2D): a separate image (Sdl3ShaderRewrites turns readonly image2D/3D into texture2D/3D). A
            // NonWritable storage image would be a STORAGE_IMAGE descriptor SDL never creates (VUID-...-layout-07990).
            foreach (var r in spvc_resources_get_resource_list_for_type(resources, ResourceType.SeparateImage))
            {
                if (spvc_type_get_image_dimension(spvc_compiler_get_type_handle(compiler, r.type_id)) == SpvDim.Buffer)
                    info.UnsupportedResources.Add(NameOf(r) + " (texel buffer)");
                else
                    info.Storage.Add(StorageOf(compiler, r, texture: true, separate: true));
            }
            foreach (var r in spvc_resources_get_resource_list_for_type(resources, ResourceType.StorageImage))
            {
                var image = StorageOf(compiler, r, texture: true);
                if (image.Writable) info.Storage.Add(image);
                else
                    info.UnsupportedResources.Add(NameOf(r) + " (a read-only storage image SDL binds as a sampled image: declare it "
                        + "'layout(format, binding = N) readonly uniform image2D/image3D name;' on one line and read it with imageLoad/imageSize)");
            }
            foreach (var kind in (ReadOnlySpan<ResourceType>)[ResourceType.UniformBuffer, ResourceType.StorageBuffer, ResourceType.SampledImage,
                ResourceType.SeparateImage, ResourceType.SeparateSamplers, ResourceType.StorageImage, ResourceType.AccelerationStructure])
                foreach (var r in spvc_resources_get_resource_list_for_type(resources, kind))
                    info.Bindings.Add(new SpirvBinding(NameOf(r), kind, Decoration(compiler, r.id, SpvDecoration.DescriptorSet), Decoration(compiler, r.id, SpvDecoration.Binding)));
            foreach (var r in spvc_resources_get_resource_list_for_type(resources, ResourceType.PushConstant))
            {
                nuint size;
                if (spvc_compiler_get_declared_struct_size(compiler, spvc_compiler_get_type_handle(compiler, r.base_type_id), &size) == Result.Success)
                    info.PushConstantBytes = Math.Max(info.PushConstantBytes, (int)size);
            }
            if (spvc_compiler_get_execution_model(compiler) == SpvExecutionModel.GLCompute)
                info.WorkgroupSize = ((int)spvc_compiler_get_execution_mode_argument_by_index(compiler, SpvExecutionMode.LocalSize, 0),
                    (int)spvc_compiler_get_execution_mode_argument_by_index(compiler, SpvExecutionMode.LocalSize, 1),
                    (int)spvc_compiler_get_execution_mode_argument_by_index(compiler, SpvExecutionMode.LocalSize, 2));
        }
        finally
        {
            spvc_context_destroy(context);
        }
        return info;
    }

    /// <summary>
    /// A storage resource: a separate (sampled) image is read-only; a storage image is written unless the variable is
    /// <c>NonWritable</c> (<c>readonly</c>); a buffer
    /// unless the variable or every member of its block is (glslang decorates the members).
    /// </summary>
    private static SpirvStorage StorageOf(spvc_compiler compiler, in spvc_reflected_resource r, bool texture, bool separate = false)
    {
        var writable = !separate && !spvc_compiler_has_decoration(compiler, r.id, SpvDecoration.NonWritable);
        if (!texture && writable)
        {
            var type = spvc_compiler_get_type_handle(compiler, r.base_type_id);
            var members = spvc_type_get_num_member_types(type);
            var all = members > 0;
            for (uint i = 0; i < members && all; i++)
                all = spvc_compiler_has_member_decoration(compiler, r.base_type_id, i, SpvDecoration.NonWritable);
            writable = !all;
        }
        var binding = spvc_compiler_has_decoration(compiler, r.id, SpvDecoration.Binding) ? (int)spvc_compiler_get_decoration(compiler, r.id, SpvDecoration.Binding) : 0;
        // A buffer's name is its block's (what the GLSL calls it); an image's is the variable's.
        var name = texture ? NameOf(r) : Text(spvc_compiler_get_remapped_declared_block_name(compiler, r.id));
        if (string.IsNullOrEmpty(name)) name = NameOf(r);
        return new SpirvStorage(name, binding, texture, writable, Offset(compiler, r.id, SpvDecoration.DescriptorSet), Offset(compiler, r.id, SpvDecoration.Binding));
    }

    internal static string NameOf(in spvc_reflected_resource resource) => Text(resource.name);

    /// <summary>
    /// A native UTF-8 string. Not Vortice's own string helpers (<c>GetName</c>, the <c>string</c> overloads): they look for
    /// the terminator with a span of unbounded length, which can read into the next page and crash when it isn't mapped.
    /// </summary>
    internal static string Text(byte* text) => Marshal.PtrToStringUTF8((nint)text) ?? "";

    private static List<string> Names(spvc_resources resources, ResourceType type)
    {
        var names = new List<string>();
        foreach (var r in spvc_resources_get_resource_list_for_type(resources, type)) names.Add(NameOf(r) + " (" + type + ")");
        return names;
    }

    // The uniform block's members with the offsets SPIRV-Cross declares, and how many of its bytes the stage really reads
    // (ActiveBytes). A member Yeti has no type for goes to Unsupported, which the caller reports.
    private static void ReflectBlock(spvc_compiler compiler, in spvc_reflected_resource block, SpirvStageInfo info)
    {
        info.BlockSetWord = Offset(compiler, block.id, SpvDecoration.DescriptorSet);
        info.BlockBindingWord = Offset(compiler, block.id, SpvDecoration.Binding);
        var type = spvc_compiler_get_type_handle(compiler, block.base_type_id);
        nuint size;
        if (spvc_compiler_get_declared_struct_size(compiler, type, &size) == Result.Success) info.BlockSize = (int)size;

        var count = spvc_type_get_num_member_types(type);
        for (uint i = 0; i < count; i++)
        {
            var name = Marshal.PtrToStringUTF8((nint)spvc_compiler_get_member_name(compiler, block.base_type_id, i)) ?? "";
            var memberType = spvc_compiler_get_type_handle(compiler, spvc_type_get_member_type(type, i));
            uint offset = 0, stride = 0;
            spvc_compiler_type_struct_member_offset(compiler, type, i, &offset);
            var dims = spvc_type_get_num_array_dimensions(memberType);
            var length = 1;
            if (dims == 1)
            {
                length = (int)spvc_type_get_array_dimension(memberType, 0);
                spvc_compiler_type_struct_member_array_stride(compiler, type, i, &stride);
            }
            var yeti = TypeOf(memberType);
            if (yeti == null || dims > 1 || length < 1)
            {
                info.Unsupported.Add(name);
                continue;
            }
            info.Members.Add(new UniformMember(name, yeti.Value, length, (int)offset, length > 1 ? (int)stride : UniformLayout.SizeOf(yeti.Value)));
        }

        var active = 0;
        foreach (var range in spvc_compiler_get_active_buffer_ranges(compiler, block.id))
            active = Math.Max(active, (int)(range.offset + range.range));
        info.ActiveBytes = active;
    }

    /// <summary>The Yeti uniform type of a SPIR-V type (ignoring array dimensions), or null.</summary>
    private static UniformType? TypeOf(spvc_type type)
    {
        var columns = spvc_type_get_columns(type);
        var vector = spvc_type_get_vector_size(type);
        switch (spvc_type_get_basetype(type))
        {
            case Basetype.Fp32 when columns == 1:
                return vector switch { 1 => UniformType.Float, 2 => UniformType.Vec2, 3 => UniformType.Vec3, 4 => UniformType.Vec4, _ => null };
            case Basetype.Fp32 when columns == 3 && vector == 3:
                return UniformType.Mat3;
            case Basetype.Fp32 when columns == 4 && vector == 4:
                return UniformType.Mat4;
            // bool in a block is a 32-bit integer; Yeti writes ints and bools the same way.
            case Basetype.Int32 or Basetype.Uint32 or Basetype.Boolean when columns == 1:
                return vector switch { 1 => UniformType.Int, 2 => UniformType.IVec2, 3 => UniformType.IVec3, 4 => UniformType.IVec4, _ => null };
            default:
                return null;
        }
    }

    private static int Decoration(spvc_compiler compiler, uint id, SpvDecoration decoration) =>
        spvc_compiler_has_decoration(compiler, id, decoration) ? (int)spvc_compiler_get_decoration(compiler, id, decoration) : -1;

    private static int Location(spvc_compiler compiler, uint id) =>
        spvc_compiler_has_decoration(compiler, id, SpvDecoration.Location) ? (int)spvc_compiler_get_decoration(compiler, id, SpvDecoration.Location) : -1;

    private static int Offset(spvc_compiler compiler, uint id, SpvDecoration decoration)
    {
        uint word;
        return spvc_compiler_get_binary_offset_for_decoration(compiler, id, decoration, &word) ? (int)word : -1;
    }

    private static void Check(Result result, string what, spvc_context context = default)
    {
        if (result == Result.Success) return;
        var detail = context.IsNull ? "" : ": " + spvc_context_get_last_error_string(context);
        throw new InvalidDataException($"SPIRV-Cross couldn't {what} ({result}){detail}");
    }
}

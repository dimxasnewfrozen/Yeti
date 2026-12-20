using Vortice.Vulkan;
using Yeti.Backend.Sdl3;

namespace Yeti.Backend.Vulkan;

/// <summary>What a descriptor set of the SDL3 toolchain's layout holds.</summary>
internal enum SetKind : byte
{
    /// <summary>Nothing (a set index the program doesn't use).</summary>
    Empty,

    /// <summary>Read resources in binding order: combined image samplers, sampled images (read-only storage textures), storage buffers.</summary>
    Read,

    /// <summary>A compute shader's written resources in binding order: storage images, then storage buffers.</summary>
    Write,

    /// <summary>The program's uniform block: binding 0, a dynamic uniform buffer into the frame ring.</summary>
    Uniform,
}

/// <summary>
/// The shape of one descriptor set (M23 A3): its kind and how many bindings of each type, in the SDL3 toolchain's binding
/// order. Equal shapes share one <c>VkDescriptorSetLayout</c>.
/// </summary>
/// <param name="Kind">What it holds.</param>
/// <param name="Stages">The shader stages that read it.</param>
/// <param name="Samplers">Combined image samplers (<see cref="SetKind.Read"/>), bindings 0..</param>
/// <param name="Images">Sampled images (<see cref="SetKind.Read"/>: read-only storage textures) or storage images (<see cref="SetKind.Write"/>), after the samplers.</param>
/// <param name="Buffers">Storage buffers, last.</param>
internal readonly record struct SetShape(SetKind Kind, VkShaderStageFlags Stages, int Samplers = 0, int Images = 0, int Buffers = 0)
{
    /// <summary>The set with no bindings.</summary>
    public static SetShape Empty => new(SetKind.Empty, VkShaderStageFlags.None);

    /// <summary>
    /// The uniform set: one dynamic uniform buffer. One layout for every stage (vertex, fragment and compute may all
    /// read it), so every program's uniform sets share one layout and one descriptor set per ring chunk.
    /// </summary>
    public static SetShape Uniform => new(SetKind.Uniform, VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment | VkShaderStageFlags.Compute);

    /// <summary>How many bindings it has.</summary>
    public int BindingCount => Kind switch
    {
        SetKind.Uniform => 1,
        SetKind.Empty => 0,
        _ => Samplers + Images + Buffers,
    };

    /// <summary>The descriptor type of <paramref name="binding"/>.</summary>
    public VkDescriptorType TypeOf(int binding) => Kind switch
    {
        SetKind.Uniform => VkDescriptorType.UniformBufferDynamic,
        SetKind.Write => binding < Images ? VkDescriptorType.StorageImage : VkDescriptorType.StorageBuffer,
        _ => binding < Samplers ? VkDescriptorType.CombinedImageSampler
            : binding < Samplers + Images ? VkDescriptorType.SampledImage
            : VkDescriptorType.StorageBuffer,
    };

    /// <summary>A read set of these counts, or <see cref="Empty"/> when they are all zero.</summary>
    public static SetShape Read(VkShaderStageFlags stages, int samplers, int images, int buffers) =>
        samplers + images + buffers == 0 ? Empty : new SetShape(SetKind.Read, stages, samplers, images, buffers);

    /// <summary>A write set of these counts, or <see cref="Empty"/> when they are all zero.</summary>
    public static SetShape Write(VkShaderStageFlags stages, int images, int buffers) =>
        images + buffers == 0 ? Empty : new SetShape(SetKind.Write, stages, 0, images, buffers);
}

/// <summary>
/// The v1 shim's descriptor layouts (M23 A3; docs/design/native-vulkan.md D6: "SDL's resource-set convention is kept, so
/// the SDL3 toolchain's SPIR-V is reused unchanged"). They come straight from the SDL3 compiler's slot tables
/// (<see cref="Sdl3CompiledStage"/>, <see cref="Sdl3CompiledCompute"/>), whose SPIR-V is patched to SDL_gpu's Vulkan layout:
/// <list type="bullet">
/// <item>graphics: set 0 the vertex stage's samplers, then its read-only storage textures (sampled images, ShaderAbi 5),
/// then its storage buffers; set 1 its uniform block; sets 2 and 3 the same for the fragment stage;</item>
/// <item>compute: set 0 samplers, read-only storage textures and buffers; set 1 read-write storage images, then
/// read-write storage buffers; set 2 the uniform block.</item>
/// </list>
/// The bindings are the tables' indices, so binding <c>i</c> of a stage's read set takes the unit table's entry for
/// <c>SamplerUnits[i]</c>, and so on. Pure: tested without a GPU.
/// </summary>
internal static class ShimLayouts
{
    /// <summary>The four sets of a graphics program, by set index.</summary>
    public static SetShape[] Graphics(Sdl3CompiledProgram program) =>
    [
        Stage(program.Vertex, VkShaderStageFlags.Vertex),
        SetShape.Uniform,
        Stage(program.Fragment, VkShaderStageFlags.Fragment),
        SetShape.Uniform,
    ];

    /// <summary>The three sets of a compute shader, by set index.</summary>
    public static SetShape[] Compute(Sdl3CompiledCompute compute) =>
    [
        SetShape.Read(VkShaderStageFlags.Compute, compute.SamplerUnits.Length, compute.ReadOnlyTextures.Length, compute.ReadOnlyBuffers.Length),
        SetShape.Write(VkShaderStageFlags.Compute, compute.ReadWriteTextures.Length, compute.ReadWriteBuffers.Length),
        SetShape.Uniform,
    ];

    /// <summary>One graphics stage's read set.</summary>
    public static SetShape Stage(Sdl3CompiledStage stage, VkShaderStageFlags flags) =>
        SetShape.Read(flags, stage.SamplerUnits.Length, stage.StorageTextureSlots.Length, stage.StorageBufferSlots.Length);

    /// <summary>
    /// The pool sizes a descriptor pool needs for <paramref name="sets"/> sets of up to the SDL3 limits each (16
    /// samplers, 8 read-only storage textures and 8 storage buffers per stage): what a frame's pool starts with.
    /// </summary>
    public static (VkDescriptorType Type, uint Count)[] PoolSizes(int sets) =>
    [
        (VkDescriptorType.CombinedImageSampler, (uint)(sets * 8)),
        (VkDescriptorType.SampledImage, (uint)(sets * 2)),
        (VkDescriptorType.StorageBuffer, (uint)(sets * 2)),
        (VkDescriptorType.StorageImage, (uint)sets),
    ];
}

using Vortice.Vulkan;

namespace Yeti.Backend.Vulkan;

/// <summary>What a command does with a texture, for its barriers.</summary>
internal enum TextureAccess : byte
{
    /// <summary>Read by shaders through a descriptor (sampled, or a read-only storage texture).</summary>
    Sampled,

    /// <summary>A colour attachment of a render pass.</summary>
    ColorTarget,

    /// <summary>The depth attachment of a render pass.</summary>
    DepthTarget,

    /// <summary>The resolve target of a multisampled colour attachment.</summary>
    ResolveTarget,

    /// <summary>Written (and read) by a compute pass as a storage image.</summary>
    StorageWrite,

    /// <summary>The source of a copy, blit or readback.</summary>
    CopySource,

    /// <summary>The destination of an upload, copy or blit.</summary>
    CopyDestination,
}

/// <summary>One synchronization2 image barrier, as data.</summary>
/// <param name="From">The old layout.</param>
/// <param name="To">The new layout.</param>
/// <param name="SrcStage">The stages that must finish first.</param>
/// <param name="SrcAccess">The writes to make available.</param>
/// <param name="DstStage">The stages that wait.</param>
/// <param name="DstAccess">The accesses the writes become visible to.</param>
internal readonly record struct Transition(
    VkImageLayout From, VkImageLayout To, VkPipelineStageFlags2 SrcStage, VkAccessFlags2 SrcAccess, VkPipelineStageFlags2 DstStage, VkAccessFlags2 DstAccess);

/// <summary>
/// The v1 shim's synchronization (M23 A3), as pure decisions. v1 declares no reads and writes up front (that comes with
/// the render graph, A4), so the shim keeps every texture in a <b>resting layout</b> between commands and brackets each
/// command that needs another layout or writes it:
/// <list type="bullet">
/// <item><see cref="Begin"/> waits for everything recorded before (all commands, all writes made available) and moves the
/// texture from rest into the command's layout;</item>
/// <item><see cref="End"/> makes the command's writes visible to everything after it and moves the texture back to rest.</item>
/// </list>
/// So a texture is always at rest outside the command using it, sampling inside a render pass never needs a barrier, and
/// read-after-write, write-after-read and write-after-write hazards between commands are all ordered: what SDL_gpu does
/// with its "default usage" (D-076 S1), in the form synchronization validation checks. Buffers use global memory barriers
/// the same way (<see cref="BufferBegin"/>, <see cref="BufferEnd"/>). Conservative by design: the render graph replaces it
/// with derived barriers.
/// </summary>
internal static class ShimBarriers
{
    /// <summary>Every stage, and the access masks that cover every read and write.</summary>
    private const VkPipelineStageFlags2 All = VkPipelineStageFlags2.AllCommands;

    private const VkAccessFlags2 AnyRead = VkAccessFlags2.MemoryRead;
    private const VkAccessFlags2 AnyWrite = VkAccessFlags2.MemoryWrite;

    /// <summary>
    /// The layout a texture rests in: <c>General</c> for storage textures (compute writes them and shaders read them as
    /// sampled images, with no transition between), shader-read-only for sampled ones (depth too), and the attachment
    /// layout for render targets nothing samples (multisampled targets, the window's depth).
    /// </summary>
    public static VkImageLayout Resting(in TextureDesc desc)
    {
        if ((desc.Usage & TextureUsage.Storage) != 0) return VkImageLayout.General;
        var sampled = (desc.Usage & TextureUsage.Sampled) != 0 && Math.Max(1, desc.SampleCount) == 1;
        if (!sampled && (desc.Usage & TextureUsage.RenderTarget) != 0)
            return desc.Format.IsDepth() ? VkImageLayout.DepthStencilAttachmentOptimal : VkImageLayout.ColorAttachmentOptimal;
        return VkImageLayout.ShaderReadOnlyOptimal;
    }

    /// <summary>The layout <paramref name="access"/> needs, for a texture resting in <paramref name="resting"/> (<c>General</c> serves every access).</summary>
    public static VkImageLayout LayoutFor(TextureAccess access, VkImageLayout resting) => resting == VkImageLayout.General ? VkImageLayout.General : access switch
    {
        TextureAccess.ColorTarget or TextureAccess.ResolveTarget => VkImageLayout.ColorAttachmentOptimal,
        TextureAccess.DepthTarget => VkImageLayout.DepthStencilAttachmentOptimal,
        TextureAccess.StorageWrite => VkImageLayout.General,
        TextureAccess.CopySource => VkImageLayout.TransferSrcOptimal,
        TextureAccess.CopyDestination => VkImageLayout.TransferDstOptimal,
        _ => resting,
    };

    /// <summary>The stages <paramref name="access"/> runs in.</summary>
    public static VkPipelineStageFlags2 Stage(TextureAccess access) => access switch
    {
        TextureAccess.ColorTarget or TextureAccess.ResolveTarget => VkPipelineStageFlags2.ColorAttachmentOutput,
        TextureAccess.DepthTarget => VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests,
        TextureAccess.StorageWrite => VkPipelineStageFlags2.ComputeShader,
        TextureAccess.CopySource or TextureAccess.CopyDestination => VkPipelineStageFlags2.AllTransfer,
        _ => VkPipelineStageFlags2.AllGraphics | VkPipelineStageFlags2.ComputeShader,
    };

    /// <summary>The accesses <paramref name="access"/> makes.</summary>
    public static VkAccessFlags2 Access(TextureAccess access) => access switch
    {
        TextureAccess.ColorTarget or TextureAccess.ResolveTarget => VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.ColorAttachmentWrite,
        TextureAccess.DepthTarget => VkAccessFlags2.DepthStencilAttachmentRead | VkAccessFlags2.DepthStencilAttachmentWrite,
        TextureAccess.StorageWrite => VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite | VkAccessFlags2.ShaderSampledRead,
        TextureAccess.CopySource => VkAccessFlags2.TransferRead,
        TextureAccess.CopyDestination => VkAccessFlags2.TransferWrite,
        _ => VkAccessFlags2.ShaderSampledRead | VkAccessFlags2.ShaderStorageRead,
    };

    /// <summary>Whether <paramref name="access"/> writes the texture.</summary>
    public static bool Writes(TextureAccess access) => access is not (TextureAccess.Sampled or TextureAccess.CopySource);

    /// <summary>
    /// Before a command: after everything recorded earlier (its writes made available), from rest into the command's
    /// layout, visible to the command's accesses.
    /// </summary>
    public static Transition Begin(TextureAccess access, VkImageLayout resting) =>
        new(resting, LayoutFor(access, resting), All, AnyWrite, Stage(access), Access(access));

    /// <summary>
    /// After a command: its accesses done (its writes made available), back to rest, visible to every later command. A
    /// command that only read the texture makes nothing available, but still orders later writes after its reads.
    /// </summary>
    public static Transition End(TextureAccess access, VkImageLayout resting) =>
        new(LayoutFor(access, resting), resting, Stage(access), Writes(access) ? Access(access) : VkAccessFlags2.None, All, AnyRead | AnyWrite);

    /// <summary>A new texture: from undefined into its resting layout, before anything uses it.</summary>
    public static Transition Initial(VkImageLayout resting) => new(VkImageLayout.Undefined, resting, VkPipelineStageFlags2.None, VkAccessFlags2.None, All, AnyRead | AnyWrite);

    /// <summary>Generating a mip chain: the level just written (or uploaded) becomes the next blit's source.</summary>
    public static Transition MipSource => new(VkImageLayout.TransferDstOptimal, VkImageLayout.TransferSrcOptimal,
        VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite, VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead);

    /// <summary>Buffers before a command that writes them in <paramref name="stage"/>: after everything earlier (reads and writes).</summary>
    public static (VkPipelineStageFlags2 SrcStage, VkAccessFlags2 SrcAccess, VkPipelineStageFlags2 DstStage, VkAccessFlags2 DstAccess) BufferBegin(
        VkPipelineStageFlags2 stage, VkAccessFlags2 access) => (All, AnyWrite, stage, access);

    /// <summary>Buffers after a command that wrote them in <paramref name="stage"/>: its writes visible to every later command.</summary>
    public static (VkPipelineStageFlags2 SrcStage, VkAccessFlags2 SrcAccess, VkPipelineStageFlags2 DstStage, VkAccessFlags2 DstAccess) BufferEnd(
        VkPipelineStageFlags2 stage, VkAccessFlags2 access) => (stage, access, All, AnyRead | AnyWrite);

    /// <summary>
    /// Between two dispatches of one compute pass: the first's storage writes before the second's storage reads and
    /// writes. v1 doesn't promise this order (SDL_gpu doesn't, so dependent dispatches get their own passes), but the
    /// shim keeps successive dispatches ordered so synchronization validation sees no write-after-write.
    /// </summary>
    public static (VkPipelineStageFlags2 SrcStage, VkAccessFlags2 SrcAccess, VkPipelineStageFlags2 DstStage, VkAccessFlags2 DstAccess) BetweenDispatches =>
        (VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
            VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite | VkAccessFlags2.ShaderSampledRead);
}

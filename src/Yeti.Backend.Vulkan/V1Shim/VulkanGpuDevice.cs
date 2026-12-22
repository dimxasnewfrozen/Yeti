using System.Runtime.InteropServices;
using Vortice.Vulkan;
using Yeti.Backend.Sdl3;
using static Vortice.Vulkan.Vma;

namespace Yeti.Backend.Vulkan;

/// <summary>
/// The v1 device contract (<see cref="IGpuDevice"/>, <see cref="ICommandList"/>) on the native Vulkan device: the
/// temporary v1 shim of M23 step A3 (D-077; docs/design/native-vulkan.md D6), so today's renderer runs natively with no
/// renderer changes. It wraps <see cref="VulkanDevice"/> (frames, the timeline, the swapchain, VMA, timestamps, deferred
/// destruction) and is deleted when the last feature has moved to contract v2 (M23b).
/// </summary>
/// <remarks>
/// <para><b>Shaders and conventions:</b> the SDL3 toolchain (<see cref="Sdl3ShaderCompiler"/>, its disk cache, and the
/// native seed's v1 programs) and, since M23 A6b, the native conventions (<see cref="GpuConventions.Native"/>): the
/// vertex wrapper negates clip Y and fixes depth to 0..1, viewports are flipped as SDL_gpu flips them and pipelines
/// invert the front face, as on SDL3; but the renderer draws the window like an off-screen target, so the back buffer is
/// top row first and is blitted to the swapchain without a flip (D-077 A6 answer 1), and depth is reverse-Z: the depth
/// range is inverted, compares flip, and depth clear values and readbacks are converted, so v1 code keeps writing
/// standard depth (shaders decode what they sample with <c>yetiDepth</c>).</para>
/// <para><b>Binding:</b> the descriptor sets match SDL's SPIR-V layout (<see cref="ShimLayouts"/>). Texture units and
/// storage slots are tables, as on SDL3; each stage's read set is written from them, from the frame's descriptor pool,
/// when they changed since its last draw. The uniform block is copied into the frame ring and bound as a dynamic uniform
/// buffer (one descriptor set per ring chunk, a dynamic offset per draw).</para>
/// <para><b>Recording:</b> direct, into the frame's command buffer; in-frame uploads go to the frame's "pre" command
/// buffer, submitted first (D-073's write-once rule makes that legal, as SDL3's leading copy pass). Load-time uploads are
/// batched into their own command buffer, submitted before the next frame. Render passes begin lazily, so a whole-target
/// <c>ClearRect</c> before any draw becomes the load operation; other clears are <c>vkCmdClearAttachments</c>.</para>
/// <para><b>Synchronization:</b> every texture rests in one layout between commands (<see cref="ShimBarriers"/>), and
/// each pass, copy, upload, mipmap chain, readback and compute pass is bracketed by synchronization2 barriers.</para>
/// <para>Main thread only. GPU timestamps through <see cref="VulkanDevice.WriteTimestamp"/>.</para>
/// </remarks>
internal sealed unsafe partial class VulkanGpuDevice : IGpuDevice
{
    private const int MaxUnits = TextureUnits.Count;

    /// <summary>The range every uniform descriptor binds (the guaranteed <c>maxUniformBufferRange</c>; SDL3's toolchain caps blocks below it).</summary>
    internal const int UniformRange = 16384;

    private const int DefaultsBytes = 48;

    private readonly VulkanDevice _device;
    private readonly VkDeviceApi _api;
    private readonly IVulkanWindow? _window;
    private readonly bool _debugUtils;
    private readonly Sdl3ShaderCompiler _compiler;
    private readonly int _loadBatchBytes;
    private readonly long _ringBytes;
    private readonly long _uniformAlignment;
    private readonly VkFormat _depth24;
    private readonly int _compressedSupport;
    private readonly HandlePool<ShimBuffer> _buffers;
    private readonly bool _asInputs; // M23b B1: buffers can feed acceleration-structure builds
    private readonly HandlePool<ShimTexture> _textures;
    private readonly HandlePool<ShimProgram> _shaders;
    private readonly PipelineCache<ShimPipeline> _pipelines;
    private readonly HandlePool<ShimCompute> _computePipelines;
    private readonly Dictionary<ComputePipelineDesc, GpuComputePipeline> _computeByDesc = [];
    private readonly Dictionary<SamplerDesc, GpuSampler> _samplerByDesc = [];
    private readonly List<VkSampler> _samplerNatives = [default];
    private readonly Dictionary<SetShape, VkDescriptorSetLayout> _setLayouts = [];
    private readonly SlotState[] _slots = new SlotState[FramePacing.FramesInFlight];
    private readonly List<VkDescriptorPool> _uniformPools = [];
    private readonly GpuTexture _black;
    private readonly GpuBuffer _defaults;
    private HashSet<uint>? _reportedStale;
    private bool _disposed;

    // The window's back buffer: colour (MSAA when asked), its resolve texture, and depth.
    private GpuTexture _backColor, _backResolve, _backDepth;
    private int _backWidth, _backHeight, _backSamples;

    /// <summary>Wraps <paramref name="device"/> (owned: disposed with this) on <paramref name="window"/> (null: no window, tests).</summary>
    public VulkanGpuDevice(VulkanDevice device, IVulkanWindow? window, in DeviceOptions options)
    {
        _device = device;
        _api = device.Api;
        _window = window;
        _debugUtils = device.Instance.DebugUtils;
        _loadBatchBytes = Math.Max(1 << 20, options.LoadBatchBytes);
        _ringBytes = Math.Max(1 << 16, options.TransientRingBytes);
        _uniformAlignment = (long)Math.Max(256UL, device.Limits.minUniformBufferOffsetAlignment);
        // The native seed (A6b): the engine's v1 programs as the native conventions prepare them, and the full tier's v2 programs.
        _compiler = new Sdl3ShaderCompiler(new Sdl3ShaderCache(ShaderCacheDirectory(options), Sdl3ShaderSeed.Native), Sdl3ShaderTarget.Spirv);
        _buffers = new HandlePool<ShimBuffer>(ReleaseBuffer);
        _textures = new HandlePool<ShimTexture>(ReleaseTexture);
        _shaders = new HandlePool<ShimProgram>(ReleaseProgram);
        _pipelines = new PipelineCache<ShimPipeline>(CreatePipelineRecord, ReleasePipelineRecord);
        _computePipelines = new HandlePool<ShimCompute>(c => _device.Destroy(c.Native));
        _structures = new HandlePool<ShimStructure>(ReleaseStructure); // M23b B1
        for (var i = 0; i < _slots.Length; i++) _slots[i] = new SlotState(_ringBytes);

        // Depth24 is X8_D24 where the GPU can render and sample it (SDL_gpu's D24_UNORM), else D32F (AMD).
        _depth24 = Supports(VkFormat.X8D24UnormPack32, VkFormatFeatureFlags.DepthStencilAttachment | VkFormatFeatureFlags.SampledImage)
            ? VkFormat.X8D24UnormPack32 : VkFormat.D32Sfloat;
        foreach (var format in (ReadOnlySpan<TextureFormat>)[TextureFormat.Bc1, TextureFormat.Bc4, TextureFormat.Bc5, TextureFormat.Bc7])
            if (Supports(ShimFormats.Texture(format, _depth24), VkFormatFeatureFlags.SampledImage | VkFormatFeatureFlags.TransferDst))
                _compressedSupport |= 1 << (int)format;
        var caps = device.Caps;
        var storage3D = Supports(VkFormat.R16G16B16A16Sfloat, VkFormatFeatureFlags.StorageImage | VkFormatFeatureFlags.SampledImage);
        Caps = new GpuCaps(MaxTextureSize: caps.MaxTextureSize, MaxMsaa: Math.Clamp(caps.MaxMsaa, 1, 8), TimestampQueries: caps.Has(NativeCaps.Timestamps),
            SamplerObjects: true, FramesInFlight: FramePacing.FramesInFlight, DebugGroups: _debugUtils,
            Compute: true, StorageBuffers: true, IndirectDraws: true, Textures3D: true, StorageTextures3D: storage3D, TimestampsPerFrame: device.TimestampsPerFrame);
        Name = $"Vulkan ({device.Name})";
        InitBindless(options); // M23 A5: the heap and the one pipeline layout, before any resource
        Caps2 = GraphVk.Caps(caps, Caps.MaxMsaa, device.TimestampsPerFrame, FramePacing.FramesInFlight, _heap.Capacity.Textures);
        _asInputs = Caps2.Has(GpuFeatures2.RayQuery);
        InitStructures(); // M23b B1: acceleration structures, when the GPU has them
        Frame = device.Frame;

        White = CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba8, Name: "white"));
        UploadTexture(White, new TextureRegion(0, 0, 1, 1), [255, 255, 255, 255]);
        _black = CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba8, Name: "unbound unit"));
        UploadTexture(_black, new TextureRegion(0, 0, 1, 1), [0, 0, 0, 255]);
        // Shader inputs no stream feeds read this with stride 0 (SDL3's defaults, D-074 G1): float inputs (0,0,0,1),
        // uvec4 inputs zeros, vertexColor white.
        ReadOnlySpan<float> defaults = [0, 0, 0, 1, 0, 0, 0, 0, 1, 1, 1, 1];
        _defaults = CreateBuffer(new BufferDesc(DefaultsBytes, BufferUsage.Vertex, Name: "vertex defaults"), MemoryMarshal.AsBytes(defaults));
        InitHeapPlaceholders();
    }

    /// <summary>The shader cache directory <paramref name="options"/> name (the same as the SDL3 backend's, so both share entries); null for none.</summary>
    internal static string? ShaderCacheDirectory(in DeviceOptions options) => options.ShaderCacheDirectory switch
    {
        null => Sdl3ShaderCache.DefaultDirectory(options.AppName ?? "Yeti"),
        "" => null,
        var path => path,
    };

    private bool Supports(VkFormat format, VkFormatFeatureFlags features)
    {
        VkFormatProperties properties;
        _device.InstanceApi.vkGetPhysicalDeviceFormatProperties(_device.PhysicalDevice, format, &properties);
        return (properties.optimalTilingFeatures & features) == features;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public string Description => _device.Description;

    /// <inheritdoc />
    public Action<string>? Warning { get; set; }

    /// <summary><c>YETI_DEBUG_SHIM_USERS=1</c> reports each v1 program the first time it records a draw or dispatch through the shim (M23b B5b).</summary>
    public const string ShimUsersVariable = "YETI_DEBUG_SHIM_USERS";

    private static readonly bool ReportShimUsers = Environment.GetEnvironmentVariable(ShimUsersVariable) == "1";
    private readonly List<string> _shimUsers = [];

    /// <summary>
    /// The v1 programs that have recorded a draw or dispatch through the shim, by name, in order of their first (M23b B5b):
    /// after B5b, on the full tier, only user GLSL 330 shaders (and the device self-test's) should appear (D-077).
    /// </summary>
    internal IReadOnlyList<string> ShimUsers => _shimUsers;

    private void NoteShimUser(ShimProgram program)
    {
        program.ShimUsed = true;
        _shimUsers.Add(program.Name);
        if (ReportShimUsers) Warning?.Invoke($"v1 shim user: '{program.Name}' ({(program.Compute != null ? "compute" : "graphics")}, frame {Frame}).");
    }

    /// <inheritdoc />
    public GpuCaps Caps { get; }

    /// <inheritdoc />
    /// <remarks>The native conventions (M23 A6b): SDL3's toolchain, the window drawn like an off-screen target, reverse-Z.</remarks>
    public GpuConventions Conventions => GpuConventions.Native;

    /// <inheritdoc />
    public GpuTexture White { get; }

    /// <inheritdoc />
    /// <remarks>The back buffer's format, which pipelines target; the swapchain itself is touched only by the present blit.</remarks>
    public TextureFormat SwapchainFormat => TextureFormat.Rgba8;

    /// <inheritdoc />
    public long Frame { get; private set; }

    /// <inheritdoc />
    /// <remarks>Native timestamps, read without waiting once their frame's slot comes round again.</remarks>
    public ReadOnlySpan<GpuTimestamp> CompletedTimestamps => _device.CompletedTimestamps;

    /// <inheritdoc />
    public ICommandList? FrameCommands => _inFrame ? this : null;

    /// <summary>The native device, for tests and the self-test.</summary>
    internal VulkanDevice Native => _device;

    /// <summary>The window back buffer's sample count (1 without MSAA), for tests.</summary>
    internal int BackBufferSamples => _backSamples;

    /// <summary>The MSAA samples the back buffer asks for when there is no window (tests); a window's own setting wins.</summary>
    internal int WindowlessMsaa { get; set; }

    /// <summary>Pipelines created (distinct descriptions), for tests and stats.</summary>
    internal int PipelineCount => _pipelines.Count;

    /// <summary>The descriptor pools the frame slots hold (they grow only when a frame needs more sets), for tests.</summary>
    internal int DescriptorPoolCount
    {
        get
        {
            var count = 0;
            foreach (var slot in _slots) count += slot.Pools.Count;
            return count;
        }
    }

    /// <inheritdoc />
    /// <remarks>Uncompressed formats always; block-compressed ones where the GPU samples them (<c>textureCompressionBC</c>).</remarks>
    public bool SupportsFormat(TextureFormat format) =>
        format != TextureFormat.None && (!format.IsBlockCompressed() || (_compressedSupport & (1 << (int)format)) != 0);

    // ------------------------------------------------------------------ resources

    /// <inheritdoc />
    public GpuBuffer CreateBuffer(in BufferDesc desc, ReadOnlySpan<byte> initial = default)
    {
        if (desc.Size <= 0) throw new ArgumentException("A buffer needs a positive size.", nameof(desc));
        if (initial.Length > desc.Size) throw new ArgumentException("More initial data than the buffer holds.", nameof(initial));
        var native = _device.CreateBuffer((ulong)desc.Size, BufferUsageOf(desc.Usage, _asInputs), BufferMemory.DeviceLocal);
        var buffer = new GpuBuffer(_buffers.Add(new ShimBuffer(native, desc, RegisterBuffer(native.Handle, desc))));
        // A new buffer has no readers yet, so even inside a pass its data can join the frame's hoisted uploads.
        if (!initial.IsEmpty) RecordBufferUpload(buffer, 0, initial);
        return buffer;
    }

    /// <summary>
    /// The Vulkan usage of a v1 buffer: what it asks for, plus transfers (uploads, readbacks for tests). With
    /// <paramref name="structureInputs"/> (a GPU with acceleration structures, M23b B1) vertex, index and storage buffers can
    /// also feed acceleration-structure builds, which read them by device address.
    /// </summary>
    internal static VkBufferUsageFlags BufferUsageOf(BufferUsage usage, bool structureInputs = false)
    {
        var flags = VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.TransferSrc;
        // A plain buffer is usable as vertices and indices, as on SDL3.
        if ((usage & (BufferUsage.Storage | BufferUsage.Indirect)) == 0 || (usage & (BufferUsage.Vertex | BufferUsage.Index)) != 0)
            flags |= VkBufferUsageFlags.VertexBuffer | VkBufferUsageFlags.IndexBuffer;
        if ((usage & BufferUsage.Uniform) != 0) flags |= VkBufferUsageFlags.UniformBuffer;
        if ((usage & BufferUsage.Storage) != 0) flags |= VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.ShaderDeviceAddress; // M23 A5: heap buffers have addresses
        if ((usage & BufferUsage.Indirect) != 0) flags |= VkBufferUsageFlags.IndirectBuffer;
        if (structureInputs && (flags & (VkBufferUsageFlags.VertexBuffer | VkBufferUsageFlags.StorageBuffer)) != 0)
            flags |= VkBufferUsageFlags.AccelerationStructureBuildInputReadOnlyKHR | VkBufferUsageFlags.ShaderDeviceAddress;
        return flags;
    }

    /// <inheritdoc />
    public GpuTexture CreateTexture(in TextureDesc desc)
    {
        if (desc.Width <= 0 || desc.Height <= 0) throw new ArgumentException("A texture needs a positive size.", nameof(desc));
        if (desc.Width > Caps.MaxTextureSize || desc.Height > Caps.MaxTextureSize)
            throw new ArgumentException($"A {desc.Width}×{desc.Height} texture is larger than {Caps.MaxTextureSize} pixels on a side.", nameof(desc));
        if (TextureFormats.CompressedDescError(desc) is { } compressedError) throw new ArgumentException($"Texture '{desc.Name}': {compressedError}.", nameof(desc));
        if (!SupportsFormat(desc.Format)) throw new NotSupportedException($"Texture '{desc.Name}': this GPU doesn't support {desc.Format} (check SupportsFormat).");
        if (desc.Depth < 1 || desc.Depth > Caps.MaxTextureSize) throw new ArgumentException($"Texture '{desc.Name}': {desc.Depth} slices.", nameof(desc));
        if (desc.Is3D && ((desc.Usage & TextureUsage.RenderTarget) != 0 || desc.SampleCount > 1 || desc.Format.IsDepth() || desc.Format.IsBlockCompressed()))
            throw new ArgumentException($"Texture '{desc.Name}': a 3D texture is sampled or storage, uncompressed colour, 1 sample.", nameof(desc));
        var format = ShimFormats.Texture(desc.Format, _depth24);
        var samples = Math.Max(1, desc.SampleCount);
        if ((desc.Usage & TextureUsage.Storage) != 0
            && (samples > 1 || desc.Format.IsDepth() || desc.Format.IsBlockCompressed() || !Supports(format, VkFormatFeatureFlags.StorageImage | VkFormatFeatureFlags.SampledImage)))
            throw new NotSupportedException($"Texture '{desc.Name}': this GPU can't use a {desc.Format} {(desc.Is3D ? "3D" : "2D")} texture as storage.");
        var mips = Math.Max(1, desc.MipLevels);
        var info = new VkImageCreateInfo
        {
            imageType = desc.Is3D ? VkImageType.Image3D : VkImageType.Image2D,
            format = format,
            extent = new VkExtent3D((uint)desc.Width, (uint)desc.Height, (uint)desc.Depth),
            mipLevels = (uint)mips,
            arrayLayers = 1,
            samples = ShimFormats.Samples(samples),
            tiling = VkImageTiling.Optimal,
            usage = ShimFormats.Usage(desc),
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };
        var allocation = new VmaAllocationCreateInfo { usage = VmaMemoryUsage.Auto };
        VkImage image;
        VmaAllocation memory;
        VmaAllocationInfo allocated;
        VulkanDevice.Check(vmaCreateImage(_device.Allocator, &info, &allocation, &image, &memory, &allocated), $"vmaCreateImage ('{desc.Name}', {desc.Width}×{desc.Height} {desc.Format})");
        var record = new ShimTexture
        {
            Image = image,
            Allocation = memory,
            Desc = desc,
            Format = format,
            Aspect = ShimFormats.Aspect(desc.Format),
            Resting = ShimBarriers.Resting(desc),
            Sampler = DefaultSampler(desc),
        };
        record.Layout = record.Resting;
        record.View = CreateView(record, 0, mips);
        record.Attachment = mips == 1 ? record.View : CreateView(record, 0, 1);
        // From undefined into its resting layout, before anything uses it (the frame's pre buffer, or the load batch).
        Barrier(UploadCommands(), record, ShimBarriers.Initial(record.Resting));
        RegisterTexture(record); // M23 A5: its bindless heap slot
        return new GpuTexture(_textures.Add(record));
    }

    private VkImageView CreateView(ShimTexture texture, int mip, int levels)
    {
        var info = new VkImageViewCreateInfo
        {
            image = texture.Image,
            viewType = texture.Desc.Is3D ? VkImageViewType.Image3D : VkImageViewType.Image2D,
            format = texture.Format,
            components = VkComponentMapping.Identity,
            subresourceRange = new VkImageSubresourceRange(texture.Aspect, (uint)mip, (uint)levels, 0, 1),
        };
        VkImageView view;
        VulkanDevice.Check(_api.vkCreateImageView(&info, &view), "vkCreateImageView");
        return view;
    }

    /// <summary>A single-mip view of <paramref name="mip"/> (storage writes), created on first use.</summary>
    private VkImageView MipView(ShimTexture texture, int mip)
    {
        if (mip == 0) return texture.Attachment;
        texture.MipViews ??= new VkImageView[Math.Max(1, texture.Desc.MipLevels)];
        if (texture.MipViews[mip].IsNull) texture.MipViews[mip] = CreateView(texture, mip, 1);
        return texture.MipViews[mip];
    }

    private void ReleaseTexture(ShimTexture t)
    {
        _heap.Textures.Free(t.Heap, _device.ReleaseValue); // reused once the GPU is past every frame that may read it
        ReleaseCombined(t);
        if (!t.Owned) return; // a swapchain image: the swapchain owns it and its view
        if (t.Attachment != t.View) _device.Destroy(t.Attachment);
        if (t.MipViews != null)
            foreach (var view in t.MipViews) _device.Destroy(view);
        _device.Destroy(new VulkanImage(t.Image, t.Allocation, t.View, t.Format, (uint)t.Desc.Width, (uint)t.Desc.Height));
    }

    /// <summary>The sampling a new texture starts with: raylib's default (nearest, repeat; nearest mip with mipmaps), depth clamped (as on GL and SDL3).</summary>
    internal static SamplerDesc DefaultSampler(in TextureDesc desc)
    {
        var wrap = desc.Format.IsDepth() ? WrapMode.Clamp : WrapMode.Repeat;
        return new SamplerDesc(Filter.Nearest, Filter.Nearest, desc.MipLevels > 1 ? MipFilter.Nearest : MipFilter.None, wrap, wrap);
    }

    /// <inheritdoc />
    public GpuSampler GetSampler(in SamplerDesc desc)
    {
        if (_samplerByDesc.TryGetValue(desc, out var sampler)) return sampler;
        var info = ShimFormats.Sampler(desc);
        VkSampler native;
        VulkanDevice.Check(_api.vkCreateSampler(&info, &native), "vkCreateSampler");
        sampler = new GpuSampler((uint)_samplerNatives.Count);
        _samplerNatives.Add(native);
        _samplerByDesc.Add(desc, sampler);
        RegisterSampler((int)sampler.Value, native);
        return sampler;
    }

    /// <inheritdoc />
    public TextureDesc Describe(GpuTexture texture) => _textures.Get(texture.Value).Desc;

    /// <inheritdoc />
    public ShaderReflection Reflect(GpuShader shader) => _shaders.Get(shader.Value).Reflection;

    /// <inheritdoc />
    /// <remarks>State, not an upload: the sampler is picked when the texture is bound with a default sampler.</remarks>
    public void SetTextureSampler(GpuTexture texture, in SamplerDesc sampler)
    {
        var t = _textures.Get(texture.Value);
        t.Sampler = sampler;
        t.SamplerHeap = HeapIndex.None; // M23 A6c: SamplerHeapIndexOf looks it up again
        // M23b B0a: a new combined slot at its next use (frames in flight may still read the old one, freed when they are done).
        _heap.Combined.Free(t.Combined, _device.ReleaseValue);
        t.Combined = HeapIndex.None;
    }

    /// <inheritdoc />
    public SamplerDesc TextureSampler(GpuTexture texture) => _textures.Get(texture.Value).Sampler;

    /// <inheritdoc />
    /// <remarks>Batched into the load command buffer (submitted before the next frame, or past the size threshold).</remarks>
    public void UploadBuffer(GpuBuffer buffer, int offset, ReadOnlySpan<byte> data) => RecordBufferUpload(buffer, offset, data);

    /// <inheritdoc />
    public void UploadTexture(GpuTexture texture, in TextureRegion region, ReadOnlySpan<byte> pixels) => RecordTextureUpload(texture, region, pixels);

    /// <inheritdoc />
    public void UploadMipmaps(GpuTexture texture) => RecordMipmaps(UploadCommands(), texture);

    /// <inheritdoc />
    public void UploadCopy(in TextureCopy copy) => RecordCopy(UploadCommands(), copy);

    /// <inheritdoc />
    public void Destroy(GpuBuffer buffer)
    {
        if (buffer == _defaults || buffer == _heapBuffer) return;
        _buffers.Destroy(buffer.Value, Frame);
    }

    /// <inheritdoc />
    public void Destroy(GpuTexture texture)
    {
        if (texture == White || texture == _black || texture == _heapImage) return;
        _textures.Destroy(texture.Value, Frame);
    }

    /// <inheritdoc />
    public void Destroy(GpuShader shader)
    {
        if (!_shaders.Destroy(shader.Value, Frame)) return;
        _pipelines.RemoveShader(shader, Frame);
        if (_computeByDesc.Remove(new ComputePipelineDesc(shader), out var compute)) _computePipelines.Destroy(compute.Value, Frame);
    }

    /// <inheritdoc />
    /// <remarks>Submits pending load-time uploads, then copies the range in its own command buffer and waits for it.</remarks>
    public byte[] ReadBufferForTests(GpuBuffer buffer, int offset, int size)
    {
        if (_inFrame) throw new InvalidOperationException("ReadBufferForTests inside a frame.");
        var b = _buffers.Get(buffer.Value);
        if (offset < 0 || size <= 0 || offset + size > b.Desc.Size)
            throw new ArgumentOutOfRangeException(nameof(size), $"Bytes {offset}..{offset + size} of the {b.Desc.Size}-byte buffer '{b.Desc.Name}'.");
        FlushLoads();
        var readback = _device.CreateBuffer((ulong)size, VkBufferUsageFlags.TransferDst, BufferMemory.Readback);
        try
        {
            var source = b.Native.Handle;
            _device.Submit(cmd =>
            {
                MemoryBarrier(cmd, ShimBarriers.BufferBegin(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite | VkAccessFlags2.TransferRead));
                var region = new VkBufferCopy { srcOffset = (ulong)offset, dstOffset = 0, size = (ulong)size };
                _api.vkCmdCopyBuffer(cmd, source, readback.Handle, 1, &region);
                MemoryBarrier(cmd, (VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite, VkPipelineStageFlags2.Host, VkAccessFlags2.HostRead));
            });
            VulkanDevice.Check(vmaInvalidateAllocation(_device.Allocator, readback.Allocation, 0, (ulong)size), "vmaInvalidateAllocation");
            return new ReadOnlySpan<byte>((void*)readback.Mapped, size).ToArray();
        }
        finally
        {
            _device.Destroy(readback);
        }
    }

    /// <summary>The texture to sample for <paramref name="texture"/>: white for a stale handle (M19), reported once per handle.</summary>
    private ShimTexture SampledTexture(GpuTexture texture)
    {
        if (_textures.TryGet(texture.Value, out var t)) return t;
        if ((_reportedStale ??= []).Add(texture.Value))
            Warning?.Invoke($"A destroyed or stale texture handle (0x{texture.Value:X8}) was bound; white is drawn instead.");
        return _textures.Get(TextureBindingPolicy.Resolve(texture, live: false, White).Value);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Frees what was destroyed since the last frame, without waiting: pending load-time uploads are submitted first (they
    /// may name it), then each object is handed to the timeline's deferred destruction. Never throws.
    /// </remarks>
    public void CollectIdle()
    {
        if (_inFrame) throw new InvalidOperationException("CollectIdle inside a frame.");
        if (_disposed) return;
        try
        {
            FlushLoads();
            CollectHandles();
            _device.CollectIdle();
            _heap.Collect(_device.CompletedValue());
        }
        catch (Exception e) when (e is InvalidOperationException)
        {
            Warning?.Invoke("Native Vulkan: idle collection failed: " + e.Message);
        }
    }

    private void CollectHandles()
    {
        _buffers.Collect(Frame);
        _textures.Collect(Frame);
        _shaders.Collect(Frame);
        _pipelines.Collect(Frame);
        _computePipelines.Collect(Frame);
        _structures.Collect(Frame);
    }

    /// <inheritdoc />
    /// <remarks>Waits for the GPU, saves the pipeline cache, frees everything, then the native device (which releases the window).</remarks>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (!_inFrame) FlushLoads();
        }
        finally
        {
            _device.WaitIdle();
            DisposeStructures(); // M23b B1: before the buffers their storage is in
            _pipelines.Clear();
            _computePipelines.Clear();
            _computeByDesc.Clear();
            _shaders.Clear();
            _textures.Clear();
            _buffers.Clear();
            foreach (var slot in _slots)
            {
                foreach (var pool in slot.Pools) _api.vkDestroyDescriptorPool(pool);
                slot.Pools.Clear();
                slot.Chunks.Clear(); // their buffers were in the buffer pool
            }
            foreach (var pool in _uniformPools) _api.vkDestroyDescriptorPool(pool);
            _uniformPools.Clear();
            foreach (var pool in _batchPools) _api.vkDestroyCommandPool(pool.Pool);
            _batchPools.Clear();
            for (var i = 1; i < _samplerNatives.Count; i++) _api.vkDestroySampler(_samplerNatives[i]);
            _samplerNatives.RemoveRange(1, _samplerNatives.Count - 1);
            _samplerByDesc.Clear();
            DisposeBindless();
            foreach (var layout in _setLayouts.Values) _api.vkDestroyDescriptorSetLayout(layout);
            _setLayouts.Clear();
            _device.Dispose();
        }
    }
}

/// <summary>A v1 buffer on the native device: its VMA buffer and description.</summary>
/// <param name="Native">The buffer (mapped for ring chunks).</param>
/// <param name="Desc">The v1 description.</param>
/// <param name="Heap">Its bindless heap slot (storage buffers, M23 A5), else <see cref="HeapIndex.None"/>.</param>
internal sealed record ShimBuffer(VulkanBuffer Native, BufferDesc Desc, HeapIndex Heap);

/// <summary>A v1 texture on the native device: the image, its views, its resting layout and its default sampling.</summary>
internal sealed class ShimTexture
{
    /// <summary>The image.</summary>
    public VkImage Image;

    /// <summary>Its memory.</summary>
    public VmaAllocation Allocation;

    /// <summary>A view of every mip (sampling).</summary>
    public VkImageView View;

    /// <summary>A view of mip 0 only (attachments; the same as <see cref="View"/> without mips).</summary>
    public VkImageView Attachment;

    /// <summary>Single-mip views for storage writes of other levels, created on first use.</summary>
    public VkImageView[]? MipViews;

    /// <summary>The v1 description.</summary>
    public TextureDesc Desc;

    /// <summary>The Vulkan format.</summary>
    public VkFormat Format;

    /// <summary>Colour or depth.</summary>
    public VkImageAspectFlags Aspect;

    /// <summary>The layout it rests in between commands (<see cref="ShimBarriers.Resting"/>).</summary>
    public VkImageLayout Resting;

    /// <summary>
    /// The layout it is in now: <see cref="Resting"/>, except inside a render graph, whose barriers move it (descriptors
    /// written while a graph pass runs name this layout; the graph returns the texture to rest at its end, D-077 A4).
    /// </summary>
    public VkImageLayout Layout;

    /// <summary>Whether the device owns the image (false for the swapchain images the present graph wraps).</summary>
    public bool Owned = true;

    /// <summary>The sampling used when it is bound with a default sampler.</summary>
    public SamplerDesc Sampler;

    /// <summary>Its bindless heap slot (sampled or storage textures, M23 A5), else <see cref="HeapIndex.None"/>.</summary>
    public HeapIndex Heap = HeapIndex.None;

    /// <summary>The heap slot of <see cref="Sampler"/>'s sampler, looked up on first use (M23 A6c); None until then.</summary>
    public HeapIndex SamplerHeap = HeapIndex.None;

    /// <summary>Its combined image-sampler slot with <see cref="Sampler"/>'s sampler, made on first use (M23b B0a); None until then.</summary>
    public HeapIndex Combined = HeapIndex.None;

    /// <summary>The sampler <see cref="Combined"/> was written with.</summary>
    public uint CombinedSampler;

    /// <summary>Its combined slots with other samplers (a draw's explicit sampler), by sampler, made on first use; null until then.</summary>
    public (uint Sampler, HeapIndex Slot)[]? CombinedOthers;
}

/// <summary>A program on the native device: its compiled SPIR-V, modules, layouts and the CPU copy of its uniform block.</summary>
internal sealed class ShimProgram
{
    /// <summary>The graphics program, or null for a compute shader.</summary>
    public Sdl3CompiledProgram? Program;

    /// <summary>The compute shader, or null for a graphics program.</summary>
    public Sdl3CompiledCompute? Compute;

    /// <summary>The compute shader's description.</summary>
    public ComputeShaderDesc ComputeDesc;

    /// <summary>The vertex (or compute) module.</summary>
    public VkShaderModule Vertex;

    /// <summary>The fragment module (none for compute).</summary>
    public VkShaderModule Fragment;

    /// <summary>The fragment stage's SPIR-V (M23 A7b: for the variants below), or null for compute.</summary>
    public byte[]? FragmentCode;

    /// <summary>How many colour locations the fragment stage writes (<see cref="FragmentOutputs.Count"/>).</summary>
    public int FragmentOutputCount;

    /// <summary>
    /// M23 A7b: fragment modules for passes with fewer colour attachments than <see cref="FragmentOutputCount"/>, by
    /// attachment count (0..3), made on first use with <see cref="FragmentOutputs.Prune"/>; null entries until then.
    /// </summary>
    public VkShaderModule[] FragmentsByCount = new VkShaderModule[4];

    /// <summary>The set shapes, by set index (<see cref="ShimLayouts"/>).</summary>
    public SetShape[] Shapes = [];

    /// <summary>Their layouts.</summary>
    public VkDescriptorSetLayout[] SetLayouts = [];

    /// <summary>The pipeline layout.</summary>
    public VkPipelineLayout Layout;

    /// <summary>The reflection.</summary>
    public ShaderReflection Reflection = ShaderReflection.Empty;

    /// <summary>
    /// M23 A6b: the block offset of <c>yeti_platform.glsl</c>'s <c>yetiFragCoordFlip</c> (the device fills it per draw:
    /// the window's rows counted from its bottom), or -1 when the program doesn't read it.
    /// </summary>
    public int FragCoordFlipOffset = -1;

    /// <summary>The bytes of the block the stages read (the largest stage's), 0 for none.</summary>
    public int UniformBytes;

    /// <summary>The block as pushed so far (pushes merge set members in).</summary>
    public byte[] Shadow = [];

    /// <summary>Whether <see cref="Shadow"/> changed since it was last copied to the ring.</summary>
    public bool Dirty = true;

    /// <summary>A contract v2 program (M23 A5): the one pipeline layout (<see cref="Layout"/> is shared, never destroyed with it), no sets of its own.</summary>
    public bool V2;

    /// <summary>
    /// A mesh-shader program (M23 A7): <see cref="Mesh"/> and <see cref="Fragment"/>, after <see cref="Task"/> when it has one;
    /// no vertex module, and its pipelines have no vertex input.
    /// </summary>
    public bool MeshProgram;

    /// <summary>The task module of a mesh-shader program, if it has one.</summary>
    public VkShaderModule Task;

    /// <summary>The mesh module of a mesh-shader program.</summary>
    public VkShaderModule Mesh;

    /// <summary>Its name (the description's; logs).</summary>
    public string Name = "";

    /// <summary>Whether a draw or dispatch has recorded it through the v1 shim (M23b B5b, <see cref="VulkanGpuDevice.ShimUsers"/>).</summary>
    public bool ShimUsed;
}

/// <summary>A graphics pipeline: its description, program and the Vulkan pipeline per sample count (1, 2, 4, 8), created on demand.</summary>
internal sealed class ShimPipeline(PipelineDesc desc, ShimProgram program)
{
    /// <summary>The description.</summary>
    public PipelineDesc Desc { get; } = desc;

    /// <summary>The program.</summary>
    public ShimProgram Program { get; } = program;

    /// <summary>
    /// Pipelines by <see cref="ShimFormats.SampleIndex"/> (the window's MSAA count may differ from the description's), then
    /// the same four for v2 graph passes (Y-down viewports, the front face inverted back).
    /// </summary>
    public VkPipeline[] Natives { get; } = new VkPipeline[8];

    /// <summary>The vertex binding of the constant defaults stream, or -1 when every shader input has a stream.</summary>
    public int DefaultsSlot { get; set; } = -1;
}

/// <summary>A compute pipeline: its description, program and Vulkan pipeline.</summary>
internal sealed record ShimCompute(ComputePipelineDesc Desc, ShimProgram Program, VkPipeline Native);

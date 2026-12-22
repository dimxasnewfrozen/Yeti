using Vortice.Vulkan;

namespace Yeti.Backend.Vulkan;

/// <summary>
/// How many slots each array of the bindless heap gets (M23 A5): the device options' sizes (or the defaults), clamped to
/// the GPU's update-after-bind limits, and scaled down together when their sum passes the per-stage resource limit
/// (one set reaches every stage). Pure: tested with hand-made feature sets.
/// </summary>
/// <param name="Textures">Texture slots: the sampled-image array and the storage-image array share these indices.</param>
/// <param name="Samplers">Sampler slots.</param>
/// <param name="Buffers">Storage buffer slots.</param>
internal readonly record struct HeapCapacity(int Textures, int Samplers, int Buffers)
{
    /// <summary>Texture slots by default: 16,384 (sampled and storage images share each index).</summary>
    public const int DefaultTextures = 16384;

    /// <summary>Sampler slots by default (the device caches one sampler per description, so few are ever made).</summary>
    public const int DefaultSamplers = 256;

    /// <summary>Storage buffer slots by default.</summary>
    public const int DefaultBuffers = 4096;

    /// <summary>
    /// The combined image-sampler slots (M23b B0a): always <see cref="ShaderInterface2.CombinedSlots"/>, the size the
    /// prelude declares; each counts as a sampled image and as a sampler.
    /// </summary>
    public const int Combined = ShaderInterface2.CombinedSlots;

    /// <summary>The descriptors one stage reaches: textures twice (sampled and storage), samplers, buffers, and the combined slots.</summary>
    public long Descriptors => 2L * Textures + Samplers + Buffers + Combined;

    /// <summary>The capacity for <paramref name="device"/> with the requested sizes (0 or less: the default).</summary>
    public static HeapCapacity For(VulkanFeatureSet device, int textures = 0, int samplers = 0, int buffers = 0)
    {
        // The combined slots (M23b B0a) are fixed and count as sampled images and samplers: the rest share what is left.
        var t = Clamp(textures > 0 ? textures : DefaultTextures, Math.Min(Less(device.MaxBindlessSampledImages, Combined), device.MaxBindlessStorageImages));
        var s = Clamp(samplers > 0 ? samplers : DefaultSamplers, Less(device.MaxBindlessSamplers, Combined));
        var b = Clamp(buffers > 0 ? buffers : DefaultBuffers, device.MaxBindlessStorageBuffers);
        var capacity = new HeapCapacity(t, s, b);
        var limit = (long)device.MaxBindlessResources;
        if (limit > 0 && capacity.Descriptors > limit)
        {
            var scale = Math.Max(0, (double)(limit - Combined)) / (capacity.Descriptors - Combined);
            capacity = new HeapCapacity(Math.Max(2, (int)(t * scale)), Math.Max(2, (int)(s * scale)), Math.Max(2, (int)(b * scale)));
        }
        return capacity;
    }

    /// <summary>A limit less <paramref name="used"/> (0, no limit, stays 0; at least 2 otherwise).</summary>
    private static uint Less(uint limit, int used) => limit == 0 ? 0 : Math.Max(2u, limit > used ? limit - (uint)used : 2u);

    private static int Clamp(int wanted, uint limit) => limit == 0 ? Math.Max(2, wanted) : (int)Math.Clamp(wanted, 2, Math.Min(limit, int.MaxValue));
}

/// <summary>
/// The global bindless heap of contract v2's full tier (M23 A5, D-077; docs/design/native-vulkan.md D4, Binding model):
/// one descriptor set with update-after-bind, partially bound runtime arrays at set 0 — binding 0 sampled images, 1
/// samplers, 2 storage images, 3 storage buffers, 4 combined image samplers (M23b B0a: a 2D texture with a sampler, one
/// descriptor fetch where an image and a sampler take two) — bound once per pass for every v2 draw and dispatch. Slots
/// come from <see cref="HeapAllocator"/>s (textures share one index between the sampled and storage arrays; combined
/// slots have their own); a freed slot is reused
/// only once the timeline passes the frame that freed it. Slot 0 of each array holds a placeholder the device writes.
/// </summary>
internal sealed unsafe class BindlessHeap : IDisposable
{
    private const VkDescriptorBindingFlags Flags =
        VkDescriptorBindingFlags.UpdateAfterBind | VkDescriptorBindingFlags.PartiallyBound | VkDescriptorBindingFlags.UpdateUnusedWhilePending;

    private const VkShaderStageFlags BaseStages = VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment | VkShaderStageFlags.Compute;

    private readonly VkDeviceApi _api;
    private VkDescriptorPool _pool;
    private VkDescriptorSetLayout _layout;

    /// <summary>
    /// Creates the heap's set layout, pool and set on <paramref name="api"/>'s device with <paramref name="capacity"/>; with
    /// <paramref name="meshShaders"/> the task and mesh stages see it too (M23 A7).
    /// </summary>
    public BindlessHeap(VkDeviceApi api, HeapCapacity capacity, bool meshShaders = false)
    {
        _api = api;
        var stages = BaseStages | (meshShaders ? VkShaderStageFlags.TaskEXT | VkShaderStageFlags.MeshEXT : VkShaderStageFlags.None);
        Capacity = capacity;
        Textures = new HeapAllocator(capacity.Textures);
        Samplers = new HeapAllocator(capacity.Samplers);
        Buffers = new HeapAllocator(capacity.Buffers);
        Combined = new HeapAllocator(HeapCapacity.Combined);

        var bindings = stackalloc VkDescriptorSetLayoutBinding[5];
        bindings[0] = Binding(ShaderInterface2.TexturesBinding, VkDescriptorType.SampledImage, capacity.Textures, stages);
        bindings[1] = Binding(ShaderInterface2.SamplersBinding, VkDescriptorType.Sampler, capacity.Samplers, stages);
        bindings[2] = Binding(ShaderInterface2.ImagesBinding, VkDescriptorType.StorageImage, capacity.Textures, stages);
        bindings[3] = Binding(ShaderInterface2.BuffersBinding, VkDescriptorType.StorageBuffer, capacity.Buffers, stages);
        bindings[4] = Binding(ShaderInterface2.CombinedBinding, VkDescriptorType.CombinedImageSampler, HeapCapacity.Combined, stages);
        var flags = stackalloc VkDescriptorBindingFlags[5] { Flags, Flags, Flags, Flags, Flags };
        var bindingFlags = new VkDescriptorSetLayoutBindingFlagsCreateInfo { bindingCount = 5, pBindingFlags = flags };
        var layoutInfo = new VkDescriptorSetLayoutCreateInfo
        {
            pNext = &bindingFlags,
            flags = VkDescriptorSetLayoutCreateFlags.UpdateAfterBindPool,
            bindingCount = 5,
            pBindings = bindings,
        };
        VkDescriptorSetLayout layout;
        VulkanDevice.Check(_api.vkCreateDescriptorSetLayout(&layoutInfo, &layout), "vkCreateDescriptorSetLayout (bindless heap)");
        _layout = layout;

        var sizes = stackalloc VkDescriptorPoolSize[5];
        sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.SampledImage, descriptorCount = (uint)capacity.Textures };
        sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.Sampler, descriptorCount = (uint)capacity.Samplers };
        sizes[2] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = (uint)capacity.Textures };
        sizes[3] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = (uint)capacity.Buffers };
        sizes[4] = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = HeapCapacity.Combined };
        var poolInfo = new VkDescriptorPoolCreateInfo { flags = VkDescriptorPoolCreateFlags.UpdateAfterBind, maxSets = 1, poolSizeCount = 5, pPoolSizes = sizes };
        VkDescriptorPool pool;
        VulkanDevice.Check(_api.vkCreateDescriptorPool(&poolInfo, &pool), "vkCreateDescriptorPool (bindless heap)");
        _pool = pool;

        var allocate = new VkDescriptorSetAllocateInfo { descriptorPool = pool, descriptorSetCount = 1, pSetLayouts = &layout };
        VkDescriptorSet set;
        VulkanDevice.Check(_api.vkAllocateDescriptorSets(&allocate, &set), "vkAllocateDescriptorSets (bindless heap)");
        Set = set;
    }

    private static VkDescriptorSetLayoutBinding Binding(int binding, VkDescriptorType type, int count, VkShaderStageFlags stages) =>
        new() { binding = (uint)binding, descriptorType = type, descriptorCount = (uint)count, stageFlags = stages };

    /// <summary>The arrays' sizes.</summary>
    public HeapCapacity Capacity { get; }

    /// <summary>The heap's set layout (set 0 of the one pipeline layout).</summary>
    public VkDescriptorSetLayout Layout => _layout;

    /// <summary>The heap's one descriptor set.</summary>
    public VkDescriptorSet Set { get; }

    /// <summary>Texture slots (the sampled and storage image arrays share them).</summary>
    public HeapAllocator Textures { get; }

    /// <summary>Sampler slots.</summary>
    public HeapAllocator Samplers { get; }

    /// <summary>Storage buffer slots.</summary>
    public HeapAllocator Buffers { get; }

    /// <summary>Combined image-sampler slots (M23b B0a): a 2D texture's sampled view with one sampler each.</summary>
    public HeapAllocator Combined { get; }

    /// <summary>Descriptor writes since the heap was made (tests, stats).</summary>
    public int Writes { get; private set; }

    /// <summary>Writes a texture's sampled view (<paramref name="layout"/>: the layout it rests in) at <paramref name="index"/>.</summary>
    public void WriteSampled(HeapIndex index, VkImageView view, VkImageLayout layout)
    {
        var image = new VkDescriptorImageInfo { imageView = view, imageLayout = layout };
        Write(index, ShaderInterface2.TexturesBinding, VkDescriptorType.SampledImage, &image, null);
    }

    /// <summary>Writes a texture's storage view (mip 0, <c>General</c>) at <paramref name="index"/>.</summary>
    public void WriteStorage(HeapIndex index, VkImageView view)
    {
        var image = new VkDescriptorImageInfo { imageView = view, imageLayout = VkImageLayout.General };
        Write(index, ShaderInterface2.ImagesBinding, VkDescriptorType.StorageImage, &image, null);
    }

    /// <summary>Writes a sampler at <paramref name="index"/>.</summary>
    public void WriteSampler(HeapIndex index, VkSampler sampler)
    {
        var image = new VkDescriptorImageInfo { sampler = sampler };
        Write(index, ShaderInterface2.SamplersBinding, VkDescriptorType.Sampler, &image, null);
    }

    /// <summary>
    /// Writes a 2D texture's sampled view (<paramref name="layout"/>: the layout it rests in) with <paramref name="sampler"/>
    /// at combined slot <paramref name="index"/> (M23b B0a).
    /// </summary>
    public void WriteCombined(HeapIndex index, VkImageView view, VkImageLayout layout, VkSampler sampler)
    {
        var image = new VkDescriptorImageInfo { imageView = view, imageLayout = layout, sampler = sampler };
        Write(index, ShaderInterface2.CombinedBinding, VkDescriptorType.CombinedImageSampler, &image, null);
    }

    /// <summary>Writes a whole storage buffer at <paramref name="index"/>.</summary>
    public void WriteBuffer(HeapIndex index, VkBuffer buffer)
    {
        var info = new VkDescriptorBufferInfo { buffer = buffer, offset = 0, range = ~0UL };
        Write(index, ShaderInterface2.BuffersBinding, VkDescriptorType.StorageBuffer, null, &info);
    }

    private void Write(HeapIndex index, int binding, VkDescriptorType type, VkDescriptorImageInfo* image, VkDescriptorBufferInfo* buffer)
    {
        if (!index.IsValid) return;
        var write = new VkWriteDescriptorSet
        {
            dstSet = Set, dstBinding = (uint)binding, dstArrayElement = index.Value, descriptorCount = 1, descriptorType = type, pImageInfo = image, pBufferInfo = buffer,
        };
        _api.vkUpdateDescriptorSets(1, &write, 0, null);
        Writes++;
    }

    /// <summary>Releases every freed slot whose timeline value the GPU has reached (<see cref="HeapAllocator.Collect"/>).</summary>
    public void Collect(ulong completedValue)
    {
        Textures.Collect(completedValue);
        Samplers.Collect(completedValue);
        Buffers.Collect(completedValue);
        Combined.Collect(completedValue);
    }

    /// <inheritdoc />
    /// <remarks>After the device is idle: destroys the pool (and with it the set) and the layout.</remarks>
    public void Dispose()
    {
        if (_pool.IsNotNull) _api.vkDestroyDescriptorPool(_pool);
        if (_layout.IsNotNull) _api.vkDestroyDescriptorSetLayout(_layout);
        _pool = default;
        _layout = default;
    }
}

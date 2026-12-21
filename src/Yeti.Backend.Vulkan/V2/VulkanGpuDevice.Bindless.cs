using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vortice.Vulkan;
using Yeti.Backend.Sdl3;

namespace Yeti.Backend.Vulkan;

/// <summary>
/// The bindless heap and shader interface v2 on the native device (M23 A5, D-077; docs/design/native-vulkan.md D4, D8):
/// every sampled or storage texture, storage buffer and sampler gets a heap slot when it is made (freed with the object,
/// reused once the timeline passes the frame that freed it); v2 programs compile through <see cref="NativeShaderCompiler"/>
/// into the one pipeline layout (set 0 the heap, set 1 the frame constants in the frame ring with a dynamic offset, 128 B
/// of push constants for every stage), and their draws and dispatches bind the heap, the frame constants and the push
/// constants (<see cref="BindV2"/>) instead of the shim's per-draw sets.
/// </summary>
internal sealed unsafe partial class VulkanGpuDevice
{
    /// <summary>The stages contract v2's push constants and heap reach: vertex, fragment, compute, and task and mesh with mesh shaders (M23 A7).</summary>
    private VkShaderStageFlags _pushStages = VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment | VkShaderStageFlags.Compute;

    private BindlessHeap _heap = null!;
    private VkPipelineLayout _layout2;
    private NativeShaderCompiler _native = null!;
    private readonly List<HeapIndex> _samplerHeap = [HeapIndex.None];
    private GpuTexture _heapImage;
    private GpuBuffer _heapBuffer;
    private bool _heapFullReported;
    private HashSet<uint>? _reportedHeapUse;

    // v2 state of the open pass: push constants and frame constants (zeros until set), what the command buffer has.
    private readonly byte[] _push = new byte[PushConstants.Bytes];
    private readonly byte[] _frameConstants = new byte[ICommandEncoder.ViewConstantsBytes]; // the frame constants, or a program's view constants (A6c)
    private int _frameLength = FrameConstants.Size;
    private bool _pushDirty = true, _frameDirty = true;
    private (int Chunk, uint Offset) _frameSlice = (-1, 0);
    private VkDescriptorSet _recordSet; // M23b B0a: the draw record's chunk's uniform set (set 2), and its offset
    private uint _recordOffset;
    private bool _recordDirty;
    private GpuBuffer _recordBuffer;
    private bool _graphicsSetsV2, _computeSetsV2, _pushValid;
    private bool _meshShaders; // M23 A7: VK_EXT_mesh_shader is on: task and mesh stages in the layout and barriers

    /// <summary>The bindless heap (tests read its allocators).</summary>
    internal BindlessHeap Heap => _heap;

    /// <summary>Contract v2's one pipeline layout (set 0 the heap, set 1 the frame constants, 128 B of push constants).</summary>
    internal VkPipelineLayout Layout2 => _layout2;

    /// <summary>Creates the heap, the one pipeline layout and the full tier's compiler (before any resource exists).</summary>
    private void InitBindless(in DeviceOptions options)
    {
        var meshShaders = _meshShaders = _device.Caps.Has(NativeCaps.MeshShaders);
        if (meshShaders) _pushStages |= VkShaderStageFlags.TaskEXT | VkShaderStageFlags.MeshEXT;
        _heap = new BindlessHeap(_api, HeapCapacity.For(_device.Features, options.HeapTextures, options.HeapSamplers, options.HeapBuffers), meshShaders);
        // Set 1 the frame or view constants, set 2 the draw record (M23b B0a): both dynamic uniform buffers into the ring,
        // so each ring chunk's one uniform set serves either.
        var uniform = SetLayout(SetShape.Uniform);
        var sets = stackalloc VkDescriptorSetLayout[3] { _heap.Layout, uniform, uniform };
        var push = new VkPushConstantRange { stageFlags = _pushStages, offset = 0, size = PushConstants.Bytes };
        var info = new VkPipelineLayoutCreateInfo { setLayoutCount = 3, pSetLayouts = sets, pushConstantRangeCount = 1, pPushConstantRanges = &push };
        VkPipelineLayout layout;
        VulkanDevice.Check(_api.vkCreatePipelineLayout(&info, &layout), "vkCreatePipelineLayout (contract v2)");
        _layout2 = layout;
        _native = new NativeShaderCompiler(_compiler.Cache, Sdl3ShaderSeed.Native); // M23 A6: the full tier's engine programs, seeded
    }

    /// <summary>The heap's placeholders at slot 0 of each array: the white texture, a storage image, the nearest sampler, a zeroed buffer.</summary>
    private void InitHeapPlaceholders()
    {
        _heapImage = CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.Storage, Name: "heap placeholder image"));
        _heapBuffer = CreateBuffer(new BufferDesc(16, BufferUsage.Storage, Name: "heap placeholder buffer"), new byte[16]);
        var zero = new HeapIndex(0);
        var white = _textures.Get(White.Value);
        _heap.WriteSampled(zero, white.View, white.Resting);
        _heap.WriteStorage(zero, _textures.Get(_heapImage.Value).Attachment);
        _heap.WriteSampler(zero, _samplerNatives[(int)GetSampler(white.Sampler).Value]);
        _heap.WriteBuffer(zero, _buffers.Get(_heapBuffer.Value).Native.Handle);
        _heap.WriteCombined(zero, white.View, white.Resting, _samplerNatives[(int)GetSampler(white.Sampler).Value]);
    }

    /// <summary>Gives a new texture its heap slot: its sampled view (1 sample, Sampled usage) and its storage view (Storage usage).</summary>
    private void RegisterTexture(ShimTexture t)
    {
        var sampled = (t.Desc.Usage & TextureUsage.Sampled) != 0 && Math.Max(1, t.Desc.SampleCount) == 1;
        var storage = (t.Desc.Usage & TextureUsage.Storage) != 0;
        if (!sampled && !storage) return;
        t.Heap = _heap.Textures.Allocate();
        if (!t.Heap.IsValid)
        {
            ReportHeapFull("texture", _heap.Capacity.Textures);
            return;
        }
        if (sampled) _heap.WriteSampled(t.Heap, t.View, t.Resting);
        if (storage) _heap.WriteStorage(t.Heap, t.Attachment);
    }

    /// <summary>Gives a new storage buffer its heap slot.</summary>
    private HeapIndex RegisterBuffer(VkBuffer buffer, in BufferDesc desc)
    {
        if ((desc.Usage & BufferUsage.Storage) == 0) return HeapIndex.None;
        var index = _heap.Buffers.Allocate();
        if (!index.IsValid) ReportHeapFull("buffer", _heap.Capacity.Buffers);
        else _heap.WriteBuffer(index, buffer);
        return index;
    }

    /// <summary>Gives a new sampler (its value is <paramref name="value"/>) its heap slot.</summary>
    private void RegisterSampler(int value, VkSampler sampler)
    {
        while (_samplerHeap.Count <= value) _samplerHeap.Add(HeapIndex.None);
        var index = _heap.Samplers.Allocate();
        if (!index.IsValid) ReportHeapFull("sampler", _heap.Capacity.Samplers);
        else _heap.WriteSampler(index, sampler);
        _samplerHeap[value] = index;
    }

    private void ReportHeapFull(string what, int capacity)
    {
        if (_heapFullReported) return;
        _heapFullReported = true;
        Warning?.Invoke($"The bindless heap is full ({capacity} {what} slots, DeviceOptions.Heap*): new ones get no heap index (v2 shaders read slot 0's placeholder).");
    }

    private void ReleaseBuffer(ShimBuffer b)
    {
        _heap.Buffers.Free(b.Heap, _device.ReleaseValue);
        _device.Destroy(b.Native);
    }

    // ------------------------------------------------------------------ IGpuDevice2: lookups, programs, pipelines

    /// <inheritdoc />
    public HeapIndex HeapIndexOf(GpuTexture texture)
    {
        if (_textures.TryGet(texture.Value, out var t)) return t.Heap.IsValid ? t.Heap : new HeapIndex(0);
        ReportHeapUse(texture.Value, $"HeapIndexOf a destroyed or stale texture (0x{texture.Value:X8}): slot 0 (white) instead.");
        return new HeapIndex(0);
    }

    /// <inheritdoc />
    public HeapIndex HeapIndexOf(GpuBuffer buffer) => _buffers.TryGet(buffer.Value, out var b) ? b.Heap : HeapIndex.None;

    /// <inheritdoc />
    public HeapIndex HeapIndexOf(GpuSampler sampler) =>
        !sampler.IsNull && sampler.Value < _samplerHeap.Count ? _samplerHeap[(int)sampler.Value] : new HeapIndex(0);

    /// <inheritdoc />
    /// <remarks>Storage buffers are made with <c>SHADER_DEVICE_ADDRESS</c>; other buffers have none (0).</remarks>
    public ulong DeviceAddressOf(GpuBuffer buffer) => _buffers.Get(buffer.Value).Native.Address;

    /// <inheritdoc />
    public ShaderResult CreateShader2(in ShaderDesc2 desc)
    {
        if (desc.IsMesh) return CreateMeshShader2(desc);
        var prepared = new ShaderDesc(
            ShaderInterface2.Prepare(desc.VertexSource, ShaderStage.Vertex, desc.Defines, desc.Include, ShaderTarget2.Full),
            ShaderInterface2.Prepare(desc.FragmentSource, ShaderStage.Fragment, desc.Defines, desc.Include, ShaderTarget2.Full), desc.Name);
        var result = _native.Compile(prepared);
        if (!result.Ok) return new ShaderResult(default, null, result.Log);
        var compiled = result.Program!;
        var program = new ShimProgram { Program = compiled, Reflection = compiled.Reflection, V2 = true, Layout = _layout2, Shadow = new byte[16] };
        program.Vertex = CreateModule(compiled.Vertex.Code);
        SetFragment(program, compiled.Fragment.Code);
        return new ShaderResult(new GpuShader(_shaders.Add(program)), compiled.Reflection, "");
    }

    /// <summary>
    /// A mesh-shader program (M23 A7): the task (optional), mesh and fragment stages compiled as one linked program by the
    /// native toolchain (seeded and cached), with contract v2's one layout.
    /// </summary>
    private ShaderResult CreateMeshShader2(in ShaderDesc2 desc)
    {
        if (!_meshShaders) return new ShaderResult(default, null, $"{desc.Name}: this GPU has no mesh shaders (VK_EXT_mesh_shader).");
        var task = desc.TaskSource == null ? null : ShaderInterface2.PrepareMesh(desc.TaskSource, task: true, desc.Defines, desc.Include);
        var mesh = ShaderInterface2.PrepareMesh(desc.MeshSource!, task: false, desc.Defines, desc.Include);
        var fragment = ShaderInterface2.Prepare(desc.FragmentSource, ShaderStage.Fragment, desc.Defines, desc.Include, ShaderTarget2.Full);
        var result = _native.CompileMesh(task, mesh, fragment, desc.Name);
        if (!result.Ok) return new ShaderResult(default, null, result.Log);
        var compiled = result.Program!;
        var reflection = ShaderReflection.FromLayout([], 0, [], []);
        var program = new ShimProgram { Reflection = reflection, V2 = true, MeshProgram = true, Layout = _layout2, Shadow = new byte[16] };
        if (compiled.Task != null) program.Task = CreateModule(compiled.Task);
        program.Mesh = CreateModule(compiled.Mesh);
        SetFragment(program, compiled.Fragment);
        return new ShaderResult(new GpuShader(_shaders.Add(program)), reflection, "");
    }

    /// <inheritdoc />
    public ShaderResult CreateComputeShader2(in ComputeShaderDesc2 desc)
    {
        var prepared = new ComputeShaderDesc(ShaderInterface2.PrepareCompute(desc.Source, desc.Defines, desc.Include, ShaderTarget2.Full), desc.Name);
        var result = _native.CompileCompute(prepared);
        if (!result.Ok) return new ShaderResult(default, null, result.Log);
        var compute = result.Shader!;
        var program = new ShimProgram { Compute = compute, ComputeDesc = prepared, Reflection = compute.Reflection, V2 = true, Layout = _layout2, Shadow = new byte[16] };
        program.Vertex = CreateModule(compute.Code);
        return new ShaderResult(new GpuShader(_shaders.Add(program)), compute.Reflection, "");
    }

    /// <inheritdoc />
    public GpuPipeline GetPipeline2(in PipelineDesc desc)
    {
        if (!_shaders.TryGet(desc.Shader.Value, out var program) || !program.V2 || program.Compute != null)
            throw new ArgumentException("GetPipeline2 needs a live v2 program (CreateShader2).", nameof(desc));
        return _pipelines.Get(desc);
    }

    /// <inheritdoc />
    public GpuComputePipeline GetComputePipeline2(in ComputePipelineDesc desc)
    {
        if (!_shaders.TryGet(desc.Shader.Value, out var program) || !program.V2 || program.Compute == null)
            throw new ArgumentException("GetComputePipeline2 needs a live v2 compute shader (CreateComputeShader2).", nameof(desc));
        return GetComputePipeline(desc);
    }

    /// <inheritdoc />
    /// <remarks>Cached per texture (its sampling changes rarely: <see cref="SetTextureSampler"/> forgets it).</remarks>
    public HeapIndex SamplerHeapIndexOf(GpuTexture texture)
    {
        if (!_textures.TryGet(texture.Value, out var t)) return new HeapIndex(0);
        if (!t.SamplerHeap.IsValid) t.SamplerHeap = HeapIndexOf(GetSampler(t.Sampler));
        return t.SamplerHeap;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Made on first use and cached on the texture: its own sampling in <see cref="ShimTexture.Combined"/>, other samplers in
    /// a short list (a texture is drawn with few). Writes the descriptor with the texture's resting layout, as the sampled
    /// array does.
    /// </remarks>
    public HeapIndex CombinedHeapIndexOf(GpuTexture texture, GpuSampler sampler = default)
    {
        if (!_textures.TryGet(texture.Value, out var t) || !t.Heap.IsValid || !Combinable(t)) return new HeapIndex(0);
        if (sampler.IsNull)
        {
            if (t.Combined.IsValid) return t.Combined;
            sampler = GetSampler(t.Sampler);
            t.Combined = NewCombined(t, sampler);
            t.CombinedSampler = sampler.Value;
            return t.Combined;
        }
        if (t.Combined.IsValid && t.CombinedSampler == sampler.Value) return t.Combined;
        if (t.CombinedOthers != null)
            foreach (var (s, slot) in t.CombinedOthers)
                if (s == sampler.Value) return slot;
        var made = NewCombined(t, sampler);
        if (!made.IsValid) return new HeapIndex(0);
        t.CombinedOthers = t.CombinedOthers == null ? [(sampler.Value, made)] : [.. t.CombinedOthers, (sampler.Value, made)];
        return made;
    }

    /// <summary>Whether a texture can have combined slots: sampled, single-sample, 2D.</summary>
    private static bool Combinable(ShimTexture t) =>
        (t.Desc.Usage & TextureUsage.Sampled) != 0 && Math.Max(1, t.Desc.SampleCount) == 1 && Math.Max(1, t.Desc.Depth) == 1;

    private HeapIndex NewCombined(ShimTexture t, GpuSampler sampler)
    {
        var slot = _heap.Combined.Allocate();
        if (!slot.IsValid)
        {
            ReportHeapFull("combined image-sampler", HeapCapacity.Combined);
            return slot;
        }
        _heap.WriteCombined(slot, t.View, t.Resting, _samplerNatives[(int)sampler.Value]);
        return slot;
    }

    /// <summary>Frees a texture's combined slots (reused once the GPU is past every frame that may read them).</summary>
    private void ReleaseCombined(ShimTexture t)
    {
        _heap.Combined.Free(t.Combined, _device.ReleaseValue);
        t.Combined = HeapIndex.None;
        if (t.CombinedOthers == null) return;
        foreach (var (_, slot) in t.CombinedOthers) _heap.Combined.Free(slot, _device.ReleaseValue);
        t.CombinedOthers = null;
    }

    // ------------------------------------------------------------------ ICommandListV2, ITransientMemory (M23 A6c)

    /// <inheritdoc />
    /// <remarks>The native device draws v2 programs in any of its passes (a frame drawn straight, without the graph).</remarks>
    public bool DrawsV2 => true;

    /// <inheritdoc />
    public IGpuDevice2 Device2 => this;

    /// <inheritdoc />
    void ICommandListV2.PushConstants(ReadOnlySpan<byte> data, int offset)
    {
        if (!_inPass) throw new InvalidOperationException("PushConstants outside a render pass.");
        SetPushConstants(data, offset);
    }

    /// <inheritdoc />
    void ICommandListV2.UseHeap(ReadOnlySpan<HeapUse> uses) => CheckHeapUses(uses);

    /// <inheritdoc />
    /// <remarks>M23 A7: <c>vkCmdDrawMeshTasksEXT</c> with the bound mesh-shader program.</remarks>
    public void DrawMeshTasks(int groupsX, int groupsY = 1, int groupsZ = 1)
    {
        if (!_meshShaders) throw new NotSupportedException("DrawMeshTasks: this device has no mesh shaders.");
        if (_pipeline is not { Program.MeshProgram: true }) throw new InvalidOperationException("DrawMeshTasks needs a mesh-shader program's pipeline bound.");
        PrepareDraw(false, 0);
        _api.vkCmdDrawMeshTasksEXT(_cmd, (uint)groupsX, (uint)groupsY, (uint)groupsZ);
    }

    /// <inheritdoc />
    /// <remarks>M23 A7: <c>vkCmdDrawIndexedIndirectCount</c> (Vulkan 1.2, baseline on the native device).</remarks>
    public void DrawIndexedIndirectCount(BufferSlice args, BufferSlice count, int maxDraws)
    {
        var (buffer, offset) = IndirectBuffer(args, "DrawIndexedIndirectCount");
        var (countBuffer, countOffset) = IndirectBuffer(count, "DrawIndexedIndirectCount (count)");
        PrepareDraw(true, 0);
        _api.vkCmdDrawIndexedIndirectCount(_cmd, buffer, offset, countBuffer, countOffset, (uint)Math.Max(0, maxDraws), Backend.IndirectArgs.DrawIndexedBytes);
    }

    /// <inheritdoc />
    /// <remarks>The ring chunk's mapped memory.</remarks>
    public Span<byte> TransientData(BufferSlice slice)
    {
        var b = _buffers.Get(slice.Buffer.Value);
        if ((ulong)slice.Offset + (ulong)slice.Size > (ulong)b.Desc.Size) throw new ArgumentOutOfRangeException(nameof(slice));
        return new Span<byte>((byte*)b.Native.Mapped + slice.Offset, slice.Size);
    }

    // ------------------------------------------------------------------ v2 state in passes

    /// <summary>A graph pass starts with zero push and frame constants, and nothing of v2's bound.</summary>
    private void ResetV2()
    {
        Array.Clear(_push);
        Array.Clear(_frameConstants, 0, _frameLength);
        _frameLength = FrameConstants.Size;
        _pushDirty = _frameDirty = true;
        _frameSlice = (-1, 0);
        _graphicsSetsV2 = _computeSetsV2 = _pushValid = false;
        _recordSet = default;
        _recordBuffer = default;
        _recordOffset = 0;
        _recordDirty = false;
    }

    /// <summary>
    /// The next v2 draws' uniform draw record (M23b B0a): the ring chunk's uniform set at the record's offset, bound as set 2
    /// at the next draw.
    /// </summary>
    private void SetDrawRecord(BufferSlice record)
    {
        if (record.Buffer == _recordBuffer && (uint)record.Offset == _recordOffset) return; // a record kept over several draws
        if (record.Buffer != _recordBuffer)
        {
            var found = false;
            for (var i = 0; i < _slot.Chunks.Count; i++)
            {
                if (_slot.Chunks[i].Handle != record.Buffer) continue;
                if ((ulong)record.Offset + UniformRange > _slot.Chunks[i].Buffer.Size)
                    throw new ArgumentOutOfRangeException(nameof(record), "A draw record must leave the ring chunk's uniform range after it (a Uniform transient slice).");
                _recordSet = _slot.Chunks[i].Uniforms;
                found = true;
                break;
            }
            if (!found) throw new ArgumentException("A draw record must be a slice of this frame's ring (RecordArena).", nameof(record));
            _recordBuffer = record.Buffer;
        }
        if (record.Offset % _uniformAlignment != 0)
            throw new ArgumentException($"A draw record must start on a multiple of {_uniformAlignment} bytes.", nameof(record));
        if (record.Size > UniformRange) throw new ArgumentOutOfRangeException(nameof(record), $"A draw record of {record.Size} bytes: at most {UniformRange}.");
        _recordOffset = (uint)record.Offset;
        _recordDirty = true;
    }

    /// <inheritdoc />
    void ICommandListV2.SetDrawRecord(BufferSlice record)
    {
        if (!_inPass) throw new InvalidOperationException("SetDrawRecord outside a render pass.");
        SetDrawRecord(record);
    }

    private void SetPushConstants(ReadOnlySpan<byte> data, int offset)
    {
        if (offset < 0 || offset % 4 != 0 || offset + data.Length > PushConstants.Bytes)
            throw new ArgumentOutOfRangeException(nameof(offset), $"Push constants {offset}..{offset + data.Length}: at most {PushConstants.Bytes} bytes, from a multiple of 4.");
        data.CopyTo(_push.AsSpan(offset));
        _pushDirty = true;
    }

    private void SetFrame(in FrameConstants constants)
    {
        MemoryMarshal.Write(_frameConstants, in constants);
        _frameLength = FrameConstants.Size;
        _frameDirty = true;
    }

    /// <summary>Set 1's block as a program's own view constants (M23 A6c): <paramref name="data"/>, copied into the ring at the next v2 draw.</summary>
    private void SetFrameData(ReadOnlySpan<byte> data)
    {
        if (data.Length > ICommandEncoder.ViewConstantsBytes)
            throw new ArgumentOutOfRangeException(nameof(data), $"View constants of {data.Length} bytes: at most {ICommandEncoder.ViewConstantsBytes}.");
        data.CopyTo(_frameConstants);
        if (data.Length < _frameLength) Array.Clear(_frameConstants, data.Length, _frameLength - data.Length);
        _frameLength = Math.Max(data.Length, 16);
        _frameDirty = true;
    }

    /// <inheritdoc />
    void ICommandListV2.SetViewConstants(ReadOnlySpan<byte> data)
    {
        if (!_inPass) throw new InvalidOperationException("SetViewConstants outside a render pass.");
        SetFrameData(data);
    }

    /// <summary>
    /// Checks a draw's heap resources (the full tier's heap is always bound): each must be live and have a slot. A stale one
    /// means a stale index in the push constants; it is reported once per handle.
    /// </summary>
    private void CheckHeapUses(ReadOnlySpan<HeapUse> uses)
    {
        foreach (var u in uses)
        {
            if (u.IsTexture)
            {
                if (!_textures.TryGet(u.Texture.Value, out var t)) ReportHeapUse(u.Texture.Value, $"UseHeap names a destroyed or stale texture (0x{u.Texture.Value:X8}): its heap index is stale.");
                else if (!t.Heap.IsValid) ReportHeapUse(u.Texture.Value, $"UseHeap names '{t.Desc.Name}', which has no heap slot (no Sampled or Storage usage, or the heap is full).");
            }
            else if (!u.Buffer.IsNull && !_buffers.IsValid(u.Buffer.Value))
                ReportHeapUse(u.Buffer.Value, $"UseHeap names a destroyed or stale buffer (0x{u.Buffer.Value:X8}): its heap index is stale.");
        }
    }

    private void ReportHeapUse(uint handle, string message)
    {
        if ((_reportedHeapUse ??= []).Add(handle)) Warning?.Invoke(message);
    }

    /// <summary>
    /// Before a v2 program's draw or dispatch: the heap and the frame constants (sets 0 and 1 of the one layout, the frame
    /// constants copied into the ring when they changed) and the push constants, each only when the command buffer
    /// doesn't have them already.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void BindV2(VkPipelineBindPoint point)
    {
        var bound = point == VkPipelineBindPoint.Compute ? _computeSetsV2 : _graphicsSetsV2;
        if (_frameDirty || _frameSlice.Chunk < 0)
        {
            var (chunk, offset) = RingAllocate(_frameLength, _uniformAlignment, UniformRange, out var data);
            _frameConstants.AsSpan(0, _frameLength).CopyTo(data);
            _frameSlice = (chunk, (uint)offset);
            _frameDirty = false;
            bound = false;
        }
        if (!bound)
        {
            // Set 2 needs a set even before a draw record is set (programs without one don't read it): the frame's chunk at 0.
            var frameSet = _slot.Chunks[_frameSlice.Chunk].Uniforms;
            if (_recordSet.IsNull) (_recordSet, _recordOffset) = (frameSet, 0);
            var sets = stackalloc VkDescriptorSet[3] { _heap.Set, frameSet, _recordSet };
            var dynamic = stackalloc uint[2] { _frameSlice.Offset, _recordOffset };
            _api.vkCmdBindDescriptorSets(_cmd, point, _layout2, 0, 3, sets, 2, dynamic);
            if (point == VkPipelineBindPoint.Compute) _computeSetsV2 = true;
            else
            {
                _graphicsSetsV2 = true;
                _recordDirty = false;
            }
        }
        else if (_recordDirty && point == VkPipelineBindPoint.Graphics)
        {
            var set = _recordSet;
            var dynamic = _recordOffset;
            _api.vkCmdBindDescriptorSets(_cmd, point, _layout2, 2, 1, &set, 1, &dynamic);
            _recordDirty = false;
        }
        if (_pushDirty || !_pushValid)
        {
            fixed (byte* push = _push) _api.vkCmdPushConstants(_cmd, _layout2, _pushStages, 0, PushConstants.Bytes, push);
            _pushDirty = false;
            _pushValid = true;
        }
    }

    /// <summary>A v1 program's sets or pipeline replaced v2's on <paramref name="point"/>: v2 binds again at its next draw.</summary>
    private void ForgetV2(VkPipelineBindPoint point)
    {
        if (point == VkPipelineBindPoint.Compute) _computeSetsV2 = false;
        else _graphicsSetsV2 = false;
        _pushValid = false;
    }

    private void DisposeBindless()
    {
        if (_layout2.IsNotNull) _api.vkDestroyPipelineLayout(_layout2);
        _layout2 = default;
        _heap?.Dispose();
    }
}

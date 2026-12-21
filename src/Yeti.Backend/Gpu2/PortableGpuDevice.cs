using System.Runtime.InteropServices;

namespace Yeti.Backend;

/// <summary>
/// The generic portable adapter (D-077; docs/design/native-vulkan.md D3): contract v2's portable tier on any v1 device:
/// SDL3 (SDL_gpu), raylib/GL 3.3, and the <see cref="RecordingDevice"/> in CI. The frozen backends get no new code;
/// the renderer has one code path.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Passes:</b> a graph render pass becomes a v1 render pass with the same attachments and the graph's (folded)
/// load operations, so SDL3's clear folding survives (a whole-target clear arrives as <see cref="LoadOp.Clear"/>; a
/// <c>ClearRect</c> of the whole target inside a pass still folds in SDL3's own planner). Resolves become
/// <see cref="StoreOp.Resolve"/>. Compute passes become v1 compute passes; a pass with dependent dispatches gets one v1
/// compute pass per dispatch, its bindings replayed (SDL_gpu doesn't order dispatches within a pass, D-076 S2/S6). Copy
/// passes run v1 copies between passes. Islands get the v1 command list itself.</item>
/// <item><b>Conventions:</b> v2 rectangles (top-left) are flipped into v1's GL window coordinates; depth stays standard.</item>
/// <item><b>Synchronization:</b> none to record: the v1 device orders its own work.</item>
/// <item><b>v2 programs (step A5, D4):</b> compiled with the portable <c>yeti.glsl</c> (<see cref="ShaderInterface2"/>)
/// by the v1 device. Before each v2 draw or dispatch the adapter writes the push constants, the frame constants, the
/// heap indices of the draw's units and storage slots and the target size into the program's v1 block, binds the draw's
/// <see cref="ICommandEncoder.UseHeap"/> textures to the units <c>yetiHeapTexture0..7</c> read, and its heap buffers to
/// storage slots (a compute pass's must be its declared writes, at their slots).</item>
/// <item><b>Heap indices</b> are virtual: a texture's or buffer's handle slot, a sampler's value. They are only
/// meaningful through <see cref="ICommandEncoder.UseHeap"/>, which names the resources by handle.</item>
/// <item><b>Not on this tier:</b> blits, timestamps where the v1 device has none (SDL3), storage images and buffer
/// addresses through the heap, more than <see cref="ShaderInterface2.PortableTextures"/> heap textures per draw, heap
/// buffers in graphics stages without storage (GL), and the rest of the full tier. Misuse is reported to a
/// <see cref="RecordingDevice"/> (<see cref="GpuRule.StaleHeapIndex"/>, <see cref="GpuRule.UnsupportedFeature"/>,
/// <see cref="GpuRule.StorageConflict"/>), and once per kind to
/// <see cref="IGpuDevice.Warning"/> elsewhere.</item>
/// </list>
/// </remarks>
internal sealed class PortableGpuDevice : IGpuDevice2
{
    private readonly Encoder _encoder;
    private readonly Dictionary<GpuShader, Program2> _programs = [];
    private readonly Dictionary<GpuPipeline, Program2> _pipelines = [];
    private readonly Dictionary<GpuComputePipeline, Program2> _computePipelines = [];
    private readonly HashSet<GpuRule> _warned = [];
    private ICommandList? _commands;

    /// <summary>A v2 program's v1 block members and the v1 units of its heap samplers.</summary>
    private sealed class Program2(GpuShader shader, ShaderReflection reflection)
    {
        public readonly GpuShader Shader = shader;
        public readonly ShaderReflection Reflection = reflection;
        public readonly int Push = reflection.Find(ShaderInterface2.PushMember);
        public readonly int Frame = reflection.Find(ShaderInterface2.FrameMember);
        public readonly int Units = reflection.Find(ShaderInterface2.UnitsMember);
        public readonly int Buffers = reflection.Find(ShaderInterface2.BuffersMember);
        public readonly int Target = reflection.Find(ShaderInterface2.TargetMember);
        public readonly int[] UnitOf = UnitsOf(reflection);
        public readonly int HeapBuffers = BuffersOf(reflection);

        private static int[] UnitsOf(ShaderReflection reflection)
        {
            var units = new int[ShaderInterface2.PortableTextures];
            for (var u = 0; u < units.Length; u++) units[u] = reflection.FindTexture(ShaderInterface2.PortableSampler(u));
            return units;
        }

        private static int BuffersOf(ShaderReflection reflection)
        {
            var count = 0;
            foreach (var s in reflection.Storage)
                if (!s.Texture && s.Name.StartsWith("YetiHeapBuffer", StringComparison.Ordinal)) count = Math.Max(count, s.Slot + 1);
            return count;
        }
    }

    /// <summary>Adapts <paramref name="device"/>.</summary>
    public PortableGpuDevice(IGpuDevice device)
    {
        V1 = device;
        Caps2 = GpuCaps2.Portable(device.Caps);
        Conventions2 = GpuConventions2.Portable(device.Conventions);
        _encoder = new Encoder(this);
    }

    /// <inheritdoc />
    public IGpuDevice V1 { get; }

    /// <inheritdoc />
    public GpuCaps2 Caps2 { get; }

    /// <inheritdoc />
    public GpuConventions2 Conventions2 { get; }

    /// <summary>v1 compute passes added by splitting dependent dispatches, since the adapter was made (the self-test reports it).</summary>
    public int SplitComputePasses { get; private set; }

    /// <inheritdoc />
    public ReadOnlySpan<GpuTimestamp> CompletedTimestamps => V1.CompletedTimestamps;

    private ICommandList Commands => _commands ??= V1.FrameCommands ?? throw new InvalidOperationException("The portable adapter needs an open v1 frame.");

    // ------------------------------------------------------------------ the heap and v2 programs (step A5)

    /// <inheritdoc />
    /// <remarks>The texture's handle slot: resolved to a unit per draw through <see cref="ICommandEncoder.UseHeap"/>.</remarks>
    public HeapIndex HeapIndexOf(GpuTexture texture) => texture.IsNull ? HeapIndex.None : new HeapIndex((uint)GpuHandle.Index(texture.Value));

    /// <inheritdoc />
    public HeapIndex HeapIndexOf(GpuBuffer buffer) => buffer.IsNull ? HeapIndex.None : new HeapIndex((uint)GpuHandle.Index(buffer.Value));

    /// <inheritdoc />
    /// <remarks>The sampler's value; the portable tier samples each unit with the sampler its <see cref="HeapUse"/> names.</remarks>
    public HeapIndex HeapIndexOf(GpuSampler sampler) => new(sampler.Value);

    /// <inheritdoc />
    /// <remarks>Always 0: the portable tier has no buffer addresses.</remarks>
    public ulong DeviceAddressOf(GpuBuffer buffer) => 0;

    /// <inheritdoc />
    public ShaderResult CreateShader2(in ShaderDesc2 desc)
    {
        var c = V1.Conventions;
        var result = V1.CreateShader(new ShaderDesc(
            ShaderInterface2.Prepare(desc.VertexSource, ShaderStage.Vertex, desc.Defines, desc.Include, ShaderTarget2.Portable, c),
            ShaderInterface2.Prepare(desc.FragmentSource, ShaderStage.Fragment, desc.Defines, desc.Include, ShaderTarget2.Portable, c), desc.Name));
        if (result.Ok) _programs[result.Shader] = new Program2(result.Shader, result.Reflection!);
        return result;
    }

    /// <inheritdoc />
    public ShaderResult CreateComputeShader2(in ComputeShaderDesc2 desc)
    {
        if (!Caps2.Has(GpuFeatures2.Compute)) throw new NotSupportedException("CreateComputeShader2 on a portable device without compute (GL 3.3).");
        var result = V1.CreateComputeShader(new ComputeShaderDesc(
            ShaderInterface2.PrepareCompute(desc.Source, desc.Defines, desc.Include, ShaderTarget2.Portable, V1.Conventions), desc.Name));
        if (result.Ok) _programs[result.Shader] = new Program2(result.Shader, result.Reflection!);
        return result;
    }

    /// <inheritdoc />
    public GpuPipeline GetPipeline2(in PipelineDesc desc)
    {
        if (!_programs.TryGetValue(desc.Shader, out var program)) throw new ArgumentException("GetPipeline2 with a shader CreateShader2 didn't make.", nameof(desc));
        var pipeline = V1.GetPipeline(desc);
        _pipelines[pipeline] = program;
        return pipeline;
    }

    /// <inheritdoc />
    public GpuComputePipeline GetComputePipeline2(in ComputePipelineDesc desc)
    {
        if (!_programs.TryGetValue(desc.Shader, out var program)) throw new ArgumentException("GetComputePipeline2 with a shader CreateComputeShader2 didn't make.", nameof(desc));
        var pipeline = V1.GetComputePipeline(desc);
        _computePipelines[pipeline] = program;
        return pipeline;
    }

    /// <summary>Reports v2 misuse: to the recording device's validation, or once per rule as a warning.</summary>
    private void Report(GpuRule rule, string message)
    {
        if (V1 is RecordingDevice recording) recording.Report(rule, message);
        else if (_warned.Add(rule)) V1.Warning?.Invoke("Portable tier: " + message);
    }

    // ------------------------------------------------------------------ passes

    /// <inheritdoc />
    /// <remarks>Never called on the portable tier: the v1 device synchronizes.</remarks>
    public void Barriers(ReadOnlySpan<GraphBarrier> barriers)
    {
    }

    /// <inheritdoc />
    public ICommandEncoder BeginRender(in GraphRenderPass pass)
    {
        _commands = V1.FrameCommands ?? throw new InvalidOperationException("The portable adapter needs an open v1 frame.");
        var depth = pass.Depth.Texture.IsNull ? default
            : new DepthAttachment(pass.Depth.Texture, pass.Depth.Load, pass.Depth.Store, pass.Depth.Clear);
        _commands.BeginRenderPass(new RenderPassDesc(pass.ColorCount, Color(pass.Color0), depth, Color(pass.Color1), Color(pass.Color2), Color(pass.Color3), pass.Name));
        _encoder.Start(pass.Width, pass.Height, compute: false, default, false);
        return _encoder;
    }

    private static ColorAttachment Color(in GraphColorTarget c) => c.Texture.IsNull ? default
        : new ColorAttachment(c.Texture, c.Load, c.Resolve.IsNull ? c.Store : StoreOp.Resolve, c.Clear, c.Resolve);

    /// <inheritdoc />
    public void EndRender() => Commands.EndRenderPass();

    /// <inheritdoc />
    public ICommandEncoder BeginCompute(in GraphComputePass pass)
    {
        _commands = V1.FrameCommands ?? throw new InvalidOperationException("The portable adapter needs an open v1 frame.");
        _commands.BeginComputePass(pass.Writes, pass.Name);
        _encoder.Start(1, 1, compute: true, pass.Writes, pass.DependentDispatches, pass.Name);
        return _encoder;
    }

    /// <inheritdoc />
    public void EndCompute() => Commands.EndComputePass();

    /// <inheritdoc />
    public ICommandEncoder BeginCopy(string? name)
    {
        _commands = V1.FrameCommands ?? throw new InvalidOperationException("The portable adapter needs an open v1 frame.");
        _encoder.Start(1, 1, compute: false, default, false);
        return _encoder;
    }

    /// <inheritdoc />
    public void EndCopy()
    {
    }

    /// <inheritdoc />
    /// <remarks>None: v1 devices own their swapchain passes, which stay islands.</remarks>
    public bool TryGetWindowTargets(out GpuTexture color, out GpuTexture depth)
    {
        color = depth = default;
        return false;
    }

    /// <inheritdoc />
    public ICommandList BeginIsland(string? name) => _commands = V1.FrameCommands ?? throw new InvalidOperationException("The portable adapter needs an open v1 frame.");

    /// <inheritdoc />
    public void EndIsland()
    {
    }

    /// <inheritdoc />
    public void Timestamp(int query) => Commands.Timestamp(query);

    /// <inheritdoc />
    public void PushLabel(string name) => Commands.PushDebugGroup(name);

    /// <inheritdoc />
    public void PopLabel() => Commands.PopDebugGroup();

    /// <summary>The v2 encoder over the v1 command list: rectangles flipped into GL's window coordinates, dependent dispatches split, v2 programs' state written into their v1 blocks.</summary>
    private sealed class Encoder(PortableGpuDevice owner) : ICommandEncoder
    {
        private int _width, _height;
        private bool _compute, _dependent;
        private string? _name;
        private int _dispatches;
        private StorageBinding[] _writes = new StorageBinding[8];
        private int _writeCount;

        // What a split compute pass must bind again (SDL_gpu's bindings last one pass).
        private GpuComputePipeline _pipeline;
        private TextureBinding[] _textures = new TextureBinding[16];
        private int _textureCount;
        private StorageBinding[] _storage = new StorageBinding[16];
        private int _storageCount;
        private GpuShader _uniformShader;
        private byte[] _uniforms = new byte[256];
        private int _uniformBytes;
        private ulong _uniformMask;
        private bool _uniformHigh;

        // v2 state (step A5): the bound v2 program, the push and frame constants, the draw's heap uses.
        private Program2? _program;
        private readonly byte[] _push = new byte[Backend.PushConstants.Bytes];
        private readonly byte[] _frame = new byte[FrameConstants.Size];
        private readonly HeapUse[] _heapTextures = new HeapUse[ShaderInterface2.PortableTextures];
        private readonly HeapUse[] _heapBuffers = new HeapUse[ShaderInterface2.PortableBuffers];
        private int _heapTextureCount, _heapBufferCount;
        private byte[] _block = new byte[512];
        private readonly TextureBinding[] _unitBindings = new TextureBinding[ShaderInterface2.PortableTextures];
        private readonly StorageBinding[] _slotBindings = new StorageBinding[ShaderInterface2.PortableBuffers];

        private ICommandList Commands => owner.Commands;

        internal void Start(int width, int height, bool compute, ReadOnlySpan<StorageBinding> writes, bool dependent, string? name = null)
        {
            (_width, _height) = (width, height);
            _compute = compute;
            _dependent = dependent;
            _name = name;
            _dispatches = 0;
            if (_writes.Length < writes.Length) _writes = new StorageBinding[writes.Length];
            writes.CopyTo(_writes);
            _writeCount = writes.Length;
            _pipeline = default;
            _textureCount = _storageCount = _uniformBytes = 0;
            _uniformShader = default;
            _uniformMask = 0;
            _uniformHigh = false;
            _program = null;
            Array.Clear(_push);
            Array.Clear(_frame);
            _heapTextureCount = _heapBufferCount = 0;
        }

        public GpuTier Tier => GpuTier.Portable;

        private RectI V1Rect(in RectI rect) => owner.Conventions2.ToMemoryRows(rect, _height);

        public BufferSlice Transient(int bytes, BufferUsage usage, out Span<byte> data) => Commands.Transient(bytes, usage, out data);

        public void SetViewport(in RectI viewport, float minDepth = 0, float maxDepth = 1) => Commands.SetViewport(V1Rect(viewport), minDepth, maxDepth);

        public void SetScissor(in RectI? scissor)
        {
            if (scissor is { } rect) Commands.SetScissor(V1Rect(rect));
            else Commands.SetScissor(null);
        }

        public void ClearRect(in RectI rect, Color? color, float? depth) => Commands.ClearRect(V1Rect(rect), color, depth);

        public void BindPipeline(GpuPipeline pipeline)
        {
            _program = owner._pipelines.GetValueOrDefault(pipeline);
            Commands.BindPipeline(pipeline);
        }

        public void BindVertexBuffers(int firstSlot, ReadOnlySpan<BufferSlice> buffers) => Commands.BindVertexBuffers(firstSlot, buffers);

        public void BindIndexBuffer(BufferSlice buffer, IndexFormat format) => Commands.BindIndexBuffer(buffer, format);

        public void BindTextures(ReadOnlySpan<TextureBinding> textures)
        {
            if (_compute && _dependent) Keep(ref _textures, ref _textureCount, textures);
            Commands.BindTextures(textures);
        }

        public void BindStorage(ReadOnlySpan<StorageBinding> storage)
        {
            if (_compute && _dependent) Keep(ref _storage, ref _storageCount, storage);
            Commands.BindStorage(storage);
        }

        private static void Keep<T>(ref T[] kept, ref int count, ReadOnlySpan<T> added)
        {
            if (kept.Length < count + added.Length) Array.Resize(ref kept, Math.Max(count + added.Length, kept.Length * 2));
            added.CopyTo(kept.AsSpan(count));
            count += added.Length;
        }

        public void PushUniforms(UniformBlock block)
        {
            if (_compute && _dependent)
            {
                // Merged as the device merges it (set members only), so a split pass re-pushes exactly what was set.
                if (_uniformShader != block.Shader)
                {
                    _uniformShader = block.Shader;
                    _uniformMask = 0;
                    _uniformHigh = false;
                }
                if (_uniforms.Length < block.Data.Length) Array.Resize(ref _uniforms, block.Data.Length);
                var members = owner.V1.Reflect(block.Shader).Members;
                for (var i = 0; i < members.Count; i++)
                {
                    if (!block.IsSet(i)) continue;
                    var m = members[i];
                    block.Data.Slice(m.Offset, m.Size).CopyTo(_uniforms.AsSpan(m.Offset));
                }
                _uniformMask |= block.Dirty;
                _uniformHigh |= block.DirtyHigh;
                _uniformBytes = Math.Max(_uniformBytes, block.Data.Length);
            }
            Commands.PushUniforms(block);
        }

        public void PushConstants(ReadOnlySpan<byte> data, int offset = 0)
        {
            if (offset < 0 || offset % 4 != 0 || offset + data.Length > Backend.PushConstants.Bytes)
                throw new ArgumentOutOfRangeException(nameof(offset), $"Push constants {offset}..{offset + data.Length}: at most {Backend.PushConstants.Bytes} bytes, from a multiple of 4.");
            data.CopyTo(_push.AsSpan(offset));
        }

        public void SetFrameConstants(in FrameConstants constants) => MemoryMarshal.Write(_frame, in constants);

        public void UseHeap(ReadOnlySpan<HeapUse> uses)
        {
            _heapTextureCount = _heapBufferCount = 0;
            foreach (var use in uses)
            {
                if (use.IsTexture)
                {
                    CheckLive(use.Texture);
                    if (_heapTextureCount == _heapTextures.Length)
                    {
                        owner.Report(GpuRule.UnsupportedFeature, $"more than {ShaderInterface2.PortableTextures} heap textures in one draw (the portable tier binds them to units).");
                        continue;
                    }
                    _heapTextures[_heapTextureCount++] = use;
                    continue;
                }
                if (use.IsStructure)
                {
                    owner.Report(GpuRule.UnsupportedFeature, "a traced acceleration structure on the portable tier (it has none; GpuFeatures2.RayQuery).");
                    continue;
                }
                if (use.Buffer.IsNull) continue;
                if (owner.V1 is RecordingDevice recording && !recording.IsValid(use.Buffer))
                    recording.Report(GpuRule.StaleHeapIndex, $"UseHeap names a destroyed or stale buffer (0x{use.Buffer.Value:X8}): its heap index is stale.");
                if (!owner.Caps2.Has(GpuFeatures2.StorageBuffers))
                {
                    owner.Report(GpuRule.UnsupportedFeature, "a heap buffer on a portable device without storage buffers (GL 3.3).");
                    continue;
                }
                if (_heapBufferCount == _heapBuffers.Length)
                {
                    owner.Report(GpuRule.UnsupportedFeature, $"more than {ShaderInterface2.PortableBuffers} heap buffers in one draw or dispatch on the portable tier.");
                    continue;
                }
                if (_compute != use.Write)
                {
                    owner.Report(GpuRule.UnsupportedFeature, _compute
                        ? "a compute pass reads a heap buffer it doesn't write: on the portable tier a kernel's heap buffers are the pass's declared writes."
                        : "a render pass writes a heap buffer: graphics stages only read storage.");
                    continue;
                }
                _heapBuffers[_heapBufferCount++] = use;
            }
        }

        /// <summary>A texture named by <see cref="UseHeap"/> must be live: a destroyed one means a stale heap index in the push constants.</summary>
        private void CheckLive(GpuTexture texture)
        {
            if (owner.V1 is RecordingDevice recording && !recording.IsValid(texture))
                recording.Report(GpuRule.StaleHeapIndex, $"UseHeap names a destroyed or stale texture (0x{texture.Value:X8}): its heap index is stale.");
        }

        public void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0)
        {
            Apply();
            Commands.Draw(vertexCount, instanceCount, firstVertex, firstInstance);
        }

        public void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int baseVertex = 0, int firstInstance = 0)
        {
            Apply();
            Commands.DrawIndexed(indexCount, instanceCount, firstIndex, baseVertex, firstInstance);
        }

        public void DrawIndirect(BufferSlice args, int drawCount = 1)
        {
            Apply();
            Commands.DrawIndirect(args, drawCount);
        }

        public void DrawIndexedIndirect(BufferSlice args, int drawCount = 1)
        {
            Apply();
            Commands.DrawIndexedIndirect(args, drawCount);
        }

        public void BindComputePipeline(GpuComputePipeline pipeline)
        {
            _pipeline = pipeline;
            _program = owner._computePipelines.GetValueOrDefault(pipeline);
            Commands.BindComputePipeline(pipeline);
        }

        public void Dispatch(int groupsX, int groupsY = 1, int groupsZ = 1)
        {
            Split();
            Apply();
            Commands.Dispatch(groupsX, groupsY, groupsZ);
        }

        public void DispatchIndirect(BufferSlice args)
        {
            Split();
            Apply();
            Commands.DispatchIndirect(args);
        }

        /// <summary>
        /// Before a v2 program's draw or dispatch: its heap textures bound to the units its samplers read, its heap buffers
        /// to storage slots, and the push constants, frame constants, slot tables and target size written into its block.
        /// </summary>
        private void Apply()
        {
            if (_program is not { } p) return;
            var commands = Commands;
            Span<int> units = stackalloc int[ShaderInterface2.PortableTextures];
            units.Fill(-1);
            var bound = 0;
            for (var u = 0; u < _heapTextureCount; u++)
            {
                var use = _heapTextures[u];
                units[u] = (int)owner.HeapIndexOf(use.Texture).Value;
                if (p.UnitOf[u] >= 0) _unitBindings[bound++] = new TextureBinding(p.UnitOf[u], use.Texture, use.Sampler);
            }
            if (bound > 0) commands.BindTextures(_unitBindings.AsSpan(0, bound));

            Span<int> slots = stackalloc int[ShaderInterface2.PortableBuffers];
            slots.Fill(-1);
            var storage = 0;
            for (var b = 0; b < _heapBufferCount; b++)
            {
                var use = _heapBuffers[b];
                var index = (int)owner.HeapIndexOf(use.Buffer).Value;
                if (_compute)
                {
                    var slot = DeclaredSlot(use.Buffer);
                    if (slot < 0 || slot >= p.HeapBuffers)
                    {
                        owner.Report(GpuRule.StorageConflict, slot < 0
                            ? "a kernel's heap buffer isn't a declared write of its compute pass (the portable tier binds heap buffers at the pass's write slots)."
                            : $"a kernel's heap buffer is the pass's write at slot {slot}, but the kernel declares {p.HeapBuffers} heap buffers (YETI_HEAP_BUFFERS).");
                        continue;
                    }
                    slots[slot] = index;
                }
                else if (b < p.HeapBuffers)
                {
                    slots[b] = index;
                    _slotBindings[storage++] = StorageBinding.Of(b, use.Buffer);
                }
                else owner.Report(GpuRule.StorageConflict, $"a draw's heap buffer {b + 1} is past the {p.HeapBuffers} its program declares (YETI_HEAP_BUFFERS).");
            }
            if (storage > 0) commands.BindStorage(_slotBindings.AsSpan(0, storage));

            var reflection = p.Reflection;
            if (_block.Length < reflection.BlockSize) _block = new byte[Math.Max(reflection.BlockSize, _block.Length * 2)];
            var block = _block.AsSpan(0, reflection.BlockSize);
            ulong dirty = 0;
            var high = false;
            Write(reflection, p.Push, _push, block, ref dirty, ref high);
            Write(reflection, p.Frame, _frame, block, ref dirty, ref high);
            Write(reflection, p.Units, MemoryMarshal.AsBytes(units), block, ref dirty, ref high);
            Write(reflection, p.Buffers, MemoryMarshal.AsBytes(slots), block, ref dirty, ref high);
            Span<float> target = [_width, _height, 0, 0];
            Write(reflection, p.Target, MemoryMarshal.AsBytes(target), block, ref dirty, ref high);
            if (dirty != 0 || high) commands.PushUniforms(new UniformBlock(p.Shader, block, dirty, high));
        }

        /// <summary>The slot the running compute pass declared <paramref name="buffer"/> written at, or -1.</summary>
        private int DeclaredSlot(GpuBuffer buffer)
        {
            for (var i = 0; i < _writeCount; i++)
                if (_writes[i].Buffer == buffer) return _writes[i].Slot;
            return -1;
        }

        /// <summary>Copies <paramref name="bytes"/> into member <paramref name="member"/> (16-byte elements at its stride) and marks it set.</summary>
        private static void Write(ShaderReflection reflection, int member, ReadOnlySpan<byte> bytes, Span<byte> block, ref ulong dirty, ref bool high)
        {
            if (member < 0) return;
            var m = reflection.Members[member];
            var elements = Math.Min(m.ArrayLength, (bytes.Length + 15) / 16);
            var stride = m.ArrayLength > 1 ? m.Stride : 16;
            for (var e = 0; e < elements; e++)
            {
                var source = bytes.Slice(e * 16, Math.Min(16, bytes.Length - e * 16));
                source.CopyTo(block.Slice(m.Offset + e * stride, Math.Min(source.Length, block.Length - m.Offset - e * stride)));
            }
            if (member < 64) dirty |= 1UL << member;
            else high = true;
        }

        /// <summary>Before a dependent dispatch after the first: a new v1 compute pass with the same writes, the bindings replayed.</summary>
        private void Split()
        {
            if (_dependent && _dispatches > 0)
            {
                var commands = Commands;
                commands.EndComputePass();
                commands.BeginComputePass(_writes.AsSpan(0, _writeCount), _name);
                if (!_pipeline.IsNull) commands.BindComputePipeline(_pipeline);
                if (_textureCount > 0) commands.BindTextures(_textures.AsSpan(0, _textureCount));
                if (_storageCount > 0) commands.BindStorage(_storage.AsSpan(0, _storageCount));
                if (_uniformBytes > 0) commands.PushUniforms(new UniformBlock(_uniformShader, _uniforms.AsSpan(0, _uniformBytes), _uniformMask, _uniformHigh));
                owner.SplitComputePasses++;
            }
            _dispatches++;
        }

        public void CopyTexture(in TextureCopy copy) => Commands.CopyTexture(copy);

        public void BlitTexture(GpuTexture source, in RectI sourceRect, GpuTexture destination, in RectI destinationRect, Filter filter, bool flipY) =>
            throw new NotSupportedException("BlitTexture needs the full tier (GpuFeatures2.Blit); the portable tier copies with CopyTexture or draws.");
    }
}

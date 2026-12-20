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
/// <item><b>Not on this tier:</b> blits, timestamps where the v1 device has none (SDL3), the bindless heap and the
/// rest of the full tier.</item>
/// </list>
/// </remarks>
internal sealed class PortableGpuDevice : IGpuDevice2
{
    private readonly Encoder _encoder;
    private ICommandList? _commands;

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
        _encoder.Start(pass.Height, compute: false, default, false);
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
        _encoder.Start(1, compute: true, pass.Writes, pass.DependentDispatches, pass.Name);
        return _encoder;
    }

    /// <inheritdoc />
    public void EndCompute() => Commands.EndComputePass();

    /// <inheritdoc />
    public ICommandEncoder BeginCopy(string? name)
    {
        _commands = V1.FrameCommands ?? throw new InvalidOperationException("The portable adapter needs an open v1 frame.");
        _encoder.Start(1, compute: false, default, false);
        return _encoder;
    }

    /// <inheritdoc />
    public void EndCopy()
    {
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

    /// <summary>The v2 encoder over the v1 command list: rectangles flipped into GL's window coordinates, dependent dispatches split.</summary>
    private sealed class Encoder(PortableGpuDevice owner) : ICommandEncoder
    {
        private int _height;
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

        private ICommandList Commands => owner.Commands;

        internal void Start(int height, bool compute, ReadOnlySpan<StorageBinding> writes, bool dependent, string? name = null)
        {
            _height = height;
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

        public void BindPipeline(GpuPipeline pipeline) => Commands.BindPipeline(pipeline);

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

        public void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0) =>
            Commands.Draw(vertexCount, instanceCount, firstVertex, firstInstance);

        public void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int baseVertex = 0, int firstInstance = 0) =>
            Commands.DrawIndexed(indexCount, instanceCount, firstIndex, baseVertex, firstInstance);

        public void DrawIndirect(BufferSlice args, int drawCount = 1) => Commands.DrawIndirect(args, drawCount);

        public void DrawIndexedIndirect(BufferSlice args, int drawCount = 1) => Commands.DrawIndexedIndirect(args, drawCount);

        public void BindComputePipeline(GpuComputePipeline pipeline)
        {
            _pipeline = pipeline;
            Commands.BindComputePipeline(pipeline);
        }

        public void Dispatch(int groupsX, int groupsY = 1, int groupsZ = 1)
        {
            Split();
            Commands.Dispatch(groupsX, groupsY, groupsZ);
        }

        public void DispatchIndirect(BufferSlice args)
        {
            Split();
            Commands.DispatchIndirect(args);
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

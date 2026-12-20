using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SDL3;

namespace Yeti.Backend.Sdl3;

/// <summary>The command list: records the frame (docs/design/sdl3-backend.md 2.3); <see cref="Sdl3GpuDevice.EndFrame"/> replays it.</summary>
internal sealed partial class Sdl3GpuDevice : ICommandList
{
    // The pass being recorded.
    private bool _inPass;
    private Sdl3PassRecord? _pass;
    private TargetFormats _passFormats;
    private int _passSamples;
    private bool _passFresh; // nothing drawn or cleared yet: a full-target ClearRect becomes the load op

    // Viewport and scissor as set (restored after a clear quad).
    private RectI _viewport;
    private float _minDepth, _maxDepth = 1;
    private RectI? _scissor;

    // What the next draw wants, and what the pass has been given (SDL bindings last for one render pass).
    private Sdl3PipelineRecord? _pipeline;
    private nint _pipelineNative;
    private readonly (nint Buffer, int Offset)[] _vertexWanted = new (nint, int)[VertexLayout.MaxStreams];
    private readonly (nint Buffer, int Offset)[] _vertexBound = new (nint, int)[VertexLayout.MaxStreams + 1];
    private (nint Buffer, int Offset, IndexFormat Format) _indexWanted, _indexBound;
    private readonly nint[] _unitTexture = new nint[MaxUnits];
    private readonly nint[] _unitSampler = new nint[MaxUnits];
    private int _unitVersion;
    private (Sdl3ProgramRecord? Program, int Version) _vertexSamplersBound, _fragmentSamplersBound;
    private Sdl3ProgramRecord? _pushed;

    // M22: read-only storage by logical slot (BindStorage), shared by render and compute passes like the unit table.
    private readonly nint[] _storageTexture = new nint[StorageSlots.Count];
    private readonly nint[] _storageBuffer = new nint[StorageSlots.Count];
    private int _storageVersion;
    private (Sdl3ProgramRecord? Program, int Version) _vertexStorageBound, _fragmentStorageBound;

    // M22: the compute pass being recorded: its declared writes by slot, the pipeline wanted, and the open SDL compute
    // pass ("segment"), whose read-write bindings follow the layout of the shader that opened it.
    private bool _inCompute;
    private bool _computeGroup;
    private readonly (nint Texture, int Mip)[] _writeTexture = new (nint, int)[StorageSlots.Count];
    private readonly nint[] _writeBuffer = new nint[StorageSlots.Count];
    private Sdl3ComputePipelineRecord? _computePipeline;
    private Sdl3CompiledCompute? _segment;
    private nint _computeBound;
    private (Sdl3ProgramRecord? Program, int Version) _computeSamplersBound, _computeStorageBound;
    private Sdl3ProgramRecord? _computePushed;

    private void BeginRecording()
    {
        Array.Clear(_storageTexture);
        Array.Clear(_storageBuffer);
        _storageVersion++;
        _inCompute = false;
        _segment = null;
        _computePipeline = null;
        _frame.Clear();
        _inPass = false;
        _pass = null;
        _pipeline = null;
        _pipelineNative = 0;
        Array.Clear(_vertexWanted);
        _indexWanted = default;
        Array.Clear(_unitTexture);
        Array.Clear(_unitSampler);
        _unitVersion++;
        ForgetPassBindings();
    }

    /// <summary>A new pass (or a clear quad) starts with nothing bound and nothing pushed.</summary>
    private void ForgetPassBindings()
    {
        Array.Clear(_vertexBound);
        _indexBound = default;
        _vertexSamplersBound = default;
        _fragmentSamplersBound = default;
        _vertexStorageBound = default;
        _fragmentStorageBound = default;
        _pushed = null;
    }

    // ------------------------------------------------------------------ uploads (hoisted into the leading copy pass)

    /// <inheritdoc />
    /// <remarks>
    /// Inside a pass (a contract violation GL tolerates) it is still hoisted, which is right when the region wasn't
    /// read earlier in the frame (a resource created mid-pass); reported once.
    /// </remarks>
    public void UpdateBuffer(GpuBuffer buffer, int offset, ReadOnlySpan<byte> data)
    {
        RequireUploadPosition("UpdateBuffer");
        RecordBufferUpload(_frame, buffer, offset, data);
    }

    /// <inheritdoc />
    /// <remarks>Inside a pass it is hoisted and reported once, like <see cref="UpdateBuffer"/>.</remarks>
    public void UpdateTexture(GpuTexture texture, in TextureRegion region, ReadOnlySpan<byte> pixels)
    {
        RequireUploadPosition("UpdateTexture");
        RecordTextureUpload(_frame, texture, region, pixels);
    }

    /// <inheritdoc />
    public void GenerateMipmaps(GpuTexture texture)
    {
        RequireOutsidePass("GenerateMipmaps");
        _frame.Add(new Sdl3Command { Op = Sdl3Op.Mipmaps, Target = MipmapTarget(texture) });
    }

    /// <inheritdoc />
    public void CopyTexture(in TextureCopy copy)
    {
        RequireOutsidePass("CopyTexture");
        _frame.Add(CopyCommand(copy));
    }

    /// <inheritdoc />
    /// <remarks>A CPU slice of the ring; its bytes reach the frame's ring buffer in the leading copy pass.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public BufferSlice Transient(int bytes, BufferUsage usage, out Span<byte> data)
    {
        var (chunk, offset) = _ring.Allocate(bytes, 16);
        data = _ring.Chunk(chunk).AsSpan(offset, bytes);
        while (_ringBuffers.Count <= chunk)
        {
            var size = _ring.Chunk(_ringBuffers.Count).Length;
            _ringBuffers.Add(CreateBuffer(new BufferDesc(size, BufferUsage.Vertex | BufferUsage.Index, true, "transient")));
            _ringUsed.Add(0);
        }
        _ringUsed[chunk] = Math.Max(_ringUsed[chunk], offset + bytes);
        return new BufferSlice(_ringBuffers[chunk], offset, bytes);
    }

    // ------------------------------------------------------------------ passes

    /// <inheritdoc />
    public void BeginRenderPass(in RenderPassDesc pass)
    {
        if (!_inFrame) throw new InvalidOperationException("BeginRenderPass outside a frame.");
        if (_inPass) throw new InvalidOperationException("BeginRenderPass inside a render pass.");
        if (_inCompute) throw new InvalidOperationException("BeginRenderPass inside a compute pass.");
        var record = _frame.NewPass();
        record.Name = pass.Name;
        Span<TextureFormat> colors = [TextureFormat.None, TextureFormat.None, TextureFormat.None, TextureFormat.None];
        var depthFormat = TextureFormat.None;
        if (pass.IsSwapchain)
        {
            var c = pass.Color0;
            record.Colors[0] = ColorTarget(_textures.Get(_backColor.Value).Native, c, resolve: 0);
            record.ColorCount = 1;
            record.Depth = DepthTarget(_textures.Get(_backDepth.Value).Native, pass.Depth);
            record.HasDepth = true;
            record.Window = true;
            (record.Width, record.Height, _passSamples) = (_backWidth, _backHeight, _backSamples);
            colors[0] = TextureFormat.Rgba8;
            depthFormat = TextureFormat.Depth24;
        }
        else
        {
            var sizeSet = false;
            _passSamples = 1;
            for (var i = 0; i < pass.ColorCount; i++)
            {
                var c = pass.Color(i);
                var t = _textures.Get(c.Texture.Value);
                var resolve = c.Store == StoreOp.Resolve && !c.Resolve.IsNull ? _textures.Get(c.Resolve.Value).Native : 0;
                record.Colors[i] = ColorTarget(t.Native, c, resolve);
                colors[i] = t.Desc.Format;
                if (!sizeSet) (record.Width, record.Height, _passSamples, sizeSet) = (t.Desc.Width, t.Desc.Height, Math.Max(1, t.Desc.SampleCount), true);
            }
            record.ColorCount = pass.ColorCount;
            if (!pass.Depth.Texture.IsNull)
            {
                var d = _textures.Get(pass.Depth.Texture.Value);
                record.Depth = DepthTarget(d.Native, pass.Depth);
                record.HasDepth = true;
                depthFormat = d.Desc.Format;
                if (!sizeSet) (record.Width, record.Height, _passSamples) = (d.Desc.Width, d.Desc.Height, Math.Max(1, d.Desc.SampleCount));
            }
        }
        _passFormats = new TargetFormats(colors[0], colors[1], colors[2], colors[3], depthFormat);
        _frame.Add(new Sdl3Command { Op = Sdl3Op.BeginPass, I0 = _frame.Passes.Count - 1 });
        _pass = record;
        _inPass = true;
        _passFresh = true;
        // SDL semantics, as on GL: the whole target as viewport, no scissor (replay sets both at the pass's start).
        _viewport = new RectI(0, 0, record.Width, record.Height);
        (_minDepth, _maxDepth) = (0, 1);
        _scissor = null;
        _pipeline = null;
        _pipelineNative = 0;
        ForgetPassBindings();
    }

    private static SDL.GPUColorTargetInfo ColorTarget(nint texture, in ColorAttachment c, nint resolve)
    {
        var info = new SDL.GPUColorTargetInfo
        {
            Texture = texture,
            LoadOp = Load(c.Load),
            ClearColor = Sdl3Formats.Clear(c.ClearColor),
            StoreOp = c.Store switch
            {
                StoreOp.DontCare => SDL.GPUStoreOp.DontCare,
                StoreOp.Resolve when resolve != 0 => SDL.GPUStoreOp.Resolve,
                _ => SDL.GPUStoreOp.Store,
            },
            ResolveTexture = resolve,
        };
        return info;
    }

    private static SDL.GPUDepthStencilTargetInfo DepthTarget(nint texture, in DepthAttachment d) => new()
    {
        Texture = texture,
        LoadOp = Load(d.Load),
        ClearDepth = d.ClearDepth,
        StoreOp = d.Store == StoreOp.DontCare ? SDL.GPUStoreOp.DontCare : SDL.GPUStoreOp.Store,
        StencilLoadOp = SDL.GPULoadOp.DontCare,
        StencilStoreOp = SDL.GPUStoreOp.DontCare,
    };

    private static SDL.GPULoadOp Load(LoadOp op) => op switch
    {
        LoadOp.Clear => SDL.GPULoadOp.Clear,
        LoadOp.DontCare => SDL.GPULoadOp.DontCare,
        _ => SDL.GPULoadOp.Load,
    };

    /// <inheritdoc />
    public void EndRenderPass()
    {
        if (!_inPass) throw new InvalidOperationException("EndRenderPass outside a render pass.");
        _frame.Add(new Sdl3Command { Op = Sdl3Op.EndPass });
        _inPass = false;
        _pass = null;
        _pipeline = null;
        _pipelineNative = 0;
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void SetViewport(in RectI viewport, float minDepth = 0, float maxDepth = 1)
    {
        _viewport = viewport;
        (_minDepth, _maxDepth) = (minDepth, maxDepth);
        if (_inPass) RecordViewport(viewport, minDepth, maxDepth);
    }

    /// <inheritdoc />
    /// <remarks>SDL has no "scissor off": null is the whole target.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void SetScissor(in RectI? scissor)
    {
        _scissor = scissor;
        if (_inPass) RecordScissor(scissor ?? FullTarget);
    }

    private RectI FullTarget => new(0, 0, _pass!.Width, _pass.Height);

    private void RecordViewport(in RectI r, float min, float max) =>
        _frame.Add(new Sdl3Command { Op = Sdl3Op.Viewport, I0 = r.X, I1 = r.Y, I2 = r.Width, I3 = r.Height, F0 = min, F1 = max });

    /// <summary>Records a scissor clipped to the target (Vulkan rejects negative offsets).</summary>
    private void RecordScissor(in RectI r)
    {
        var x0 = Math.Clamp(r.X, 0, _pass!.Width);
        var y0 = Math.Clamp(r.Y, 0, _pass.Height);
        var x1 = Math.Clamp(r.X + r.Width, x0, _pass.Width);
        var y1 = Math.Clamp(r.Y + r.Height, y0, _pass.Height);
        _frame.Add(new Sdl3Command { Op = Sdl3Op.Scissor, I0 = x0, I1 = y0, I2 = x1 - x0, I3 = y1 - y0 });
    }

    /// <inheritdoc />
    /// <remarks>
    /// A clear that covers the whole target as the pass's first command becomes the pass's load op. Otherwise a clear
    /// quad: the built-in clear program in a pipeline for the pass's formats, drawn with viewport and scissor =
    /// <paramref name="rect"/> and the depth range pinned to <paramref name="depth"/> (depth test Always, write on); then
    /// the previous pipeline, viewport and scissor are recorded again.
    /// </remarks>
    public void ClearRect(in RectI rect, Color? color, float? depth)
    {
        RequirePass("ClearRect");
        var pass = _pass!;
        var clearColor = color.HasValue && pass.ColorCount > 0;
        var clearDepth = depth.HasValue && pass.HasDepth;
        if (!clearColor && !clearDepth) return;
        if (_passFresh && rect.X <= 0 && rect.Y <= 0 && rect.X + rect.Width >= pass.Width && rect.Y + rect.Height >= pass.Height)
        {
            if (clearColor)
                for (var i = 0; i < pass.ColorCount; i++)
                {
                    pass.Colors[i].LoadOp = SDL.GPULoadOp.Clear;
                    pass.Colors[i].ClearColor = Sdl3Formats.Clear(i == 0 ? color!.Value : default); // M22 S4: G-buffer targets to zero
                }
            if (clearDepth)
            {
                pass.Depth.LoadOp = SDL.GPULoadOp.Clear;
                pass.Depth.ClearDepth = depth!.Value;
            }
            return;
        }
        _passFresh = false;
        var shader = ClearShader(pass.ColorCount);
        var pipeline = _pipelines.Get(_pipelines.Get(new PipelineDesc(shader, VertexLayout.Empty, Primitive.Triangles, BlendState.None,
            clearDepth ? new DepthState(true, true, CompareOp.Always) : DepthState.None, CullMode.None, true, clearColor ? ColorMask.All : ColorMask.None,
            _passFormats, _passSamples))).Item;
        _frame.Add(new Sdl3Command { Op = Sdl3Op.BindPipeline, Target = PipelineNative(pipeline, _passSamples) });
        var d = depth ?? 0;
        RecordViewport(rect, clearDepth ? d : 0, clearDepth ? d : 1);
        RecordScissor(rect);
        if (pass.ColorCount > 0)
        {
            var c = color ?? default;
            ReadOnlySpan<float> rgba = [c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f];
            var at = _frame.AddUniforms(MemoryMarshal.AsBytes(rgba));
            _frame.Add(new Sdl3Command { Op = Sdl3Op.PushUniforms, Data = at, I0 = 0, I1 = 16, I2 = 0 });
        }
        _frame.Add(new Sdl3Command { Op = Sdl3Op.Draw, I0 = 3, I1 = 1, I2 = 0 });
        // Back to the pass's state: the clear quad's pipeline replaced the bound one and its push the program's block.
        if (_pipelineNative != 0) _frame.Add(new Sdl3Command { Op = Sdl3Op.BindPipeline, Target = _pipelineNative });
        RecordViewport(_viewport, _minDepth, _maxDepth);
        RecordScissor(_scissor ?? FullTarget);
        _vertexSamplersBound = default;
        _fragmentSamplersBound = default;
        _vertexStorageBound = default;
        _fragmentStorageBound = default;
        _pushed = null;
    }

    /// <summary>The built-in clear program for <paramref name="colors"/> colour targets: a full-screen triangle writing the colour from fragment slot 0.</summary>
    private GpuShader ClearShader(int colors)
    {
        if (!_clearShaders[colors].IsNull) return _clearShaders[colors];
        var result = CreateShader(ClearProgram(colors));
        if (!result.Ok) throw new InvalidOperationException("The SDL3 clear program failed to compile: " + result.Log);
        return _clearShaders[colors] = result.Shader;
    }

    /// <summary>The clear program's description for <paramref name="colors"/> (0..4) colour targets (also translated by the MSL checks).</summary>
    internal static ShaderDesc ClearProgram(int colors)
    {
        const string vertex = """
            #version 330
            void main()
            {
                gl_Position = vec4(gl_VertexID == 1 ? 3.0 : -1.0, gl_VertexID == 2 ? 3.0 : -1.0, 0.0, 1.0);
            }
            """;
        var fragment = new System.Text.StringBuilder("#version 330\n");
        if (colors > 0) fragment.Append("uniform vec4 clearColor;\n");
        for (var i = 0; i < colors; i++) fragment.Append("layout(location = ").Append(i).Append(") out vec4 yetiClear").Append(i).Append(";\n");
        fragment.Append("void main()\n{\n");
        for (var i = 0; i < colors; i++) fragment.Append("    yetiClear").Append(i).Append(i == 0 ? " = clearColor;\n" : " = vec4(0.0);\n"); // M22 S4: G-buffer targets to zero
        fragment.Append("}\n");
        return new ShaderDesc(
            ShaderPreprocessor.Prepare(vertex, ShaderStage.Vertex, "", _ => null, GpuConventions.Sdl3),
            ShaderPreprocessor.Prepare(fragment.ToString(), ShaderStage.Fragment, "", _ => null, GpuConventions.Sdl3), $"clear quad ({colors} colours)");
    }

    // ------------------------------------------------------------------ bindings and draws

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void BindPipeline(GpuPipeline pipeline)
    {
        RequirePass("BindPipeline");
        var record = _pipelines.Get(pipeline).Item;
        var native = PipelineNative(record, _passSamples);
        if (native == _pipelineNative && ReferenceEquals(record, _pipeline)) return;
        _frame.Add(new Sdl3Command { Op = Sdl3Op.BindPipeline, Target = native });
        if (!ReferenceEquals(_pipeline?.Program, record.Program))
        {
            _vertexSamplersBound = default;
            _fragmentSamplersBound = default;
            _vertexStorageBound = default;
            _fragmentStorageBound = default;
        }
        _pipeline = record;
        _pipelineNative = native;
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void BindVertexBuffers(int firstSlot, ReadOnlySpan<BufferSlice> buffers)
    {
        for (var i = 0; i < buffers.Length; i++)
        {
            var slice = buffers[i];
            _vertexWanted[firstSlot + i] = slice.Buffer.IsNull ? default : (_buffers.Get(slice.Buffer.Value).Native, slice.Offset);
        }
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void BindIndexBuffer(BufferSlice buffer, IndexFormat format) =>
        _indexWanted = buffer.Buffer.IsNull ? default : (_buffers.Get(buffer.Buffer.Value).Native, buffer.Offset, format);

    /// <inheritdoc />
    /// <remarks>Updates the unit table; the stage's slots are bound at the next draw that needs them.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void BindTextures(ReadOnlySpan<TextureBinding> textures)
    {
        foreach (var t in textures)
        {
            if ((uint)t.Unit >= MaxUnits) throw new ArgumentOutOfRangeException(nameof(textures), $"Texture unit {t.Unit} is past {MaxUnits - 1}.");
            nint texture = 0, sampler = 0;
            if (!t.Texture.IsNull)
            {
                var record = SampledTexture(t.Texture);
                texture = record.Native;
                sampler = !t.Sampler.IsNull && t.Sampler.Value < _samplerNatives.Count
                    ? _samplerNatives[(int)t.Sampler.Value]
                    : _samplerNatives[(int)GetSampler(record.Sampler).Value];
            }
            if (_unitTexture[t.Unit] == texture && _unitSampler[t.Unit] == sampler) continue;
            _unitTexture[t.Unit] = texture;
            _unitSampler[t.Unit] = sampler;
            _unitVersion++;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Merges the set members into the program's CPU block; it is pushed at the program's next draw, and only if a
    /// member's bytes changed (as the GL device skips unchanged uniforms), so draws that repeat the same values share
    /// one push per pass.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void PushUniforms(UniformBlock block)
    {
        var program = _shaders.Get(block.Shader.Value);
        var members = program.Reflection.Members;
        if (block.Data.Length < program.Reflection.BlockSize) throw new ArgumentException("The uniform block is too short for its shader.", nameof(block));
        var shadow = program.Shadow.AsSpan();
        for (var i = 0; i < members.Count; i++)
        {
            if (!block.IsSet(i)) continue;
            var m = members[i];
            var value = block.Data.Slice(m.Offset, m.Size);
            var current = shadow.Slice(m.Offset, m.Size);
            if (value.SequenceEqual(current)) continue;
            value.CopyTo(current);
            program.Dirty = true;
        }
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0)
    {
        PrepareDraw(false, firstInstance, instanceCount);
        _frame.Add(new Sdl3Command { Op = Sdl3Op.Draw, I0 = vertexCount, I1 = instanceCount, I2 = firstVertex });
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int baseVertex = 0, int firstInstance = 0)
    {
        PrepareDraw(true, firstInstance, instanceCount);
        _frame.Add(new Sdl3Command { Op = Sdl3Op.DrawIndexed, I0 = indexCount, I1 = instanceCount, I2 = firstIndex, I3 = baseVertex });
    }

    /// <summary>
    /// Records what the draw needs that the pass doesn't have yet: vertex streams (per-instance ones offset by
    /// <paramref name="firstInstance"/> × stride, so SDL's first instance stays 0 and <c>gl_InstanceID</c> matches GL),
    /// the defaults stream (on Metal, one covering <paramref name="instanceCount"/>), the index buffer, each stage's
    /// samplers and the program's uniforms.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void PrepareDraw(bool indexed, int firstInstance, int instanceCount)
    {
        RequirePass(indexed ? "DrawIndexed" : "Draw");
        var pipeline = _pipeline ?? throw new InvalidOperationException("A draw with no pipeline bound in this pass.");
        _passFresh = false;
        var streams = pipeline.Desc.Layout.Streams;
        for (var s = 0; s < streams.Count; s++)
        {
            var (buffer, offset) = _vertexWanted[s];
            if (buffer == 0) throw new InvalidOperationException($"A draw with no vertex buffer bound at slot {s}.");
            var stream = streams[s];
            if (stream.PerInstance) offset += firstInstance * stream.Stride;
            if (_vertexBound[s] == (buffer, offset)) continue;
            _frame.Add(new Sdl3Command { Op = Sdl3Op.BindVertex, I0 = s, Target = buffer, I1 = offset });
            _vertexBound[s] = (buffer, offset);
        }
        var slot = pipeline.DefaultsSlot;
        if (slot >= 0)
        {
            var defaults = _instanceDefaults ? DefaultsFor(instanceCount) : _defaults;
            if (_vertexBound[slot] != (defaults, 0))
            {
                _frame.Add(new Sdl3Command { Op = Sdl3Op.BindVertex, I0 = slot, Target = defaults, I1 = 0 });
                _vertexBound[slot] = (defaults, 0);
            }
        }
        if (indexed)
        {
            if (_indexWanted.Buffer == 0) throw new InvalidOperationException("DrawIndexed with no index buffer bound.");
            if (_indexBound != _indexWanted)
            {
                _frame.Add(new Sdl3Command { Op = Sdl3Op.BindIndex, Target = _indexWanted.Buffer, I0 = _indexWanted.Offset, I1 = _indexWanted.Format == IndexFormat.UInt32 ? 1 : 0 });
                _indexBound = _indexWanted;
            }
        }
        var program = pipeline.Program;
        var compiled = program.Program;
        if (compiled.Vertex.NumSamplers > 0 && _vertexSamplersBound != (program, _unitVersion))
        {
            RecordSamplers(Sdl3Op.VertexSamplers, compiled.Vertex.SamplerUnits);
            _vertexSamplersBound = (program, _unitVersion);
        }
        if (compiled.Fragment.NumSamplers > 0 && _fragmentSamplersBound != (program, _unitVersion))
        {
            RecordSamplers(Sdl3Op.FragmentSamplers, compiled.Fragment.SamplerUnits);
            _fragmentSamplersBound = (program, _unitVersion);
        }
        if (compiled.Vertex.StorageTextureSlots.Length + compiled.Vertex.StorageBufferSlots.Length > 0 && _vertexStorageBound != (program, _storageVersion))
        {
            RecordStorage(Sdl3Op.VertexStorageTextures, compiled.Vertex.StorageTextureSlots, texture: true);
            RecordStorage(Sdl3Op.VertexStorageBuffers, compiled.Vertex.StorageBufferSlots, texture: false);
            _vertexStorageBound = (program, _storageVersion);
        }
        if (compiled.Fragment.StorageTextureSlots.Length + compiled.Fragment.StorageBufferSlots.Length > 0 && _fragmentStorageBound != (program, _storageVersion))
        {
            RecordStorage(Sdl3Op.FragmentStorageTextures, compiled.Fragment.StorageTextureSlots, texture: true);
            RecordStorage(Sdl3Op.FragmentStorageBuffers, compiled.Fragment.StorageBufferSlots, texture: false);
            _fragmentStorageBound = (program, _storageVersion);
        }
        if (program.Dirty || !ReferenceEquals(_pushed, program))
        {
            int vertexBytes = compiled.Vertex.UniformBytes, fragmentBytes = compiled.Fragment.UniformBytes;
            var bytes = Math.Max(vertexBytes, fragmentBytes);
            if (bytes > 0)
            {
                var at = _frame.AddUniforms(program.Shadow.AsSpan(0, bytes));
                _frame.Add(new Sdl3Command { Op = Sdl3Op.PushUniforms, Data = at, I0 = vertexBytes, I1 = fragmentBytes, I2 = 0 });
            }
            program.Dirty = false;
            _pushed = program;
        }
    }

    /// <summary>Records one stage's sampler slots from the unit table; units left unbound read the (0,0,0,1) texture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    private void RecordSamplers(Sdl3Op op, int[] units)
    {
        var start = _frame.Samplers.Count;
        foreach (var unit in units)
        {
            var texture = _unitTexture[unit];
            var sampler = _unitSampler[unit];
            if (texture == 0)
            {
                var black = _textures.Get(_black.Value);
                texture = black.Native;
                sampler = _samplerNatives[(int)GetSampler(black.Sampler).Value];
            }
            _frame.Samplers.Add(new SDL.GPUTextureSamplerBinding { Texture = texture, Sampler = sampler });
        }
        _frame.Add(new Sdl3Command { Op = op, Data = start, Length = units.Length });
    }

    /// <summary>
    /// Records one stage's (or a compute shader's read-only) storage slots from the slot table; nothing is recorded for
    /// none. An unbound slot throws (there is no neutral storage to read), as does one the open compute pass writes.
    /// </summary>
    private void RecordStorage(Sdl3Op op, int[] slots, bool texture)
    {
        if (slots.Length == 0) return;
        var start = _frame.Natives.Count;
        foreach (var slot in slots)
        {
            var native = texture ? _storageTexture[slot] : _storageBuffer[slot];
            if (native == 0)
                throw new InvalidOperationException($"Nothing is bound at storage {(texture ? "texture" : "buffer")} slot {slot}, which the bound shader reads (BindStorage).");
            if (_inCompute && IsWritten(native, texture))
                throw new InvalidOperationException($"The storage {(texture ? "texture" : "buffer")} at slot {slot} is written by the compute pass; SDL3 can't also bind it read-only in it.");
            _frame.Natives.Add(native);
        }
        _frame.Add(new Sdl3Command { Op = op, Data = start, Length = slots.Length });
    }

    private bool IsWritten(nint native, bool texture)
    {
        for (var i = 0; i < StorageSlots.Count; i++)
            if (texture ? _writeTexture[i].Texture == native : _writeBuffer[i] == native) return true;
        return false;
    }

    // ------------------------------------------------------------------ M22: storage, indirect draws, compute

    /// <inheritdoc />
    public void BindStorage(ReadOnlySpan<StorageBinding> storage)
    {
        if (!_inPass && !_inCompute) throw new InvalidOperationException("BindStorage outside a render or compute pass.");
        foreach (var b in storage)
        {
            var native = StorageNative(b, "BindStorage");
            if (_inPass && b.IsTexture && (_textures.Get(b.Texture.Value).Desc.Usage & TextureUsage.Sampled) != 0)
                throw new ArgumentException($"BindStorage in a render pass: storage texture slot {b.Slot} also has Sampled usage, and SDL3 can't read "
                    + "one texture both ways in graphics stages; sample it (BindTextures) instead.", nameof(storage));
            ref var entry = ref b.IsTexture ? ref _storageTexture[b.Slot] : ref _storageBuffer[b.Slot];
            if (entry == native) continue;
            entry = native;
            _storageVersion++;
        }
    }

    /// <summary>The SDL object of a storage binding, checked: one resource, a slot in range, the Storage usage.</summary>
    private nint StorageNative(in StorageBinding b, string what)
    {
        if ((uint)b.Slot >= StorageSlots.Count) throw new ArgumentOutOfRangeException(nameof(b), $"{what}: storage slot {b.Slot} is past {StorageSlots.Count - 1}.");
        if (b.IsTexture == !b.Buffer.IsNull) throw new ArgumentException($"{what}: slot {b.Slot} needs exactly one of a buffer and a texture.", nameof(b));
        if (b.IsTexture)
        {
            var t = _textures.Get(b.Texture.Value);
            if ((t.Desc.Usage & TextureUsage.Storage) == 0) throw new ArgumentException($"{what}: the texture '{t.Desc.Name}' has no Storage usage.", nameof(b));
            return t.Native;
        }
        var buffer = _buffers.Get(b.Buffer.Value);
        if ((buffer.Desc.Usage & BufferUsage.Storage) == 0) throw new ArgumentException($"{what}: the buffer '{buffer.Desc.Name}' has no Storage usage.", nameof(b));
        return buffer.Native;
    }

    /// <summary>
    /// The SDL buffer and offset of indirect arguments: a buffer with the Indirect usage (not a transient slice: the ring
    /// is synchronized for vertex reads, so SDL wouldn't order its upload before the indirect read).
    /// </summary>
    private (nint Buffer, int Offset) IndirectArgs(BufferSlice args, string what)
    {
        var b = _buffers.Get(args.Buffer.Value);
        if ((b.Desc.Usage & BufferUsage.Indirect) == 0) throw new ArgumentException($"{what}: the buffer '{b.Desc.Name}' has no Indirect usage.", nameof(args));
        if (args.Offset < 0 || args.Offset % 4 != 0) throw new ArgumentException($"{what}: offset {args.Offset} isn't a multiple of 4.", nameof(args));
        return (b.Native, args.Offset);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <c>SDL_DrawGPUPrimitivesIndirect</c> with the count (SDL loops single draws where the GPU lacks multi-draw). The
    /// arguments' <c>firstInstance</c> must be 0 (<see cref="IndirectArgs"/>); on Metal, defaulted inputs cover the
    /// defaults buffer's current instances.
    /// </remarks>
    public void DrawIndirect(BufferSlice args, int drawCount = 1)
    {
        var (buffer, offset) = IndirectArgs(args, "DrawIndirect");
        PrepareDraw(false, 0, Math.Max(1, _defaultsInstances));
        _frame.Add(new Sdl3Command { Op = Sdl3Op.DrawIndirect, Target = buffer, I0 = offset, I1 = drawCount });
    }

    /// <inheritdoc />
    public void DrawIndexedIndirect(BufferSlice args, int drawCount = 1)
    {
        var (buffer, offset) = IndirectArgs(args, "DrawIndexedIndirect");
        PrepareDraw(true, 0, Math.Max(1, _defaultsInstances));
        _frame.Add(new Sdl3Command { Op = Sdl3Op.DrawIndexedIndirect, Target = buffer, I0 = offset, I1 = drawCount });
    }

    /// <inheritdoc />
    public void BeginComputePass(ReadOnlySpan<StorageBinding> writes, string? name = null)
    {
        if (!_inFrame) throw new InvalidOperationException("BeginComputePass outside a frame.");
        if (_inPass) throw new InvalidOperationException("BeginComputePass inside a render pass.");
        if (_inCompute) throw new InvalidOperationException("BeginComputePass inside a compute pass.");
        Array.Clear(_writeTexture);
        Array.Clear(_writeBuffer);
        foreach (var w in writes)
        {
            var native = StorageNative(w, "BeginComputePass");
            if (w.IsTexture)
            {
                var desc = _textures.Get(w.Texture.Value).Desc;
                if (w.MipLevel < 0 || w.MipLevel >= Math.Max(1, desc.MipLevels)) throw new ArgumentOutOfRangeException(nameof(writes), $"BeginComputePass: mip {w.MipLevel} of '{desc.Name}'.");
                if (_writeTexture[w.Slot].Texture != 0) throw new ArgumentException($"BeginComputePass: two texture writes on slot {w.Slot}.", nameof(writes));
                _writeTexture[w.Slot] = (native, w.MipLevel);
            }
            else
            {
                if (_writeBuffer[w.Slot] != 0) throw new ArgumentException($"BeginComputePass: two buffer writes on slot {w.Slot}.", nameof(writes));
                _writeBuffer[w.Slot] = native;
            }
        }
        _computeGroup = name != null && _debug;
        if (_computeGroup) PushDebugGroup(name!);
        _inCompute = true;
        _segment = null;
        _computePipeline = null;
    }

    /// <inheritdoc />
    public void EndComputePass()
    {
        if (!_inCompute) throw new InvalidOperationException("EndComputePass outside a compute pass.");
        if (_segment != null) _frame.Add(new Sdl3Command { Op = Sdl3Op.EndCompute });
        _segment = null;
        _inCompute = false;
        Array.Clear(_writeTexture);
        Array.Clear(_writeBuffer);
        if (_computeGroup) PopDebugGroup();
        _computeGroup = false;
    }

    /// <inheritdoc />
    public void BindComputePipeline(GpuComputePipeline pipeline)
    {
        if (!_inCompute) throw new InvalidOperationException("BindComputePipeline outside a compute pass.");
        _computePipeline = _computePipelines.Get(pipeline.Value);
    }

    /// <inheritdoc />
    public void Dispatch(int groupsX, int groupsY = 1, int groupsZ = 1)
    {
        PrepareDispatch("Dispatch");
        _frame.Add(new Sdl3Command { Op = Sdl3Op.Dispatch, I0 = groupsX, I1 = groupsY, I2 = groupsZ });
    }

    /// <inheritdoc />
    public void DispatchIndirect(BufferSlice args)
    {
        var (buffer, offset) = IndirectArgs(args, "DispatchIndirect");
        PrepareDispatch("DispatchIndirect");
        _frame.Add(new Sdl3Command { Op = Sdl3Op.DispatchIndirect, Target = buffer, I0 = offset });
    }

    /// <summary>
    /// Records what the dispatch needs: an SDL compute pass whose read-write bindings follow the bound shader's layout
    /// (a new one when the open one's differs), then the pipeline, samplers, read-only storage and uniforms.
    /// </summary>
    private void PrepareDispatch(string what)
    {
        if (!_inCompute) throw new InvalidOperationException($"{what} outside a compute pass.");
        var pipeline = _computePipeline ?? throw new InvalidOperationException($"{what} with no compute pipeline bound in this pass.");
        var program = pipeline.Program;
        var compute = program.Compute!;
        if (_segment == null || !compute.ReadWriteTextures.AsSpan().SequenceEqual(_segment.ReadWriteTextures)
            || !compute.ReadWriteBuffers.AsSpan().SequenceEqual(_segment.ReadWriteBuffers))
        {
            if (_segment != null) _frame.Add(new Sdl3Command { Op = Sdl3Op.EndCompute });
            var textures = _frame.TextureWrites.Count;
            foreach (var slot in compute.ReadWriteTextures)
            {
                var (texture, mip) = _writeTexture[slot];
                if (texture == 0) throw new InvalidOperationException($"{what}: the compute shader writes storage texture slot {slot}, which BeginComputePass didn't declare.");
                _frame.TextureWrites.Add(new SDL.GPUStorageTextureReadWriteBinding { Texture = texture, MipLevel = (uint)mip });
            }
            var buffers = _frame.BufferWrites.Count;
            foreach (var slot in compute.ReadWriteBuffers)
            {
                var buffer = _writeBuffer[slot];
                if (buffer == 0) throw new InvalidOperationException($"{what}: the compute shader writes storage buffer slot {slot}, which BeginComputePass didn't declare.");
                _frame.BufferWrites.Add(new SDL.GPUStorageBufferReadWriteBinding { Buffer = buffer });
            }
            _frame.Add(new Sdl3Command
            {
                Op = Sdl3Op.BeginCompute, Data = textures, Length = compute.ReadWriteTextures.Length, I0 = buffers, I1 = compute.ReadWriteBuffers.Length,
            });
            _segment = compute;
            _computeBound = 0;
            _computeSamplersBound = default;
            _computeStorageBound = default;
            _computePushed = null;
        }
        if (_computeBound != pipeline.Native)
        {
            _frame.Add(new Sdl3Command { Op = Sdl3Op.BindComputePipeline, Target = pipeline.Native });
            _computeBound = pipeline.Native;
        }
        if (compute.SamplerUnits.Length > 0 && _computeSamplersBound != (program, _unitVersion))
        {
            RecordSamplers(Sdl3Op.ComputeSamplers, compute.SamplerUnits);
            _computeSamplersBound = (program, _unitVersion);
        }
        if (compute.ReadOnlyTextures.Length + compute.ReadOnlyBuffers.Length > 0 && _computeStorageBound != (program, _storageVersion))
        {
            RecordStorage(Sdl3Op.ComputeStorageTextures, compute.ReadOnlyTextures, texture: true);
            RecordStorage(Sdl3Op.ComputeStorageBuffers, compute.ReadOnlyBuffers, texture: false);
            _computeStorageBound = (program, _storageVersion);
        }
        if (program.Dirty || !ReferenceEquals(_computePushed, program))
        {
            if (compute.UniformBytes > 0)
            {
                var at = _frame.AddUniforms(program.Shadow.AsSpan(0, compute.UniformBytes));
                _frame.Add(new Sdl3Command { Op = Sdl3Op.PushComputeUniforms, Data = at, I0 = compute.UniformBytes });
            }
            program.Dirty = false;
            _computePushed = program;
        }
    }

    // ------------------------------------------------------------------ readback, timers, labels

    /// <inheritdoc />
    /// <remarks>
    /// Downloaded at its position in the frame into a transfer buffer; <see cref="EndFrame"/> waits for the frame's fence
    /// and delivers it. The window (default source) is resolved first with MSAA, and its rows are flipped to top-down as
    /// on GL. Depth24 stored as D24 is converted to floats (as GL reads it).
    /// </remarks>
    public void Readback(GpuTexture source, Action<ImageData> done)
    {
        RequireOutsidePass("Readback");
        ArgumentNullException.ThrowIfNull(done);
        Sdl3ReadbackRecord record;
        if (source.IsNull)
            record = new Sdl3ReadbackRecord(WindowImage, _backWidth, _backHeight, TextureFormat.Rgba8, SDL.GPUTextureFormat.R8G8B8A8Unorm, true, done);
        else
        {
            var t = _textures.Get(source.Value);
            if (t.Desc.SampleCount > 1) throw new ArgumentException("A multisampled texture can't be read back; resolve it first.", nameof(source));
            if (t.Desc.Is3D) throw new ArgumentException($"Readback of '{t.Desc.Name}', a 3D texture: not supported.", nameof(source));
            if (t.Desc.Format.IsBlockCompressed()) throw new ArgumentException($"Readback of '{t.Desc.Name}', a {t.Desc.Format} texture: compressed textures can't be read back.", nameof(source));
            record = new Sdl3ReadbackRecord(t.Native, t.Desc.Width, t.Desc.Height, t.Desc.Format, t.Format, false, done);
        }
        _frame.Readbacks.Add(record);
        _frame.Add(new Sdl3Command { Op = Sdl3Op.Readback, I0 = _frame.Readbacks.Count - 1 });
    }

    /// <inheritdoc />
    /// <remarks>A no-op: SDL_gpu has no timestamp queries (<see cref="GpuCaps.TimestampQueries"/> is false).</remarks>
    public void Timestamp(int query) { }

    /// <inheritdoc />
    public void PushDebugGroup(string name)
    {
        _frame.Strings.Add(name);
        _frame.Add(new Sdl3Command { Op = Sdl3Op.PushGroup, I0 = _frame.Strings.Count - 1 });
    }

    /// <inheritdoc />
    public void PopDebugGroup() => _frame.Add(new Sdl3Command { Op = Sdl3Op.PopGroup });

    private void RequirePass(string what)
    {
        if (!_inPass) throw new InvalidOperationException($"{what} outside a render pass{(_inCompute ? " (inside a compute pass)" : "")}.");
    }

    private bool _reportedUploadInPass;

    /// <summary>Uploads belong between passes; one inside a pass is still hoisted (legal for data nothing read yet) and reported once.</summary>
    private void RequireUploadPosition(string what)
    {
        if (!_inPass && !_inCompute)
        {
            RequireOutsidePass(what);
            return;
        }
        if (_reportedUploadInPass) return;
        _reportedUploadInPass = true;
        Warning?.Invoke($"{what} inside a render pass: SDL3 moves it to the frame's leading copy pass, which is only right if nothing read the region earlier in the frame (upload between passes).");
    }

    private void RequireOutsidePass(string what)
    {
        if (!_inFrame) throw new InvalidOperationException($"{what} on the command list outside a frame (use the device's Upload* calls at load time).");
        if (_inPass || _inCompute)
            throw new InvalidOperationException($"{what} inside a {(_inPass ? "render" : "compute")} pass (uploads, copies and readbacks happen between passes).");
    }

    // ------------------------------------------------------------------ pipelines

    private Sdl3PipelineRecord CreatePipelineRecord(PipelineDesc desc)
    {
        var record = new Sdl3PipelineRecord(desc, _shaders.Get(desc.Shader.Value));
        PipelineNative(record, Math.Max(1, desc.SampleCount)); // created now: GetPipeline is the warm-up point
        return record;
    }

    private void ReleasePipelineRecord(Sdl3PipelineRecord record)
    {
        for (var i = 0; i < record.Natives.Length; i++)
        {
            if (record.Natives[i] != 0) _api.ReleasePipeline(record.Natives[i]);
            record.Natives[i] = 0;
        }
    }

    /// <summary>
    /// The SDL pipeline for <paramref name="record"/> at <paramref name="samples"/> (the pass's count: window passes
    /// declare 1 but the back buffer may be multisampled), created on first use (design 2.5).
    /// </summary>
    private nint PipelineNative(Sdl3PipelineRecord record, int samples)
    {
        var index = Sdl3Formats.SampleIndex(samples);
        if (record.Natives[index] != 0) return record.Natives[index];
        var desc = record.Desc;
        var program = record.Program;
        var streams = desc.Layout.Streams;
        var buffers = new List<SDL.GPUVertexBufferDescription>(streams.Count + 1);
        var attributes = new List<SDL.GPUVertexAttribute>();
        Span<bool> fed = stackalloc bool[32];
        for (var s = 0; s < streams.Count; s++)
        {
            var stream = streams[s];
            buffers.Add(new SDL.GPUVertexBufferDescription
            {
                Slot = (uint)s,
                Pitch = (uint)stream.Stride,
                InputRate = stream.PerInstance ? SDL.GPUVertexInputRate.Instance : SDL.GPUVertexInputRate.Vertex,
            });
            foreach (var a in stream.Attributes)
            {
                attributes.Add(new SDL.GPUVertexAttribute { Location = (uint)a.Location, BufferSlot = (uint)s, Format = Sdl3Formats.Vertex(a.Format), Offset = (uint)a.Offset });
                if ((uint)a.Location < (uint)fed.Length) fed[a.Location] = true;
            }
        }
        // Inputs no stream feeds read the constant defaults stream (pitch 0): GL would give them its current attribute value.
        var defaultsSlot = streams.Count;
        foreach (var input in program.Program.Reflection.Inputs)
        {
            if ((uint)input.Location >= (uint)fed.Length || fed[input.Location]) continue;
            var integer = input.Name is "vertexBoneIndices" or "vertexBoneIds"; // uvec4 inputs (Sdl3ShaderRewrites)
            // A mat4 input takes four locations, and Vulkan needs an attribute on each (VUID-...-Input-07904; lavapipe's
            // validation caught the instance matrix on non-instanced draws). Reflection gives only the first location, so
            // the engine's one matrix input, the instance transform at 10..13 (AttributeLocations), is fed column by column.
            var columns = input.Location == AttributeLocations.InstanceTransform ? 4 : 1;
            for (var column = 0; column < columns; column++)
            {
                var location = input.Location + column;
                if ((uint)location >= (uint)fed.Length || fed[location]) continue;
                attributes.Add(new SDL.GPUVertexAttribute
                {
                    Location = (uint)location,
                    BufferSlot = (uint)defaultsSlot,
                    Format = integer ? SDL.GPUVertexElementFormat.Uint4 : SDL.GPUVertexElementFormat.Float4,
                    Offset = integer ? 16u : location == AttributeLocations.Color ? 32u : 0u, // see the defaults buffer
                });
                fed[location] = true;
            }
        }
        if (attributes.Count > 0 && attributes[^1].BufferSlot == defaultsSlot)
        {
            // Vulkan: pitch 0, every vertex reads the same 48 bytes. Metal rejects stride 0 for per-vertex stepping, so there
            // it steps per instance over the pattern repeated for each instance (DefaultsFor).
            buffers.Add(_instanceDefaults
                ? new SDL.GPUVertexBufferDescription { Slot = (uint)defaultsSlot, Pitch = DefaultsBytes, InputRate = SDL.GPUVertexInputRate.Instance }
                : new SDL.GPUVertexBufferDescription { Slot = (uint)defaultsSlot, Pitch = 0, InputRate = SDL.GPUVertexInputRate.Vertex });
            record.DefaultsSlot = defaultsSlot;
        }

        var targets = new List<SDL.GPUColorTargetDescription>(4);
        foreach (var format in (ReadOnlySpan<TextureFormat>)[desc.Targets.Color0, desc.Targets.Color1, desc.Targets.Color2, desc.Targets.Color3])
        {
            if (format == TextureFormat.None) continue;
            targets.Add(new SDL.GPUColorTargetDescription { Format = Sdl3Formats.Texture(format, _depth24), BlendState = Blend(desc.Blend, desc.ColorWrite) });
        }
        var rasterizer = new SDL.GPURasterizerState
        {
            FillMode = SDL.GPUFillMode.Fill,
            CullMode = desc.Cull switch { CullMode.Back => SDL.GPUCullMode.Back, CullMode.Front => SDL.GPUCullMode.Front, _ => SDL.GPUCullMode.None },
            // Clip Y is negated (design 2.1), which mirrors the winding: invert the front face so culling and gl_FrontFacing match GL.
            FrontFace = desc.FrontCcw ? SDL.GPUFrontFace.Clockwise : SDL.GPUFrontFace.CounterClockwise,
        };
        rasterizer.EnableDepthClip = true;
        var stencil = new SDL.GPUStencilOpState
        {
            FailOp = SDL.GPUStencilOp.Keep, PassOp = SDL.GPUStencilOp.Keep, DepthFailOp = SDL.GPUStencilOp.Keep, CompareOp = SDL.GPUCompareOp.Always,
        };
        var depthState = new SDL.GPUDepthStencilState
        {
            CompareOp = desc.Depth.Test ? Sdl3Formats.Compare(desc.Depth.Compare) : SDL.GPUCompareOp.Always,
            BackStencilState = stencil,
            FrontStencilState = stencil,
        };
        // GL writes depth only while the test is on.
        depthState.EnableDepthTest = desc.Depth.Test;
        depthState.EnableDepthWrite = desc.Depth.Test && desc.Depth.Write;
        var targetInfo = new SDL.GPUGraphicsPipelineTargetInfo
        {
            NumColorTargets = (uint)targets.Count,
            DepthStencilFormat = desc.Targets.Depth == TextureFormat.None ? 0 : Sdl3Formats.Texture(desc.Targets.Depth, _depth24),
        };
        targetInfo.HasDepthStencilTarget = desc.Targets.Depth != TextureFormat.None;
        var info = new SDL.GPUGraphicsPipelineCreateInfo
        {
            VertexShader = program.Vertex,
            FragmentShader = program.Fragment,
            PrimitiveType = desc.Primitive switch
            {
                Primitive.Lines => SDL.GPUPrimitiveType.LineList,
                Primitive.Points => SDL.GPUPrimitiveType.PointList,
                _ => SDL.GPUPrimitiveType.TriangleList,
            },
            RasterizerState = rasterizer,
            MultisampleState = new SDL.GPUMultisampleState { SampleCount = Sdl3Formats.Samples(samples) },
            DepthStencilState = depthState,
            TargetInfo = targetInfo,
        };
        var created = ProfileNow();
        var native = _api.CreatePipeline(info, CollectionsMarshal.AsSpan(buffers), CollectionsMarshal.AsSpan(attributes), CollectionsMarshal.AsSpan(targets));
        ProfileCreated(created);
        if (native == 0) throw new InvalidOperationException($"SDL3 could not create a pipeline ({desc.Primitive}, {desc.Targets}, {samples}x): {_api.LastError}");
        return record.Natives[index] = native;
    }

    private static SDL.GPUColorTargetBlendState Blend(in BlendState blend, ColorMask mask)
    {
        var state = new SDL.GPUColorTargetBlendState
        {
            // Unused factors stay valid enums (0 is SDL's "invalid").
            SrcColorBlendFactor = blend.Enabled ? Sdl3Formats.Blend(blend.SrcRgb) : SDL.GPUBlendFactor.One,
            DstColorBlendFactor = blend.Enabled ? Sdl3Formats.Blend(blend.DstRgb) : SDL.GPUBlendFactor.Zero,
            ColorBlendOp = blend.Enabled ? Sdl3Formats.Blend(blend.OpRgb) : SDL.GPUBlendOp.Add,
            SrcAlphaBlendFactor = blend.Enabled ? Sdl3Formats.Blend(blend.SrcAlpha) : SDL.GPUBlendFactor.One,
            DstAlphaBlendFactor = blend.Enabled ? Sdl3Formats.Blend(blend.DstAlpha) : SDL.GPUBlendFactor.Zero,
            AlphaBlendOp = blend.Enabled ? Sdl3Formats.Blend(blend.OpAlpha) : SDL.GPUBlendOp.Add,
            ColorWriteMask = Sdl3Formats.Mask(mask),
        };
        state.EnableBlend = blend.Enabled;
        state.EnableColorWriteMask = true;
        return state;
    }
}

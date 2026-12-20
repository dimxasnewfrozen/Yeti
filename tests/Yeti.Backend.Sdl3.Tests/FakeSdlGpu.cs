using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SDL3;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// An <see cref="ISdlGpu"/> with no GPU: creations hand out increasing ids, every call is logged as one line, and
/// transfer buffers are real CPU memory. A download fills its transfer buffer with <see cref="DownloadFill"/>.
/// </summary>
internal sealed unsafe class FakeSdlGpu : ISdlGpu
{
    private nint _next = 100;
    private readonly Dictionary<nint, (nint Memory, uint Size)> _transfers = [];

    public List<string> Log { get; } = [];

    /// <summary>When set, nothing is logged or tracked in <see cref="Live"/> (and log lines aren't even formatted), so allocation tests see only the device's own allocations.</summary>
    public bool Quiet { get; set; }

    /// <summary>When set, <see cref="AcquireSwapchain"/> hands out a swapchain texture of this size, so the present blit runs.</summary>
    public (uint Width, uint Height)? Swapchain { get; set; }

    private void Note(string line)
    {
        if (!Quiet) Log.Add(line);
    }

    private void Note([InterpolatedStringHandlerArgument("")] ref LogLine line)
    {
        if (!Quiet) Log.Add(line.ToStringAndClear());
    }

    /// <summary>Formats a log line only when the fake isn't <see cref="Quiet"/> (the holes aren't evaluated otherwise).</summary>
    [InterpolatedStringHandler]
    public ref struct LogLine
    {
        private DefaultInterpolatedStringHandler _inner;

        public LogLine(int literalLength, int formattedCount, FakeSdlGpu fake, out bool enabled)
        {
            enabled = !fake.Quiet;
            _inner = enabled ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
        }

        public void AppendLiteral(string value) => _inner.AppendLiteral(value);

        public void AppendFormatted<T>(T value) => _inner.AppendFormatted(value);

        public string ToStringAndClear() => _inner.ToStringAndClear();
    }

    public HashSet<nint> Live { get; } = [];

    /// <summary>Pipelines created: their vertex buffer descriptions and attributes.</summary>
    public List<(SDL.GPUVertexBufferDescription[] Buffers, SDL.GPUVertexAttribute[] Attributes, SDL.GPUGraphicsPipelineCreateInfo Info)> Pipelines { get; } = [];

    /// <summary>The byte a download writes into every byte of its transfer buffer.</summary>
    public byte DownloadFill { get; set; } = 0x40;

    public bool HasD24 { get; set; } = true;

    public string DeviceName => "fake GPU";

    /// <summary>The SDL driver the fake pretends to be: <c>vulkan</c> (SPIR-V) or <c>metal</c> (MSL).</summary>
    public string DriverName { get; set; } = "vulkan";

    public SDL.GPUShaderFormat ShaderFormats => DriverName == "metal" ? SDL.GPUShaderFormat.MSL : SDL.GPUShaderFormat.SPIRV;

    /// <summary>Shaders created: their format, entry point and code.</summary>
    public List<(SDL.GPUShaderFormat Format, string EntryPoint, byte[] Code)> Shaders { get; } = [];

    public string LastError => "fake error";

    /// <summary>Only the lines from the first one starting with <paramref name="prefix"/> on.</summary>
    public List<string> From(string prefix) => Log.SkipWhile(l => !l.StartsWith(prefix, StringComparison.Ordinal)).ToList();

    private nint New(string what)
    {
        var id = _next++;
        if (Quiet) return id;
        Live.Add(id);
        Note($"Create{what} {id}");
        return id;
    }

    private void Release(string what, nint id)
    {
        Live.Remove(id);
        Note($"Release{what} {id}");
    }

    /// <summary>Formats the fake GPU reports as unsupported (besides D24 without <see cref="HasD24"/>).</summary>
    public HashSet<SDL.GPUTextureFormat> Unsupported { get; } = [];

    public bool SupportsFormat(SDL.GPUTextureFormat format, SDL.GPUTextureUsageFlags usage, SDL.GPUTextureType type = SDL.GPUTextureType.TextureType2D) =>
        (format != SDL.GPUTextureFormat.D24Unorm || HasD24) && !Unsupported.Contains(format);

    public bool SupportsSampleCount(SDL.GPUTextureFormat format, SDL.GPUSampleCount count) => count <= SDL.GPUSampleCount.SampleCount4;

    /// <summary>Buffers created, by id: their creation info (M22: usage flags).</summary>
    public Dictionary<nint, SDL.GPUBufferCreateInfo> Buffers { get; } = [];

    /// <summary>Textures created, by id: their creation info (M22: type, depth, usage).</summary>
    public Dictionary<nint, SDL.GPUTextureCreateInfo> Textures { get; } = [];

    public nint CreateBuffer(in SDL.GPUBufferCreateInfo info, string? name)
    {
        var id = New("Buffer");
        if (!Quiet) Buffers[id] = info;
        return id;
    }

    public nint CreateTexture(in SDL.GPUTextureCreateInfo info, string? name)
    {
        var id = New($"Texture {info.Format} {info.Width}x{info.Height}x{info.SampleCount}" + (info.LayerCountOrDepth > 1 ? $" depth={info.LayerCountOrDepth}" : ""));
        if (!Quiet) Textures[id] = info;
        return id;
    }

    public nint CreateSampler(in SDL.GPUSamplerCreateInfo info) => New("Sampler");

    /// <summary>How many more shader creations fail (return 0, as SDL does for SPIR-V it rejects).</summary>
    public int RejectShaders { get; set; }

    public nint CreateShader(in SDL.GPUShaderCreateInfo info, ReadOnlySpan<byte> code, string entryPoint)
    {
        if (!Quiet) Shaders.Add((info.Format, entryPoint, code.ToArray()));
        if (RejectShaders > 0)
        {
            RejectShaders--;
            Note($"RejectShader {info.Stage}");
            return 0;
        }
        return New($"Shader {info.Stage} samplers={info.NumSamplers} ubos={info.NumUniformBuffers}"
            + (info.NumStorageTextures + info.NumStorageBuffers > 0 ? $" storage={info.NumStorageTextures}/{info.NumStorageBuffers}" : ""));
    }

    /// <summary>Compute pipelines created (M22): their info (pointers not kept), entry point and code.</summary>
    public List<(SDL.GPUComputePipelineCreateInfo Info, string EntryPoint, byte[] Code)> ComputePipelines { get; } = [];

    /// <summary>How many more compute pipeline creations fail.</summary>
    public int RejectComputePipelines { get; set; }

    public nint CreateComputePipeline(in SDL.GPUComputePipelineCreateInfo info, ReadOnlySpan<byte> code, string entryPoint)
    {
        ComputePipelines.Add((info, entryPoint, code.ToArray()));
        if (RejectComputePipelines > 0)
        {
            RejectComputePipelines--;
            return 0;
        }
        return New($"ComputePipeline ro={info.NumReadonlyStorageTextures}/{info.NumReadonlyStorageBuffers} rw={info.NumReadwriteStorageTextures}/{info.NumReadwriteStorageBuffers} "
            + $"ubos={info.NumUniformBuffers} threads={info.ThreadcountX}x{info.ThreadcountY}x{info.ThreadcountZ}");
    }

    public void ReleaseComputePipeline(nint pipeline) => Release("ComputePipeline", pipeline);

    /// <summary>What a buffer download writes into its transfer buffer (default: <see cref="DownloadFill"/> in every byte).</summary>
    public Action<SDL.GPUBufferRegion, Span<byte>>? BufferDownload { get; set; }

    public void DownloadFromBuffer(nint copyPass, in SDL.GPUBufferRegion source, in SDL.GPUTransferBufferLocation destination)
    {
        Note($"DownloadFromBuffer {source.Buffer} offset={source.Offset} size={source.Size}");
        var bytes = TransferBytes(destination.TransferBuffer);
        if (BufferDownload != null) BufferDownload(source, bytes);
        else bytes.Fill(DownloadFill);
    }

    public void DrawIndirect(nint renderPass, nint buffer, uint offset, uint drawCount) => Note($"DrawIndirect {buffer}+{offset} x{drawCount}");

    public void DrawIndexedIndirect(nint renderPass, nint buffer, uint offset, uint drawCount) => Note($"DrawIndexedIndirect {buffer}+{offset} x{drawCount}");

    public void BindVertexStorageTextures(nint renderPass, ReadOnlySpan<nint> textures) => Note($"BindVertexStorageTextures {string.Join(",", textures.ToArray())}");

    public void BindVertexStorageBuffers(nint renderPass, ReadOnlySpan<nint> buffers) => Note($"BindVertexStorageBuffers {string.Join(",", buffers.ToArray())}");

    public void BindFragmentStorageTextures(nint renderPass, ReadOnlySpan<nint> textures) => Note($"BindFragmentStorageTextures {string.Join(",", textures.ToArray())}");

    public void BindFragmentStorageBuffers(nint renderPass, ReadOnlySpan<nint> buffers) => Note($"BindFragmentStorageBuffers {string.Join(",", buffers.ToArray())}");

    public nint BeginComputePass(nint commandBuffer, ReadOnlySpan<SDL.GPUStorageTextureReadWriteBinding> textures, ReadOnlySpan<SDL.GPUStorageBufferReadWriteBinding> buffers)
    {
        if (!Quiet)
            Note($"BeginComputePass textures=[{string.Join(",", textures.ToArray().Select(t => $"{t.Texture}@{t.MipLevel}"))}] buffers=[{string.Join(",", buffers.ToArray().Select(b => b.Buffer))}]");
        return 6;
    }

    public void EndComputePass(nint computePass) => Note("EndComputePass");

    public void BindComputePipeline(nint computePass, nint pipeline) => Note($"BindComputePipeline {pipeline}");

    public void BindComputeSamplers(nint computePass, ReadOnlySpan<SDL.GPUTextureSamplerBinding> bindings) =>
        Note($"BindComputeSamplers {string.Join(",", bindings.ToArray().Select(b => b.Texture))}");

    public void BindComputeStorageTextures(nint computePass, ReadOnlySpan<nint> textures) => Note($"BindComputeStorageTextures {string.Join(",", textures.ToArray())}");

    public void BindComputeStorageBuffers(nint computePass, ReadOnlySpan<nint> buffers) => Note($"BindComputeStorageBuffers {string.Join(",", buffers.ToArray())}");

    public void PushComputeUniforms(nint commandBuffer, uint slot, ReadOnlySpan<byte> data) => Note($"PushComputeUniforms {slot} {data.Length}");

    public void Dispatch(nint computePass, uint groupsX, uint groupsY, uint groupsZ) => Note($"Dispatch {groupsX}x{groupsY}x{groupsZ}");

    public void DispatchIndirect(nint computePass, nint buffer, uint offset) => Note($"DispatchIndirect {buffer}+{offset}");

    public nint CreatePipeline(in SDL.GPUGraphicsPipelineCreateInfo info, ReadOnlySpan<SDL.GPUVertexBufferDescription> buffers,
        ReadOnlySpan<SDL.GPUVertexAttribute> attributes, ReadOnlySpan<SDL.GPUColorTargetDescription> targets)
    {
        Pipelines.Add((buffers.ToArray(), attributes.ToArray(), info));
        return New("Pipeline");
    }

    /// <summary>When set, transfer buffers can't be created (return 0, as SDL does when out of memory).</summary>
    public bool FailTransfers { get; set; }

    public nint CreateTransferBuffer(SDL.GPUTransferBufferUsage usage, uint size)
    {
        if (FailTransfers) return 0;
        var id = New($"Transfer {usage} {size}");
        _transfers[id] = ((nint)NativeMemory.AllocZeroed(size), size);
        return id;
    }

    public void ReleaseBuffer(nint buffer) => Release("Buffer", buffer);

    public void ReleaseTexture(nint texture) => Release("Texture", texture);

    public void ReleaseSampler(nint sampler) => Release("Sampler", sampler);

    public void ReleaseShader(nint shader) => Release("Shader", shader);

    public void ReleasePipeline(nint pipeline) => Release("Pipeline", pipeline);

    public void ReleaseTransferBuffer(nint transfer)
    {
        Release("Transfer", transfer);
        if (_transfers.Remove(transfer, out var t)) NativeMemory.Free((void*)t.Memory);
    }

    public nint Map(nint transfer, bool cycle)
    {
        Note($"Map {transfer} cycle={cycle}");
        return _transfers[transfer].Memory;
    }

    /// <summary>The bytes of a live transfer buffer.</summary>
    public Span<byte> TransferBytes(nint transfer) => new((void*)_transfers[transfer].Memory, (int)_transfers[transfer].Size);

    public void Unmap(nint transfer) => Note($"Unmap {transfer}");

    public void SetPresentMode(bool vsync) => Note($"SetPresentMode vsync={vsync}");

    /// <summary>When set, SDL can't hand out command buffers: the throwing acquire throws (as <see cref="SdlGpu"/> does) and the other returns 0.</summary>
    public bool FailAcquire { get; set; }

    public nint AcquireCommandBuffer() =>
        FailAcquire ? throw new InvalidOperationException("SDL3 could not acquire a GPU command buffer: fake error") : New("CommandBuffer");

    public nint TryAcquireCommandBuffer() => FailAcquire ? 0 : New("CommandBuffer");

    public void Submit(nint commandBuffer) => Note($"Submit {commandBuffer}");

    public void Cancel(nint commandBuffer) => Note($"Cancel {commandBuffer}");

    public nint SubmitAndAcquireFence(nint commandBuffer)
    {
        Note($"SubmitAndAcquireFence {commandBuffer}");
        return 9999;
    }

    public void WaitForFence(nint fence) => Note("WaitForFence");

    public void ReleaseFence(nint fence) => Note("ReleaseFence");

    /// <summary>What <see cref="QueryFence"/> answers: whether the GPU finished the fenced work.</summary>
    public bool FenceDone { get; set; } = true;

    public bool QueryFence(nint fence)
    {
        Note($"QueryFence {fence} {FenceDone}");
        return FenceDone;
    }

    public void WaitForIdle() => Note("WaitForIdle");

    public bool AcquireSwapchain(nint commandBuffer, out nint texture, out uint width, out uint height)
    {
        Note("AcquireSwapchain");
        texture = Swapchain.HasValue ? 9000 : 0;
        (width, height) = Swapchain ?? (0, 0);
        return Swapchain.HasValue;
    }

    public nint BeginCopyPass(nint commandBuffer)
    {
        Note("BeginCopyPass");
        return 7;
    }

    public void EndCopyPass(nint copyPass) => Note("EndCopyPass");

    public void UploadToBuffer(nint copyPass, in SDL.GPUTransferBufferLocation source, in SDL.GPUBufferRegion destination, bool cycle) =>
        Note($"UploadToBuffer {destination.Buffer} offset={destination.Offset} size={destination.Size} from={source.Offset} cycle={cycle}");

    public void UploadToTexture(nint copyPass, in SDL.GPUTextureTransferInfo source, in SDL.GPUTextureRegion destination, bool cycle) =>
        Note($"UploadToTexture {destination.Texture} {destination.X},{destination.Y} {destination.W}x{destination.H} mip={destination.MipLevel} from={source.Offset} cycle={cycle} pitch={source.PixelsPerRow}x{source.RowsPerLayer}");

    public void DownloadFromTexture(nint copyPass, in SDL.GPUTextureRegion source, in SDL.GPUTextureTransferInfo destination)
    {
        Note($"DownloadFromTexture {source.Texture} {source.W}x{source.H}");
        TransferBytes(destination.TransferBuffer).Fill(DownloadFill);
    }

    public void CopyTexture(nint copyPass, in SDL.GPUTextureLocation source, in SDL.GPUTextureLocation destination, uint width, uint height) =>
        Note($"CopyTexture {source.Texture}->{destination.Texture} {source.X},{source.Y} {width}x{height}");

    public void GenerateMipmaps(nint commandBuffer, nint texture) => Note($"GenerateMipmaps {texture}");

    public void Blit(nint commandBuffer, in SDL.GPUBlitInfo info) => Note($"Blit {info.Source.Texture}->{info.Destination.Texture} flip={info.FlipMode}");

    public nint BeginRenderPass(nint commandBuffer, ReadOnlySpan<SDL.GPUColorTargetInfo> colors, in SDL.GPUDepthStencilTargetInfo depth, bool hasDepth)
    {
        if (!Quiet)
        {
            var text = string.Join(",", colors.ToArray().Select(c => $"{c.Texture}:{c.LoadOp}/{c.StoreOp}" + (c.ResolveTexture != 0 ? $">{c.ResolveTexture}" : "")));
            Note($"BeginRenderPass [{text}]" + (hasDepth ? $" depth={depth.Texture}:{depth.LoadOp}" : ""));
        }
        return 8;
    }

    public void EndRenderPass(nint renderPass) => Note("EndRenderPass");

    public void BindPipeline(nint renderPass, nint pipeline) => Note($"BindPipeline {pipeline}");

    public void SetViewport(nint renderPass, in SDL.GPUViewport viewport) =>
        Note($"SetViewport {viewport.X},{viewport.Y} {viewport.W}x{viewport.H} depth={viewport.MinDepth}..{viewport.MaxDepth}");

    public void SetScissor(nint renderPass, in SDL.Rect scissor) => Note($"SetScissor {scissor.X},{scissor.Y} {scissor.W}x{scissor.H}");

    public void BindVertexBuffers(nint renderPass, uint firstSlot, ReadOnlySpan<SDL.GPUBufferBinding> bindings) =>
        Note($"BindVertexBuffers {firstSlot} {bindings[0].Buffer}+{bindings[0].Offset}");

    public void BindIndexBuffer(nint renderPass, in SDL.GPUBufferBinding binding, SDL.GPUIndexElementSize size) =>
        Note($"BindIndexBuffer {binding.Buffer}+{binding.Offset} {size}");

    public void BindVertexSamplers(nint renderPass, ReadOnlySpan<SDL.GPUTextureSamplerBinding> bindings) =>
        Note($"BindVertexSamplers {string.Join(",", bindings.ToArray().Select(b => b.Texture))}");

    public void BindFragmentSamplers(nint renderPass, ReadOnlySpan<SDL.GPUTextureSamplerBinding> bindings) =>
        Note($"BindFragmentSamplers {string.Join(",", bindings.ToArray().Select(b => b.Texture))}");

    public void PushVertexUniforms(nint commandBuffer, uint slot, ReadOnlySpan<byte> data) => Note($"PushVertexUniforms {slot} {data.Length}");

    public void PushFragmentUniforms(nint commandBuffer, uint slot, ReadOnlySpan<byte> data) => Note($"PushFragmentUniforms {slot} {data.Length}");

    public void Draw(nint renderPass, uint vertices, uint instances, uint firstVertex) => Note($"Draw {vertices} x{instances} from {firstVertex}");

    public void DrawIndexed(nint renderPass, uint indices, uint instances, uint firstIndex, int vertexOffset) =>
        Note($"DrawIndexed {indices} x{instances} from {firstIndex} base {vertexOffset}");

    public void PushDebugGroup(nint commandBuffer, string name) => Note($"PushDebugGroup {name}");

    public void PopDebugGroup(nint commandBuffer) => Note("PopDebugGroup");

    public void Dispose()
    {
        Note("DisposeDevice");
        foreach (var (_, t) in _transfers) NativeMemory.Free((void*)t.Memory);
        _transfers.Clear();
    }
}

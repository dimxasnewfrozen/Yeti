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

    public HashSet<nint> Live { get; } = [];

    /// <summary>Pipelines created: their vertex buffer descriptions and attributes.</summary>
    public List<(SDL.GPUVertexBufferDescription[] Buffers, SDL.GPUVertexAttribute[] Attributes, SDL.GPUGraphicsPipelineCreateInfo Info)> Pipelines { get; } = [];

    /// <summary>The byte a download writes into every byte of its transfer buffer.</summary>
    public byte DownloadFill { get; set; } = 0x40;

    public bool HasD24 { get; set; } = true;

    public string DeviceName => "fake GPU";

    public string LastError => "fake error";

    /// <summary>Only the lines from the first one starting with <paramref name="prefix"/> on.</summary>
    public List<string> From(string prefix) => Log.SkipWhile(l => !l.StartsWith(prefix, StringComparison.Ordinal)).ToList();

    private nint New(string what)
    {
        var id = _next++;
        Live.Add(id);
        Log.Add($"Create{what} {id}");
        return id;
    }

    private void Release(string what, nint id)
    {
        Live.Remove(id);
        Log.Add($"Release{what} {id}");
    }

    public bool SupportsFormat(SDL.GPUTextureFormat format, SDL.GPUTextureUsageFlags usage) => format != SDL.GPUTextureFormat.D24Unorm || HasD24;

    public bool SupportsSampleCount(SDL.GPUTextureFormat format, SDL.GPUSampleCount count) => count <= SDL.GPUSampleCount.SampleCount4;

    public nint CreateBuffer(in SDL.GPUBufferCreateInfo info, string? name) => New("Buffer");

    public nint CreateTexture(in SDL.GPUTextureCreateInfo info, string? name) => New($"Texture {info.Format} {info.Width}x{info.Height}x{info.SampleCount}");

    public nint CreateSampler(in SDL.GPUSamplerCreateInfo info) => New("Sampler");

    /// <summary>How many more shader creations fail (return 0, as SDL does for SPIR-V it rejects).</summary>
    public int RejectShaders { get; set; }

    public nint CreateShader(in SDL.GPUShaderCreateInfo info, ReadOnlySpan<byte> spirv)
    {
        if (RejectShaders > 0)
        {
            RejectShaders--;
            Log.Add($"RejectShader {info.Stage}");
            return 0;
        }
        return New($"Shader {info.Stage} samplers={info.NumSamplers} ubos={info.NumUniformBuffers}");
    }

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
        Log.Add($"Map {transfer} cycle={cycle}");
        return _transfers[transfer].Memory;
    }

    /// <summary>The bytes of a live transfer buffer.</summary>
    public Span<byte> TransferBytes(nint transfer) => new((void*)_transfers[transfer].Memory, (int)_transfers[transfer].Size);

    public void Unmap(nint transfer) => Log.Add($"Unmap {transfer}");

    public void SetPresentMode(bool vsync) => Log.Add($"SetPresentMode vsync={vsync}");

    public nint AcquireCommandBuffer() => New("CommandBuffer");

    public void Submit(nint commandBuffer) => Log.Add($"Submit {commandBuffer}");

    public void Cancel(nint commandBuffer) => Log.Add($"Cancel {commandBuffer}");

    public nint SubmitAndAcquireFence(nint commandBuffer)
    {
        Log.Add($"SubmitAndAcquireFence {commandBuffer}");
        return 9999;
    }

    public void WaitForFence(nint fence) => Log.Add("WaitForFence");

    public void ReleaseFence(nint fence) => Log.Add("ReleaseFence");

    public void WaitForIdle() => Log.Add("WaitForIdle");

    public bool AcquireSwapchain(nint commandBuffer, out nint texture, out uint width, out uint height)
    {
        Log.Add("AcquireSwapchain");
        texture = 0;
        width = height = 0;
        return false;
    }

    public nint BeginCopyPass(nint commandBuffer)
    {
        Log.Add("BeginCopyPass");
        return 7;
    }

    public void EndCopyPass(nint copyPass) => Log.Add("EndCopyPass");

    public void UploadToBuffer(nint copyPass, in SDL.GPUTransferBufferLocation source, in SDL.GPUBufferRegion destination, bool cycle) =>
        Log.Add($"UploadToBuffer {destination.Buffer} offset={destination.Offset} size={destination.Size} from={source.Offset} cycle={cycle}");

    public void UploadToTexture(nint copyPass, in SDL.GPUTextureTransferInfo source, in SDL.GPUTextureRegion destination, bool cycle) =>
        Log.Add($"UploadToTexture {destination.Texture} {destination.X},{destination.Y} {destination.W}x{destination.H} mip={destination.MipLevel} from={source.Offset} cycle={cycle}");

    public void DownloadFromTexture(nint copyPass, in SDL.GPUTextureRegion source, in SDL.GPUTextureTransferInfo destination)
    {
        Log.Add($"DownloadFromTexture {source.Texture} {source.W}x{source.H}");
        TransferBytes(destination.TransferBuffer).Fill(DownloadFill);
    }

    public void CopyTexture(nint copyPass, in SDL.GPUTextureLocation source, in SDL.GPUTextureLocation destination, uint width, uint height) =>
        Log.Add($"CopyTexture {source.Texture}->{destination.Texture} {source.X},{source.Y} {width}x{height}");

    public void GenerateMipmaps(nint commandBuffer, nint texture) => Log.Add($"GenerateMipmaps {texture}");

    public void Blit(nint commandBuffer, in SDL.GPUBlitInfo info) => Log.Add($"Blit {info.Source.Texture} flip={info.FlipMode}");

    public nint BeginRenderPass(nint commandBuffer, ReadOnlySpan<SDL.GPUColorTargetInfo> colors, in SDL.GPUDepthStencilTargetInfo depth, bool hasDepth)
    {
        var text = string.Join(",", colors.ToArray().Select(c => $"{c.Texture}:{c.LoadOp}/{c.StoreOp}"));
        Log.Add($"BeginRenderPass [{text}]" + (hasDepth ? $" depth={depth.Texture}:{depth.LoadOp}" : ""));
        return 8;
    }

    public void EndRenderPass(nint renderPass) => Log.Add("EndRenderPass");

    public void BindPipeline(nint renderPass, nint pipeline) => Log.Add($"BindPipeline {pipeline}");

    public void SetViewport(nint renderPass, in SDL.GPUViewport viewport) =>
        Log.Add($"SetViewport {viewport.X},{viewport.Y} {viewport.W}x{viewport.H} depth={viewport.MinDepth}..{viewport.MaxDepth}");

    public void SetScissor(nint renderPass, in SDL.Rect scissor) => Log.Add($"SetScissor {scissor.X},{scissor.Y} {scissor.W}x{scissor.H}");

    public void BindVertexBuffers(nint renderPass, uint firstSlot, ReadOnlySpan<SDL.GPUBufferBinding> bindings) =>
        Log.Add($"BindVertexBuffers {firstSlot} {bindings[0].Buffer}+{bindings[0].Offset}");

    public void BindIndexBuffer(nint renderPass, in SDL.GPUBufferBinding binding, SDL.GPUIndexElementSize size) =>
        Log.Add($"BindIndexBuffer {binding.Buffer}+{binding.Offset} {size}");

    public void BindVertexSamplers(nint renderPass, ReadOnlySpan<SDL.GPUTextureSamplerBinding> bindings) =>
        Log.Add("BindVertexSamplers " + string.Join(",", bindings.ToArray().Select(b => b.Texture)));

    public void BindFragmentSamplers(nint renderPass, ReadOnlySpan<SDL.GPUTextureSamplerBinding> bindings) =>
        Log.Add("BindFragmentSamplers " + string.Join(",", bindings.ToArray().Select(b => b.Texture)));

    public void PushVertexUniforms(nint commandBuffer, uint slot, ReadOnlySpan<byte> data) => Log.Add($"PushVertexUniforms {slot} {data.Length}");

    public void PushFragmentUniforms(nint commandBuffer, uint slot, ReadOnlySpan<byte> data) => Log.Add($"PushFragmentUniforms {slot} {data.Length}");

    public void Draw(nint renderPass, uint vertices, uint instances, uint firstVertex) => Log.Add($"Draw {vertices} x{instances} from {firstVertex}");

    public void DrawIndexed(nint renderPass, uint indices, uint instances, uint firstIndex, int vertexOffset) =>
        Log.Add($"DrawIndexed {indices} x{instances} from {firstIndex} base {vertexOffset}");

    public void PushDebugGroup(nint commandBuffer, string name) => Log.Add($"PushDebugGroup {name}");

    public void PopDebugGroup(nint commandBuffer) => Log.Add("PopDebugGroup");

    public void Dispose()
    {
        Log.Add("DisposeDevice");
        foreach (var (_, t) in _transfers) NativeMemory.Free((void*)t.Memory);
        _transfers.Clear();
    }
}

using SDL3;

namespace Yeti.Backend.Sdl3;

/// <summary>
/// The SDL_gpu calls <see cref="Sdl3GpuDevice"/> makes, one member per call, on one device (M20 G1). The real
/// implementation is <see cref="SdlGpu"/>; tests replace it with a fake that records the calls, so the device's
/// recording and replay (uploads hoisted, copies and readbacks in place) are checked without a GPU. Handles are SDL's
/// pointers as <see cref="nint"/>; 0 is "none" or "failed".
/// </summary>
internal interface ISdlGpu : IDisposable
{
    /// <summary>The GPU's name, for <see cref="IGpuDevice.Name"/>.</summary>
    string DeviceName { get; }

    /// <summary>SDL's driver (<c>SDL_GetGPUDeviceDriver</c>): <c>vulkan</c>, or <c>metal</c> on macOS.</summary>
    string DriverName { get; }

    /// <summary>The shader formats the device takes (<c>SDL_GetGPUShaderFormats</c>).</summary>
    SDL.GPUShaderFormat ShaderFormats { get; }

    /// <summary>SDL's last error message (<c>SDL_GetError</c>), for a creation that returned 0.</summary>
    string LastError { get; }

    /// <summary><c>SDL_GPUTextureSupportsFormat</c> for a texture of <paramref name="type"/> (2D unless given).</summary>
    bool SupportsFormat(SDL.GPUTextureFormat format, SDL.GPUTextureUsageFlags usage, SDL.GPUTextureType type = SDL.GPUTextureType.TextureType2D);

    /// <summary><c>SDL_GPUTextureSupportsSampleCount</c>.</summary>
    bool SupportsSampleCount(SDL.GPUTextureFormat format, SDL.GPUSampleCount count);

    /// <summary><c>SDL_CreateGPUBuffer</c>, named for capture tools.</summary>
    nint CreateBuffer(in SDL.GPUBufferCreateInfo info, string? name);

    /// <summary><c>SDL_CreateGPUTexture</c>, named for capture tools.</summary>
    nint CreateTexture(in SDL.GPUTextureCreateInfo info, string? name);

    /// <summary><c>SDL_CreateGPUSampler</c>.</summary>
    nint CreateSampler(in SDL.GPUSamplerCreateInfo info);

    /// <summary><c>SDL_CreateGPUShader</c> from SPIR-V or MSL code (as <c>info.Format</c> says) with <paramref name="entryPoint"/>.</summary>
    nint CreateShader(in SDL.GPUShaderCreateInfo info, ReadOnlySpan<byte> code, string entryPoint);

    /// <summary><c>SDL_CreateGPUGraphicsPipeline</c>; the spans fill the info's pointers.</summary>
    nint CreatePipeline(in SDL.GPUGraphicsPipelineCreateInfo info, ReadOnlySpan<SDL.GPUVertexBufferDescription> buffers,
        ReadOnlySpan<SDL.GPUVertexAttribute> attributes, ReadOnlySpan<SDL.GPUColorTargetDescription> targets);

    /// <summary><c>SDL_CreateGPUComputePipeline</c> (M22) from SPIR-V or MSL code with <paramref name="entryPoint"/>; the info's code and entry point pointers are filled from them.</summary>
    nint CreateComputePipeline(in SDL.GPUComputePipelineCreateInfo info, ReadOnlySpan<byte> code, string entryPoint);

    /// <summary><c>SDL_CreateGPUTransferBuffer</c>.</summary>
    nint CreateTransferBuffer(SDL.GPUTransferBufferUsage usage, uint size);

    /// <summary><c>SDL_ReleaseGPUBuffer</c>.</summary>
    void ReleaseBuffer(nint buffer);

    /// <summary><c>SDL_ReleaseGPUTexture</c>.</summary>
    void ReleaseTexture(nint texture);

    /// <summary><c>SDL_ReleaseGPUSampler</c>.</summary>
    void ReleaseSampler(nint sampler);

    /// <summary><c>SDL_ReleaseGPUShader</c>.</summary>
    void ReleaseShader(nint shader);

    /// <summary><c>SDL_ReleaseGPUGraphicsPipeline</c>.</summary>
    void ReleasePipeline(nint pipeline);

    /// <summary><c>SDL_ReleaseGPUComputePipeline</c>.</summary>
    void ReleaseComputePipeline(nint pipeline);

    /// <summary><c>SDL_ReleaseGPUTransferBuffer</c>.</summary>
    void ReleaseTransferBuffer(nint transfer);

    /// <summary><c>SDL_MapGPUTransferBuffer</c>: the CPU address of the transfer buffer's memory.</summary>
    nint Map(nint transfer, bool cycle);

    /// <summary><c>SDL_UnmapGPUTransferBuffer</c>.</summary>
    void Unmap(nint transfer);

    /// <summary><c>SDL_SetGPUSwapchainParameters</c>: SDR, vsync on or off (mailbox, else immediate).</summary>
    void SetPresentMode(bool vsync);

    /// <summary><c>SDL_AcquireGPUCommandBuffer</c>.</summary>
    nint AcquireCommandBuffer();

    /// <summary><c>SDL_AcquireGPUCommandBuffer</c>, returning 0 instead of throwing when SDL can't (a lost or failing device).</summary>
    nint TryAcquireCommandBuffer();

    /// <summary><c>SDL_SubmitGPUCommandBuffer</c>.</summary>
    void Submit(nint commandBuffer);

    /// <summary><c>SDL_CancelGPUCommandBuffer</c>: drops a command buffer unsubmitted (not after a swapchain acquire).</summary>
    void Cancel(nint commandBuffer);

    /// <summary><c>SDL_SubmitGPUCommandBufferAndAcquireFence</c>.</summary>
    nint SubmitAndAcquireFence(nint commandBuffer);

    /// <summary><c>SDL_WaitForGPUFences</c> for one fence.</summary>
    void WaitForFence(nint fence);

    /// <summary><c>SDL_ReleaseGPUFence</c>.</summary>
    void ReleaseFence(nint fence);

    /// <summary><c>SDL_QueryGPUFence</c>: whether the fence's command buffer has completed (no wait).</summary>
    bool QueryFence(nint fence);

    /// <summary><c>SDL_WaitForGPUIdle</c>.</summary>
    void WaitForIdle();

    /// <summary><c>SDL_WaitAndAcquireGPUSwapchainTexture</c>; false, or a zero texture, when there is nothing to present to.</summary>
    bool AcquireSwapchain(nint commandBuffer, out nint texture, out uint width, out uint height);

    /// <summary><c>SDL_BeginGPUCopyPass</c>.</summary>
    nint BeginCopyPass(nint commandBuffer);

    /// <summary><c>SDL_EndGPUCopyPass</c>.</summary>
    void EndCopyPass(nint copyPass);

    /// <summary><c>SDL_UploadToGPUBuffer</c>.</summary>
    void UploadToBuffer(nint copyPass, in SDL.GPUTransferBufferLocation source, in SDL.GPUBufferRegion destination, bool cycle);

    /// <summary><c>SDL_UploadToGPUTexture</c>.</summary>
    void UploadToTexture(nint copyPass, in SDL.GPUTextureTransferInfo source, in SDL.GPUTextureRegion destination, bool cycle);

    /// <summary><c>SDL_DownloadFromGPUTexture</c>.</summary>
    void DownloadFromTexture(nint copyPass, in SDL.GPUTextureRegion source, in SDL.GPUTextureTransferInfo destination);

    /// <summary><c>SDL_DownloadFromGPUBuffer</c> (M22, tests' buffer readback).</summary>
    void DownloadFromBuffer(nint copyPass, in SDL.GPUBufferRegion source, in SDL.GPUTransferBufferLocation destination);

    /// <summary><c>SDL_CopyGPUTextureToTexture</c> (no cycling).</summary>
    void CopyTexture(nint copyPass, in SDL.GPUTextureLocation source, in SDL.GPUTextureLocation destination, uint width, uint height);

    /// <summary><c>SDL_GenerateMipmapsForGPUTexture</c>.</summary>
    void GenerateMipmaps(nint commandBuffer, nint texture);

    /// <summary><c>SDL_BlitGPUTexture</c>.</summary>
    void Blit(nint commandBuffer, in SDL.GPUBlitInfo info);

    /// <summary><c>SDL_BeginGPURenderPass</c>; <paramref name="depth"/> is used only with <paramref name="hasDepth"/>.</summary>
    nint BeginRenderPass(nint commandBuffer, ReadOnlySpan<SDL.GPUColorTargetInfo> colors, in SDL.GPUDepthStencilTargetInfo depth, bool hasDepth);

    /// <summary><c>SDL_EndGPURenderPass</c>.</summary>
    void EndRenderPass(nint renderPass);

    /// <summary><c>SDL_BindGPUGraphicsPipeline</c>.</summary>
    void BindPipeline(nint renderPass, nint pipeline);

    /// <summary><c>SDL_SetGPUViewport</c>.</summary>
    void SetViewport(nint renderPass, in SDL.GPUViewport viewport);

    /// <summary><c>SDL_SetGPUScissor</c>.</summary>
    void SetScissor(nint renderPass, in SDL.Rect scissor);

    /// <summary><c>SDL_BindGPUVertexBuffers</c>.</summary>
    void BindVertexBuffers(nint renderPass, uint firstSlot, ReadOnlySpan<SDL.GPUBufferBinding> bindings);

    /// <summary><c>SDL_BindGPUIndexBuffer</c>.</summary>
    void BindIndexBuffer(nint renderPass, in SDL.GPUBufferBinding binding, SDL.GPUIndexElementSize size);

    /// <summary><c>SDL_BindGPUVertexSamplers</c> from slot 0.</summary>
    void BindVertexSamplers(nint renderPass, ReadOnlySpan<SDL.GPUTextureSamplerBinding> bindings);

    /// <summary><c>SDL_BindGPUFragmentSamplers</c> from slot 0.</summary>
    void BindFragmentSamplers(nint renderPass, ReadOnlySpan<SDL.GPUTextureSamplerBinding> bindings);

    /// <summary><c>SDL_PushGPUVertexUniformData</c>.</summary>
    void PushVertexUniforms(nint commandBuffer, uint slot, ReadOnlySpan<byte> data);

    /// <summary><c>SDL_PushGPUFragmentUniformData</c>.</summary>
    void PushFragmentUniforms(nint commandBuffer, uint slot, ReadOnlySpan<byte> data);

    /// <summary><c>SDL_DrawGPUPrimitives</c> (first instance 0: instance streams are offset instead).</summary>
    void Draw(nint renderPass, uint vertices, uint instances, uint firstVertex);

    /// <summary><c>SDL_DrawGPUIndexedPrimitives</c> (first instance 0).</summary>
    void DrawIndexed(nint renderPass, uint indices, uint instances, uint firstIndex, int vertexOffset);

    /// <summary><c>SDL_DrawGPUPrimitivesIndirect</c> (M22).</summary>
    void DrawIndirect(nint renderPass, nint buffer, uint offset, uint drawCount);

    /// <summary><c>SDL_DrawGPUIndexedPrimitivesIndirect</c> (M22).</summary>
    void DrawIndexedIndirect(nint renderPass, nint buffer, uint offset, uint drawCount);

    /// <summary><c>SDL_BindGPUVertexStorageTextures</c> from slot 0 (M22).</summary>
    void BindVertexStorageTextures(nint renderPass, ReadOnlySpan<nint> textures);

    /// <summary><c>SDL_BindGPUVertexStorageBuffers</c> from slot 0 (M22).</summary>
    void BindVertexStorageBuffers(nint renderPass, ReadOnlySpan<nint> buffers);

    /// <summary><c>SDL_BindGPUFragmentStorageTextures</c> from slot 0 (M22).</summary>
    void BindFragmentStorageTextures(nint renderPass, ReadOnlySpan<nint> textures);

    /// <summary><c>SDL_BindGPUFragmentStorageBuffers</c> from slot 0 (M22).</summary>
    void BindFragmentStorageBuffers(nint renderPass, ReadOnlySpan<nint> buffers);

    /// <summary><c>SDL_BeginGPUComputePass</c> with the pass's read-write storage (M22).</summary>
    nint BeginComputePass(nint commandBuffer, ReadOnlySpan<SDL.GPUStorageTextureReadWriteBinding> textures, ReadOnlySpan<SDL.GPUStorageBufferReadWriteBinding> buffers);

    /// <summary><c>SDL_EndGPUComputePass</c>.</summary>
    void EndComputePass(nint computePass);

    /// <summary><c>SDL_BindGPUComputePipeline</c>.</summary>
    void BindComputePipeline(nint computePass, nint pipeline);

    /// <summary><c>SDL_BindGPUComputeSamplers</c> from slot 0.</summary>
    void BindComputeSamplers(nint computePass, ReadOnlySpan<SDL.GPUTextureSamplerBinding> bindings);

    /// <summary><c>SDL_BindGPUComputeStorageTextures</c> (read-only) from slot 0.</summary>
    void BindComputeStorageTextures(nint computePass, ReadOnlySpan<nint> textures);

    /// <summary><c>SDL_BindGPUComputeStorageBuffers</c> (read-only) from slot 0.</summary>
    void BindComputeStorageBuffers(nint computePass, ReadOnlySpan<nint> buffers);

    /// <summary><c>SDL_PushGPUComputeUniformData</c>.</summary>
    void PushComputeUniforms(nint commandBuffer, uint slot, ReadOnlySpan<byte> data);

    /// <summary><c>SDL_DispatchGPUCompute</c>.</summary>
    void Dispatch(nint computePass, uint groupsX, uint groupsY, uint groupsZ);

    /// <summary><c>SDL_DispatchGPUComputeIndirect</c>.</summary>
    void DispatchIndirect(nint computePass, nint buffer, uint offset);

    /// <summary><c>SDL_PushGPUDebugGroup</c>.</summary>
    void PushDebugGroup(nint commandBuffer, string name);

    /// <summary><c>SDL_PopGPUDebugGroup</c>.</summary>
    void PopDebugGroup(nint commandBuffer);
}

/// <summary>
/// <see cref="ISdlGpu"/> on a real SDL_gpu device (Vulkan; Metal on macOS), with the window claimed for presenting.
/// Disposing it releases the window from the device and destroys the device (before the window closes).
/// </summary>
internal sealed unsafe class SdlGpu : ISdlGpu
{
    private nint _device;
    private nint _window;

    private SdlGpu(nint device, nint window, string name)
    {
        _device = device;
        _window = window;
        DeviceName = name;
        DriverName = SDL.GetGPUDeviceDriver(device) ?? "";
        ShaderFormats = SDL.GetGPUShaderFormats(device);
    }

    /// <summary>
    /// The SDL driver the backend asks for on this OS (M21 MO1): <c>metal</c> on macOS, with MSL shaders (SDL's Vulkan
    /// on macOS would need MoltenVK); <c>vulkan</c> elsewhere, with SPIR-V (D3D12 needs the closed <c>dxil.dll</c>, D-074).
    /// </summary>
    public static (string Driver, SDL.GPUShaderFormat Formats) Platform =>
        OperatingSystem.IsMacOS() ? ("metal", SDL.GPUShaderFormat.MSL) : ("vulkan", SDL.GPUShaderFormat.SPIRV);

    /// <summary>
    /// Creates the device for <see cref="Platform"/> and claims <paramref name="window"/> (0: no window, for off-screen
    /// use). With <paramref name="debug"/> SDL enables Vulkan's validation layers when they are installed (Metal: its
    /// debug labels; Metal's API validation is the <c>MTL_DEBUG_LAYER=1</c> environment variable).
    /// </summary>
    /// <exception cref="InvalidOperationException">SDL could not create the device or claim the window.</exception>
    public static SdlGpu Create(nint window, bool debug)
    {
        var (driver, formats) = Platform;
        var device = SDL.CreateGPUDevice(formats, debug, driver);
        if (device == 0)
            throw new InvalidOperationException(driver == "metal"
                ? "SDL3 could not create a Metal GPU device (SDL needs a Mac2-family GPU, macOS 10.14+): " + SDL.GetError()
                : "SDL3 could not create a Vulkan GPU device (is a Vulkan driver installed?): " + SDL.GetError());
        if (window != 0 && !SDL.ClaimWindowForGPUDevice(device, window))
        {
            var error = SDL.GetError();
            SDL.DestroyGPUDevice(device);
            throw new InvalidOperationException("SDL3 could not claim the window for the GPU device: " + error);
        }
        var props = SDL.GetGPUDeviceProperties(device);
        var name = props != 0 ? SDL.GetStringProperty(props, SDL.Props.GPUDeviceNameString, "") : "";
        if (string.IsNullOrEmpty(name)) name = "unknown GPU";
        return new SdlGpu(device, window, name);
    }

    /// <inheritdoc />
    public string DeviceName { get; }

    /// <inheritdoc />
    public string DriverName { get; }

    /// <inheritdoc />
    public SDL.GPUShaderFormat ShaderFormats { get; }

    /// <inheritdoc />
    public string LastError => SDL.GetError();

    /// <inheritdoc />
    public bool SupportsFormat(SDL.GPUTextureFormat format, SDL.GPUTextureUsageFlags usage, SDL.GPUTextureType type = SDL.GPUTextureType.TextureType2D) =>
        SDL.GPUTextureSupportsFormat(_device, format, type, usage);

    /// <inheritdoc />
    public bool SupportsSampleCount(SDL.GPUTextureFormat format, SDL.GPUSampleCount count) => SDL.GPUTextureSupportsSampleCount(_device, format, count);

    /// <inheritdoc />
    public nint CreateBuffer(in SDL.GPUBufferCreateInfo info, string? name)
    {
        var buffer = SDL.CreateGPUBuffer(_device, in info);
        if (buffer != 0 && name != null) SDL.SetGPUBufferName(_device, buffer, name);
        return buffer;
    }

    /// <inheritdoc />
    public nint CreateTexture(in SDL.GPUTextureCreateInfo info, string? name)
    {
        var texture = SDL.CreateGPUTexture(_device, in info);
        if (texture != 0 && name != null) SDL.SetGPUTextureName(_device, texture, name);
        return texture;
    }

    /// <inheritdoc />
    public nint CreateSampler(in SDL.GPUSamplerCreateInfo info) => SDL.CreateGPUSampler(_device, in info);

    /// <inheritdoc />
    public nint CreateShader(in SDL.GPUShaderCreateInfo info, ReadOnlySpan<byte> code, string entryPoint)
    {
        return SDL.CreateGPUShader(_device, in info, code, entryPoint);
    }

    /// <inheritdoc />
    public nint CreatePipeline(in SDL.GPUGraphicsPipelineCreateInfo info, ReadOnlySpan<SDL.GPUVertexBufferDescription> buffers,
        ReadOnlySpan<SDL.GPUVertexAttribute> attributes, ReadOnlySpan<SDL.GPUColorTargetDescription> targets)
    {
        return SDL.CreateGPUGraphicsPipeline(_device, in info, buffers, attributes, targets);
    }

    /// <inheritdoc />
    public nint CreateComputePipeline(in SDL.GPUComputePipelineCreateInfo info, ReadOnlySpan<byte> code, string entryPoint)
    {
        var entry = System.Text.Encoding.UTF8.GetBytes(entryPoint + "\0");
        fixed (byte* c = code)
        fixed (byte* e = entry)
        {
            var filled = info;
            filled.Code = (nint)c;
            filled.CodeSize = (nuint)code.Length;
            filled.Entrypoint = (nint)e;
            return SDL.CreateGPUComputePipeline(_device, in filled);
        }
    }

    /// <inheritdoc />
    public nint CreateTransferBuffer(SDL.GPUTransferBufferUsage usage, uint size)
    {
        var info = new SDL.GPUTransferBufferCreateInfo { Usage = usage, Size = size };
        return SDL.CreateGPUTransferBuffer(_device, in info);
    }

    /// <inheritdoc />
    public void ReleaseBuffer(nint buffer) => SDL.ReleaseGPUBuffer(_device, buffer);

    /// <inheritdoc />
    public void ReleaseTexture(nint texture) => SDL.ReleaseGPUTexture(_device, texture);

    /// <inheritdoc />
    public void ReleaseSampler(nint sampler) => SDL.ReleaseGPUSampler(_device, sampler);

    /// <inheritdoc />
    public void ReleaseShader(nint shader) => SDL.ReleaseGPUShader(_device, shader);

    /// <inheritdoc />
    public void ReleasePipeline(nint pipeline) => SDL.ReleaseGPUGraphicsPipeline(_device, pipeline);

    /// <inheritdoc />
    public void ReleaseComputePipeline(nint pipeline) => SDL.ReleaseGPUComputePipeline(_device, pipeline);

    /// <inheritdoc />
    public void ReleaseTransferBuffer(nint transfer) => SDL.ReleaseGPUTransferBuffer(_device, transfer);

    /// <inheritdoc />
    public nint Map(nint transfer, bool cycle) => SDL.MapGPUTransferBuffer(_device, transfer, cycle);

    /// <inheritdoc />
    public void Unmap(nint transfer) => SDL.UnmapGPUTransferBuffer(_device, transfer);

    /// <inheritdoc />
    /// <remarks>
    /// Without vsync, mailbox comes first (M21): the GPU runs unthrottled and the display takes the newest frame at
    /// vblank, without tearing, which is what GL's swap interval 0 gives a desktop window. Immediate (with tearing) is the
    /// fallback: on Windows with NVIDIA, a windowed immediate swapchain throttled Forest from about 0.90 to 1.10 ms per
    /// frame, with the time spent in present and in the next acquire.
    /// </remarks>
    public void SetPresentMode(bool vsync)
    {
        if (_window == 0) return;
        var mode = SDL.GPUPresentMode.VSync;
        if (!vsync)
            mode = SDL.WindowSupportsGPUPresentMode(_device, _window, SDL.GPUPresentMode.Mailbox) ? SDL.GPUPresentMode.Mailbox
                : SDL.WindowSupportsGPUPresentMode(_device, _window, SDL.GPUPresentMode.Immediate) ? SDL.GPUPresentMode.Immediate
                : SDL.GPUPresentMode.VSync;
        SDL.SetGPUSwapchainParameters(_device, _window, SDL.GPUSwapchainComposition.SDR, mode);
    }

    /// <inheritdoc />
    public nint AcquireCommandBuffer()
    {
        var cmd = SDL.AcquireGPUCommandBuffer(_device);
        if (cmd == 0) throw new InvalidOperationException("SDL3 could not acquire a GPU command buffer: " + SDL.GetError());
        return cmd;
    }

    /// <inheritdoc />
    public nint TryAcquireCommandBuffer() => SDL.AcquireGPUCommandBuffer(_device);

    /// <inheritdoc />
    public void Submit(nint commandBuffer) => SDL.SubmitGPUCommandBuffer(commandBuffer);

    /// <inheritdoc />
    public void Cancel(nint commandBuffer) => SDL.CancelGPUCommandBuffer(commandBuffer);

    /// <inheritdoc />
    public nint SubmitAndAcquireFence(nint commandBuffer) => SDL.SubmitGPUCommandBufferAndAcquireFence(commandBuffer);

    /// <inheritdoc />
    public void WaitForFence(nint fence)
    {
        ReadOnlySpan<nint> fences = [fence];
        SDL.WaitForGPUFences(_device, true, fences, 1);
    }

    /// <inheritdoc />
    public void ReleaseFence(nint fence) => SDL.ReleaseGPUFence(_device, fence);

    /// <inheritdoc />
    public bool QueryFence(nint fence) => SDL.QueryGPUFence(_device, fence);

    /// <inheritdoc />
    public void WaitForIdle() => SDL.WaitForGPUIdle(_device);

    /// <inheritdoc />
    public bool AcquireSwapchain(nint commandBuffer, out nint texture, out uint width, out uint height)
    {
        texture = 0;
        width = height = 0;
        return _window != 0 && SDL.WaitAndAcquireGPUSwapchainTexture(commandBuffer, _window, out texture, out width, out height) && texture != 0;
    }

    /// <inheritdoc />
    public nint BeginCopyPass(nint commandBuffer) => SDL.BeginGPUCopyPass(commandBuffer);

    /// <inheritdoc />
    public void EndCopyPass(nint copyPass) => SDL.EndGPUCopyPass(copyPass);

    /// <inheritdoc />
    public void UploadToBuffer(nint copyPass, in SDL.GPUTransferBufferLocation source, in SDL.GPUBufferRegion destination, bool cycle) =>
        SDL.UploadToGPUBuffer(copyPass, in source, in destination, cycle);

    /// <inheritdoc />
    public void UploadToTexture(nint copyPass, in SDL.GPUTextureTransferInfo source, in SDL.GPUTextureRegion destination, bool cycle) =>
        SDL.UploadToGPUTexture(copyPass, in source, in destination, cycle);

    /// <inheritdoc />
    public void DownloadFromTexture(nint copyPass, in SDL.GPUTextureRegion source, in SDL.GPUTextureTransferInfo destination) =>
        SDL.DownloadFromGPUTexture(copyPass, in source, in destination);

    /// <inheritdoc />
    public void DownloadFromBuffer(nint copyPass, in SDL.GPUBufferRegion source, in SDL.GPUTransferBufferLocation destination) =>
        SDL.DownloadFromGPUBuffer(copyPass, in source, in destination);

    /// <inheritdoc />
    public void CopyTexture(nint copyPass, in SDL.GPUTextureLocation source, in SDL.GPUTextureLocation destination, uint width, uint height) =>
        SDL.CopyGPUTextureToTexture(copyPass, in source, in destination, width, height, 1, false);

    /// <inheritdoc />
    public void GenerateMipmaps(nint commandBuffer, nint texture) => SDL.GenerateMipmapsForGPUTexture(commandBuffer, texture);

    /// <inheritdoc />
    public void Blit(nint commandBuffer, in SDL.GPUBlitInfo info) => SDL.BlitGPUTexture(commandBuffer, in info);

    /// <inheritdoc />
    public nint BeginRenderPass(nint commandBuffer, ReadOnlySpan<SDL.GPUColorTargetInfo> colors, in SDL.GPUDepthStencilTargetInfo depth, bool hasDepth)
    {
        if (!hasDepth) return SDL.BeginGPURenderPass(commandBuffer, colors, (uint)colors.Length, 0);
        return SDL.BeginGPURenderPass(commandBuffer, colors, (uint)colors.Length, in depth);
    }

    /// <inheritdoc />
    public void EndRenderPass(nint renderPass) => SDL.EndGPURenderPass(renderPass);

    /// <inheritdoc />
    public void BindPipeline(nint renderPass, nint pipeline) => SDL.BindGPUGraphicsPipeline(renderPass, pipeline);

    /// <inheritdoc />
    public void SetViewport(nint renderPass, in SDL.GPUViewport viewport) => SDL.SetGPUViewport(renderPass, in viewport);

    /// <inheritdoc />
    public void SetScissor(nint renderPass, in SDL.Rect scissor) => SDL.SetGPUScissor(renderPass, in scissor);

    /// <inheritdoc />
    public void BindVertexBuffers(nint renderPass, uint firstSlot, ReadOnlySpan<SDL.GPUBufferBinding> bindings) =>
        SDL.BindGPUVertexBuffers(renderPass, firstSlot, bindings, (uint)bindings.Length);

    /// <inheritdoc />
    public void BindIndexBuffer(nint renderPass, in SDL.GPUBufferBinding binding, SDL.GPUIndexElementSize size) =>
        SDL.BindGPUIndexBuffer(renderPass, in binding, size);

    /// <inheritdoc />
    public void BindVertexSamplers(nint renderPass, ReadOnlySpan<SDL.GPUTextureSamplerBinding> bindings) =>
        SDL.BindGPUVertexSamplers(renderPass, 0, bindings, (uint)bindings.Length);

    /// <inheritdoc />
    public void BindFragmentSamplers(nint renderPass, ReadOnlySpan<SDL.GPUTextureSamplerBinding> bindings) =>
        SDL.BindGPUFragmentSamplers(renderPass, 0, bindings, (uint)bindings.Length);

    /// <inheritdoc />
    public void PushVertexUniforms(nint commandBuffer, uint slot, ReadOnlySpan<byte> data) =>
        SDL.PushGPUVertexUniformData(commandBuffer, slot, data, (uint)data.Length);

    /// <inheritdoc />
    public void PushFragmentUniforms(nint commandBuffer, uint slot, ReadOnlySpan<byte> data) =>
        SDL.PushGPUFragmentUniformData(commandBuffer, slot, data, (uint)data.Length);

    /// <inheritdoc />
    public void Draw(nint renderPass, uint vertices, uint instances, uint firstVertex) =>
        SDL.DrawGPUPrimitives(renderPass, vertices, instances, firstVertex, 0);

    /// <inheritdoc />
    public void DrawIndexed(nint renderPass, uint indices, uint instances, uint firstIndex, int vertexOffset) =>
        SDL.DrawGPUIndexedPrimitives(renderPass, indices, instances, firstIndex, vertexOffset, 0);

    /// <inheritdoc />
    public void DrawIndirect(nint renderPass, nint buffer, uint offset, uint drawCount) => SDL.DrawGPUPrimitivesIndirect(renderPass, buffer, offset, drawCount);

    /// <inheritdoc />
    public void DrawIndexedIndirect(nint renderPass, nint buffer, uint offset, uint drawCount) =>
        SDL.DrawGPUIndexedPrimitivesIndirect(renderPass, buffer, offset, drawCount);

    /// <inheritdoc />
    public void BindVertexStorageTextures(nint renderPass, ReadOnlySpan<nint> textures) =>
        SDL.BindGPUVertexStorageTextures(renderPass, 0, textures, (uint)textures.Length);

    /// <inheritdoc />
    public void BindVertexStorageBuffers(nint renderPass, ReadOnlySpan<nint> buffers) =>
        SDL.BindGPUVertexStorageBuffers(renderPass, 0, buffers, (uint)buffers.Length);

    /// <inheritdoc />
    public void BindFragmentStorageTextures(nint renderPass, ReadOnlySpan<nint> textures) =>
        SDL.BindGPUFragmentStorageTextures(renderPass, 0, textures, (uint)textures.Length);

    /// <inheritdoc />
    public void BindFragmentStorageBuffers(nint renderPass, ReadOnlySpan<nint> buffers) =>
        SDL.BindGPUFragmentStorageBuffers(renderPass, 0, buffers, (uint)buffers.Length);

    /// <inheritdoc />
    public nint BeginComputePass(nint commandBuffer, ReadOnlySpan<SDL.GPUStorageTextureReadWriteBinding> textures, ReadOnlySpan<SDL.GPUStorageBufferReadWriteBinding> buffers) =>
        SDL.BeginGPUComputePass(commandBuffer, textures, (uint)textures.Length, buffers, (uint)buffers.Length);

    /// <inheritdoc />
    public void EndComputePass(nint computePass) => SDL.EndGPUComputePass(computePass);

    /// <inheritdoc />
    public void BindComputePipeline(nint computePass, nint pipeline) => SDL.BindGPUComputePipeline(computePass, pipeline);

    /// <inheritdoc />
    public void BindComputeSamplers(nint computePass, ReadOnlySpan<SDL.GPUTextureSamplerBinding> bindings) =>
        SDL.BindGPUComputeSamplers(computePass, 0, bindings, (uint)bindings.Length);

    /// <inheritdoc />
    public void BindComputeStorageTextures(nint computePass, ReadOnlySpan<nint> textures) =>
        SDL.BindGPUComputeStorageTextures(computePass, 0, textures, (uint)textures.Length);

    /// <inheritdoc />
    public void BindComputeStorageBuffers(nint computePass, ReadOnlySpan<nint> buffers) =>
        SDL.BindGPUComputeStorageBuffers(computePass, 0, buffers, (uint)buffers.Length);

    /// <inheritdoc />
    public void PushComputeUniforms(nint commandBuffer, uint slot, ReadOnlySpan<byte> data) =>
        SDL.PushGPUComputeUniformData(commandBuffer, slot, data, (uint)data.Length);

    /// <inheritdoc />
    public void Dispatch(nint computePass, uint groupsX, uint groupsY, uint groupsZ) => SDL.DispatchGPUCompute(computePass, groupsX, groupsY, groupsZ);

    /// <inheritdoc />
    public void DispatchIndirect(nint computePass, nint buffer, uint offset) => SDL.DispatchGPUComputeIndirect(computePass, buffer, offset);

    /// <inheritdoc />
    public void PushDebugGroup(nint commandBuffer, string name) => SDL.PushGPUDebugGroup(commandBuffer, name);

    /// <inheritdoc />
    public void PopDebugGroup(nint commandBuffer) => SDL.PopGPUDebugGroup(commandBuffer);

    /// <inheritdoc />
    /// <remarks>Releases the window from the device, then destroys the device (the window itself stays open).</remarks>
    public void Dispose()
    {
        if (_device == 0) return;
        if (_window != 0) SDL.ReleaseWindowFromGPUDevice(_device, _window);
        SDL.DestroyGPUDevice(_device);
        _device = 0;
        _window = 0;
    }
}

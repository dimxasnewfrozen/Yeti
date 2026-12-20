using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SDL3;

namespace Yeti.Backend.Sdl3;

/// <summary>Replaying recorded commands into SDL command buffers (docs/design/sdl3-backend.md 2.3, 2.4, 2.8).</summary>
internal sealed partial class Sdl3GpuDevice
{
    /// <inheritdoc />
    /// <remarks>
    /// Submits pending load-time uploads, then replays the frame into one command buffer: the leading copy pass (the
    /// transient ring and every in-frame upload), the stream in order, the MSAA resolve and the flipped blit to the
    /// swapchain (SDL presents on submit). With readbacks it waits for the frame's fence and delivers them here.
    /// Finally it frees objects destroyed up to this frame (SDL defers the real release until the GPU is done). If the
    /// replay fails, the command buffer is cancelled (or submitted, once the swapchain was acquired, which SDL requires),
    /// the readbacks' download buffers are released and the error propagates.
    /// </remarks>
    public void EndFrame(ICommandList commands)
    {
        if (!_inFrame || !ReferenceEquals(commands, this)) throw new InvalidOperationException("EndFrame without a matching BeginFrame.");
        if (_inPass) throw new InvalidOperationException("EndFrame inside a render pass.");
        if (_inCompute) throw new InvalidOperationException("EndFrame inside a compute pass.");
        nint cmd = 0;
        var submitted = false;
        _swapchainAcquired = false;
        try
        {
            ProfileLap(ProfileStep.Record);
            FlushLoads(); // load-time uploads made during the frame: ordered before it on the queue
            ProfileLap(ProfileStep.Loads);
            cmd = _api.AcquireCommandBuffer();
            var stagingBase = StageFrame(cmd);
            PlanWindowPasses(_frame);
            ProfileLap(ProfileStep.Stage);
            _windowResolved = false;
            Replay(_frame, cmd, hoisted: true, _staging, stagingBase);
            ProfileLap(ProfileStep.Replay);
            Present(cmd);
            if (_frame.Readbacks.Count == 0)
            {
                submitted = true;
                _api.Submit(cmd);
            }
            else
            {
                submitted = true;
                var fence = _api.SubmitAndAcquireFence(cmd);
                if (fence != 0) _api.WaitForFence(fence);
                DeliverReadbacks(_frame.Readbacks);
                if (fence != 0) _api.ReleaseFence(fence);
            }
            ProfileLap(ProfileStep.Submit);
        }
        catch when (cmd != 0 && !submitted)
        {
            if (_swapchainAcquired) _api.Submit(cmd); // SDL forbids cancelling once a swapchain texture is acquired
            else _api.Cancel(cmd);
            throw;
        }
        finally
        {
            foreach (var r in _frame.Readbacks)
            {
                if (r.Transfer == 0) continue; // delivered (and released), or never replayed
                _api.ReleaseTransferBuffer(r.Transfer);
                r.Transfer = 0;
            }
            ProfileFrameEnded();
            _frame.Clear();
            for (var i = 0; i < _ringUsed.Count; i++) _ringUsed[i] = 0;
            if (_ring.Reset())
            {
                foreach (var b in _ringBuffers) Destroy(b);
                _ringBuffers.Clear();
                _ringUsed.Clear();
            }
            _buffers.Collect(Frame);
            _textures.Collect(Frame);
            _shaders.Collect(Frame);
            _pipelines.Collect(Frame);
            _computePipelines.Collect(Frame);
            _inFrame = false;
            Frame++;
        }
    }

    /// <summary>
    /// The leading copy pass: maps the frame's staging buffer once (cycled), copies the used ring bytes and the hoisted
    /// uploads into it, and uploads them. Returns where the upload arena starts in the staging buffer.
    /// </summary>
    private int StageFrame(nint cmd)
    {
        var ringBytes = 0;
        foreach (var used in _ringUsed) ringBytes += UniformLayout.Align(used, 16);
        var total = ringBytes + _frame.UploadBytes;
        if (total == 0) return 0;
        if (_staging == 0 || _stagingSize < total)
        {
            if (_staging != 0) _api.ReleaseTransferBuffer(_staging);
            _stagingSize = (uint)Math.Max(1 << 20, (long)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)total));
            _staging = Check(_api.CreateTransferBuffer(SDL.GPUTransferBufferUsage.Upload, _stagingSize), "the frame's staging buffer");
        }
        var memory = Map(_staging, cycle: true, total);
        var at = 0;
        for (var c = 0; c < _ringUsed.Count; c++)
        {
            if (_ringUsed[c] == 0) continue;
            _ring.Chunk(c).AsSpan(0, _ringUsed[c]).CopyTo(memory[at..]);
            at += UniformLayout.Align(_ringUsed[c], 16);
        }
        _frame.Uploads.CopyTo(memory[ringBytes..]);
        _api.Unmap(_staging);
        var copy = _api.BeginCopyPass(cmd);
        var src = 0;
        for (var c = 0; c < _ringUsed.Count; c++)
        {
            if (_ringUsed[c] == 0) continue;
            var location = new SDL.GPUTransferBufferLocation { TransferBuffer = _staging, Offset = (uint)src };
            var region = new SDL.GPUBufferRegion { Buffer = _buffers.Get(_ringBuffers[c].Value).Native, Offset = 0, Size = (uint)_ringUsed[c] };
            _api.UploadToBuffer(copy, location, region, cycle: true); // the ring is rewritten every frame: never wait for the last one
            src += UniformLayout.Align(_ringUsed[c], 16);
        }
        foreach (var command in _frame.Commands)
            if (command.Op is Sdl3Op.UploadBuffer or Sdl3Op.UploadTexture) Upload(copy, command, _staging, ringBytes);
        _api.EndCopyPass(copy);
        return ringBytes;
    }

    /// <summary>
    /// Window-pass planning before replay (M21), which saves the GPU whole passes over the (multisampled) back buffer:
    /// <list type="bullet">
    /// <item>An empty window pass (only a clear folded into its load ops, such as the runner's clear at the start of the
    /// frame) is skipped, and its load ops move to the next window pass, when nothing in between reads the window
    /// (a window readback keeps it).</item>
    /// <item>With MSAA, the last window pass resolves into the resolve texture as it stores, instead of a separate
    /// resolve pass that loads and stores every sample again before the present blit.</item>
    /// </list>
    /// Pixels are unchanged: the same clear values and the same hardware resolve.
    /// </summary>
    private void PlanWindowPasses(Sdl3Recording recording)
    {
        var commands = CollectionsMarshal.AsSpan(recording.Commands);
        Sdl3PassRecord? empty = null, last = null;
        for (var i = 0; i < commands.Length; i++)
        {
            ref readonly var c = ref commands[i];
            if (c.Op == Sdl3Op.Readback && recording.Readbacks[c.I0].Window) empty = null; // it reads the cleared window
            if (c.Op != Sdl3Op.BeginPass) continue;
            var pass = recording.Passes[c.I0];
            if (!pass.Window) continue;
            if (empty != null)
            {
                FoldLoads(empty, pass);
                empty.Skip = true;
            }
            empty = i + 1 < commands.Length && commands[i + 1].Op == Sdl3Op.EndPass ? pass : null;
            last = pass;
        }
        if (_backSamples <= 1 || last == null) return;
        ref var color = ref last.Colors[0];
        color.StoreOp = color.StoreOp == SDL.GPUStoreOp.DontCare ? SDL.GPUStoreOp.Resolve : SDL.GPUStoreOp.ResolveAndStore;
        color.ResolveTexture = _textures.Get(_backResolve.Value).Native;
    }

    /// <summary>Gives <paramref name="next"/> the load ops (clears) of the skipped <paramref name="empty"/> pass where it would load.</summary>
    private static void FoldLoads(Sdl3PassRecord empty, Sdl3PassRecord next)
    {
        for (var i = 0; i < next.ColorCount && i < empty.ColorCount; i++)
        {
            if (next.Colors[i].LoadOp != SDL.GPULoadOp.Load) continue;
            next.Colors[i].LoadOp = empty.Colors[i].LoadOp;
            next.Colors[i].ClearColor = empty.Colors[i].ClearColor;
        }
        if (next.HasDepth && empty.HasDepth && next.Depth.LoadOp == SDL.GPULoadOp.Load)
        {
            next.Depth.LoadOp = empty.Depth.LoadOp;
            next.Depth.ClearDepth = empty.Depth.ClearDepth;
        }
    }

    /// <summary>Maps <paramref name="length"/> bytes of an upload transfer buffer (unmap it with <see cref="ISdlGpu.Unmap"/>).</summary>
    private unsafe Span<byte> Map(nint transfer, bool cycle, int length)
    {
        var address = _api.Map(transfer, cycle);
        if (address == 0) throw new InvalidOperationException("SDL3 could not map a transfer buffer: " + _api.LastError);
        return new Span<byte>((void*)address, length);
    }

    private void Upload(nint copy, in Sdl3Command c, nint staging, int stagingBase)
    {
        if (c.Op == Sdl3Op.UploadBuffer)
        {
            var location = new SDL.GPUTransferBufferLocation { TransferBuffer = staging, Offset = (uint)(stagingBase + c.Data) };
            var region = new SDL.GPUBufferRegion { Buffer = c.Target, Offset = (uint)c.I0, Size = (uint)c.Length };
            _api.UploadToBuffer(copy, location, region, c.Cycle);
        }
        else
        {
            // Rows top-down, which is SDL's order too: no flip.
            // Block-compressed data is whole 4×4 blocks: the pitch is the region rounded up to blocks (Vulkan wants a
            // row length that is a multiple of the block width, which an edge mip such as 2×2 isn't).
            var (pitch, rows) = c.Blocks ? ((c.I2 + 3) & ~3, (c.I3 + 3) & ~3) : (c.I2, c.I3);
            var source = new SDL.GPUTextureTransferInfo { TransferBuffer = staging, Offset = (uint)(stagingBase + c.Data), PixelsPerRow = (uint)pitch, RowsPerLayer = (uint)rows };
            var region = new SDL.GPUTextureRegion
            {
                Texture = c.Target, MipLevel = (uint)c.I4, X = (uint)c.I0, Y = (uint)c.I1, Z = (uint)c.Z, W = (uint)c.I2, H = (uint)c.I3, D = (uint)Math.Max(1, c.Depth),
            };
            _api.UploadToTexture(copy, source, region, c.Cycle);
        }
    }

    /// <summary>
    /// Replays <paramref name="recording"/> in order. Consecutive uploads, copies and readbacks share a copy pass;
    /// mipmaps and render passes end it. With <paramref name="hoisted"/> the uploads already ran in the leading copy pass.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // a loop over every command: skip the slow first tier
    private void Replay(Sdl3Recording recording, nint cmd, bool hoisted, nint staging, int stagingBase)
    {
        nint copy = 0, pass = 0, compute = 0;
        bool passGroup = false, skipped = false;
        Span<SDL.GPUBufferBinding> one = stackalloc SDL.GPUBufferBinding[1];
        var samplers = CollectionsMarshal.AsSpan(recording.Samplers);
        var natives = CollectionsMarshal.AsSpan(recording.Natives);
        foreach (var c in recording.Commands)
        {
            switch (c.Op)
            {
                case Sdl3Op.UploadBuffer or Sdl3Op.UploadTexture:
                    if (hoisted) break;
                    if (copy == 0) copy = _api.BeginCopyPass(cmd);
                    Upload(copy, c, staging, stagingBase);
                    break;
                case Sdl3Op.Copy:
                {
                    if (copy == 0) copy = _api.BeginCopyPass(cmd);
                    var from = new SDL.GPUTextureLocation { Texture = c.Source, X = (uint)c.I0, Y = (uint)c.I1 };
                    var to = new SDL.GPUTextureLocation { Texture = c.Target, X = (uint)c.I0, Y = (uint)c.I1 };
                    _api.CopyTexture(copy, from, to, (uint)c.I2, (uint)c.I3);
                    break;
                }
                case Sdl3Op.Readback:
                {
                    var r = recording.Readbacks[c.I0];
                    if (r.Window && _backSamples > 1 && !_windowResolved)
                    {
                        EndCopy(ref copy);
                        ResolveWindow(cmd);
                    }
                    if (copy == 0) copy = _api.BeginCopyPass(cmd);
                    var size = r.Width * r.Height * Sdl3Formats.BytesPerPixel(r.NativeFormat);
                    r.Transfer = Check(_api.CreateTransferBuffer(SDL.GPUTransferBufferUsage.Download, (uint)size), "a readback buffer");
                    var region = new SDL.GPUTextureRegion { Texture = r.Texture, W = (uint)r.Width, H = (uint)r.Height, D = 1 };
                    var destination = new SDL.GPUTextureTransferInfo { TransferBuffer = r.Transfer, PixelsPerRow = (uint)r.Width, RowsPerLayer = (uint)r.Height };
                    _api.DownloadFromTexture(copy, region, destination);
                    break;
                }
                case Sdl3Op.Mipmaps:
                    EndCopy(ref copy);
                    if (c.Target != 0) _api.GenerateMipmaps(cmd, c.Target);
                    break;
                case Sdl3Op.BeginPass:
                {
                    var p = recording.Passes[c.I0];
                    if (p.Skip)
                    {
                        skipped = true; // folded into the next window pass (PlanWindowPasses); nothing inside
                        break;
                    }
                    EndCopy(ref copy);
                    if (p.Window) _windowResolved = p.Colors[0].ResolveTexture != 0; // resolved as the pass stores
                    passGroup = p.Name != null && _debug; // a capture tool shows each pass by name
                    if (passGroup) _api.PushDebugGroup(cmd, p.Name!);
                    pass = _api.BeginRenderPass(cmd, p.Colors.AsSpan(0, p.ColorCount), p.Depth, p.HasDepth);
                    if (pass == 0) throw new InvalidOperationException($"SDL3 could not begin render pass '{p.Name}': {_api.LastError}");
                    _api.SetViewport(pass, new SDL.GPUViewport { W = p.Width, H = p.Height, MinDepth = 0, MaxDepth = 1 });
                    _api.SetScissor(pass, new SDL.Rect { W = p.Width, H = p.Height });
                    break;
                }
                case Sdl3Op.EndPass:
                    if (skipped)
                    {
                        skipped = false;
                        break;
                    }
                    _api.EndRenderPass(pass);
                    pass = 0;
                    if (passGroup) _api.PopDebugGroup(cmd);
                    passGroup = false;
                    break;
                case Sdl3Op.Viewport:
                    _api.SetViewport(pass, new SDL.GPUViewport { X = c.I0, Y = c.I1, W = c.I2, H = c.I3, MinDepth = c.F0, MaxDepth = c.F1 });
                    break;
                case Sdl3Op.Scissor:
                    _api.SetScissor(pass, new SDL.Rect { X = c.I0, Y = c.I1, W = c.I2, H = c.I3 });
                    break;
                case Sdl3Op.BindPipeline:
                    _api.BindPipeline(pass, c.Target);
                    break;
                case Sdl3Op.BindVertex:
                    one[0] = new SDL.GPUBufferBinding { Buffer = c.Target, Offset = (uint)c.I1 };
                    _api.BindVertexBuffers(pass, (uint)c.I0, one);
                    break;
                case Sdl3Op.BindIndex:
                    _api.BindIndexBuffer(pass, new SDL.GPUBufferBinding { Buffer = c.Target, Offset = (uint)c.I0 },
                        c.I1 == 1 ? SDL.GPUIndexElementSize.IndexElementSize32Bit : SDL.GPUIndexElementSize.IndexElementSize16Bit);
                    break;
                case Sdl3Op.VertexSamplers:
                    _api.BindVertexSamplers(pass, samplers.Slice(c.Data, c.Length));
                    break;
                case Sdl3Op.FragmentSamplers:
                    _api.BindFragmentSamplers(pass, samplers.Slice(c.Data, c.Length));
                    break;
                case Sdl3Op.PushUniforms:
                    if (c.I0 > 0) _api.PushVertexUniforms(cmd, 0, recording.Uniforms.Slice(c.Data, c.I0));
                    if (c.I1 > 0) _api.PushFragmentUniforms(cmd, (uint)c.I2, recording.Uniforms.Slice(c.Data, c.I1));
                    break;
                case Sdl3Op.Draw:
                    _api.Draw(pass, (uint)c.I0, (uint)c.I1, (uint)c.I2);
                    break;
                case Sdl3Op.DrawIndexed:
                    _api.DrawIndexed(pass, (uint)c.I0, (uint)c.I1, (uint)c.I2, c.I3);
                    break;
                case Sdl3Op.PushGroup:
                    _api.PushDebugGroup(cmd, recording.Strings[c.I0]);
                    break;
                case Sdl3Op.PopGroup:
                    _api.PopDebugGroup(cmd);
                    break;
                case Sdl3Op.DrawIndirect:
                    _api.DrawIndirect(pass, c.Target, (uint)c.I0, (uint)c.I1);
                    break;
                case Sdl3Op.DrawIndexedIndirect:
                    _api.DrawIndexedIndirect(pass, c.Target, (uint)c.I0, (uint)c.I1);
                    break;
                case Sdl3Op.VertexStorageTextures:
                    _api.BindVertexStorageTextures(pass, natives.Slice(c.Data, c.Length));
                    break;
                case Sdl3Op.VertexStorageBuffers:
                    _api.BindVertexStorageBuffers(pass, natives.Slice(c.Data, c.Length));
                    break;
                case Sdl3Op.FragmentStorageTextures:
                    _api.BindFragmentStorageTextures(pass, natives.Slice(c.Data, c.Length));
                    break;
                case Sdl3Op.FragmentStorageBuffers:
                    _api.BindFragmentStorageBuffers(pass, natives.Slice(c.Data, c.Length));
                    break;
                case Sdl3Op.BeginCompute:
                    EndCopy(ref copy);
                    compute = _api.BeginComputePass(cmd, CollectionsMarshal.AsSpan(recording.TextureWrites).Slice(c.Data, c.Length),
                        CollectionsMarshal.AsSpan(recording.BufferWrites).Slice(c.I0, c.I1));
                    if (compute == 0) throw new InvalidOperationException("SDL3 could not begin a compute pass: " + _api.LastError);
                    break;
                case Sdl3Op.EndCompute:
                    _api.EndComputePass(compute);
                    compute = 0;
                    break;
                case Sdl3Op.BindComputePipeline:
                    _api.BindComputePipeline(compute, c.Target);
                    break;
                case Sdl3Op.ComputeSamplers:
                    _api.BindComputeSamplers(compute, samplers.Slice(c.Data, c.Length));
                    break;
                case Sdl3Op.ComputeStorageTextures:
                    _api.BindComputeStorageTextures(compute, natives.Slice(c.Data, c.Length));
                    break;
                case Sdl3Op.ComputeStorageBuffers:
                    _api.BindComputeStorageBuffers(compute, natives.Slice(c.Data, c.Length));
                    break;
                case Sdl3Op.PushComputeUniforms:
                    _api.PushComputeUniforms(cmd, 0, recording.Uniforms.Slice(c.Data, c.I0));
                    break;
                case Sdl3Op.Dispatch:
                    _api.Dispatch(compute, (uint)c.I0, (uint)c.I1, (uint)c.I2);
                    break;
                case Sdl3Op.DispatchIndirect:
                    _api.DispatchIndirect(compute, c.Target, (uint)c.I0);
                    break;
            }
        }
        EndCopy(ref copy);
    }

    private void EndCopy(ref nint copy)
    {
        if (copy == 0) return;
        _api.EndCopyPass(copy);
        copy = 0;
    }

    /// <summary>Resolves the multisampled back buffer into its resolve texture, keeping the samples (later passes may load them).</summary>
    private void ResolveWindow(nint cmd)
    {
        var target = new SDL.GPUColorTargetInfo
        {
            Texture = _textures.Get(_backColor.Value).Native,
            LoadOp = SDL.GPULoadOp.Load,
            StoreOp = SDL.GPUStoreOp.ResolveAndStore,
            ResolveTexture = _textures.Get(_backResolve.Value).Native,
        };
        var pass = _api.BeginRenderPass(cmd, [target], default, hasDepth: false);
        _api.EndRenderPass(pass);
        _windowResolved = true;
    }

    /// <summary>
    /// Resolves the back buffer (MSAA) unless the last window pass already did, and blits it to the swapchain flipped
    /// vertically; the blit is skipped when there is no swapchain image (minimized).
    /// </summary>
    private void Present(nint cmd)
    {
        if (_backSamples > 1 && !_windowResolved) ResolveWindow(cmd);
        ProfileLap(ProfileStep.Submit); // the MSAA resolve
        var acquired = _api.AcquireSwapchain(cmd, out var swapchain, out var width, out var height);
        ProfileLap(ProfileStep.Acquire);
        _swapchainAcquired = acquired;
        if (!acquired || swapchain == 0) return;
        var sameSize = width == _backWidth && height == _backHeight;
        var blit = new SDL.GPUBlitInfo
        {
            Source = new SDL.GPUBlitRegion { Texture = WindowImage, W = (uint)_backWidth, H = (uint)_backHeight },
            Destination = new SDL.GPUBlitRegion { Texture = swapchain, W = width, H = height },
            LoadOp = SDL.GPULoadOp.DontCare,
            FlipMode = SDL.FlipMode.Vertical, // memory row 0 is GL's bottom row (design 2.1)
            Filter = sameSize ? SDL.GPUFilter.Nearest : SDL.GPUFilter.Linear,
        };
        _api.Blit(cmd, blit);
    }

    /// <summary>Maps each readback's transfer buffer, converts it to the contract's layout and runs its callback.</summary>
    private unsafe void DeliverReadbacks(List<Sdl3ReadbackRecord> readbacks)
    {
        foreach (var r in readbacks)
        {
            if (r.Transfer == 0) continue;
            var rowBytes = r.Width * r.Format.BytesPerPixel();
            var pixels = new byte[rowBytes * r.Height];
            var address = _api.Map(r.Transfer, false);
            try
            {
                if (address == 0) throw new InvalidOperationException("SDL3 could not map a readback buffer: " + _api.LastError);
                var source = new ReadOnlySpan<byte>((void*)address, r.Width * r.Height * Sdl3Formats.BytesPerPixel(r.NativeFormat));
                if (r.NativeFormat == SDL.GPUTextureFormat.D24Unorm)
                {
                    // D24 (X8_D24 in memory) read as floats, as GL reads Depth24.
                    for (var i = 0; i < r.Width * r.Height; i++)
                    {
                        var bits = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(i * 4)) & 0xFFFFFF;
                        BinaryPrimitives.WriteSingleLittleEndian(pixels.AsSpan(i * 4), bits / 16777215f);
                    }
                }
                else source[..pixels.Length].CopyTo(pixels);
            }
            finally
            {
                if (address != 0) _api.Unmap(r.Transfer);
                _api.ReleaseTransferBuffer(r.Transfer);
                r.Transfer = 0;
            }
            if (r.Window) FlipRows(pixels, rowBytes, r.Height); // the window's row 0 is its bottom (GL's layout): top-down for the contract
            r.Done(new ImageData(r.Width, r.Height, r.Format, pixels));
        }
    }

    private static void FlipRows(byte[] pixels, int rowBytes, int height)
    {
        var row = new byte[rowBytes];
        for (int top = 0, bottom = height - 1; top < bottom; top++, bottom--)
        {
            var a = pixels.AsSpan(top * rowBytes, rowBytes);
            var b = pixels.AsSpan(bottom * rowBytes, rowBytes);
            a.CopyTo(row);
            b.CopyTo(a);
            row.CopyTo(b);
        }
    }

    /// <summary>
    /// Submits the pending load-time batch (design 2.4) in its own command buffer: one transfer buffer, the uploads,
    /// copies and mipmaps in order. No fence wait: SDL runs command buffers in submission order, so the first frame
    /// that reads the data comes after it.
    /// </summary>
    private void FlushLoads()
    {
        if (_load.IsEmpty) return;
        nint transfer = 0, cmd = 0;
        var submitted = false;
        try
        {
            if (_load.UploadBytes > 0)
            {
                transfer = Check(_api.CreateTransferBuffer(SDL.GPUTransferBufferUsage.Upload, (uint)_load.UploadBytes), "a load-time staging buffer");
                _load.Uploads.CopyTo(Map(transfer, cycle: false, _load.UploadBytes));
                _api.Unmap(transfer);
            }
            cmd = _api.AcquireCommandBuffer();
            Replay(_load, cmd, hoisted: false, transfer, 0);
            submitted = true;
            _api.Submit(cmd);
        }
        catch (Exception e)
        {
            if (cmd != 0 && !submitted) _api.Cancel(cmd);
            // Not silent: the textures and buffers these were for keep their old (or undefined) contents.
            Warning?.Invoke($"{_load.Commands.Count} load-time upload(s) ({_load.UploadBytes:N0} bytes) were dropped: {e.Message}");
            throw;
        }
        finally
        {
            if (transfer != 0) _api.ReleaseTransferBuffer(transfer); // SDL frees it once the copy has run
            _load.Clear();
        }
    }
}

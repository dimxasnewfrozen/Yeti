using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M19 S4 (D-073): GPU resources on the device. Load-time uploads (<see cref="IGpuDevice.UploadBuffer"/> and the other
/// <c>Upload*</c> calls) are legal between frames and rejected inside one; in-frame uploads go through the frame's
/// command list, and <see cref="GpuInterop"/> picks the path. Also the texture sampling state, the raylib-equivalent
/// filter and mip rules, the font atlas expansion to RGBA8, and the mesh stream layout. The GL side runs on a real GPU
/// (goldens, the device self-test).
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class GpuResourceTests
{
    // ------------------------------------------------------------------ load-time uploads

    [Fact]
    public void Load_time_uploads_between_frames_validate_clean()
    {
        using var device = new RecordingDevice();
        var buffer = device.CreateBuffer(new BufferDesc(64, BufferUsage.Vertex));
        var texture = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Rgba8, MipLevels: 4));
        var copy = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, MipLevels: 4));
        Assert.Null(device.FrameCommands);

        // Before the first frame (startup) ...
        device.UploadBuffer(buffer, 0, new byte[64]);
        device.UploadTexture(texture, new TextureRegion(0, 0, 8, 8), new byte[8 * 8 * 4]);
        device.UploadMipmaps(texture);
        device.UploadCopy(new TextureCopy(texture, copy, new RectI(0, 0, 8, 8)));
        var frame = device.BeginFrame(64, 64)!;
        Assert.Same(frame, device.FrameCommands);
        device.EndFrame(frame);
        // ... and between frames (an asset finishing loading in Update), the same region again.
        device.UploadBuffer(buffer, 0, new byte[64]);
        device.UploadTexture(texture, new TextureRegion(0, 0, 8, 8), new byte[8 * 8 * 4]);
        device.EndFrame(device.BeginFrame(64, 64)!);

        Assert.Empty(device.Validate());
        Assert.Equal(6, device.Commands.Count(c => c.Kind is RecordedKind.UploadBuffer or RecordedKind.UploadTexture or RecordedKind.UploadMipmaps or RecordedKind.UploadCopy));
    }

    [Fact]
    public void Load_time_uploads_inside_a_frame_are_rejected_but_the_frames_command_list_is_fine()
    {
        using var device = new RecordingDevice();
        var buffer = device.CreateBuffer(new BufferDesc(64, BufferUsage.Vertex));
        var texture = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Rgba8, MipLevels: 4));
        var other = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Rgba8));
        var frame = device.BeginFrame(64, 64)!;
        frame.UpdateBuffer(buffer, 0, new byte[32]); // in-frame writes: legal
        frame.UpdateTexture(texture, new TextureRegion(0, 0, 8, 8), new byte[8 * 8 * 4]);
        device.UploadBuffer(buffer, 32, new byte[32]); // load-time writes while the frame is open: SDL3 would run them first
        device.UploadTexture(other, new TextureRegion(0, 0, 8, 8), new byte[8 * 8 * 4]);
        device.UploadMipmaps(texture);
        device.UploadCopy(new TextureCopy(texture, other, new RectI(0, 0, 8, 8)));
        device.EndFrame(frame);

        var errors = device.Validate();
        Assert.Equal(4, errors.Count);
        Assert.All(errors, e => Assert.Equal(GpuRule.LoadUploadInsideFrame, e.Rule));
        Assert.All(errors, e => Assert.Equal(0, e.Frame));
    }

    [Fact]
    public void Load_time_uploads_check_their_handles_and_bounds()
    {
        using var device = new RecordingDevice();
        var buffer = device.CreateBuffer(new BufferDesc(16, BufferUsage.Vertex));
        var texture = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8));
        device.UploadBuffer(buffer, 8, new byte[16]); // runs past the end
        device.Destroy(texture);
        device.UploadTexture(texture, new TextureRegion(0, 0, 4, 4), new byte[64]); // stale
        device.SetTextureSampler(texture, SamplerDesc.ClampedLinear);
        var errors = device.Validate();
        Assert.Equal(3, errors.Count);
        Assert.All(errors, e => Assert.Equal(GpuRule.InvalidHandle, e.Rule));
    }

    [Fact]
    public void Interop_uploads_load_time_between_frames_and_through_the_command_list_inside_one()
    {
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            var texture = GpuInterop.CreateTexture(4, 4, TextureFormat.Rgba8, new byte[4 * 4 * 4], new SamplerDesc(Filter.Nearest, Filter.Nearest), name: "t");
            var buffer = device.CreateBuffer(new BufferDesc(16, BufferUsage.Vertex));
            GpuInterop.Upload(buffer, 0, new byte[16]);
            var frame = device.BeginFrame(64, 64)!;
            GpuInterop.Upload(texture, new TextureRegion(0, 0, 4, 4), new byte[4 * 4 * 4]); // a render system creating or updating
            GpuInterop.Upload(buffer, 0, new byte[16]);
            device.EndFrame(frame);

            var kinds = device.Commands.Where(c => c.Kind is not (RecordedKind.BeginFrame or RecordedKind.EndFrame)).Select(c => c.Kind).ToArray();
            Assert.Equal([RecordedKind.UploadTexture, RecordedKind.UploadBuffer, RecordedKind.UpdateTexture, RecordedKind.UpdateBuffer], kinds);
            Assert.Empty(device.Validate());
            Assert.Equal(new SamplerDesc(Filter.Nearest, Filter.Nearest), device.TextureSampler(texture));
        }
        finally
        {
            GpuInterop.Detach(device);
        }
        Assert.False(GpuInterop.HasDevice);
        Assert.Throws<InvalidOperationException>(() => GpuInterop.Device);
    }

    [Fact]
    public void The_window_batch_and_particle_looks_upload_before_any_pass()
    {
        // M20 E1: SDL3 can't upload inside a render pass. The 2D batch's quad indices are made when the device is
        // attached, and the particle looks at startup, so drawing the first 2D or particle quad inside a camera's open
        // pass uploads nothing there.
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            Assert.False(GpuInterop.QuadIndices.IsNull);
            var window = new Window("t", 64, 64);
            window.Opened(new NullWindowSurface(new NullPlatformOptions()), gpu: true);
            var textures = new Textures(window, Yeti.Testing.TestApp.Create().Assets);
            var before = device.LiveTextures;
            new ParticleRenderer().CreateLooks(textures);
            Assert.Equal(before + 2, device.LiveTextures);

            var color = device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
            var frame = device.BeginFrame(64, 64)!;
            var pass = new RenderPassDesc(1, new ColorAttachment(color, LoadOp.Clear), Name: "camera");
            frame.BeginRenderPass(pass);
            var batch = new Batch2D(); // the window's batch, first used inside the open pass
            batch.Begin(new Batch2DTarget(pass, new RectI(0, 0, 64, 64), RlMatrix.Identity, RlMatrix.Identity, CullMode.None, DepthState.None,
                CloseAfterFlush: false, ExternalPass: true));
            Shapes2D.Rectangle(batch, 1, 1, 8, 8, Color.White);
            batch.End();
            frame.EndRenderPass();
            device.EndFrame(frame);

            Assert.Empty(device.Validate());
            Assert.Contains(device.Commands, c => c.Kind == RecordedKind.DrawIndexed);
            Assert.DoesNotContain(device.Commands, c => c.Kind is RecordedKind.UpdateTexture or RecordedKind.UpdateBuffer);
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    [Fact]
    public void Interop_destroys_are_deferred_and_harmless_without_a_device()
    {
        GpuInterop.Destroy(new GpuTexture(5)); // no device attached: nothing happens
        GpuInterop.Destroy(default(GpuBuffer));
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            var texture = GpuInterop.CreateTexture(2, 2, TextureFormat.Rgba8, default, default);
            var before = device.LiveTextures;
            GpuInterop.Destroy(texture);
            Assert.Equal(before - 1, device.LiveTextures);
            Assert.Equal(1, device.PendingDestroys); // freed once the frame is collected
            device.EndFrame(device.BeginFrame(8, 8)!);
            Assert.Equal(0, device.PendingDestroys);
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    // ------------------------------------------------------------------ sampling

    [Fact]
    public void New_textures_sample_like_raylib_and_keep_what_is_set()
    {
        using var device = new RecordingDevice();
        var color = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8));
        var mipped = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, MipLevels: 3));
        var depth = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Depth24));
        Assert.Equal(new SamplerDesc(Filter.Nearest, Filter.Nearest), device.TextureSampler(color)); // nearest, repeat
        Assert.Equal(MipFilter.Nearest, device.TextureSampler(mipped).MipFilter);
        Assert.Equal(WrapMode.Clamp, device.TextureSampler(depth).WrapU);
        device.SetTextureSampler(color, SamplerDesc.ClampedLinear);
        Assert.Equal(SamplerDesc.ClampedLinear, device.TextureSampler(color));
    }

    [Fact]
    public void Filters_follow_raylibs_set_texture_filter_and_keep_the_wrapping()
    {
        var clamped = new SamplerDesc(WrapU: WrapMode.Clamp, WrapV: WrapMode.Clamp);
        var point = GpuInterop.WithFilter(clamped, TextureFilter.Point, 1);
        Assert.Equal((Filter.Nearest, Filter.Nearest, MipFilter.None, WrapMode.Clamp), (point.MinFilter, point.MagFilter, point.MipFilter, point.WrapU));
        var bilinear = GpuInterop.WithFilter(clamped, TextureFilter.Bilinear, 1);
        Assert.Equal((Filter.Linear, Filter.Linear, MipFilter.None), (bilinear.MinFilter, bilinear.MagFilter, bilinear.MipFilter));
        // With mipmaps raylib picks the nearest level (LINEAR_MIPMAP_NEAREST / NEAREST_MIPMAP_NEAREST) ...
        Assert.Equal(MipFilter.Nearest, GpuInterop.WithFilter(clamped, TextureFilter.Bilinear, 5).MipFilter);
        // ... and trilinear blends levels, falling back to bilinear without them.
        Assert.Equal(MipFilter.Linear, GpuInterop.Trilinear(clamped, 5).MipFilter);
        Assert.Equal((Filter.Linear, MipFilter.None, WrapMode.Clamp), (GpuInterop.Trilinear(clamped, 1).MinFilter, GpuInterop.Trilinear(clamped, 1).MipFilter, GpuInterop.Trilinear(clamped, 1).WrapV));
    }

    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(2, 1, 2)]
    [InlineData(256, 256, 9)]
    [InlineData(300, 17, 9)] // 1 + floor(log2(300)), as raylib's GenTextureMipmaps
    [InlineData(1024, 4096, 13)]
    public void Full_mip_chains_match_raylibs_count(int width, int height, int levels) =>
        Assert.Equal(levels, TextureChecks.FullMipLevels(width, height));

    // ------------------------------------------------------------------ fonts

    [Fact]
    public void Font_atlases_expand_to_the_texels_raylibs_swizzle_samples()
    {
        // raylib's grey+alpha atlas: R = 255, G = coverage, sampled through RG8 with the swizzle (R, R, R, G).
        ReadOnlySpan<byte> grayAlpha = [255, 0, 255, 1, 255, 128, 255, 254, 255, 255, 7, 9];
        var rgba = new byte[grayAlpha.Length * 2];
        Yeti.Backend.Raylib.RaylibImporters.ExpandGrayAlpha(grayAlpha, rgba);
        for (var i = 0; i < grayAlpha.Length / 2; i++)
        {
            var (r, g) = (grayAlpha[i * 2], grayAlpha[i * 2 + 1]);
            Assert.Equal(new byte[] { r, r, r, g }, rgba.AsSpan(i * 4, 4).ToArray());
        }
    }

    // ------------------------------------------------------------------ meshes

    [Fact]
    public void Mesh_streams_follow_raylibs_slots_and_bind_in_layout_order()
    {
        var gpu = new MeshGpu { VertexCount = 10 };
        gpu.Streams[0] = new GpuBuffer(1); // position
        gpu.Streams[1] = new GpuBuffer(2); // texcoord
        gpu.Streams[2] = new GpuBuffer(3); // normal
        gpu.Streams[3] = new GpuBuffer(4); // colour
        var layout = gpu.Layout;
        Assert.Equal(4, layout.Streams.Count);
        Assert.Equal(
            [(0, VertexFormat.Float3, 12), (1, VertexFormat.Float2, 8), (2, VertexFormat.Float3, 12), (3, VertexFormat.UByte4Norm, 4)],
            layout.Streams.Select(s => (s.Attributes[0].Location, s.Attributes[0].Format, s.Stride)).ToArray());
        Span<BufferSlice> slices = stackalloc BufferSlice[8];
        Assert.Equal(4, gpu.Bind(slices));
        Assert.Equal(new BufferSlice(new GpuBuffer(3), 0, 120), slices[2]);
        Assert.Equal(new BufferSlice(new GpuBuffer(4), 0, 40), slices[3]);
        Assert.Equal(IndexFormat.UInt16, gpu.IndexFormat);
    }

    [Fact]
    public void Bone_buffers_are_device_buffers_destroyed_once()
    {
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            var buffers = new BoneBuffers();
            buffers.Begin(2);
            buffers.Add(0, device.CreateBuffer(new BufferDesc(80, BufferUsage.Vertex)));
            buffers.Add(1, device.CreateBuffer(new BufferDesc(40, BufferUsage.Vertex)));
            var live = device.LiveBuffers;
            Assert.Equal(2, buffers.Release(GpuInterop.Destroy));
            Assert.Equal(live - 2, device.LiveBuffers);
            Assert.Equal(0, buffers.Release(GpuInterop.Destroy));
            Assert.Empty(device.Validate()); // no double destroy
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }
}

/// <summary>Tests that attach a device to the process-wide <see cref="GpuInterop"/> run one at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GpuInteropCollection
{
    /// <summary>The collection's name.</summary>
    public const string Name = "GpuInterop";
}

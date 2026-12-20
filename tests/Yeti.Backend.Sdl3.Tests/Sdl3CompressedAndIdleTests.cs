using SDL3;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M21 on the fake SDL layer: block-compressed textures (CT1: support from <c>SDL_GPUTextureSupportsFormat</c>,
/// sampled-only creation, block-row pitches) and <see cref="Sdl3GpuDevice.CollectIdle"/> while minimized (D-075).
/// </summary>
public class Sdl3CompressedAndIdleTests
{
    private static (Sdl3GpuDevice Device, FakeSdlGpu Api) Make(Action<FakeSdlGpu>? setup = null)
    {
        var api = new FakeSdlGpu();
        setup?.Invoke(api);
        return (new Sdl3GpuDevice(api, null, new DeviceOptions(ShaderCacheDirectory: "")), api);
    }

    [Fact]
    public void Format_support_comes_from_sdl()
    {
        var (device, _) = Make(api => api.Unsupported.Add(SDL.GPUTextureFormat.BC7RGBAUnorm));
        Assert.False(device.SupportsFormat(TextureFormat.Bc7));
        Assert.True(device.SupportsFormat(TextureFormat.Bc5));
        Assert.True(device.SupportsFormat(TextureFormat.Bc4));
        Assert.True(device.SupportsFormat(TextureFormat.Rgba8));
        Assert.Throws<NotSupportedException>(() => device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Bc7)));
    }

    [Fact]
    public void Compressed_textures_are_sampled_only_and_reject_targets_mipmaps_copies_and_readback()
    {
        var (device, api) = Make();
        Assert.Throws<ArgumentException>(() => device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Bc7, TextureUsage.Sampled | TextureUsage.RenderTarget)));
        var texture = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Bc7, MipLevels: 4));
        Assert.Contains(api.Log, l => l.StartsWith("CreateTexture BC7RGBAUnorm 8x8", StringComparison.Ordinal));
        var plain = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Rgba8));
        Assert.Throws<InvalidOperationException>(() => device.UploadMipmaps(texture));
        Assert.Throws<ArgumentException>(() => device.UploadCopy(new TextureCopy(texture, plain, new RectI(0, 0, 8, 8))));
        Assert.Throws<ArgumentException>(() => device.UploadTexture(texture, new TextureRegion(2, 0, 4, 4), new byte[16]));
        Assert.Throws<ArgumentException>(() => device.UploadTexture(texture, new TextureRegion(0, 0, 8, 8), new byte[16])); // 4 blocks: 64 bytes
        var cmd = device.BeginFrame(8, 8)!;
        Assert.Throws<ArgumentException>(() => cmd.Readback(texture, _ => { }));
        device.EndFrame(cmd);
    }

    [Fact]
    public void Compressed_uploads_send_whole_blocks_with_block_aligned_pitches()
    {
        var (device, api) = Make();
        var texture = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Bc5, MipLevels: 4));
        api.Log.Clear();
        device.UploadTexture(texture, new TextureRegion(0, 0, 8, 8), new byte[64]);
        device.UploadTexture(texture, new TextureRegion(0, 0, 2, 2, MipLevel: 2), new byte[16]); // one block for a 2×2 level
        var cmd = device.BeginFrame(8, 8)!;
        device.EndFrame(cmd);
        Assert.True(api.Log.Count(l => l.StartsWith("UploadToTexture", StringComparison.Ordinal)) >= 2, string.Join('\n', api.Log));
        Assert.Contains(api.Log, l => l.Contains("8x8 mip=0 from=", StringComparison.Ordinal) && l.EndsWith("pitch=8x8", StringComparison.Ordinal));
        Assert.Contains(api.Log, l => l.Contains("2x2 mip=2 from=", StringComparison.Ordinal) && l.EndsWith("pitch=4x4", StringComparison.Ordinal));
    }

    [Fact]
    public void CollectIdle_releases_destroyed_objects_and_submits_one_fenced_empty_buffer()
    {
        var (device, api) = Make();
        var texture = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8));
        device.UploadTexture(texture, new TextureRegion(0, 0, 4, 4), new byte[64]); // pending load batch naming it
        var native = device.NativeOf(texture);
        device.Destroy(texture);
        api.Log.Clear();
        device.CollectIdle();
        var flush = api.Log.FindIndex(l => l.StartsWith("UploadToTexture", StringComparison.Ordinal));
        var release = api.Log.IndexOf($"ReleaseTexture {native}");
        var fence = api.Log.FindIndex(l => l.StartsWith("SubmitAndAcquireFence", StringComparison.Ordinal));
        Assert.True(flush >= 0 && release > flush && fence > release, string.Join("\n", api.Log)); // loads first, then release, then the fence
        Assert.DoesNotContain(native, api.Live);

        // Nothing pending: the next call only checks the fence and releases it.
        api.Log.Clear();
        device.CollectIdle();
        Assert.Equal(["QueryFence 9999 True", "ReleaseFence"], api.Log);
    }

    [Fact]
    public void CollectIdle_waits_for_the_previous_idle_submission()
    {
        var (device, api) = Make();
        device.Destroy(device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8)));
        device.CollectIdle();
        var second = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8));
        var native = device.NativeOf(second);
        device.Destroy(second);
        api.FenceDone = false;
        api.Log.Clear();
        device.CollectIdle();
        Assert.Equal(["QueryFence 9999 False"], api.Log); // earlier work may still use it: nothing released
        Assert.Contains(native, api.Live);
        api.FenceDone = true;
        device.CollectIdle();
        Assert.DoesNotContain(native, api.Live);
        Assert.Throws<InvalidOperationException>(() =>
        {
            var cmd = device.BeginFrame(8, 8)!;
            try
            {
                device.CollectIdle();
            }
            finally
            {
                device.EndFrame(cmd);
            }
        });
    }

    [Fact]
    public void CollectIdle_never_throws_when_sdl_cannot_give_a_command_buffer()
    {
        var (device, api) = Make();
        var texture = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8));
        var native = device.NativeOf(texture);
        device.Destroy(texture);
        api.FailAcquire = true;
        device.CollectIdle(); // with the constructor's load batch pending: the flush fails, nothing is collected
        Assert.Contains(native, api.Live);
        device.CollectIdle(); // the batch was dropped (and reported); the acquire for the fence fails: still nothing
        Assert.Contains(native, api.Live);
        Assert.DoesNotContain(api.Log, l => l.StartsWith("SubmitAndAcquireFence", StringComparison.Ordinal));
        api.FailAcquire = false;
        device.CollectIdle(); // the device recovered: collected now
        Assert.DoesNotContain(native, api.Live);
        Assert.Contains(api.Log, l => l.StartsWith("SubmitAndAcquireFence", StringComparison.Ordinal));
    }

    [Fact]
    public void CollectIdle_with_nothing_destroyed_submits_nothing()
    {
        var (device, api) = Make();
        device.BeginFrame(8, 8);
        device.EndFrame(device.FrameCommands ?? throw new InvalidOperationException());
        api.Log.Clear();
        device.CollectIdle();
        Assert.Empty(api.Log);
    }
}

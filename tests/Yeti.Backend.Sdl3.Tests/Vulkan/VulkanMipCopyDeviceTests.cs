using Yeti.Backend.Vulkan;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M24 A7: <see cref="IGpuDevice2.UploadMips"/> on a real GPU: whole mips move between textures (RGBA8 read back, a
/// block-compressed chain without a validation error), and a texture's <see cref="SamplerDesc.MinLod"/> makes a sampler.
/// Skipped where there is no native Vulkan device.
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class VulkanMipCopyDeviceTests
{
    private static VulkanGpuDevice Make()
    {
        try
        {
            var native = VulkanDevice.Create(new VulkanDeviceOptions { Debug = true, AppName = "Yeti tests" });
            return new VulkanGpuDevice(native, null, new DeviceOptions(Debug: true, ShaderCacheDirectory: ""));
        }
        catch (VulkanUnsupportedException e)
        {
            Assert.Skip("No native Vulkan device here: " + e.Message);
            throw; // unreachable: Skip throws
        }
    }

    private static GpuTexture Chain(VulkanGpuDevice device, int size, int levels, TextureFormat format = TextureFormat.Rgba8)
    {
        var texture = device.CreateTexture(new TextureDesc(size, size, format, TextureUsage.Sampled, levels, Name: "chain"));
        for (var i = 0; i < levels; i++)
        {
            var (w, h) = TextureFormats.LevelSize(size, size, i);
            var data = new byte[format.RegionBytes(w, h)];
            Array.Fill(data, (byte)(50 * (i + 1)));
            device.UploadTexture(texture, new TextureRegion(0, 0, w, h, i), data);
        }
        return texture;
    }

    [Fact]
    public void Whole_mips_move_between_textures()
    {
        using var device = Make();
        var source = Chain(device, 16, 5);
        var smaller = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, TextureUsage.Sampled, 3, Name: "smaller"));
        device.UploadMips(source, 2, smaller, 0, 3);
        var last = device.CreateTexture(new TextureDesc(2, 2, TextureFormat.Rgba8, TextureUsage.Sampled, 2, Name: "last"));
        device.UploadMips(smaller, 1, last, 0, 2);
        device.Destroy(source); // while the copy is still only recorded

        var blocks = Chain(device, 16, 5, TextureFormat.Bc7);
        var larger = device.CreateTexture(new TextureDesc(32, 32, TextureFormat.Bc7, TextureUsage.Sampled, 6, Name: "larger"));
        device.UploadMips(blocks, 0, larger, 1, 5);
        Assert.Throws<ArgumentOutOfRangeException>(() => device.UploadMips(blocks, 0, larger, 2, 5));
        Assert.Throws<ArgumentException>(() => device.UploadMips(blocks, 0, larger, 0, 1));

        device.SetTextureSampler(larger, SamplerDesc.TiledTrilinear with { MinLod = 1.25f });
        Assert.NotEqual(device.GetSampler(SamplerDesc.TiledTrilinear), device.GetSampler(device.TextureSampler(larger)));

        ImageData? a = null, b = null;
        var cmd = device.BeginFrame(64, 64)!;
        cmd.Readback(smaller, i => a = i);
        cmd.Readback(last, i => b = i);
        device.EndFrame(cmd);
        for (var i = 0; i < 8 && (a == null || b == null); i++) device.EndFrame(device.BeginFrame(64, 64)!);
        Assert.Equal((4, 2), (a!.Width, b!.Width));
        Assert.All(a.Pixels, p => Assert.Equal(150, p)); // the source's level 2
        Assert.All(b.Pixels, p => Assert.Equal(200, p)); // level 3
        Assert.Equal(0, device.Native.Instance.ValidationErrors);
    }
}

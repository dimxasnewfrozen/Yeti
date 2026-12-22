using Yeti.Assets;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Terrains;
using Yeti.Testing;

namespace Yeti.Client.Tests;

/// <summary>
/// M24 "crisp" (D-078): the TAA mip bias reaching the eligible samplers and following the post-processor's request,
/// <see cref="TextureFilter.Trilinear"/> giving loaded images a mip chain, imported models' textures following the
/// anisotropy and bias, and the terrain's anti-tiling amount.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public sealed class CrispTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("yeti-crisp-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void The_mip_bias_reaches_only_the_samplers_anisotropy_reaches()
    {
        var previous = GpuInterop.MipBias;
        try
        {
            GpuInterop.MipBias = -1f;
            Assert.Equal(-1f, GpuInterop.TiledTrilinear.MipLodBias); // terrain layers
            Assert.Equal(-1f, GpuInterop.Anisotropic(new SamplerDesc(MipFilter: MipFilter.Nearest)).MipLodBias);
            Assert.Equal(0f, GpuInterop.Anisotropic(new SamplerDesc()).MipLodBias); // no mipmaps: UI, fonts, post
            Assert.Equal(0f, GpuInterop.Anisotropic(SamplerDesc.TiledTrilinear with { WrapU = WrapMode.Clamp }).MipLodBias); // clamped lookups
            Assert.Equal(0f, GpuInterop.Anisotropic(SamplerDesc.TiledTrilinear with { Compare = CompareOp.LessEqual }).MipLodBias); // shadows
            GpuInterop.MipBias = -9f;
            Assert.Equal(-SamplerDesc.MaxMipLodBias, GpuInterop.TiledTrilinear.MipLodBias);
            GpuInterop.MipBias = 0f;
            Assert.Equal(SamplerDesc.TiledTrilinear, GpuInterop.TiledTrilinear with { MaxAnisotropy = 1 });
        }
        finally
        {
            GpuInterop.MipBias = previous;
        }
    }

    [Fact]
    public void The_bias_follows_what_the_post_processor_asked_for_last_frame()
    {
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            Assert.Equal(0f, GpuInterop.MipBias); // a device starts without
            var window = new Window("t", 64, 64);
            window.Opened(new NullWindowSurface(new NullPlatformOptions()), gpu: true);
            using var app = TestApp.Create(a => a.AddSystem(Phase.First, new AnisotropySystem(new RenderQuality(), new Textures(window, a.Resources.Get<AssetServer>()))));
            GpuInterop.TemporalMipBias = -1f; // a TAA camera this frame
            app.Step();
            Assert.Equal(-1f, GpuInterop.MipBias);
            Assert.Equal(-1f, GpuInterop.TiledTrilinear.MipLodBias);
            GpuInterop.TemporalMipBias = 0f; // TAA off
            app.Step();
            Assert.Equal(0f, GpuInterop.TiledTrilinear.MipLodBias);
        }
        finally
        {
            GpuInterop.TemporalMipBias = 0f;
            GpuInterop.Detach(device);
        }
    }

    [Fact]
    public void Trilinear_filtering_blends_levels_and_falls_back_to_bilinear_without_them()
    {
        var trilinear = GpuInterop.WithFilter(new SamplerDesc(), TextureFilter.Trilinear, 5);
        Assert.Equal((Filter.Linear, Filter.Linear, MipFilter.Linear), (trilinear.MinFilter, trilinear.MagFilter, trilinear.MipFilter));
        Assert.Equal(MipFilter.None, GpuInterop.WithFilter(new SamplerDesc(), TextureFilter.Trilinear, 1).MipFilter);
        Assert.Equal(MipFilter.Nearest, GpuInterop.WithFilter(new SamplerDesc(), TextureFilter.Bilinear, 5).MipFilter); // unchanged
        Assert.Equal(Filter.Nearest, GpuInterop.WithFilter(new SamplerDesc(), TextureFilter.Point, 5).MinFilter);
    }

    [Fact]
    public void A_trilinear_image_loads_with_a_full_mip_chain_and_follows_the_bias()
    {
        var pixels = new byte[16 * 8 * 4];
        for (var i = 0; i < pixels.Length; i++) pixels[i] = (byte)(i * 7);
        File.WriteAllBytes(Path.Combine(_root, "stone.png"), PngEncoder.Encode(16, 8, pixels));
        File.WriteAllBytes(Path.Combine(_root, "icon.png"), PngEncoder.Encode(16, 8, pixels));
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            using var assets = new AssetServer(new AssetConfig { Root = _root });
            var window = new Window("t", 64, 64);
            window.Opened(new NullWindowSurface(new NullPlatformOptions()), gpu: true);
            var textures = new Textures(window, assets) { DefaultFilter = TextureFilter.Trilinear };
            GpuInterop.Anisotropy = 8;
            var stone = textures.Handle(textures.Load("stone.png").Id);
            Assert.Equal(5, device.Describe(stone).MipLevels); // 16x8: 16, 8, 4, 2, 1
            Assert.Equal((MipFilter.Linear, 8), (device.TextureSampler(stone).MipFilter, device.TextureSampler(stone).MaxAnisotropy));

            GpuInterop.MipBias = -1f; // what the AnisotropySystem does when TAA turns on
            Assert.Equal(1, textures.ApplyAnisotropy());
            Assert.Equal(-1f, device.TextureSampler(stone).MipLodBias);

            // A point-filtered texture keeps one level, and later asking for trilinear adds them.
            textures.DefaultFilter = TextureFilter.Point;
            var icon = textures.Load("icon.png");
            Assert.Equal(1, device.Describe(textures.Handle(icon.Id)).MipLevels);
            textures.SetFilter(icon, TextureFilter.Trilinear);
            var mipmapped = textures.Handle(icon.Id);
            Assert.Equal(5, device.Describe(mipmapped).MipLevels);
            Assert.Equal((MipFilter.Linear, -1f), (device.TextureSampler(mipmapped).MipFilter, device.TextureSampler(mipmapped).MipLodBias));
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    [Fact]
    public void Imported_model_textures_with_mips_follow_the_anisotropy_and_bias_until_freed()
    {
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            var mipmapped = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Rgba8, TextureUsage.Sampled, 4, Name: "model"));
            device.SetTextureSampler(mipmapped, SamplerDesc.TiledTrilinear);
            var exact = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Rgba8, TextureUsage.Sampled, Name: "pixel art"));
            device.SetTextureSampler(exact, new SamplerDesc(Filter.Nearest, Filter.Nearest));
            var model = new ModelData { Materials = [new MaterialData()] };
            model.Materials[0].Maps[0].Texture = mipmapped;
            model.Materials[0].Maps[2].Texture = exact;
            model.Materials[0].Maps[1].Texture = device.White;

            GpuInterop.Anisotropy = 4;
            GpuInterop.MipBias = -1f;
            ModelLoader.DetailSampling(model);
            Assert.Equal((4, -1f), (device.TextureSampler(mipmapped).MaxAnisotropy, device.TextureSampler(mipmapped).MipLodBias));
            Assert.Equal(new SamplerDesc(Filter.Nearest, Filter.Nearest), device.TextureSampler(exact)); // left as it is
            Assert.Equal([mipmapped], GpuInterop.DetailTextures);

            GpuInterop.MipBias = 0f;
            var window = new Window("t", 64, 64);
            window.Opened(new NullWindowSurface(new NullPlatformOptions()), gpu: true);
            using var assets = new AssetServer(new AssetConfig { Root = _root });
            Assert.Equal(1, new Textures(window, assets).ApplyAnisotropy());
            Assert.Equal(0f, device.TextureSampler(mipmapped).MipLodBias);
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    [Fact]
    public void The_terrains_anti_tiling_is_clamped_and_off_on_a_device_without_compute()
    {
        using var vulkanLike = new RecordingDevice { Caps = new GpuCaps(16384, 8, true, true, 1, true, Compute: true) };
        GpuInterop.Attach(vulkanLike);
        try
        {
            Assert.Equal(1f, TerrainKind.AntiTiling(TerrainLayer.DefaultAntiTiling));
            Assert.Equal(0.5f, TerrainKind.AntiTiling(0.5f));
            Assert.Equal(1f, TerrainKind.AntiTiling(3f));
            Assert.Equal(0f, TerrainKind.AntiTiling(-1f));
            Assert.Equal(0f, TerrainKind.AntiTiling(float.NaN));
        }
        finally
        {
            GpuInterop.Detach(vulkanLike);
        }
        using var gl = new RecordingDevice(); // GL 3.3: no compute, the frozen backend keeps its look
        GpuInterop.Attach(gl);
        try
        {
            Assert.Equal(0f, TerrainKind.AntiTiling(1f));
        }
        finally
        {
            GpuInterop.Detach(gl);
        }
    }
}

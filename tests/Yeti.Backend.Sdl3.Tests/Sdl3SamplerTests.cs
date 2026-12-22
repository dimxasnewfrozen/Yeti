using SDL3;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>M24: the SDL3 sampler mapping (<see cref="Sdl3Formats.Sampler"/>), anisotropic filtering included. No GPU.</summary>
public class Sdl3SamplerTests
{
    [Fact]
    public void Samplers_filter_anisotropically_only_when_asked_with_linear_mipmaps()
    {
        var tiled = SamplerDesc.TiledTrilinear with { MaxAnisotropy = 8 };
        var on = Sdl3Formats.Sampler(tiled);
        Assert.True(on.EnableAnisotropy);
        Assert.Equal(8f, on.MaxAnisotropy);
        Assert.Equal(SDL.GPUSamplerMipmapMode.Linear, on.MipmapMode);
        Assert.Equal(16f, Sdl3Formats.Sampler(tiled with { MaxAnisotropy = 64 }).MaxAnisotropy); // at most 16; SDL clamps to the device

        Assert.False(Sdl3Formats.Sampler(SamplerDesc.TiledTrilinear).EnableAnisotropy); // not asked for
        Assert.False(Sdl3Formats.Sampler(tiled with { MipFilter = MipFilter.None }).EnableAnisotropy);
        Assert.False(Sdl3Formats.Sampler(tiled with { MinFilter = Filter.Nearest }).EnableAnisotropy);
        var shadow = Sdl3Formats.Sampler(tiled with { Compare = CompareOp.LessEqual });
        Assert.False(shadow.EnableAnisotropy);
        Assert.True(shadow.EnableCompare);
    }
}

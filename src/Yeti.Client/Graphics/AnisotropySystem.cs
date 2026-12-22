namespace Yeti.Graphics;

/// <summary>
/// Applies <see cref="RenderQuality.Anisotropy"/> and the temporal anti-aliasing mip bias live, in <c>First</c>: when
/// either changes (or a device is attached), <see cref="GpuInterop.Anisotropy"/> and <see cref="GpuInterop.MipBias"/>
/// follow and every loaded texture file's eligible sampler is updated (<see cref="Textures.ApplyAnisotropy"/>), and the
/// imported models' material textures with them (<see cref="GpuInterop.DetailTextures"/>). The bias is the one the
/// post-processor asked for last frame (<see cref="GpuInterop.TemporalMipBias"/>, M24). Terrain layers read
/// <see cref="GpuInterop.TiledTrilinear"/> each draw.
/// </summary>
internal sealed class AnisotropySystem(RenderQuality quality, Textures textures) : GameSystem
{
    private bool _applied;

    protected override void OnUpdate()
    {
        if (!GpuInterop.HasDevice)
        {
            _applied = false;
            return;
        }
        var level = quality.AnisotropyLevel;
        var bias = GpuInterop.TemporalMipBias;
        if (_applied && level == GpuInterop.Anisotropy && bias == GpuInterop.MipBias) return;
        GpuInterop.Anisotropy = level;
        GpuInterop.MipBias = bias;
        textures.ApplyAnisotropy();
        _applied = true;
    }
}

namespace Yeti.Graphics;

/// <summary>
/// Applies <see cref="RenderQuality.Anisotropy"/> live, in <c>First</c>: when it changes (or a device is attached),
/// <see cref="GpuInterop.Anisotropy"/> follows and every loaded texture file's eligible sampler is updated
/// (<see cref="Textures.ApplyAnisotropy"/>). Terrain layers read <see cref="GpuInterop.TiledTrilinear"/> each draw.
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
        if (_applied && level == GpuInterop.Anisotropy) return;
        GpuInterop.Anisotropy = level;
        textures.ApplyAnisotropy();
        _applied = true;
    }
}

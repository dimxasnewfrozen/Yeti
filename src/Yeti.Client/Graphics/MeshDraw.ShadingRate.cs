using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// Variable-rate shading in the camera's passes (M23b B4, <see cref="VariableRateShading"/>): the camera's rate image on
/// every section's render pass, and draws' own rates (the sky and particles coarser, 3D debug and text at full rate),
/// recorded on lists that draw v2 programs (the native full tier) while the camera runs it.
/// </summary>
internal sealed partial class MeshDraw
{
    private GpuTexture _nextRates; // for the next BeginCamera
    private bool _nextVrs, _vrs;
    private ShadingRate _drawRate;
    private ShadingRateCombiner _drawCombiner = ShadingRateCombiner.Max;

    /// <summary>The sky's own rate while the camera runs VRS (<see cref="VariableRateShading.SkyRate"/>).</summary>
    public ShadingRate SkyShadingRate { get; set; } = ShadingRate.Rate2x2;

    /// <summary>Particles' own rate while the camera runs VRS (<see cref="VariableRateShading.ParticleRate"/>).</summary>
    public ShadingRate ParticleShadingRate { get; set; } = ShadingRate.Rate2x2;

    /// <summary>Whether the open camera runs variable-rate shading (draws' rates are recorded).</summary>
    public bool VariableRate => _inCamera && _vrs;

    /// <summary>
    /// The next camera's variable-rate shading (<see cref="BeginCamera"/> takes it, then it is cleared): its rate image
    /// (default: none, draws' own rates only) and whether it runs at all.
    /// </summary>
    public void SetNextCameraShadingRate(GpuTexture rates, bool active)
    {
        _nextRates = active ? rates : default;
        _nextVrs = active;
    }

    /// <summary>Applies the pending camera rate to the pass about to begin (BeginCamera).</summary>
    private void TakeCameraShadingRate(bool window)
    {
        _vrs = _nextVrs;
        if (_vrs && !window && !_nextRates.IsNull) _pass = _pass with { ShadingRate = _nextRates };
        (_nextRates, _nextVrs) = (default, false);
        (_drawRate, _drawCombiner) = (ShadingRate.Rate1x1, ShadingRateCombiner.Max);
    }

    /// <summary>
    /// The rate of the camera's draws that follow (<see cref="ICommandListV2.SetShadingRate"/>), until the next call or the
    /// camera's end: <see cref="ShadingRateCombiner.Max"/> makes <paramref name="rate"/> a floor under the image's,
    /// <see cref="ShadingRateCombiner.Keep"/> ignores the image. Nothing unless the camera runs VRS.
    /// </summary>
    public void SetDrawShadingRate(ShadingRate rate, ShadingRateCombiner combiner = ShadingRateCombiner.Max)
    {
        if (!VariableRate) return;
        (_drawRate, _drawCombiner) = (rate, combiner);
        if (_inSection) _v2?.SetShadingRate(rate, combiner);
    }

    /// <summary>Back to the pass's default: 1×1, the image's rate (<see cref="ShadingRateCombiner.Max"/>).</summary>
    public void ResetDrawShadingRate() => SetDrawShadingRate(ShadingRate.Rate1x1, ShadingRateCombiner.Max);

    /// <summary>A new section starts at the default; a draw rate set before it is applied again.</summary>
    private void ReapplyDrawShadingRate()
    {
        if (_vrs && (_drawRate != ShadingRate.Rate1x1 || _drawCombiner != ShadingRateCombiner.Max)) _v2?.SetShadingRate(_drawRate, _drawCombiner);
    }

    private void EndCameraShadingRate()
    {
        _vrs = false;
        (_drawRate, _drawCombiner) = (ShadingRate.Rate1x1, ShadingRateCombiner.Max);
    }
}

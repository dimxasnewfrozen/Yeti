using System.Numerics;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>The single-cascade reference fit the shadow tests compare against (moved out of the engine, which never uses it).</summary>
internal static class ShadowFits
{
    /// <summary>
    /// One map fitted to <paramref name="view"/> up to the shadow distance, for a <paramref name="resolution"/>-texel map:
    /// a single cascade.
    /// </summary>
    public static bool TryFit(in CameraView view, Vector3 lightDirection, in ShadowSettings settings, int resolution,
        ReadOnlySpan<RenderItem3D> items, out ShadowFit fit)
    {
        var distance = ShadowMap.ShadowDistance(view, settings);
        var ok = ShadowMap.TryFitSlice(view, lightDirection, settings, resolution, items, 0f, distance, out fit);
        fit.Distance = distance;
        return ok;
    }
}

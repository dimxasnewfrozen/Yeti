using System.Numerics;

namespace Yeti.Graphics;

/// <summary>Per-layer draw distances (<see cref="Camera3D.LayerCullDistances"/>), shared by the lit and shadow passes.</summary>
internal static class DistanceCulling
{
    /// <summary>
    /// Whether an item on the layer <paramref name="layerBit"/> (<c>1u &lt;&lt; layer</c>) with the bounding sphere
    /// (<paramref name="center"/>, <paramref name="radius"/>) is within its layer's distance of <paramref name="camera"/>:
    /// the nearest point of the sphere counts. No distances, a layer past the array's end, or a distance that isn't
    /// positive means no limit.
    /// </summary>
    public static bool Visible(float[]? distances, uint layerBit, Vector3 camera, Vector3 center, float radius, float scale = 1f)
    {
        if (distances == null || layerBit == 0) return true;
        var layer = BitOperations.TrailingZeroCount(layerBit);
        if ((uint)layer >= (uint)distances.Length) return true;
        var max = distances[layer];
        if (!(max > 0)) return true;
        var reach = max * scale + MathF.Max(radius, 0f); // scale: the quality tier's CullDistanceScale (M21)
        return Vector3.DistanceSquared(camera, center) <= reach * reach;
    }
}

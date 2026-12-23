using System.Numerics;

namespace Yeti.Terrains;

/// <summary>What a sculpt brush does to the heights under it.</summary>
public enum TerrainSculpt
{
    /// <summary>Adds <c>amount</c> meters (times the falloff).</summary>
    Raise,

    /// <summary>Subtracts <c>amount</c> meters.</summary>
    Lower,

    /// <summary>Moves each height towards the average of its neighbours by <c>amount</c> (0..1).</summary>
    Smooth,

    /// <summary>Moves heights towards the target height by <c>amount</c> (0..1); the editor's target is the height where the stroke started.</summary>
    Flatten,

    /// <summary>Like <see cref="Flatten"/> with a target height the caller chooses.</summary>
    SetHeight,
}

/// <summary>A brush's footprint: a circle with a soft edge.</summary>
public struct TerrainBrush
{
    /// <summary>The radius in meters. Default 5.</summary>
    public float Radius;

    /// <summary>The fraction of the radius, from the rim inwards, over which the effect fades out (0 hard edge, 1 fades from the center). Default 0.5.</summary>
    public float Falloff;

    /// <summary>A 5 m brush with a half-radius soft edge.</summary>
    public TerrainBrush()
    {
        Radius = 5f;
        Falloff = 0.5f;
    }

    /// <summary>A brush of <paramref name="radius"/> meters.</summary>
    public TerrainBrush(float radius, float falloff = 0.5f)
    {
        Radius = radius;
        Falloff = falloff;
    }

    /// <summary>
    /// How strongly the brush acts at <paramref name="distance"/> meters from its center: 1 inside the hard core, then a
    /// smooth step down to 0 at the rim.
    /// </summary>
    public readonly float Weight(float distance)
    {
        if (!(Radius > 0) || distance >= Radius) return 0f;
        var falloff = Math.Clamp(Falloff, 0f, 1f);
        var core = Radius * (1f - falloff);
        if (distance <= core) return 1f;
        var t = (distance - core) / (Radius - core);
        return 1f - t * t * (3f - 2f * t);
    }
}

/// <summary>
/// Sculpt and paint operations on <see cref="TerrainData"/>: what the editor's brushes do, available to games too
/// (craters, footprints, runtime terraforming; servers included). Each call marks what it changed, so renderers and
/// physics update only those chunks. Allocation-free after the first call on a terrain.
/// </summary>
public static class TerrainBrushes
{
    /// <summary>The samples a brush at <paramref name="center"/> (local meters, X and Z) can touch, clipped to the grid.</summary>
    public static TerrainRect SampleRect(TerrainData data, Vector2 center, float radius)
    {
        var cell = data.CellSize;
        var r = new TerrainRect(
            (int)MathF.Floor((center.X - radius) / cell.X), (int)MathF.Floor((center.Y - radius) / cell.Y),
            (int)MathF.Ceiling((center.X + radius) / cell.X), (int)MathF.Ceiling((center.Y + radius) / cell.Y));
        return Clip(r, data.SamplesX, data.SamplesZ);
    }

    /// <summary>The splat texels a brush at <paramref name="center"/> can touch, clipped to the map.</summary>
    public static TerrainRect SplatRect(TerrainData data, Vector2 center, float radius)
    {
        var tx = data.Size.X / (data.SplatWidth - 1);
        var tz = data.Size.Y / (data.SplatDepth - 1);
        var r = new TerrainRect(
            (int)MathF.Floor((center.X - radius) / tx), (int)MathF.Floor((center.Y - radius) / tz),
            (int)MathF.Ceiling((center.X + radius) / tx), (int)MathF.Ceiling((center.Y + radius) / tz));
        return Clip(r, data.SplatWidth, data.SplatDepth);
    }

    private static TerrainRect Clip(TerrainRect r, int w, int h)
    {
        r = new TerrainRect(Math.Max(r.MinX, 0), Math.Max(r.MinZ, 0), Math.Min(r.MaxX, w - 1), Math.Min(r.MaxZ, h - 1));
        return r.IsEmpty ? TerrainRect.Empty : r;
    }

    /// <summary>
    /// Sculpts the heights under a brush at <paramref name="center"/> (local meters, X and Z). Heights stay within
    /// 0..<see cref="TerrainData.HeightScale"/>.
    /// </summary>
    /// <param name="data">The terrain.</param>
    /// <param name="center">The brush center in the terrain's local space (X, Z).</param>
    /// <param name="brush">The footprint.</param>
    /// <param name="mode">What to do.</param>
    /// <param name="amount">Meters for raise and lower; a 0..1 fraction per call for smooth, flatten and set height (multiply by the frame time for a rate).</param>
    /// <param name="target">The target height for <see cref="TerrainSculpt.Flatten"/> and <see cref="TerrainSculpt.SetHeight"/>, local meters.</param>
    /// <returns>The samples that changed (empty if none).</returns>
    public static TerrainRect Sculpt(TerrainData data, Vector2 center, in TerrainBrush brush, TerrainSculpt mode, float amount, float target = 0f)
    {
        ArgumentNullException.ThrowIfNull(data);
        var rect = SampleRect(data, center, brush.Radius);
        if (rect.IsEmpty || !float.IsFinite(amount) || amount == 0) return TerrainRect.Empty;
        var heights = data.Heights;
        var w = data.SamplesX;
        var cell = data.CellSize;
        var max = data.HeightScale;
        var fraction = Math.Clamp(amount, 0f, 1f);

        // Smoothing reads the heights from before this call: copy the rect plus a one-sample border.
        Span<float> before = default;
        int bx0 = 0, bz0 = 0, bw = 0;
        if (mode == TerrainSculpt.Smooth)
        {
            bx0 = Math.Max(rect.MinX - 1, 0);
            bz0 = Math.Max(rect.MinZ - 1, 0);
            var bx1 = Math.Min(rect.MaxX + 1, w - 1);
            var bz1 = Math.Min(rect.MaxZ + 1, data.SamplesZ - 1);
            bw = bx1 - bx0 + 1;
            var n = bw * (bz1 - bz0 + 1);
            if (data.Scratch.Length < n) data.Scratch = new float[Math.Max(n, data.Scratch.Length * 2)];
            before = data.Scratch.AsSpan(0, n);
            for (var z = bz0; z <= bz1; z++) heights.Slice(z * w + bx0, bw).CopyTo(before.Slice((z - bz0) * bw, bw));
        }

        var changed = TerrainRect.Empty;
        for (var z = rect.MinZ; z <= rect.MaxZ; z++)
            for (var x = rect.MinX; x <= rect.MaxX; x++)
            {
                var k = brush.Weight(Vector2.Distance(new Vector2(x * cell.X, z * cell.Y), center));
                if (k <= 0) continue;
                ref var h = ref heights[z * w + x];
                var old = h;
                switch (mode)
                {
                    case TerrainSculpt.Raise: h += amount * k; break;
                    case TerrainSculpt.Lower: h -= amount * k; break;
                    case TerrainSculpt.Flatten:
                    case TerrainSculpt.SetHeight: h += (target - h) * fraction * k; break;
                    case TerrainSculpt.Smooth:
                    {
                        float sum = 0;
                        var count = 0;
                        for (var dz = -1; dz <= 1; dz++)
                            for (var dx = -1; dx <= 1; dx++)
                            {
                                int sx = x + dx, sz = z + dz;
                                if ((uint)sx >= (uint)w || (uint)sz >= (uint)data.SamplesZ) continue;
                                sum += before[(sz - bz0) * bw + sx - bx0];
                                count++;
                            }
                        h += (sum / count - before[(z - bz0) * bw + x - bx0]) * fraction * k;
                        break;
                    }
                }
                h = Math.Clamp(h, 0f, max);
                if (h != old) changed = changed.Union(new TerrainRect(x, z, x, z));
            }
        data.MarkHeightsChanged(changed);
        return changed;
    }

    /// <summary>
    /// Paints <paramref name="layer"/> under a brush: raises its weight towards full by <paramref name="amount"/> (0..1
    /// per call, times the falloff) and lowers the other layers so each texel's weights still sum to 255. With slope
    /// limits, only texels whose ground slope (degrees) lies in <paramref name="minSlope"/>..<paramref name="maxSlope"/> are painted, and
    /// with height limits only those between <paramref name="minHeight"/> and <paramref name="maxHeight"/> (local meters).
    /// </summary>
    /// <returns>The splat texels that changed (empty if none).</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="layer"/> isn't 0..<see cref="TerrainData.MaxLayers"/>-1.</exception>
    public static TerrainRect Paint(TerrainData data, Vector2 center, in TerrainBrush brush, int layer, float amount, float minSlope = 0f, float maxSlope = 90f,
        float minHeight = 0f, float maxHeight = float.PositiveInfinity)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentOutOfRangeException.ThrowIfNegative(layer);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(layer, TerrainData.MaxLayers);
        var rect = SplatRect(data, center, brush.Radius);
        amount = Math.Clamp(float.IsFinite(amount) ? amount : 0f, 0f, 1f);
        if (rect.IsEmpty || amount == 0) return TerrainRect.Empty;
        var tx = data.Size.X / (data.SplatWidth - 1);
        var tz = data.Size.Y / (data.SplatDepth - 1);
        var limited = minSlope > 0 || maxSlope < 90;
        var cosMin = MathF.Cos(Math.Clamp(minSlope, 0, 90) * MathF.PI / 180f);
        var cosMax = MathF.Cos(Math.Clamp(maxSlope, 0, 90) * MathF.PI / 180f);
        var splat = data.Splat;
        Span<float> w = stackalloc float[TerrainData.MaxLayers];
        var changed = TerrainRect.Empty;
        for (var z = rect.MinZ; z <= rect.MaxZ; z++)
            for (var x = rect.MinX; x <= rect.MaxX; x++)
            {
                var p = new Vector2(x * tx, z * tz);
                var k = brush.Weight(Vector2.Distance(p, center)) * amount;
                if (k <= 0) continue;
                if (limited)
                {
                    var up = data.SampleNormal(p.X, p.Y).Y; // cos(slope)
                    if (up > cosMin + 1e-6f || up < cosMax - 1e-6f) continue;
                }
                if ((minHeight > 0f || maxHeight < data.HeightScale) && data.SampleHeight(p.X, p.Y) is var height && (height < minHeight || height > maxHeight)) continue;
                var total = 0f;
                for (var i = 0; i < TerrainData.MaxLayers; i++) total += w[i] = splat[data.SplatIndex(x, z, i)];
                if (total <= 0) { w[layer] = 255; total = 255; }
                for (var i = 0; i < TerrainData.MaxLayers; i++) w[i] *= 255f / total; // normalize first
                var oldTarget = w[layer];
                var newTarget = oldTarget + (255f - oldTarget) * k;
                var rest = 255f - oldTarget;
                var scale = rest > 1e-4f ? (255f - newTarget) / rest : 0f;
                var sum = 0;
                var anyChange = false;
                for (var i = 0; i < TerrainData.MaxLayers; i++)
                {
                    if (i == layer) continue;
                    var b = (byte)Math.Clamp((int)MathF.Round(w[i] * scale), 0, 255);
                    ref var cell = ref splat[data.SplatIndex(x, z, i)];
                    anyChange |= cell != b;
                    cell = b;
                    sum += b;
                }
                ref var t = ref splat[data.SplatIndex(x, z, layer)];
                var tb = (byte)Math.Clamp(255 - sum, 0, 255);
                anyChange |= t != tb;
                t = tb;
                if (anyChange) changed = changed.Union(new TerrainRect(x, z, x, z));
            }
        data.MarkSplatChanged(changed);
        return changed;
    }
}

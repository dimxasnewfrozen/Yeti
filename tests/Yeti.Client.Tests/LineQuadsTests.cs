using System.Numerics;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M20: the batch draws 1-pixel lines as thin triangles (<see cref="LineQuads"/>), because GL and Vulkan rasterize line
/// primitives differently. Checked by rasterizing the triangles' coverage of pixel centres on the CPU.
/// </summary>
public class LineQuadsTests
{
    private const int W = 64, H = 32;

    /// <summary>An orthographic mvp that maps pixel coordinates (0..W, 0..H, y up) onto NDC.</summary>
    private static RlMatrix PixelOrtho() => new() { m0 = 2f / W, m12 = -1f, m5 = 2f / H, m13 = -1f, m10 = 1f, m15 = 1f };

    private static Vertex2D V(float x, float y, float z = 0f) => new() { X = x, Y = y, Z = z, Color = 0xFFFFFFFF };

    /// <summary>Which pixel centres the triangles cover (NDC in, pixels out).</summary>
    private static bool[,] Coverage(ReadOnlySpan<Vertex2D> tris)
    {
        var hit = new bool[W, H];
        for (var t = 0; t + 2 < tris.Length; t += 3)
        {
            Vector2 P(Vertex2D v) => new((v.X + 1f) * 0.5f * W, (v.Y + 1f) * 0.5f * H);
            var a = P(tris[t]);
            var b = P(tris[t + 1]);
            var c = P(tris[t + 2]);
            for (var y = 0; y < H; y++)
                for (var x = 0; x < W; x++)
                {
                    var p = new Vector2(x + 0.5f, y + 0.5f);
                    static float E(Vector2 u, Vector2 v, Vector2 p) => (v.X - u.X) * (p.Y - u.Y) - (v.Y - u.Y) * (p.X - u.X);
                    float e0 = E(a, b, p), e1 = E(b, c, p), e2 = E(c, a, p);
                    if ((e0 > 0 && e1 > 0 && e2 > 0) || (e0 < 0 && e1 < 0 && e2 < 0)) hit[x, y] = true;
                }
        }
        return hit;
    }

    private static Vertex2D[] Expand(CullMode cull, params Vertex2D[] lines)
    {
        var output = new Vertex2D[lines.Length / 2 * LineQuads.VerticesPerSegment];
        var n = LineQuads.Expand(lines, PixelOrtho(), W, H, cull, output);
        return output[..n];
    }

    [Fact]
    public void An_x_major_line_covers_one_pixel_per_column()
    {
        var hit = Coverage(Expand(CullMode.Back, V(2.3f, 5.2f), V(60.3f, 23.7f)));
        for (var x = 3; x < 60; x++)
        {
            var count = 0;
            for (var y = 0; y < H; y++) count += hit[x, y] ? 1 : 0;
            Assert.Equal(1, count);
        }
        for (var y = 0; y < H; y++) Assert.False(hit[62, y] || hit[0, y]); // nothing past the ends
    }

    [Fact]
    public void A_y_major_line_covers_one_pixel_per_row()
    {
        var hit = Coverage(Expand(CullMode.Back, V(10.2f, 1.3f), V(20.7f, 30.6f)));
        for (var y = 2; y < 30; y++)
        {
            var count = 0;
            for (var x = 0; x < W; x++) count += hit[x, y] ? 1 : 0;
            Assert.Equal(1, count);
        }
    }

    [Fact]
    public void A_line_through_pixel_centres_covers_exactly_that_row()
    {
        var hit = Coverage(Expand(CullMode.Back, V(4.1f, 10.5f), V(40.1f, 10.5f)));
        for (var x = 5; x < 40; x++)
            for (var y = 0; y < H; y++)
                Assert.Equal(y == 10, hit[x, y]);
    }

    [Fact]
    public void Triangles_wind_for_the_pipelines_culling_and_depth_and_colour_carry_over()
    {
        foreach (var (cull, ccw) in new[] { (CullMode.Back, true), (CullMode.None, true), (CullMode.Front, false) })
        {
            var t = Expand(cull, V(10, 20, 0.5f) with { Color = 0xFF0000FF }, V(30, 8, 0.5f) with { Color = 0xFF00FF00 });
            Assert.Equal(6, t.Length);
            for (var i = 0; i < 6; i += 3)
            {
                var area = (t[i + 1].X - t[i].X) * (t[i + 2].Y - t[i].Y) - (t[i + 2].X - t[i].X) * (t[i + 1].Y - t[i].Y);
                Assert.Equal(ccw, area > 0);
            }
            Assert.All(t, v => Assert.Equal(0.5f, v.Z));
            Assert.Contains(t, v => v.Color == 0xFF0000FF);
            Assert.Contains(t, v => v.Color == 0xFF00FF00);
        }
    }

    [Fact]
    public void Segments_are_clipped_at_the_near_plane_and_dropped_behind_it_or_when_degenerate()
    {
        // z beyond [-1, 1] in this orthographic mvp is behind the near plane (z < -w).
        Assert.Empty(Expand(CullMode.None, V(1, 1, -3f), V(9, 9, -2f)));
        Assert.Empty(Expand(CullMode.None, V(5, 5), V(5, 5)));
        var clipped = Expand(CullMode.None, V(0, 10, -3f), V(40, 10, 1f));
        Assert.Equal(6, clipped.Length);
        Assert.All(clipped, v => Assert.InRange(v.Z, -1.0001f, 1f)); // starts at the near plane
        Assert.InRange(clipped.Min(v => v.X), -1f + 2f * 19.99f / W, -1f + 2f * 20.01f / W); // z = -1 halfway along: x = 20
    }
}

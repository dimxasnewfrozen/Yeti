using System.Numerics;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// 1-pixel lines as thin triangles (M20): each segment becomes a parallelogram one pixel across its minor axis, so it
/// covers one pixel per column of an x-major line (per row of a y-major one), as GL's diamond-exit line rule does.
/// The batch draws lines this way on every backend, because GL and Vulkan rasterize line primitives by different rules
/// (D-074) while triangles rasterize the same. The vertices come out in normalized device coordinates, to be drawn with
/// an identity matrix.
/// </summary>
internal static class LineQuads
{
    /// <summary>Output vertices per segment (two triangles).</summary>
    public const int VerticesPerSegment = 6;

    /// <summary>
    /// Expands the segments in <paramref name="lines"/> (vertex pairs, positions in the space <paramref name="mvp"/>
    /// takes to clip space) for a viewport of <paramref name="width"/> × <paramref name="height"/> pixels. Segments are
    /// clipped at the near plane; ones wholly behind it, or shorter than a hundredth of a pixel, are dropped. Triangles
    /// wind counter-clockwise on screen unless <paramref name="cull"/> is <see cref="CullMode.Front"/>, so the pipeline's
    /// culling keeps them. Returns the vertices written to <paramref name="output"/>, which needs
    /// <see cref="VerticesPerSegment"/> per segment.
    /// </summary>
    public static int Expand(ReadOnlySpan<Vertex2D> lines, in RlMatrix mvp, float width, float height, CullMode cull, Span<Vertex2D> output)
    {
        var n = 0;
        var halfX = 1f / width;  // half a pixel in NDC (NDC spans 2 over the viewport)
        var halfY = 1f / height;
        for (var i = 0; i + 1 < lines.Length; i += 2)
        {
            var a = lines[i];
            var b = lines[i + 1];
            var ca = Clip(mvp, a);
            var cb = Clip(mvp, b);
            // The near plane, z = -w in GL clip space.
            float da = ca.Z + ca.W, db = cb.Z + cb.W;
            if (da < 0f && db < 0f) continue;
            if (da < 0f) ca = Vector4.Lerp(ca, cb, da / (da - db));
            else if (db < 0f) cb = Vector4.Lerp(cb, ca, db / (db - da));
            if (ca.W <= 0f || cb.W <= 0f) continue;
            var na = new Vector3(ca.X, ca.Y, ca.Z) / ca.W;
            var nb = new Vector3(cb.X, cb.Y, cb.Z) / cb.W;
            var dx = (nb.X - na.X) * width * 0.5f; // in pixels
            var dy = (nb.Y - na.Y) * height * 0.5f;
            if (dx * dx + dy * dy < 1e-4f) continue;
            // Across the minor axis: half a pixel either side.
            var off = MathF.Abs(dx) >= MathF.Abs(dy) ? new Vector3(0f, halfY, 0f) : new Vector3(halfX, 0f, 0f);
            Span<Vertex2D> q =
            [
                At(a, na - off), At(b, nb - off), At(b, nb + off), At(a, na + off),
            ];
            // Signed area on screen (y up): positive is counter-clockwise, GL's front face.
            var area = (q[1].X - q[0].X) * (q[2].Y - q[0].Y) - (q[2].X - q[0].X) * (q[1].Y - q[0].Y);
            var ccw = cull != CullMode.Front;
            if (area > 0f != ccw)
            {
                (q[1], q[3]) = (q[3], q[1]);
            }
            output[n++] = q[0];
            output[n++] = q[1];
            output[n++] = q[2];
            output[n++] = q[0];
            output[n++] = q[2];
            output[n++] = q[3];
        }
        return n;
    }

    /// <summary>rlgl's <c>mvp * vec4(position, 1)</c> with raylib's matrix layout.</summary>
    public static Vector4 Clip(in RlMatrix m, in Vertex2D v) => new(
        m.m0 * v.X + m.m4 * v.Y + m.m8 * v.Z + m.m12,
        m.m1 * v.X + m.m5 * v.Y + m.m9 * v.Z + m.m13,
        m.m2 * v.X + m.m6 * v.Y + m.m10 * v.Z + m.m14,
        m.m3 * v.X + m.m7 * v.Y + m.m11 * v.Z + m.m15);

    private static Vertex2D At(in Vertex2D source, Vector3 ndc)
    {
        var v = source;
        v.X = ndc.X;
        v.Y = ndc.Y;
        v.Z = ndc.Z;
        return v;
    }
}

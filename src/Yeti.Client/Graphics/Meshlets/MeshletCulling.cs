using System.Numerics;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// The CPU reference of the meshlet task stage's culling (M23 A7; meshlet.task and yeti_meshlet.glsl): the same tests in
/// the same space, for the tests (which compare the GPU's choices with it) and for the optional CPU statistics
/// (<see cref="MeshletRendering.CpuStatistics"/>). Matrices are in the engine's raylib order (column vectors; row i of the
/// matrix is GLSL's <c>vec4(m[0][i], m[1][i], m[2][i], m[3][i])</c> of the matrix a draw record holds). Pure, no allocation.
/// </summary>
internal static class MeshletCulling
{
    /// <summary>
    /// Whether the sphere (centre xyz, radius w; in the space <paramref name="clip"/> maps from) is entirely outside one of
    /// the frustum's six planes, taken from <paramref name="clip"/> as GL clip space (-w ≤ x, y, z ≤ w).
    /// </summary>
    public static bool OutsideFrustum(in Matrix4x4 clip, Vector4 sphere)
    {
        var r0 = new Vector4(clip.M11, clip.M12, clip.M13, clip.M14);
        var r1 = new Vector4(clip.M21, clip.M22, clip.M23, clip.M24);
        var r2 = new Vector4(clip.M31, clip.M32, clip.M33, clip.M34);
        var r3 = new Vector4(clip.M41, clip.M42, clip.M43, clip.M44);
        var p = new Vector4(sphere.X, sphere.Y, sphere.Z, 1);
        return Outside(r3 + r0, p, sphere.W) || Outside(r3 - r0, p, sphere.W) || Outside(r3 + r1, p, sphere.W) || Outside(r3 - r1, p, sphere.W)
            || Outside(r3 + r2, p, sphere.W) || Outside(r3 - r2, p, sphere.W);
    }

    private static bool Outside(Vector4 plane, Vector4 point, float radius)
    {
        var length = new Vector3(plane.X, plane.Y, plane.Z).Length();
        return length > 0 && Vector4.Dot(plane, point) < -radius * length;
    }

    /// <summary>
    /// meshoptimizer's cone test in the sphere form: every triangle of the meshlet faces away from <paramref name="camera"/>
    /// (in the meshlet's space). A cutoff of 1 or more never culls.
    /// </summary>
    public static bool Backfacing(in MeshletRecord m, Vector3 camera)
    {
        var d = m.Center - camera;
        return m.ConeCutoff < 1 && Vector3.Dot(d, m.ConeAxis) >= m.ConeCutoff * d.Length() + m.Radius;
    }

    /// <summary>
    /// The camera's position in an object's space: the view matrix's eye (raylib order, rigid) through the inverse of the
    /// model matrix (raylib order); the task stage computes the same from the draw record.
    /// </summary>
    public static Vector3 CameraInObject(in Matrix4x4 view, in Matrix4x4 model)
    {
        // Column-vector matrices: the eye is -Rᵀ t, with R the top-left 3x3 and t the last column.
        var t = new Vector3(view.M14, view.M24, view.M34);
        var eye = -new Vector3(view.M11 * t.X + view.M21 * t.Y + view.M31 * t.Z, view.M12 * t.X + view.M22 * t.Y + view.M32 * t.Z,
            view.M13 * t.X + view.M23 * t.Y + view.M33 * t.Z);
        if (!Matrix4x4.Invert(Matrix4x4.Transpose(model), out var inverse)) return eye;
        return Vector3.Transform(eye, inverse);
    }

    /// <summary>Whether the cones may cull for <paramref name="model"/> (raylib order): its 3x3 part keeps the winding (positive determinant).</summary>
    public static bool KeepsWinding(in Matrix4x4 model) =>
        model.M11 * (model.M22 * model.M33 - model.M23 * model.M32) - model.M12 * (model.M21 * model.M33 - model.M23 * model.M31)
        + model.M13 * (model.M21 * model.M32 - model.M22 * model.M31) > 0;

    /// <summary>
    /// What the task stage does with meshlet <paramref name="m"/> of a single draw: culled by the frustum (with
    /// <paramref name="frustum"/>) or the cone (with <paramref name="cones"/>, when the model keeps the winding).
    /// </summary>
    public static MeshletCull Classify(in MeshletRecord m, in Matrix4x4 mvp, Vector3 cameraInObject, bool frustum, bool cones)
    {
        if (frustum && OutsideFrustum(mvp, new Vector4(m.Center, m.Radius))) return MeshletCull.Frustum;
        if (cones && Backfacing(m, cameraInObject)) return MeshletCull.Cone;
        return MeshletCull.Visible;
    }

    /// <summary>
    /// The two-pass occlusion's decision for one meshlet (M23b B0; meshlet.task): <paramref name="cull"/> is this frame's
    /// frustum and cone test, <paramref name="history"/> whether it was drawn last frame (or the view has no history),
    /// <paramref name="occluded"/> the late pass's Hi-Z test. The early pass draws it when it has a history and passes the
    /// tests; the late pass when it is visible and the early pass didn't; it is remembered as visible when it passes all
    /// three tests.
    /// </summary>
    public static (bool Early, bool Late, bool Remember) TwoPass(MeshletCull cull, bool history, bool occluded)
    {
        var passes = cull == MeshletCull.Visible;
        var visible = passes && !occluded;
        var early = history && passes;
        return (early, visible && !history, visible);
    }

    /// <summary>
    /// The Hi-Z pyramid of a viewport's linear view depths (row-major, <paramref name="width"/> × <paramref name="height"/>;
    /// +inf or 1e30 for the sky): the CPU reference of the Hi-Z kernels (foliage_hiz_depth.comp with 4×4 blocks and the
    /// farthest depth, then foliage_hiz_reduce.comp), level by level, sized as <see cref="MeshletOcclusion.Pyramid"/>.
    /// </summary>
    public static float[][] HiZ(ReadOnlySpan<float> depth, int width, int height)
    {
        var (levels, w0, h0) = MeshletOcclusion.Pyramid(width, height);
        var result = new float[levels][];
        var level0 = result[0] = new float[w0 * h0];
        const int n = MeshletOcclusion.Block;
        for (var y = 0; y < h0; y++)
            for (var x = 0; x < w0; x++)
            {
                var farthest = 0f;
                for (var by = 0; by < n; by++)
                    for (var bx = 0; bx < n; bx++)
                    {
                        int sx = x * n + bx, sy = y * n + by;
                        if (sx < width && sy < height) farthest = MathF.Max(farthest, depth[sy * width + sx]);
                    }
                level0[y * w0 + x] = farthest;
            }
        for (var k = 1; k < levels; k++)
        {
            int sw = Math.Max(1, w0 >> (k - 1)), sh = Math.Max(1, h0 >> (k - 1)), w = Math.Max(1, w0 >> k), h = Math.Max(1, h0 >> k);
            var source = result[k - 1];
            var level = result[k] = new float[w * h];
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                {
                    var ex = x == w - 1 && (sw & 1) != 0 ? 3 : 2;
                    var ey = y == h - 1 && (sh & 1) != 0 ? 3 : 2;
                    var farthest = 0f;
                    for (var dy = 0; dy < ey; dy++)
                        for (var dx = 0; dx < ex; dx++)
                            farthest = MathF.Max(farthest, source[Math.Min(y * 2 + dy, sh - 1) * sw + Math.Min(x * 2 + dx, sw - 1)]);
                    level[y * w + x] = farthest;
                }
        }
        return result;
    }

    /// <summary>
    /// The late pass's Hi-Z test (yeti_meshlet.glsl's <c>yetiMeshletOccluded</c>): whether the world sphere
    /// (<paramref name="center"/>, <paramref name="radius"/>) lies behind the farthest depth of <paramref name="hiz"/> (a
    /// pyramid of a <paramref name="width"/> × <paramref name="height"/> viewport, <see cref="HiZ"/>) where its screen
    /// rectangle falls, seen through <paramref name="view"/> and <paramref name="viewProjection"/> (raylib order, as drawn).
    /// Conservative: near the camera, off screen or too wide counts as visible.
    /// </summary>
    public static bool Occluded(Vector3 center, float radius, in Matrix4x4 view, in Matrix4x4 viewProjection, float[][] hiz, int width, int height)
    {
        var p = new Vector4(center, 1);
        var nearest = -Vector4.Dot(Row(view, 2), p) - radius;
        if (nearest <= 0.05f) return false;
        var clip = new Vector4(Vector4.Dot(Row(viewProjection, 0), p), Vector4.Dot(Row(viewProjection, 1), p), 0, Vector4.Dot(Row(viewProjection, 3), p));
        if (clip.W <= 1e-4f) return false;
        var ndc = new Vector2(clip.X / clip.W, clip.Y / clip.W);
        var wNear = clip.W - radius * new Vector3(viewProjection.M41, viewProjection.M42, viewProjection.M43).Length();
        if (wNear <= 1e-4f) return false;
        var extent = radius * new Vector2(MathF.Abs(viewProjection.M11) + MathF.Abs(viewProjection.M12) + MathF.Abs(viewProjection.M13),
            MathF.Abs(viewProjection.M21) + MathF.Abs(viewProjection.M22) + MathF.Abs(viewProjection.M23)) / wNear;
        Vector2 lo = ndc - extent, hi = ndc + extent;
        if (lo.X < -1 || lo.Y < -1 || hi.X > 1 || hi.Y > 1) return false;
        var scale = new Vector2(width, height) / MeshletOcclusion.Block;
        Vector2 t0 = (lo * 0.5f + new Vector2(0.5f)) * scale, t1 = (hi * 0.5f + new Vector2(0.5f)) * scale;
        int x0 = (int)MathF.Floor(MathF.Min(t0.X, t1.X)), y0 = (int)MathF.Floor(MathF.Min(t0.Y, t1.Y));
        int x1 = (int)MathF.Floor(MathF.Max(t0.X, t1.X)), y1 = (int)MathF.Floor(MathF.Max(t0.Y, t1.Y));
        var (levels, w0, h0) = MeshletOcclusion.Pyramid(width, height);
        var level = 0;
        while ((x1 - x0 > 1 || y1 - y0 > 1) && level < levels - 1)
        {
            level++;
            x0 >>= 1;
            y0 >>= 1;
            x1 >>= 1;
            y1 >>= 1;
        }
        if (x1 - x0 > 1 || y1 - y0 > 1) return false;
        int w = Math.Max(1, w0 >> level), h = Math.Max(1, h0 >> level);
        x0 = Math.Clamp(x0, 0, w - 1);
        x1 = Math.Clamp(x1, 0, w - 1);
        y0 = Math.Clamp(y0, 0, h - 1);
        y1 = Math.Clamp(y1, 0, h - 1);
        var farthest = 0f;
        for (var y = y0; y <= y1; y++)
            for (var x = x0; x <= x1; x++) farthest = MathF.Max(farthest, hiz[level][y * w + x]);
        return nearest > farthest;
    }

    /// <summary>Row <paramref name="i"/> of a raylib-order matrix (column vectors): what it dots a point with.</summary>
    private static Vector4 Row(in Matrix4x4 m, int i) => i switch
    {
        0 => new Vector4(m.M11, m.M12, m.M13, m.M14),
        1 => new Vector4(m.M21, m.M22, m.M23, m.M24),
        2 => new Vector4(m.M31, m.M32, m.M33, m.M34),
        _ => new Vector4(m.M41, m.M42, m.M43, m.M44),
    };
}

/// <summary>What the meshlet culling decided for one meshlet.</summary>
internal enum MeshletCull
{
    /// <summary>Drawn.</summary>
    Visible,

    /// <summary>Outside the view frustum.</summary>
    Frustum,

    /// <summary>All its triangles face away from the camera.</summary>
    Cone,
}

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

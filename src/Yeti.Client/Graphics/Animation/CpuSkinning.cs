using System.Numerics;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// CPU skinning (the fallback path, <see cref="SkinningMode.Cpu"/>): raylib 6.0's <c>UpdateModelAnimation</c> for a
/// one-keyframe clip at frame 0, operation for operation, without its GL upload (M19 S7c, D-073; the self-test of S7c
/// proved it bit for bit against raylib). The skinned positions and normals land in each owned mesh's
/// <c>AnimVertices</c>/<c>AnimNormals</c>; <see cref="Animators"/> then writes them into the mesh's dynamic device buffers
/// through the frame's command list, before the frame's first pass.
/// </summary>
/// <remarks>
/// Matrices are in raylib's order (see <see cref="RaylibMath"/>): <c>M(r+1)(c+1)</c> is raylib's row <c>r</c>, column
/// <c>c</c>, so raylib's <c>m12</c>/<c>m13</c>/<c>m14</c> (the translation) are <c>M14</c>/<c>M24</c>/<c>M34</c>. Every
/// sum runs left to right as raymath's does, so the vertices are bit-identical to raylib's.
/// </remarks>
internal static class CpuSkinning
{
    /// <summary>
    /// raylib's bone update for a pose: each bone's current pose (<paramref name="current"/>, raylib's
    /// <c>model.currentPose</c>: the pose lerped and slerped with itself at 0, as raylib does for a one-keyframe clip)
    /// and its skin matrix (<paramref name="bones"/>, <c>model.boneMatrices</c>: the inverse bind matrix times the
    /// current one). Fills <paramref name="normals"/> with each bone's normal matrix (transpose of the inverse), which
    /// raylib recomputes per vertex. False when there are no bones.
    /// </summary>
    public static bool PoseBones(ReadOnlySpan<BonePose> bindPose, Span<BonePose> current, Span<Matrix4x4> bones, ReadOnlySpan<BonePose> pose,
        Span<Matrix4x4> normals)
    {
        if (bindPose.IsEmpty || current.IsEmpty || bones.IsEmpty) return false;
        var count = Math.Min(Math.Min(Math.Min(bindPose.Length, pose.Length), normals.Length), Math.Min(current.Length, bones.Length));
        for (var b = 0; b < count; b++)
        {
            ref readonly var key = ref pose[b];
            ref var c = ref current[b];
            c.Translation = Lerp(key.Translation, key.Translation, 0f);
            c.Rotation = Slerp(key.Rotation, key.Rotation, 0f);
            c.Scale = Lerp(key.Scale, key.Scale, 0f);
            var bind = PoseMatrix(bindPose[b]);
            var bone = RaylibMath.Multiply(RaylibMath.Invert(bind), PoseMatrix(c));
            bones[b] = bone;
            normals[b] = Matrix4x4.Transpose(RaylibMath.Invert(bone));
        }
        return true;
    }

    /// <summary>
    /// raylib's per-vertex skinning of one mesh (<c>UpdateModelAnimationVertexBuffers</c>): positions and normals from the
    /// shared bind-pose arrays into the mesh's own <c>AnimVertices</c>/<c>AnimNormals</c>, up to four weighted bones per
    /// vertex. Returns whether any vertex had a weight (raylib uploads only then). Bone indices past
    /// <paramref name="boneCount"/> are skipped (raylib would read past its array).
    /// </summary>
    public static bool SkinMesh(MeshData mesh, ReadOnlySpan<Matrix4x4> bones, ReadOnlySpan<Matrix4x4> normals, int boneCount)
    {
        if (mesh.BoneWeights == null || mesh.BoneIndices == null || mesh.AnimVertices == null || mesh.AnimNormals == null || mesh.Vertices == null)
            return false;
        var animVertices = mesh.AnimVertices;
        var animNormals = mesh.AnimNormals;
        var vertices = mesh.Vertices;
        var meshNormals = mesh.Normals;
        var weights = mesh.BoneWeights;
        var indices = mesh.BoneIndices;
        var values = mesh.VertexCount * 3;
        var updated = false;
        var counter = 0;
        for (var v = 0; v < values; v += 3)
        {
            animVertices[v] = 0;
            animVertices[v + 1] = 0;
            animVertices[v + 2] = 0;
            animNormals[v] = 0;
            animNormals[v + 1] = 0;
            animNormals[v + 2] = 0;
            for (var j = 0; j < 4; j++, counter++)
            {
                var weight = weights[counter];
                int index = indices[counter];
                if (weight == 0.0f || index >= boneCount || index >= bones.Length) continue;
                var p = Transform(new Vector3(vertices[v], vertices[v + 1], vertices[v + 2]), bones[index]);
                animVertices[v] += p.X * weight;
                animVertices[v + 1] += p.Y * weight;
                animVertices[v + 2] += p.Z * weight;
                updated = true;
                if (meshNormals == null) continue;
                var n = Transform(new Vector3(meshNormals[v], meshNormals[v + 1], meshNormals[v + 2]), normals[index]);
                animNormals[v] += n.X * weight;
                animNormals[v + 1] += n.Y * weight;
                animNormals[v + 2] += n.Z * weight;
            }
        }
        return updated;
    }

    /// <summary>
    /// raylib's bone matrix of a pose: <c>MatrixMultiply(MatrixMultiply(MatrixScale(s), QuaternionToMatrix(q)),
    /// MatrixTranslate(t))</c>.
    /// </summary>
    public static Matrix4x4 PoseMatrix(in BonePose pose)
    {
        var scale = default(Matrix4x4);
        scale.M11 = pose.Scale.X;
        scale.M22 = pose.Scale.Y;
        scale.M33 = pose.Scale.Z;
        scale.M44 = 1.0f;
        var translate = Matrix4x4.Identity;
        translate.M14 = pose.Translation.X;
        translate.M24 = pose.Translation.Y;
        translate.M34 = pose.Translation.Z;
        return RaylibMath.Multiply(RaylibMath.Multiply(scale, QuaternionToMatrix(pose.Rotation)), translate);
    }

    /// <summary>raymath's <c>QuaternionToMatrix</c> (raylib order).</summary>
    public static Matrix4x4 QuaternionToMatrix(Quaternion q)
    {
        var result = Matrix4x4.Identity;
        var a2 = q.X * q.X;
        var b2 = q.Y * q.Y;
        var c2 = q.Z * q.Z;
        var ac = q.X * q.Z;
        var ab = q.X * q.Y;
        var bc = q.Y * q.Z;
        var ad = q.W * q.X;
        var bd = q.W * q.Y;
        var cd = q.W * q.Z;
        result.M11 = 1 - 2 * (b2 + c2); // m0
        result.M21 = 2 * (ab + cd); // m1
        result.M31 = 2 * (ac - bd); // m2
        result.M12 = 2 * (ab - cd); // m4
        result.M22 = 1 - 2 * (a2 + c2); // m5
        result.M32 = 2 * (bc + ad); // m6
        result.M13 = 2 * (ac + bd); // m8
        result.M23 = 2 * (bc - ad); // m9
        result.M33 = 1 - 2 * (a2 + b2); // m10
        return result;
    }

    /// <summary>raymath's <c>Vector3Transform</c> (raylib order).</summary>
    public static Vector3 Transform(Vector3 v, in Matrix4x4 m) => new(
        m.M11 * v.X + m.M12 * v.Y + m.M13 * v.Z + m.M14,
        m.M21 * v.X + m.M22 * v.Y + m.M23 * v.Z + m.M24,
        m.M31 * v.X + m.M32 * v.Y + m.M33 * v.Z + m.M34);

    /// <summary>raymath's <c>Vector3Lerp</c>.</summary>
    public static Vector3 Lerp(Vector3 a, Vector3 b, float amount) =>
        new(a.X + amount * (b.X - a.X), a.Y + amount * (b.Y - a.Y), a.Z + amount * (b.Z - a.Z));

    /// <summary>raymath's <c>QuaternionSlerp</c> (with its <c>QuaternionNlerp</c> for close rotations).</summary>
    public static Quaternion Slerp(Quaternion q1, Quaternion q2, float amount)
    {
        const float epsilon = 0.000001f;
        var cosHalfTheta = q1.X * q2.X + q1.Y * q2.Y + q1.Z * q2.Z + q1.W * q2.W;
        if (cosHalfTheta < 0)
        {
            q2 = new Quaternion(-q2.X, -q2.Y, -q2.Z, -q2.W);
            cosHalfTheta = -cosHalfTheta;
        }
        if (MathF.Abs(cosHalfTheta) >= 1.0f) return q1;
        if (cosHalfTheta > 0.95f)
        {
            var r = new Quaternion(q1.X + amount * (q2.X - q1.X), q1.Y + amount * (q2.Y - q1.Y), q1.Z + amount * (q2.Z - q1.Z),
                q1.W + amount * (q2.W - q1.W));
            var length = MathF.Sqrt(r.X * r.X + r.Y * r.Y + r.Z * r.Z + r.W * r.W);
            if (length == 0.0f) length = 1.0f;
            var inverse = 1.0f / length;
            return new Quaternion(r.X * inverse, r.Y * inverse, r.Z * inverse, r.W * inverse);
        }
        var halfTheta = MathF.Acos(cosHalfTheta);
        var sinHalfTheta = MathF.Sqrt(1.0f - cosHalfTheta * cosHalfTheta);
        if (MathF.Abs(sinHalfTheta) < epsilon)
            return new Quaternion(q1.X * 0.5f + q2.X * 0.5f, q1.Y * 0.5f + q2.Y * 0.5f, q1.Z * 0.5f + q2.Z * 0.5f, q1.W * 0.5f + q2.W * 0.5f);
        var ratioA = MathF.Sin((1 - amount) * halfTheta) / sinHalfTheta;
        var ratioB = MathF.Sin(amount * halfTheta) / sinHalfTheta;
        return new Quaternion(q1.X * ratioA + q2.X * ratioB, q1.Y * ratioA + q2.Y * ratioB, q1.Z * ratioA + q2.Z * ratioB, q1.W * ratioA + q2.W * ratioB);
    }
}

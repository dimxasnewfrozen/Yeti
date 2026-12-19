using System.Numerics;
using System.Runtime.CompilerServices;
using RlMesh = Raylib_cs.Mesh;
using RlModel = Raylib_cs.Model;

namespace Yeti.Graphics;

/// <summary>
/// CPU skinning (the fallback path, <see cref="SkinningMode.Cpu"/>): raylib 6.0's <c>UpdateModelAnimation</c> for a
/// one-keyframe clip at frame 0, operation for operation, without its GL upload (M19 S7c, D-073). The skinned positions
/// and normals land in each owned mesh's <c>animVertices</c>/<c>animNormals</c>; <see cref="Animators"/> then writes them
/// into the mesh's dynamic device buffers through the frame's command list, before the frame's first pass.
/// </summary>
/// <remarks>
/// Matrices are in raylib's order (see <see cref="RaylibMath"/>): <c>M(r+1)(c+1)</c> is raylib's row <c>r</c>, column
/// <c>c</c>, so raylib's <c>m12</c>/<c>m13</c>/<c>m14</c> (the translation) are <c>M14</c>/<c>M24</c>/<c>M34</c>. Every
/// sum runs left to right as raymath's does, so the vertices are bit-identical to raylib's.
/// </remarks>
internal static unsafe class CpuSkinning
{
    /// <summary>
    /// raylib's bone update for a pose: each bone's current pose (<c>model.currentPose</c>: the pose lerped and slerped
    /// with itself at 0, as raylib does for a one-keyframe clip) and its skin matrix (<c>model.boneMatrices</c>: the
    /// inverse bind matrix times the current one). Fills <paramref name="normals"/> with each bone's normal matrix
    /// (transpose of the inverse), which raylib recomputes per vertex. False when the model has no bone matrices.
    /// </summary>
    public static bool PoseBones(in RlModel model, ReadOnlySpan<BonePose> pose, Span<Matrix4x4> normals)
    {
        if (model.BoneMatrices == null || model.CurrentPose == null || model.Skeleton.Bones == null) return false;
        var count = Math.Min(Math.Min(model.Skeleton.BoneCount, pose.Length), normals.Length);
        for (var b = 0; b < count; b++)
        {
            ref readonly var key = ref pose[b];
            ref var current = ref Unsafe.AsRef<BonePose>(&model.CurrentPose[b]);
            current.Translation = Lerp(key.Translation, key.Translation, 0f);
            current.Rotation = Slerp(key.Rotation, key.Rotation, 0f);
            current.Scale = Lerp(key.Scale, key.Scale, 0f);
            var bind = PoseMatrix(Unsafe.AsRef<BonePose>(&model.Skeleton.BindPose[b]));
            var bone = RaylibMath.Multiply(RaylibMath.Invert(bind), PoseMatrix(current));
            model.BoneMatrices[b] = bone;
            normals[b] = Matrix4x4.Transpose(RaylibMath.Invert(bone));
        }
        return true;
    }

    /// <summary>
    /// raylib's per-vertex skinning of one mesh (<c>UpdateModelAnimationVertexBuffers</c>): positions and normals from the
    /// shared bind-pose arrays into the mesh's own <c>animVertices</c>/<c>animNormals</c>, up to four weighted bones per
    /// vertex. Returns whether any vertex had a weight (raylib uploads only then). Bone indices past
    /// <paramref name="boneCount"/> are skipped (raylib would read past its array).
    /// </summary>
    public static bool SkinMesh(in RlMesh mesh, Matrix4x4* bones, ReadOnlySpan<Matrix4x4> normals, int boneCount)
    {
        if (mesh.BoneWeights == null || mesh.BoneIndices == null || mesh.AnimVertices == null || mesh.AnimNormals == null || mesh.Vertices == null)
            return false;
        var values = mesh.VertexCount * 3;
        var updated = false;
        var withNormals = mesh.Normals != null;
        var counter = 0;
        for (var v = 0; v < values; v += 3)
        {
            mesh.AnimVertices[v] = 0;
            mesh.AnimVertices[v + 1] = 0;
            mesh.AnimVertices[v + 2] = 0;
            mesh.AnimNormals[v] = 0;
            mesh.AnimNormals[v + 1] = 0;
            mesh.AnimNormals[v + 2] = 0;
            for (var j = 0; j < 4; j++, counter++)
            {
                var weight = mesh.BoneWeights[counter];
                int index = mesh.BoneIndices[counter];
                if (weight == 0.0f || index >= boneCount) continue;
                var p = Transform(new Vector3(mesh.Vertices[v], mesh.Vertices[v + 1], mesh.Vertices[v + 2]), bones[index]);
                mesh.AnimVertices[v] += p.X * weight;
                mesh.AnimVertices[v + 1] += p.Y * weight;
                mesh.AnimVertices[v + 2] += p.Z * weight;
                updated = true;
                if (!withNormals) continue;
                var n = Transform(new Vector3(mesh.Normals[v], mesh.Normals[v + 1], mesh.Normals[v + 2]), normals[index]);
                mesh.AnimNormals[v] += n.X * weight;
                mesh.AnimNormals[v + 1] += n.Y * weight;
                mesh.AnimNormals[v + 2] += n.Z * weight;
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

/// <summary>
/// The device self-test's check that <see cref="CpuSkinning"/> skins exactly as raylib's <c>UpdateModelAnimation</c>
/// (GL only, transitional): skins a cube on three bones with awkward weights and poses both ways and compares the bone
/// matrices, positions and normals bit for bit.
/// </summary>
internal static unsafe class CpuSkinningSelfTest
{
    private const int Bones = 3;

    /// <summary>Null when everything matches, else the first difference.</summary>
    public static string? Run(Backend.Raylib.GlDevice gl)
    {
        gl.EnterRaylib(); // raylib's skinning uploads its VBOs itself
        var mesh = Raylib_cs.Raylib.GenMeshCube(1.3f, 0.7f, 2.1f);
        var n = mesh.VertexCount;
        mesh.BoneIndices = (byte*)Raylib_cs.Raylib.MemAlloc((uint)(n * 4));
        mesh.BoneWeights = (float*)Raylib_cs.Raylib.MemAlloc((uint)(n * 4 * sizeof(float)));
        mesh.AnimVertices = (float*)Raylib_cs.Raylib.MemAlloc((uint)(n * 3 * sizeof(float)));
        mesh.AnimNormals = (float*)Raylib_cs.Raylib.MemAlloc((uint)(n * 3 * sizeof(float)));
        var oursVertices = new float[n * 3];
        var oursNormals = new float[n * 3];
        var model = default(RlModel);
        var anim = default(Raylib_cs.ModelAnimation);
        try
        {
            for (var v = 0; v < n; v++)
            {
                var w0 = 0.15f + 0.6f * (v % 5) / 4f;
                var w1 = (1f - w0) * 0.37f;
                mesh.BoneIndices[v * 4] = (byte)(v % Bones);
                mesh.BoneIndices[v * 4 + 1] = (byte)((v + 1) % Bones);
                mesh.BoneIndices[v * 4 + 2] = (byte)((v + 2) % Bones);
                mesh.BoneIndices[v * 4 + 3] = 0;
                mesh.BoneWeights[v * 4] = w0;
                mesh.BoneWeights[v * 4 + 1] = w1;
                mesh.BoneWeights[v * 4 + 2] = 1f - w0 - w1;
                mesh.BoneWeights[v * 4 + 3] = 0f; // skipped, as raylib skips it
            }
            model.MeshCount = 1;
            model.Meshes = (RlMesh*)Raylib_cs.Raylib.MemAlloc((uint)sizeof(RlMesh));
            model.Meshes[0] = mesh;
            model.Skeleton.BoneCount = Bones;
            model.Skeleton.Bones = (Raylib_cs.BoneInfo*)Raylib_cs.Raylib.MemAlloc((uint)(sizeof(Raylib_cs.BoneInfo) * Bones));
            model.Skeleton.BindPose = (Raylib_cs.Transform*)Raylib_cs.Raylib.MemAlloc((uint)(sizeof(Raylib_cs.Transform) * Bones));
            model.CurrentPose = (Raylib_cs.Transform*)Raylib_cs.Raylib.MemAlloc((uint)(sizeof(Raylib_cs.Transform) * Bones));
            model.BoneMatrices = (Matrix4x4*)Raylib_cs.Raylib.MemAlloc((uint)(sizeof(Matrix4x4) * Bones));
            var pose = new BonePose[Bones];
            for (var b = 0; b < Bones; b++)
            {
                model.Skeleton.Bones[b].Parent = b - 1;
                var bind = new BonePose(new Vector3(0.1f * b, 0.37f * b - 0.2f, -0.05f * b),
                    Quaternion.Normalize(new Quaternion(0.1f * b, 0.3f, -0.2f * b, 0.9f)), new Vector3(1f, 1f + 0.1f * b, 1f));
                Unsafe.AsRef<BonePose>(&model.Skeleton.BindPose[b]) = bind;
                pose[b] = new BonePose(bind.Translation + new Vector3(0.31f, -0.17f * b, 0.07f),
                    Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.4f * b + 0.13f, -0.29f, 0.11f * b) * bind.Rotation),
                    new Vector3(1.05f, 0.97f, 1f + 0.02f * b));
            }
            Unsafe.AsRef(in anim.BoneCount) = Bones; // readonly in the bindings
            Unsafe.AsRef(in anim.KeyFrameCount) = 1;
            anim.KeyframePoses = (Raylib_cs.Transform**)Raylib_cs.Raylib.MemAlloc((uint)sizeof(Raylib_cs.Transform*));
            anim.KeyframePoses[0] = (Raylib_cs.Transform*)Raylib_cs.Raylib.MemAlloc((uint)(sizeof(Raylib_cs.Transform) * Bones));
            pose.AsSpan().CopyTo(new Span<BonePose>(anim.KeyframePoses[0], Bones));

            Raylib_cs.Raylib.UpdateModelAnimation(model, anim, 0f);
            var raylibBones = new Matrix4x4[Bones];
            for (var b = 0; b < Bones; b++) raylibBones[b] = model.BoneMatrices[b];

            // Ours, into separate arrays.
            var normals = new Matrix4x4[Bones];
            if (!CpuSkinning.PoseBones(model, pose, normals)) return "PoseBones refused the model";
            for (var b = 0; b < Bones; b++)
                if (Differs(new ReadOnlySpan<float>(&model.BoneMatrices[b], 16), MemoryMarshalFloats(ref raylibBones[b])) is { } i)
                    return $"bone {b} matrix [{i}] differs from raylib's";
            var copy = mesh;
            fixed (float* v = oursVertices)
            fixed (float* nn = oursNormals)
            {
                copy.AnimVertices = v;
                copy.AnimNormals = nn;
                if (!CpuSkinning.SkinMesh(copy, model.BoneMatrices, normals, Bones)) return "SkinMesh found no weights";
            }
            if (Differs(new ReadOnlySpan<float>(mesh.AnimVertices, n * 3), oursVertices) is { } p) return $"position value {p} differs from raylib's";
            if (Differs(new ReadOnlySpan<float>(mesh.AnimNormals, n * 3), oursNormals) is { } q) return $"normal value {q} differs from raylib's";
            return null;
        }
        finally
        {
            Raylib_cs.Raylib.UnloadMesh(mesh); // its VBOs and every array, bone and anim ones included
            Raylib_cs.Raylib.MemFree(model.Meshes);
            Raylib_cs.Raylib.MemFree(model.Skeleton.Bones);
            Raylib_cs.Raylib.MemFree(model.Skeleton.BindPose);
            Raylib_cs.Raylib.MemFree(model.CurrentPose);
            Raylib_cs.Raylib.MemFree(model.BoneMatrices);
            if (anim.KeyframePoses != null)
            {
                Raylib_cs.Raylib.MemFree(anim.KeyframePoses[0]);
                Raylib_cs.Raylib.MemFree(anim.KeyframePoses);
            }
        }
    }

    private static ReadOnlySpan<float> MemoryMarshalFloats(ref Matrix4x4 m) =>
        System.Runtime.InteropServices.MemoryMarshal.Cast<Matrix4x4, float>(new Span<Matrix4x4>(ref m));

    private static int? Differs(ReadOnlySpan<float> raylib, ReadOnlySpan<float> ours)
    {
        for (var i = 0; i < raylib.Length; i++)
            if (BitConverter.SingleToInt32Bits(raylib[i]) != BitConverter.SingleToInt32Bits(ours[i])) return i;
        return null;
    }
}

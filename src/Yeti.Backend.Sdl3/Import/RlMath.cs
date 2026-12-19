using System.Numerics;

namespace Yeti.Backend.Sdl3;

/// <summary>
/// The raymath functions raylib 6.0's glTF loader uses, operation for operation, so the SDL3 importer produces raylib's
/// floats (D-074). A matrix is 16 floats indexed by raymath's names (<c>m0</c>..<c>m15</c>, column-major, as cgltf writes
/// them). raymath is Copyright (c) 2015-2026 Ramon Santamaria (@raysan5), zlib/libpng licence.
/// </summary>
internal static class RlMath
{
    private const float Epsilon = 0.000001f;

    /// <summary><c>Vector3Transform</c>.</summary>
    public static Vector3 Transform(Vector3 v, ReadOnlySpan<float> m) => new(
        m[0] * v.X + m[4] * v.Y + m[8] * v.Z + m[12],
        m[1] * v.X + m[5] * v.Y + m[9] * v.Z + m[13],
        m[2] * v.X + m[6] * v.Y + m[10] * v.Z + m[14]);

    /// <summary><c>MatrixTranspose(MatrixInvert(m))</c>: the matrix normals are transformed with.</summary>
    public static float[] InverseTranspose(ReadOnlySpan<float> mat)
    {
        float a00 = mat[0], a01 = mat[1], a02 = mat[2], a03 = mat[3];
        float a10 = mat[4], a11 = mat[5], a12 = mat[6], a13 = mat[7];
        float a20 = mat[8], a21 = mat[9], a22 = mat[10], a23 = mat[11];
        float a30 = mat[12], a31 = mat[13], a32 = mat[14], a33 = mat[15];
        var b00 = a00 * a11 - a01 * a10;
        var b01 = a00 * a12 - a02 * a10;
        var b02 = a00 * a13 - a03 * a10;
        var b03 = a01 * a12 - a02 * a11;
        var b04 = a01 * a13 - a03 * a11;
        var b05 = a02 * a13 - a03 * a12;
        var b06 = a20 * a31 - a21 * a30;
        var b07 = a20 * a32 - a22 * a30;
        var b08 = a20 * a33 - a23 * a30;
        var b09 = a21 * a32 - a22 * a31;
        var b10 = a21 * a33 - a23 * a31;
        var b11 = a22 * a33 - a23 * a32;
        var invDet = 1.0f / (b00 * b11 - b01 * b10 + b02 * b09 + b03 * b08 - b04 * b07 + b05 * b06);
        var inv = new float[16];
        inv[0] = (a11 * b11 - a12 * b10 + a13 * b09) * invDet;
        inv[1] = (-a01 * b11 + a02 * b10 - a03 * b09) * invDet;
        inv[2] = (a31 * b05 - a32 * b04 + a33 * b03) * invDet;
        inv[3] = (-a21 * b05 + a22 * b04 - a23 * b03) * invDet;
        inv[4] = (-a10 * b11 + a12 * b08 - a13 * b07) * invDet;
        inv[5] = (a00 * b11 - a02 * b08 + a03 * b07) * invDet;
        inv[6] = (-a30 * b05 + a32 * b02 - a33 * b01) * invDet;
        inv[7] = (a20 * b05 - a22 * b02 + a23 * b01) * invDet;
        inv[8] = (a10 * b10 - a11 * b08 + a13 * b06) * invDet;
        inv[9] = (-a00 * b10 + a01 * b08 - a03 * b06) * invDet;
        inv[10] = (a30 * b04 - a31 * b02 + a33 * b00) * invDet;
        inv[11] = (-a20 * b04 + a21 * b02 - a23 * b00) * invDet;
        inv[12] = (-a10 * b09 + a11 * b07 - a12 * b06) * invDet;
        inv[13] = (a00 * b09 - a01 * b07 + a02 * b06) * invDet;
        inv[14] = (-a30 * b03 + a31 * b01 - a32 * b00) * invDet;
        inv[15] = (a20 * b03 - a21 * b01 + a22 * b00) * invDet;
        var t = new float[16];
        for (var r = 0; r < 4; r++)
            for (var c = 0; c < 4; c++) t[r * 4 + c] = inv[c * 4 + r];
        return t;
    }

    /// <summary><c>Vector3Normalize</c>.</summary>
    public static Vector3 Normalize(Vector3 v)
    {
        var length = MathF.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
        if (length == 0.0f) return v;
        var il = 1.0f / length;
        return new Vector3(v.X * il, v.Y * il, v.Z * il);
    }

    /// <summary><c>MatrixDecompose</c>: translation, rotation and scale, shear dropped.</summary>
    public static PoseData Decompose(ReadOnlySpan<float> m)
    {
        const float eps = 1e-9f;
        var pose = new PoseData { Translation = new Vector3(m[12], m[13], m[14]) };
        Span<Vector3> col = [new(m[0], m[4], m[8]), new(m[1], m[5], m[9]), new(m[2], m[6], m[10])];
        var stabilizer = eps;
        for (var i = 0; i < 3; i++)
        {
            stabilizer = MathF.Max(stabilizer, MathF.Abs(col[i].X));
            stabilizer = MathF.Max(stabilizer, MathF.Abs(col[i].Y));
            stabilizer = MathF.Max(stabilizer, MathF.Abs(col[i].Z));
        }
        col[0] = Scale(col[0], 1.0f / stabilizer);
        col[1] = Scale(col[1], 1.0f / stabilizer);
        col[2] = Scale(col[2], 1.0f / stabilizer);
        Vector3 scl;
        scl.X = Length(col[0]);
        if (scl.X > eps) col[0] = Scale(col[0], 1.0f / scl.X);
        var shear0 = Dot(col[0], col[1]);
        col[1] = Sub(col[1], Scale(col[0], shear0));
        scl.Y = Length(col[1]);
        if (scl.Y > eps) col[1] = Scale(col[1], 1.0f / scl.Y);
        var shear1 = Dot(col[0], col[2]);
        col[2] = Sub(col[2], Scale(col[0], shear1));
        var shear2 = Dot(col[1], col[2]);
        col[2] = Sub(col[2], Scale(col[1], shear2));
        scl.Z = Length(col[2]);
        if (scl.Z > eps) col[2] = Scale(col[2], 1.0f / scl.Z);
        if (Dot(col[0], Cross(col[1], col[2])) < 0)
        {
            scl = -scl;
            col[0] = -col[0];
            col[1] = -col[1];
            col[2] = -col[2];
        }
        pose.Scale = Scale(scl, stabilizer);
        // QuaternionFromMatrix of { col0, col1, col2 } as rows m0 m4 m8 / m1 m5 m9 / m2 m6 m10 (raylib's initializer order).
        pose.Rotation = FromMatrix(col[0].X, col[1].X, col[2].X, col[0].Y, col[1].Y, col[2].Y, col[0].Z, col[1].Z, col[2].Z);
        return pose;
    }

    /// <summary><c>QuaternionFromMatrix</c> from m0, m1, m2, m4, m5, m6, m8, m9, m10.</summary>
    private static Quaternion FromMatrix(float m0, float m1, float m2, float m4, float m5, float m6, float m8, float m9, float m10)
    {
        var fourW = m0 + m5 + m10;
        var fourX = m0 - m5 - m10;
        var fourY = m5 - m0 - m10;
        var fourZ = m10 - m0 - m5;
        var biggestIndex = 0;
        var biggest = fourW;
        if (fourX > biggest)
        {
            biggest = fourX;
            biggestIndex = 1;
        }
        if (fourY > biggest)
        {
            biggest = fourY;
            biggestIndex = 2;
        }
        if (fourZ > biggest)
        {
            biggest = fourZ;
            biggestIndex = 3;
        }
        var biggestVal = MathF.Sqrt(biggest + 1.0f) * 0.5f;
        var mult = 0.25f / biggestVal;
        return biggestIndex switch
        {
            0 => new Quaternion((m6 - m9) * mult, (m8 - m2) * mult, (m1 - m4) * mult, biggestVal),
            1 => new Quaternion(biggestVal, (m1 + m4) * mult, (m8 + m2) * mult, (m6 - m9) * mult),
            2 => new Quaternion((m1 + m4) * mult, biggestVal, (m6 + m9) * mult, (m8 - m2) * mult),
            _ => new Quaternion((m8 + m2) * mult, (m6 + m9) * mult, biggestVal, (m1 - m4) * mult),
        };
    }

    /// <summary><c>QuaternionMultiply</c>.</summary>
    public static Quaternion Multiply(Quaternion q1, Quaternion q2)
    {
        float qax = q1.X, qay = q1.Y, qaz = q1.Z, qaw = q1.W;
        float qbx = q2.X, qby = q2.Y, qbz = q2.Z, qbw = q2.W;
        return new Quaternion(
            qax * qbw + qaw * qbx + qay * qbz - qaz * qby,
            qay * qbw + qaw * qby + qaz * qbx - qax * qbz,
            qaz * qbw + qaw * qbz + qax * qby - qay * qbx,
            qaw * qbw - qax * qbx - qay * qby - qaz * qbz);
    }

    /// <summary><c>Vector3RotateByQuaternion</c>.</summary>
    public static Vector3 Rotate(Vector3 v, Quaternion q) => new(
        v.X * (q.X * q.X + q.W * q.W - q.Y * q.Y - q.Z * q.Z) + v.Y * (2 * q.X * q.Y - 2 * q.W * q.Z) + v.Z * (2 * q.X * q.Z + 2 * q.W * q.Y),
        v.X * (2 * q.W * q.Z + 2 * q.X * q.Y) + v.Y * (q.W * q.W - q.X * q.X + q.Y * q.Y - q.Z * q.Z) + v.Z * (-2 * q.W * q.X + 2 * q.Y * q.Z),
        v.X * (-2 * q.W * q.Y + 2 * q.X * q.Z) + v.Y * (2 * q.W * q.X + 2 * q.Y * q.Z) + v.Z * (q.W * q.W - q.X * q.X - q.Y * q.Y + q.Z * q.Z));

    /// <summary><c>Vector3Multiply</c>.</summary>
    public static Vector3 Mul(Vector3 a, Vector3 b) => new(a.X * b.X, a.Y * b.Y, a.Z * b.Z);

    /// <summary><c>Vector3Add</c>.</summary>
    public static Vector3 Add(Vector3 a, Vector3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    /// <summary><c>Vector3Lerp</c>.</summary>
    public static Vector3 Lerp(Vector3 v1, Vector3 v2, float amount) =>
        new(v1.X + amount * (v2.X - v1.X), v1.Y + amount * (v2.Y - v1.Y), v1.Z + amount * (v2.Z - v1.Z));

    /// <summary><c>Vector3CubicHermite</c>.</summary>
    public static Vector3 CubicHermite(Vector3 v1, Vector3 tangent1, Vector3 v2, Vector3 tangent2, float amount)
    {
        var p2 = amount * amount;
        var p3 = amount * amount * amount;
        return new Vector3(
            (2 * p3 - 3 * p2 + 1) * v1.X + (p3 - 2 * p2 + amount) * tangent1.X + (-2 * p3 + 3 * p2) * v2.X + (p3 - p2) * tangent2.X,
            (2 * p3 - 3 * p2 + 1) * v1.Y + (p3 - 2 * p2 + amount) * tangent1.Y + (-2 * p3 + 3 * p2) * v2.Y + (p3 - p2) * tangent2.Y,
            (2 * p3 - 3 * p2 + 1) * v1.Z + (p3 - 2 * p2 + amount) * tangent1.Z + (-2 * p3 + 3 * p2) * v2.Z + (p3 - p2) * tangent2.Z);
    }

    /// <summary><c>QuaternionSlerp</c> (with its nlerp above 0.95).</summary>
    public static Quaternion Slerp(Quaternion q1, Quaternion q2, float amount)
    {
        var cosHalfTheta = q1.X * q2.X + q1.Y * q2.Y + q1.Z * q2.Z + q1.W * q2.W;
        if (cosHalfTheta < 0)
        {
            q2 = new Quaternion(-q2.X, -q2.Y, -q2.Z, -q2.W);
            cosHalfTheta = -cosHalfTheta;
        }
        if (MathF.Abs(cosHalfTheta) >= 1.0f) return q1;
        if (cosHalfTheta > 0.95f)
            return Normalize(new Quaternion(q1.X + amount * (q2.X - q1.X), q1.Y + amount * (q2.Y - q1.Y), q1.Z + amount * (q2.Z - q1.Z), q1.W + amount * (q2.W - q1.W)));
        var halfTheta = MathF.Acos(cosHalfTheta);
        var sinHalfTheta = MathF.Sqrt(1.0f - cosHalfTheta * cosHalfTheta);
        if (MathF.Abs(sinHalfTheta) < Epsilon)
            return new Quaternion(q1.X * 0.5f + q2.X * 0.5f, q1.Y * 0.5f + q2.Y * 0.5f, q1.Z * 0.5f + q2.Z * 0.5f, q1.W * 0.5f + q2.W * 0.5f);
        var ratioA = MathF.Sin((1 - amount) * halfTheta) / sinHalfTheta;
        var ratioB = MathF.Sin(amount * halfTheta) / sinHalfTheta;
        return new Quaternion(q1.X * ratioA + q2.X * ratioB, q1.Y * ratioA + q2.Y * ratioB, q1.Z * ratioA + q2.Z * ratioB, q1.W * ratioA + q2.W * ratioB);
    }

    /// <summary><c>QuaternionNormalize</c>.</summary>
    public static Quaternion Normalize(Quaternion q)
    {
        var length = MathF.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W);
        if (length == 0.0f) length = 1.0f;
        var il = 1.0f / length;
        return new Quaternion(q.X * il, q.Y * il, q.Z * il, q.W * il);
    }

    /// <summary><c>QuaternionCubicHermiteSpline</c>.</summary>
    public static Quaternion CubicHermiteSpline(Quaternion q1, Quaternion outTangent1, Quaternion q2, Quaternion inTangent2, float t)
    {
        var t2 = t * t;
        var t3 = t2 * t;
        var h00 = 2 * t3 - 3 * t2 + 1;
        var h10 = t3 - 2 * t2 + t;
        var h01 = -2 * t3 + 3 * t2;
        var h11 = t3 - t2;
        var p0 = ScaleQ(q1, h00);
        var m0 = ScaleQ(outTangent1, h10);
        var p1 = ScaleQ(q2, h01);
        var m1 = ScaleQ(inTangent2, h11);
        var r = AddQ(AddQ(AddQ(p0, m0), p1), m1);
        return Normalize(r);
    }

    /// <summary><c>FloatEquals</c>.</summary>
    public static bool FloatEquals(float x, float y) => MathF.Abs(x - y) <= Epsilon * MathF.Max(1.0f, MathF.Max(MathF.Abs(x), MathF.Abs(y)));

    /// <summary>raymath's <c>EPSILON</c>.</summary>
    public static float Eps => Epsilon;

    /// <summary><c>QuaternionScale</c> (also <c>Vector4Scale</c>).</summary>
    public static Quaternion ScaleQ(Quaternion q, float mul) => new(q.X * mul, q.Y * mul, q.Z * mul, q.W * mul);

    private static Quaternion AddQ(Quaternion a, Quaternion b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z, a.W + b.W);

    private static Vector3 Scale(Vector3 v, float s) => new(v.X * s, v.Y * s, v.Z * s);

    private static Vector3 Sub(Vector3 a, Vector3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    private static float Length(Vector3 v) => MathF.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);

    private static float Dot(Vector3 a, Vector3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    private static Vector3 Cross(Vector3 a, Vector3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

    /// <summary>raylib's <c>GetModelBoundingBox</c> with an identity model transform: the meshes' <c>GetMeshBoundingBox</c> merged.</summary>
    public static (Vector3 Min, Vector3 Max) ModelBounds(MeshData[] meshes)
    {
        Vector3 min = default, max = default;
        for (var i = 0; i < meshes.Length; i++)
        {
            var (mn, mx) = MeshBounds(meshes[i]);
            if (i == 0)
            {
                min = mn;
                max = mx;
                continue;
            }
            min = new Vector3(min.X < mn.X ? min.X : mn.X, min.Y < mn.Y ? min.Y : mn.Y, min.Z < mn.Z ? min.Z : mn.Z);
            max = new Vector3(max.X > mx.X ? max.X : mx.X, max.Y > mx.Y ? max.Y : mx.Y, max.Z > mx.Z ? max.Z : mx.Z);
        }
        ReadOnlySpan<float> identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        return (Transform(min, identity), Transform(max, identity));
    }

    private static (Vector3 Min, Vector3 Max) MeshBounds(MeshData mesh)
    {
        var v = mesh.Vertices;
        if (v == null || v.Length < 3) return default;
        var min = new Vector3(v[0], v[1], v[2]);
        var max = min;
        for (var i = 1; i < mesh.VertexCount; i++)
        {
            float x = v[i * 3], y = v[i * 3 + 1], z = v[i * 3 + 2];
            min = new Vector3(MathF.Min(min.X, x), MathF.Min(min.Y, y), MathF.Min(min.Z, z)); // fminf
            max = new Vector3(MathF.Max(max.X, x), MathF.Max(max.Y, y), MathF.Max(max.Z, z));
        }
        return (min, max);
    }
}

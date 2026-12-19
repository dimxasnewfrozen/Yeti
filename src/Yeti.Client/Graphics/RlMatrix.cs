// Matrix math ported line for line from raylib 6.0 (rlgl.h and raymath.h), so that the 2D batch produces the same
// floats as raylib's immediate mode (D-073, M19 S6). Altered from the original: translated to C#.
//
// Copyright (c) 2014-2026 Ramon Santamaria (@raysan5). zlib/libpng license:
//   This software is provided "as-is", without any express or implied warranty. In no event will the authors be held
//   liable for any damages arising from the use of this software.
//   Permission is granted to anyone to use this software for any purpose, including commercial applications, and to
//   alter it and redistribute it freely, subject to the following restrictions:
//     1. The origin of this software must not be misrepresented; you must not claim that you wrote the original
//        software. If you use this software in a product, an acknowledgment in the product documentation would be
//        appreciated but is not required.
//     2. Altered source versions must be plainly marked as such, and must not be misrepresented as being the original
//        software.
//     3. This notice may not be removed or altered from any source distribution.

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Yeti.Graphics;

/// <summary>
/// raylib's <c>Matrix</c>, field for field and in its memory order (m0, m4, m8, m12, m1, ...): the same memory as a
/// <see cref="Matrix4x4"/> handed to raylib through Raylib-cs (M11 = m0, M12 = m4, ...). The batch keeps its matrices
/// in this form so every product is computed in raylib's order of operations.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct RlMatrix
{
#pragma warning disable IDE1006 // raylib's field names, kept so the ported code reads like the original
    public float m0, m4, m8, m12;
    public float m1, m5, m9, m13;
    public float m2, m6, m10, m14;
    public float m3, m7, m11, m15;
#pragma warning restore IDE1006

    /// <summary>The identity (rlMatrixIdentity / MatrixIdentity).</summary>
    public static RlMatrix Identity => new() { m0 = 1f, m5 = 1f, m10 = 1f, m15 = 1f };

    /// <summary>
    /// The matrix as a <see cref="Matrix4x4"/> with raylib's memory (what Raylib-cs passes), so that
    /// <see cref="Backend.UniformWriter"/>'s mat4 write lays it out as raylib's <c>rlMatrixToFloat</c>: m0, m1, m2, ...
    /// </summary>
    public readonly Matrix4x4 ToNumerics() => Unsafe.As<RlMatrix, Matrix4x4>(ref Unsafe.AsRef(in this));

    /// <summary>The raylib matrix a <see cref="Matrix4x4"/> handed to raylib through Raylib-cs stands for.</summary>
    public static RlMatrix FromNumerics(in Matrix4x4 m) => Unsafe.As<Matrix4x4, RlMatrix>(ref Unsafe.AsRef(in m));

    /// <summary>
    /// The matrix <c>rlMultMatrixf</c> builds from a float array (<c>mat.mN = matf[N]</c>), for a
    /// <see cref="Matrix4x4"/> whose memory is that array (what Yeti passes to <c>rlMultMatrixf</c>).
    /// </summary>
    public static RlMatrix FromFloats(in Matrix4x4 m) => new()
    {
        m0 = m.M11, m1 = m.M12, m2 = m.M13, m3 = m.M14,
        m4 = m.M21, m5 = m.M22, m6 = m.M23, m7 = m.M24,
        m8 = m.M31, m9 = m.M32, m10 = m.M33, m11 = m.M34,
        m12 = m.M41, m13 = m.M42, m14 = m.M43, m15 = m.M44,
    };
}

/// <summary>raylib's matrix functions (rlgl's and raymath's), with the same operations in the same order.</summary>
internal static class RlMath
{
    /// <summary>raylib's <c>DEG2RAD</c>: <c>PI/180.0f</c> in float.</summary>
    public const float Deg2Rad = MathF.PI / 180f;

    /// <summary>rlMatrixMultiply / MatrixMultiply (the SSE variant adds in the same order).</summary>
    public static RlMatrix Multiply(in RlMatrix left, in RlMatrix right)
    {
        RlMatrix result;
        result.m0 = left.m0 * right.m0 + left.m1 * right.m4 + left.m2 * right.m8 + left.m3 * right.m12;
        result.m1 = left.m0 * right.m1 + left.m1 * right.m5 + left.m2 * right.m9 + left.m3 * right.m13;
        result.m2 = left.m0 * right.m2 + left.m1 * right.m6 + left.m2 * right.m10 + left.m3 * right.m14;
        result.m3 = left.m0 * right.m3 + left.m1 * right.m7 + left.m2 * right.m11 + left.m3 * right.m15;
        result.m4 = left.m4 * right.m0 + left.m5 * right.m4 + left.m6 * right.m8 + left.m7 * right.m12;
        result.m5 = left.m4 * right.m1 + left.m5 * right.m5 + left.m6 * right.m9 + left.m7 * right.m13;
        result.m6 = left.m4 * right.m2 + left.m5 * right.m6 + left.m6 * right.m10 + left.m7 * right.m14;
        result.m7 = left.m4 * right.m3 + left.m5 * right.m7 + left.m6 * right.m11 + left.m7 * right.m15;
        result.m8 = left.m8 * right.m0 + left.m9 * right.m4 + left.m10 * right.m8 + left.m11 * right.m12;
        result.m9 = left.m8 * right.m1 + left.m9 * right.m5 + left.m10 * right.m9 + left.m11 * right.m13;
        result.m10 = left.m8 * right.m2 + left.m9 * right.m6 + left.m10 * right.m10 + left.m11 * right.m14;
        result.m11 = left.m8 * right.m3 + left.m9 * right.m7 + left.m10 * right.m11 + left.m11 * right.m15;
        result.m12 = left.m12 * right.m0 + left.m13 * right.m4 + left.m14 * right.m8 + left.m15 * right.m12;
        result.m13 = left.m12 * right.m1 + left.m13 * right.m5 + left.m14 * right.m9 + left.m15 * right.m13;
        result.m14 = left.m12 * right.m2 + left.m13 * right.m6 + left.m14 * right.m10 + left.m15 * right.m14;
        result.m15 = left.m12 * right.m3 + left.m13 * right.m7 + left.m14 * right.m11 + left.m15 * right.m15;
        return result;
    }

    /// <summary>rlMatrixTranspose.</summary>
    public static RlMatrix Transpose(in RlMatrix mat)
    {
        RlMatrix result;
        result.m0 = mat.m0;
        result.m1 = mat.m4;
        result.m2 = mat.m8;
        result.m3 = mat.m12;
        result.m4 = mat.m1;
        result.m5 = mat.m5;
        result.m6 = mat.m9;
        result.m7 = mat.m13;
        result.m8 = mat.m2;
        result.m9 = mat.m6;
        result.m10 = mat.m10;
        result.m11 = mat.m14;
        result.m12 = mat.m3;
        result.m13 = mat.m7;
        result.m14 = mat.m11;
        result.m15 = mat.m15;
        return result;
    }

    /// <summary>rlMatrixInvert.</summary>
    public static RlMatrix Invert(in RlMatrix mat)
    {
        float a00 = mat.m0, a01 = mat.m1, a02 = mat.m2, a03 = mat.m3;
        float a10 = mat.m4, a11 = mat.m5, a12 = mat.m6, a13 = mat.m7;
        float a20 = mat.m8, a21 = mat.m9, a22 = mat.m10, a23 = mat.m11;
        float a30 = mat.m12, a31 = mat.m13, a32 = mat.m14, a33 = mat.m15;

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

        RlMatrix result;
        result.m0 = (a11 * b11 - a12 * b10 + a13 * b09) * invDet;
        result.m1 = (-a01 * b11 + a02 * b10 - a03 * b09) * invDet;
        result.m2 = (a31 * b05 - a32 * b04 + a33 * b03) * invDet;
        result.m3 = (-a21 * b05 + a22 * b04 - a23 * b03) * invDet;
        result.m4 = (-a10 * b11 + a12 * b08 - a13 * b07) * invDet;
        result.m5 = (a00 * b11 - a02 * b08 + a03 * b07) * invDet;
        result.m6 = (-a30 * b05 + a32 * b02 - a33 * b01) * invDet;
        result.m7 = (a20 * b05 - a22 * b02 + a23 * b01) * invDet;
        result.m8 = (a10 * b10 - a11 * b08 + a13 * b06) * invDet;
        result.m9 = (-a00 * b10 + a01 * b08 - a03 * b06) * invDet;
        result.m10 = (a30 * b04 - a31 * b02 + a33 * b00) * invDet;
        result.m11 = (-a20 * b04 + a21 * b02 - a23 * b00) * invDet;
        result.m12 = (-a10 * b09 + a11 * b07 - a12 * b06) * invDet;
        result.m13 = (a00 * b09 - a01 * b07 + a02 * b06) * invDet;
        result.m14 = (-a30 * b03 + a31 * b01 - a32 * b00) * invDet;
        result.m15 = (a20 * b03 - a21 * b01 + a22 * b00) * invDet;
        return result;
    }

    /// <summary>
    /// The matrix rlOrtho multiplies onto the current one (raylib computes the differences in double and stores them as
    /// float).
    /// </summary>
    public static RlMatrix Ortho(double left, double right, double bottom, double top, double znear, double zfar)
    {
        var rl = (float)(right - left);
        var tb = (float)(top - bottom);
        var fn = (float)(zfar - znear);
        var mat = default(RlMatrix);
        mat.m0 = 2.0f / rl;
        mat.m5 = 2.0f / tb;
        mat.m10 = -2.0f / fn;
        mat.m12 = -((float)left + (float)right) / rl;
        mat.m13 = -((float)top + (float)bottom) / tb;
        mat.m14 = -((float)zfar + (float)znear) / fn;
        mat.m15 = 1.0f;
        return mat;
    }

    /// <summary>raymath's MatrixTranslate (also the matrix rlTranslatef builds).</summary>
    public static RlMatrix Translate(float x, float y, float z)
    {
        var m = RlMatrix.Identity;
        m.m12 = x;
        m.m13 = y;
        m.m14 = z;
        return m;
    }

    /// <summary>raymath's MatrixScale.</summary>
    public static RlMatrix Scale(float x, float y, float z) => new() { m0 = x, m5 = y, m10 = z, m15 = 1.0f };

    /// <summary>raymath's MatrixRotate (angle in radians).</summary>
    public static RlMatrix Rotate(Vector3 axis, float angle)
    {
        float x = axis.X, y = axis.Y, z = axis.Z;
        var lengthSquared = x * x + y * y + z * z;
        if (lengthSquared != 1.0f && lengthSquared != 0.0f)
        {
            var ilength = 1.0f / MathF.Sqrt(lengthSquared);
            x *= ilength;
            y *= ilength;
            z *= ilength;
        }
        var sinres = MathF.Sin(angle);
        var cosres = MathF.Cos(angle);
        var t = 1.0f - cosres;
        return RotationMatrix(x, y, z, sinres, cosres, t);
    }

    /// <summary>The matrix rlRotatef builds (angle in degrees).</summary>
    public static RlMatrix RotateDegrees(float angle, float x, float y, float z)
    {
        var lengthSquared = x * x + y * y + z * z;
        if (lengthSquared != 1.0f && lengthSquared != 0.0f)
        {
            var inverseLength = 1.0f / MathF.Sqrt(lengthSquared);
            x *= inverseLength;
            y *= inverseLength;
            z *= inverseLength;
        }
        var sinres = MathF.Sin(Deg2Rad * angle);
        var cosres = MathF.Cos(Deg2Rad * angle);
        var t = 1.0f - cosres;
        return RotationMatrix(x, y, z, sinres, cosres, t);
    }

    private static RlMatrix RotationMatrix(float x, float y, float z, float sinres, float cosres, float t)
    {
        RlMatrix m;
        m.m0 = x * x * t + cosres;
        m.m1 = y * x * t + z * sinres;
        m.m2 = z * x * t - y * sinres;
        m.m3 = 0.0f;
        m.m4 = x * y * t - z * sinres;
        m.m5 = y * y * t + cosres;
        m.m6 = z * y * t + x * sinres;
        m.m7 = 0.0f;
        m.m8 = x * z * t + y * sinres;
        m.m9 = y * z * t - x * sinres;
        m.m10 = z * z * t + cosres;
        m.m11 = 0.0f;
        m.m12 = 0.0f;
        m.m13 = 0.0f;
        m.m14 = 0.0f;
        m.m15 = 1.0f;
        return m;
    }

    /// <summary>
    /// raylib's GetCameraMatrix2D: translate by -target, scale and rotate, translate by offset.
    /// <paramref name="rotationDegrees"/> is <c>Camera2D.rotation</c>.
    /// </summary>
    public static RlMatrix CameraMatrix2D(Vector2 offset, Vector2 target, float rotationDegrees, float zoom)
    {
        var matOrigin = Translate(-target.X, -target.Y, 0.0f);
        var matRotation = Rotate(new Vector3(0.0f, 0.0f, 1.0f), rotationDegrees * Deg2Rad);
        var matScale = Scale(zoom, zoom, 1.0f);
        var matTranslation = Translate(offset.X, offset.Y, 0.0f);
        return Multiply(Multiply(matOrigin, Multiply(matScale, matRotation)), matTranslation);
    }
}

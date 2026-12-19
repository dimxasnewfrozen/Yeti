using System.Numerics;
using Yeti.Graphics;
using Raymath = Raylib_cs.Raymath;

namespace Yeti.Backend.Raylib.Tests;

/// <summary>The client's GL-clip-space matrices against raymath's (moved from Yeti.Client.Tests in M19 S11).</summary>
public class GlMatrixParityTests
{
    [Fact]
    public void Gl_matrices_match_raylib_memory_layout()
    {
        // rlgl reads System.Numerics' row-vector memory as its column-major matrix: our matrix must be the transpose of
        // raymath's (which Raylib-cs returns in math order).
        var ours = CameraView.GlPerspective(1.1f, 16f / 9f, 0.1f, 500f);
        var theirs = Raymath.MatrixPerspective(1.1, 16.0 / 9.0, 0.1, 500.0);
        AssertMatrix(Matrix4x4.Transpose(theirs), ours);

        var ortho = CameraView.GlOrthographic(4f, 3f, 0.1f, 50f);
        AssertMatrix(Matrix4x4.Transpose(Raymath.MatrixOrtho(-4, 4, -3, 3, 0.1, 50)), ortho);
    }

    private static void AssertMatrix(Matrix4x4 expected, Matrix4x4 actual)
    {
        for (var r = 0; r < 4; r++)
            for (var c = 0; c < 4; c++)
                Assert.Equal(expected[r, c], actual[r, c], 1e-4f);
    }
}

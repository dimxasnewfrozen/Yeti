using System.Numerics;
using Yeti.Transforms;

namespace Yeti.Tests.Transforms;

public class TransformMathTests
{
    internal static void AssertNear(Vector2 expected, Vector2 actual, float eps = 1e-4f)
    {
        Assert.True(Vector2.Distance(expected, actual) < eps, $"expected {expected}, got {actual}");
    }

    internal static void AssertNear(Vector3 expected, Vector3 actual, float eps = 1e-4f)
    {
        Assert.True(Vector3.Distance(expected, actual) < eps, $"expected {expected}, got {actual}");
    }

    [Fact]
    public void Constructors_default_to_unit_scale_but_default_struct_is_zero()
    {
        Assert.Equal(Vector2.One, new Transform2D().Scale);
        Assert.Equal(Vector2.One, new Transform2D(new Vector2(3, 4)).Scale);
        Assert.Equal(Vector2.One, Transform2D.Identity.Scale);
        Assert.Equal(Vector2.Zero, default(Transform2D).Scale);

        Assert.Equal(Vector3.One, new Transform3D().Scale);
        Assert.Equal(Quaternion.Identity, new Transform3D().Rotation);
        Assert.Equal(Quaternion.Identity, new Transform3D(Vector3.UnitX).Rotation);
        Assert.Equal(Vector3.One, Transform3D.Identity.Scale);
    }

    [Fact]
    public void Identity_gives_identity_matrix()
    {
        Assert.Equal(Matrix4x4.Identity, Transform2D.Identity.ToMatrix());
        Assert.Equal(Matrix4x4.Identity, Transform3D.Identity.ToMatrix());
    }

    [Fact]
    public void Transform2D_applies_scale_then_rotation_then_translation()
    {
        var t = new Transform2D(new Vector2(10, 20));
        AssertNear(new Vector2(11, 20), Vector2.Transform(Vector2.UnitX, t.ToMatrix()));

        // y-down: +90° turns +X into +Y, which is "down" (clockwise on screen, like raylib).
        t = new Transform2D(Vector2.Zero, MathF.PI / 2);
        AssertNear(new Vector2(0, 1), Vector2.Transform(Vector2.UnitX, t.ToMatrix()));

        t = new Transform2D(Vector2.Zero, 0, new Vector2(2, 3));
        AssertNear(new Vector2(2, 3), Vector2.Transform(Vector2.One, t.ToMatrix()));

        // Combined: scale x2, rotate 90°, then move by (10, 20): (1,0) -> (2,0) -> (0,2) -> (10,22)
        t = new Transform2D(new Vector2(10, 20), MathF.PI / 2, new Vector2(2, 2));
        AssertNear(new Vector2(10, 22), Vector2.Transform(Vector2.UnitX, t.ToMatrix()));
    }

    [Fact]
    public void Transform2D_hand_built_matrix_matches_composition()
    {
        var rng = new Random(1234);
        float Next(float range) => (float)(rng.NextDouble() * 2 - 1) * range;
        for (var i = 0; i < 200; i++)
        {
            var t = new Transform2D(new Vector2(Next(1000), Next(1000)), Next(4 * MathF.PI), new Vector2(Next(10), Next(10)));
            var expected = Matrix4x4.CreateScale(t.Scale.X, t.Scale.Y, 1f)
                * Matrix4x4.CreateRotationZ(t.Rotation)
                * Matrix4x4.CreateTranslation(t.Position.X, t.Position.Y, 0f);
            var actual = t.ToMatrix();
            for (var r = 0; r < 4; r++)
                for (var c = 0; c < 4; c++)
                    Assert.True(MathF.Abs(expected[r, c] - actual[r, c]) <= 1e-5f * MathF.Max(1f, MathF.Abs(expected[r, c])),
                        $"{t}: M{r + 1}{c + 1} expected {expected[r, c]}, got {actual[r, c]}");
        }
    }

    [Fact]
    public void Transform3D_matrix_matches_components()
    {
        var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);
        var t = new Transform3D(new Vector3(1, 2, 3), rot, new Vector3(2, 2, 2));
        var expected = new Vector3(1, 2, 3) + Vector3.Transform(new Vector3(2, 0, 0), rot);
        AssertNear(expected, Vector3.Transform(Vector3.UnitX, t.ToMatrix()));
    }

    [Fact]
    public void WorldMatrix_helpers_read_translation()
    {
        var m = new WorldMatrix { Value = Matrix4x4.CreateTranslation(1, 2, 3) };
        Assert.Equal(new Vector3(1, 2, 3), m.Translation);
        Assert.Equal(new Vector2(1, 2), m.Position2D);
    }

    [Theory]
    [InlineData(350, 10, 20)]
    [InlineData(10, 350, -20)]
    [InlineData(0, 180, -180)]
    [InlineData(0, 90, 90)]
    [InlineData(-720, 30, 30)]
    public void Shortest_angle_wraps(float fromDeg, float toDeg, float expectedDeg)
    {
        var d = TransformPropagationSystem.ShortestAngle(fromDeg * MathF.PI / 180, toDeg * MathF.PI / 180);
        Assert.Equal(expectedDeg, d * 180 / MathF.PI, 3);
    }
}

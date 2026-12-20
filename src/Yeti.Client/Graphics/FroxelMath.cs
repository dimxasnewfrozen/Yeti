using System.Numerics;

namespace Yeti.Graphics;

/// <summary>
/// The view a froxel volume is built for (M22 S8): the camera's matrices (System.Numerics, row vectors), its position and
/// forward axis, the grid and the depth slicing. The CPU reference (<see cref="FroxelMath"/>), the fog kernels
/// (<c>fog_common.glsl</c>) and the surfaces' lookup (<c>yeti_fog.glsl</c>) read the same values.
/// </summary>
internal readonly struct FroxelView
{
    public readonly Matrix4x4 ViewProjection, InverseViewProjection;
    public readonly Vector3 Eye, Forward;
    public readonly int X, Y, Z;

    /// <summary>The slicing's start depth (m): boundary k ≥ 1 is at <c>Near · exp(k / SliceScale)</c>, boundary 0 at 0.</summary>
    public readonly float Near;

    /// <summary>The last boundary's depth (m): where the volume ends.</summary>
    public readonly float Far;

    /// <summary>Slices per natural-log unit of depth: <c>Z / ln(Far / Near)</c>, as the light clusters slice (<see cref="ClusterView.SliceScale"/>).</summary>
    public readonly float SliceScale;

    /// <summary>The depth of boundary 1, where slice 0 ends: <c>Near · (Far / Near)^(1/Z)</c>.</summary>
    public readonly float FirstBoundary;

    public FroxelView(in Matrix4x4 view, in Matrix4x4 projection, Vector3 eye, Vector3 forward, float near, float far, int x, int y, int z)
    {
        ViewProjection = view * projection;
        InverseViewProjection = Matrix4x4.Invert(ViewProjection, out var inverse) ? inverse : Matrix4x4.Identity;
        Eye = eye;
        Forward = forward.LengthSquared() > 1e-12f ? Vector3.Normalize(forward) : -Vector3.UnitZ;
        (X, Y, Z) = (Math.Max(1, x), Math.Max(1, y), Math.Max(1, z));
        Near = MathF.Max(float.IsFinite(near) ? near : ClusterMath.MinNear, ClusterMath.MinNear);
        Far = MathF.Max(far, Near * 1.01f);
        SliceScale = Z / MathF.Log(Far / Near);
        FirstBoundary = Near * MathF.Exp(1f / SliceScale);
    }

    /// <summary>Froxels in the grid.</summary>
    public int Count => X * Y * Z;
}

/// <summary>
/// The math of volumetric fog (M22 S8, D-076; docs/design/advanced-visuals.md 3.7), pure and allocation-free: the depth
/// slicing (the light clusters' logarithmic slicing with the fog's own start and end), froxel coordinates to and from the
/// world, the height fog, the Henyey-Greenstein phase and the front-to-back integration. The kernels
/// (<c>fog_common.glsl</c>, <c>fog_*.comp</c>) and <c>yeti_fog.glsl</c> mirror it line for line; the tests check it.
/// </summary>
/// <remarks>
/// The continuous slice coordinate <c>w</c> of a view depth: boundary k sits at <c>w = k</c>; inside slice 0 (depth 0 up to
/// <see cref="FroxelView.FirstBoundary"/>) it is linear in depth, beyond that logarithmic. The scattering volume stores
/// slice z's value at its centre (texture z coordinate <c>w / Z</c>); the integrated volume stores, in texel z, the fog
/// between the camera and boundary z + 1.
/// </remarks>
internal static class FroxelMath
{
    /// <summary>The depth of slice boundary <paramref name="k"/>: 0 for k ≤ 0, else <c>Near · exp(k / SliceScale)</c> (k = Z is <see cref="FroxelView.Far"/>).</summary>
    public static float BoundaryDepth(in FroxelView v, float k) => k <= 0f ? 0f : k < 1f ? k * v.FirstBoundary : v.Near * MathF.Exp(k / v.SliceScale);

    /// <summary>The continuous slice coordinate of a view depth (see the remarks): <c>depth / FirstBoundary</c> in slice 0, else <c>ln(depth / Near) · SliceScale</c>.</summary>
    public static float SliceCoordinate(in FroxelView v, float depth) =>
        depth <= 0f ? 0f : depth < v.FirstBoundary ? depth / v.FirstBoundary : MathF.Log(depth / v.Near) * v.SliceScale;

    /// <summary>The view depth of a world position (along the camera's forward axis).</summary>
    public static float Depth(in FroxelView v, Vector3 world) => Vector3.Dot(world - v.Eye, v.Forward);

    /// <summary>
    /// The scattering volume's texture coordinate of a world position: the screen position (0..1, from the view-projection)
    /// and the slice coordinate over Z.
    /// </summary>
    public static Vector3 Uvw(in FroxelView v, Vector3 world)
    {
        var clip = Vector4.Transform(new Vector4(world, 1f), v.ViewProjection);
        var w = MathF.Max(clip.W, 1e-6f);
        return new Vector3(clip.X / w * 0.5f + 0.5f, clip.Y / w * 0.5f + 0.5f, SliceCoordinate(v, Depth(v, world)) / v.Z);
    }

    /// <summary>
    /// The world position at froxel coordinate (<paramref name="u"/>, <paramref name="vv"/>) on screen (0..1) and slice
    /// coordinate <paramref name="w"/>: the point at that view depth on the ray through the screen position (perspective or
    /// orthographic).
    /// </summary>
    public static Vector3 World(in FroxelView v, float u, float vv, float w)
    {
        var (a, b) = Ray(v, u, vv);
        return AtDepth(v, a, b, BoundaryDepth(v, w));
    }

    /// <summary>The near and far plane points of the ray through screen position (<paramref name="u"/>, <paramref name="vv"/>).</summary>
    public static (Vector3 Near, Vector3 Far) Ray(in FroxelView v, float u, float vv)
    {
        var ndc = new Vector2(u * 2f - 1f, vv * 2f - 1f);
        return (Unproject(v.InverseViewProjection, ndc, -1f), Unproject(v.InverseViewProjection, ndc, 1f));
    }

    /// <summary>The point at view depth <paramref name="depth"/> on the line through <paramref name="a"/> and <paramref name="b"/>.</summary>
    public static Vector3 AtDepth(in FroxelView v, Vector3 a, Vector3 b, float depth)
    {
        var da = Depth(v, a);
        var db = Depth(v, b);
        return a + (b - a) * ((depth - da) / (db - da));
    }

    /// <summary>The meters along the ray per meter of view depth (1 / cos of its angle to the forward axis; 1 for orthographic).</summary>
    public static float RayLengthPerDepth(in FroxelView v, Vector3 a, Vector3 b) => (b - a).Length() / MathF.Max(Depth(v, b) - Depth(v, a), 1e-6f);

    private static Vector3 Unproject(in Matrix4x4 inverse, Vector2 ndc, float z)
    {
        var p = Vector4.Transform(new Vector4(ndc, z, 1f), inverse);
        return new Vector3(p.X, p.Y, p.Z) / p.W;
    }

    /// <summary>The height fog's extinction at world height <paramref name="y"/> (no noise): <c>Density · exp(-HeightFalloff · max(y - BaseHeight, 0))</c>.</summary>
    public static float HeightDensity(in VolumetricFog s, float y) => s.Density * MathF.Exp(-s.HeightFalloff * MathF.Max(y - s.BaseHeight, 0f));

    /// <summary>
    /// The Henyey-Greenstein phase function (per steradian, integrating to 1 over the sphere) for anisotropy
    /// <paramref name="g"/> and the cosine of the scattering angle (1: light carrying on straight towards the eye).
    /// </summary>
    public static float HenyeyGreenstein(float g, float cosTheta)
    {
        var g2 = g * g;
        return (1f - g2) / (4f * MathF.PI * MathF.Pow(MathF.Max(1f + g2 - 2f * g * cosTheta, 1e-4f), 1.5f));
    }

    /// <summary>
    /// One step of the front-to-back integration (Hillaire 2015, energy-conserving): a slab of <paramref name="length"/>
    /// meters with in-scattered radiance <paramref name="scatter"/> per meter and extinction <paramref name="extinction"/>
    /// per meter adds its light, dimmed by the <paramref name="transmittance"/> so far, then dims what lies behind it.
    /// </summary>
    public static void Step(ref Vector3 light, ref float transmittance, Vector3 scatter, float extinction, float length)
    {
        var slab = MathF.Exp(-extinction * length);
        var integral = extinction > 1e-6f ? (scatter - scatter * slab) / extinction : scatter * length;
        light += transmittance * integral;
        transmittance *= slab;
    }

    /// <summary>
    /// The integration of one column: slice z's <paramref name="scatter"/> and <paramref name="extinction"/> over
    /// <paramref name="lengths"/>[z] meters, front to back; writes the light and transmittance between the camera and
    /// boundary z + 1 into <paramref name="light"/>[z] and <paramref name="transmittance"/>[z].
    /// </summary>
    public static void Integrate(ReadOnlySpan<Vector3> scatter, ReadOnlySpan<float> extinction, ReadOnlySpan<float> lengths, Span<Vector3> light,
        Span<float> transmittance)
    {
        var l = Vector3.Zero;
        var t = 1f;
        for (var z = 0; z < scatter.Length; z++)
        {
            Step(ref l, ref t, scatter[z], extinction[z], lengths[z]);
            light[z] = l;
            transmittance[z] = t;
        }
    }

    /// <summary>
    /// Frame <paramref name="frame"/>'s sample offset inside every froxel, each axis in -0.5..0.5 (Halton 2, 3, 5); zero
    /// when not <paramref name="temporal"/>.
    /// </summary>
    public static Vector3 Jitter(long frame, bool temporal)
    {
        if (!temporal) return Vector3.Zero;
        var i = (int)(((frame % 16) + 16) % 16) + 1;
        return new Vector3(TemporalMath.Halton(i, 2), TemporalMath.Halton(i, 3), TemporalMath.Halton(i, 5)) - new Vector3(0.5f);
    }
}

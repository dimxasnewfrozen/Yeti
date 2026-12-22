using System.Numerics;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Yeti.Client.Tests;

/// <summary>
/// Window-free logic of the 3D renderer: camera views and picking, projection matrices, frustum culling, render
/// sorting and mesh normals. (Mesh generation uploads to the GPU, so it isn't testable without a window; light
/// selection is in RenderPolishTests.)
/// </summary>
public class Graphics3DLogicTests
{
    private const int Width = 800, Height = 600;

    private static Matrix4x4 Pose(Vector3 position, Quaternion rotation, float scale = 1f) =>
        new Transform3D(position, rotation, new Vector3(scale)).ToMatrix();

    private static CameraView View(Camera3D camera, Vector3 position, Quaternion rotation, float scale = 1f) =>
        CameraView.From3D(default, camera, Pose(position, rotation, scale), Width, Height);

    private static void AssertNear(Vector3 expected, Vector3 actual, float tolerance = 1e-3f) =>
        Assert.True(Vector3.Distance(expected, actual) <= tolerance, $"expected {expected}, got {actual}");

    private static void AssertNear(Vector2 expected, Vector2 actual, float tolerance = 1e-2f) =>
        Assert.True(Vector2.Distance(expected, actual) <= tolerance, $"expected {expected}, got {actual}");

    // ---------- CameraView.From3D ----------

    [Fact]
    public void From3D_takes_pose_from_the_matrix_and_ignores_scale()
    {
        var rotation = Quaternion.CreateFromYawPitchRoll(0.7f, -0.3f, 0.2f);
        var a = View(new Camera3D(), new Vector3(1, 2, 3), rotation);
        var b = View(new Camera3D(), new Vector3(1, 2, 3), rotation, scale: 4f);

        Assert.True(a.Is3D);
        AssertNear(new Vector3(1, 2, 3), a.Position);
        AssertNear(Vector3.Transform(-Vector3.UnitZ, rotation), a.Forward, 1e-5f);
        AssertNear(Vector3.Transform(Vector3.UnitY, rotation), a.Up, 1e-5f);
        AssertNear(a.Forward, b.Forward, 1e-5f);
        AssertNear(a.Up, b.Up, 1e-5f);
        Assert.True(a.FullWindow);
        Assert.Equal((0, 0, Width, Height), (a.ViewportX, a.ViewportY, a.ViewportWidth, a.ViewportHeight));
    }

    [Fact]
    public void From3D_uses_the_viewport_aspect_and_sanitizes_settings()
    {
        var camera = new Camera3D { Viewport = new Rect(0.5f, 0, 0.5f, 1), Order = 3, ClearColor = Color.Red };
        var view = View(camera, Vector3.Zero, Quaternion.Identity);
        Assert.Equal((400, 0, 400, 600), (view.ViewportX, view.ViewportY, view.ViewportWidth, view.ViewportHeight));
        Assert.False(view.FullWindow);
        Assert.Equal(3, view.Order);
        Assert.Equal(Color.Red, view.ClearColor);
        // Aspect 400 / 600: M11 = M22 / aspect.
        Assert.Equal(view.Projection.M22 * 600f / 400f, view.Projection.M11, 1e-4f);

        // default(Camera3D): near 0 -> 0.1, far -> near + 1000, field of view 0 -> clamped to 1 degree, no layers.
        var d = View(default, Vector3.Zero, Quaternion.Identity);
        Assert.Equal(0u, d.LayerMask);
        var f = 1f / MathF.Tan(0.5f * MathF.PI / 180f);
        Assert.Equal(f, d.Projection.M22, 1e-2f);
        var nearPoint = Vector4.Transform(new Vector4(0, 0, -0.1f, 1), d.Projection);
        Assert.Equal(-1f, nearPoint.Z / nearPoint.W, 1e-4f);
    }

    // ---------- projection matrices ----------

    [Fact]
    public void GlPerspective_maps_the_frustum_to_the_clip_cube()
    {
        float fov = MathF.PI / 3, aspect = 1.5f, near = 0.5f, far = 200f;
        var p = CameraView.GlPerspective(fov, aspect, near, far);

        static Vector3 Ndc(Vector3 v, Matrix4x4 m)
        {
            var c = Vector4.Transform(new Vector4(v, 1), m);
            return new Vector3(c.X, c.Y, c.Z) / c.W;
        }

        AssertNear(new Vector3(0, 0, -1), Ndc(new Vector3(0, 0, -near), p), 1e-4f);
        AssertNear(new Vector3(0, 0, 1), Ndc(new Vector3(0, 0, -far), p), 1e-3f);
        var d = 10f;
        var halfH = MathF.Tan(fov / 2) * d;
        var corner = Ndc(new Vector3(halfH * aspect, halfH, -d), p);
        Assert.Equal(1f, corner.X, 1e-4f);
        Assert.Equal(1f, corner.Y, 1e-4f);
    }

    [Fact]
    public void GlOrthographic_maps_the_box_to_the_clip_cube()
    {
        var o = CameraView.GlOrthographic(8f, 5f, 0.1f, 100f);
        AssertNear(new Vector3(1, 1, -1), Vector3.Transform(new Vector3(8, 5, -0.1f), o), 1e-4f);
        AssertNear(new Vector3(-1, -1, 1), Vector3.Transform(new Vector3(-8, -5, -100f), o), 1e-4f);
    }

    // ---------- the infinite far plane (M23b B5c part 3, native full tier) ----------

    /// <summary>What the native full tier stores for a view-space point: GL's depth reversed, 1 − (NDC z + 1) / 2.</summary>
    private static float Stored(Matrix4x4 projection, float distance)
    {
        var c = Vector4.Transform(new Vector4(0, 0, -distance, 1), projection);
        return 1f - (c.Z / c.W + 1f) * 0.5f;
    }

    [Fact]
    public void GlPerspectiveInfinite_stores_near_over_distance_one_at_the_near_plane_and_never_clips()
    {
        const float near = 0.1f;
        var p = CameraView.GlPerspectiveInfinite(MathF.PI / 3, 1.5f, near);
        Assert.Equal(1f, Stored(p, near), 1e-6f);
        foreach (var distance in new[] { 1f, 50f, 1000f })
            Assert.Equal(near / distance, Stored(p, distance), 1e-6f);
        // A million metres: still in front of the far clear value (0), and within a hair of it.
        var far = Stored(p, 1e6f);
        Assert.True(far > 0f && far < 1e-6f, $"stored {far}");
        // Never clipped: NDC z stays below 1 (GL's far plane) at any distance.
        var c = Vector4.Transform(new Vector4(0, 0, -1e9f, 1), p);
        Assert.True(c.Z <= c.W);
        // GlPerspective's limit: the same x and y rows, so only depth changes.
        var finite = CameraView.GlPerspective(MathF.PI / 3, 1.5f, near, 1e9f);
        Assert.Equal((finite.M11, finite.M22, finite.M34), (p.M11, p.M22, p.M34));
        Assert.Equal(finite.M33, p.M33, 1e-6f);
        Assert.Equal(finite.M43, p.M43, 1e-5f);
    }

    [Theory]
    [InlineData(0.1f, 0.25f)]
    [InlineData(0.1f, 7f)]
    [InlineData(0.5f, 120f)]
    [InlineData(0.1f, 900f)]
    public void Infinite_far_depth_decodes_back_to_the_view_distance(float near, float distance)
    {
        var p = CameraView.GlPerspectiveInfinite(1f, 1f, near);
        var stored = Stored(p, distance);
        // yetiLinearDepth on reverse-Z with an infinite far plane: near / stored.
        Assert.Equal(distance, near / stored, distance * 1e-4f);
        // The post passes' path: yetiDepth (1 − stored, the projection's standard depth) through the inverse projection.
        Assert.True(Matrix4x4.Invert(p, out var inverse));
        var v = Vector4.Transform(new Vector4(0, 0, (1f - stored) * 2f - 1f, 1), inverse);
        Assert.Equal(-distance, v.Z / v.W, distance * 2e-3f);
    }

    [Fact]
    public void An_infinite_far_view_keeps_far_for_culling_and_picking()
    {
        var camera = new Camera3D { FieldOfView = 60f, Near = 0.1f, Far = 100f };
        var pose = Pose(new Vector3(1, 2, 3), Quaternion.CreateFromYawPitchRoll(0.4f, -0.2f, 0f));
        var infinite = CameraView.From3D(default, camera, pose, Width, Height, infiniteFar: true);
        var finite = CameraView.From3D(default, camera, pose, Width, Height, infiniteFar: false);
        Assert.True(infinite.InfiniteFar);
        Assert.False(finite.InfiniteFar);
        Assert.Equal(-1f, infinite.Projection.M33);
        Assert.Equal(-0.2f, infinite.Projection.M43, 1e-6f);
        Assert.Equal(finite.Projection, finite.CullingProjection);

        // The culling projection is the finite one: the frustum's far plane is at Far.
        var a = infinite.CullingProjection;
        var b = finite.Projection;
        Assert.Equal(b.M33, a.M33, 1e-6f);
        Assert.Equal(b.M43, a.M43, 1e-5f);
        var beyond = infinite.Position + infinite.Forward * 150f;
        var inside = infinite.Position + infinite.Forward * 50f;
        Assert.False(Frustum.From(infinite.CullingViewProjection).Intersects(beyond, 1f));
        Assert.True(Frustum.From(infinite.CullingViewProjection).Intersects(inside, 1f));
        Assert.True(Frustum.From(infinite.ViewProjection).Intersects(beyond, 1f)); // the projection as drawn doesn't clip

        // Picking rays don't change (the far point is finite through the culling projection).
        var (origin, direction) = infinite.ScreenRay(new Vector2(300, 200));
        var (origin2, direction2) = finite.ScreenRay(new Vector2(300, 200));
        AssertNear(origin2, origin, 1e-4f);
        AssertNear(direction2, direction, 1e-5f);

        // Orthographic cameras keep their finite projection.
        var ortho = CameraView.From3D(default, camera with { Projection = ProjectionMode.Orthographic }, pose, Width, Height, infiniteFar: true);
        Assert.False(ortho.InfiniteFar);
        // Without a device (raylib's and SDL3's standard depth too), the default is finite.
        Assert.False(View(camera, Vector3.Zero, Quaternion.Identity).InfiniteFar);
    }

    // ---------- picking ----------

    public static TheoryData<int, float, float, float, float, float> PickCases => new()
    {
        // projection (0 = perspective, 1 = ortho), viewport x, viewport width, yaw, pitch, fov or ortho size
        { 0, 0f, 1f, 0f, 0f, 60f },
        { 0, 0.5f, 0.5f, 0.8f, -0.4f, 75f },
        { 0, 0.25f, 0.5f, -2.5f, 0.6f, 20f },
        { 1, 0f, 1f, 0f, 0f, 10f },
        { 1, 0.5f, 0.5f, 1.2f, -0.7f, 25f },
    };

    [Theory, MemberData(nameof(PickCases))]
    public void ScreenRay_and_TryWorldToScreen_round_trip(int projection, float vpX, float vpW, float yaw, float pitch, float size)
    {
        var camera = new Camera3D
        {
            Projection = (ProjectionMode)projection,
            FieldOfView = size,
            OrthoSize = size,
            Near = 0.3f,
            Far = 300f,
            Viewport = new Rect(vpX, 0.1f, vpW, 0.8f),
        };
        var view = View(camera, new Vector3(3, 4, 12), Quaternion.CreateFromYawPitchRoll(yaw, pitch, 0));
        var vp = new Vector2(view.ViewportX, view.ViewportY);
        var size2 = new Vector2(view.ViewportWidth, view.ViewportHeight);

        foreach (var uv in new[] { new Vector2(0.5f), new Vector2(0.1f, 0.2f), new Vector2(0.9f, 0.75f), new Vector2(0.02f, 0.97f) })
        {
            var screen = vp + uv * size2;
            var (origin, direction) = view.ScreenRay(screen);
            Assert.Equal(1f, direction.Length(), 1e-4f);
            // The origin is on the near plane, in front of the camera.
            Assert.Equal(camera.Near, Vector3.Dot(origin - view.Position, view.Forward), 1e-3f);
            if (camera.Projection == ProjectionMode.Orthographic)
                AssertNear(view.Forward, direction, 1e-4f);

            foreach (var t in new[] { 0f, 1f, 25f })
            {
                Assert.True(view.TryWorldToScreen(origin + direction * t, out var back));
                AssertNear(screen, back, 0.05f);
            }
        }

        // The view center: the camera's forward axis lands in the middle of the viewport.
        Assert.True(view.TryWorldToScreen(view.Position + view.Forward * 7, out var center));
        AssertNear(vp + size2 * 0.5f, center, 0.05f);
    }

    [Fact]
    public void TryWorldToScreen_rejects_points_behind_a_perspective_camera()
    {
        var view = View(new Camera3D(), Vector3.Zero, Quaternion.Identity);
        Assert.False(view.TryWorldToScreen(new Vector3(0, 0, 5), out var screen));
        Assert.True(float.IsNaN(screen.X));
        Assert.True(view.TryWorldToScreen(new Vector3(0, 0, -5), out screen));
        AssertNear(new Vector2(400, 300), screen);
        // +Y world is up on screen (smaller pixel y), +X is right.
        Assert.True(view.TryWorldToScreen(new Vector3(1, 1, -5), out screen));
        Assert.True(screen.X > 400 && screen.Y < 300);
    }

    // ---------- frustum culling ----------

    [Fact]
    public void Frustum_intersects_spheres_inside_and_straddling_but_not_outside()
    {
        var view = View(new Camera3D { Near = 0.5f, Far = 100f }, Vector3.Zero, Quaternion.Identity);
        var frustum = Frustum.From(view.ViewProjection);

        Assert.True(frustum.Intersects(new Vector3(0, 0, -10), 1));
        Assert.False(frustum.Intersects(new Vector3(0, 0, 10), 1));      // behind
        Assert.False(frustum.Intersects(new Vector3(0, 0, -102), 1));    // beyond far
        Assert.True(frustum.Intersects(new Vector3(0, 0, -100.5f), 1));  // straddles far
        Assert.True(frustum.Intersects(new Vector3(0, 0, 0.3f), 1));     // straddles near

        // Left edge at depth 10: x = -tan(30 deg) * aspect * 10.
        var edge = -MathF.Tan(MathF.PI / 6) * (4f / 3f) * 10f;
        Assert.True(frustum.Intersects(new Vector3(edge - 0.5f, 0, -10), 1));
        Assert.False(frustum.Intersects(new Vector3(edge - 3f, 0, -10), 1));
    }

    [Fact]
    public void Culling_bounds_follow_a_scaled_and_rotated_mesh()
    {
        // As MeshRendererKind does it: local bounds center transformed, radius times the largest axis scale.
        var local = new BoundingSphere(new Vector3(0, 1, 0), 1f);
        var m = new Transform3D(new Vector3(5, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2), new Vector3(1, 3, 1)).ToMatrix();
        AssertNear(new Vector3(2, 0, 0), Vector3.Transform(local.Center, m), 1e-4f); // local +Y (scaled 3) turned to -X
        Assert.Equal(3f, RenderQueue3D.MaxScale(m), 1e-4f);
    }

    [Fact]
    public void Culling_radius_covers_a_rotated_child_of_a_non_uniformly_scaled_parent()
    {
        var child = Matrix4x4.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4);
        var parent = Matrix4x4.CreateScale(1, 4, 1);
        // The child's world matrix stretches by 4 along world Y.
        Assert.True(RenderQueue3D.MaxScale(child * parent) >= 4f - 1e-4f);
    }

    // ---------- sorting ----------

    [Fact]
    public void Opaque_sort_groups_by_kind_then_batch_and_transparent_sort_is_back_to_front()
    {
        var queue = new RenderQueue3D();
        queue.Add(kind: 1, payload: 0, layer: 0, batch: 5, transparent: false, Vector3.Zero, 1);
        queue.Add(kind: 0, payload: 1, layer: 0, batch: 9, transparent: false, Vector3.Zero, 1);
        queue.Add(kind: 0, payload: 2, layer: 0, batch: 2, transparent: false, Vector3.Zero, 1);
        queue.Add(kind: 0, payload: 3, layer: 40, batch: 2, transparent: false, Vector3.Zero, 1);
        var items = queue.Items.ToArray();
        Assert.Equal(1u << 31, items[3].LayerBit); // clamped

        items.AsSpan().Sort(RenderQueue3D.OpaqueOrder);
        Assert.Equal(new[] { 2, 3, 1, 0 }, items.Select(i => i.Payload));

        var t = new[] { 2f, 10f, 5f, 10f }.Select((d, i) => new RenderItem3D { Depth = d, Sequence = i, Payload = i }).ToArray();
        t.AsSpan().Sort(RenderQueue3D.TransparentOrder);
        Assert.Equal(new[] { 1, 3, 2, 0 }, t.Select(i => i.Payload));
    }

    [Fact]
    public void Sorting_a_queue_allocates_nothing()
    {
        var items = Enumerable.Range(0, 64).Select(i => new RenderItem3D { Depth = i * 7 % 64, Sequence = i }).ToArray();
        items.AsSpan().Sort(RenderQueue3D.OpaqueOrder); // the first calls may allocate (statics, the sort's own generics)
        items.AsSpan().Sort(RenderQueue3D.TransparentOrder);
        var before = GC.GetAllocatedBytesForCurrentThread();
        items.AsSpan().Sort(RenderQueue3D.OpaqueOrder);
        items.AsSpan().Sort(RenderQueue3D.TransparentOrder);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    // ---------- meshes ----------

    [Fact]
    public void ComputeNormals_follows_counter_clockwise_winding_and_weights_by_area()
    {
        // Two triangles of a quad in XZ, counter-clockwise seen from +Y.
        Vector3[] positions = [new(0, 0, 0), new(0, 0, 1), new(1, 0, 1), new(1, 0, 0)];
        int[] indices = [0, 1, 2, 0, 2, 3];
        foreach (var n in Meshes.ComputeNormals(positions, indices))
            AssertNear(Vector3.UnitY, n, 1e-6f);

        // Reversed winding faces down.
        AssertNear(-Vector3.UnitY, Meshes.ComputeNormals(positions, [0, 2, 1])[0], 1e-6f);

        // A shared vertex between a big +Y face and a small +X face leans towards the big one.
        Vector3[] corner = [new(0, 0, 0), new(0, 0, 4), new(4, 0, 0), new(0, 1, 0), new(0, 0, 1)];
        var normals = Meshes.ComputeNormals(corner, [0, 1, 2, 0, 3, 4]);
        Assert.True(normals[0].Y > normals[0].X && normals[0].X > 0, normals[0].ToString());
        Assert.Equal(1f, normals[0].Length(), 1e-5f);

        // Unused and degenerate vertices get +Y rather than NaN.
        Vector3[] degenerate = [new(0, 0, 0), new(1, 0, 0), new(2, 0, 0), new(5, 5, 5)];
        var d = Meshes.ComputeNormals(degenerate, [0, 1, 2]);
        Assert.All(d, n => AssertNear(Vector3.UnitY, n, 0));
    }
}

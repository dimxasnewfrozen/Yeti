using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Tests.Shared;

namespace Yeti.Client.Tests;

/// <summary>
/// M23 A7 (D-077): the CPU side of GPU-driven meshlets, with no GPU. The load-time builder covers every triangle once
/// with its winding, within the mesh shader's limits, with bounds that contain the vertices and cones that are
/// conservative; the meshlet buffer's layout is what yeti_meshlet.glsl reads; the culling reference never culls a meshlet
/// that has a vertex inside the frustum or a triangle facing the camera; and meshlets are only made where a device draws
/// them.
/// </summary>
public class MeshletTests
{
    private static MeshData Grid(int cells)
    {
        var (positions, indices) = MeshletTestMeshes.Grid(cells, wave: 0.4f);
        return new MeshData
        {
            VertexCount = positions.Length / 3,
            TriangleCount = indices.Length / 3,
            Vertices = positions,
            Indices = [.. indices.Select(i => (ushort)i)],
        };
    }

    private static Vector3 Position(MeshData mesh, uint v) => new(mesh.Vertices![v * 3], mesh.Vertices[v * 3 + 1], mesh.Vertices[v * 3 + 2]);

    private static IEnumerable<(Vector3 A, Vector3 B, Vector3 C)> Triangles(MeshletData data, MeshletRecord m, MeshData mesh)
    {
        for (var t = 0u; t < m.TriangleCount; t++)
        {
            var packed = data.Triangles[m.TriangleOffset + t];
            yield return (Position(mesh, data.Vertices[m.VertexOffset + (packed & 0xFF)]), Position(mesh, data.Vertices[m.VertexOffset + (packed >> 8 & 0xFF)]),
                Position(mesh, data.Vertices[m.VertexOffset + (packed >> 16 & 0xFF)]));
        }
    }

    [Fact]
    public void The_load_time_builder_covers_every_triangle_once_with_its_winding_within_the_limits()
    {
        var mesh = Grid(30);
        var data = Graphics.MeshletBuilder.Build(mesh)!;
        Assert.False(data.Imported);
        Assert.True(data.Validate(mesh.VertexCount, out var problem), problem);
        Assert.Equal(mesh.TriangleCount, data.Triangles.Length);
        var seen = new HashSet<(uint, uint, uint)>();
        foreach (var m in data.Meshlets)
        {
            Assert.InRange(m.VertexCount, 3u, (uint)Graphics.MeshletBuilder.MaxVertices);
            Assert.InRange(m.TriangleCount, 1u, (uint)Graphics.MeshletBuilder.MaxTriangles);
            for (var t = 0u; t < m.TriangleCount; t++)
            {
                var packed = data.Triangles[m.TriangleOffset + t];
                var (a, b, c) = (data.Vertices[m.VertexOffset + (packed & 0xFF)], data.Vertices[m.VertexOffset + (packed >> 8 & 0xFF)],
                    data.Vertices[m.VertexOffset + (packed >> 16 & 0xFF)]);
                Assert.True(seen.Add(a <= b && a <= c ? (a, b, c) : b <= a && b <= c ? (b, c, a) : (c, a, b)));
            }
        }
        for (var t = 0; t < mesh.TriangleCount; t++)
        {
            uint a = mesh.Indices![t * 3], b = mesh.Indices[t * 3 + 1], c = mesh.Indices[t * 3 + 2];
            Assert.Contains(a <= b && a <= c ? (a, b, c) : b <= a && b <= c ? (b, c, a) : (c, a, b), seen);
        }
        // Deterministic: the same mesh gives the same meshlets.
        var again = Graphics.MeshletBuilder.Build(mesh)!;
        Assert.Equal(MemoryMarshal.AsBytes(data.Meshlets.AsSpan()).ToArray(), MemoryMarshal.AsBytes(again.Meshlets.AsSpan()).ToArray());
        Assert.Equal(data.Vertices, again.Vertices);
        Assert.Equal(data.Triangles, again.Triangles);
    }

    [Fact]
    public void Bounds_contain_the_vertices_and_a_cone_never_hides_a_triangle_that_faces_the_camera()
    {
        var mesh = Grid(24);
        var data = Graphics.MeshletBuilder.Build(mesh)!;
        var cameras = new List<Vector3>();
        for (var i = 0; i < 64; i++) cameras.Add(new Vector3(MathF.Sin(i * 1.3f) * 30, MathF.Cos(i * 0.7f) * 20, MathF.Sin(i * 0.37f + 1) * 30) + new Vector3(12, 0, 12));
        var culledSome = false;
        foreach (var m in data.Meshlets)
        {
            for (var v = 0u; v < m.VertexCount; v++)
                Assert.True(Vector3.Distance(Position(mesh, data.Vertices[m.VertexOffset + v]), m.Center) <= m.Radius * 1.0001f + 1e-5f);
            foreach (var camera in cameras)
            {
                if (!MeshletCulling.Backfacing(m, camera)) continue;
                culledSome = true;
                foreach (var (a, b, c) in Triangles(data, m, mesh))
                {
                    var normal = Vector3.Cross(b - a, c - a);
                    Assert.True(Vector3.Dot(normal, camera - a) <= 1e-4f, $"a culled meshlet has a triangle facing {camera}");
                }
            }
        }
        Assert.True(culledSome, "the cones culled nothing from below");
    }

    [Fact]
    public void The_frustum_test_never_culls_a_meshlet_with_a_vertex_in_view()
    {
        var mesh = Grid(24);
        var data = Graphics.MeshletBuilder.Build(mesh)!;
        var view = RaylibMath.Load(Matrix4x4.CreateLookAt(new Vector3(12, 3, 12), new Vector3(24, 0, 14), Vector3.UnitY)); // inside, looking along +x
        var projection = RaylibMath.Load(Matrix4x4.CreatePerspectiveFieldOfView(0.5f, 1.5f, 0.1f, 100f));
        var world = Matrix4x4.CreateScale(1.2f, 0.8f, 1.1f) * Matrix4x4.CreateRotationY(0.3f);
        var (_, mvp, _) = RaylibMath.MeshMatrices(Matrix4x4.Transpose(world), view, projection, false); // as a draw record's mvp
        int culled = 0, kept = 0;
        foreach (var m in data.Meshlets)
        {
            if (!MeshletCulling.OutsideFrustum(mvp, new Vector4(m.Center, m.Radius)))
            {
                kept++;
                continue;
            }
            culled++;
            for (var v = 0u; v < m.VertexCount; v++)
            {
                var p = Position(mesh, data.Vertices[m.VertexOffset + v]);
                // Column vectors: clip = mvp · (p, 1).
                var clip = new Vector4(
                    mvp.M11 * p.X + mvp.M12 * p.Y + mvp.M13 * p.Z + mvp.M14,
                    mvp.M21 * p.X + mvp.M22 * p.Y + mvp.M23 * p.Z + mvp.M24,
                    mvp.M31 * p.X + mvp.M32 * p.Y + mvp.M33 * p.Z + mvp.M34,
                    mvp.M41 * p.X + mvp.M42 * p.Y + mvp.M43 * p.Z + mvp.M44);
                var inside = clip.W > 0 && MathF.Abs(clip.X) <= clip.W && MathF.Abs(clip.Y) <= clip.W && MathF.Abs(clip.Z) <= clip.W;
                Assert.False(inside, $"a culled meshlet has vertex {p} in view");
            }
        }
        Assert.True(culled > 0 && kept > 0, $"{culled} culled, {kept} kept: the view should cut the grid");
    }

    [Fact]
    public void The_camera_in_object_space_matches_the_inverse_model_transform()
    {
        var eye = new Vector3(3, 4, -5);
        var view = RaylibMath.Load(Matrix4x4.CreateLookAt(eye, Vector3.Zero, Vector3.UnitY));
        var world = Matrix4x4.CreateScale(2f) * Matrix4x4.CreateRotationY(0.8f) * Matrix4x4.CreateTranslation(1, 2, 3);
        var model = RaylibMath.Load(world);
        Matrix4x4.Invert(world, out var inverse);
        var expected = Vector3.Transform(eye, inverse);
        Assert.True(Vector3.Distance(expected, MeshletCulling.CameraInObject(view, model)) < 1e-4f);
        Assert.True(MeshletCulling.KeepsWinding(model));
        Assert.False(MeshletCulling.KeepsWinding(RaylibMath.Load(Matrix4x4.CreateScale(-1, 1, 1))));
    }

    [Fact]
    public void The_meshlet_buffer_has_the_layout_the_shaders_read()
    {
        var mesh = Grid(12);
        mesh.TexCoords = new float[mesh.VertexCount * 2];
        mesh.Colors = new byte[mesh.VertexCount * 4];
        for (var i = 0; i < mesh.TexCoords.Length; i++) mesh.TexCoords[i] = i * 0.5f;
        for (var i = 0; i < mesh.Colors.Length; i++) mesh.Colors[i] = (byte)i;
        var data = Graphics.MeshletBuilder.Build(mesh)!;
        var words = MeshletBuffer.Build(mesh, data, meshIndices: true);
        Assert.Equal((uint)data.Meshlets.Length, words[MeshletBuffer.Count]);
        Assert.Equal((uint)mesh.VertexCount, words[MeshletBuffer.VertexCount]);
        Assert.Equal((uint)MeshletBuffer.HeaderWords, words[MeshletBuffer.Records]);
        Assert.Equal(MeshletBuffer.None, words[MeshletBuffer.Normals]);
        Assert.Equal(MeshletBuffer.None, words[MeshletBuffer.Tangents]);
        // Record k, word 9: the triangle offset; 10 and 11 the counts.
        var record = (int)words[MeshletBuffer.Records] + 3 * MeshletBuffer.RecordWords;
        Assert.Equal(data.Meshlets[3].TriangleOffset, words[record + 9]);
        Assert.Equal(data.Meshlets[3].VertexCount, words[record + 10]);
        Assert.Equal(BitConverter.SingleToUInt32Bits(data.Meshlets[3].Radius), words[record + 3]);
        Assert.Equal(data.Vertices[5], words[words[MeshletBuffer.VertexIndices] + 5]);
        Assert.Equal(data.Triangles[7], words[words[MeshletBuffer.Triangles] + 7]);
        Assert.Equal(BitConverter.SingleToUInt32Bits(mesh.Vertices![10]), words[words[MeshletBuffer.Positions] + 10]);
        Assert.Equal(BitConverter.SingleToUInt32Bits(mesh.TexCoords[9]), words[words[MeshletBuffer.TexCoords] + 9]);
        Assert.Equal(0x07060504u, words[words[MeshletBuffer.Colors] + 1]);
        // The fallback's mesh indices: meshlet triangle t as three mesh vertices, from the meshlet's triangle offset × 3.
        var m = data.Meshlets[2];
        var packed = data.Triangles[m.TriangleOffset];
        Assert.Equal(data.Vertices[m.VertexOffset + (packed >> 8 & 0xFF)], words[words[MeshletBuffer.MeshIndices] + m.TriangleOffset * 3 + 1]);
        Assert.Equal(words.Length, (int)words[MeshletBuffer.MeshIndices] + data.Triangles.Length * 3);
    }

    [Fact]
    public void Imported_meshlets_validate_against_their_mesh()
    {
        var mesh = Grid(8);
        var data = Graphics.MeshletBuilder.Build(mesh)!;
        Assert.True(data.Validate(mesh.VertexCount, out _));
        Assert.False(data.Validate(mesh.VertexCount - 1, out var problem));
        Assert.Contains("past the mesh", problem, StringComparison.Ordinal);
        var broken = new MeshletData([data.Meshlets[0] with { TriangleCount = 999 }], data.Vertices, data.Triangles, 64, 124, imported: true);
        Assert.False(broken.Validate(mesh.VertexCount, out _));
    }

    [Fact]
    public void Two_pass_occlusion_draws_every_visible_meshlet_exactly_once_and_remembers_what_it_saw()
    {
        foreach (var cull in new[] { MeshletCull.Visible, MeshletCull.Frustum, MeshletCull.Cone })
            foreach (var history in new[] { false, true })
                foreach (var occluded in new[] { false, true })
                {
                    var (early, late, remember) = MeshletCulling.TwoPass(cull, history, occluded);
                    var visible = cull == MeshletCull.Visible && !occluded;
                    Assert.False(early && late, "drawn twice");
                    if (visible) Assert.True(early || late, "a visible meshlet wasn't drawn (it would pop in a frame late)");
                    if (cull != MeshletCull.Visible) Assert.False(early || late, "a culled meshlet was drawn");
                    if (!history) Assert.False(early, "the early pass drew a meshlet that wasn't visible last frame");
                    Assert.Equal(visible, remember);
                }

        // Frame by frame: whatever becomes visible draws that same frame; with a steady view everything draws early.
        var visibleByFrame = new[] { new[] { true, true, false, false }, new[] { true, false, true, false }, new[] { true, false, true, false } };
        var remembered = new bool[4];
        for (var f = 0; f < visibleByFrame.Length; f++)
        {
            var lateDraws = 0;
            for (var m = 0; m < 4; m++)
            {
                var (early, late, remember) = MeshletCulling.TwoPass(MeshletCull.Visible, f == 0 || remembered[m], occluded: !visibleByFrame[f][m]);
                if (visibleByFrame[f][m]) Assert.True(early || late);
                if (late) lateDraws++;
                remembered[m] = remember;
            }
            Assert.Equal(f == 1 ? 1 : 0, lateDraws); // frame 1 reveals meshlet 2; frame 2 is steady
        }
    }

    [Fact]
    public void The_hi_z_pyramid_keeps_the_farthest_depth_and_hides_only_what_lies_behind_it()
    {
        // A 64×64 view straight down -Z (90°): a wall 5 m away over the left half, the sky (1e30) over the right.
        const int size = 64;
        var depth = new float[size * size];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++) depth[y * size + x] = x < size / 2 ? 5f : 1e30f;
        depth[3 * size + 5] = 7f; // one farther texel inside the wall
        var hiz = MeshletCulling.HiZ(depth, size, size);
        var (levels, w0, h0) = MeshletOcclusion.Pyramid(size, size);
        Assert.Equal((5, 16, 16), (levels, w0, h0));
        Assert.Equal(levels, hiz.Length);
        Assert.Equal(7f, hiz[0][0 * w0 + 1]); // the block holding (5, 3)
        Assert.Equal(5f, hiz[0][4 * w0 + 2]);
        // Every level is at least as far as the texels it covers, and the coarsest holds the farthest of all.
        for (var k = 1; k < levels; k++)
        {
            int w = Math.Max(1, w0 >> k), pw = Math.Max(1, w0 >> (k - 1)), ph = Math.Max(1, h0 >> (k - 1));
            for (var y = 0; y < ph; y++)
                for (var x = 0; x < pw; x++)
                    Assert.True(hiz[k][Math.Min(y / 2, Math.Max(1, h0 >> k) - 1) * w + Math.Min(x / 2, w - 1)] >= hiz[k - 1][y * pw + x]);
        }
        Assert.Equal(1e30f, hiz[levels - 1][0]);

        var view = RaylibMath.Load(Matrix4x4.CreateLookAt(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY));
        var projection = RaylibMath.Load(Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 2, 1f, 0.1f, 100f));
        var viewProjection = RaylibMath.Multiply(view, projection); // GLSL's matProjection * matView
        Assert.True(MeshletCulling.Occluded(new Vector3(-3, 0, -10), 0.5f, view, viewProjection, hiz, size, size), "behind the wall");
        Assert.False(MeshletCulling.Occluded(new Vector3(3, 0, -10), 0.5f, view, viewProjection, hiz, size, size), "against the sky");
        Assert.False(MeshletCulling.Occluded(new Vector3(-3, 0, -4), 0.5f, view, viewProjection, hiz, size, size), "in front of the wall");
        Assert.False(MeshletCulling.Occluded(new Vector3(-1, 0, -10), 3f, view, viewProjection, hiz, size, size), "straddling the wall's edge");
        Assert.False(MeshletCulling.Occluded(new Vector3(-30, 0, -10), 0.5f, view, viewProjection, hiz, size, size), "off screen");
        Assert.False(MeshletCulling.Occluded(new Vector3(-0.01f, 0, -0.04f), 0.03f, view, viewProjection, hiz, size, size), "at the camera");
        // Pyramid sizes: 4×4 blocks, halved down to one texel.
        Assert.Equal((7, 80, 50), MeshletOcclusion.Pyramid(320, 200));
        Assert.Equal((1, 1, 1), MeshletOcclusion.Pyramid(3, 2));
    }

    [Fact]
    public void Meshlets_are_made_only_where_a_device_draws_them()
    {
        var device = new RecordingDevice(); // a v1 device: the portable tier
        Assert.False(GpuInterop.MeshletsSupported(device));
        var settings = new MeshletRendering();
        Assert.Equal(MeshletRenderingMode.Off, settings.Mode); // opt-in (D-077 A7; B0 reports the numbers, the human decides)
        Assert.Equal(256, settings.MinTriangles);
        Assert.True(settings.OcclusionCulling);
        Assert.Equal((10f, 45f), (settings.CutDistance, settings.CutAngle));
        Assert.False(settings.GpuStatistics);
        Assert.False(settings.Enabled);
        settings.Mode = MeshletRenderingMode.Auto;
        Assert.True(settings.Enabled || MeshletRendering.SwitchedOff);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.MinTriangles = -1);
    }

    [Fact]
    public void Build_while_off_makes_meshlets_without_drawing_them()
    {
        // M23b B6: uploads make the buffers and variants, draws keep the classic path until Mode turns on (a live toggle).
        var settings = new MeshletRendering();
        Assert.False(settings.BuildWhileOff);
        Assert.False(settings.Builds);
        settings.BuildWhileOff = true;
        Assert.False(settings.Enabled);
        Assert.Equal(!MeshletRendering.SwitchedOff, settings.Builds);
        settings.Mode = MeshletRenderingMode.Auto;
        Assert.Equal(!MeshletRendering.SwitchedOff, settings.Enabled && settings.Builds);
    }
}

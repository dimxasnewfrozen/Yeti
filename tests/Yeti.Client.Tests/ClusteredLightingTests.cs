using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// docs/design/advanced-visuals.md 3.4: clustered lighting. The cluster math (logarithmic slices, the
/// clusters' view-space boxes, the sphere and cone tests, the CPU reference build), the settings and quality tiers, the
/// on/off decision, and on the <see cref="RecordingDevice"/> the per-frame upload, the per-camera build pass, the
/// bindings every lit draw gets and the view uniforms, validation-clean with SDL3's caps; with GL's caps, the uniform path
/// (no storage in the shaders, nothing bound). The GPU build itself is compared with the CPU reference on a real device in
/// Yeti.Backend.Sdl3.Tests (ClusteredLightingDeviceTests).
/// </summary>
[Collection(GpuInteropCollection.Name)]
public sealed class ClusteredLightingTests
{
    private static readonly GpuCaps Sdl3Like = new(8192, 4, TimestampQueries: false, SamplerObjects: true, FramesInFlight: 2, DebugGroups: true,
        Compute: true, StorageBuffers: true, IndirectDraws: true, Textures3D: true);

    private static readonly GpuCaps GlLike = new(16384, 8, TimestampQueries: true, SamplerObjects: true, FramesInFlight: 1, DebugGroups: true);

    private static ClusterView PerspectiveView(int x = 16, int y = 9, int z = 24, float near = 0.1f, float far = 100f) =>
        new(Matrix4x4.CreateLookAt(new Vector3(1, 2, 3), new Vector3(1, 2, -10), Vector3.UnitY), CameraView.GlPerspective(1f, 16f / 9f, near, far), near, far, x, y, z);

    private static LightData Point(Vector3 p, float range, float intensity = 1f) =>
        new() { Position = p, Range = range, Intensity = intensity, Color = new Vector3(intensity) };

    private static LightData Spot(Vector3 p, Vector3 direction, float range, float outer) =>
        new() { Position = p, Range = range, Intensity = 1f, Color = Vector3.One, Direction = Vector3.Normalize(direction), Cone = LightSelection.SpotCone(0f, outer), Spot = true };

    // ------------------------------------------------------------------ the math

    [Fact]
    public void Slices_are_logarithmic_from_the_near_plane_and_slice_0_covers_everything_nearer()
    {
        var v = PerspectiveView();
        Assert.Equal(0f, ClusterMath.SliceDepth(v, 0));
        Assert.Equal(100f, ClusterMath.SliceDepth(v, 24), 2);
        var ratio = ClusterMath.SliceDepth(v, 2) / ClusterMath.SliceDepth(v, 1);
        for (var k = 2; k < 24; k++) Assert.Equal(ratio, ClusterMath.SliceDepth(v, k + 1) / ClusterMath.SliceDepth(v, k), 3);
        Assert.Equal(MathF.Pow(1000f, 1f / 24f), ratio, 3);
        for (var k = 1; k < 24; k++)
        {
            var d = ClusterMath.SliceDepth(v, k);
            Assert.Equal(k, ClusterMath.Slice(v, d * 1.001f));
            Assert.Equal(k - 1, ClusterMath.Slice(v, d * 0.999f));
        }
        Assert.Equal(0, ClusterMath.Slice(v, 0.01f));
        Assert.Equal(0, ClusterMath.Slice(v, -5f));
        Assert.Equal(23, ClusterMath.Slice(v, 5000f));
        // A near plane under 5 cm still slices from 5 cm.
        Assert.Equal(ClusterMath.MinNear, PerspectiveView(near: 0.001f).Near);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_position_lies_in_the_box_of_the_cluster_it_maps_to(bool orthographic)
    {
        var eye = new Vector3(1, 2, 3);
        var view = Matrix4x4.CreateLookAt(eye, new Vector3(4, 0, -10), Vector3.UnitY);
        var projection = orthographic ? Matrix4x4.CreateOrthographic(30f, 20f, 0.1f, 80f) : CameraView.GlPerspective(1.1f, 1.5f, 0.3f, 80f);
        var v = new ClusterView(view, projection, 0.3f, 80f, 16, 9, 24);
        Matrix4x4.Invert(view, out var inverse);
        var forward = Vector3.Normalize(new Vector3(4, 0, -10) - eye);
        var checkedPoints = 0;
        for (var i = 0; i < 400; i++)
        {
            // Deterministic points across the view: depth 0.4..70 m, spread over the screen.
            var depth = 0.4f + (i * 37 % 400) / 400f * 70f;
            var sx = (i * 13 % 97) / 97f * 2f - 1f;
            var sy = (i * 29 % 89) / 89f * 2f - 1f;
            var clipPoint = Vector4.Transform(new Vector4(sx * 0.95f, sy * 0.95f, 0f, 1f), Inverse(projection));
            var dir = new Vector3(clipPoint.X, clipPoint.Y, clipPoint.Z) / clipPoint.W;
            var local = orthographic ? new Vector3(dir.X, dir.Y, -depth) : dir / -dir.Z * depth;
            var world = Vector3.Transform(local, inverse);
            var cluster = ClusterMath.ClusterAt(v, world, eye, forward);
            var (x, y, z) = (cluster % 16, cluster / 16 % 9, cluster / 144);
            var (min, max) = ClusterMath.Bounds(v, x, y, z);
            var p = Vector3.Transform(world, view);
            var e = 1e-4f * (1f + p.Length());
            Assert.True(p.X >= min.X - e && p.Y >= min.Y - e && p.Z >= min.Z - e && p.X <= max.X + e && p.Y <= max.Y + e && p.Z <= max.Z + e,
                $"{world} -> cluster ({x}, {y}, {z}) [{min} .. {max}], view {p}");
            checkedPoints++;
        }
        Assert.Equal(400, checkedPoints);

        static Matrix4x4 Inverse(Matrix4x4 m) => Matrix4x4.Invert(m, out var i) ? i : Matrix4x4.Identity;
    }

    [Fact]
    public void A_sphere_touches_a_box_when_its_closest_point_is_in_range()
    {
        Vector3 min = new(-1), max = new(1);
        Assert.True(ClusterMath.SphereIntersectsBox(Vector3.Zero, 0.1f, min, max)); // inside
        Assert.True(ClusterMath.SphereIntersectsBox(new Vector3(2, 0, 0), 1f, min, max)); // touching a face
        Assert.False(ClusterMath.SphereIntersectsBox(new Vector3(2.01f, 0, 0), 1f, min, max));
        Assert.True(ClusterMath.SphereIntersectsBox(new Vector3(2, 2, 0), 1.42f, min, max)); // an edge
        Assert.False(ClusterMath.SphereIntersectsBox(new Vector3(2, 2, 2), 1.7f, min, max)); // a corner, √3 away
        Assert.True(ClusterMath.SphereIntersectsBox(new Vector3(2, 2, 2), 1.74f, min, max));
    }

    [Fact]
    public void A_cone_misses_spheres_beside_it_beyond_its_range_and_behind_it()
    {
        var down = -Vector3.UnitY;
        var cos30 = MathF.Cos(MathF.PI / 6f);
        Assert.True(ClusterMath.ConeIntersectsSphere(Vector3.Zero, down, 10f, cos30, new Vector3(0, -5, 0), 0.5f)); // on the axis
        Assert.True(ClusterMath.ConeIntersectsSphere(Vector3.Zero, down, 10f, cos30, new Vector3(2.5f, -5, 0), 0.5f)); // inside the 30° side
        Assert.False(ClusterMath.ConeIntersectsSphere(Vector3.Zero, down, 10f, cos30, new Vector3(5f, -5, 0), 0.5f)); // 45° off the axis
        Assert.False(ClusterMath.ConeIntersectsSphere(Vector3.Zero, down, 10f, cos30, new Vector3(0, -11, 0), 0.5f)); // past the range
        Assert.False(ClusterMath.ConeIntersectsSphere(Vector3.Zero, down, 10f, cos30, new Vector3(0, 1, 0), 0.5f)); // behind
        Assert.True(ClusterMath.ConeIntersectsSphere(Vector3.Zero, down, 10f, cos30, new Vector3(0, 0.4f, 0), 0.5f)); // around the apex
    }

    [Fact]
    public void The_cpu_reference_lists_a_light_in_the_clusters_it_reaches_capped_per_cluster_but_counted_in_full()
    {
        var v = PerspectiveView(8, 4, 8, 0.5f, 50f);
        var eye = new Vector3(1, 2, 3);
        var forward = -Vector3.UnitZ;
        LightData[] lights =
        [
            Point(new Vector3(1, 2, -5), 1f), Point(new Vector3(1.2f, 2, -5), 1f), Point(new Vector3(1, 2.2f, -5), 1f),
            Spot(new Vector3(1, 6, -20), -Vector3.UnitY, 8f, 20f),
        ];
        var counts = new uint[v.Count];
        var indices = new uint[v.Count * 2];
        ClusterMath.Assign(v, lights, 2, counts, indices);
        var at = ClusterMath.ClusterAt(v, new Vector3(1.1f, 2.1f, -5), eye, forward);
        Assert.Equal(3u, counts[at]); // all three points reach it
        Assert.Equal([0u, 1u], indices.AsSpan(at * 2, 2).ToArray()); // the first two (the strongest, in upload order)
        var lit = ClusterMath.ClusterAt(v, new Vector3(1, 0.5f, -20), eye, forward); // under the spot light
        Assert.Equal(3u, indices[lit * 2]);
        var corner = ClusterMath.Index(v, 0, 0, 7); // far away at the bottom left
        Assert.Equal(0u, counts[corner]);
        // A light behind the camera reaches nothing.
        ClusterMath.Assign(v, [Point(new Vector3(1, 2, 30), 5f)], 2, counts, indices);
        Assert.All(counts, c => Assert.Equal(0u, c));
    }

    // ------------------------------------------------------------------ settings and tiers

    [Fact]
    public void The_settings_default_to_auto_a_16_by_9_by_24_grid_1024_lights_and_128_per_cluster()
    {
        var c = new ClusteredLighting();
        Assert.Equal((ClusteredLightingMode.Auto, 16, 9, 24, 1024, 128, false, 32),
            (c.Mode, c.TilesX, c.TilesY, c.Slices, c.MaxLights, c.MaxLightsPerCluster, c.DebugHeatmap, c.HeatmapMaxLights));
        Assert.Equal(ClusteredLightingMode.Off, default(ClusteredLighting).Mode);
        Assert.Equal(ClusteredLightingMode.Auto, new Lighting().Clustered.Mode);

        var clamped = new ClusteredLighting { TilesX = 0, TilesY = 500, Slices = 64, MaxLights = 1 << 20, MaxLightsPerCluster = -3, HeatmapMaxLights = 0 }.Clamped();
        Assert.Equal((1, 64, 64, ClusteredLighting.MaxLightCapacity, 1, 1), (clamped.TilesX, clamped.TilesY, clamped.Slices, clamped.MaxLights, clamped.MaxLightsPerCluster, clamped.HeatmapMaxLights));
        var big = new ClusteredLighting { TilesX = 64, TilesY = 64, Slices = 64 }.Clamped();
        Assert.Equal(ClusteredLighting.MaxClusters, big.TilesX * big.TilesY * big.Slices); // the slices give way
    }

    [Fact]
    public void High_and_ultra_light_from_clusters_and_low_and_medium_keep_the_uniform_arrays()
    {
        var tiers = new QualityTiers();
        Assert.Equal([false, false, true, true], tiers.Tiers.Select(t => t.ClusteredLighting));
        var quality = new RenderQuality();
        Assert.True(quality.ClusteredLighting);
        quality.Apply(tiers.Find("Low")!);
        Assert.False(quality.ClusteredLighting);
        quality.Apply(tiers.Find("Ultra")!);
        Assert.True(quality.ClusteredLighting);
        quality.Apply(tiers.Find("Medium")!);
        quality.Reset();
        Assert.True(quality.ClusteredLighting);
    }

    [Fact]
    public void On_warns_once_where_the_device_cant_and_auto_follows_the_tier_quietly()
    {
        var warnings = new List<string>();
        var warned = false;
        Assert.False(Renderer3D.DecideClusters(ClusteredLightingMode.Off, true, true, false, ref warned, warnings.Add));
        Assert.True(Renderer3D.DecideClusters(ClusteredLightingMode.Auto, true, true, false, ref warned, warnings.Add));
        Assert.False(Renderer3D.DecideClusters(ClusteredLightingMode.Auto, false, true, false, ref warned, warnings.Add)); // Low, Medium
        Assert.True(Renderer3D.DecideClusters(ClusteredLightingMode.On, false, true, false, ref warned, warnings.Add)); // On ignores the tier
        Assert.False(Renderer3D.DecideClusters(ClusteredLightingMode.Auto, true, false, false, ref warned, warnings.Add)); // GL: quiet
        Assert.Empty(warnings);
        Assert.False(Renderer3D.DecideClusters(ClusteredLightingMode.On, true, false, false, ref warned, warnings.Add)); // GL: one warning
        Assert.False(Renderer3D.DecideClusters(ClusteredLightingMode.On, true, false, false, ref warned, warnings.Add));
        Assert.Contains("the raylib backend has none", Assert.Single(warnings), StringComparison.Ordinal);
        var failedWarned = false;
        Assert.False(Renderer3D.DecideClusters(ClusteredLightingMode.On, true, false, true, ref failedWarned, warnings.Add)); // the kernel's failure was logged
        Assert.Single(warnings);
    }

    // ------------------------------------------------------------------ the device

    private const string Vertex = """
        #version 330
        in vec3 vertexPosition;
        in vec3 vertexNormal;
        uniform mat4 mvp;
        out vec3 fragPosition;
        out vec3 fragNormal;
        void main() { fragPosition = vertexPosition; fragNormal = vertexNormal; gl_Position = mvp * vec4(vertexPosition, 1.0); }
        """;

    private const string Fragment = """
        #version 330
        #include "yeti_lighting.glsl"
        in vec3 fragPosition;
        in vec3 fragNormal;
        out vec4 finalColor;
        void main() { finalColor = vec4(yetiFog(yetiLight(vec3(0.8), fragPosition, yetiFacingNormal(fragNormal)), fragPosition), 1.0); }
        """;

    private static readonly RectI Target = new(0, 0, 64, 64);

    private static CameraView Camera() => new()
    {
        Position = new Vector3(0, 2, 6), Forward = -Vector3.UnitZ, Up = Vector3.UnitY, Near = 0.1f, Far = 200f, Is3D = true,
        View = Matrix4x4.CreateLookAt(new Vector3(0, 2, 6), new Vector3(0, 2, -6), Vector3.UnitY),
        Projection = CameraView.GlPerspective(1f, 1f, 0.1f, 200f),
    };

    private static MeshGpu Mesh(RecordingDevice device)
    {
        var mesh = new MeshGpu { VertexCount = 4, IndexCount = 6, IndexFormat = IndexFormat.UInt16 };
        mesh.Streams[0] = device.CreateBuffer(new BufferDesc(4 * 12, BufferUsage.Vertex));
        mesh.Streams[2] = device.CreateBuffer(new BufferDesc(4 * 12, BufferUsage.Vertex));
        mesh.Indices = device.CreateBuffer(new BufferDesc(12, BufferUsage.Index));
        return mesh;
    }

    [Fact]
    public void Lit_programs_read_the_three_cluster_buffers_with_sdl3s_caps_and_none_with_gls()
    {
        var defines = new Lighting().FreezeDefines();
        using (var sdl3 = new RecordingDevice { Caps = Sdl3Like })
        {
            var program = GpuProgram.Compile(sdl3, LitShader.ReadResource("lit.vert"), LitShader.ReadResource("lit.frag"), defines, "lit", out var log)
                ?? throw new InvalidOperationException(log);
            Assert.Equal([ClusteredLights.SlotLights, ClusteredLights.SlotCells, ClusteredLights.SlotIndices],
                program.Reflection.Storage.Select(s => s.Slot).Order());
            Assert.All(program.Reflection.Storage, s => Assert.False(s.Writable || s.Texture));
            Assert.True(program.Find("yetiClustered") >= 0);
        }
        using (var gl = new RecordingDevice { Caps = GlLike })
        {
            var program = GpuProgram.Compile(gl, LitShader.ReadResource("lit.vert"), LitShader.ReadResource("lit.frag"), defines, "lit", out var log)
                ?? throw new InvalidOperationException(log);
            Assert.Empty(program.Reflection.Storage);
            Assert.True(program.Find("yetiClustered") < 0);
        }
        // GL's source: the include expands to nothing, so GLSL 330 never sees a storage block (and the light arrays stay).
        var glsl = LitShader.Preprocess(LitShader.ReadResource("lit.frag"), defines);
        Assert.DoesNotContain(" buffer ", glsl, StringComparison.Ordinal);
        Assert.DoesNotContain("#extension", glsl, StringComparison.Ordinal);
        Assert.Contains("uniform vec3 pointPosition[MAX_POINT];", glsl, StringComparison.Ordinal);
    }

    [Fact]
    public void A_frame_uploads_the_lights_once_builds_each_camera_in_its_own_pass_and_every_lit_draw_reads_the_clusters()
    {
        using var device = new RecordingDevice { Caps = Sdl3Like };
        GpuInterop.Attach(device);
        try
        {
            var lighting = new Lighting();
            var clusters = new ClusteredLights { DeviceSource = () => device, Warning = m => Assert.Fail(m) };
            var program = GpuProgram.Compile(device, Vertex, Fragment, lighting.FreezeDefines(), "clustered", out var log) ?? throw new InvalidOperationException(log);
            var shader = new LitShader(lighting, null!, null!, new Time(1.0 / 60), new Instancing(), new RenderStats());
            var mesh = Mesh(device);
            var draws = new MeshDraw();
            var points = new[] { Point(new Vector3(0, 1, 0), 4f, 1f), Point(new Vector3(3, 1, -4), 5f, 3f), Point(new Vector3(-50, 1, -80), 2f, 0.1f) };
            var spots = new[] { Spot(new Vector3(0, 5, -3), -Vector3.UnitY, 10f, 30f) };
            var settings = new ClusteredLighting { MaxLights = 3 };
            var camera = Camera();

            var start = device.Commands.Count;
            var cmd = device.BeginFrame(64, 64)!;
            Assert.True(clusters.Upload(cmd, settings, points, spots, camera.Position));
            Assert.Equal(3, clusters.LightCount);
            Assert.Equal(-1, clusters.PointSlot(2)); // the weakest, farthest light is left out
            Assert.Equal(0, clusters.PointSlot(1)); // the brightest leads
            for (var c = 0; c < 2; c++) // two cameras: one upload, two builds
            {
                var view = ClusteredLights.ViewOf(clusters.Settings, camera);
                Assert.True(clusters.Build(cmd, view, [clusters.SpotSlot(0)], [], 0.5f));
                var state = ViewState.Create(camera.View, camera.Projection, false, device.Conventions, Target, null);
                Assert.True(draws.BeginCamera(device, default, default, Target, state, true, Color.Black));
                var (lights, cells, indices) = clusters.Bindings(active: true);
                draws.SetClusters(lights, cells, indices);
                shader.BeginView(camera.Position, camera.Forward, Vector3.One, [], [], 0, [], [], [], 0, [], [], [], [], [], 0, null, -1, null, null, false);
                shader.SetClusters(true);
                draws.Draw(mesh, shader.Use(program).Program, Matrix4x4.Identity, Color.White, [], twoSided: false);
                draws.EndCamera();
            }
            device.EndFrame(cmd);
            Assert.Equal(2, clusters.Builds);

            var frame = device.Commands.Skip(start).ToList();
            var upload = Assert.Single(frame, c => c.Kind == RecordedKind.UpdateBuffer);
            Assert.Equal((clusters.Buffers.Lights.Value, 3 * ClusteredLights.LightStride), (upload.Handle, upload.Size));
            var builds = frame.Where(c => c.Kind == RecordedKind.BeginComputePass).ToList();
            Assert.Equal(["light clusters", "light clusters"], builds.Select(b => b.Text));
            Assert.All(builds, b => Assert.Equal([(ClusteredLights.KernelCells, clusters.Buffers.Cells), (ClusteredLights.KernelIndices, clusters.Buffers.Indices)],
                b.Storage.Select(s => (s.Slot, s.Buffer))));
            Assert.All(frame.Where(c => c.Kind == RecordedKind.Dispatch), d => Assert.Equal((16 * 9 * 24 + 63) / 64, d.Counts.Count));
            // Each camera section binds the clusters at 13..15 before its draw, and the view uniforms say clustered.
            var sectionBinds = frame.Where(c => c.Kind == RecordedKind.BindStorage && c.Storage.Any(s => s.Slot == ClusteredLights.SlotCells)).ToList();
            Assert.Equal(2, sectionBinds.Count);
            Assert.All(sectionBinds, b => Assert.Equal([clusters.Buffers.Lights, clusters.Buffers.Cells, clusters.Buffers.Indices], b.Storage.Select(s => s.Buffer)));
            var push = frame.First(c => c.Kind == RecordedKind.PushUniforms && c.Handle == program.Handle.Value);
            var flag = program.Reflection.Members[program.Find("yetiClustered")];
            Assert.Equal(1, MemoryMarshal.Read<int>(push.Uniforms.AsSpan(flag.Offset, 4)));
            Assert.Equal(ClusteredLights.HeaderBytes + 16 * 9 * 24 * 8, device.ReadBufferForTests(clusters.Buffers.Cells, 0, ClusteredLights.HeaderBytes + 16 * 9 * 24 * 8).Length); // the view header, then the cells
            Assert.Empty(device.Validate());

            // Off: placeholders are bound (the program still reads three buffers) and the grid's w is 0.
            start = device.Commands.Count;
            cmd = device.BeginFrame(64, 64)!;
            var state2 = ViewState.Create(camera.View, camera.Projection, false, device.Conventions, Target, null);
            Assert.True(draws.BeginCamera(device, default, default, Target, state2, true, Color.Black));
            var off = clusters.Bindings(active: false);
            Assert.Equal(off.Lights, off.Cells);
            Assert.NotEqual(clusters.Buffers.Cells, off.Cells);
            draws.SetClusters(off.Lights, off.Cells, off.Indices);
            shader.BeginView(camera.Position, camera.Forward, Vector3.One, [], [], 0, [], [], [], 0, [], [], [], [], [], 0, null, -1, null, null, false);
            shader.SetClusters(false);
            draws.Draw(mesh, shader.Use(program).Program, Matrix4x4.Identity, Color.White, [], twoSided: false);
            draws.EndCamera();
            device.EndFrame(cmd);
            push = device.Commands.Skip(start).First(c => c.Kind == RecordedKind.PushUniforms && c.Handle == program.Handle.Value);
            Assert.Equal(0, MemoryMarshal.Read<int>(push.Uniforms.AsSpan(flag.Offset, 4)));
            Assert.DoesNotContain(device.Commands.Skip(start), c => c.Kind == RecordedKind.BeginComputePass);
            Assert.Empty(device.Validate());
            clusters.Unload();
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    [Fact]
    public void With_gls_caps_nothing_is_built_or_bound_and_the_frame_validates()
    {
        using var device = new RecordingDevice { Caps = GlLike };
        GpuInterop.Attach(device);
        try
        {
            var lighting = new Lighting();
            var clusters = new ClusteredLights { DeviceSource = () => device, Warning = m => Assert.Fail(m) };
            Assert.False(clusters.HasCompute);
            Assert.False(clusters.Available);
            var program = GpuProgram.Compile(device, Vertex, Fragment, lighting.FreezeDefines(), "uniform path", out var log) ?? throw new InvalidOperationException(log);
            var mesh = Mesh(device);
            var draws = new MeshDraw();
            var camera = Camera();
            var cmd = device.BeginFrame(64, 64)!;
            Assert.False(clusters.Upload(cmd, new ClusteredLighting(), [Point(Vector3.Zero, 3f)], [], camera.Position));
            Assert.Equal(default, clusters.Bindings(active: true));
            var state = ViewState.Create(camera.View, camera.Projection, false, device.Conventions, Target, null);
            Assert.True(draws.BeginCamera(device, default, default, Target, state, true, Color.Black));
            draws.SetClusters(default, default, default);
            draws.Draw(mesh, program, Matrix4x4.Identity, Color.White, [], twoSided: false);
            draws.EndCamera();
            device.EndFrame(cmd);
            Assert.DoesNotContain(device.Commands, c => c.Kind is RecordedKind.BindStorage or RecordedKind.BeginComputePass);
            Assert.Empty(device.Validate());
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    [Fact]
    public void A_light_record_is_64_bytes_with_the_spot_cone_and_direction()
    {
        var record = new float[ClusteredLights.LightFloats];
        var spot = Spot(new Vector3(1, 2, 3), new Vector3(0, -1, 0), 7f, 30f) with { Color = new Vector3(0.5f, 0.25f, 1f) };
        ClusteredLights.Write(record, spot, spot: true);
        Assert.Equal([1f, 2f, 3f, 7f, 0.5f, 0.25f, 1f, 1f, 0f, -1f, 0f, spot.Cone.X, spot.Cone.Y, 0f, 0f, 0f], record);
        ClusteredLights.Write(record, Point(new Vector3(4, 5, 6), 2f), spot: false);
        Assert.Equal([4f, 5f, 6f, 2f, 1f, 1f, 1f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f], record);
        Assert.Equal(64, ClusteredLights.LightStride);
    }
}

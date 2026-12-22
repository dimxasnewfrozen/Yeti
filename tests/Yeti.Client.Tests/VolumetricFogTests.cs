using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// docs/design/advanced-visuals.md 3.7: volumetric fog. The froxel math (the logarithmic slicing, screen
/// and slice coordinates to and from the world), the Henyey-Greenstein phase and the front-to-back integration against
/// closed forms, the settings and quality tiers, the on/off decision, the volume records, and on the
/// <see cref="RecordingDevice"/> the per-frame upload, the three passes per camera, the temporal history and the bindings
/// every lit draw gets, validation-clean with SDL3's caps; with GL's caps, the distance fog (nothing in the shaders,
/// nothing bound). The GPU result itself is checked on a real device in Yeti.Backend.Sdl3.Tests (VolumetricFogDeviceTests).
/// </summary>
[Collection(GpuInteropCollection.Name)]
public sealed class VolumetricFogTests
{
    private static readonly GpuCaps Sdl3Like = new(8192, 4, TimestampQueries: false, SamplerObjects: true, FramesInFlight: 2, DebugGroups: true,
        Compute: true, StorageBuffers: true, IndirectDraws: true, Textures3D: true, StorageTextures3D: true);

    private static readonly GpuCaps GlLike = new(16384, 8, TimestampQueries: true, SamplerObjects: true, FramesInFlight: 1, DebugGroups: true);

    private static CameraView Camera(Vector3? at = null, Vector3? forward = null)
    {
        var eye = at ?? new Vector3(0, 2, 6);
        var f = Vector3.Normalize(forward ?? -Vector3.UnitZ);
        return new CameraView
        {
            Position = eye, Forward = f, Up = Vector3.UnitY, Near = 0.1f, Far = 200f, Is3D = true,
            View = Matrix4x4.CreateLookAt(eye, eye + f, Vector3.UnitY),
            Projection = CameraView.GlPerspective(1f, 16f / 9f, 0.1f, 200f),
        };
    }

    private static FroxelView View(int x = 16, int y = 9, int z = 32, float near = 1f, float far = 100f)
    {
        var c = Camera();
        return new FroxelView(c.View, c.Projection, c.Position, c.Forward, near, far, x, y, z);
    }

    // ------------------------------------------------------------------ the math

    [Fact]
    public void Slice_boundaries_are_the_clusters_logarithmic_slicing_from_the_first_slice_depth_to_the_distance()
    {
        var v = View();
        Assert.Equal(0f, FroxelMath.BoundaryDepth(v, 0));
        Assert.Equal(100f, FroxelMath.BoundaryDepth(v, 32), 2);
        Assert.Equal(32f / MathF.Log(100f), v.SliceScale, 4);
        var ratio = FroxelMath.BoundaryDepth(v, 2) / FroxelMath.BoundaryDepth(v, 1);
        Assert.Equal(MathF.Pow(100f, 1f / 32f), ratio, 4);
        for (var k = 1; k < 32; k++) Assert.Equal(ratio, FroxelMath.BoundaryDepth(v, k + 1) / FroxelMath.BoundaryDepth(v, k), 3);
        // The slice coordinate inverts the boundaries, and is linear in depth inside slice 0.
        for (var w = 0f; w <= 32f; w += 0.25f) Assert.Equal(w, FroxelMath.SliceCoordinate(v, FroxelMath.BoundaryDepth(v, w)), 3);
        Assert.Equal(0.5f, FroxelMath.SliceCoordinate(v, v.FirstBoundary * 0.5f), 5);
        Assert.Equal(0f, FroxelMath.SliceCoordinate(v, -3f));
        // The same slicing the light clusters use, with the fog's own start and end.
        var cluster = new ClusterView(Camera().View, Camera().Projection, 1f, 100f, 16, 9, 32);
        for (var k = 1; k <= 32; k++) Assert.Equal(ClusterMath.SliceDepth(cluster, k), FroxelMath.BoundaryDepth(v, k), 3);
    }

    [Fact]
    public void A_froxel_coordinate_maps_to_the_world_and_back()
    {
        var c = Camera(new Vector3(3, 5, -2), new Vector3(0.4f, -0.2f, -1f));
        var v = new FroxelView(c.View, c.Projection, c.Position, c.Forward, 0.5f, 80f, 20, 12, 40);
        for (var i = 0; i < 200; i++)
        {
            var u = 0.02f + (i * 37 % 97) / 97f * 0.96f;
            var vv = 0.02f + (i * 53 % 89) / 89f * 0.96f;
            var w = 0.1f + (i * 13 % 160) / 160f * 39.9f; // not the eye itself (depth 0)
            var world = FroxelMath.World(v, u, vv, w);
            Assert.Equal(FroxelMath.BoundaryDepth(v, w), FroxelMath.Depth(v, world), 3);
            var uvw = FroxelMath.Uvw(v, world);
            Assert.Equal(u, uvw.X, 1e-3f);
            Assert.Equal(vv, uvw.Y, 1e-3f);
            Assert.Equal(w / 40f, uvw.Z, 1e-3f);
        }
        // Along the forward axis a meter of depth is a meter of ray; at the edges more.
        var (a, b) = FroxelMath.Ray(v, 0.5f, 0.5f);
        Assert.Equal(1f, FroxelMath.RayLengthPerDepth(v, a, b), 3);
        var (ea, eb) = FroxelMath.Ray(v, 0f, 0.5f);
        Assert.True(FroxelMath.RayLengthPerDepth(v, ea, eb) > 1.05f);
    }

    [Fact]
    public void The_henyey_greenstein_phase_matches_reference_values_and_integrates_to_one()
    {
        Assert.Equal(1f / (4f * MathF.PI), FroxelMath.HenyeyGreenstein(0f, 0.3f), 6);
        // g = 0.5: (1 - g²) / (4π (1 + g² ∓ 2g)^1.5) forward and back.
        Assert.Equal(0.75f / (4f * MathF.PI * 0.125f), FroxelMath.HenyeyGreenstein(0.5f, 1f), 4);
        Assert.Equal(0.75f / (4f * MathF.PI * MathF.Pow(2.25f, 1.5f)), FroxelMath.HenyeyGreenstein(0.5f, -1f), 5);
        Assert.True(FroxelMath.HenyeyGreenstein(-0.6f, -1f) > FroxelMath.HenyeyGreenstein(-0.6f, 1f)); // negative: back scattering
        foreach (var g in (float[])[-0.6f, 0f, 0.3f, 0.6f, 0.8f])
        {
            // ∫ p dω = 2π ∫ p(μ) dμ over μ in -1..1 (midpoint rule).
            const int n = 20_000;
            var sum = 0.0;
            for (var i = 0; i < n; i++) sum += FroxelMath.HenyeyGreenstein(g, -1f + (i + 0.5f) * 2f / n);
            Assert.Equal(1.0, sum * 2.0 / n * 2.0 * Math.PI, 2);
        }
    }

    [Fact]
    public void Homogeneous_fog_integrates_to_the_closed_form_transmittance_and_in_scattered_light()
    {
        // σ = 0.05 /m everywhere, in-scattered light S per meter: T(L) = exp(-σL), light(L) = S/σ (1 - T(L)).
        const float sigma = 0.05f;
        var s = new Vector3(0.02f, 0.01f, 0.005f);
        var v = View(z: 24);
        var scatter = new Vector3[24];
        var extinction = new float[24];
        var lengths = new float[24];
        for (var z = 0; z < 24; z++)
        {
            scatter[z] = s;
            extinction[z] = sigma;
            lengths[z] = FroxelMath.BoundaryDepth(v, z + 1) - FroxelMath.BoundaryDepth(v, z);
        }
        var light = new Vector3[24];
        var transmittance = new float[24];
        FroxelMath.Integrate(scatter, extinction, lengths, light, transmittance);
        for (var z = 0; z < 24; z++)
        {
            var depth = FroxelMath.BoundaryDepth(v, z + 1);
            var t = MathF.Exp(-sigma * depth);
            Assert.Equal(t, transmittance[z], 5);
            Assert.Equal(s.X / sigma * (1f - t), light[z].X, 5);
            Assert.Equal(s.Z / sigma * (1f - t), light[z].Z, 5);
        }
        // No extinction: the light just adds up, nothing is dimmed.
        var l = Vector3.Zero;
        var tr = 1f;
        FroxelMath.Step(ref l, ref tr, new Vector3(0.1f), 0f, 3f);
        Assert.Equal((new Vector3(0.3f), 1f), (l, tr));
    }

    [Fact]
    public void Height_fog_is_full_below_the_base_and_thins_exponentially_above()
    {
        var s = new VolumetricFog { Density = 0.04f, HeightFalloff = 0.2f, BaseHeight = 5f };
        Assert.Equal(0.04f, FroxelMath.HeightDensity(s, -10f));
        Assert.Equal(0.04f, FroxelMath.HeightDensity(s, 5f));
        Assert.Equal(0.04f * MathF.Exp(-2f), FroxelMath.HeightDensity(s, 15f), 6);
        Assert.Equal(0.04f, FroxelMath.HeightDensity(s with { HeightFalloff = 0f }, 500f));
    }

    [Fact]
    public void The_jitter_is_zero_without_temporal_and_a_halton_offset_inside_the_froxel_with_it()
    {
        Assert.Equal(Vector3.Zero, FroxelMath.Jitter(5, temporal: false));
        var seen = new HashSet<Vector3>();
        for (var f = 0; f < 16; f++)
        {
            var j = FroxelMath.Jitter(f, temporal: true);
            Assert.InRange(j.X, -0.5f, 0.5f);
            Assert.InRange(j.Y, -0.5f, 0.5f);
            Assert.InRange(j.Z, -0.5f, 0.5f);
            seen.Add(j);
        }
        Assert.Equal(16, seen.Count);
        Assert.Equal(FroxelMath.Jitter(3, true), FroxelMath.Jitter(19, true)); // a 16-frame cycle
    }

    // ------------------------------------------------------------------ settings, tiers, decisions

    [Fact]
    public void The_settings_default_to_off_and_a_160_by_90_by_64_grid_and_clamp_to_their_ranges()
    {
        var f = new VolumetricFog();
        Assert.Equal((VolumetricFogMode.Off, VolumetricFogResolution.Auto, 160, 90, 64, 120f, 1f), (f.Mode, f.Resolution, f.TilesX, f.TilesY, f.Slices, f.Distance, f.FirstSliceDepth));
        Assert.Equal((0.02f, 0.1f, 0.6f, 0.9f, 64, true), (f.Density, f.HeightFalloff, f.Anisotropy, f.TemporalBlend, f.MaxVolumes, f.Shadows));
        Assert.Equal(VolumetricFogMode.Off, default(VolumetricFog).Mode);
        Assert.Equal(VolumetricFogMode.Off, new Lighting().VolumetricFog.Mode);
        Assert.Equal((160, 90, 64), f.Grid(full: true));
        Assert.Equal((80, 45, 64), f.Grid(full: false));

        var c = new VolumetricFog { TilesX = 0, TilesY = 999, Slices = 256, Anisotropy = 2f, TemporalBlend = 1f, Density = float.NaN, Distance = 0f, MaxVolumes = -1 }.Clamped();
        Assert.Equal((1, 256, 256), (c.TilesX, c.TilesY, c.Slices));
        Assert.Equal((0.95f, 0.98f, 0.02f, 1f, 0), (c.Anisotropy, c.TemporalBlend, c.Density, c.Distance, c.MaxVolumes));
        Assert.True(c.FirstSliceDepth <= c.Distance * 0.5f);
        var big = new VolumetricFog { TilesX = 256, TilesY = 256, Slices = 256 }.Clamped();
        Assert.True((long)big.TilesX * big.TilesY * big.Slices <= VolumetricFog.MaxFroxels);
        Assert.Equal(64, big.Slices); // the slices give way
    }

    [Fact]
    public void High_runs_half_resolution_ultra_full_and_low_and_medium_keep_the_distance_fog()
    {
        var tiers = new QualityTiers();
        Assert.Equal([false, false, true, true], tiers.Tiers.Select(t => t.VolumetricFog));
        Assert.Equal([false, false, false, true], tiers.Tiers.Select(t => t.VolumetricFogFullResolution));
        var quality = new RenderQuality();
        Assert.True(quality.VolumetricFog);
        Assert.False(quality.VolumetricFogFullResolution);
        quality.Apply(tiers.Find("Ultra")!);
        Assert.True(Renderer3D.FogFullResolution(VolumetricFogResolution.Auto, quality));
        quality.Apply(tiers.Find("High")!);
        Assert.False(Renderer3D.FogFullResolution(VolumetricFogResolution.Auto, quality));
        Assert.True(Renderer3D.FogFullResolution(VolumetricFogResolution.Full, quality)); // the game's choice wins
        quality.Apply(tiers.Find("Low")!);
        Assert.False(quality.VolumetricFog);
        Assert.False(Renderer3D.FogFullResolution(VolumetricFogResolution.Half, null));
        quality.Reset();
        Assert.True(quality.VolumetricFog);
        Assert.False(quality.VolumetricFogFullResolution);
    }

    [Fact]
    public void On_warns_once_where_the_device_cant_and_auto_follows_the_tier_quietly()
    {
        var warnings = new List<string>();
        var warned = false;
        Assert.False(Renderer3D.DecideFog(VolumetricFogMode.Off, true, true, false, ref warned, warnings.Add));
        Assert.True(Renderer3D.DecideFog(VolumetricFogMode.Auto, true, true, false, ref warned, warnings.Add));
        Assert.False(Renderer3D.DecideFog(VolumetricFogMode.Auto, false, true, false, ref warned, warnings.Add)); // Low, Medium
        Assert.True(Renderer3D.DecideFog(VolumetricFogMode.On, false, true, false, ref warned, warnings.Add)); // On ignores the tier
        Assert.False(Renderer3D.DecideFog(VolumetricFogMode.Auto, true, false, false, ref warned, warnings.Add)); // GL: quiet
        Assert.Empty(warnings);
        Assert.False(Renderer3D.DecideFog(VolumetricFogMode.On, true, false, false, ref warned, warnings.Add)); // GL: one warning
        Assert.False(Renderer3D.DecideFog(VolumetricFogMode.On, true, false, false, ref warned, warnings.Add));
        Assert.Contains("the raylib backend has none", Assert.Single(warnings), StringComparison.Ordinal);
        Assert.False(FroxelFog.Supported(Sdl3Like with { StorageTextures3D = false })); // Metal without 3D storage writes
        Assert.True(FroxelFog.Supported(Sdl3Like));
        Assert.False(FroxelFog.Supported(GlLike));
    }

    [Fact]
    public void A_volume_record_is_its_inverse_matrix_density_falloff_shape_and_linear_colours()
    {
        var world = Matrix4x4.CreateScale(4f, 2f, 8f) * Matrix4x4.CreateTranslation(10f, 1f, -3f);
        var volume = new FogVolume { Shape = FogVolumeShape.Sphere, Density = 0.3f, EdgeFalloff = 2f, Albedo = Color.White, Emission = new Color(255, 0, 0), EmissionIntensity = 3f };
        var f = new float[FroxelFog.VolumeFloats];
        FroxelFog.Write(f, new FogVolumeSource(world, volume));
        var inverse = MemoryMarshal.Read<Matrix4x4>(MemoryMarshal.AsBytes(f.AsSpan(0, 16)));
        // The world centre maps to the shape's centre, and a corner of the box to its unit corner.
        Assert.Equal(Vector3.Zero, Vector3.Transform(new Vector3(10f, 1f, -3f), inverse));
        Assert.Equal(new Vector3(0.5f), Vector3.Transform(new Vector3(12f, 2f, 1f), inverse));
        Assert.Equal([0.3f, 1f, 1f, 0f, 1f, 1f, 1f, 0f, 3f, 0f, 0f, 0f], f.AsSpan(16).ToArray());
        Assert.Equal(112, FroxelFog.VolumeStride);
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

    private static MeshGpu Mesh(RecordingDevice device)
    {
        var mesh = new MeshGpu { VertexCount = 4, IndexCount = 6, IndexFormat = IndexFormat.UInt16 };
        mesh.Streams[0] = device.CreateBuffer(new BufferDesc(4 * 12, BufferUsage.Vertex));
        mesh.Streams[2] = device.CreateBuffer(new BufferDesc(4 * 12, BufferUsage.Vertex));
        mesh.Indices = device.CreateBuffer(new BufferDesc(12, BufferUsage.Index));
        return mesh;
    }

    [Fact]
    public void Lit_programs_and_the_sky_read_the_fog_header_and_volume_with_3d_storage_and_none_without()
    {
        var defines = new Lighting().FreezeDefines();
        using (var sdl3 = new RecordingDevice { Caps = Sdl3Like })
        {
            var lit = GpuProgram.Compile(sdl3, LitShader.ReadResource("lit.vert"), LitShader.ReadResource("lit.frag"), defines, "lit", out var log)
                ?? throw new InvalidOperationException(log);
            Assert.Contains(lit.Reflection.Storage, s => s is { Slot: FroxelFog.SlotHeader, Texture: false, Writable: false });
            Assert.Contains(lit.Reflection.Storage, s => s is { Slot: FroxelFog.SlotVolume, Texture: true, Writable: false });
            var sky = GpuProgram.Compile(sdl3, LitShader.ReadResource("sky.vert"), LitShader.ReadResource("sky.frag"), "", "sky", out log)
                ?? throw new InvalidOperationException(log);
            Assert.Equal(2, sky.Reflection.Storage.Count);
        }
        using (var metal = new RecordingDevice { Caps = Sdl3Like with { StorageTextures3D = false } })
        {
            // Without 3D storage writes the include is empty: the clusters stay, the fog doesn't come.
            var lit = GpuProgram.Compile(metal, LitShader.ReadResource("lit.vert"), LitShader.ReadResource("lit.frag"), defines, "lit", out var log)
                ?? throw new InvalidOperationException(log);
            Assert.DoesNotContain(lit.Reflection.Storage, s => s.Slot == FroxelFog.SlotHeader);
            Assert.Equal(3, lit.Reflection.Storage.Count);
        }
        using (var gl = new RecordingDevice { Caps = GlLike })
        {
            var lit = GpuProgram.Compile(gl, LitShader.ReadResource("lit.vert"), LitShader.ReadResource("lit.frag"), defines, "lit", out var log)
                ?? throw new InvalidOperationException(log);
            Assert.Empty(lit.Reflection.Storage);
        }
        // GL's source: GLSL 330 never sees an image or a storage block, and the distance fog stays.
        var glsl = LitShader.Preprocess(LitShader.ReadResource("lit.frag"), defines);
        Assert.DoesNotContain("image3D", glsl, StringComparison.Ordinal);
        Assert.Contains("uniform int fogEnabled;", glsl, StringComparison.Ordinal);
    }

    [Fact]
    public void A_frame_uploads_the_volumes_once_runs_three_passes_per_camera_and_every_lit_draw_reads_the_fog()
    {
        using var device = new RecordingDevice { Caps = Sdl3Like };
        GpuInterop.Attach(device);
        try
        {
            var lighting = new Lighting();
            var fog = new FroxelFog { DeviceSource = () => device, Warning = m => Assert.Fail(m), Clock = () => 2.0 };
            var clusters = new ClusteredLights { DeviceSource = () => device, Warning = m => Assert.Fail(m) };
            var program = GpuProgram.Compile(device, Vertex, Fragment, lighting.FreezeDefines(), "fogged", out var log) ?? throw new InvalidOperationException(log);
            var shader = new LitShader(lighting, null!, null!, new Time(1.0 / 60), new Instancing(), new RenderStats());
            var mesh = Mesh(device);
            var draws = new MeshDraw();
            var settings = new VolumetricFog { Mode = VolumetricFogMode.On, TilesX = 16, TilesY = 8, Slices = 12 };
            FogVolumeSource[] volumes =
            [
                new(Matrix4x4.CreateScale(5f) * Matrix4x4.CreateTranslation(0, 1, -10), new FogVolume()),
                new(Matrix4x4.CreateTranslation(0, 1, -50), new FogVolume { Enabled = false }), // left out
            ];
            var placeholders = clusters.Bindings(active: false);
            var camera = Camera();

            var start = device.Commands.Count;
            var cmd = device.BeginFrame(64, 64)!;
            Assert.True(fog.Upload(cmd, settings, volumes, camera.Position));
            Assert.Equal(1, fog.VolumeCount);
            for (var c = 0; c < 2; c++) // two cameras: one upload, three passes each
            {
                var inputs = new FogLightInputs
                {
                    DirDirection = [Vector3.Normalize(new Vector3(-1, -1, 0))], DirColor = [Vector3.One], ShadowLight = -1,
                    AmbientUp = new Vector3(0.3f), AmbientDown = new Vector3(0.1f),
                    ClusterLights = placeholders.Lights, ClusterCells = placeholders.Cells, ClusterIndices = placeholders.Indices,
                    FullResolution = c == 0, CameraKey = c,
                };
                Assert.True(fog.Build(cmd, camera, inputs));
                var state = ViewState.Create(camera.View, camera.Projection, false, device.Conventions, Target, null);
                Assert.True(draws.BeginCamera(device, default, default, Target, state, true, Color.Black));
                draws.SetClusters(placeholders.Lights, placeholders.Cells, placeholders.Indices);
                var (header, volume) = fog.Bindings(active: true);
                draws.SetFog(header, volume);
                shader.BeginView(camera.Position, camera.Forward, Vector3.One, [], [], 0, [], [], [], 0, [], [], [], [], [], 0, null, -1, null, null, false);
                draws.Draw(mesh, shader.Use(program).Program, Matrix4x4.Identity, Color.White, [], twoSided: false);
                draws.EndCamera();
            }
            device.EndFrame(cmd);
            Assert.Equal(2, fog.Builds);
            Assert.Equal(2, fog.CameraStates);

            var frame = device.Commands.Skip(start).ToList();
            var upload = Assert.Single(frame, c => c.Kind == RecordedKind.UpdateBuffer);
            Assert.Equal((fog.Resources.Volumes.Value, FroxelFog.VolumeStride), (upload.Handle, upload.Size));
            var passes = frame.Where(c => c.Kind == RecordedKind.BeginComputePass).ToList();
            Assert.Equal(["fog inject", "fog scatter", "fog integrate", "fog inject", "fog scatter", "fog integrate"], passes.Select(p => p.Text));
            var (material, emissive, integrated, headerBuffer, _) = fog.Resources;
            Assert.Equal([material, emissive], passes[3].Storage.Select(s => s.Texture));
            Assert.Equal([(1, integrated), (0, default)], passes[5].Storage.Select(s => (s.Slot, s.Texture)));
            Assert.Equal(headerBuffer, passes[5].Storage[1].Buffer);
            // Camera 1 at full resolution (16 × 8 × 12: 4 × 2 × 3 groups of 4³), camera 2 at half (8 × 4 × 12).
            var dispatches = frame.Where(c => c.Kind == RecordedKind.Dispatch).Select(d => d.Counts).ToList();
            Assert.Equal(6, dispatches.Count);
            Assert.Equal((4, 2, 3), (dispatches[0].Count, dispatches[0].Instances, dispatches[0].First));
            Assert.Equal((2, 1, 1), (dispatches[2].Count, dispatches[2].Instances, dispatches[2].First)); // integrate: 8 × 8 columns
            Assert.Equal((2, 1, 3), (dispatches[3].Count, dispatches[3].Instances, dispatches[3].First));
            // Each camera section binds the header and the volume at slot 12 before its draw (when it opens, and when they change).
            var fogBinds = frame.Where(c => c.Kind == RecordedKind.BindStorage && c.Storage.Any(s => s.Slot == FroxelFog.SlotHeader && !s.IsTexture)).ToList();
            Assert.InRange(fogBinds.Count, 2, 4);
            Assert.All(fogBinds, b => Assert.Equal([headerBuffer.Value, 0u], b.Storage.Select(s => s.Buffer.Value)));
            Assert.All(fogBinds, b => Assert.Equal(integrated, b.Storage[1].Texture));
            Assert.Empty(device.Validate());

            // Off: placeholders whose header says off are bound, and nothing is computed.
            start = device.Commands.Count;
            cmd = device.BeginFrame(64, 64)!;
            var off = fog.Bindings(active: false);
            Assert.NotEqual(headerBuffer, off.Header);
            var state2 = ViewState.Create(camera.View, camera.Projection, false, device.Conventions, Target, null);
            Assert.True(draws.BeginCamera(device, default, default, Target, state2, true, Color.Black));
            draws.SetClusters(placeholders.Lights, placeholders.Cells, placeholders.Indices);
            draws.SetFog(off.Header, off.Volume);
            shader.BeginView(camera.Position, camera.Forward, Vector3.One, [], [], 0, [], [], [], 0, [], [], [], [], [], 0, null, -1, null, null, false);
            draws.Draw(mesh, shader.Use(program).Program, Matrix4x4.Identity, Color.White, [], twoSided: false);
            draws.EndCamera();
            device.EndFrame(cmd);
            Assert.DoesNotContain(device.Commands.Skip(start), c => c.Kind == RecordedKind.BeginComputePass);
            Assert.Empty(device.Validate());
            fog.Unload();
            clusters.Unload();
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    [Fact]
    public void A_temporal_camera_blends_with_its_history_from_the_second_frame_until_a_cut()
    {
        using var device = new RecordingDevice { Caps = Sdl3Like };
        GpuInterop.Attach(device);
        try
        {
            var fog = new FroxelFog { DeviceSource = () => device, Warning = m => Assert.Fail(m) };
            var clusters = new ClusteredLights { DeviceSource = () => device };
            var placeholders = clusters.Bindings(active: false);
            var settings = new VolumetricFog { Mode = VolumetricFogMode.On, TilesX = 8, TilesY = 4, Slices = 8 };
            bool Frame(CameraView camera, bool temporal)
            {
                var cmd = device.BeginFrame(64, 64)!;
                Assert.True(fog.Upload(cmd, settings, [], camera.Position));
                var inputs = new FogLightInputs
                {
                    ShadowLight = -1, Temporal = temporal, CutDistance = 5f, CutAngle = 45f, CameraKey = 7,
                    ClusterLights = placeholders.Lights, ClusterCells = placeholders.Cells, ClusterIndices = placeholders.Indices,
                };
                Assert.True(fog.Build(cmd, camera, inputs));
                device.EndFrame(cmd);
                return fog.LastUsedHistory;
            }
            Assert.False(Frame(Camera(), temporal: true)); // nothing yet
            Assert.True(Frame(Camera(new Vector3(0.1f, 2, 6)), temporal: true)); // a small move: reprojected
            Assert.False(Frame(Camera(new Vector3(30, 2, 6)), temporal: true)); // a cut
            Assert.True(Frame(Camera(new Vector3(30, 2, 6)), temporal: true));
            Assert.False(Frame(Camera(new Vector3(30, 2, 6)), temporal: false)); // TAA off: every frame stands alone
            Assert.Empty(device.Validate());
            fog.Unload();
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
            var fog = new FroxelFog { DeviceSource = () => device, Warning = m => Assert.Fail(m) };
            Assert.False(fog.HasCompute);
            Assert.False(fog.Available);
            var lighting = new Lighting { Fog = new Fog(Color.Gray, 10f, 50f) };
            var program = GpuProgram.Compile(device, Vertex, Fragment, lighting.FreezeDefines(), "distance fog", out var log) ?? throw new InvalidOperationException(log);
            var mesh = Mesh(device);
            var draws = new MeshDraw();
            var camera = Camera();
            var cmd = device.BeginFrame(64, 64)!;
            Assert.False(fog.Upload(cmd, new VolumetricFog { Mode = VolumetricFogMode.On }, [], camera.Position));
            Assert.Equal(default, fog.Bindings(active: true));
            var state = ViewState.Create(camera.View, camera.Projection, false, device.Conventions, Target, null);
            Assert.True(draws.BeginCamera(device, default, default, Target, state, true, Color.Black));
            draws.SetFog(default, default);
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
}

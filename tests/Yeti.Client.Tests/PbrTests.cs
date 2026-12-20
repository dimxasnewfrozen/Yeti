using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M22 S2 (D-076 D2): PBR lighting, image-based lighting and reflection probes. The BRDF terms against known values and
/// energy conservation (the C# mirror of yeti_brdf.glsl), the settings and their documented defaults, the quality tiers,
/// the shader contract (units, uniforms, the Classic path), the per-view uniforms, and the bakes recorded on a
/// <see cref="RecordingDevice"/> without a GPU.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class PbrTests
{
    // ------------------------------------------------------------------ BRDF maths

    [Theory]
    [InlineData(0.2f)]
    [InlineData(0.4f)]
    [InlineData(1f)]
    public void Ggx_is_normalized_over_the_hemisphere(float roughness)
    {
        // ∫ D(h) (n·h) dω = 1, integrated in cos θ (dω = dcosθ dφ; D is symmetric in φ).
        var a = roughness * roughness;
        const int steps = 200_000;
        var sum = 0.0;
        for (var i = 0; i < steps; i++)
        {
            var c = (i + 0.5) / steps;
            sum += BrdfMath.DGgx((float)c, a) * c * (1.0 / steps) * 2.0 * Math.PI;
        }
        Assert.InRange(sum, 0.99, 1.01);
    }

    [Fact]
    public void The_terms_have_their_known_values()
    {
        Assert.Equal(1f / MathF.PI, BrdfMath.DGgx(1f, 1f), 5);                  // a = 1: D is 1/π everywhere
        Assert.Equal(0.25f, BrdfMath.VSmithGgxCorrelated(1f, 1f, 1f), 5);        // 0.5 / (nl + nv)
        Assert.Equal(0.5f / (0.5f + 0.25f), BrdfMath.VSmithGgxCorrelated(0.25f, 0.5f, 1f), 5);
        Assert.Equal(new Vector3(0.04f), BrdfMath.FSchlick(new Vector3(0.04f), 1f)); // head-on: f0
        Assert.Equal(Vector3.One, BrdfMath.FSchlick(new Vector3(0.04f), 0f));        // grazing: 1
        Assert.Equal(0.04f + 0.96f * MathF.Pow(0.5f, 5f), BrdfMath.FSchlick(new Vector3(0.04f), 0.5f).X, 6);
    }

    [Theory]
    [InlineData(1f, 0.3f)]
    [InlineData(1f, 0.5f)]
    [InlineData(0.5f, 0.3f)]
    [InlineData(0.2f, 0.8f)]
    [InlineData(0.05f, 1f)]
    public void The_specular_lobe_never_reflects_more_than_comes_in(float nv, float roughness)
    {
        var albedo = BrdfMath.SpecularAlbedo(nv, roughness, 512);
        Assert.InRange(albedo, 0.1f, 1.005f); // single scattering loses some energy at high roughness, never gains
    }

    [Fact]
    public void A_smooth_lobe_head_on_keeps_almost_all_its_energy() =>
        Assert.InRange(BrdfMath.SpecularAlbedo(1f, 0.3f, 1024), 0.9f, 1.005f);

    [Fact]
    public void Octahedral_mapping_round_trips_every_direction()
    {
        var random = new Random(5);
        for (var i = 0; i < 2000; i++)
        {
            var d = Vector3.Normalize(new Vector3((float)random.NextDouble() * 2 - 1, (float)random.NextDouble() * 2 - 1, (float)random.NextDouble() * 2 - 1));
            var uv = BrdfMath.OctEncode(d);
            Assert.InRange(uv.X, 0f, 1f);
            Assert.InRange(uv.Y, 0f, 1f);
            Assert.True(Vector3.Distance(d, BrdfMath.OctDecode(uv)) < 1e-4f, $"{d} -> {uv} -> {BrdfMath.OctDecode(uv)}");
        }
        Assert.Equal(new Vector2(0.5f), BrdfMath.OctEncode(Vector3.UnitY)); // up at the centre
    }

    // ------------------------------------------------------------------ settings and defaults

    [Fact]
    public void Pbr_is_the_default_model_with_image_based_lighting_on()
    {
        var lighting = new Lighting();
        Assert.Equal(LightingModel.Pbr, lighting.Model);
        var ibl = lighting.Ibl;
        Assert.Equal((true, true, true, 1f, 1f, 2), (ibl.Enabled, ibl.Specular, ibl.MatchAmbient, ibl.Intensity, ibl.SpecularIntensity, ibl.MinFramesBetweenBakes));
        Assert.False(default(ImageBasedLighting).Enabled);
        Assert.Contains("#define MAX_PROBES 4", lighting.FreezeDefines(), StringComparison.Ordinal);
        Assert.Equal(4, ReflectionProbes.MaxPerView);
    }

    [Fact]
    public void Materials_and_probes_have_their_documented_defaults()
    {
        var m = new Material();
        Assert.Equal((0f, Material.DefaultRoughness, 1f, 1f, 1f), (m.Metallic, m.Roughness, m.NormalScale, m.OcclusionStrength, m.EmissiveIntensity));
        Assert.Equal(0.8f, Material.DefaultRoughness);
        Assert.Equal(new Color(0, 0, 0, 0), m.EmissiveColor);
        Assert.True(m.SamePbr(new Material(Color.Red)));
        Assert.False(m.SamePbr(m with { Metallic = 1f }));
        var probe = new ReflectionProbe();
        Assert.Equal((true, new Vector3(10, 5, 10), 1f, 1f), (probe.Enabled, probe.Size, probe.BlendDistance, probe.Intensity));
        var probes = new ReflectionProbes();
        Assert.Equal((8, 128, 0.1f, 500f, uint.MaxValue, true), (probes.MaxProbes, probes.CaptureResolution, probes.CaptureNear, probes.CaptureFar, probes.LayerMask, probes.Enabled));
        probes.MaxProbes = 100;
        Assert.Equal(32, probes.MaxProbes);
    }

    [Fact]
    public void Quality_tiers_turn_off_ibl_reflections_and_probes_at_Low_only()
    {
        var quality = new RenderQuality();
        foreach (var tier in QualityTiers.Defaults)
        {
            quality.Apply(tier);
            var low = tier.Name == "Low";
            Assert.True(quality.Ibl, tier.Name); // PBR and the sky's diffuse light at every tier (D-076 D6)
            Assert.Equal(!low, quality.IblSpecular);
            Assert.Equal(!low, quality.ReflectionProbes);
        }
        quality.Reset();
        Assert.True(quality.Ibl && quality.IblSpecular && quality.ReflectionProbes);
        Assert.True(new QualityTier("Custom").IblSpecular);
    }

    [Fact]
    public void Pbr_surfaces_carry_the_material_inputs_and_map_bits()
    {
        var m = new Material(Color.White) { Metallic = 1f, Roughness = 0.2f, NormalScale = 0.5f, OcclusionStrength = 0.75f, EmissiveColor = Color.White, EmissiveIntensity = 2f };
        var s = PbrSurface.Of(m, PbrSurface.NormalBit | PbrSurface.EmissionBit);
        Assert.Equal(new Vector4(1f, 0.2f, 0.5f, 0.75f), s.Factors);
        Assert.Equal(new Vector4(2f, 2f, 2f, 0f), s.Emission);
        Assert.Equal(PbrSurface.NormalBit | PbrSurface.EmissionBit, s.Maps);
        // No emissive colour: an emission map alone adds nothing, so its bit is dropped.
        Assert.Equal(0, PbrSurface.Of(new Material(), PbrSurface.EmissionBit).Maps);
        Assert.Equal(new Vector4(0f, PbrFactors.DefaultRoughness, 1f, 1f), PbrSurface.Default.Factors);

        // A model material: maps 1..5 holding a texture other than white.
        var white = new GpuTexture(1);
        var dm = DrawMaterial.Default(white);
        dm.Maps[2].Texture = new GpuTexture(7);
        dm.Maps[4].Texture = white;
        dm.Pbr = new PbrFactors { FromFile = true, Metallic = 0.5f, Roughness = 0.25f, NormalScale = 1f, OcclusionStrength = 1f, Emissive = new Vector3(1, 0, 0) };
        var model = PbrSurface.Of(dm, white);
        Assert.Equal(PbrSurface.NormalBit, model.Maps);
        Assert.Equal(new Vector4(0.5f, 0.25f, 1f, 1f), model.Factors);
        Assert.Equal(new Vector4(1, 0, 0, 0), model.Emission);
        Assert.Equal(new Vector4(0f, PbrFactors.DefaultRoughness, 1f, 1f), new DrawMaterial(default(MaterialData)).Pbr is var p ? new Vector4(p.Metallic, p.Roughness, p.NormalScale, p.OcclusionStrength) : default);
    }

    [Fact]
    public void Gltf_base_colours_and_vertex_colours_become_display_colours_so_pbr_decodes_the_files_linear_values()
    {
        // The hue bug after M22 S2: glTF's baseColorFactor is linear light, and the importers keep it as raylib does (the
        // factor times 255), which every Yeti tint treats as a display colour. The robot's (0.738, 0.364, 0.048) became
        // the albedo (188, 92, 12), which PBR decoded a second time: an orange-red robot instead of an amber one.
        var dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "Yeti.slnx"))) dir = Path.GetDirectoryName(dir)!;
        var robot = GltfMaterials.Json(File.ReadAllBytes(Path.Combine(dir, "samples/Sandbox3D.Client/assets/robot.glb"))).ToArray();
        var extras = GltfExtras.Parse(robot);
        Assert.Equal(3, extras.BaseColor.Length);
        var factor = extras.BaseColor[0]!.Value;
        Assert.Equal(0.7379105f, factor.X, 1e-6f);

        var asset = new ModelAsset { Gltf = extras };
        asset.Native.Materials = new MaterialData[4];
        asset.Native.Materials[1].Maps[0].Color = new Color(188, 92, 12, 255); // what both importers give
        ModelLoader.ApplyGltf(asset);
        var albedo = asset.Native.Materials[1].Maps[0].Color;
        Assert.Equal(new Color(222, 161, 64, 255), albedo);
        Assert.Equal(new Color(0, 0, 0, 0), asset.Native.Materials[0].Maps[0].Color); // raylib's default material: untouched
        // The lit shader's decode gives the file's linear factor back (to within a byte's rounding).
        var linear = PbrSurface.ToLinear(albedo);
        Assert.Equal(factor.X, linear.X, 0.01f);
        Assert.Equal(factor.Y, linear.Y, 0.01f);
        Assert.Equal(factor.Z, linear.Z, 0.005f);

        // A material without baseColorFactor keeps the importer's colour; alpha is coverage, kept linear.
        var json = """{"materials":[{"pbrMetallicRoughness":{"roughnessFactor":1}},{"pbrMetallicRoughness":{"baseColorFactor":[1,0.5,0,0.5]}}]}""";
        extras = GltfExtras.Parse(Encoding.UTF8.GetBytes(json));
        Assert.Null(extras.BaseColor[0]);
        Assert.Equal(new Color(255, 186, 0, 128), GltfExtras.ToDisplay(extras.BaseColor[1]!.Value));

        // COLOR_0 is linear too: RGB re-encoded in place, alpha kept.
        byte[] colors = [0, 128, 255, 77, 12, 92, 188, 255];
        GltfExtras.VertexColorsToDisplay(colors);
        Assert.Equal([0, 186, 255, 77, 64, 160, 222, 255], colors); // (12, 92, 188): the robot's factor as bytes
        GltfExtras.VertexColorsToDisplay(null);
    }

    [Fact]
    public void Generated_tangents_follow_the_uvs_and_are_unit_and_perpendicular()
    {
        // A quad in XZ facing up, u along +X and v along +Z (v grows down the image): the tangent is +X, and the
        // bitangent cross(n, t) * w points up the image (-Z), glTF's convention.
        var mesh = new MeshData
        {
            VertexCount = 4,
            Vertices = [0, 0, 0, 1, 0, 0, 1, 0, 1, 0, 0, 1],
            Normals = [0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1, 0],
            TexCoords = [0, 0, 1, 0, 1, 1, 0, 1],
            Indices = [0, 2, 1, 0, 3, 2],
        };
        var t = MeshTangents.Generate(mesh)!;
        for (var v = 0; v < 4; v++)
        {
            var tangent = new Vector3(t[v * 4], t[v * 4 + 1], t[v * 4 + 2]);
            Assert.True(Vector3.Distance(Vector3.UnitX, tangent) < 1e-5f, $"vertex {v}: {tangent}");
            var bitangent = Vector3.Cross(Vector3.UnitY, tangent) * t[v * 4 + 3];
            Assert.True(Vector3.Distance(-Vector3.UnitZ, bitangent) < 1e-5f, $"vertex {v}: {bitangent}");
        }
        Assert.Null(MeshTangents.Generate(new MeshData { VertexCount = 4, Vertices = mesh.Vertices, Normals = mesh.Normals })); // no UVs

        // A sphere: every tangent unit length and perpendicular to its normal.
        var sphere = MeshGen.Generate(MeshPrimitive.Sphere, 1f, 0, 0, 12, 16);
        var st = MeshTangents.Generate(sphere)!;
        for (var v = 0; v < sphere.VertexCount; v++)
        {
            var tangent = new Vector3(st[v * 4], st[v * 4 + 1], st[v * 4 + 2]);
            var normal = Vector3.Normalize(new Vector3(sphere.Normals![v * 3], sphere.Normals[v * 3 + 1], sphere.Normals[v * 3 + 2]));
            Assert.InRange(tangent.Length(), 0.999f, 1.001f);
            Assert.InRange(MathF.Abs(Vector3.Dot(tangent, normal)), 0f, 1e-4f);
            Assert.True(st[v * 4 + 3] is 1f or -1f);
        }

        // Ensure: only meshes with a normal map (other than white) and no tangents of their own.
        var model = new ModelData
        {
            Meshes = [mesh, mesh.Copy(), mesh.Copy()],
            MeshMaterial = [1, 0, 1],
            Materials = new MaterialData[2],
        };
        model.Materials[1].Maps[2].Texture = new GpuTexture(9);
        model.Meshes[2].Tangents = [1, 2, 3, 4];
        Assert.Equal(1, MeshTangents.Ensure(model, new GpuTexture(1)));
        Assert.NotNull(model.Meshes[0].Tangents);
        Assert.Null(model.Meshes[1].Tangents);
        Assert.Equal([1f, 2, 3, 4], model.Meshes[2].Tangents!);
    }

    // ------------------------------------------------------------------ the shader contract

    [Fact]
    public void Classic_keeps_the_pre_M22_lighting_function_word_for_word()
    {
        var lighting = LitShader.ReadResource("yeti_lighting.glsl").Replace("\r\n", "\n", StringComparison.Ordinal);
        // yetiLight's body as of M21 (commit e75b5b6), now yetiLightClassic, and the Blinn-Phong term it calls. M22 S5
        // re-hashed it deliberately: the point and spot loops are unchanged but now the uniform branch of the clustered loop
        // (#ifdef YETI_CLUSTERS, SDL3 only), and the cascade tint moved, as it was, into yetiDebugOverlays.
        Assert.Equal("5C998F117CFC16F68DE372613CF70DD015534F1CC99A6FEC3088FC10DA89BE62", BodyHash(lighting, "vec3 yetiLightClassic(vec3 albedo, vec3 position, vec3 n)\n"));
        Assert.Equal("BCB9A0F972E0389DD5169421936471D380FD0B92D5BB8AAAC4EF31DCDBA378C5",
            BodyHash(lighting, "void yetiAddLight(vec3 n, vec3 v, vec3 l, vec3 radiance, inout vec3 diffuse, inout vec3 specular)\n"));
        // Classic in yetiLightPbr (custom shaders, terrain) and in lit.frag (the built-in surface) goes straight to it.
        Assert.Contains("if (yetiLightModel == 0) return yetiLightClassic(albedo, position, n);", lighting, StringComparison.Ordinal);
        var lit = LitShader.ReadResource("lit.frag");
        Assert.Contains("color = yetiLightClassic(albedo.rgb, fragPosition, yetiFacingNormal(fragNormal));", lit, StringComparison.Ordinal);
    }

    private static string BodyHash(string source, string head)
    {
        var start = source.IndexOf(head, StringComparison.Ordinal);
        Assert.True(start >= 0, head);
        start += head.Length;
        var end = source.IndexOf("\n}\n", start, StringComparison.Ordinal) + 2;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source[start..end])));
    }

    [Fact]
    public void The_lit_shader_reads_the_pbr_maps_on_raylibs_units_and_the_ibl_atlas_on_12()
    {
        using var device = new RecordingDevice();
        var program = GpuProgram.Compile(device, LitShader.ReadResource("lit.vert"), LitShader.ReadResource("lit.frag"), new Lighting().FreezeDefines(), "lit", out var log)
            ?? throw new InvalidOperationException(log);
        Assert.Equal((1, 2, 3, 4, 5, 12), (program.FindTexture("yetiMetalnessMap"), program.FindTexture("yetiNormalMap"), program.FindTexture("yetiRoughnessMap"),
            program.FindTexture("yetiOcclusionMap"), program.FindTexture("yetiEmissionMap"), program.FindTexture("yetiIbl")));
        var lit = new LitProgram(program);
        Assert.True(lit.LightModel >= 0 && lit.IblParams >= 0 && lit.ProbeCount >= 0 && lit.ProbeMin >= 0 && lit.Pbr >= 0 && lit.Emission >= 0 && lit.PbrMaps >= 0);
        Assert.Equal(4, program.Reflection.Members[lit.ProbeMin].ArrayLength);
        Assert.Equal(TextureUnits.Ibl, TextureUnits.Fixed("yetiIbl"));
        Assert.Contains("vertexTangent", LitShader.ReadResource("lit.vert"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_classic_view_uploads_model_0_and_no_image_based_lighting_and_a_pbr_view_its_environment()
    {
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            var lighting = new Lighting();
            var program = GpuProgram.Compile(device, LitShader.ReadResource("lit.vert"), LitShader.ReadResource("lit.frag"), lighting.FreezeDefines(), "lit", out var log)
                ?? throw new InvalidOperationException(log);
            var shader = new LitShader(lighting, null!, null!, new Time(1.0 / 60), new Instancing(), new RenderStats());
            Vector4[] min = [new(0, 0, 0, 1)], max = [new(4, 4, 4, 1)], center = [new(2, 2, 2, 1)];
            Assert.NotNull(device.BeginFrame(64, 64));

            Begin(shader);
            shader.SetEnvironment(LightingModel.Classic, new Vector4(2, 1, 1, 2), min, max, center);
            var classic = shader.Use(program);
            var push = device.Commands.Last(c => c.Kind == RecordedKind.PushUniforms);
            Assert.Equal(0, Int(push, program, "yetiLightModel"));
            Assert.Equal(Vector4.Zero, Vec4(push, program, "yetiIblParams"));
            Assert.Equal(0, Int(push, program, "yetiProbeCount"));

            Begin(shader);
            shader.SetEnvironment(LightingModel.Pbr, new Vector4(2, 0.5f, 1, 2), min, max, center);
            Assert.Same(classic, shader.Use(program));
            push = device.Commands.Last(c => c.Kind == RecordedKind.PushUniforms);
            Assert.Equal(1, Int(push, program, "yetiLightModel"));
            Assert.Equal(new Vector4(2, 0.5f, 1, 2), Vec4(push, program, "yetiIblParams"));
            Assert.Equal(1, Int(push, program, "yetiProbeCount"));
            Assert.Equal(new Vector4(4, 4, 4, 1), Vec4(push, program, "yetiProbeMax"));

            // Without a baked sky the probes aren't used either.
            Begin(shader);
            shader.SetEnvironment(LightingModel.Pbr, Vector4.Zero, min, max, center);
            shader.Use(program);
            Assert.Equal(0, Int(device.Commands.Last(c => c.Kind == RecordedKind.PushUniforms), program, "yetiProbeCount"));
            device.EndFrame(device.FrameCommands!);
        }
        finally
        {
            GpuInterop.Detach(device);
        }

        static void Begin(LitShader shader) => shader.BeginView(Vector3.Zero, -Vector3.UnitZ, Vector3.One, [], [], 0, [], [], [], 0, [], [], [], [], [], 0,
            null, -1, null, null, false);
    }

    private static int Int(RecordedCommand push, GpuProgram program, string name) =>
        MemoryMarshal.Read<int>(push.Uniforms.AsSpan(program.Reflection.Members[program.Find(name)].Offset, 4));

    private static Vector4 Vec4(RecordedCommand push, GpuProgram program, string name) =>
        MemoryMarshal.Read<Vector4>(push.Uniforms.AsSpan(program.Reflection.Members[program.Find(name)].Offset, 16));

    // ------------------------------------------------------------------ the bakes

    [Fact]
    public void The_sky_bake_captures_then_filters_every_level_the_irradiance_and_the_lookup_table_once()
    {
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        var sky = new SkyRenderer(null!); // a procedural sky never reads textures
        var ibl = new IblRenderer();
        try
        {
            sky.Load(NullLogger.Instance);
            ibl.Load(NullLogger.Instance);
            Assert.True(sky.CanCapture && ibl.Ok);
            Assert.True(ibl.Ensure(device, probeRows: 2));
            Assert.Equal(3, ibl.Rows);
            Assert.Equal(new TextureDesc(256, 384, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "ibl atlas"), device.Describe(ibl.Atlas));
            var procedural = new Sky();
            var hash = sky.CaptureHash(procedural, true, -Vector3.UnitY, Vector3.One, null);

            // Frame 1: the capture, one pass into the octahedral environment.
            var start = device.Commands.Count;
            var cmd = device.BeginFrame(64, 64)!;
            Assert.False(ibl.StepSky(cmd, device, 1, hash, 2, out var into));
            Assert.False(into.IsNull);
            Assert.True(sky.Capture(cmd, device, into, IblAtlas.EnvironmentSize, procedural, true, -Vector3.UnitY, Vector3.One, null));
            ibl.SkyCaptured(hash, 1);
            device.EndFrame(cmd);
            var frame1 = device.Commands.Skip(start).ToList();
            var capture = Assert.Single(frame1, c => c.Kind == RecordedKind.BeginPass);
            Assert.Equal(into, capture.Pass.Color0.Texture);
            Assert.Single(frame1, c => c.Kind == RecordedKind.Draw);
            Assert.False(ibl.SkyReady);

            // Frame 2: the environment's mipmaps, then one pass on the atlas: 5 levels, the irradiance and the table.
            start = device.Commands.Count;
            cmd = device.BeginFrame(64, 64)!;
            Assert.True(ibl.StepSky(cmd, device, 2, hash, 2, out into));
            Assert.True(into.IsNull);
            device.EndFrame(cmd);
            var frame2 = device.Commands.Skip(start).ToList();
            Assert.Equal(capture.Pass.Color0.Texture.Value, Assert.Single(frame2, c => c.Kind == RecordedKind.GenerateMipmaps).Handle);
            var filter = Assert.Single(frame2, c => c.Kind == RecordedKind.BeginPass);
            Assert.Equal((ibl.Atlas, LoadOp.Clear), (filter.Pass.Color0.Texture, filter.Pass.Color0.Load)); // a new atlas starts cleared
            Assert.Equal(7, frame2.Count(c => c.Kind == RecordedKind.Draw));
            var viewports = frame2.Where(c => c.Kind == RecordedKind.Viewport).Select(c => c.Rect).Distinct().ToList();
            Assert.Equal(
                [IblAtlas.Level(0, 0), IblAtlas.Level(0, 1), IblAtlas.Level(0, 2), IblAtlas.Level(0, 3), IblAtlas.Level(0, 4), IblAtlas.Irradiance(0), IblAtlas.Lut],
                viewports);
            Assert.True(ibl.SkyReady);
            Assert.Equal(1, ibl.SkyBakes);

            // An unchanged sky records nothing; a changed one waits for MinFramesBetweenBakes, then bakes without the table.
            start = device.Commands.Count;
            cmd = device.BeginFrame(64, 64)!;
            Assert.False(ibl.StepSky(cmd, device, 3, hash, 2, out into));
            Assert.True(into.IsNull);
            Assert.False(ibl.StepSky(cmd, device, 2, hash + 1, 2, out into)); // only one frame since the capture
            Assert.True(into.IsNull);
            Assert.False(ibl.StepSky(cmd, device, 3, hash + 1, 2, out into));
            Assert.False(into.IsNull);
            sky.Capture(cmd, device, into, IblAtlas.EnvironmentSize, procedural, true, Vector3.UnitX, Vector3.One, null);
            ibl.SkyCaptured(hash + 1, 3);
            device.EndFrame(cmd);
            cmd = device.BeginFrame(64, 64)!;
            Assert.True(ibl.StepSky(cmd, device, 4, hash + 1, 2, out _));
            device.EndFrame(cmd);
            var refilter = device.Commands.Skip(start).Where(c => c.Kind == RecordedKind.BeginPass).Last();
            Assert.Equal(LoadOp.Load, refilter.Pass.Color0.Load); // keeps the table and the probes' rows
            Assert.Equal(6, device.Commands.SkipWhile(c => c != refilter).Count(c => c.Kind == RecordedKind.Draw));
            Assert.Empty(device.Validate());
        }
        finally
        {
            ibl.Unload();
            sky.Unload();
            GpuInterop.Detach(device);
        }
    }

    [Fact]
    public void A_probe_bake_resamples_its_six_views_then_filters_into_its_own_row()
    {
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        var ibl = new IblRenderer();
        try
        {
            ibl.Load(NullLogger.Instance);
            ibl.Ensure(device, probeRows: 2);
            var (color, depth) = ibl.Faces(device, 32);
            Assert.Equal((96, 64, TextureFormat.Rgba16F), (device.Describe(color).Width, device.Describe(color).Height, device.Describe(color).Format));
            Assert.Equal(TextureFormat.Depth24, device.Describe(depth).Format);

            var start = device.Commands.Count;
            var cmd = device.BeginFrame(64, 64)!;
            ibl.CaptureProbe(cmd, device, row: 2);
            device.EndFrame(cmd);
            var capture = device.Commands.Skip(start).ToList();
            var pass = Assert.Single(capture, c => c.Kind == RecordedKind.BeginPass);
            Assert.NotEqual(ibl.Atlas, pass.Pass.Color0.Texture);
            Assert.Contains(capture, c => c.Kind == RecordedKind.BindTextures && c.Textures.Any(t => t.Texture == color));
            Assert.Equal(2, ibl.PendingProbeRow);

            start = device.Commands.Count;
            cmd = device.BeginFrame(64, 64)!;
            Assert.Equal(2, ibl.StepProbe(cmd, device));
            device.EndFrame(cmd);
            var filter = device.Commands.Skip(start).ToList();
            Assert.Single(filter, c => c.Kind == RecordedKind.GenerateMipmaps);
            Assert.Equal(6, filter.Count(c => c.Kind == RecordedKind.Draw)); // 5 levels and the irradiance, no table
            Assert.All(filter.Where(c => c.Kind == RecordedKind.Viewport), v => Assert.InRange(v.Rect.Y, 2 * IblAtlas.RowHeight, 3 * IblAtlas.RowHeight - 1));
            Assert.Equal((-1, 1), (ibl.PendingProbeRow, ibl.ProbeBakes));
            Assert.Empty(device.Validate());
        }
        finally
        {
            ibl.Unload();
            GpuInterop.Detach(device);
        }
    }

    [Fact]
    public void The_atlas_layout_matches_the_shader()
    {
        var glsl = LitShader.ReadResource("yeti_lighting.glsl");
        for (var level = 0; level < IblAtlas.Levels; level++)
        {
            var r = IblAtlas.Level(1, level);
            Assert.Equal(128, r.Y);
            Assert.Contains($"vec3({r.X}.0, y, {r.Width}.0)", glsl, StringComparison.Ordinal);
        }
        Assert.Contains("vec3(128.0, float(row) * 128.0 + 64.0, 32.0)", glsl, StringComparison.Ordinal);
        Assert.Contains("vec2(192.0, 64.0) + uv * 64.0", glsl, StringComparison.Ordinal);
        Assert.Equal(new RectI(192, 64, 64, 64), IblAtlas.Lut);
        Assert.Equal(1f, IblAtlas.Roughness(4));
    }
}

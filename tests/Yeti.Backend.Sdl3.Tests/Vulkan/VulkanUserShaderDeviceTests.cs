using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Graphics;
using Yeti.Tools.Sdl3ShaderSeed;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23b B5c (D-077 Q5): user shaders on the native device draw through v2 twins made by <see cref="UserShaders2"/>, with
/// no v1 path. A GLSL 330 surface shader (Sandbox3D's toon.frag, and grass.vert/.frag with an own vertex stage and its
/// shadow variant) and a GLSL 330 screen shader draw the pixels and depth their v1 programs draw, and the same shaders
/// written for shader interface v2 (the migration guide's form) draw exactly the GLSL 330 twins' pixels. Since B5c part 2
/// the v1 programs draw on SDL3's device on the same GPU (<see cref="NativeReference"/>), and a shader with no native
/// form fails with an error naming it and the migration guide. On a real GPU, with the validation layers when installed;
/// skipped where no GPU meets the native baseline. In the SDL3 device collection (serial).
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class VulkanUserShaderDeviceTests
{
    private const int Size = 64;

    private static readonly string Assets = Path.Combine(ImportSnapshot.RepoRoot(AppContext.BaseDirectory), "samples", "Sandbox3D.Client", "assets");

    // The tolerances against SDL3's v1 output (measured on the RTX 4060, M23b B5c part 2).
    private const int ColorTolerance = 0, ColorPixels = 0, DepthSteps = 1;

    /// <summary>A 2×2 quad in the XY plane facing +Z (positions, texture coordinates, normals, 16-bit indices).</summary>
    private static MeshGpu Quad(IGpuDevice device)
    {
        var mesh = new MeshGpu { VertexCount = 4, IndexCount = 6 };
        ReadOnlySpan<Vector3> positions = [new(-1, -1, 0), new(1, -1, 0), new(1, 1, 0), new(-1, 1, 0)];
        ReadOnlySpan<Vector2> uvs = [new(0, 1), new(1, 1), new(1, 0), new(0, 0)];
        ReadOnlySpan<Vector3> normals = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ];
        ReadOnlySpan<ushort> indices = [0, 1, 2, 0, 2, 3];
        mesh.Streams[0] = device.CreateBuffer(new BufferDesc(48, BufferUsage.Vertex), MemoryMarshal.AsBytes(positions));
        mesh.Streams[1] = device.CreateBuffer(new BufferDesc(32, BufferUsage.Vertex), MemoryMarshal.AsBytes(uvs));
        mesh.Streams[2] = device.CreateBuffer(new BufferDesc(48, BufferUsage.Vertex), MemoryMarshal.AsBytes(normals));
        mesh.Indices = device.CreateBuffer(new BufferDesc(12, BufferUsage.Index), MemoryMarshal.AsBytes(indices));
        return mesh;
    }

    /// <summary>The view's and the surface's values, as LitShader writes them into a lit program's block (the names the program declares).</summary>
    private static void Lights(GpuProgram program)
    {
        var w = program.Begin();
        w.Set(program.Find("viewPos"), new Vector3(0.5f, 0.8f, 5f));
        w.Set(program.Find("viewDir"), Vector3.Normalize(new Vector3(-0.1f, -0.16f, -1f)));
        w.Set(program.Find("ambient"), new Vector3(0.25f, 0.27f, 0.3f));
        w.Set(program.Find("ambientGround"), new Vector3(0.1f, 0.08f, 0.05f));
        w.Set(program.Find("time"), 1.25f);
        w.Set(program.Find("dirCount"), 1);
        w.SetArray(program.Find("dirDirection"), [Vector3.Normalize(new Vector3(-0.3f, -0.6f, -1f))]);
        w.SetArray(program.Find("dirColor"), [new Vector3(1f, 0.9f, 0.8f)]);
        w.Set(program.Find("pointCount"), 1);
        w.SetArray(program.Find("pointPosition"), [new Vector3(0.4f, 0.3f, 1.2f)]);
        w.SetArray(program.Find("pointColor"), [new Vector3(0.9f, 0.4f, 0.2f)]);
        w.SetArray(program.Find("pointRange"), [4f]);
        w.Set(program.Find("shadowLight"), -1);
        w.Set(program.Find("yetiLightModel"), 1);
        w.Set(program.Find("flipFacing"), 1);
        w.Set(program.Find("fogEnabled"), 1);
        w.Set(program.Find("fogColor"), new Vector3(0.5f, 0.6f, 0.7f));
        w.Set(program.Find("fogStart"), 2f);
        w.Set(program.Find("fogEnd"), 12f);
        w.Set(program.Find("yetiPbr"), new Vector4(0.3f, 0.45f, 1f, 1f));
        // The samples' material uniforms.
        w.Set(program.Find("rimColor"), new Vector4(0.2f, 0.8f, 1f, 0.7f));
        w.Set(program.Find("bands"), 3f);
        w.Set(program.Find("sway"), 0.3f);
        program.Push(w); // no device is attached: the values wait in the block
        program.ViewVersion++;
    }

    /// <summary>The camera's resources a lit draw on a storage device reads, and the scene's matrices.</summary>
    private sealed class Scene
    {
        public required GpuBuffer Lights, Cells, Indices, FogHeader;
        public required GpuTexture FogVolume, Albedo;
        public required ViewState State;

        public static Scene Of(IGpuDevice device)
        {
            var albedo = device.CreateTexture(new TextureDesc(2, 2, TextureFormat.Rgba8, Name: "albedo"));
            device.UploadTexture(albedo, new TextureRegion(0, 0, 2, 2), [200, 120, 60, 255, 90, 160, 220, 255, 255, 255, 255, 255, 30, 30, 30, 255]);
            var view = Matrix4x4.CreateLookAt(new Vector3(0.5f, 0.8f, 5f), new Vector3(0, 0, 0), Vector3.UnitY);
            var projection = Matrix4x4.CreatePerspectiveFieldOfView(0.8f, 1f, 0.1f, 50f);
            return new Scene
            {
                Lights = device.CreateBuffer(new BufferDesc(64, BufferUsage.Storage), new byte[64]),
                Cells = device.CreateBuffer(new BufferDesc(256, BufferUsage.Storage), new byte[256]),
                Indices = device.CreateBuffer(new BufferDesc(16, BufferUsage.Storage), new byte[16]),
                FogHeader = device.CreateBuffer(new BufferDesc(128, BufferUsage.Storage), new byte[128]),
                FogVolume = device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba16F, TextureUsage.Storage, Depth: 2)),
                Albedo = albedo,
                State = ViewState.Create(view, projection, offscreen: true, device.Conventions, new RectI(0, 0, Size, Size), null),
            };
        }
    }

    private static readonly Matrix4x4 Transform = Matrix4x4.Transpose(Matrix4x4.CreateRotationY(0.4f) * Matrix4x4.CreateTranslation(0.2f, 0, 0));

    /// <summary>
    /// Draws into a fresh colour and depth target in one camera: <paramref name="draw"/> runs between the camera's begin and
    /// end (the block's values pushed first, as LitShader's upload does). Returns the colour and the depth.
    /// </summary>
    private static (ImageData Color, ImageData Depth) Camera(IGpuDevice device, MeshDraw draws, Scene scene, GpuProgram program, Action draw)
    {
        var rect = new RectI(0, 0, Size, Size);
        var color = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
        var depth = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget));
        var images = NativeReference.Frame(device, _ =>
        {
            Assert.True(draws.BeginCamera(device, color, depth, rect, scene.State, fullTarget: true, clearColor: new Color(0, 0, 0, 255),
                targetClear: new Color(0, 0, 0, 255)));
            draws.SetClusters(scene.Lights, scene.Cells, scene.Indices);
            draws.SetFog(scene.FogHeader, scene.FogVolume);
            var all = program.Begin();
            all.Include(ulong.MaxValue, true);
            GpuInterop.Commands(device)!.PushUniforms(all.Done());
            draw();
            draws.EndCamera();
        }, Size, Size, color, depth);
        return (images[0], images[1]);
    }

    /// <summary>A user surface shader's variant, compiled as the shader loader does: with its twin on the native device, none on SDL3.</summary>
    private static GpuProgram Variant(IGpuDevice device, ShaderAsset asset, ShaderVariant variant, string name)
    {
        var program = ShaderLoader.CompileVariant(device, asset, variant, EnginePrograms.LightDefines(), name, out var log) ?? throw new InvalidOperationException(log);
        Assert.Equal(NativeReference.IsNative(device), program.V2 != null);
        return program;
    }

    /// <summary>
    /// The lit variant of a GLSL 330 surface shader (the sample's file and, if given, its own vertex stage) drawn through
    /// its twin natively and as its v1 program on SDL3: the same pixels and depth.
    /// </summary>
    private static void SurfaceMatches(string fragmentFile, string? vertexFile)
    {
        var asset = new ShaderAsset
        {
            Surface = true,
            Source = File.ReadAllText(Path.Combine(Assets, fragmentFile)),
            VertexSource = vertexFile == null ? null : File.ReadAllText(Path.Combine(Assets, vertexFile)),
        };
        (ImageData Color, ImageData Depth, int V2Draws) Run(IGpuDevice device)
        {
            var program = Variant(device, asset, ShaderVariant.None, fragmentFile);
            if (program.V2 != null) Assert.Equal(V2ProgramKind.Lit, program.V2.Kind);
            Lights(program);
            var mesh = Quad(device);
            var scene = Scene.Of(device);
            var draws = new MeshDraw();
            TextureBinding[] bindings = [new TextureBinding(TextureUnits.Albedo, scene.Albedo)];
            var (color, depth) = Camera(device, draws, scene, program, () => draws.Draw(mesh, program, Transform, new Color(255, 230, 210, 255), bindings, twoSided: false));
            return (color, depth, draws.V2Draws);
        }

        var v1 = NativeReference.OnSdl3(Run);
        using var device = NativeReference.Native(syncValidation: true);
        var v2 = Run(device);
        Assert.Equal((0, 1), (v1.V2Draws, v2.V2Draws));
        Assert.NotEqual(new Color(0, 0, 0, 255), v2.Color.GetRgba8(Size / 2, Size / 2));
        var covered = 0;
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++) covered += v1.Color.GetRgba8(x, y) != new Color(0, 0, 0, 255) ? 1 : 0;
        Assert.True(covered > Size * Size / 8, $"The quad covers only {covered} pixels.");
        NativeReference.AssertColors(v1.Color, v2.Color, ColorTolerance, ColorPixels, fragmentFile);
        NativeReference.AssertDepths(v1.Depth, v2.Depth, DepthSteps, fragmentFile);
        NativeReference.Clean(device);
    }

    [Fact]
    public void A_glsl330_surface_shader_draws_the_v1_pixels_and_depth_through_its_twin() => SurfaceMatches("toon.frag", null);

    [Fact]
    public void A_glsl330_surface_shader_with_its_own_vertex_stage_draws_the_v1_pixels_and_depth_through_its_twin() =>
        SurfaceMatches("grass.frag", "grass.vert");

    /// <summary>
    /// The shadow variant of a GLSL 330 surface shader with its own vertex stage (grass.vert with SHADOW_PASS and the
    /// built-in depth fragment shader) gets a depth twin that stores the v1 variant's depth (SDL3's).
    /// </summary>
    [Fact]
    public void A_glsl330_shadow_variant_stores_the_v1_depth_through_its_twin()
    {
        var asset = new ShaderAsset
        {
            Surface = true,
            Source = File.ReadAllText(Path.Combine(Assets, "grass.frag")),
            VertexSource = File.ReadAllText(Path.Combine(Assets, "grass.vert")),
        };
        (ImageData Depth, int V2Draws) Run(IGpuDevice device)
        {
            var shadow = Variant(device, asset, ShaderVariant.Shadow, "grass (shadow)");
            if (shadow.V2 != null) Assert.Equal(V2ProgramKind.Depth, shadow.V2.Kind);
            Lights(shadow);
            var mesh = Quad(device);
            var scene = Scene.Of(device);
            var draws = new MeshDraw();
            var (_, depth) = Camera(device, draws, scene, shadow, () => draws.Draw(mesh, shadow, Transform, Color.White, [], twoSided: false));
            return (depth, draws.V2Draws);
        }

        var v1 = NativeReference.OnSdl3(Run);
        using var device = NativeReference.Native(syncValidation: true);
        var v2 = Run(device);
        Assert.Equal((0, 1), (v1.V2Draws, v2.V2Draws));
        Assert.Contains(MemoryMarshal.Cast<byte, float>(v1.Depth.Pixels).ToArray(), d => d < 1f); // the quad wrote depth
        NativeReference.AssertDepths(v1.Depth, v2.Depth, DepthSteps, "the shadow variant");
        NativeReference.Clean(device);
    }

    /// <summary>A GLSL 330 screen shader with its own uniforms (a scalar, a vector, a bool, an array) and a second texture.</summary>
    internal const string Screen330 = """
        #version 330
        in vec2 fragTexCoord;
        in vec4 fragColor;
        uniform sampler2D texture0;
        uniform sampler2D noise;      // a second texture (a material texture uniform)
        uniform vec2 resolution;
        uniform float time, strength;
        uniform bool invert;
        uniform vec4 weights[3];
        out vec4 finalColor;
        void main()
        {
            vec4 c = texture(texture0, fragTexCoord) * fragColor;
            vec4 n = texture(noise, fragTexCoord * 2.0);
            vec3 mixed = c.rgb * weights[0].rgb + n.rgb * weights[1].rgb * strength + weights[2].rgb * sin(time + fragTexCoord.x * resolution.x * 0.1);
            finalColor = vec4(invert ? 1.0 - mixed : mixed, c.a);
        }
        """;

    /// <summary><see cref="Screen330"/> in shader interface v2's form (the migration guide's "after").</summary>
    internal const string Screen2 = """
        #version 460
        in vec2 fragTexCoord;
        in vec4 fragColor;
        YETI_TEXTURE(texture0)
        YETI_TEXTURE(noise)
        YETI_UNIFORM(vec2, resolution)
        YETI_UNIFORM(float, time)
        YETI_UNIFORM(float, strength)
        YETI_UNIFORM(bool, invert)
        YETI_UNIFORM_ARRAY(vec4, weights, 3)
        out vec4 finalColor;
        void main()
        {
            vec4 c = texture(texture0, fragTexCoord) * fragColor;
            vec4 n = texture(noise, fragTexCoord * 2.0);
            vec3 mixed = c.rgb * weights[0].rgb + n.rgb * weights[1].rgb * strength + weights[2].rgb * sin(time + fragTexCoord.x * resolution.x * 0.1);
            finalColor = vec4(invert ? 1.0 - mixed : mixed, c.a);
        }
        """;

    /// <summary>A screen shader drawn full-screen through Batch2D (the values staged, as PostProcessor's effects do).</summary>
    private static ImageData DrawScreen(IGpuDevice device, Batch2D batch, GpuProgram program, GpuTexture image, string extraName, GpuTexture extra, Color tint,
        Action<GpuProgram> values)
    {
        var target = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
        var drawn = batch.V2DrawCalls;
        var result = NativeReference.Frame(device, cmd =>
        {
            var section = Batch2D.ForSurface(RenderSurface.Target(target, default, Size, Size, Size, Size).WithClear(null)) with { ExternalPass = true };
            cmd.BeginRenderPass(section.Pass);
            batch.Begin(section);
            values(program);
            batch.SetShader(program);
            batch.SetBlend(Batch2D.Blend.None);
            batch.SetExtraTexture(program.FindTexture(extraName), extra);
            Shapes2D.TexturePro(batch, new TextureView(image, 4, 4), new Rect(0, 0, 4, 4), new Rect(0, 0, Size, Size), Vector2.Zero, 0f, tint);
            batch.End();
            cmd.EndRenderPass();
        }, Size, Size, target)[0];
        Assert.Equal(program.V2 != null ? drawn + 1 : drawn, batch.V2DrawCalls);
        return result;
    }

    [Fact]
    public void A_glsl330_screen_shader_and_its_interface2_form_draw_the_v1_pixels_through_their_twins()
    {
        // The values go out with the program's next push in a frame (Stage), as PostProcessor's effects do.
        static void Values(GpuProgram program)
        {
            var w = program.Begin();
            w.Set(program.Find("resolution"), new Vector2(Size, Size));
            w.Set(program.Find("time"), 0.75f);
            w.Set(program.Find("strength"), 0.6f);
            w.Set(program.Find("invert"), 1);
            w.SetArray(program.Find("weights"), [new Vector4(0.8f, 0.7f, 0.9f, 0), new Vector4(0.3f, 0.5f, 0.2f, 0), new Vector4(0.1f, 0.05f, 0.2f, 0)]);
            program.Stage(w);
        }

        List<ImageData> Run(IGpuDevice device, params string[] sources)
        {
            GpuInterop.Attach(device); // staged values go out with the next push in a frame
            try
            {
                var batch = new Batch2D(device);
                var image = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, Name: "image"));
                var noise = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, Name: "noise"));
                var bytes = new byte[64];
                for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i * 37 % 251);
                device.UploadTexture(image, new TextureRegion(0, 0, 4, 4), bytes);
                Array.Reverse(bytes);
                device.UploadTexture(noise, new TextureRegion(0, 0, 4, 4), bytes);
                var list = new List<ImageData>();
                foreach (var source in sources)
                {
                    var program = ShaderLoader.CompileVariant(device, new ShaderAsset { Source = source }, ShaderVariant.None, "", "screen", out var log)
                        ?? throw new InvalidOperationException(log);
                    Assert.Equal(NativeReference.IsNative(device), program.V2 != null);
                    list.Add(DrawScreen(device, batch, program, image, "noise", noise, new Color(250, 240, 230, 255), Values));
                }
                return list;
            }
            finally
            {
                GpuInterop.Detach(device);
            }
        }

        var a = NativeReference.OnSdl3(d => Run(d, Screen330))[0];
        using var device = NativeReference.Native(syncValidation: true);
        var twins = Run(device, Screen330, Screen2);
        Assert.Contains(a.Pixels, v => v != 0);
        NativeReference.AssertColors(a, twins[0], ColorTolerance, ColorPixels, "GLSL 330");
        Assert.True(twins[0].Pixels.AsSpan().SequenceEqual(twins[1].Pixels), "the interface v2 form's twin draws the GLSL 330 twin's pixels");
        NativeReference.Clean(device);
    }

    /// <summary>
    /// docs/guides/shader-migration.md's examples: the GLSL 330 surface shader with its own vertex stage (its v1 program on
    /// SDL3) and its interface v2 version (its twin natively) give the same pixels, and natively both versions' twins give
    /// exactly the same pixels; so do the screen shader's two versions.
    /// </summary>
    [Fact]
    public void The_migration_guides_examples_draw_the_same_pixels_before_and_after()
    {
        var examples = ShaderMigrationGuideTests.Examples();
        (ImageData[] Surfaces, ImageData[] Screens) Run(IGpuDevice device, params string[] versions)
        {
            GpuInterop.Attach(device);
            try
            {
                var mesh = Quad(device);
                var scene = Scene.Of(device);
                var draws = new MeshDraw();
                var bindings = new[] { new TextureBinding(TextureUnits.Albedo, scene.Albedo) };
                var surfaces = versions.Select(version =>
                {
                    var program = Variant(device, new ShaderAsset { Surface = true, Source = examples["surface-" + version], VertexSource = examples["vertex-" + version] },
                        ShaderVariant.None, version);
                    Lights(program);
                    return Camera(device, draws, scene, program, () => draws.Draw(mesh, program, Transform, new Color(255, 230, 210, 255), bindings, twoSided: false)).Color;
                }).ToArray();
                var batch = new Batch2D(device);
                var image = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, Name: "image"));
                var grain = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, Name: "grain"));
                var bytes = new byte[64];
                for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i * 53 % 251);
                device.UploadTexture(image, new TextureRegion(0, 0, 4, 4), bytes);
                device.UploadTexture(grain, new TextureRegion(0, 0, 4, 4), [.. bytes.Reverse()]);
                var screens = versions.Select(version =>
                {
                    var program = ShaderLoader.CompileVariant(device, new ShaderAsset { Source = examples["screen-" + version] }, ShaderVariant.None, "", version, out var log)
                        ?? throw new InvalidOperationException(log);
                    return DrawScreen(device, batch, program, image, "grain", grain, Color.White, p =>
                    {
                        var w = p.Begin();
                        w.Set(p.Find("resolution"), new Vector2(Size, Size));
                        w.Set(p.Find("time"), 2.5f);
                        w.Set(p.Find("strength"), 0.4f);
                        w.Set(p.Find("vignette"), 1);
                        p.Stage(w);
                    });
                }).ToArray();
                return (surfaces, screens);
            }
            finally
            {
                GpuInterop.Detach(device);
            }
        }

        var v1 = NativeReference.OnSdl3(d => Run(d, "before"));
        using var device = NativeReference.Native(syncValidation: true);
        var native = Run(device, "before", "after");
        Assert.NotEqual(new Color(0, 0, 0, 255), native.Surfaces[1].GetRgba8(Size / 2, Size / 2));
        Assert.Contains(v1.Screens[0].Pixels, v => v is not 0 and not 255);
        NativeReference.AssertColors(v1.Surfaces[0], native.Surfaces[1], ColorTolerance, ColorPixels, "the surface example, after (native) against before (SDL3)");
        NativeReference.AssertColors(v1.Screens[0], native.Screens[1], ColorTolerance, ColorPixels, "the screen example, after (native) against before (SDL3)");
        Assert.True(native.Surfaces[0].Pixels.AsSpan().SequenceEqual(native.Surfaces[1].Pixels), "natively the surface example's two versions draw the same pixels");
        Assert.True(native.Screens[0].Pixels.AsSpan().SequenceEqual(native.Screens[1].Pixels), "natively the screen example's two versions draw the same pixels");
        NativeReference.Clean(device);
    }

    /// <summary>
    /// M23b B5c part 2: a user shader the translator can't give a native form (here a cube-map sampler) fails on the native
    /// device like a compile error, naming the shader and the migration guide; on SDL3 it compiles as before.
    /// </summary>
    [Fact]
    public void A_user_shader_without_a_native_form_fails_natively_naming_it_and_the_migration_guide()
    {
        const string cube = """
            #version 330
            in vec2 fragTexCoord;
            uniform samplerCube environment;
            out vec4 finalColor;
            void main() { finalColor = texture(environment, vec3(fragTexCoord, 1.0)); }
            """;
        var onSdl3 = NativeReference.OnSdl3(d => ShaderLoader.CompileVariant(d, new ShaderAsset { Source = cube }, ShaderVariant.None, "", "cube.frag", out _) != null);
        Assert.True(onSdl3, "SDL3 compiles the GLSL 330 shader as before");
        using var device = NativeReference.Native();
        var program = ShaderLoader.CompileVariant(device, new ShaderAsset { Source = cube }, ShaderVariant.None, "", "cube.frag", out var log);
        Assert.Null(program);
        Assert.Contains("'cube.frag'", log, StringComparison.Ordinal);
        Assert.Contains(UserShaders2.GuidePath, log, StringComparison.Ordinal);
        Assert.Contains("samplerCube", log, StringComparison.Ordinal);
        NativeReference.Clean(device);
    }
}

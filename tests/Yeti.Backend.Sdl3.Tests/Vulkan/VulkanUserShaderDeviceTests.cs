using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend.Vulkan;
using Yeti.Graphics;
using Yeti.Tools.Sdl3ShaderSeed;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23b B5c (D-077 Q5): user shaders on the native device draw through v2 twins made by <see cref="UserShaders2"/>, with
/// no v1 path. A GLSL 330 surface shader (Sandbox3D's toon.frag, and grass.vert/.frag with an own vertex stage and its
/// shadow variant) and a GLSL 330 screen shader draw exactly the pixels and depth their v1 programs draw (the pre-B5c
/// path, the v1 shim), and the same screen shader written for shader interface v2 (the migration guide's form) draws the
/// same pixels too. On a real GPU, with the validation layers when installed; skipped where no GPU meets the native
/// baseline. In the SDL3 device collection (serial).
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class VulkanUserShaderDeviceTests
{
    private const int Size = 64;

    private static readonly string Assets = Path.Combine(ImportSnapshot.RepoRoot(AppContext.BaseDirectory), "samples", "Sandbox3D.Client", "assets");

    private static VulkanGpuDevice Make()
    {
        VulkanDevice native;
        try
        {
            native = VulkanDevice.Create(new VulkanDeviceOptions { Debug = true, SyncValidation = true, AppName = "Yeti tests" });
        }
        catch (VulkanUnsupportedException e)
        {
            Assert.Skip("No native Vulkan device here: " + e.Message);
            throw; // unreachable: Skip throws
        }
        return new VulkanGpuDevice(native, null, new DeviceOptions(Debug: true, ShaderCacheDirectory: ""));
    }

    /// <summary>A 2×2 quad in the XY plane facing +Z (positions, texture coordinates, normals, 16-bit indices).</summary>
    private static MeshGpu Quad(VulkanGpuDevice device)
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

        public static Scene Of(VulkanGpuDevice device)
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
    /// end (the block's values pushed first, as LitShader's upload does for v1 draws). Returns the colour.
    /// </summary>
    private static ImageData Camera(VulkanGpuDevice device, MeshDraw draws, Scene scene, GpuProgram program, Action draw)
    {
        var rect = new RectI(0, 0, Size, Size);
        var color = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
        var depth = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget));
        var recorder = new FrameRecorder(device);
        ImageData? image = null;
        GpuInterop.Recorder = recorder;
        try
        {
            var cmd = device.BeginFrame(Size, Size)!;
            recorder.Begin(cmd);
            Assert.True(draws.BeginCamera(device, color, depth, rect, scene.State, fullTarget: true, clearColor: new Color(0, 0, 0, 255),
                targetClear: new Color(0, 0, 0, 255)));
            draws.SetClusters(scene.Lights, scene.Cells, scene.Indices);
            draws.SetFog(scene.FogHeader, scene.FogVolume);
            var all = program.Begin();
            all.Include(ulong.MaxValue, true);
            GpuInterop.Commands(device)!.PushUniforms(all.Done());
            draw();
            draws.EndCamera();
            recorder.Execute();
            Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));
            cmd.Readback(color, i => image = i);
            device.EndFrame(cmd);
            device.Native.WaitIdle();
            device.EndFrame(device.BeginFrame(Size, Size)!); // the readback arrives
        }
        finally
        {
            GpuInterop.Recorder = null;
        }
        return image ?? throw new InvalidOperationException("No readback.");
    }

    /// <summary>
    /// The lit variant of a GLSL 330 surface shader (the sample's file and, if given, its own vertex stage) drawn v1 and
    /// through its twin: the same pixels, and (an Equal depth test) the same depth.
    /// </summary>
    private static void SurfaceMatches(string fragmentFile, string? vertexFile)
    {
        using var device = Make();
        var warnings = new List<string>();
        var asset = new ShaderAsset
        {
            Surface = true,
            Source = File.ReadAllText(Path.Combine(Assets, fragmentFile)),
            VertexSource = vertexFile == null ? null : File.ReadAllText(Path.Combine(Assets, vertexFile)),
        };
        var defines = EnginePrograms.LightDefines();
        var program = ShaderLoader.CompileVariant(device, asset, ShaderVariant.None, defines, fragmentFile, out var log, warnings.Add)
            ?? throw new InvalidOperationException(log);
        Assert.True(warnings.Count == 0, string.Join(" | ", warnings));
        var twin = program.V2;
        Assert.NotNull(twin);
        Assert.Equal(V2ProgramKind.Lit, twin.Kind);
        Lights(program);

        var mesh = Quad(device);
        var scene = Scene.Of(device);
        var draws = new MeshDraw();
        ReadOnlySpan<TextureBinding> textures = [new TextureBinding(TextureUnits.Albedo, scene.Albedo)];
        var bindings = textures.ToArray();
        var tint = new Color(255, 230, 210, 255);

        program.V2 = null;
        var v1 = Camera(device, draws, scene, program, () => draws.Draw(mesh, program, Transform, tint, bindings, twoSided: false));
        var before = draws.V2Draws;
        program.V2 = twin;
        var v2 = Camera(device, draws, scene, program, () => draws.Draw(mesh, program, Transform, tint, bindings, twoSided: false));
        Assert.Equal(before + 1, draws.V2Draws);
        Assert.NotEqual(new Color(0, 0, 0, 255), v2.GetRgba8(Size / 2, Size / 2));
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
                Assert.True(v1.GetRgba8(x, y) == v2.GetRgba8(x, y), $"{fragmentFile} ({x}, {y}): v1 {v1.GetRgba8(x, y)}, v2 {v2.GetRgba8(x, y)}");

        // The depth: the v1 program, then the twin over it with an Equal test (it writes green where it passes).
        var equal = Camera(device, draws, scene, program, () =>
        {
            program.V2 = null;
            draws.Draw(mesh, program, Transform, tint, bindings, twoSided: false);
            program.V2 = twin;
            draws.DrawWithState(mesh, program, Transform, new Color(0, 255, 0, 255), [new TextureBinding(TextureUnits.Albedo, device.White)],
                new DepthState(true, false, CompareOp.Equal), draws.View.Cull);
        });
        var covered = 0;
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
            {
                if (v1.GetRgba8(x, y) == new Color(0, 0, 0, 255)) continue;
                covered++;
                Assert.True(equal.GetRgba8(x, y) != v1.GetRgba8(x, y), $"{fragmentFile} ({x}, {y}): the twin's depth isn't the v1 program's there");
            }
        Assert.True(covered > Size * Size / 8, $"The quad covers only {covered} pixels.");
        device.Native.WaitIdle();
        Assert.True(device.Native.Instance.ValidationErrors == 0, $"{device.Native.Instance.ValidationErrors} Vulkan validation errors (see the log)");
    }

    [Fact]
    public void A_glsl330_surface_shader_draws_the_v1_pixels_and_depth_through_its_twin() => SurfaceMatches("toon.frag", null);

    [Fact]
    public void A_glsl330_surface_shader_with_its_own_vertex_stage_draws_the_v1_pixels_and_depth_through_its_twin() =>
        SurfaceMatches("grass.frag", "grass.vert");

    /// <summary>
    /// The shadow variant of a GLSL 330 surface shader with its own vertex stage (grass.vert with SHADOW_PASS and the
    /// built-in depth fragment shader) gets a depth twin that stores exactly the v1 variant's depth: drawn first, the v1
    /// lit program over it with an Equal test covers every pixel.
    /// </summary>
    [Fact]
    public void A_glsl330_shadow_variant_stores_the_v1_depth_through_its_twin()
    {
        using var device = Make();
        var asset = new ShaderAsset
        {
            Surface = true,
            Source = File.ReadAllText(Path.Combine(Assets, "grass.frag")),
            VertexSource = File.ReadAllText(Path.Combine(Assets, "grass.vert")),
        };
        var defines = EnginePrograms.LightDefines();
        var lit = ShaderLoader.CompileVariant(device, asset, ShaderVariant.None, defines, "grass", out var log) ?? throw new InvalidOperationException(log);
        var shadow = ShaderLoader.CompileVariant(device, asset, ShaderVariant.Shadow, defines, "grass (shadow)", out log) ?? throw new InvalidOperationException(log);
        Assert.Equal(V2ProgramKind.Depth, shadow.V2?.Kind);
        lit.V2 = null; // the v1 lit program draws the check
        Lights(lit);
        Lights(shadow);
        var mesh = Quad(device);
        var scene = Scene.Of(device);
        var draws = new MeshDraw();
        // The shadow variant's depth (v1, then its twin), then the v1 lit program over it with an Equal test: where the
        // twin's depth differs from the v1 variant's, the lit draw fails the test and the pixel differs.
        var green = new Color(0, 255, 0, 255);
        var twin = shadow.V2;
        ImageData Over(V2Twin? depthTwin) => Camera(device, draws, scene, lit, () =>
        {
            shadow.V2 = depthTwin;
            var all = shadow.Begin();
            all.Include(ulong.MaxValue, true);
            GpuInterop.Commands(device)!.PushUniforms(all.Done()); // the v1 variant's time and sway, as DepthShaders uploads them
            draws.Draw(mesh, shadow, Transform, Color.White, [], twoSided: false);
            draws.DrawWithState(mesh, lit, Transform, green, [new TextureBinding(TextureUnits.Albedo, device.White)],
                new DepthState(true, false, CompareOp.Equal), draws.View.Cull);
        });
        var before = draws.V2Draws;
        var v1 = Over(null);
        var equal = Over(twin);
        Assert.Equal(before + 1, draws.V2Draws);
        var plain = Camera(device, draws, scene, lit, () => { });
        var covered = 0;
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
            {
                Assert.True(equal.GetRgba8(x, y) == v1.GetRgba8(x, y), $"({x}, {y}): the shadow twin's depth isn't the v1 variant's there ({equal.GetRgba8(x, y)}, v1 {v1.GetRgba8(x, y)})");
                if (v1.GetRgba8(x, y) != plain.GetRgba8(x, y)) covered++;
            }
        Assert.True(covered > Size * Size / 8, $"The quad covers only {covered} pixels.");
        device.Native.WaitIdle();
        Assert.True(device.Native.Instance.ValidationErrors == 0, $"{device.Native.Instance.ValidationErrors} Vulkan validation errors (see the log)");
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

    [Fact]
    public void A_glsl330_screen_shader_and_its_interface2_form_draw_the_v1_pixels_through_their_twins()
    {
        using var device = Make();
        using var attached = new Attached(device); // staged values go out with the next push in a frame (GpuInterop)
        var batch = new Batch2D(device);
        var image = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, Name: "image"));
        var noise = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, Name: "noise"));
        var bytes = new byte[64];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i * 37 % 251);
        device.UploadTexture(image, new TextureRegion(0, 0, 4, 4), bytes);
        Array.Reverse(bytes);
        device.UploadTexture(noise, new TextureRegion(0, 0, 4, 4), bytes);

        GpuProgram Load(string source)
        {
            var program = ShaderLoader.CompileVariant(device, new ShaderAsset { Source = source }, ShaderVariant.None, "", "screen", out var log)
                ?? throw new InvalidOperationException(log);
            Assert.NotNull(program.V2);
            return program;
        }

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

        ImageData Draw(GpuProgram program, bool v2)
        {
            var twin = program.V2;
            program.V2 = v2 ? twin : null;
            var target = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
            var drawn = batch.V2DrawCalls;
            var result = Frame(device, cmd =>
            {
                var section = Batch2D.ForSurface(RenderSurface.Target(target, default, Size, Size, Size, Size).WithClear(null)) with { ExternalPass = true };
                cmd.BeginRenderPass(section.Pass);
                batch.Begin(section);
                Values(program);
                batch.SetShader(program);
                batch.SetBlend(Batch2D.Blend.None);
                batch.SetExtraTexture(program.FindTexture("noise"), noise);
                Shapes2D.TexturePro(batch, new TextureView(image, 4, 4), new Rect(0, 0, 4, 4), new Rect(0, 0, Size, Size), Vector2.Zero, 0f, new Color(250, 240, 230, 255));
                batch.End();
                cmd.EndRenderPass();
            }, target);
            Assert.Equal(v2 ? drawn + 1 : drawn, batch.V2DrawCalls);
            program.V2 = twin;
            return result;
        }

        var old = Load(Screen330);
        var a = Draw(old, v2: false);
        var b = Draw(old, v2: true);
        var c = Draw(Load(Screen2), v2: true);
        Assert.Contains(a.Pixels, v => v != 0);
        string Row(ImageData d, int y) => string.Join(" ", Enumerable.Range(0, 8).Select(x => d.GetRgba8(x * 8, y).ToString()));
        Assert.True(a.Pixels.AsSpan().SequenceEqual(b.Pixels), $"v1 {Row(a, 0)} / {Row(a, 32)} | v2 {Row(b, 0)} / {Row(b, 32)} | if2 {Row(c, 0)} / {Row(c, 32)}");
        for (var i = 0; i < a.Pixels.Length; i++)
        {
            Assert.True(a.Pixels[i] == b.Pixels[i], $"GLSL 330: byte {i} (pixel {i / 4 % Size}, {i / 4 / Size}): v1 {a.Pixels[i]}, v2 {b.Pixels[i]}");
            Assert.True(a.Pixels[i] == c.Pixels[i], $"interface v2: byte {i} (pixel {i / 4 % Size}, {i / 4 / Size}): v1 {a.Pixels[i]}, v2 {c.Pixels[i]}");
        }
        device.Native.WaitIdle();
        Assert.True(device.Native.Instance.ValidationErrors == 0, $"{device.Native.Instance.ValidationErrors} Vulkan validation errors (see the log)");
    }

    /// <summary>
    /// docs/guides/shader-migration.md's examples: the GLSL 330 surface shader with its own vertex stage drawn on the v1
    /// path, and its interface v2 version drawn through its twin, give the same pixels; so do the screen shader's two
    /// versions.
    /// </summary>
    [Fact]
    public void The_migration_guides_examples_draw_the_same_pixels_before_and_after()
    {
        var examples = ShaderMigrationGuideTests.Examples();
        using var device = Make();
        using var attached = new Attached(device);
        var defines = EnginePrograms.LightDefines();
        GpuProgram Surface(string version)
        {
            var asset = new ShaderAsset { Surface = true, Source = examples["surface-" + version], VertexSource = examples["vertex-" + version] };
            var program = ShaderLoader.CompileVariant(device, asset, ShaderVariant.None, defines, version, out var log) ?? throw new InvalidOperationException(log);
            Assert.NotNull(program.V2);
            Lights(program);
            return program;
        }
        var before = Surface("before");
        before.V2 = null;
        var after = Surface("after");
        var mesh = Quad(device);
        var scene = Scene.Of(device);
        var draws = new MeshDraw();
        var bindings = new[] { new TextureBinding(TextureUnits.Albedo, scene.Albedo) };
        var tint = new Color(255, 230, 210, 255);
        var v1 = Camera(device, draws, scene, before, () => draws.Draw(mesh, before, Transform, tint, bindings, twoSided: false));
        var v2 = Camera(device, draws, scene, after, () => draws.Draw(mesh, after, Transform, tint, bindings, twoSided: false));
        Assert.NotEqual(new Color(0, 0, 0, 255), v2.GetRgba8(Size / 2, Size / 2));
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
                Assert.True(v1.GetRgba8(x, y) == v2.GetRgba8(x, y), $"surface ({x}, {y}): before {v1.GetRgba8(x, y)}, after {v2.GetRgba8(x, y)}");

        var batch = new Batch2D(device);
        var image = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, Name: "image"));
        var grain = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, Name: "grain"));
        var bytes = new byte[64];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i * 53 % 251);
        device.UploadTexture(image, new TextureRegion(0, 0, 4, 4), bytes);
        device.UploadTexture(grain, new TextureRegion(0, 0, 4, 4), [.. bytes.Reverse()]);
        ImageData Screen(string version, bool v2)
        {
            var program = ShaderLoader.CompileVariant(device, new ShaderAsset { Source = examples["screen-" + version] }, ShaderVariant.None, "", version, out var log)
                ?? throw new InvalidOperationException(log);
            if (!v2) program.V2 = null;
            var target = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
            return Frame(device, cmd =>
            {
                var w = program.Begin();
                w.Set(program.Find("resolution"), new Vector2(Size, Size));
                w.Set(program.Find("time"), 2.5f);
                w.Set(program.Find("strength"), 0.4f);
                w.Set(program.Find("vignette"), 1);
                program.Stage(w);
                var section = Batch2D.ForSurface(RenderSurface.Target(target, default, Size, Size, Size, Size).WithClear(null)) with { ExternalPass = true };
                cmd.BeginRenderPass(section.Pass);
                batch.Begin(section);
                batch.SetShader(program);
                batch.SetBlend(Batch2D.Blend.None);
                batch.SetExtraTexture(program.FindTexture("grain"), grain);
                Shapes2D.TexturePro(batch, new TextureView(image, 4, 4), new Rect(0, 0, 4, 4), new Rect(0, 0, Size, Size), Vector2.Zero, 0f, Color.White);
                batch.End();
                cmd.EndRenderPass();
            }, target);
        }
        var a = Screen("before", v2: false);
        var b = Screen("after", v2: true);
        Assert.Contains(a.Pixels, v => v is not 0 and not 255);
        for (var i = 0; i < a.Pixels.Length; i++)
            Assert.True(a.Pixels[i] == b.Pixels[i], $"screen: byte {i} (pixel {i / 4 % Size}, {i / 4 / Size}): before {a.Pixels[i]}, after {b.Pixels[i]}");
        device.Native.WaitIdle();
        Assert.True(device.Native.Instance.ValidationErrors == 0, $"{device.Native.Instance.ValidationErrors} Vulkan validation errors (see the log)");
    }

    /// <summary><see cref="GpuInterop.Attach"/> for a test's scope.</summary>
    private sealed class Attached : IDisposable
    {
        private readonly IGpuDevice _device;

        public Attached(IGpuDevice device)
        {
            _device = device;
            GpuInterop.Attach(device);
        }

        public void Dispose() => GpuInterop.Detach(_device);
    }

    private static ImageData Frame(VulkanGpuDevice device, Action<ICommandList> record, GpuTexture readback)
    {
        var recorder = new FrameRecorder(device);
        ImageData? image = null;
        GpuInterop.Recorder = recorder;
        try
        {
            var cmd = device.BeginFrame(Size, Size)!;
            recorder.Begin(cmd);
            record(recorder);
            recorder.Execute();
            Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));
            cmd.Readback(readback, i => image = i);
            device.EndFrame(cmd);
            device.Native.WaitIdle();
            device.EndFrame(device.BeginFrame(Size, Size)!); // the readback arrives
        }
        finally
        {
            GpuInterop.Recorder = null;
        }
        return image ?? throw new InvalidOperationException("No readback.");
    }
}

using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend.Vulkan;
using Yeti.Graphics;
using Yeti.Tools.Sdl3ShaderSeed;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23 A6c (D-077 A6 answer 2): the built-in lit shader's v2 twin on the native device, through the frame recorder as the
/// renderer draws it. The twin (its draw and view records in the ring, heap indices, push constants) lights a surface
/// exactly as the v1 program does, pixel for pixel, and stores exactly v1's depth: a v2 draw with an Equal depth test
/// covers every pixel its v1 twin drew. On a real GPU, with the validation layers when installed; skipped where no GPU
/// meets the native baseline. In the SDL3 device collection (serial).
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class VulkanMeshV2DeviceTests
{
    private const int Size = 64;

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

    [Fact]
    public void The_lit_shaders_v2_twin_draws_the_same_pixels_and_depth_as_its_v1_program()
    {
        using var device = Make();
        var defines = EnginePrograms.LightDefines();
        var vertex = EnginePrograms.Read("lit.vert");
        var fragment = EnginePrograms.Read("lit.frag");
        var program = GpuProgram.Compile(device, vertex, fragment, defines, "lit", out var log) ?? throw new InvalidOperationException(log);
        var (_, vertex2, fragment2, defines2) = LitInterface2.Programs(defines)[0]; // the files as written: their v2 branches
        var compiled = device.CreateShader2(new ShaderDesc2(vertex2, fragment2, "lit (v2)", defines2, LitInterface2.Include));
        Assert.True(compiled.Ok, compiled.Log);
        var twin = new V2Twin(compiled.Shader, V2ProgramKind.Lit, false, program, defines);

        // The view's and the surface's values, as LitShader writes them into the v1 block: PBR, a directional light,
        // hemispheric ambient, distance fog.
        var w = program.Begin();
        w.Set(program.Find("viewPos"), new Vector3(0.5f, 0.8f, 5f));
        w.Set(program.Find("viewDir"), Vector3.Normalize(new Vector3(-0.1f, -0.16f, -1f)));
        w.Set(program.Find("ambient"), new Vector3(0.25f, 0.27f, 0.3f));
        w.Set(program.Find("ambientGround"), new Vector3(0.1f, 0.08f, 0.05f));
        w.Set(program.Find("dirCount"), 1);
        w.SetArray(program.Find("dirDirection"), [Vector3.Normalize(new Vector3(-0.3f, -0.6f, -1f))]);
        w.SetArray(program.Find("dirColor"), [new Vector3(1f, 0.9f, 0.8f)]);
        w.Set(program.Find("shadowLight"), -1);
        w.Set(program.Find("yetiLightModel"), 1);
        w.Set(program.Find("flipFacing"), 1);
        w.Set(program.Find("fogEnabled"), 1);
        w.Set(program.Find("fogColor"), new Vector3(0.5f, 0.6f, 0.7f));
        w.Set(program.Find("fogStart"), 2f);
        w.Set(program.Find("fogEnd"), 12f);
        w.Set(program.Find("yetiPbr"), new Vector4(0.3f, 0.45f, 1f, 1f));
        w.Set(program.Find("emissive"), 0f);
        program.Push(w); // no device is attached: the values wait in the block
        program.ViewVersion++;

        var mesh = Quad(device);
        var albedo = device.CreateTexture(new TextureDesc(2, 2, TextureFormat.Rgba8, Name: "albedo"));
        device.UploadTexture(albedo, new TextureRegion(0, 0, 2, 2), [200, 120, 60, 255, 90, 160, 220, 255, 255, 255, 255, 255, 30, 30, 30, 255]);
        // The light clusters' and the fog's placeholders (every v1 lit draw on a storage device reads their slots).
        var lights = device.CreateBuffer(new BufferDesc(64, BufferUsage.Storage), new byte[64]);
        var cells = device.CreateBuffer(new BufferDesc(256, BufferUsage.Storage), new byte[256]);
        var indices = device.CreateBuffer(new BufferDesc(16, BufferUsage.Storage), new byte[16]);
        var fogHeader = device.CreateBuffer(new BufferDesc(128, BufferUsage.Storage), new byte[128]);
        var fogVolume = device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba16F, TextureUsage.Storage, Depth: 2));
        var rect = new RectI(0, 0, Size, Size);
        GpuTexture Target(TextureFormat format) => device.CreateTexture(new TextureDesc(Size, Size, format, TextureUsage.Sampled | TextureUsage.RenderTarget));
        var (colorV1, depthV1, colorV2, depthV2) = (Target(TextureFormat.Rgba8), Target(TextureFormat.Depth24), Target(TextureFormat.Rgba8), Target(TextureFormat.Depth24));
        var view = Matrix4x4.CreateLookAt(new Vector3(0.5f, 0.8f, 5f), new Vector3(0, 0, 0), Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(0.8f, 1f, 0.1f, 50f);
        var state = ViewState.Create(view, projection, offscreen: true, device.Conventions, rect, null);
        var transform = Matrix4x4.Transpose(Matrix4x4.CreateRotationY(0.4f) * Matrix4x4.CreateTranslation(0.2f, 0, 0));
        ReadOnlySpan<TextureBinding> textures = [new TextureBinding(TextureUnits.Albedo, albedo)];

        var draws = new MeshDraw();
        var recorder = new FrameRecorder(device);
        ImageData? v1 = null, v2 = null;
        GpuInterop.Recorder = recorder;
        try
        {
            var cmd = device.BeginFrame(Size, Size)!;
            recorder.Begin(cmd);
            void Camera(GpuTexture color, GpuTexture depth)
            {
                Assert.True(draws.BeginCamera(device, color, depth, rect, state, fullTarget: true, clearColor: new Color(0, 0, 0, 255),
                    targetClear: new Color(0, 0, 0, 255)));
                draws.SetClusters(lights, cells, indices);
                draws.SetFog(fogHeader, fogVolume);
            }

            // The v1 program: the block's values go out with a push in the pass, as LitShader's upload does.
            Camera(colorV1, depthV1);
            var all = program.Begin();
            all.Include(ulong.MaxValue, true);
            GpuInterop.Commands(device)!.PushUniforms(all.Done());
            draws.Draw(mesh, program, transform, new Color(255, 230, 210, 255), textures, twoSided: false);
            // The v2 twin over it with an Equal depth test, unlit: it must cover every pixel the v1 draw stored.
            program.V2 = twin;
            var unlit = program.Begin();
            unlit.Set(program.Find("unlit"), 1);
            program.Push(unlit);
            draws.DrawWithState(mesh, program, transform, new Color(0, 255, 0, 255), [new TextureBinding(TextureUnits.Albedo, device.White)],
                new DepthState(true, false, CompareOp.Equal), draws.View.Cull);
            unlit = program.Begin();
            unlit.Set(program.Find("unlit"), 0);
            program.Push(unlit);
            draws.EndCamera();

            // The v2 twin, lit, into its own target.
            Camera(colorV2, depthV2);
            draws.Draw(mesh, program, transform, new Color(255, 230, 210, 255), textures, twoSided: false);
            draws.EndCamera();
            program.V2 = null;

            recorder.Execute();
            Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));
            Assert.Equal(2, recorder.LastPushConstants);
            cmd.Readback(colorV1, i => v1 = i);
            cmd.Readback(colorV2, i => v2 = i);
            device.EndFrame(cmd);
            device.Native.WaitIdle();
            device.EndFrame(device.BeginFrame(Size, Size)!); // the readbacks arrive
        }
        finally
        {
            GpuInterop.Recorder = null;
        }

        Assert.NotNull(v1);
        Assert.NotNull(v2);
        // The equal-depth pass recoloured every pixel the quad covers in the v1 target; the v2 target has the lit quad.
        var covered = 0;
        var missed = 0;
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
            {
                var a = v1.GetRgba8(x, y);
                var b = v2.GetRgba8(x, y);
                if (a == new Color(0, 0, 0, 255))
                {
                    Assert.Equal(a, b); // background in both
                    continue;
                }
                covered++;
                if (!(a.G > 200 && a.R < 60)) missed++;
            }
        Assert.True(covered > Size * Size / 8, $"The quad covers only {covered} pixels.");
        Assert.True(missed == 0, $"{missed} of {covered} pixels: the v2 draw's depth isn't exactly the v1 draw's there");

        // And the lit pixels themselves: the v1 draw again into a fresh target, compared with the v2 draw.
        var again = DrawV1(device, draws, program, mesh, transform, textures, state, rect, lights, cells, indices, fogHeader, fogVolume);
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
                Assert.True(again.GetRgba8(x, y) == v2.GetRgba8(x, y), $"({x}, {y}): v1 {again.GetRgba8(x, y)}, v2 {v2.GetRgba8(x, y)}");
        Assert.NotEqual(new Color(0, 0, 0, 255), v2.GetRgba8(Size / 2, Size / 2));
        device.Native.WaitIdle();
        Assert.True(device.Native.Instance.ValidationErrors == 0, $"{device.Native.Instance.ValidationErrors} Vulkan validation errors (see the log)");
    }

    private static ImageData DrawV1(VulkanGpuDevice device, MeshDraw draws, GpuProgram program, MeshGpu mesh, in Matrix4x4 transform,
        ReadOnlySpan<TextureBinding> textures, in ViewState state, RectI rect, GpuBuffer lights, GpuBuffer cells, GpuBuffer indices, GpuBuffer fogHeader,
        GpuTexture fogVolume)
    {
        var color = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
        var depth = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget));
        var recorder = new FrameRecorder(device);
        ImageData? image = null;
        GpuInterop.Recorder = recorder;
        try
        {
            var cmd = device.BeginFrame(Size, Size)!;
            recorder.Begin(cmd);
            Assert.True(draws.BeginCamera(device, color, depth, rect, state, fullTarget: true, clearColor: new Color(0, 0, 0, 255), targetClear: new Color(0, 0, 0, 255)));
            draws.SetClusters(lights, cells, indices);
            draws.SetFog(fogHeader, fogVolume);
            var all = program.Begin();
            all.Include(ulong.MaxValue, true);
            GpuInterop.Commands(device)!.PushUniforms(all.Done());
            draws.Draw(mesh, program, transform, new Color(255, 230, 210, 255), textures, twoSided: false);
            draws.EndCamera();
            recorder.Execute();
            cmd.Readback(color, i => image = i);
            device.EndFrame(cmd);
            device.Native.WaitIdle();
            device.EndFrame(device.BeginFrame(Size, Size)!);
        }
        finally
        {
            GpuInterop.Recorder = null;
        }
        return image ?? throw new InvalidOperationException("No readback.");
    }
}

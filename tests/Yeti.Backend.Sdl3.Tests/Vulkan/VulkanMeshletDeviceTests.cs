using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend.Vulkan;
using Yeti.Graphics;
using Yeti.Tools.Sdl3ShaderSeed;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23 A7 (D-077): GPU-driven meshlets on the native device. The meshlet self-test (task-shader culling through the
/// payload, a GPU-written draw count) passes; and the lit twin's mesh-shader variant, drawn through the frame recorder as
/// the renderer draws it, gives exactly the classic v2 draw's pixels and depth (an Equal depth test over the classic
/// draw's depth covers every pixel), single and instanced, with part of the mesh outside the frustum (frustum culling) and
/// seen from one side (cone culling). On a real GPU with mesh shaders, with the validation layers when installed; skipped
/// elsewhere. In the SDL3 device collection (serial).
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class VulkanMeshletDeviceTests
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

    private static void AssertNoValidationErrors(VulkanGpuDevice device)
    {
        device.Native.WaitIdle();
        Assert.True(device.Native.Instance.ValidationErrors == 0, $"{device.Native.Instance.ValidationErrors} Vulkan validation errors (see the log)");
    }

    [Fact]
    public void The_meshlet_self_test_passes()
    {
        using var device = Make();
        var result = MeshletSelfTest.Execute(device, Size, Size);
        Assert.True(result.Passed, result.Report);
        Assert.Contains("indirect count", result.Report, StringComparison.Ordinal);
        if (device.Caps2.Has(GpuFeatures2.MeshShaders)) Assert.DoesNotContain("skipped", result.Report, StringComparison.Ordinal);
        AssertNoValidationErrors(device);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_lit_twins_meshlet_variant_draws_the_classic_pixels_and_depth(bool instanced)
    {
        using var device = Make();
        if (!device.Caps2.Has(GpuFeatures2.MeshShaders)) Assert.Skip("This GPU has no mesh shaders.");
        var defines = EnginePrograms.LightDefines();
        var program = GpuProgram.Compile(device, EnginePrograms.Read("lit.vert"), EnginePrograms.Read("lit.frag"), defines, "lit", out var log)
            ?? throw new InvalidOperationException(log);
        var (_, vertex2, fragment2, defines2) = LitInterface2.Programs(defines)[0];
        var compiled = device.CreateShader2(new ShaderDesc2(vertex2, fragment2, "lit (v2)", defines2, LitInterface2.Include));
        Assert.True(compiled.Ok, compiled.Log);
        var (name, task, meshStage, fragment, meshDefines) = LitInterface2.MeshletPrograms(defines)[0];
        var meshlet = device.CreateShader2(new ShaderDesc2("", fragment, name, meshDefines, LitInterface2.Include, meshStage, task));
        Assert.True(meshlet.Ok, meshlet.Log);
        var twin = new V2Twin(compiled.Shader, V2ProgramKind.Lit, false, program, defines);

        var w = program.Begin();
        w.Set(program.Find("viewPos"), new Vector3(0.4f, 0.6f, 3.2f));
        w.Set(program.Find("ambient"), new Vector3(0.25f, 0.27f, 0.3f));
        w.Set(program.Find("ambientGround"), new Vector3(0.1f, 0.08f, 0.05f));
        w.Set(program.Find("dirCount"), 1);
        w.SetArray(program.Find("dirDirection"), [Vector3.Normalize(new Vector3(-0.3f, -0.6f, -1f))]);
        w.SetArray(program.Find("dirColor"), [new Vector3(1f, 0.9f, 0.8f)]);
        w.Set(program.Find("shadowLight"), -1);
        w.Set(program.Find("yetiLightModel"), 1);
        w.Set(program.Find("flipFacing"), 1);
        w.Set(program.Find("yetiPbr"), new Vector4(0.3f, 0.45f, 1f, 1f));
        program.Push(w);
        program.ViewVersion++;

        // A sphere of 32×32 (a couple of dozen meshlets), its vertex colours white, placed half outside the view on the right.
        var data = MeshGen.Sphere(1f, 32, 32);
        var mesh = Upload(device, data);
        var lights = device.CreateBuffer(new BufferDesc(64, BufferUsage.Storage), new byte[64]);
        var cells = device.CreateBuffer(new BufferDesc(256, BufferUsage.Storage), new byte[256]);
        var indices = device.CreateBuffer(new BufferDesc(16, BufferUsage.Storage), new byte[16]);
        var fogHeader = device.CreateBuffer(new BufferDesc(128, BufferUsage.Storage), new byte[128]);
        var fogVolume = device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba16F, TextureUsage.Storage, Depth: 2));
        var rect = new RectI(0, 0, Size, Size);
        GpuTexture Target(TextureFormat format) => device.CreateTexture(new TextureDesc(Size, Size, format, TextureUsage.Sampled | TextureUsage.RenderTarget));
        var (colorA, depthA, colorB, depthB) = (Target(TextureFormat.Rgba8), Target(TextureFormat.Depth24), Target(TextureFormat.Rgba8), Target(TextureFormat.Depth24));
        var view = Matrix4x4.CreateLookAt(new Vector3(0.4f, 0.6f, 3.2f), new Vector3(0, 0, 0), Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(0.8f, 1f, 0.1f, 50f);
        var state = ViewState.Create(view, projection, offscreen: true, device.Conventions, rect, null);
        var transform = Matrix4x4.Transpose(Matrix4x4.CreateRotationY(0.4f) * Matrix4x4.CreateTranslation(0.9f, 0, 0));
        TextureBinding[] textures = [new TextureBinding(TextureUnits.Albedo, device.White)];
        InstanceData[] instances =
        [
            new() { World = Matrix4x4.CreateRotationY(0.4f) * Matrix4x4.CreateTranslation(0.9f, 0, 0), Color = InstanceData.Pack(new Color(255, 200, 150, 255)) },
            new() { World = Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(-0.8f, 0.3f, 0.5f), Color = InstanceData.Pack(new Color(120, 255, 180, 255)) },
        ];

        var draws = new MeshDraw { Meshlets = new MeshletRendering { Mode = MeshletRenderingMode.Auto } };
        var recorder = new FrameRecorder(device);
        ImageData? a = null, b = null;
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
            void Sphere()
            {
                if (instanced) draws.DrawInstanced(mesh, program, Color.White, textures, twoSided: false, instances, 64);
                else draws.Draw(mesh, program, transform, Color.White, textures, twoSided: false);
            }
            program.V2 = twin;

            // A: the classic v2 draw, then the meshlet draw over it, unlit green, with an Equal depth test.
            Camera(colorA, depthA);
            Sphere();
            twin.Meshlet = meshlet.Shader;
            var before = draws.MeshletDraws;
            var unlit = program.Begin();
            unlit.Set(program.Find("unlit"), 1);
            program.Push(unlit);
            if (instanced) draws.DrawInstanced(mesh, program, new Color(0, 255, 0, 255), textures, twoSided: false, instances, 64);
            else draws.DrawWithState(mesh, program, transform, new Color(0, 255, 0, 255), textures, new DepthState(true, false, CompareOp.Equal), draws.View.Cull);
            unlit = program.Begin();
            unlit.Set(program.Find("unlit"), 0);
            program.Push(unlit);
            draws.EndCamera();

            // B: the meshlet draw, lit, into its own target.
            Camera(colorB, depthB);
            Sphere();
            draws.EndCamera();
            Assert.Equal(before + 2, draws.MeshletDraws); // the overlay and the lit draw
            twin.Meshlet = null;

            recorder.Execute();
            Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));
            cmd.Readback(colorA, i => a = i);
            cmd.Readback(colorB, i => b = i);
            device.EndFrame(cmd);
            device.Native.WaitIdle();
            device.EndFrame(device.BeginFrame(Size, Size)!); // the readbacks arrive
        }
        finally
        {
            GpuInterop.Recorder = null;
            program.V2 = null;
        }
        Assert.NotNull(a);
        Assert.NotNull(b);

        if (!instanced)
        {
            // Every pixel the classic draw covered was recoloured by the meshlet draw at Equal depth: the same depth, bit for bit.
            var covered = 0;
            var missed = 0;
            for (var y = 0; y < Size; y++)
                for (var x = 0; x < Size; x++)
                {
                    var p = a.GetRgba8(x, y);
                    if (p == new Color(0, 0, 0, 255)) continue;
                    covered++;
                    if (!(p.G > 200 && p.R < 60)) missed++;
                }
            Assert.True(covered > Size * Size / 8, $"The sphere covers only {covered} pixels.");
            Assert.True(missed == 0, $"{missed} of {covered} pixels: the meshlet draw's depth isn't exactly the classic draw's there");
        }

        // And the lit pixels: the classic draw again into a fresh target, compared with the meshlet draw.
        var classic = DrawClassic(device, draws, program, twin, mesh, transform, textures, state, rect, lights, cells, indices, fogHeader, fogVolume, instanced, instances);
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
                Assert.True(classic.GetRgba8(x, y) == b.GetRgba8(x, y), $"({x}, {y}): classic {classic.GetRgba8(x, y)}, meshlets {b.GetRgba8(x, y)}");
        Assert.NotEqual(new Color(0, 0, 0, 255), b.GetRgba8(Size / 2, Size / 2));
        AssertNoValidationErrors(device);
    }

    /// <summary>
    /// M23b B0: two-pass Hi-Z occlusion. A sphere of meshlets behind a wall (a classic draw), the camera sliding sideways
    /// over five frames (the wall low and to the left, so a flipped pyramid would show): every frame's meshlet image is exactly the classic draw's (no holes, nothing pops in late), the
    /// first frame (no history) draws everything early, later frames cull the meshlets behind the wall (the GPU's
    /// counters), and every meshlet is accounted for exactly once. Two more spheres are drawn instanced. Through the mesh
    /// shaders, and through the compute + drawIndexedIndirectCount fallback (forced, as on a GPU without mesh shaders).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Two_pass_occlusion_culls_hidden_meshlets_and_keeps_the_classic_pixels_while_the_camera_moves(bool fallback)
    {
        const int size = 128;
        using var device = Make();
        if (!fallback && !device.Caps2.Has(GpuFeatures2.MeshShaders)) Assert.Skip("This GPU has no mesh shaders.");
        if (fallback && !device.Caps2.Has(GpuFeatures2.DrawIndirectCount)) Assert.Skip("This GPU has no draw counts from buffers.");
        var (program, twin, meshlet) = Lit(device);
        var cull = fallback ? LitInterface2.CompileMeshletCull(device, EnginePrograms.LightDefines(), null) : null;
        Assert.True(!fallback || cull != null, "the cull kernel compiles");
        var sphere = Upload(device, MeshGen.Sphere(1f, 48, 48), fallback);
        InstanceData[] instances =
        [
            new() { World = Matrix4x4.CreateScale(0.4f) * Matrix4x4.CreateTranslation(0.9f, 0.6f, -0.5f), Color = InstanceData.Pack(new Color(255, 200, 150, 255)) },
            new() { World = Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(-0.9f, -0.5f, -0.8f), Color = InstanceData.Pack(new Color(120, 255, 180, 255)) },
        ];
        var wallData = MeshGen.Cube(1.6f, 1.6f, 0.2f);
        var wall = new MeshGpu { VertexCount = wallData.VertexCount, IndexCount = wallData.Indices!.Length };
        wall.Streams[0] = device.CreateBuffer(new BufferDesc(wallData.VertexCount * 12, BufferUsage.Vertex), MemoryMarshal.AsBytes(wallData.Vertices.AsSpan()));
        wall.Streams[1] = device.CreateBuffer(new BufferDesc(wallData.VertexCount * 8, BufferUsage.Vertex), MemoryMarshal.AsBytes(wallData.TexCoords.AsSpan()));
        wall.Streams[2] = device.CreateBuffer(new BufferDesc(wallData.VertexCount * 12, BufferUsage.Vertex), MemoryMarshal.AsBytes(wallData.Normals.AsSpan()));
        wall.Indices = device.CreateBuffer(new BufferDesc(wallData.Indices.Length * 2, BufferUsage.Index), MemoryMarshal.AsBytes(wallData.Indices.AsSpan()));
        var (lights, cells, indices, fogHeader, fogVolume) = Placeholders(device);
        var rect = new RectI(0, 0, size, size);
        GpuTexture Target(TextureFormat format) => device.CreateTexture(new TextureDesc(size, size, format, TextureUsage.Sampled | TextureUsage.RenderTarget));
        var (colorA, depthA, colorB, depthB) = (Target(TextureFormat.Rgba8), Target(TextureFormat.Depth24), Target(TextureFormat.Rgba8), Target(TextureFormat.Depth24));
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(0.9f, 1f, 0.1f, 50f);
        TextureBinding[] textures = [new TextureBinding(TextureUnits.Albedo, device.White)];
        var sphereAt = Matrix4x4.Transpose(Matrix4x4.CreateTranslation(0, 0, -1.5f));
        var wallAt = Matrix4x4.Transpose(Matrix4x4.CreateTranslation(-0.5f, -0.7f, 0.6f));
        var settings = new MeshletRendering { Mode = MeshletRenderingMode.Auto, GpuStatistics = true, OcclusionMinMeshlets = 0 };
        var draws = new MeshDraw { Meshlets = settings };
        var recorder = new FrameRecorder(device);
        GpuInterop.Recorder = recorder;
        program.V2 = twin;
        var occludedSeen = 0L;
        const int frames = 5;
        var classic = new ImageData?[frames];
        var culled = new ImageData?[frames];
        try
        {
            for (var frame = 0; frame < frames; frame++)
            {
                var eye = new Vector3(-0.45f + frame * 0.2f, 0.2f, 3.5f);
                var state = ViewState.Create(Matrix4x4.CreateLookAt(eye, new Vector3(eye.X * 0.5f, 0, 0), Vector3.UnitY), projection, offscreen: true,
                    device.Conventions, rect, null);
                var cmd = device.BeginFrame(size, size)!;
                recorder.Begin(cmd);
                foreach (var withMeshlets in new[] { false, true })
                {
                    twin.Meshlet = withMeshlets && !fallback ? meshlet : null;
                    draws.MeshletCullKernel = withMeshlets && fallback ? cull!.Value : default;
                    draws.OcclusionKey = withMeshlets ? 7 : -1;
                    Assert.True(draws.BeginCamera(device, withMeshlets ? colorB : colorA, withMeshlets ? depthB : depthA, rect, state, fullTarget: true,
                        clearColor: new Color(0, 0, 0, 255), targetClear: new Color(0, 0, 0, 255)));
                    draws.SetClusters(lights, cells, indices);
                    draws.SetFog(fogHeader, fogVolume);
                    draws.Draw(wall, program, wallAt, new Color(90, 120, 200, 255), textures, twoSided: false);
                    draws.Draw(sphere, program, sphereAt, Color.White, textures, twoSided: false);
                    draws.DrawInstanced(sphere, program, Color.White, textures, twoSided: false, instances, 64);
                    Assert.Equal(withMeshlets ? 2 : 0, fallback ? draws.PendingCulledDraws : draws.PendingLateDraws);
                    draws.FinishOcclusion();
                    Assert.Equal(0, draws.PendingLateDraws + draws.PendingCulledDraws);
                    draws.EndCamera();
                }
                recorder.Execute();
                Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));
                var f = frame;
                cmd.Readback(colorA, i => classic[f] = i);
                cmd.Readback(colorB, i => culled[f] = i);
                device.EndFrame(cmd); // delivered at a later frame's end
                var counters = draws.Occlusion!.ReadCounters()!; // waits for this frame
                Assert.Equal(sphere.Meshlets!.Count * 3, counters.Sum());
                if (frame == 0) Assert.Equal(0, counters[1] + counters[2]); // no history: all drawn early
                Assert.Equal(frame + 1, draws.Occlusion.Builds); // one pyramid per frame
                occludedSeen += counters[2];
            }
            device.Native.WaitIdle();
            device.EndFrame(device.BeginFrame(size, size)!); // the readbacks arrive
        }
        finally
        {
            GpuInterop.Recorder = null;
            program.V2 = null;
            twin.Meshlet = null;
        }
        for (var frame = 0; frame < frames; frame++)
        {
            Assert.NotNull(classic[frame]);
            Assert.NotNull(culled[frame]);
            var (a, b) = (classic[frame]!, culled[frame]!);
            for (var y = 0; y < size; y++)
                for (var x = 0; x < size; x++)
                    Assert.True(a.GetRgba8(x, y) == b.GetRgba8(x, y), $"frame {frame} ({x}, {y}): classic {a.GetRgba8(x, y)}, meshlets {b.GetRgba8(x, y)}");
        }
        Assert.True(occludedSeen > 0, "the wall hid no meshlet");
        draws.Unload();
        Assert.True(draws.Occlusion == null);
        Assert.True(occludedSeen > 0, "the wall hid no meshlet");
        AssertNoValidationErrors(device);
    }

    /// <summary>The light, cluster and fog placeholders a lit v2 camera binds.</summary>
    private static (GpuBuffer, GpuBuffer, GpuBuffer, GpuBuffer, GpuTexture) Placeholders(VulkanGpuDevice device) => (
        device.CreateBuffer(new BufferDesc(64, BufferUsage.Storage), new byte[64]), device.CreateBuffer(new BufferDesc(256, BufferUsage.Storage), new byte[256]),
        device.CreateBuffer(new BufferDesc(16, BufferUsage.Storage), new byte[16]), device.CreateBuffer(new BufferDesc(128, BufferUsage.Storage), new byte[128]),
        device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba16F, TextureUsage.Storage, Depth: 2)));

    /// <summary>The lit program with its v2 twin and the twin's meshlet variant, its view lit by one light.</summary>
    private static (GpuProgram Program, V2Twin Twin, GpuShader Meshlet) Lit(VulkanGpuDevice device)
    {
        var defines = EnginePrograms.LightDefines();
        var program = GpuProgram.Compile(device, EnginePrograms.Read("lit.vert"), EnginePrograms.Read("lit.frag"), defines, "lit", out var log)
            ?? throw new InvalidOperationException(log);
        var (_, vertex2, fragment2, defines2) = LitInterface2.Programs(defines)[0];
        var compiled = device.CreateShader2(new ShaderDesc2(vertex2, fragment2, "lit (v2)", defines2, LitInterface2.Include));
        Assert.True(compiled.Ok, compiled.Log);
        var (name, task, meshStage, fragment, meshDefines) = LitInterface2.MeshletPrograms(defines)[0];
        var meshlet = device.CreateShader2(new ShaderDesc2("", fragment, name, meshDefines, LitInterface2.Include, meshStage, task));
        Assert.True(meshlet.Ok, meshlet.Log);
        var w = program.Begin();
        w.Set(program.Find("viewPos"), new Vector3(0, 0.2f, 3.5f));
        w.Set(program.Find("ambient"), new Vector3(0.25f, 0.27f, 0.3f));
        w.Set(program.Find("ambientGround"), new Vector3(0.1f, 0.08f, 0.05f));
        w.Set(program.Find("dirCount"), 1);
        w.SetArray(program.Find("dirDirection"), [Vector3.Normalize(new Vector3(-0.3f, -0.6f, -1f))]);
        w.SetArray(program.Find("dirColor"), [new Vector3(1f, 0.9f, 0.8f)]);
        w.Set(program.Find("shadowLight"), -1);
        w.Set(program.Find("yetiLightModel"), 1);
        w.Set(program.Find("flipFacing"), 1);
        w.Set(program.Find("yetiPbr"), new Vector4(0.3f, 0.45f, 1f, 1f));
        program.Push(w);
        program.ViewVersion++;
        return (program, new V2Twin(compiled.Shader, V2ProgramKind.Lit, false, program, defines), meshlet.Shader);
    }

    /// <summary>A mesh's buffers and its meshlet buffer (load-time meshlets), as <c>GpuInterop.UploadMesh</c> makes them.</summary>
    private static MeshGpu Upload(VulkanGpuDevice device, MeshData data, bool fallback = false)
    {
        var n = data.VertexCount;
        var mesh = new MeshGpu { VertexCount = n }; // raylib's generated sphere is unindexed: drawn as a vertex list
        mesh.Streams[0] = device.CreateBuffer(new BufferDesc(n * 12, BufferUsage.Vertex), MemoryMarshal.AsBytes(data.Vertices.AsSpan()));
        mesh.Streams[1] = device.CreateBuffer(new BufferDesc(n * 8, BufferUsage.Vertex), MemoryMarshal.AsBytes(data.TexCoords.AsSpan()));
        mesh.Streams[2] = device.CreateBuffer(new BufferDesc(n * 12, BufferUsage.Vertex), MemoryMarshal.AsBytes(data.Normals.AsSpan()));
        var meshlets = Graphics.MeshletBuilder.Build(data)!;
        Assert.True(meshlets.Meshlets.Length > 8, $"{meshlets.Meshlets.Length} meshlets");
        var words = MeshletBuffer.Build(data, meshlets, meshIndices: fallback);
        mesh.Meshlets = new MeshletGpu
        {
            Buffer = device.CreateBuffer(new BufferDesc(words.Length * 4, fallback ? BufferUsage.Storage | BufferUsage.Index : BufferUsage.Storage),
                MemoryMarshal.AsBytes(words.AsSpan())),
            Count = meshlets.Meshlets.Length, Cpu = meshlets, OpaqueColors = true,
            IndexOffset = fallback ? (int)words[MeshletBuffer.MeshIndices] * 4 : -1,
        };
        return mesh;
    }

    private static ImageData DrawClassic(VulkanGpuDevice device, MeshDraw draws, GpuProgram program, V2Twin twin, MeshGpu mesh, Matrix4x4 transform,
        ReadOnlySpan<TextureBinding> textures, ViewState state, RectI rect, GpuBuffer lights, GpuBuffer cells, GpuBuffer indices, GpuBuffer fogHeader,
        GpuTexture fogVolume, bool instanced, InstanceData[] instances)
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
            program.V2 = twin;
            Assert.True(draws.BeginCamera(device, color, depth, rect, state, fullTarget: true, clearColor: new Color(0, 0, 0, 255), targetClear: new Color(0, 0, 0, 255)));
            draws.SetClusters(lights, cells, indices);
            draws.SetFog(fogHeader, fogVolume);
            if (instanced) draws.DrawInstanced(mesh, program, Color.White, textures, twoSided: false, instances, 64);
            else draws.Draw(mesh, program, transform, Color.White, textures, twoSided: false);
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
            program.V2 = null;
        }
        return image!;
    }
}

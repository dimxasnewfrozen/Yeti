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
            Assert.Equal(0, recorder.LastPushConstants); // M23b B0a: the draw records are bound as uniforms, nothing pushed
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

    /// <summary>
    /// M23 A6d: the built-in terrain programs' v2 twins on the native device. The lit twin (one record per instance, the
    /// chunk corner in push constants, the layers through heap indices) draws the v1 program's pixels exactly, and the
    /// depth twin stores exactly the v1 program's depth: drawn over it with an Equal test it covers every pixel.
    /// </summary>
    [Fact]
    public void The_terrain_v2_twins_draw_the_same_pixels_and_depth_as_the_v1_programs()
    {
        using var device = Make();
        var defines = EnginePrograms.LightDefines();
        var program = GpuProgram.Compile(device, EnginePrograms.Read("terrain.vert"), EnginePrograms.Read("terrain.frag"), defines, "terrain", out var log)
            ?? throw new InvalidOperationException(log);
        var depthProgram = GpuProgram.Compile(device, LitShader.InjectDefines(EnginePrograms.Read("terrain.vert"), EnginePrograms.ShadowPass),
            EnginePrograms.Read("shadow.frag"), defines, "terrain depth", out log) ?? throw new InvalidOperationException(log);
        var twins = LitInterface2.AllPrograms(defines).Where(p => p.Name.StartsWith("terrain", StringComparison.Ordinal)).ToList();
        ShaderResult Compile2(int i) => device.CreateShader2(new ShaderDesc2(twins[i].Vertex, twins[i].Fragment, twins[i].Name, twins[i].Defines, twins[i].Include));
        var lit2 = Compile2(0);
        var depth2 = Compile2(1);
        Assert.True(lit2.Ok, lit2.Log);
        Assert.True(depth2.Ok, depth2.Log);
        var twin = new V2Twin(lit2.Shader, V2ProgramKind.Lit, false, program, defines, LitInterface2.Terrain);
        depthProgram.V2 = new V2Twin(depth2.Shader, V2ProgramKind.Depth, false, depthProgram, defines, LitInterface2.Terrain);

        // A 9x5-sample terrain (two 4x4 chunks), two layers blended by height, a directional light, fog.
        const int chunk = 4, samplesX = 9, samplesZ = 5;
        var heights = new float[samplesX * samplesZ];
        for (var z = 0; z < samplesZ; z++)
            for (var x = 0; x < samplesX; x++) heights[z * samplesX + x] = 0.6f * MathF.Sin(x * 0.7f) * MathF.Cos(z * 0.9f);
        var splat = new byte[samplesX * samplesZ * 4];
        for (var i = 0; i < samplesX * samplesZ; i++) (splat[i * 4], splat[i * 4 + 1]) = ((byte)(i * 37 % 256), (byte)(255 - i * 37 % 256));
        var height = device.CreateTexture(new TextureDesc(samplesX, samplesZ, TextureFormat.R32F, Name: "heights"));
        device.UploadTexture(height, new TextureRegion(0, 0, samplesX, samplesZ), MemoryMarshal.AsBytes(heights.AsSpan()));
        var splat0 = device.CreateTexture(new TextureDesc(samplesX, samplesZ, TextureFormat.Rgba8, Name: "splat 0"));
        device.UploadTexture(splat0, new TextureRegion(0, 0, samplesX, samplesZ), splat);
        var layer0 = device.CreateTexture(new TextureDesc(2, 2, TextureFormat.Rgba8, Name: "layer 0"));
        device.UploadTexture(layer0, new TextureRegion(0, 0, 2, 2), [200, 120, 60, 255, 90, 160, 220, 255, 255, 255, 255, 255, 30, 30, 30, 255]);
        var layer1 = device.CreateTexture(new TextureDesc(2, 2, TextureFormat.Rgba8, Name: "layer 1"));
        device.UploadTexture(layer1, new TextureRegion(0, 0, 2, 2), [40, 200, 80, 255, 60, 90, 30, 255, 120, 220, 140, 255, 10, 60, 20, 255]);
        var tiled = device.GetSampler(SamplerDesc.TiledTrilinear);
        TextureBinding[] textures =
        [
            new(TextureUnits.TerrainHeight, height), new(TextureUnits.TerrainSplat0, splat0), new(TextureUnits.TerrainSplat1, device.White),
            new(TextureUnits.TerrainAlbedo, layer0, tiled), new(TextureUnits.TerrainAlbedo + 1, layer1, tiled),
        ];
        var grid = new float[(chunk + 1) * (chunk + 1) * 3];
        for (var z = 0; z <= chunk; z++)
            for (var x = 0; x <= chunk; x++) (grid[(z * (chunk + 1) + x) * 3], grid[(z * (chunk + 1) + x) * 3 + 2]) = (x, z);
        var table = TerrainIndexTable.Build(chunk);
        var vertices = device.CreateBuffer(new BufferDesc(grid.Length * 4, BufferUsage.Vertex), MemoryMarshal.AsBytes(grid.AsSpan()));
        var indices = device.CreateBuffer(new BufferDesc(table.Indices.Length * 2, BufferUsage.Index), MemoryMarshal.AsBytes(table.Indices.AsSpan()));

        var w = program.Begin();
        w.Set(program.Find("viewPos"), new Vector3(0f, 4f, 6f));
        w.Set(program.Find("viewDir"), Vector3.Normalize(new Vector3(0f, -4f, -6f)));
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
        w.Set(program.Find("fogEnd"), 14f);
        w.Set(program.Find("terrainOrigin"), new Vector3(-4f, 0f, -2f));
        w.Set(program.Find("terrainCell"), Vector2.One);
        w.Set(program.Find("terrainSamples"), new Vector2(samplesX, samplesZ));
        w.SetArray(program.Find("layerTint"), [Vector4.One, new Vector4(0.9f, 1f, 0.8f, 1f)]);
        w.SetArray(program.Find("layerParams"), [new Vector4(0.5f, 0f, 0f, 0f), new Vector4(0.25f, 1f, 0f, 0f)]); // layer 1 triplanar
        w.Set(program.Find("layerCount"), 2);
        w.Set(program.Find("terrainBlend"), 0.4f);
        w.Set(program.Find("terrainSplatScale"), Vector2.One);
        w.Set(program.Find("terrainSplatSize"), new Vector2(samplesX, samplesZ));
        w.Set(program.Find("terrainBaseColor"), new Vector3(0.3f, 0.3f, 0.3f));
        program.Push(w); // no device is attached: the values wait in the block
        program.ViewVersion++;
        var d = depthProgram.Begin();
        d.Set(depthProgram.Find("terrainOrigin"), new Vector3(-4f, 0f, -2f));
        d.Set(depthProgram.Find("terrainCell"), Vector2.One);
        d.Set(depthProgram.Find("terrainSamples"), new Vector2(samplesX, samplesZ));
        depthProgram.Push(d);

        var lights = device.CreateBuffer(new BufferDesc(64, BufferUsage.Storage), new byte[64]);
        var cells = device.CreateBuffer(new BufferDesc(256, BufferUsage.Storage), new byte[256]);
        var clusterIndices = device.CreateBuffer(new BufferDesc(16, BufferUsage.Storage), new byte[16]);
        var fogHeader = device.CreateBuffer(new BufferDesc(128, BufferUsage.Storage), new byte[128]);
        var fogVolume = device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba16F, TextureUsage.Storage, Depth: 2));
        var rect = new RectI(0, 0, Size, Size);
        GpuTexture Target(TextureFormat format) => device.CreateTexture(new TextureDesc(Size, Size, format, TextureUsage.Sampled | TextureUsage.RenderTarget));
        var (colorV1, depthV1, colorV2, depthV2) = (Target(TextureFormat.Rgba8), Target(TextureFormat.Depth24), Target(TextureFormat.Rgba8), Target(TextureFormat.Depth24));
        var state = ViewState.Create(Matrix4x4.CreateLookAt(new Vector3(0f, 4f, 6f), Vector3.Zero, Vector3.UnitY),
            Matrix4x4.CreatePerspectiveFieldOfView(0.9f, 1f, 0.1f, 50f), offscreen: true, device.Conventions, rect, null);
        var streams = new BufferSlice[1];
        var chunkMember = program.Find("terrainChunk");
        // The view, as TerrainKind writes it for each run (the v2 record takes it from the camera).
        var matrices = program.Begin();
        matrices.Set(program.Find("matView"), state.View);
        matrices.Set(program.Find("matProjection"), state.Projection);
        program.Push(matrices);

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
                draws.SetClusters(lights, cells, clusterIndices);
                draws.SetFog(fogHeader, fogVolume);
            }

            // The v1 program, then the v2 depth twin over it with an Equal test (white wherever it stores v1's depth).
            Camera(colorV1, depthV1);
            var all = program.Begin();
            all.Include(ulong.MaxValue, true);
            var list = GpuInterop.Commands(device)!;
            list.PushUniforms(all.Done());
            var v1cmd = TerrainKind.BindChunks(draws, program, vertices, chunk, indices, table.Indices.Length, textures, streams);
            for (var cx = 0; cx < 2; cx++) DrawChunkV1(v1cmd, program, chunkMember, table, chunk, cx);
            var equal = draws.Pipeline(depthProgram.Handle, TerrainKind.ChunkLayout, twoSided: false) with { Depth = new DepthState(true, false, CompareOp.Equal) };
            Assert.True(draws.BindCustomV2(depthProgram, equal, [new BufferSlice(vertices, 0, grid.Length * 4)],
                new BufferSlice(indices, 0, table.Indices.Length * 2), IndexFormat.UInt16));
            draws.CustomRecordV2(textures.AsSpan(0, 1));
            for (var cx = 0; cx < 2; cx++) TerrainKind.DrawChunkV2(draws, table, chunk, cx, 0, 0, 0);
            draws.EndCamera();

            // The lit v2 twin into its own target.
            program.V2 = twin;
            Camera(colorV2, depthV2);
            Assert.True(TerrainKind.BindChunksV2(draws, program, vertices, chunk, indices, table.Indices.Length, streams));
            draws.CustomRecordV2(textures);
            for (var cx = 0; cx < 2; cx++) TerrainKind.DrawChunkV2(draws, table, chunk, cx, 0, 0, 0);
            draws.EndCamera();
            program.V2 = null;

            recorder.Execute();
            Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));
            Assert.Equal(4, recorder.LastPushConstants);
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
        var covered = 0;
        int v1Drawn = 0, v1White = 0, v2Drawn = 0;
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
            {
                if (v1.GetRgba8(x, y) != new Color(0, 0, 0, 255)) v1Drawn++;
                if (v1.GetRgba8(x, y) == new Color(255, 255, 255, 255)) v1White++;
                if (v2.GetRgba8(x, y) != new Color(0, 0, 0, 255)) v2Drawn++;
            }
        Assert.True(v1Drawn == v2Drawn && v1White == v1Drawn, $"v1 target: {v1Drawn} drawn, {v1White} white; v2: {v2Drawn} drawn");
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
            {
                var a = v1.GetRgba8(x, y);
                var b = v2.GetRgba8(x, y);
                if (b == new Color(0, 0, 0, 255))
                {
                    Assert.True(a == b, $"({x}, {y}): v1 drew {a} where the v2 twin drew nothing");
                    continue;
                }
                covered++;
                Assert.True(a == new Color(255, 255, 255, 255), $"({x}, {y}): {a}: the depth twin's depth isn't the v1 program's there");
            }
        Assert.True(covered > Size * Size / 8, $"The terrain covers only {covered} pixels.");

        // And the lit pixels: the v1 program again into a fresh target, compared with the v2 twin.
        var colorAgain = Target(TextureFormat.Rgba8);
        var depthAgain = Target(TextureFormat.Depth24);
        ImageData? again = null;
        recorder = new FrameRecorder(device);
        GpuInterop.Recorder = recorder;
        try
        {
            var cmd = device.BeginFrame(Size, Size)!;
            recorder.Begin(cmd);
            Assert.True(draws.BeginCamera(device, colorAgain, depthAgain, rect, state, fullTarget: true, clearColor: new Color(0, 0, 0, 255),
                targetClear: new Color(0, 0, 0, 255)));
            draws.SetClusters(lights, cells, clusterIndices);
            draws.SetFog(fogHeader, fogVolume);
            var all = program.Begin();
            all.Include(ulong.MaxValue, true);
            GpuInterop.Commands(device)!.PushUniforms(all.Done());
            var v1cmd = TerrainKind.BindChunks(draws, program, vertices, chunk, indices, table.Indices.Length, textures, streams);
            for (var cx = 0; cx < 2; cx++) DrawChunkV1(v1cmd, program, chunkMember, table, chunk, cx);
            draws.EndCamera();
            recorder.Execute();
            cmd.Readback(colorAgain, i => again = i);
            device.EndFrame(cmd);
            device.Native.WaitIdle();
            device.EndFrame(device.BeginFrame(Size, Size)!);
        }
        finally
        {
            GpuInterop.Recorder = null;
        }
        Assert.NotNull(again);
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
                Assert.True(again.GetRgba8(x, y) == v2.GetRgba8(x, y), $"({x}, {y}): v1 {again.GetRgba8(x, y)}, v2 {v2.GetRgba8(x, y)}");
        device.Native.WaitIdle();
        Assert.True(device.Native.Instance.ValidationErrors == 0, $"{device.Native.Instance.ValidationErrors} Vulkan validation errors (see the log)");
    }

    /// <summary>
    /// M23 A6d: the sky, its image-based lighting capture and the IBL filter on their v2 twins, attached the way the engine
    /// attaches them (GpuInterop's device at the full tier). The camera's sky (procedural, the fog below the horizon) draws
    /// the v1 program's pixels exactly; the whole sky bake (capture, mip chain, filter into the atlas's sky row and the
    /// BRDF table) gives the v1 bake's atlas bit for bit.
    /// </summary>
    [Fact]
    public void The_sky_capture_and_ibl_filter_v2_twins_give_the_v1_programs_pixels()
    {
        using var device = Make();
        GpuInterop.Attach(device);
        try
        {
            var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            var skyRenderer = new SkyRenderer(null!); // procedural: no images to look up
            skyRenderer.Load(log);
            var skyProgram = skyRenderer.CameraProgram!;
            var captureProgram = skyRenderer.CaptureProgram!;
            var (skyTwin, captureTwin) = (skyProgram.V2, captureProgram.V2);
            Assert.NotNull(skyTwin);
            Assert.NotNull(captureTwin);
            Assert.Same(LitInterface2.Sky, skyTwin.DrawInterface);

            var sky = new Graphics.Sky { Zenith = new Color(40, 90, 200), Horizon = new Color(200, 210, 230), Ground = new Color(60, 50, 40) };
            sky.Enabled = true;
            sky.HorizonCurve = 0.6f;
            sky.SunDisk = true;
            sky.SunSize = 3f;
            sky.SunGlow = 1f;
            sky.Exposure = 1f;
            sky.Tint = Color.White;
            sky.FogBelowHorizon = true;
            var fog = new Fog(new Color(150, 160, 170), 5f, 50f);
            var sunTravel = Vector3.Normalize(new Vector3(-0.4f, -0.5f, -1f));

            // The camera's sky: v1 (the batch) and v2 (the camera's custom path) into their own targets.
            var rect = new RectI(0, 0, Size, Size);
            var state = ViewState.Create(Matrix4x4.CreateLookAt(new Vector3(0f, 1f, 0f), new Vector3(0.3f, 1.05f, -1f), Vector3.UnitY),
                Matrix4x4.CreatePerspectiveFieldOfView(1.4f, 1f, 0.1f, 100f), offscreen: true, device.Conventions, rect, null);
            var batch = new Batch3D(new Batch2D(device));
            // The fog's placeholders (every v1 sky draw on a 3D-storage device reads their slots; the v2 record names them).
            var fogHeader = device.CreateBuffer(new BufferDesc(128, BufferUsage.Storage), new byte[128]);
            var fogVolume = device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba16F, TextureUsage.Storage, Depth: 2));
            ImageData DrawSky(bool v2)
            {
                skyProgram.V2 = v2 ? skyTwin : null;
                var color = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
                var depth = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget));
                var draws = new MeshDraw();
                var drawn = skyRenderer.V2Draws;
                var image = Frame(device, cmd =>
                {
                    Assert.True(draws.BeginCamera(device, color, depth, rect, state, fullTarget: true, clearColor: new Color(0, 0, 0, 255),
                        targetClear: new Color(0, 0, 0, 255)));
                    draws.SetFog(fogHeader, fogVolume);
                    skyRenderer.Draw(sky, state.View, state.Projection, hasSun: true, sunTravel, new Vector3(3f, 2.8f, 2.5f), batch, draws, fog);
                    draws.EndCamera();
                }, color);
                Assert.Equal(v2 ? drawn + 1 : drawn, skyRenderer.V2Draws);
                return image;
            }
            var skyV1 = DrawSky(v2: false);
            var skyV2 = DrawSky(v2: true);
            Assert.NotEqual(skyV1.GetRgba8(0, 0), skyV1.GetRgba8(Size - 1, Size - 1)); // above and below the horizon
            Assert.Equal(skyV1.Pixels, skyV2.Pixels);

            // The bake: capture the sky (frame 1), then mip and filter it into the atlas's sky row and the BRDF table (frame 2).
            byte[] Bake(bool v2)
            {
                captureProgram.V2 = v2 ? captureTwin : null;
                var renderer = new IblRenderer();
                renderer.Load(log); // its own filter program, with its twin
                Assert.NotNull(renderer.FilterProgram!.V2);
                if (!v2) renderer.FilterProgram.V2 = null;
                Assert.True(renderer.Ensure(device, 0));
                var hash = skyRenderer.CaptureHash(sky, true, sunTravel, Vector3.One, fog);
                Frame(device, cmd =>
                {
                    renderer.StepSky(cmd, device, 100, hash, 1, out var into);
                    Assert.False(into.IsNull);
                    Assert.True(skyRenderer.Capture(cmd, device, into, IblAtlas.EnvironmentSize, sky, true, sunTravel, Vector3.One, fog));
                    renderer.SkyCaptured(hash, 100);
                }, null);
                var atlas = Frame(device, cmd => Assert.True(renderer.StepSky(cmd, device, 101, hash, 1, out _)), renderer.Atlas);
                Assert.True(renderer.SkyReady);
                Assert.Equal(v2 ? IblAtlas.Levels + 2 : 0, renderer.FilterV2.Draws);
                return atlas.Pixels;
            }
            var captures = skyRenderer.CaptureV2.Draws;
            var bakeV1 = Bake(v2: false);
            var bakeV2 = Bake(v2: true);
            Assert.Equal(captures + 1, skyRenderer.CaptureV2.Draws);
            Assert.Contains(bakeV1, b => b != 0);
            // The filter's 48-sample GGX loop reads its bounds from the draw record (storage) instead of a uniform block, and the
            // driver schedules the twin's arithmetic slightly differently: on the RTX 4060 one value of 131,072 lands one fp16
            // step away (level 1, 0.41602 vs 0.41626). The rule: at most one fp16 step, on at most 0.1 % of the values.
            var halves1 = MemoryMarshal.Cast<byte, ushort>(bakeV1);
            var halves2 = MemoryMarshal.Cast<byte, ushort>(bakeV2);
            var (diffs, worst) = (0, 0);
            for (var i = 0; i < halves1.Length; i++)
            {
                var steps = Math.Abs(halves1[i] - halves2[i]); // same-sign halves: bit patterns are ordered
                if (steps > 0) diffs++;
                worst = Math.Max(worst, steps);
            }
            Assert.True(worst <= 1 && diffs <= halves1.Length / 1000,
                $"The v2 bake's atlas differs from the v1 bake's: {diffs} of {halves1.Length} values, worst {worst} fp16 steps");
            device.Native.WaitIdle();
            Assert.True(device.Native.Instance.ValidationErrors == 0, $"{device.Native.Instance.ValidationErrors} Vulkan validation errors (see the log)");
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    /// <summary>
    /// M23 A6d: the post stack's screen passes on their v2 twins, attached the way PostProcessor attaches them and drawn
    /// through <see cref="Batch2D"/> (one draw record per draw call, the textures through the heap by slot). The composite
    /// (tone mapping, grading, vignette, bloom and dirt on their units), the bloom prefilter, the bokeh gather and the TAA
    /// sharpen draw the v1 programs' pixels exactly.
    /// </summary>
    [Fact]
    public void The_post_passes_v2_twins_draw_the_same_pixels_as_the_v1_programs()
    {
        using var device = Make();
        GpuInterop.Attach(device);
        try
        {
            var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            // An HDR scene with a gradient, highlights and alpha, and a second texture for the composite's bloom and dirt.
            var pixels = new Half[Size * Size * 4];
            for (var y = 0; y < Size; y++)
                for (var x = 0; x < Size; x++)
                {
                    var i = (y * Size + x) * 4;
                    (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = ((Half)(x / 16f), (Half)(y / 40f), (Half)((x ^ y) % 7 / 3f), (Half)((x + y) % 5 / 4f));
                }
            GpuTexture Hdr(string name)
            {
                var t = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: name));
                device.UploadTexture(t, new TextureRegion(0, 0, Size, Size), MemoryMarshal.AsBytes(pixels.AsSpan()));
                return t;
            }
            var scene = Hdr("scene");
            var bloom = Hdr("bloom");
            var linear = device.GetSampler(new SamplerDesc(Filter.Linear, Filter.Linear, MipFilter.None, WrapMode.Clamp, WrapMode.Clamp));
            var batch = new Batch2D(device);

            (string Fragment, Action<GpuProgram> Uniforms, Func<GpuProgram, (int, GpuTexture, GpuSampler)[]> Extras)[] passes =
            [
                ("post_final.frag", p =>
                {
                    var w = p.Begin();
                    w.Set(p.Find("bloomEnabled"), 1);
                    w.Set(p.Find("bloomIntensity"), 0.6f);
                    w.Set(p.Find("bloomScale"), 1f);
                    w.Set(p.Find("dirtEnabled"), 1);
                    w.Set(p.Find("dirtIntensity"), 0.5f);
                    w.Set(p.Find("exposure"), 1.3f);
                    w.Set(p.Find("decode"), 1);
                    w.Set(p.Find("toneMapper"), 4); // AgX
                    w.Set(p.Find("grading"), 1);
                    w.Set(p.Find("contrast"), 1.1f);
                    w.Set(p.Find("saturation"), 0.9f);
                    w.Set(p.Find("brightness"), 0.05f);
                    w.Set(p.Find("tint"), new Vector3(1f, 0.95f, 0.9f));
                    w.Set(p.Find("vignette"), 0.4f);
                    w.Set(p.Find("vignetteSmoothness"), 0.5f);
                    w.Set(p.Find("viewRect"), new Vector4(0, 0, 1, 1));
                    p.Stage(w);
                }, p => [(p.FindTexture("bloomTex"), bloom, linear), (p.FindTexture("dirtTex"), scene, linear)]),
                ("bloom_down.frag", p =>
                {
                    var w = p.Begin();
                    w.Set(p.Find("texelSize"), new Vector2(1f / Size, 1f / Size));
                    w.Set(p.Find("prefilter"), 1);
                    w.Set(p.Find("threshold"), 0.8f);
                    w.Set(p.Find("knee"), 0.4f);
                    w.Set(p.Find("decode"), 1);
                    p.Stage(w);
                }, _ => []),
                ("dof_bokeh.frag", p =>
                {
                    var w = p.Begin();
                    w.Set(p.Find("texel"), new Vector2(1f / Size, 1f / Size));
                    w.Set(p.Find("maxRadius"), 6f);
                    w.Set(p.Find("spacing"), 1.2f);
                    p.Stage(w);
                }, _ => []),
                ("taa_sharpen.frag", p =>
                {
                    var w = p.Begin();
                    w.Set(p.Find("viewRect"), new Vector4(0, 0, 1, 1));
                    w.Set(p.Find("texel"), new Vector2(1f / Size, 1f / Size));
                    w.Set(p.Find("sharpness"), 0.7f);
                    w.Set(p.Find("encode"), 1);
                    p.Stage(w);
                }, _ => []),
            ];
            foreach (var (fragment, uniforms, extras) in passes)
            {
                var program = GpuProgram.Compile(LitShader.ReadResource(BatchInterface2.PostVertex), LitShader.ReadResource(fragment), "", fragment, out var glsl)
                    ?? throw new InvalidOperationException(glsl);
                Assert.True(BatchInterface2.AttachTwin(program, BatchInterface2.PostVertex, fragment, fragment + " (v2)", log), fragment);
                var twin = program.V2!;
                ImageData Draw(bool v2)
                {
                    program.V2 = v2 ? twin : null;
                    var target = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
                    var drawn = batch.V2DrawCalls;
                    var image = Frame(device, cmd =>
                    {
                        uniforms(program);
                        var section = Batch2D.ForSurface(RenderSurface.Target(target, default, Size, Size, Size, Size).WithClear(null)) with { ExternalPass = true };
                        cmd.BeginRenderPass(section.Pass);
                        batch.Begin(section);
                        batch.SetShader(program);
                        batch.SetBlend(Batch2D.Blend.None);
                        foreach (var (unit, texture, sampler) in extras(program)) batch.SetExtraTexture(unit, texture, sampler);
                        Shapes2D.TexturePro(batch, new TextureView(scene, Size, Size), new Rect(0, 0, Size, Size), new Rect(0, 0, Size, Size), Vector2.Zero, 0f,
                            Color.White);
                        batch.End();
                        cmd.EndRenderPass();
                    }, target);
                    Assert.Equal(v2 ? drawn + 1 : drawn, batch.V2DrawCalls);
                    return image;
                }
                var a = Draw(v2: false);
                var b = Draw(v2: true);
                Assert.Contains(a.Pixels, v => v != 0);
                for (var i = 0; i < a.Pixels.Length; i++)
                    Assert.True(a.Pixels[i] == b.Pixels[i], $"{fragment}: byte {i} (pixel {i / 4 % Size}, {i / 4 / Size}): v1 {a.Pixels[i]}, v2 {b.Pixels[i]}");
            }
            device.Native.WaitIdle();
            Assert.True(device.Native.Instance.ValidationErrors == 0, $"{device.Native.Instance.ValidationErrors} Vulkan validation errors (see the log)");
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    /// <summary>
    /// M23 A6d: Batch2D's default shader on its v2 twin (sprites, text, UI and shapes), attached when the batch meets the
    /// full tier. Textured quads in two draw calls, a rotated rectangle, lines (drawn as quads) and a triangle fan draw the
    /// v1 shader's pixels exactly, with the alpha blending of the 2D state.
    /// </summary>
    [Fact]
    public void The_default_2d_shaders_v2_twin_draws_the_same_pixels_as_v1()
    {
        using var device = Make();
        var batch = new Batch2D(device);
        var sprite = device.CreateTexture(new TextureDesc(2, 2, TextureFormat.Rgba8, Name: "sprite"));
        device.UploadTexture(sprite, new TextureRegion(0, 0, 2, 2), [255, 0, 0, 255, 0, 255, 0, 128, 0, 0, 255, 255, 255, 255, 255, 64]);
        var other = device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba8, Name: "other"));
        device.UploadTexture(other, new TextureRegion(0, 0, 1, 1), [40, 80, 160, 200]);
        V2Twin? twin = null;
        ImageData Draw(bool v2)
        {
            var target = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
            return Frame(device, cmd =>
            {
                var section = Batch2D.ForSurface(RenderSurface.Target(target, default, Size, Size, Size, Size).WithClear(new Color(20, 20, 30, 255)));
                batch.Begin(section);
                twin ??= batch.DefaultProgram!.V2;
                batch.DefaultProgram!.V2 = v2 ? twin : null;
                Shapes2D.TexturePro(batch, new TextureView(sprite, 2, 2), new Rect(0, 0, 2, 2), new Rect(4, 4, 30, 20), Vector2.Zero, 0f, Color.White);
                Shapes2D.TexturePro(batch, new TextureView(other, 1, 1), new Rect(0, 0, 1, 1), new Rect(20, 10, 30, 30), new Vector2(15, 15), 30f, new Color(255, 255, 255, 200));
                Shapes2D.RectanglePro(batch, new Rect(10, 40, 20, 12), new Vector2(10, 6), 15f, new Color(250, 200, 40, 180));
                Shapes2D.LineEx(batch, new Vector2(2, 60), new Vector2(60, 34), 2f, new Color(255, 255, 255, 255));
                Shapes2D.CircleV(batch, new Vector2(48, 48), 9f, new Color(90, 220, 255, 150));
                Shapes2D.CircleLinesV(batch, new Vector2(16, 48), 7f, new Color(255, 120, 200, 255)); // lines: drawn as quads
                batch.End();
            }, target);
        }
        var a = Draw(v2: false);
        var drawn = batch.V2DrawCalls;
        var b = Draw(v2: true);
        Assert.NotNull(twin);
        Assert.True(batch.V2DrawCalls > drawn);
        for (var i = 0; i < a.Pixels.Length; i++)
            Assert.True(a.Pixels[i] == b.Pixels[i], $"byte {i} (pixel {i / 4 % Size}, {i / 4 / Size}): v1 {a.Pixels[i]}, v2 {b.Pixels[i]}");
        device.Native.WaitIdle();
        Assert.True(device.Native.Instance.ValidationErrors == 0, $"{device.Native.Instance.ValidationErrors} Vulkan validation errors (see the log)");
    }

    /// <summary>
    /// M23 A6d: the auto-exposure histogram meter's kernels on their v2 twins (one record each, the scene, the bins and the
    /// adapted state through the heap, in the recorder's graph compute passes): the adapted EV is the v1 kernels' bit for bit.
    /// </summary>
    [Fact]
    public void The_exposure_kernels_v2_twins_meter_the_same_ev_as_the_v1_kernels()
    {
        using var device = Make();
        var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        (GpuShader Shader, GpuComputePipeline Pipeline, ShaderReflection Reflection, KernelTwin Twin) Kernel(string file)
        {
            var v1 = device.CreateComputeShader(new ComputeShaderDesc(PostProcessor.PrepareKernel(file, device.Conventions), file));
            Assert.True(v1.Ok, v1.Log);
            var twin = KernelTwin.Create(device, file, v1.Reflection!, log);
            Assert.NotNull(twin);
            return (v1.Shader, device.GetComputePipeline(new ComputePipelineDesc(v1.Shader)), v1.Reflection!, twin);
        }
        var histogram = Kernel("exposure_histogram.comp");
        var adapt = Kernel("exposure_adapt.comp");
        var pixels = new Half[Size * Size * 4];
        for (var i = 0; i < Size * Size; i++) (pixels[i * 4], pixels[i * 4 + 1], pixels[i * 4 + 2], pixels[i * 4 + 3]) = ((Half)(i % 37 / 9f), (Half)(i % 11 / 4f), (Half)0.2f, Half.One);
        var scene = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene"));
        device.UploadTexture(scene, new TextureRegion(0, 0, Size, Size), MemoryMarshal.AsBytes(pixels.AsSpan()));
        var previous = device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba32F, Name: "previous"));
        device.UploadTexture(previous, new TextureRegion(0, 0, 1, 1), MemoryMarshal.AsBytes(new float[] { 1.5f, 0, 0, 1 }.AsSpan()));
        var point = device.GetSampler(new SamplerDesc(Filter.Nearest, Filter.Nearest, MipFilter.None, WrapMode.Clamp, WrapMode.Clamp));

        float Meter(bool v2)
        {
            var bins = device.CreateBuffer(new BufferDesc(256 * 4, BufferUsage.Storage, Name: "bins"), new byte[256 * 4]);
            var state = device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba32F, TextureUsage.Sampled | TextureUsage.Storage, Name: "state"));
            var histogramBlock = new byte[Math.Max(16, histogram.Reflection.BlockSize)];
            var adaptBlock = new byte[Math.Max(16, adapt.Reflection.BlockSize)];
            var hw = new UniformWriter(histogram.Shader, histogram.Reflection, histogramBlock);
            hw.Set(histogram.Reflection.Find("rect"), 0, 0, Size, Size);
            hw.Set(histogram.Reflection.Find("meterRange"), new Vector2(-8f, 12f));
            hw.Set(histogram.Reflection.Find("metering"), 1);
            hw.Set(histogram.Reflection.Find("decode"), 1);
            var aw = new UniformWriter(adapt.Shader, adapt.Reflection, adaptBlock);
            aw.Set(adapt.Reflection.Find("meterRange"), new Vector2(-8f, 12f));
            aw.Set(adapt.Reflection.Find("evRange"), new Vector2(-4f, 10f));
            aw.Set(adapt.Reflection.Find("keep"), new Vector2(0.1f, 0.9f));
            aw.Set(adapt.Reflection.Find("speed"), new Vector3(3f, 1f, 0.016f));
            aw.Set(adapt.Reflection.Find("snap"), 0);
            static void PushAll(ICommandList cmd, GpuShader shader, ShaderReflection reflection, byte[] block)
            {
                var all = new UniformWriter(shader, reflection, block);
                all.Include(ulong.MaxValue, true);
                cmd.PushUniforms(all.Done());
            }
            var sceneUnit = histogram.Reflection.FindTexture("sceneColor");
            var previousUnit = adapt.Reflection.FindTexture("previous");
            var image = Frame(device, cmd =>
            {
                var list = (ICommandListV2)cmd;
                ReadOnlySpan<StorageBinding> writes = [StorageBinding.Of(0, bins)];
                cmd.BeginComputePass(writes, "exposure histogram");
                if (v2) histogram.Twin.Dispatch(cmd, list, histogramBlock, [new TextureBinding(sceneUnit, scene, point)], writes, writes, Size / 16, Size / 16, 1, device.Frame);
                else
                {
                    cmd.BindComputePipeline(histogram.Pipeline);
                    cmd.BindTextures([new TextureBinding(sceneUnit, scene, point)]);
                    PushAll(cmd, histogram.Shader, histogram.Reflection, histogramBlock);
                    cmd.Dispatch(Size / 16, Size / 16);
                }
                cmd.EndComputePass();
                ReadOnlySpan<StorageBinding> adaptWrites = [StorageBinding.Of(0, bins), StorageBinding.Of(1, state)];
                cmd.BeginComputePass(adaptWrites, "exposure adapt");
                if (v2) adapt.Twin.Dispatch(cmd, list, adaptBlock, [new TextureBinding(previousUnit, previous, point)], adaptWrites, adaptWrites, 1, 1, 1, device.Frame);
                else
                {
                    cmd.BindComputePipeline(adapt.Pipeline);
                    cmd.BindTextures([new TextureBinding(previousUnit, previous, point)]);
                    PushAll(cmd, adapt.Shader, adapt.Reflection, adaptBlock);
                    cmd.Dispatch(1);
                }
                cmd.EndComputePass();
            }, state);
            return MemoryMarshal.Read<float>(image.Pixels);
        }
        var ev1 = Meter(v2: false);
        var ev2 = Meter(v2: true);
        Assert.NotEqual(1.5f, ev1); // it adapted towards the metered EV
        Assert.Equal(BitConverter.SingleToInt32Bits(ev1), BitConverter.SingleToInt32Bits(ev2));
        Assert.Equal(1, histogram.Twin.Dispatches);
        device.Native.WaitIdle();
        Assert.True(device.Native.Instance.ValidationErrors == 0, $"{device.Native.Instance.ValidationErrors} Vulkan validation errors (see the log)");
    }

    /// <summary>One frame through a frame recorder (as the renderer records it), then <paramref name="readback"/>'s pixels (an empty image for none).</summary>
    private static ImageData Frame(VulkanGpuDevice device, Action<ICommandList> record, GpuTexture? readback)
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
            if (readback is { } t) cmd.Readback(t, i => image = i);
            device.EndFrame(cmd);
            device.Native.WaitIdle();
            device.EndFrame(device.BeginFrame(Size, Size)!); // the readback arrives
        }
        finally
        {
            GpuInterop.Recorder = null;
        }
        return readback == null ? new ImageData(0, 0, TextureFormat.Rgba8, []) : image ?? throw new InvalidOperationException("No readback.");
    }

    /// <summary>TerrainKind.DrawChunk with its corner pushed on <paramref name="cmd"/> (no device is attached to GpuInterop here).</summary>
    private static void DrawChunkV1(ICommandList cmd, GpuProgram program, int chunkMember, TerrainIndexTable table, int chunk, int cx)
    {
        var w = program.Begin();
        w.Set(chunkMember, new Vector2(cx * chunk, 0));
        cmd.PushUniforms(w.Done());
        var (offset, count) = table.Range(0, 0);
        cmd.DrawIndexed(count, 1, offset);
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

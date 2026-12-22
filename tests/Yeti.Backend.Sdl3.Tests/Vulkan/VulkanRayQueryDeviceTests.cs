using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend.Vulkan;
using Yeti.Graphics;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23b B1 (D-077): acceleration structures and ray queries on the native device. The ray query self-test (a known scene
/// traced, refitted, compacted) passes; builds recorded through the frame recorder trace the same, through the graph and
/// drawn straight; and the client's ray-tracing scene builds its bottom levels within the per-frame budget, then traces
/// its meshes through its top level with records naming them. On a GPU with ray queries (lavapipe too), with the
/// validation layers and synchronization validation when installed; skipped elsewhere. In the SDL3 device collection
/// (serial).
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class VulkanRayQueryDeviceTests
{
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
        var device = new VulkanGpuDevice(native, null, new DeviceOptions(Debug: true, ShaderCacheDirectory: ""));
        if (!device.Caps2.Has(GpuFeatures2.RayQuery))
        {
            device.Dispose();
            Assert.Skip("This GPU has no acceleration structures and ray queries.");
        }
        return device;
    }

    private static void AssertNoValidationErrors(VulkanGpuDevice device)
    {
        device.Native.WaitIdle();
        Assert.True(device.Native.Instance.ValidationErrors == 0, $"{device.Native.Instance.ValidationErrors} Vulkan validation errors (see the log)");
    }

    [Fact]
    public void The_ray_query_self_test_traces_refits_and_compacts()
    {
        using var device = Make();
        var result = RayQuerySelfTest.Execute(device, 64, 64);
        Assert.True(result.Passed, result.Report);
        Assert.Contains("trace:", result.Report, StringComparison.Ordinal);
        Assert.Contains("refit:", result.Report, StringComparison.Ordinal);
        // A hardware driver reports a smaller compacted size (lavapipe sizes exactly and reports none).
        if (device.Native.Features.Kind != GpuKind.Cpu) Assert.DoesNotContain("no saving", result.Report, StringComparison.Ordinal);
        AssertNoValidationErrors(device);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Builds_recorded_by_the_frame_recorder_trace_through_the_graph_and_drawn_straight(bool direct)
    {
        using var device = Make();
        var kernel = device.CreateComputeShader2(new ComputeShaderDesc2(RayQuerySelfTest.Kernel, "trace", RayQuerySelfTest.KernelDefines));
        Assert.True(kernel.Ok, kernel.Log);
        var pipeline = device.GetComputePipeline2(new ComputePipelineDesc(kernel.Shader));
        ReadOnlySpan<Vector3> quad = [new(-0.5f, -0.5f, 0), new(0.5f, -0.5f, 0), new(-0.5f, 0.5f, 0), new(0.5f, 0.5f, 0)];
        ReadOnlySpan<ushort> indices = [0, 1, 2, 1, 3, 2];
        var positions = device.CreateBuffer(new BufferDesc(48, BufferUsage.Vertex), MemoryMarshal.AsBytes(quad));
        var indexBuffer = device.CreateBuffer(new BufferDesc(12, BufferUsage.Index), MemoryMarshal.AsBytes(indices));
        var hits = device.CreateBuffer(new BufferDesc(RayQuerySelfTest.Rays * 8, BufferUsage.Storage), new byte[RayQuerySelfTest.Rays * 8]);
        var blas = device.CreateAccelerationStructure(AccelerationStructureDesc.Bottom(AccelerationStructureFlags.None, "quad",
            new AccelerationStructureGeometry(new BufferSlice(positions, 0, 48), 12, 4, new BufferSlice(indexBuffer, 0, 12), IndexFormat.UInt16, 2)));
        var tlas = device.CreateAccelerationStructure(AccelerationStructureDesc.Top(2));
        var recorder = new FrameRecorder(device) { Direct = direct };
        var cmd = device.BeginFrame(64, 64)!;
        recorder.Begin(cmd);
        var slice = recorder.Transient(2 * AccelerationStructureInstance.Size, BufferUsage.Storage, out var data);
        var instances = MemoryMarshal.Cast<byte, AccelerationStructureInstance>(data);
        instances[0] = AccelerationStructureInstance.Create(Matrix4x4.CreateTranslation(-1, 0, 0), device.DeviceAddressOf(blas), 7);
        instances[1] = AccelerationStructureInstance.Create(Matrix4x4.CreateTranslation(1, 0, 0), device.DeviceAddressOf(blas), 9);
        recorder.BeginComputePass([], "build");
        recorder.BuildBottomLevel(blas);
        recorder.BuildTopLevel(tlas, slice, 2);
        recorder.EndComputePass();
        recorder.Execute();
        Assert.Equal(!direct, recorder.LastFrameUsedGraph);
        // The trace in a graph of its own after the recorded frame (the shim's straight replay has no v2 compute): the
        // builds' end-of-pass barrier is what orders them before it.
        var graph = new RenderGraph();
        var hitsG = graph.Import(hits, new BufferDesc(RayQuerySelfTest.Rays * 8, BufferUsage.Storage), "hits");
        graph.AddComputePass("trace", (ctx, _) =>
        {
            var e = ctx.Encoder;
            e.UseHeap([HeapUse.ReadWrite(hits), HeapUse.Traced(tlas)]);
            Span<uint> words = stackalloc uint[4 + RayQuerySelfTest.Rays];
            var address = device.DeviceAddressOf(tlas);
            (words[0], words[1], words[2]) = ((uint)address, (uint)(address >> 32), device.HeapIndexOf(hits).Value);
            float[] rays = [-1.4f, -1f, -0.6f, 0f, 0.6f, 1f, 1.4f, 2.5f];
            for (var i = 0; i < rays.Length; i++) words[4 + i] = BitConverter.SingleToUInt32Bits(rays[i]);
            e.PushConstants(MemoryMarshal.AsBytes(words));
            e.BindComputePipeline(pipeline);
            e.Dispatch(1);
        }).Write(hitsG, 0);
        Assert.True(graph.Compile(device.Caps2), string.Join("; ", graph.Errors));
        graph.Execute(device);
        device.EndFrame(cmd);

        var read = MemoryMarshal.Cast<byte, uint>(device.ReadBufferForTests(hits, 0, RayQuerySelfTest.Rays * 8));
        var expected = RayQuerySelfTest.Expected(-1f, 1f);
        for (var i = 0; i < RayQuerySelfTest.Rays; i++)
        {
            Assert.Equal(expected[i].Instance, (int)read[i * 2] - 1);
            Assert.Equal(expected[i].Distance, BitConverter.UInt32BitsToSingle(read[i * 2 + 1]), 3);
        }
        device.Destroy(tlas);
        device.Destroy(blas);
        AssertNoValidationErrors(device);
    }

    /// <summary>A 3D kind that puts its payloads' meshes in the ray-tracing scene (the scene's caller, as the renderer is).</summary>
    private sealed class MeshesKind(List<(MeshData Mesh, Matrix4x4 World)> items) : RenderableKind3D
    {
        public override void Attach(App app, LitShader shader) { }

        public override void Gather(RenderQueue3D queue) { }

        public override void Draw(ReadOnlySpan<RenderItem3D> run) { }

        public override void DrawDepth(ReadOnlySpan<RenderItem3D> run) { }

        public override void CollectRayTracing(int payload, RayTracingScene scene) =>
            scene.Add(items[payload].Mesh, items[payload].World, RayTracingSurface.Opaque, 5);
    }

    [Fact]
    public void The_scene_builds_within_its_budget_then_traces_its_meshes_with_records_naming_them()
    {
        using var device = Make();
        GpuInterop.Attach(device);
        var recorder = new FrameRecorder(device);
        GpuInterop.Recorder = recorder;
        try
        {
            var cube = MeshGen.Cube(1, 1, 1); // 12 triangles, 24 vertices, 16-bit indices
            var sphere = MeshGen.Sphere(0.5f, 12, 12);
            GpuInterop.UploadMesh(cube, dynamic: false);
            GpuInterop.UploadMesh(sphere, dynamic: false);
            var items = new List<(MeshData, Matrix4x4)> { (cube, Matrix4x4.CreateTranslation(-1, 0, 0)), (sphere, Matrix4x4.CreateTranslation(1, 0, 0)) };
            RenderableKind3D[] kinds = [new MeshesKind(items)];
            RenderItem3D[] queue = [new() { Kind = 0, Payload = 0 }, new() { Kind = 0, Payload = 1 }];
            var settings = new RayTracing { Mode = RayTracingMode.Auto, BuildBudgetTriangles = 20 }; // the cube fits, the sphere waits
            var scene = new RayTracingScene(settings);

            void Frame(Action? trace = null)
            {
                var cmd = device.BeginFrame(64, 64)!;
                recorder.Begin(cmd);
                scene.Update(queue, kinds);
                trace?.Invoke();
                recorder.Execute();
                device.EndFrame(cmd);
            }

            Frame();
            Assert.True(scene.Ready);
            Assert.Equal(1, settings.Stats.BuiltBottomLevels);
            Assert.Equal(12, settings.Stats.BuiltTriangles);
            Assert.Equal(1, settings.Stats.PendingBottomLevels);
            Assert.Equal(1, scene.InstanceCount); // the sphere's instance waits for its bottom level
            Assert.Equal(RayTracingTopLevelAction.Rebuilt, settings.Stats.TopLevelAction);

            var kernel = device.CreateComputeShader2(new ComputeShaderDesc2(RayQuerySelfTest.Kernel, "trace", RayQuerySelfTest.KernelDefines));
            Assert.True(kernel.Ok, kernel.Log);
            var pipeline = device.GetComputePipeline2(new ComputePipelineDesc(kernel.Shader));
            var hits = device.CreateBuffer(new BufferDesc(RayQuerySelfTest.Rays * 8, BufferUsage.Storage), new byte[RayQuerySelfTest.Rays * 8]);
            Frame(() =>
            {
                recorder.BeginComputePass([StorageBinding.Of(0, hits)], "trace");
                recorder.UseHeap([HeapUse.ReadWrite(hits), HeapUse.Traced(scene.TopLevel)]);
                Span<uint> words = stackalloc uint[4 + RayQuerySelfTest.Rays];
                var address = scene.TopLevelAddress;
                (words[0], words[1], words[2]) = ((uint)address, (uint)(address >> 32), device.HeapIndexOf(hits).Value);
                float[] rays = [-1.4f, -1f, -0.6f, 0f, 0.6f, 1f, 1.4f, 2.5f];
                for (var i = 0; i < rays.Length; i++) words[4 + i] = BitConverter.SingleToUInt32Bits(rays[i]);
                recorder.PushConstants(MemoryMarshal.AsBytes(words));
                recorder.BindComputePipeline(pipeline);
                recorder.Dispatch(1);
                recorder.EndComputePass();
            });
            Assert.Equal(1, settings.Stats.BuiltBottomLevels); // the sphere, this frame
            Assert.Equal(0, settings.Stats.PendingBottomLevels);
            Assert.Equal(2, scene.InstanceCount);
            var records = scene.RecordData;
            Assert.Equal((uint)cube.VertexCount, records[0].VertexCount);
            Assert.Equal((uint)sphere.VertexCount, records[1].VertexCount);
            Assert.Equal(5u, records[0].Kind);
            Assert.Equal(RayTracingRecord.Indices16, records[0].Flags & (RayTracingRecord.Indices16 | RayTracingRecord.Indices32));
            Assert.NotEqual(0UL, records[0].Positions);

            // Rays down -Z from z = 5: the cube (custom index 0) spans x -1.5..-0.5 with its top face at z 0.5; the sphere (1)
            // is a 0.5 m ball at x = 1.
            var read = MemoryMarshal.Cast<byte, uint>(device.ReadBufferForTests(hits, 0, RayQuerySelfTest.Rays * 8)).ToArray();
            int Hit(int ray) => (int)read[ray * 2] - 1;
            float T(int ray) => BitConverter.UInt32BitsToSingle(read[ray * 2 + 1]);
            Assert.Equal(0, Hit(0));
            Assert.Equal(4.5f, T(1), 3);
            Assert.Equal(0, Hit(2));
            Assert.Equal(-1, Hit(3));
            Assert.Equal(1, Hit(5));
            Assert.InRange(T(5), 4.45f, 4.55f);
            Assert.Equal(-1, Hit(7));

            // Compaction: the next frame (the readback waited for the builds' frames) compacts both bottom levels, which moves
            // them, so the top level is rebuilt; then nothing changes. lavapipe reports no saving: nothing moves.
            Frame();
            var hardware = device.Native.Features.Kind != GpuKind.Cpu;
            Assert.Equal(hardware ? 2 : 0, settings.Stats.Compacted);
            Assert.Equal(hardware ? RayTracingTopLevelAction.Rebuilt : RayTracingTopLevelAction.Kept, settings.Stats.TopLevelAction);
            Frame();
            Assert.Equal(RayTracingTopLevelAction.Kept, settings.Stats.TopLevelAction);

            // The M23b review: an unloaded mesh leaves the statistics at once, though the frame builds and refits nothing.
            Assert.Equal(2, settings.Stats.BottomLevels);
            var bytes = settings.Stats.BottomLevelBytes;
            queue = [queue[0]];
            GpuInterop.Destroy(sphere);
            Frame();
            Assert.Equal((0, 0), (settings.Stats.BuiltBottomLevels, settings.Stats.RefittedBottomLevels));
            Assert.Equal(1, settings.Stats.BottomLevels);
            Assert.True(settings.Stats.BottomLevelBytes < bytes);

            // And a dynamic mesh refits its bottom level every frame (it may have grown), so the top level refits too,
            // though no instance moved.
            var wave = MeshGen.Cube(1, 1, 1);
            GpuInterop.UploadMesh(wave, dynamic: true);
            items.Add((wave, Matrix4x4.CreateTranslation(0, 3, 0)));
            queue = [queue[0], new() { Kind = 0, Payload = 2 }];
            Frame();
            Assert.Equal(1, settings.Stats.BuiltBottomLevels);
            Frame();
            Assert.Equal(1, settings.Stats.RefittedBottomLevels);
            Assert.Equal(RayTracingTopLevelAction.Refitted, settings.Stats.TopLevelAction);

            // Off: everything is freed.
            settings.Mode = RayTracingMode.Off;
            Frame();
            Assert.False(scene.Ready);
            Assert.False(settings.Stats.Active);
            GpuInterop.Destroy(cube);
            GpuInterop.Destroy(wave);
            device.Destroy(hits);
            AssertNoValidationErrors(device);
        }
        finally
        {
            GpuInterop.Recorder = null;
            GpuInterop.Detach(device);
        }
    }
}

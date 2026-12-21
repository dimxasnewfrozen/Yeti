using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests.Graph;

/// <summary>
/// M23b B1 (D-077): acceleration structures in contract v2. The instance layout is Vulkan's; descriptions are validated;
/// the render graph checks the new usages for the tier and the pass kind and derives their barriers; the frame recorder
/// declares recorded builds (the structure written, its geometry when the frame writes it, the traced top level) and
/// refuses misuse on the recording device; the portable tier has none.
/// </summary>
public class AccelerationStructureTests
{
    private static readonly BufferDesc Storage = new(256, BufferUsage.Storage);

    // ------------------------------------------------------------------ the instance and record layouts

    [Fact]
    public void An_instance_is_vulkans_64_byte_layout()
    {
        Assert.Equal(64, Marshal.SizeOf<AccelerationStructureInstance>());
        Assert.Equal(AccelerationStructureInstance.Size, Marshal.SizeOf<AccelerationStructureInstance>());
        Assert.Equal(0, (int)Marshal.OffsetOf<AccelerationStructureInstance>(nameof(AccelerationStructureInstance.Row0)));
        Assert.Equal(48, (int)Marshal.OffsetOf<AccelerationStructureInstance>(nameof(AccelerationStructureInstance.CustomIndexAndMask)));
        Assert.Equal(52, (int)Marshal.OffsetOf<AccelerationStructureInstance>(nameof(AccelerationStructureInstance.SbtOffsetAndFlags)));
        Assert.Equal(56, (int)Marshal.OffsetOf<AccelerationStructureInstance>(nameof(AccelerationStructureInstance.BottomLevelAddress)));
    }

    [Fact]
    public void An_instance_packs_its_transform_rows_index_mask_and_flags()
    {
        var world = Matrix4x4.CreateScale(2f) * Matrix4x4.CreateRotationY(0.5f) * Matrix4x4.CreateTranslation(3, 4, 5);
        var i = AccelerationStructureInstance.Create(world, 0xABCDEF00, 0x123456, 0x81, InstanceFlags.TriangleCullDisable | InstanceFlags.ForceOpaque, 7);
        Assert.Equal(new Vector4(world.M11, world.M21, world.M31, 3), i.Row0); // row 0 = x' = dot(row0, (x, y, z, 1))
        Assert.Equal(4, i.Row1.W);
        Assert.Equal(5, i.Row2.W);
        Assert.Equal(0x123456u, i.CustomIndex);
        Assert.Equal(0x81, i.Mask);
        Assert.Equal(InstanceFlags.TriangleCullDisable | InstanceFlags.ForceOpaque, i.Flags);
        Assert.Equal(7u, i.SbtOffsetAndFlags & 0xFFFFFF);
        Assert.Equal(0xABCDEF00UL, i.BottomLevelAddress);
        var point = new Vector3(1, -2, 0.5f);
        var expected = Vector3.Transform(point, world);
        var p = new Vector4(point, 1);
        Assert.Equal(expected.X, Vector4.Dot(i.Row0, p), 4);
        Assert.Equal(expected.Y, Vector4.Dot(i.Row1, p), 4);
        Assert.Equal(expected.Z, Vector4.Dot(i.Row2, p), 4);
        Assert.Equal(world, i.World);
    }

    [Fact]
    public void An_instance_refuses_more_than_24_bits_of_custom_index()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => AccelerationStructureInstance.Create(Matrix4x4.Identity, 0, 1u << 24));
        Assert.Throws<ArgumentOutOfRangeException>(() => AccelerationStructureInstance.Create(Matrix4x4.Identity, 0, 0, sbtOffset: 1u << 24));
    }

    [Fact]
    public void A_record_is_64_bytes_in_the_order_the_shaders_read_it()
    {
        Assert.Equal(RayTracingRecord.Size, Marshal.SizeOf<RayTracingRecord>());
        // rt_debug_view.comp's YetiRtRecord (std430): four uvec2 addresses, then eight words.
        string[] order = [nameof(RayTracingRecord.Positions), nameof(RayTracingRecord.Normals), nameof(RayTracingRecord.Texcoords), nameof(RayTracingRecord.Indices)];
        for (var k = 0; k < order.Length; k++) Assert.Equal(k * 8, (int)Marshal.OffsetOf<RayTracingRecord>(order[k]));
        string[] words = [nameof(RayTracingRecord.Flags), nameof(RayTracingRecord.BaseColorTexture), nameof(RayTracingRecord.BaseColor), nameof(RayTracingRecord.AlphaCutoff),
            nameof(RayTracingRecord.VertexCount), nameof(RayTracingRecord.Kind), nameof(RayTracingRecord.Reserved0), nameof(RayTracingRecord.Reserved1)];
        for (var k = 0; k < words.Length; k++) Assert.Equal(32 + k * 4, (int)Marshal.OffsetOf<RayTracingRecord>(words[k]));
        var shader = LitShader.ReadResourceRaw(RayTracingDebugView.KernelFile);
        Assert.Contains("uvec2 positions;\n    uvec2 normals;\n    uvec2 texcoords;\n    uvec2 indices;\n    uint flags;\n    uint baseColorTexture;", shader.Replace("\r", ""), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ descriptions

    [Fact]
    public void Descriptions_are_validated()
    {
        var positions = new BufferSlice(new GpuBuffer(1), 0, 4 * 12);
        var indices = new BufferSlice(new GpuBuffer(2), 0, 12);
        var quad = new AccelerationStructureGeometry(positions, 12, 4, indices, IndexFormat.UInt16, 2);
        Assert.Null(AccelerationStructureDesc.Bottom(AccelerationStructureFlags.None, "quad", quad).Error());
        Assert.Null(AccelerationStructureDesc.Top(16).Error());
        Assert.Contains("without geometries", AccelerationStructureDesc.Bottom(AccelerationStructureFlags.None, "none").Error(), StringComparison.Ordinal);
        Assert.Contains("0 instances", AccelerationStructureDesc.Top(0).Error(), StringComparison.Ordinal);
        Assert.Contains("stride", AccelerationStructureDesc.Bottom(0, null, quad with { VertexStride = 8 }).Error(), StringComparison.Ordinal);
        Assert.Contains("overrun", AccelerationStructureDesc.Bottom(0, null, quad with { VertexCount = 5 }).Error(), StringComparison.Ordinal);
        Assert.Contains("overrun", AccelerationStructureDesc.Bottom(0, null, quad with { TriangleCount = 3 }).Error(), StringComparison.Ordinal);
        Assert.Contains("aligned", AccelerationStructureDesc.Bottom(0, null, quad with { Indices = indices with { Offset = 1 } }).Error(), StringComparison.Ordinal);
        Assert.Contains("non-indexed", AccelerationStructureDesc.Bottom(0, null, quad with { Indices = default, TriangleCount = 2 }).Error(), StringComparison.Ordinal);
        Assert.Contains("no position buffer", AccelerationStructureDesc.Bottom(0, null, quad with { Positions = default }).Error(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_portable_tier_has_no_acceleration_structures()
    {
        var device = new PortableGpuDevice(new RecordingDevice());
        Assert.False(device.Caps2.Has(GpuFeatures2.RayQuery));
        IGpuDevice2 v2 = device;
        Assert.Throws<NotSupportedException>(() => v2.CreateAccelerationStructure(AccelerationStructureDesc.Top(4)));
        Assert.Equal(0UL, v2.DeviceAddressOf(new GpuAccelerationStructure(1)));
        Assert.True(v2.StorageOf(new GpuAccelerationStructure(1)).IsNull);
        Assert.False(v2.TryCompact(new GpuAccelerationStructure(1)));
    }

    // ------------------------------------------------------------------ the graph

    private static (RenderGraph Graph, GraphBuffer Structure, GraphBuffer Hits, GraphBuffer Positions) BuildAndTrace(bool skin)
    {
        var graph = new RenderGraph();
        var structure = graph.ImportAccelerationStructure(new GpuBuffer(10), "scene");
        var hits = graph.Import(new GpuBuffer(11), Storage, "hits");
        var positions = graph.Import(new GpuBuffer(12), Storage, "skinned positions");
        if (skin) graph.AddComputePass("skin", null).Write(positions, 0);
        var build = graph.AddComputePass("build", null).Builds(structure);
        if (skin) build.Read(positions, GraphUsage.AccelerationStructureInput);
        graph.AddComputePass("trace", null).Read(structure, GraphUsage.AccelerationStructureRead).Write(hits, 0);
        return (graph, structure, hits, positions);
    }

    [Fact]
    public void A_build_then_a_trace_get_an_acceleration_structure_barrier()
    {
        var (graph, structure, _, positions) = BuildAndTrace(skin: true);
        Assert.True(graph.Compile(GraphTestKit.FullRayQuery), string.Join("; ", graph.Errors));
        // skin -> build: the kernel's storage write before the build's input read, in the build stage.
        var input = graph.On(1, graph.PhysicalOf(positions));
        var b = Assert.Single(input);
        Assert.True((b.SrcAccess & GraphAccess.ShaderStorageWrite) != 0 && (b.SrcStage & GraphStage.ComputeShader) != 0);
        Assert.True((b.DstStage & GraphStage.AccelerationStructureBuild) != 0 && (b.DstAccess & GraphAccess.ShaderRead) != 0);
        // build -> trace: the structure's write before the ray queries' read, in the compute stage.
        var traced = Assert.Single(graph.On(2, graph.PhysicalOf(structure)));
        Assert.Equal(GraphStage.AccelerationStructureBuild, traced.SrcStage);
        Assert.True((traced.SrcAccess & GraphAccess.AccelerationStructureWrite) != 0);
        Assert.True((traced.DstStage & GraphStage.ComputeShader) != 0 && (traced.DstAccess & GraphAccess.AccelerationStructureRead) != 0);
        Assert.True(traced.IsBuffer);
    }

    [Fact]
    public void Acceleration_structure_usages_need_ray_queries()
    {
        var (graph, _, _, _) = BuildAndTrace(skin: false);
        Assert.False(graph.Compile(GraphTestKit.Full));
        Assert.True(graph.Has(GraphRule.UnsupportedOnTier));
        Assert.False(graph.Compile(GraphTestKit.Portable));
        Assert.True(graph.Has(GraphRule.UnsupportedOnTier));
    }

    [Fact]
    public void Builds_belong_in_compute_passes_and_traces_in_compute_or_render_passes()
    {
        var graph = new RenderGraph();
        var structure = graph.ImportAccelerationStructure(new GpuBuffer(10), "scene");
        var target = graph.Import(new GpuTexture(20), GraphTestKit.Target("target"), "target");
        graph.AddRenderPass("build in a render pass", null).Color(target).Builds(structure);
        Assert.False(graph.Compile(GraphTestKit.FullRayQuery));
        Assert.True(graph.Has(GraphRule.InvalidDeclaration));

        graph.Reset();
        structure = graph.ImportAccelerationStructure(new GpuBuffer(10), "scene");
        target = graph.Import(new GpuTexture(20), GraphTestKit.Target("target"), "target");
        graph.AddComputePass("build", null).Builds(structure);
        graph.AddRenderPass("shade with ray queries", null).Color(target).Read(structure, GraphUsage.AccelerationStructureRead);
        Assert.True(graph.Compile(GraphTestKit.FullRayQuery), string.Join("; ", graph.Errors));
        var barrier = Assert.Single(graph.On(1, graph.PhysicalOf(structure)));
        Assert.True((barrier.DstStage & GraphStage.FragmentShader) != 0);

        graph.Reset();
        var transient = graph.CreateBuffer(256, "not a structure");
        graph.AddComputePass("build a transient", null).Builds(transient);
        Assert.False(graph.Compile(GraphTestKit.FullRayQuery));
        Assert.True(graph.Has(GraphRule.InvalidDeclaration));
    }

    [Fact]
    public void Building_and_tracing_one_structure_in_one_pass_is_a_conflict()
    {
        var graph = new RenderGraph();
        var structure = graph.ImportAccelerationStructure(new GpuBuffer(10), "scene");
        graph.AddComputePass("build and trace", null).Builds(structure).Read(structure, GraphUsage.AccelerationStructureRead);
        Assert.False(graph.Compile(GraphTestKit.FullRayQuery));
        Assert.True(graph.Has(GraphRule.ReadWriteConflict));
    }

    // ------------------------------------------------------------------ the frame recorder

    [Fact]
    public void The_recorder_declares_builds_their_dynamic_geometry_and_the_traced_top_level()
    {
        var v1 = new RecordingDevice { Caps = GraphTestKit.Sdl3Caps };
        var v2 = new RecordingDevice2(v1) { Caps2 = GraphTestKit.FullRayQuery };
        var positions = v1.CreateBuffer(new BufferDesc(4 * 12, BufferUsage.Vertex | BufferUsage.Storage, Name: "skinned"));
        var indices = v1.CreateBuffer(new BufferDesc(12, BufferUsage.Index, Name: "indices"));
        var hits = v1.CreateBuffer(new BufferDesc(64, BufferUsage.Storage, Name: "hits"));
        var geometry = new AccelerationStructureGeometry(new BufferSlice(positions, 0, 48), 12, 4, new BufferSlice(indices, 0, 12), IndexFormat.UInt16, 2);
        var blas = v2.CreateAccelerationStructure(AccelerationStructureDesc.Bottom(AccelerationStructureFlags.AllowUpdate, "skinned", geometry));
        var tlas = v2.CreateAccelerationStructure(AccelerationStructureDesc.Top(4));
        var kernel = v2.GetComputePipeline2(new ComputePipelineDesc(v2.CreateComputeShader2(new ComputeShaderDesc2("", "k")).Shader));
        var recorder = new FrameRecorder(v2);
        var cmd = v1.BeginFrame(64, 64)!;
        recorder.Begin(cmd);
        recorder.BeginComputePass([StorageBinding.Of(0, positions)], "skin");
        recorder.BindComputePipeline(kernel);
        recorder.Dispatch(1);
        recorder.EndComputePass();
        var instances = recorder.Transient(AccelerationStructureInstance.Size, BufferUsage.Storage, out _);
        recorder.BeginComputePass([], "build");
        recorder.BuildBottomLevel(blas, update: true);
        recorder.BuildTopLevel(tlas, instances, 1);
        recorder.EndComputePass();
        recorder.BeginComputePass([StorageBinding.Of(0, hits)], "trace");
        recorder.UseHeap([HeapUse.Traced(tlas)]);
        recorder.BindComputePipeline(kernel);
        recorder.Dispatch(1);
        recorder.EndComputePass();
        recorder.Execute();
        v1.EndFrame(cmd);

        Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));
        var graph = recorder.Graph;
        var described = Enumerable.Range(0, graph.PassCount).Select(graph.DescribePass).ToList();
        var build = Assert.Single(described, d => d.StartsWith("Compute build", StringComparison.Ordinal));
        Assert.Equal(2, build.Split("AccelerationStructureWrite:").Length - 1); // both structures
        Assert.Equal(1, build.Split("AccelerationStructureInput:").Length - 1); // the skinned positions (the indices and the ring's instances aren't written by the frame)
        Assert.Contains(described, d => d.StartsWith("Compute trace", StringComparison.Ordinal) && d.Contains("AccelerationStructureRead:", StringComparison.Ordinal));
        Assert.Contains("build bottom 1 update", v2.Log);
        Assert.Contains("build top 2 1", v2.Log);
        // The skinning kernel's write reaches the build, and the build reaches the trace.
        Assert.Contains(graph.AllBarriers.ToArray(), b => (b.DstStage & GraphStage.AccelerationStructureBuild) != 0 && (b.SrcAccess & GraphAccess.ShaderStorageWrite) != 0);
        Assert.Contains(graph.AllBarriers.ToArray(), b => (b.SrcAccess & GraphAccess.AccelerationStructureWrite) != 0 && (b.DstAccess & GraphAccess.AccelerationStructureRead) != 0);
        Assert.Empty(v1.Validate());
    }

    [Fact]
    public void The_recorder_refuses_builds_outside_compute_passes_and_on_devices_without_ray_queries()
    {
        var v1 = new RecordingDevice();
        var v2 = new RecordingDevice2(v1) { Caps2 = GraphTestKit.FullRayQuery };
        var tlas = v2.CreateAccelerationStructure(AccelerationStructureDesc.Top(4));
        var recorder = new FrameRecorder(v2);
        var cmd = v1.BeginFrame(64, 64)!;
        recorder.Begin(cmd);
        var slice = recorder.Transient(64, BufferUsage.Storage, out _);
        Assert.Throws<InvalidOperationException>(() => recorder.BuildTopLevel(tlas, slice, 1));
        recorder.BeginComputePass([], "build");
        Assert.Throws<ArgumentOutOfRangeException>(() => recorder.BuildTopLevel(tlas, slice, 2)); // 2 instances in a 64-byte slice
        Assert.Throws<ArgumentException>(() => recorder.BuildBottomLevel(new GpuAccelerationStructure(99)));
        recorder.EndComputePass();
        recorder.Execute();
        v1.EndFrame(cmd);

        // A portable device (SDL3, GL, the recording device itself): not supported, and reported.
        var portable = new RecordingDevice();
        var portableRecorder = new FrameRecorder(GpuDevice2.For(portable));
        cmd = portable.BeginFrame(64, 64)!;
        portableRecorder.Begin(cmd);
        portableRecorder.BeginComputePass([], "build");
        Assert.Throws<NotSupportedException>(() => portableRecorder.BuildBottomLevel(new GpuAccelerationStructure(1)));
        portableRecorder.EndComputePass();
        portableRecorder.Execute();
        portable.EndFrame(cmd);
        Assert.Contains(portable.Validate(), e => e.Rule == GpuRule.UnsupportedFeature && e.Message.Contains("acceleration structures", StringComparison.Ordinal));
    }

    [Fact]
    public void A_traced_structure_on_the_portable_tier_is_reported()
    {
        var v1 = new RecordingDevice { Caps = GraphTestKit.Sdl3Caps };
        var portable = new PortableGpuDevice(v1);
        var graph = new RenderGraph();
        var hits = graph.Import(v1.CreateBuffer(new BufferDesc(64, BufferUsage.Storage)), Storage, "hits");
        graph.AddComputePass("trace", (ctx, _) => ctx.Encoder.UseHeap([HeapUse.Traced(new GpuAccelerationStructure(1))])).Write(hits, 0);
        Assert.True(graph.Compile(portable.Caps2), string.Join("; ", graph.Errors));
        var cmd = v1.BeginFrame(64, 64)!;
        graph.Execute(portable);
        v1.EndFrame(cmd);
        Assert.Contains(v1.Validate(), e => e.Rule == GpuRule.UnsupportedFeature && e.Message.Contains("acceleration structure", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ shader interface v2

    [Fact]
    public void Ray_query_programs_get_the_extension_and_the_top_level_helper()
    {
        var traced = ShaderInterface2.PrepareCompute("void main() {}", "#define YETI_RAY_QUERY 1\n", null, ShaderTarget2.Full);
        Assert.Contains("#extension GL_EXT_ray_query : require", traced, StringComparison.Ordinal);
        Assert.Contains("#define yetiPushTlas(word) accelerationStructureEXT(yetiPushAddress(word))", traced, StringComparison.Ordinal);
        Assert.True(traced.IndexOf("GL_EXT_ray_query", StringComparison.Ordinal) < traced.IndexOf("#define YETI_COMPUTE", StringComparison.Ordinal));
        var plain = ShaderInterface2.PrepareCompute("void main() {}", "", null, ShaderTarget2.Full);
        Assert.DoesNotContain("ray_query", plain, StringComparison.Ordinal);
        Assert.True(ShaderInterface2.TracesRays("#define YETI_HEAP_BUFFERS 1\n#define YETI_RAY_QUERY 1\n"));
        Assert.False(ShaderInterface2.TracesRays("#define YETI_RAY_QUERY_NOT 1\n"));
        var fragment = ShaderInterface2.Prepare("out vec4 c; void main() { c = vec4(1.0); }", ShaderStage.Fragment, "#define YETI_RAY_QUERY 1\n", null, ShaderTarget2.Full);
        Assert.Contains("GL_EXT_ray_query", fragment, StringComparison.Ordinal);
    }
}

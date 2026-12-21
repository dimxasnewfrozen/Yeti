using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Yeti.Backend;

/// <summary>
/// The GPU-driven meshlet paths on a real device (M23 A7, D-077), run after <see cref="BindlessSelfTest"/> by the same
/// switch (<c>YETI_DEBUG_DEVICE_SELFTEST=1</c>, Sandbox3D's <c>--device-selftest</c>) on the full tier; each case is read
/// back:
/// <list type="bullet">
/// <item>mesh shaders (with <see cref="GpuFeatures2.MeshShaders"/>): a task workgroup of 4 invocations culls by a mask in
/// push constants and launches a mesh workgroup per survivor through its payload; each draws one column of the target.
/// Columns 0, 1 and 3 drawn, column 2 culled;</item>
/// <item>draw counts from a buffer (<see cref="GpuFeatures2.DrawIndirectCount"/>): a compute kernel writes the count (3)
/// into a buffer that holds 4 indexed indirect commands' worth of count, and <c>DrawIndexedIndirectCount</c> draws only
/// the first 3 columns (the meshlet fallback's mechanism, with the graph's compute-to-indirect barrier).</item>
/// </list>
/// </summary>
internal static class MeshletSelfTest
{
    private const int Size = 64;

    /// <summary>
    /// Word 4: the visibility mask of the 4 meshlets (bit k: column k is drawn). The colour is at words 0..3: lavapipe
    /// (Mesa 26.2) reads zeros for a graphics pipeline's push constants when no stage reads from offset 0, so each case's
    /// fragment stage starts there.
    /// </summary>
    internal const string Task = """
        layout(local_size_x = 4) in;
        struct Columns { uint columns[4]; };
        taskPayloadSharedEXT Columns payload;
        shared uint visible;
        void main()
        {
            if (gl_LocalInvocationIndex == 0u) visible = 0u;
            barrier();
            uint column = gl_LocalInvocationIndex;
            if ((yetiPushU32(4) & (1u << column)) != 0u) payload.columns[atomicAdd(visible, 1u)] = column;
            barrier();
            EmitMeshTasksEXT(visible, 1u, 1u);
        }
        """;

    /// <summary>One column per mesh workgroup (a quad of 4 vertices, 2 triangles), coloured by words 0..3.</summary>
    internal const string Mesh = """
        layout(local_size_x = 4) in;
        layout(triangles, max_vertices = 4, max_primitives = 2) out;
        struct Columns { uint columns[4]; };
        taskPayloadSharedEXT Columns payload;
        void main()
        {
            SetMeshOutputsEXT(4u, 2u);
            uint i = gl_LocalInvocationIndex;
            float x0 = float(payload.columns[gl_WorkGroupID.x]) * 0.5 - 1.0;
            gl_MeshVerticesEXT[i].gl_Position = vec4(x0 + ((i & 1u) != 0u ? 0.5 : 0.0), (i & 2u) != 0u ? 1.0 : -1.0, 0.5, 1.0);
            if (i < 2u) gl_PrimitiveTriangleIndicesEXT[i] = i == 0u ? uvec3(0u, 1u, 2u) : uvec3(1u, 3u, 2u);
        }
        """;

    internal const string Fragment = """
        out vec4 finalColor;
        void main() { finalColor = yetiPushVec4(0); }
        """;

    internal const string ColumnsVertex = """
        in vec2 vertexPosition;
        void main() { gl_Position = vec4(vertexPosition, 0.5, 1.0); }
        """;

    /// <summary>Word 0: the count buffer's heap index; word 1: the count to write.</summary>
    internal const string CountKernel = """
        layout(local_size_x = 1) in;
        void main() { yetiStore(yetiPushU32(0), 0u, yetiPushU32(1)); }
        """;

    private static readonly VertexLayout Positions = new(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));

    private static readonly Color Ink = new(255, 128, 0, 255);

    /// <summary>The outcome.</summary>
    /// <param name="Passed">Whether every check passed.</param>
    /// <param name="Report">One line per check.</param>
    public readonly record struct Result(bool Passed, string Report);

    /// <summary>Runs every case on <paramref name="device"/> as frames of <paramref name="width"/>×<paramref name="height"/>; it leaves no frame open.</summary>
    public static Result Execute(IGpuDevice2 device, int width, int height)
    {
        var report = new StringBuilder();
        var passed = true;
        void Check(bool ok, string what)
        {
            passed &= ok;
            report.Append(ok ? "  PASS " : "  FAIL ").AppendLine(what);
        }
        if (!device.Caps2.IsFull)
        {
            report.AppendLine("  PASS meshlets: the portable tier draws classic meshes (skipped)");
            return new Result(true, report.ToString());
        }
        if (device.Caps2.Has(GpuFeatures2.MeshShaders)) MeshTasks(device, width, height, Check);
        else report.AppendLine("  PASS mesh tasks: this GPU has no mesh shaders (skipped)");
        if (device.Caps2.Has(GpuFeatures2.DrawIndirectCount | GpuFeatures2.Compute)) IndirectCount(device, width, height, Check);
        else report.AppendLine("  PASS indirect count: no draw counts from buffers (skipped)");
        return new Result(passed, report.ToString());
    }

    private static TextureDesc Target(string name) => new(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: name);

    private static void Push(ICommandEncoder e, int word, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        MemoryMarshal.Write(bytes, in value);
        e.PushConstants(bytes, word * 4);
    }

    private static void PushColor(ICommandEncoder e)
    {
        var color = new Vector4(Ink.R / 255f, Ink.G / 255f, Ink.B / 255f, 1);
        e.PushConstants(MemoryMarshal.AsBytes(new ReadOnlySpan<Vector4>(in color)), 0);
    }

    /// <summary>Which of the 4 columns of <paramref name="image"/> hold the ink (the rest must be clear).</summary>
    private static string Columns(IGpuDevice2 device, ImageData image)
    {
        var b = new StringBuilder();
        for (var c = 0; c < 4; c++)
        {
            var x = c * Size / 4 + Size / 8;
            var y = device.Conventions2.TopRowFirst ? Size / 2 : image.Height - 1 - Size / 2;
            var p = image.GetRgba8(x, y);
            b.Append(p == Ink ? 'x' : p == default ? '.' : '?');
        }
        return b.ToString();
    }

    private static ImageData? Frame(IGpuDevice2 device, RenderGraph graph, GpuTexture result, int width, int height, Action<bool, string> check, string what)
    {
        if (!graph.Compile(device.Caps2))
        {
            check(false, $"{what}: the graph compiles: " + string.Join("; ", graph.Errors));
            return null;
        }
        var cmd = device.V1.BeginFrame(Math.Max(1, width), Math.Max(1, height));
        if (cmd == null)
        {
            check(false, $"{what}: BeginFrame returned a command list");
            return null;
        }
        ImageData? image = null;
        graph.Execute(device);
        cmd.Readback(result, i => image = i);
        device.V1.EndFrame(cmd);
        if (graph.Errors.Count > 0) check(false, $"{what}: the graph ran clean: " + string.Join("; ", graph.Errors));
        return image;
    }

    private static void MeshTasks(IGpuDevice2 device, int width, int height, Action<bool, string> check)
    {
        var v1 = device.V1;
        var shader = device.CreateShader2(new ShaderDesc2("", Fragment, "meshlet self-test mesh tasks", MeshSource: Mesh, TaskSource: Task));
        check(shader.Ok, "mesh tasks: the task + mesh program compiles" + (shader.Ok ? "" : ": " + shader.Log));
        if (!shader.Ok) return;
        var pipeline = device.GetPipeline2(new PipelineDesc(shader.Shader, VertexLayout.Empty, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None,
            true, ColorMask.All, new TargetFormats(TextureFormat.Rgba8)));
        var result = v1.CreateTexture(Target("meshlet self-test mesh tasks"));
        var graph = new RenderGraph();
        var output = graph.Import(result, v1.Describe(result), "mesh tasks");
        graph.AddRenderPass("mesh tasks", (ctx, _) =>
        {
            var e = ctx.Encoder;
            e.BindPipeline(pipeline);
            Push(e, 4, 0b1011);
            PushColor(e);
            e.DrawMeshTasks(1);
        }).Color(output, LoadOp.Clear, StoreOp.Store, default);
        var image = Frame(device, graph, result, width, height, check, "mesh tasks");
        if (image != null)
        {
            var columns = Columns(device, image);
            check(columns == "xx.x", $"mesh tasks: a task workgroup culled meshlet 2 of 4 by its mask and launched mesh workgroups for the rest through its payload ({columns}, expected xx.x)");
        }
        graph.ReleasePool(v1);
        v1.Destroy(result);
        v1.Destroy(shader.Shader);
    }

    private static void IndirectCount(IGpuDevice2 device, int width, int height, Action<bool, string> check)
    {
        var v1 = device.V1;
        var shader = device.CreateShader2(new ShaderDesc2(ColumnsVertex, Fragment, "meshlet self-test columns"));
        var kernel = device.CreateComputeShader2(new ComputeShaderDesc2(CountKernel, "meshlet self-test count", "#define YETI_HEAP_BUFFERS 1\n"));
        check(shader.Ok && kernel.Ok, "indirect count: the programs compile" + (shader.Ok ? "" : ": " + shader.Log) + (kernel.Ok ? "" : ": " + kernel.Log));
        if (!shader.Ok || !kernel.Ok) return;
        var pipeline = device.GetPipeline2(new PipelineDesc(shader.Shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true,
            ColorMask.All, new TargetFormats(TextureFormat.Rgba8)));
        var counter = device.GetComputePipeline2(new ComputePipelineDesc(kernel.Shader));
        // Four quads, one per column, and an indexed indirect command for each.
        var vertices = new Vector2[16];
        var indices = new ushort[24];
        var commands = new uint[4 * 5];
        for (var c = 0; c < 4; c++)
        {
            var x0 = c * 0.5f - 1f;
            vertices[c * 4] = new(x0, -1);
            vertices[c * 4 + 1] = new(x0 + 0.5f, -1);
            vertices[c * 4 + 2] = new(x0, 1);
            vertices[c * 4 + 3] = new(x0 + 0.5f, 1);
            ReadOnlySpan<int> quad = [0, 1, 2, 1, 3, 2];
            for (var k = 0; k < 6; k++) indices[c * 6 + k] = (ushort)(c * 4 + quad[k]);
            commands[c * 5] = 6;          // index count
            commands[c * 5 + 1] = 1;      // instances
            commands[c * 5 + 2] = (uint)(c * 6); // first index
        }
        var vertexBuffer = v1.CreateBuffer(new BufferDesc(16 * 8, BufferUsage.Vertex, Name: "meshlet self-test columns"), MemoryMarshal.AsBytes(vertices.AsSpan()));
        var indexBuffer = v1.CreateBuffer(new BufferDesc(24 * 2, BufferUsage.Index, Name: "meshlet self-test indices"), MemoryMarshal.AsBytes(indices.AsSpan()));
        var argsBuffer = v1.CreateBuffer(new BufferDesc(commands.Length * 4, BufferUsage.Indirect, Name: "meshlet self-test commands"), MemoryMarshal.AsBytes(commands.AsSpan()));
        var countBuffer = v1.CreateBuffer(new BufferDesc(16, BufferUsage.Storage | BufferUsage.Indirect, Name: "meshlet self-test count"), new byte[16]);
        var result = v1.CreateTexture(Target("meshlet self-test indirect count"));
        var graph = new RenderGraph();
        var output = graph.Import(result, v1.Describe(result), "indirect count");
        var count = graph.Import(countBuffer, new BufferDesc(16, BufferUsage.Storage | BufferUsage.Indirect), "draw count");
        graph.AddComputePass("write the draw count", (ctx, _) =>
        {
            var e = ctx.Encoder;
            e.UseHeap([HeapUse.ReadWrite(countBuffer)]);
            Push(e, 0, device.HeapIndexOf(countBuffer).Value);
            Push(e, 1, 3);
            e.BindComputePipeline(counter);
            e.Dispatch(1);
        }).Write(count, 0);
        graph.AddRenderPass("indirect count", (ctx, _) =>
        {
            var e = ctx.Encoder;
            e.BindPipeline(pipeline);
            e.BindVertexBuffers(0, [new BufferSlice(vertexBuffer, 0, 16 * 8)]);
            e.BindIndexBuffer(new BufferSlice(indexBuffer, 0, 24 * 2), IndexFormat.UInt16);
            PushColor(e);
            e.DrawIndexedIndirectCount(new BufferSlice(argsBuffer, 0, commands.Length * 4), new BufferSlice(countBuffer, 0, 4), 4);
        }).Color(output, LoadOp.Clear, StoreOp.Store, default).Read(count, GraphUsage.Indirect);
        var image = Frame(device, graph, result, width, height, check, "indirect count");
        if (image != null)
        {
            var columns = Columns(device, image);
            check(columns == "xxx.", $"indirect count: a kernel wrote the draw count (3) and DrawIndexedIndirectCount drew that many of 4 commands ({columns}, expected xxx.)");
        }
        graph.ReleasePool(v1);
        foreach (var b in (ReadOnlySpan<GpuBuffer>)[vertexBuffer, indexBuffer, argsBuffer, countBuffer]) v1.Destroy(b);
        v1.Destroy(result);
        v1.Destroy(shader.Shader);
        v1.Destroy(kernel.Shader);
    }
}

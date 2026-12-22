using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Yeti.Backend;

/// <summary>
/// Acceleration structures and ray queries on a real device (M23b B1, D-077), run after <see cref="MeshletSelfTest"/> by
/// the same switch (<c>YETI_DEBUG_DEVICE_SELFTEST=1</c>, Sandbox3D's <c>--device-selftest</c>) on a device with
/// <see cref="GpuFeatures2.RayQuery"/>; skipped (passing) elsewhere. Each case is read back and checked:
/// <list type="number">
/// <item><b>trace:</b> a bottom level over a 1×1 quad (two triangles, 16-bit indices), a top level of two instances of it
/// (at x = -1 with custom index 7, at x = +1 with 9), and a compute kernel that traces 8 rays down -Z with ray queries
/// (through the top level's device address in push constants) and stores each committed hit's custom index and distance:
/// the rays over the quads hit the right instance at t = 5, the rest miss;</item>
/// <item><b>refit:</b> the second instance moves to x = +2.5 and the top level is updated in place (same instance count):
/// a ray at 2.5 now hits it and the one at 1 misses;</item>
/// <item><b>compaction:</b> in the next frame (the build's frame has finished) the bottom level compacts to a smaller
/// structure (or stays, when the driver reports no saving), the top level is rebuilt over its address, and the rays hit as
/// before.</item>
/// </list>
/// The builds and the kernel are graph passes, so the build-to-trace barriers come from the graph's acceleration-structure
/// declarations.
/// </summary>
internal static class RayQuerySelfTest
{
    /// <summary>Rays traced per case.</summary>
    public const int Rays = 8;

    /// <summary>
    /// Push words 0..1: the top level's address; 2: the result buffer's heap index; 4..11: the rays' x. Each ray stores its
    /// committed hit's custom index + 1 (0 for a miss) and its distance (-1 for a miss).
    /// </summary>
    internal const string Kernel = """
        layout(local_size_x = 8) in;
        void main()
        {
            uint i = gl_GlobalInvocationID.x;
            float x = yetiPushF32(4 + int(i));
            rayQueryEXT query;
            rayQueryInitializeEXT(query, yetiPushTlas(0), gl_RayFlagsOpaqueEXT, 0xFFu, vec3(x, 0.0, 5.0), 0.0, vec3(0.0, 0.0, -1.0), 100.0);
            while (rayQueryProceedEXT(query)) { }
            uint id = 0u;
            float t = -1.0;
            if (rayQueryGetIntersectionTypeEXT(query, true) == gl_RayQueryCommittedIntersectionTriangleEXT)
            {
                id = uint(rayQueryGetIntersectionInstanceCustomIndexEXT(query, true)) + 1u;
                t = rayQueryGetIntersectionTEXT(query, true);
            }
            yetiStore(yetiPushU32(2), i * 2u, id);
            yetiStore(yetiPushU32(2), i * 2u + 1u, floatBitsToUint(t));
        }
        """;

    /// <summary>The kernel's defines: ray queries and one heap buffer.</summary>
    internal const string KernelDefines = "#define YETI_RAY_QUERY 1\n#define YETI_HEAP_BUFFERS 1\n";

    private static readonly float[] RayX = [-1.4f, -1f, -0.6f, 0f, 0.6f, 1f, 1.4f, 2.5f];

    /// <summary>The outcome.</summary>
    /// <param name="Passed">Whether every check passed.</param>
    /// <param name="Report">One line per check.</param>
    public readonly record struct Result(bool Passed, string Report);

    /// <summary>What one traced ray found.</summary>
    /// <param name="Instance">The hit instance's custom index, or -1 for a miss.</param>
    /// <param name="Distance">The hit distance (-1 for a miss).</param>
    public readonly record struct Hit(int Instance, float Distance);

    /// <summary>The instances' x positions and custom indices of a case.</summary>
    private readonly record struct Placement(float X0, float X1);

    /// <summary>
    /// The hits a 1×1 quad at x = <paramref name="x0"/> (custom index 7) and one at <paramref name="x1"/> (9) give the 8
    /// rays (pure: what the GPU's answers are checked against).
    /// </summary>
    public static Hit[] Expected(float x0, float x1)
    {
        var hits = new Hit[Rays];
        for (var i = 0; i < Rays; i++)
        {
            var x = RayX[i];
            hits[i] = MathF.Abs(x - x0) < 0.5f ? new Hit(7, 5f) : MathF.Abs(x - x1) < 0.5f ? new Hit(9, 5f) : new Hit(-1, -1f);
        }
        return hits;
    }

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
        if (!device.Caps2.Has(GpuFeatures2.RayQuery | GpuFeatures2.Compute))
        {
            report.AppendLine("  PASS ray queries: this device has no acceleration structures (skipped)");
            return new Result(true, report.ToString());
        }
        Run(device, Math.Max(1, width), Math.Max(1, height), Check);
        return new Result(passed, report.ToString());
    }

    private static void Run(IGpuDevice2 device, int width, int height, Action<bool, string> check)
    {
        var v1 = device.V1;
        var kernel = device.CreateComputeShader2(new ComputeShaderDesc2(Kernel, "ray query self-test", KernelDefines));
        check(kernel.Ok, "ray queries: the GL_EXT_ray_query kernel compiles" + (kernel.Ok ? "" : ": " + kernel.Log));
        if (!kernel.Ok) return;
        var pipeline = device.GetComputePipeline2(new ComputePipelineDesc(kernel.Shader));

        // A 1×1 quad in the XY plane at z = 0, two triangles.
        ReadOnlySpan<Vector3> quad = [new(-0.5f, -0.5f, 0), new(0.5f, -0.5f, 0), new(-0.5f, 0.5f, 0), new(0.5f, 0.5f, 0)];
        ReadOnlySpan<ushort> indices = [0, 1, 2, 1, 3, 2];
        var positions = v1.CreateBuffer(new BufferDesc(4 * 12, BufferUsage.Vertex, Name: "ray query self-test quad"), MemoryMarshal.AsBytes(quad));
        var indexBuffer = v1.CreateBuffer(new BufferDesc(6 * 2, BufferUsage.Index, Name: "ray query self-test indices"), MemoryMarshal.AsBytes(indices));
        var output = v1.CreateBuffer(new BufferDesc(Rays * 8, BufferUsage.Storage, Name: "ray query self-test hits"), new byte[Rays * 8]);
        var geometry = new AccelerationStructureGeometry(new BufferSlice(positions, 0, 48), 12, 4, new BufferSlice(indexBuffer, 0, 12), IndexFormat.UInt16, 2);
        var blas = device.CreateAccelerationStructure(AccelerationStructureDesc.Bottom(AccelerationStructureFlags.AllowCompaction, "ray query self-test quad", geometry));
        var tlas = device.CreateAccelerationStructure(AccelerationStructureDesc.Top(2, AccelerationStructureFlags.AllowUpdate, "ray query self-test scene"));
        try
        {
            var built = device.Describe(blas);
            check(built.Bytes > 0 && built.BuildScratchBytes > 0 && built.Primitives == 2 && !built.Built,
                $"ray queries: a bottom level of 2 triangles is sized ({built.Bytes} bytes, {built.BuildScratchBytes} bytes of scratch)");

            // 1. Build both levels, trace.
            var hits = Frame(device, width, height, pipeline, blas, tlas, output, new Placement(-1f, 1f), bottom: true, update: false, check, "trace");
            if (hits != null) CheckHits(check, "trace: a bottom level, a top level of 2 instances and a compute kernel's ray queries hit the right instances at t = 5",
                hits, Expected(-1f, 1f));

            // 2. Move the second instance and refit the top level.
            hits = Frame(device, width, height, pipeline, blas, tlas, output, new Placement(-1f, 2.5f), bottom: false, update: true, check, "refit");
            if (hits != null) CheckHits(check, "refit: the second instance moved to x = 2.5 and the top level was updated in place", hits, Expected(-1f, 2.5f));

            // 3. Compact the bottom level (its build's frame has finished: the readback waited), rebuild the top level over it.
            var before = device.Describe(blas).Bytes;
            var compacted = false;
            hits = Frame(device, width, height, pipeline, blas, tlas, output, new Placement(-1f, 1f), bottom: false, update: false, check, "compaction",
                () => compacted = device.TryCompact(blas));
            var after = device.Describe(blas);
            // A driver may report no saving (lavapipe sizes exactly): then nothing is copied, and the structure counts as compacted.
            check(after.Compacted && after.Bytes <= before && compacted == after.Bytes < before,
                $"compaction: the bottom level compacted from {before} to {after.Bytes} bytes once its build's frame had finished"
                + (compacted ? "" : " (the driver reported no saving, so nothing was copied)"));
            if (hits != null) CheckHits(check, "compaction: rays hit the compacted bottom level through the rebuilt top level", hits, Expected(-1f, 1f));
        }
        finally
        {
            device.Destroy(tlas);
            device.Destroy(blas);
            foreach (var b in (ReadOnlySpan<GpuBuffer>)[positions, indexBuffer, output]) v1.Destroy(b);
            v1.Destroy(kernel.Shader);
        }
    }

    private static void CheckHits(Action<bool, string> check, string what, Hit[] hits, Hit[] expected)
    {
        var ok = true;
        var text = new StringBuilder();
        for (var i = 0; i < Rays; i++)
        {
            var h = hits[i];
            var e = expected[i];
            ok &= h.Instance == e.Instance && MathF.Abs(h.Distance - e.Distance) < 1e-3f;
            text.Append(h.Instance < 0 ? "." : h.Instance.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        var wanted = new StringBuilder();
        foreach (var e in expected) wanted.Append(e.Instance < 0 ? "." : e.Instance.ToString(System.Globalization.CultureInfo.InvariantCulture));
        check(ok, $"{what} ({text}, expected {wanted})");
    }

    /// <summary>One frame: optionally <paramref name="before"/> (inside the frame, before its passes), the builds, the trace; the hits read back after it.</summary>
    private static Hit[]? Frame(IGpuDevice2 device, int width, int height, GpuComputePipeline pipeline, GpuAccelerationStructure blas, GpuAccelerationStructure tlas,
        GpuBuffer output, Placement placement, bool bottom, bool update, Action<bool, string> check, string what, Action? before = null)
    {
        var v1 = device.V1;
        var cmd = v1.BeginFrame(width, height);
        if (cmd == null)
        {
            check(false, $"{what}: BeginFrame returned a command list");
            return null;
        }
        before?.Invoke();
        var graph = new RenderGraph();
        var blasG = graph.ImportAccelerationStructure(device.StorageOf(blas), "quad");
        var tlasG = graph.ImportAccelerationStructure(device.StorageOf(tlas), "scene");
        var hits = graph.Import(output, new BufferDesc(Rays * 8, BufferUsage.Storage), "hits");
        var build = graph.AddComputePass("build acceleration structures", (ctx, _) =>
        {
            var e = ctx.Encoder;
            if (bottom) e.BuildBottomLevel(blas);
            var address = device.DeviceAddressOf(blas);
            var slice = e.Transient(2 * AccelerationStructureInstance.Size, BufferUsage.Storage, out var data);
            var instances = MemoryMarshal.Cast<byte, AccelerationStructureInstance>(data);
            instances[0] = AccelerationStructureInstance.Create(Matrix4x4.CreateTranslation(placement.X0, 0, 0), address, 7);
            instances[1] = AccelerationStructureInstance.Create(Matrix4x4.CreateTranslation(placement.X1, 0, 0), address, 9, flags: InstanceFlags.TriangleCullDisable);
            e.BuildTopLevel(tlas, slice, 2, update);
        });
        if (bottom) build.Builds(blasG);
        build.Builds(tlasG);
        graph.AddComputePass("trace rays", (ctx, _) =>
        {
            var e = ctx.Encoder;
            e.UseHeap([HeapUse.ReadWrite(output), HeapUse.Traced(tlas)]);
            Span<uint> words = stackalloc uint[4 + Rays];
            var address = device.DeviceAddressOf(tlas);
            words[0] = (uint)address;
            words[1] = (uint)(address >> 32);
            words[2] = device.HeapIndexOf(output).Value;
            for (var i = 0; i < Rays; i++) words[4 + i] = BitConverter.SingleToUInt32Bits(RayX[i]);
            e.PushConstants(MemoryMarshal.AsBytes(words));
            e.BindComputePipeline(pipeline);
            e.Dispatch(1);
        }).Write(hits, 0).Read(tlasG, GraphUsage.AccelerationStructureRead);
        if (!graph.Compile(device.Caps2))
        {
            check(false, $"{what}: the graph compiles: " + string.Join("; ", graph.Errors));
            v1.EndFrame(cmd);
            return null;
        }
        graph.Execute(device);
        v1.EndFrame(cmd);
        if (graph.Errors.Count > 0) check(false, $"{what}: the graph ran clean: " + string.Join("; ", graph.Errors));
        var bytes = v1.ReadBufferForTests(output, 0, Rays * 8);
        var words2 = MemoryMarshal.Cast<byte, uint>(bytes);
        var result = new Hit[Rays];
        for (var i = 0; i < Rays; i++) result[i] = new Hit((int)words2[i * 2] - 1, BitConverter.UInt32BitsToSingle(words2[i * 2 + 1]));
        return result;
    }
}

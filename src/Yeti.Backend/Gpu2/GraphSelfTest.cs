using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Yeti.Backend;

/// <summary>
/// Contract v2 and the render graph on a real device (D-077 A4), run after <see cref="DeviceSelfTest"/> by the same
/// switch (<c>YETI_DEBUG_DEVICE_SELFTEST=1</c>, Sandbox3D's <c>--device-selftest</c>): natively at the full tier, and
/// through the portable adapter on SDL3 and GL. Its programs are v2 programs (<see cref="ShaderInterface2"/>, values in
/// push constants; since M23b B5c part 2, when the native device stopped drawing v1 programs). It renders 64×64 targets
/// and reads them back:
/// <list type="bullet">
/// <item>a chain of transients: a clear folded into the next pass's load operation, a draw, a pass that samples it, two
/// copies (the second transient reusing the first one's resource), and a pass nobody reads, culled; the barriers the
/// full tier derived, none on the portable tier; the row order the tier's conventions promise;</item>
/// <item>a v1 island writing a target a copy pass then reads (the island boundaries);</item>
/// <item>the depth conventions: a clear to the far plane and the tier's depth test;</item>
/// <item>two dependent dispatches in one compute pass (a barrier on the full tier, a split into two v1 compute passes on
/// the portable tier), skipped without compute;</item>
/// <item>GPU timestamps around every pass, read back without waiting, skipped where the device has none;</item>
/// <item>the graph validator catching a read of an unwritten transient.</item>
/// </list>
/// </summary>
internal static class GraphSelfTest
{
    private const int Size = 64;

    // Word 0..3: the colour; word 4: the clip depth. v2 clip space is Y-down, so the position's Y is negated: the
    // triangles below keep their GL meaning (NDC -1 at the bottom) on every tier.
    private const string FlatVertexSource = """
        in vec2 vertexPosition;
        void main() { gl_Position = vec4(vertexPosition.x, -vertexPosition.y, yetiPushF32(4), 1.0); }
        """;

    private const string ColorFragmentSource = """
        out vec4 finalColor;
        void main() { finalColor = yetiPushVec4(0); }
        """;

    // Word 0: the source texture's heap index. Copies the texel under the fragment: rows as stored, so the copy keeps the
    // source's row order.
    private const string CopyFragmentSource = """
        out vec4 finalColor;
        void main() { finalColor = yetiTexelFetch(yetiPushU32(0), ivec2(gl_FragCoord.xy), 0); }
        """;

    // Word 0: the values buffer's heap index.
    internal const string ComputeFirstSource = """
        layout(local_size_x = 64) in;
        void main() { uint i = gl_GlobalInvocationID.x; yetiStore(yetiPushU32(0), i, i); }
        """;

    // Reads what the first dispatch wrote: wrong unless the two are ordered.
    internal const string ComputeSecondSource = """
        layout(local_size_x = 64) in;
        void main() { uint i = gl_GlobalInvocationID.x; uint b = yetiPushU32(0); yetiStore(b, i, yetiLoad(b, i) * 2u + 1u); }
        """;

    private const string HeapBuffers = "#define YETI_HEAP_BUFFERS 1\n";

    private static readonly Color Red = new(255, 0, 0, 255), Blue = new(0, 0, 255, 255), Green = new(0, 255, 0, 255);

    /// <summary>Shared by the cases: the device, the report, and the programs.</summary>
    private sealed class Run(IGpuDevice2 device, int width, int height)
    {
        public readonly IGpuDevice2 Device = device;
        public readonly IGpuDevice V1 = device.V1;
        public readonly int Width = Math.Max(1, width), Height = Math.Max(1, height);
        public readonly StringBuilder Report = new();
        public bool Passed = true;
        public GpuShader Flat, Copy;
        public GpuPipeline FlatPipeline, CopyPipeline, DepthPipeline;
        public GpuBuffer Triangle, FullScreen;

        public void Check(bool ok, string what)
        {
            Passed &= ok;
            Report.Append(ok ? "  PASS " : "  FAIL ").AppendLine(what);
        }

        public void Skip(string what) => Report.Append("  PASS ").Append(what).AppendLine(" (skipped)");

        /// <summary>The pixel at image (<paramref name="x"/>, <paramref name="y"/>), y from the top, of a read-back target written in the tier's row order.</summary>
        public Color Pixel(ImageData image, int x, int y) => image.GetRgba8(x, Device.Conventions2.TopRowFirst ? y : image.Height - 1 - y);

        public void Expect(ImageData? image, int x, int y, Color want, string what)
        {
            if (image == null) return;
            var got = Pixel(image, x, y);
            Check(got == want, $"{what}: pixel ({x},{y}) from the top is {got}");
        }
    }

    /// <summary>The outcome.</summary>
    /// <param name="Passed">Whether every check passed.</param>
    /// <param name="Report">One line per check.</param>
    public readonly record struct Result(bool Passed, string Report);

    /// <summary>Runs every case on <paramref name="device"/> as frames of <paramref name="width"/>×<paramref name="height"/>; it leaves no frame open.</summary>
    public static Result Execute(IGpuDevice2 device, int width, int height)
    {
        var run = new Run(device, width, height);
        var caps = device.Caps2;
        var conventions = device.Conventions2;
        run.Check(caps.IsFull == (conventions.TopRowFirst && conventions.ReverseZ),
            $"{caps.Tier} tier: rows {(conventions.TopRowFirst ? "top first" : "bottom first")}, {(conventions.ReverseZ ? "reverse-Z" : "standard depth")}, far depth {conventions.FarDepth}");
        if (!Programs(run)) return new Result(false, run.Report.ToString());
        try
        {
            Chain(run);
            Island(run);
            Depth(run);
            Compute(run);
            Timestamps(run);
            Validation(run);
        }
        finally
        {
            var v1 = run.V1;
            v1.Destroy(run.Triangle);
            v1.Destroy(run.FullScreen);
            v1.Destroy(run.Flat);
            v1.Destroy(run.Copy);
        }
        return new Result(run.Passed, run.Report.ToString());
    }

    private static bool Programs(Run run)
    {
        var v1 = run.V1;
        var device = run.Device;
        var layout = new VertexLayout(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));
        var flat = device.CreateShader2(new ShaderDesc2(FlatVertexSource, ColorFragmentSource, "graph self-test flat"));
        var copy = device.CreateShader2(new ShaderDesc2(FlatVertexSource, CopyFragmentSource, "graph self-test copy"));
        run.Check(flat.Ok && copy.Ok, "the self-test's v2 programs compile" + (flat.Ok ? "" : ": " + flat.Log) + (copy.Ok ? "" : ": " + copy.Log));
        if (!flat.Ok || !copy.Ok) return false;
        run.Flat = flat.Shader;
        run.Copy = copy.Shader;
        var rgba = new TargetFormats(TextureFormat.Rgba8);
        run.FlatPipeline = device.GetPipeline2(new PipelineDesc(run.Flat, layout, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true, ColorMask.All, rgba));
        run.CopyPipeline = device.GetPipeline2(new PipelineDesc(run.Copy, layout, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true, ColorMask.All, rgba));
        // v2 programs test depth in the tier's conventions: a standard LessEqual becomes GreaterEqual with reverse-Z.
        var compare = device.Conventions2.DepthCompare(CompareOp.LessEqual);
        run.DepthPipeline = device.GetPipeline2(new PipelineDesc(run.Flat, layout, Primitive.Triangles, BlendState.None, new DepthState(true, true, compare), CullMode.None, true,
            ColorMask.All, new TargetFormats(TextureFormat.Rgba8, Depth: TextureFormat.Depth24)));
        // The lower-left half (x + y <= 0 in NDC), and a triangle covering the whole target.
        ReadOnlySpan<Vector2> triangle = [new(-1, -1), new(1, -1), new(-1, 1)];
        ReadOnlySpan<Vector2> full = [new(-1, -1), new(3, -1), new(-1, 3)];
        run.Triangle = v1.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex, Name: "graph self-test triangle"), MemoryMarshal.AsBytes(triangle));
        run.FullScreen = v1.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex, Name: "graph self-test full screen"), MemoryMarshal.AsBytes(full));
        return true;
    }

    /// <summary>Draws a flat triangle from <paramref name="vertices"/> at clip depth <paramref name="depth"/>.</summary>
    private static void DrawFlat(Run run, ICommandEncoder encoder, GpuPipeline pipeline, GpuBuffer vertices, Color color, float depth = 0)
    {
        Span<float> words = [color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f, depth];
        encoder.PushConstants(MemoryMarshal.AsBytes(words));
        encoder.BindPipeline(pipeline);
        encoder.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 24)]);
        encoder.Draw(3);
    }

    /// <summary>Draws the whole target with the copy program, which copies <paramref name="source"/> texel for texel through its heap index.</summary>
    private static void DrawCopy(Run run, ICommandEncoder encoder, GpuTexture source)
    {
        encoder.UseHeap([HeapUse.Sampled(source)]);
        Span<uint> words = [run.Device.HeapIndexOf(source).Value, 0, 0, 0, BitConverter.SingleToUInt32Bits(0f)];
        encoder.PushConstants(MemoryMarshal.AsBytes(words));
        encoder.BindPipeline(run.CopyPipeline);
        encoder.BindVertexBuffers(0, [new BufferSlice(run.FullScreen, 0, 24)]);
        encoder.Draw(3);
    }

    private static TextureDesc Target(string name) => new(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: name);

    /// <summary>Clear (folded) → draw → sample into a second transient → sample into a third (reusing the first's texture) → copy into an import; one culled pass.</summary>
    private static void Chain(Run run)
    {
        var v1 = run.V1;
        var result = v1.CreateTexture(Target("graph self-test result"));
        var graph = new RenderGraph();
        var scene = graph.CreateTexture(Target("scene"));
        var copy = graph.CreateTexture(Target("copy"));
        var again = graph.CreateTexture(Target("again"));
        var unused = graph.CreateTexture(Target("nobody reads this"));
        var output = graph.Import(result, v1.Describe(result), "result");
        graph.AddClear("clear scene", scene, Blue);
        var draw = graph.AddRenderPass("draw", (ctx, s) => DrawFlat((Run)s!, ctx.Encoder, ((Run)s!).FlatPipeline, ((Run)s!).Triangle, Red), run).Color(scene).Index;
        var sample = graph.AddRenderPass("sample", (ctx, s) => DrawCopy((Run)s!, ctx.Encoder, ctx.Texture(scene)), run).Color(copy, LoadOp.DontCare).Read(scene).Index;
        graph.AddRenderPass("sample again", (ctx, s) => DrawCopy((Run)s!, ctx.Encoder, ctx.Texture(copy)), run).Color(again, LoadOp.DontCare).Read(copy);
        graph.AddCopyPass("copy out", (ctx, _) => ctx.Encoder.CopyTexture(new TextureCopy(ctx.Texture(again), ctx.Texture(output), new RectI(0, 0, Size, Size))))
            .CopyFrom(again).CopyTo(output);
        graph.AddRenderPass("culled", (ctx, s) => DrawFlat((Run)s!, ctx.Encoder, ((Run)s!).FlatPipeline, ((Run)s!).Triangle, Green), run).Color(unused, LoadOp.Clear);
        var ok = graph.Compile(run.Device.Caps2);
        run.Check(ok, "transients: the graph compiles" + (ok ? "" : ": " + string.Join("; ", graph.Errors)));
        if (!ok) return;
        run.Check(graph.FoldedClears == 1 && graph.LoadOf(draw, scene) == LoadOp.Clear, "clear folding: the clear-only pass became the draw's load operation");
        run.Check(graph.CulledPasses == 1, $"culling: the pass nobody reads is culled ({graph.CulledPasses} culled)");
        run.Check(graph.AliasedTransients >= 1 && graph.PhysicalOf(again) == graph.PhysicalOf(scene),
            $"transients: the third reuses the first one's texture ({graph.AliasedTransients} aliased, pool of {graph.PoolSize})");
        if (run.Device.Caps2.IsFull)
        {
            var toSampled = false;
            foreach (var b in graph.BarriersBefore(sample))
                toSampled |= b.Resource == graph.PhysicalOf(scene) && b.From == GraphLayout.ColorAttachment && b.To == GraphLayout.ShaderReadOnly;
            run.Check(toSampled && graph.AllBarriers.Length > 0,
                $"barriers: derived ({graph.AllBarriers.Length}), the scene moves from colour attachment to shader-read before it is sampled");
        }
        else run.Check(graph.AllBarriers.IsEmpty, "barriers: none on the portable tier (the v1 device synchronizes)");

        ImageData? image = null;
        var cmd = v1.BeginFrame(run.Width, run.Height);
        if (cmd == null)
        {
            run.Check(false, "BeginFrame returned a command list");
            return;
        }
        graph.Execute(run.Device);
        cmd.Readback(result, i => image = i);
        v1.EndFrame(cmd);
        run.Check(image != null && !Undeclared(graph), "transients: the frame ran and read back, with every binding declared" + Findings(graph));
        run.Expect(image, 4, 59, Red, "transients: the triangle drawn, sampled twice and copied (lower left)");
        run.Expect(image, 59, 4, Blue, "transients: the folded clear's colour (upper right)");
        graph.ReleasePool(v1);
        v1.Destroy(result);
    }

    /// <summary>A v1 island clears an import to green; a copy pass reads it into another import.</summary>
    private static void Island(Run run)
    {
        var v1 = run.V1;
        var target = v1.CreateTexture(Target("graph self-test island target"));
        var result = v1.CreateTexture(Target("graph self-test island result"));
        var graph = new RenderGraph();
        var island = graph.Import(target, v1.Describe(target), "island target");
        var output = graph.Import(result, v1.Describe(result), "island result");
        var islandPass = graph.AddIsland("v1 island", (ctx, s) =>
        {
            var list = ctx.Island;
            list.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(ctx.Texture(island), LoadOp.Clear, StoreOp.Store, Green), Name: "island clear"));
            list.EndRenderPass();
        }).Writes(island).Index;
        graph.AddCopyPass("read the island", (ctx, _) => ctx.Encoder.CopyTexture(new TextureCopy(ctx.Texture(island), ctx.Texture(output), new RectI(0, 0, Size, Size))))
            .CopyFrom(island).CopyTo(output);
        var ok = graph.Compile(run.Device.Caps2);
        run.Check(ok, "island: the graph compiles" + (ok ? "" : ": " + string.Join("; ", graph.Errors)));
        if (!ok) return;
        ImageData? image = null;
        var cmd = v1.BeginFrame(run.Width, run.Height);
        if (cmd == null)
        {
            run.Check(false, "BeginFrame returned a command list (island)");
            return;
        }
        graph.Execute(run.Device);
        cmd.Readback(result, i => image = i);
        v1.EndFrame(cmd);
        run.Check(graph.IsLive(islandPass), "island: v1 islands are never culled");
        run.Expect(image, 32, 32, Green, "island: the island's clear, copied by a v2 pass after it");
        v1.Destroy(target);
        v1.Destroy(result);
    }

    /// <summary>A depth attachment cleared to the tier's far plane, drawn with the tier's depth test: the triangle must pass.</summary>
    private static void Depth(Run run)
    {
        var v1 = run.V1;
        var result = v1.CreateTexture(Target("graph self-test depth result"));
        var graph = new RenderGraph();
        var depth = graph.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Depth24, TextureUsage.RenderTarget, Name: "depth"));
        var output = graph.Import(result, v1.Describe(result), "depth result");
        graph.AddClear("clear depth", depth, run.Device.Conventions2.FarDepth);
        graph.AddRenderPass("depth test", (ctx, s) => DrawFlat((Run)s!, ctx.Encoder, ((Run)s!).DepthPipeline, ((Run)s!).Triangle, Red, 0f), run)
            .Color(output, LoadOp.Clear, StoreOp.Store, Blue).Depth(depth, LoadOp.Load, StoreOp.DontCare);
        var ok = graph.Compile(run.Device.Caps2);
        run.Check(ok && graph.FoldedClears == 1, "depth: the graph compiles, the far clear folded into the depth load" + (ok ? "" : ": " + string.Join("; ", graph.Errors)));
        if (!ok) return;
        ImageData? image = null;
        var cmd = v1.BeginFrame(run.Width, run.Height);
        if (cmd == null)
        {
            run.Check(false, "BeginFrame returned a command list (depth)");
            return;
        }
        graph.Execute(run.Device);
        cmd.Readback(result, i => image = i);
        v1.EndFrame(cmd);
        run.Expect(image, 4, 59, Red, $"depth: cleared to {run.Device.Conventions2.FarDepth}, v1 LessEqual test passes ({run.Device.Conventions2.DepthCompare(CompareOp.LessEqual)} in the tier's depth)");
        graph.ReleasePool(v1);
        v1.Destroy(result);
    }

    /// <summary>Two dependent dispatches in one compute pass: values[i] = 2i + 1 only if the second sees the first's writes.</summary>
    private static void Compute(Run run)
    {
        var v1 = run.V1;
        if (!run.Device.Caps2.Has(GpuFeatures2.Compute | GpuFeatures2.StorageBuffers))
        {
            run.Skip("compute: dependent dispatches need compute and storage buffers");
            return;
        }
        var first = run.Device.CreateComputeShader2(new ComputeShaderDesc2(ComputeFirstSource, "graph self-test first", HeapBuffers));
        var second = run.Device.CreateComputeShader2(new ComputeShaderDesc2(ComputeSecondSource, "graph self-test second", HeapBuffers));
        run.Check(first.Ok && second.Ok, "compute: the shaders compile" + (first.Ok ? "" : ": " + first.Log) + (second.Ok ? "" : ": " + second.Log));
        if (!first.Ok || !second.Ok) return;
        var pipelines = (run.Device.GetComputePipeline2(new ComputePipelineDesc(first.Shader)), run.Device.GetComputePipeline2(new ComputePipelineDesc(second.Shader)));
        var buffer = v1.CreateBuffer(new BufferDesc(64 * 4, BufferUsage.Storage, Name: "graph self-test values"));
        var graph = new RenderGraph();
        var values = graph.Import(buffer, new BufferDesc(64 * 4, BufferUsage.Storage), "values");
        var index = run.Device.HeapIndexOf(buffer).Value;
        var pass = graph.AddComputePass("dependent dispatches", (ctx, s) =>
        {
            var (a, b) = ((GpuComputePipeline, GpuComputePipeline))s!;
            ctx.Encoder.UseHeap([HeapUse.ReadWrite(ctx.Buffer(values))]);
            ctx.Encoder.PushConstants(BitConverter.GetBytes(index));
            ctx.Encoder.BindComputePipeline(a);
            ctx.Encoder.Dispatch(1);
            ctx.Encoder.BindComputePipeline(b);
            ctx.Encoder.Dispatch(1);
        }, pipelines).Write(values, 0).Index;
        var ok = graph.Compile(run.Device.Caps2);
        run.Check(ok && graph.HasDependentDispatches(pass), "compute: the pass's dispatches are ordered (it writes storage)" + (ok ? "" : ": " + string.Join("; ", graph.Errors)));
        var splits = (run.Device as PortableGpuDevice)?.SplitComputePasses ?? 0;
        var cmd = v1.BeginFrame(run.Width, run.Height);
        if (ok && cmd != null)
        {
            graph.Execute(run.Device);
            v1.EndFrame(cmd);
            if (run.Device is PortableGpuDevice portable)
                run.Check(portable.SplitComputePasses == splits + 1, "compute: the adapter split the pass into two v1 compute passes (SDL_gpu's ordering)");
            var bytes = v1.ReadBufferForTests(buffer, 0, 64 * 4);
            var read = MemoryMarshal.Cast<byte, uint>(bytes);
            var right = true;
            for (var i = 0; i < 64; i++) right &= read[i] == (uint)(2 * i + 1);
            run.Check(right, $"compute: the second dispatch saw the first's writes (values[5] = {read[5]}, expected 11)");
        }
        v1.Destroy(buffer);
        v1.Destroy(first.Shader);
        v1.Destroy(second.Shader);
    }

    /// <summary>Frames of one graph with two passes; after the frames in flight, each pass has a GPU time.</summary>
    private static void Timestamps(Run run)
    {
        var v1 = run.V1;
        if (!run.Device.Caps2.Has(GpuFeatures2.Timestamps))
        {
            run.Skip("timestamps: this device has no GPU timestamps (the portable tier on SDL3)");
            return;
        }
        var result = v1.CreateTexture(Target("graph self-test timed result"));
        var graph = new RenderGraph();
        var timings = new List<(string Pass, double Milliseconds)>();
        for (var frame = 0; frame < run.Device.Caps2.FramesInFlight + 6 && timings.Count == 0; frame++)
        {
            graph.Reset();
            var output = graph.Import(result, v1.Describe(result), "timed result");
            var scene = graph.CreateTexture(Target("timed scene"));
            graph.AddRenderPass("timed draw", (ctx, s) => DrawFlat((Run)s!, ctx.Encoder, ((Run)s!).FlatPipeline, ((Run)s!).Triangle, Red), run).Color(scene, LoadOp.Clear);
            graph.AddCopyPass("timed copy", (ctx, _) => ctx.Encoder.CopyTexture(new TextureCopy(ctx.Texture(scene), ctx.Texture(output), new RectI(0, 0, Size, Size))))
                .CopyFrom(scene).CopyTo(output);
            if (!graph.Compile(run.Device.Caps2)) break;
            var cmd = v1.BeginFrame(run.Width, run.Height);
            if (cmd == null) break;
            graph.ReadTimings(run.Device.CompletedTimestamps, timings);
            graph.Execute(run.Device);
            v1.EndFrame(cmd);
        }
        run.Check(timings.Count == 2 && timings[0].Pass == "timed draw" && timings[1].Pass == "timed copy" && timings.TrueForAll(t => t.Milliseconds >= 0),
            "timestamps: every pass of a completed frame has a GPU time, read without waiting (" + string.Join(", ", timings.ConvertAll(t => $"{t.Pass} {t.Milliseconds:0.###} ms")) + ")");
        graph.ReleasePool(v1);
        v1.Destroy(result);
    }

    /// <summary>The validator: a transient sampled before anything wrote it is an error, caught without running anything.</summary>
    private static void Validation(Run run)
    {
        var graph = new RenderGraph();
        var never = graph.CreateTexture(Target("never written"));
        var sink = graph.CreateTexture(Target("sink"));
        graph.AddRenderPass("reads garbage", null).Color(sink, LoadOp.Clear).Read(never).NeverCull();
        var ok = graph.Compile(run.Device.Caps2);
        run.Check(!ok && graph.Errors.Count > 0 && graph.Errors[0].Rule == GraphRule.ReadBeforeWrite, "validation: a read of an unwritten transient is an error (ReadBeforeWrite)");
    }

    private static bool Undeclared(RenderGraph graph)
    {
        foreach (var e in graph.Errors)
            if (e.Rule == GraphRule.UndeclaredResource) return true;
        return false;
    }

    private static string Findings(RenderGraph graph) => graph.Errors.Count == 0 ? "" : " (" + string.Join("; ", graph.Errors) + ")";
}

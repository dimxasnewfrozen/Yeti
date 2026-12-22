using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Yeti.Backend;

/// <summary>
/// Shader interface v2 and the bindless heap on a real device, run after <see cref="GraphSelfTest"/> by
/// the same switch (<c>YETI_DEBUG_DEVICE_SELFTEST=1</c>, Sandbox3D's <c>--device-selftest</c>): natively at the full
/// tier, through the portable adapter on SDL3 and GL. Every case is a v2 program (<see cref="ShaderInterface2"/>) in a
/// render graph pass, read back:
/// <list type="bullet">
/// <item>non-uniform heap indexing: one full-screen draw samples a different heap texture per stripe (16 on the full
/// tier, the portable tier's 8 units), the indices and a tint in push constants, the bottom half tinted (Y-down);</item>
/// <item>reverse-Z with an infinite far plane (full tier) or standard depth (portable): the frame constants' projection,
/// three quads at view distances 10, 5 and 20 drawn in that order with the tier's depth test; the nearest one wins;</item>
/// <item>a compute kernel reading a texture and writing a buffer through heap indices (skipped without compute);</item>
/// <item>a buffer read through its device address (full tier only);</item>
/// <item>heap slot reuse: a freed texture's index isn't handed out until the timeline has passed it, and is afterwards
/// (full tier only; the portable tier's indices are its handles' slots).</item>
/// </list>
/// </summary>
internal static class BindlessSelfTest
{
    private const int Size = 64;

    internal const string StripesVertex = """
        in vec2 vertexPosition;
        out vec2 uv;
        void main()
        {
            uv = vertexPosition * 0.5 + 0.5; // v2 clip space is Y-down: uv.y 0 is the image's top row
            gl_Position = vec4(vertexPosition, 0.5, 1.0);
        }
        """;

    // Words 0..STRIPES-1: the stripes' heap indices; word 16: the sampler; words 20..23: the bottom half's tint.
    internal const string StripesFragment = """
        in vec2 uv;
        out vec4 finalColor;
        void main()
        {
            int stripe = min(int(uv.x * float(STRIPES)), STRIPES - 1);
            vec4 c = yetiSample(yetiPushU32(stripe), yetiPushU32(16), vec2(0.5));
            finalColor = uv.y < 0.5 ? c : c * yetiPushVec4(20);
        }
        """;

    // Word 0: the view distance; words 4..7: the colour.
    internal const string DepthVertex = """
        in vec2 vertexPosition;
        void main()
        {
            float distance = yetiPushF32(0);
            gl_Position = yetiViewProjection * vec4(vertexPosition * distance, -distance, 1.0);
        }
        """;

    internal const string DepthFragment = """
        out vec4 finalColor;
        void main() { finalColor = yetiPushVec4(4); }
        """;

    // Word 0: the texture's heap index; word 1: the buffer's.
    internal const string KernelSource = """
        layout(local_size_x = 64) in;
        void main()
        {
            uint i = gl_GlobalInvocationID.x;
            vec4 texel = yetiTexelFetch(yetiPushU32(0), ivec2(int(i % 8u), int(i / 8u)), 0);
            yetiStore(yetiPushU32(1), i, packUnorm4x8(texel));
        }
        """;

    // Words 0..1: the source buffer's address; word 2: the destination's heap index.
    internal const string AddressSource = """
        layout(local_size_x = 64) in;
        layout(buffer_reference, std430, buffer_reference_align = 4) readonly buffer YetiWords { uint words[]; };
        void main()
        {
            uint i = gl_GlobalInvocationID.x;
            YetiWords source = YetiWords(yetiPushAddress(0));
            yetiStore(yetiPushU32(2), i, source.words[i] * 3u);
        }
        """;

    private static readonly VertexLayout Positions = new(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));

    /// <summary>The outcome.</summary>
    /// <param name="Passed">Whether every check passed.</param>
    /// <param name="Report">One line per check.</param>
    public readonly record struct Result(bool Passed, string Report);

    /// <summary>One run's device, target size and report.</summary>
    private sealed class Run(IGpuDevice2 device, int width, int height)
    {
        public readonly IGpuDevice2 Device = device;
        public readonly IGpuDevice V1 = device.V1;
        public readonly int Width = Math.Max(1, width), Height = Math.Max(1, height);
        public readonly StringBuilder Report = new();
        public bool Passed = true;
        public GpuBuffer FullScreen;

        public void Check(bool ok, string what)
        {
            Passed &= ok;
            Report.Append(ok ? "  PASS " : "  FAIL ").AppendLine(what);
        }

        public void Skip(string what) => Report.Append("  PASS ").Append(what).AppendLine(" (skipped)");

        public Color Pixel(ImageData image, int x, int y) => image.GetRgba8(x, Device.Conventions2.TopRowFirst ? y : image.Height - 1 - y);

        /// <summary>Runs one frame with <paramref name="graph"/> (compiled) and reads <paramref name="result"/> back (default: none).</summary>
        public ImageData? Frame(RenderGraph graph, GpuTexture result, string what)
        {
            if (!graph.Compile(Device.Caps2))
            {
                Check(false, $"{what}: the graph compiles: " + string.Join("; ", graph.Errors));
                return null;
            }
            var cmd = V1.BeginFrame(Width, Height);
            if (cmd == null)
            {
                Check(false, $"{what}: BeginFrame returned a command list");
                return null;
            }
            ImageData? image = null;
            graph.Execute(Device);
            if (!result.IsNull) cmd.Readback(result, i => image = i);
            V1.EndFrame(cmd);
            if (graph.Errors.Count > 0) Check(false, $"{what}: the graph ran clean: " + string.Join("; ", graph.Errors));
            return image;
        }
    }

    /// <summary>Runs every case on <paramref name="device"/> as frames of <paramref name="width"/>×<paramref name="height"/>; it leaves no frame open.</summary>
    public static Result Execute(IGpuDevice2 device, int width, int height)
    {
        var run = new Run(device, width, height);
        var caps = device.Caps2;
        run.Check(caps.MaxPushConstantBytes == PushConstants.Bytes && caps.HeapTextures >= ShaderInterface2.PortableTextures,
            $"{caps.Tier} tier: {caps.MaxPushConstantBytes} B of push constants, {caps.HeapTextures} heap textures {(caps.IsFull ? "in the heap" : "per draw")}"
            + (caps.Has(GpuFeatures2.Bindless) ? ", bindless" : ""));
        ReadOnlySpan<Vector2> full = [new(-1, -1), new(3, -1), new(-1, 3)];
        run.FullScreen = run.V1.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex, Name: "bindless self-test full screen"), MemoryMarshal.AsBytes(full));
        try
        {
            if (caps.IsFull) Reuse(run); // first, so nothing else is freed between its frees and its frames
            Stripes(run);
            Depth(run);
            Kernel(run);
            Address(run);
        }
        finally
        {
            run.V1.Destroy(run.FullScreen);
        }
        return new Result(run.Passed, run.Report.ToString());
    }

    private static TextureDesc Target(string name) => new(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: name);

    /// <summary>The colour of stripe <paramref name="i"/>: distinct in every channel.</summary>
    internal static Color StripeColor(int i) => new((byte)(i * 16), (byte)(255 - i * 16), (byte)(i % 2 * 255), 255);

    private static GpuTexture Solid(IGpuDevice v1, Color color, string name)
    {
        var texture = v1.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, Name: name));
        var pixels = new byte[4 * 4 * 4];
        for (var p = 0; p < 16; p++) (pixels[p * 4], pixels[p * 4 + 1], pixels[p * 4 + 2], pixels[p * 4 + 3]) = (color.R, color.G, color.B, color.A);
        v1.UploadTexture(texture, new TextureRegion(0, 0, 4, 4), pixels);
        return texture;
    }

    private static void Push(ICommandEncoder encoder, int word, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        MemoryMarshal.Write(bytes, in value);
        encoder.PushConstants(bytes, word * 4);
    }

    private static void Push(ICommandEncoder encoder, int word, Vector4 value) => encoder.PushConstants(MemoryMarshal.AsBytes(new ReadOnlySpan<Vector4>(in value)), word * 4);

    /// <summary>One draw, a different heap texture per stripe: the full tier's runtime array with <c>nonuniformEXT</c>, or the portable tier's units.</summary>
    private static void Stripes(Run run)
    {
        var v1 = run.V1;
        var device = run.Device;
        var stripes = device.Caps2.HeapTextures >= 16 ? 16 : ShaderInterface2.PortableTextures;
        var shader = device.CreateShader2(new ShaderDesc2(StripesVertex, StripesFragment, "bindless self-test stripes",
            "#define STRIPES " + stripes.ToString(CultureInfo.InvariantCulture) + "\n"));
        run.Check(shader.Ok, "stripes: the v2 program compiles" + (shader.Ok ? "" : ": " + shader.Log));
        if (!shader.Ok) return;
        var pipeline = device.GetPipeline2(new PipelineDesc(shader.Shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true,
            ColorMask.All, new TargetFormats(TextureFormat.Rgba8)));
        var textures = new GpuTexture[stripes];
        for (var i = 0; i < stripes; i++) textures[i] = Solid(v1, StripeColor(i), "bindless self-test stripe " + i.ToString(CultureInfo.InvariantCulture));
        var sampler = v1.GetSampler(new SamplerDesc(Filter.Nearest, Filter.Nearest, MipFilter.None, WrapMode.Clamp, WrapMode.Clamp));
        var indices = new HashSet<uint>();
        foreach (var t in textures) indices.Add(device.HeapIndexOf(t).Value);
        run.Check(indices.Count == stripes, $"stripes: {stripes} textures have {indices.Count} distinct heap indices");
        var result = v1.CreateTexture(Target("bindless self-test stripes"));
        var graph = new RenderGraph();
        var output = graph.Import(result, v1.Describe(result), "stripes");
        graph.AddRenderPass("v2 heap stripes", (ctx, _) =>
        {
            var e = ctx.Encoder;
            Span<HeapUse> uses = stackalloc HeapUse[stripes];
            for (var i = 0; i < stripes; i++)
            {
                uses[i] = HeapUse.Sampled(textures[i], sampler);
                Push(e, i, device.HeapIndexOf(textures[i]).Value);
            }
            Push(e, 16, device.HeapIndexOf(sampler).Value);
            Push(e, 20, new Vector4(1, 0, 1, 1));
            e.UseHeap(uses);
            e.BindPipeline(pipeline);
            e.BindVertexBuffers(0, [new BufferSlice(run.FullScreen, 0, 24)]);
            e.Draw(3);
        }).Color(output, LoadOp.Clear, StoreOp.Store, default);
        var image = run.Frame(graph, result, "stripes");
        if (image != null)
        {
            var wrong = new List<string>();
            for (var i = 0; i < stripes; i++)
            {
                var x = (int)((i + 0.5f) * Size / stripes);
                var want = StripeColor(i);
                var top = run.Pixel(image, x, 4);
                var bottom = run.Pixel(image, x, Size - 5);
                if (top != want) wrong.Add($"stripe {i} top {top}, expected {want}");
                if (bottom != want with { G = 0 }) wrong.Add($"stripe {i} bottom {bottom}, expected {want with { G = 0 }}");
            }
            run.Check(wrong.Count == 0, $"stripes: one draw read {stripes} heap textures by non-uniform index from push constants; the bottom half (Y-down) tinted"
                + (wrong.Count == 0 ? "" : ": " + string.Join("; ", wrong.Take(4))));
        }
        graph.ReleasePool(v1);
        v1.Destroy(result);
        foreach (var t in textures) v1.Destroy(t);
        v1.Destroy(shader.Shader);
    }

    /// <summary>Three full-screen quads at view distances 10, 5 and 20 through the frame constants' projection: the nearest wins under the tier's depth convention.</summary>
    private static void Depth(Run run)
    {
        var v1 = run.V1;
        var device = run.Device;
        var conventions = device.Conventions2;
        var shader = device.CreateShader2(new ShaderDesc2(DepthVertex, DepthFragment, "bindless self-test depth"));
        run.Check(shader.Ok, "depth: the v2 program compiles" + (shader.Ok ? "" : ": " + shader.Log));
        if (!shader.Ok) return;
        var pipeline = device.GetPipeline2(new PipelineDesc(shader.Shader, Positions, Primitive.Triangles, BlendState.None,
            new DepthState(true, true, conventions.DepthCompare(CompareOp.Less)), CullMode.None, true, ColorMask.All,
            new TargetFormats(TextureFormat.Rgba8, Depth: TextureFormat.Depth24)));
        var result = v1.CreateTexture(Target("bindless self-test depth"));
        var graph = new RenderGraph();
        var output = graph.Import(result, v1.Describe(result), "depth result");
        var depth = graph.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Depth24, TextureUsage.RenderTarget, Name: "depth"));
        var projection = conventions.Perspective(MathF.PI / 2, 1, 0.1f, 100f);
        var frame = new FrameConstants
        {
            View = Matrix4x4.Identity, Projection = projection, ViewProjection = projection,
            Viewport = new Vector4(Size, Size, 1f / Size, 1f / Size), Depth = new Vector4(0.1f, 100f, conventions.ReverseZ ? 1 : 0, 0),
        };
        Matrix4x4.Invert(projection, out frame.InverseViewProjection);
        graph.AddClear("clear depth", depth, conventions.FarDepth);
        graph.AddRenderPass("v2 depth", (ctx, _) =>
        {
            var e = ctx.Encoder;
            e.SetFrameConstants(frame);
            e.BindPipeline(pipeline);
            e.BindVertexBuffers(0, [new BufferSlice(run.FullScreen, 0, 24)]);
            foreach (var (distance, color) in (ReadOnlySpan<(float, Vector4)>)[(10f, new(1, 0, 0, 1)), (5f, new(0, 0, 1, 1)), (20f, new(0, 1, 0, 1))])
            {
                Push(e, 0, BitConverter.SingleToUInt32Bits(distance));
                Push(e, 4, color);
                e.Draw(3);
            }
        }).Color(output, LoadOp.Clear, StoreOp.Store, default).Depth(depth, LoadOp.Load, StoreOp.DontCare);
        var image = run.Frame(graph, result, "depth");
        if (image != null)
        {
            var got = run.Pixel(image, 32, 32);
            run.Check(got == new Color(0, 0, 255, 255),
                $"depth: {(conventions.ReverseZ ? "reverse-Z, infinite far plane" : "standard depth")}, cleared to {conventions.FarDepth}, a {conventions.DepthCompare(CompareOp.Less)} test: "
                + $"the nearest quad (5) wins over 10 and 20 drawn around it ({got})");
        }
        graph.ReleasePool(v1);
        v1.Destroy(result);
        v1.Destroy(shader.Shader);
    }

    /// <summary>A kernel reads an 8×8 texture and writes a buffer, both by heap index.</summary>
    private static void Kernel(Run run)
    {
        var v1 = run.V1;
        var device = run.Device;
        if (!device.Caps2.Has(GpuFeatures2.Compute | GpuFeatures2.StorageBuffers))
        {
            run.Skip("kernel: compute through the heap needs compute and storage buffers");
            return;
        }
        var shader = device.CreateComputeShader2(new ComputeShaderDesc2(KernelSource, "bindless self-test kernel", "#define YETI_HEAP_BUFFERS 1\n"));
        run.Check(shader.Ok, "kernel: the v2 compute shader compiles" + (shader.Ok ? "" : ": " + shader.Log));
        if (!shader.Ok) return;
        var pipeline = device.GetComputePipeline2(new ComputePipelineDesc(shader.Shader));
        var texture = v1.CreateTexture(new TextureDesc(8, 8, TextureFormat.Rgba8, Name: "bindless self-test texels"));
        var pixels = new byte[8 * 8 * 4];
        for (var p = 0; p < 64; p++) (pixels[p * 4], pixels[p * 4 + 1], pixels[p * 4 + 2], pixels[p * 4 + 3]) = ((byte)(p % 8 * 32), (byte)(p / 8 * 32), 7, 255);
        v1.UploadTexture(texture, new TextureRegion(0, 0, 8, 8), pixels);
        var buffer = v1.CreateBuffer(new BufferDesc(64 * 4, BufferUsage.Storage, Name: "bindless self-test kernel output"));
        var graph = new RenderGraph();
        var values = graph.Import(buffer, new BufferDesc(64 * 4, BufferUsage.Storage), "kernel output");
        graph.AddComputePass("v2 heap kernel", (ctx, _) =>
        {
            var e = ctx.Encoder;
            e.UseHeap([HeapUse.Sampled(texture), HeapUse.ReadWrite(buffer)]);
            Push(e, 0, device.HeapIndexOf(texture).Value);
            Push(e, 1, device.HeapIndexOf(buffer).Value);
            e.BindComputePipeline(pipeline);
            e.Dispatch(1);
        }).Write(values, 0);
        run.Frame(graph, default, "kernel");
        var read = MemoryMarshal.Cast<byte, uint>(v1.ReadBufferForTests(buffer, 0, 64 * 4));
        var right = true;
        for (var i = 0; i < 64; i++) right &= read[i] == (uint)(i % 8 * 32 | i / 8 * 32 << 8 | 7 << 16 | 255 << 24);
        run.Check(right, $"kernel: a compute shader read a texture and wrote a buffer by heap index (word 9 = 0x{read[9]:X8}, expected 0x{1 * 32 | 1 * 32 << 8 | 7 << 16 | 255 << 24:X8})");
        v1.Destroy(buffer);
        v1.Destroy(texture);
        v1.Destroy(shader.Shader);
    }

    /// <summary>A kernel reads a buffer through its device address (from push constants) and writes another by heap index.</summary>
    private static void Address(Run run)
    {
        var v1 = run.V1;
        var device = run.Device;
        if (!device.Caps2.Has(GpuFeatures2.DeviceAddress))
        {
            run.Skip("device address: buffer addresses are the full tier's");
            return;
        }
        var shader = device.CreateComputeShader2(new ComputeShaderDesc2(AddressSource, "bindless self-test address"));
        run.Check(shader.Ok, "device address: the v2 compute shader compiles" + (shader.Ok ? "" : ": " + shader.Log));
        if (!shader.Ok) return;
        var pipeline = device.GetComputePipeline2(new ComputePipelineDesc(shader.Shader));
        var data = new uint[64];
        for (var i = 0; i < 64; i++) data[i] = (uint)i + 1;
        var source = v1.CreateBuffer(new BufferDesc(64 * 4, BufferUsage.Storage, Name: "bindless self-test address source"), MemoryMarshal.AsBytes(data.AsSpan()));
        var destination = v1.CreateBuffer(new BufferDesc(64 * 4, BufferUsage.Storage, Name: "bindless self-test address output"));
        var address = device.DeviceAddressOf(source);
        run.Check(address != 0, $"device address: a storage buffer has a GPU address (0x{address:X})");
        var graph = new RenderGraph();
        var values = graph.Import(destination, new BufferDesc(64 * 4, BufferUsage.Storage), "address output");
        graph.AddComputePass("v2 device address", (ctx, _) =>
        {
            var e = ctx.Encoder;
            e.UseHeap([HeapUse.ReadWrite(destination)]);
            Push(e, 0, (uint)address);
            Push(e, 1, (uint)(address >> 32));
            Push(e, 2, device.HeapIndexOf(destination).Value);
            e.BindComputePipeline(pipeline);
            e.Dispatch(1);
        }).Write(values, 0);
        run.Frame(graph, default, "device address");
        var read = MemoryMarshal.Cast<byte, uint>(v1.ReadBufferForTests(destination, 0, 64 * 4));
        var right = true;
        for (var i = 0; i < 64; i++) right &= read[i] == (uint)(i + 1) * 3;
        run.Check(right, $"device address: a kernel read a buffer through its address (word 9 = {read[9]}, expected 30)");
        v1.Destroy(source);
        v1.Destroy(destination);
        v1.Destroy(shader.Shader);
    }

    /// <summary>A destroyed texture's heap slot comes back only after the frames in flight have passed it.</summary>
    private static void Reuse(Run run)
    {
        var v1 = run.V1;
        var device = run.Device;
        var desc = new TextureDesc(1, 1, TextureFormat.Rgba8, Name: "bindless self-test reuse");
        var first = v1.CreateTexture(desc);
        var freed = device.HeapIndexOf(first);
        v1.Destroy(first);
        var second = v1.CreateTexture(desc);
        var meanwhile = device.HeapIndexOf(second);
        for (var f = 0; f <= device.Caps2.FramesInFlight; f++)
        {
            var cmd = v1.BeginFrame(run.Width, run.Height);
            if (cmd != null) v1.EndFrame(cmd);
        }
        var third = v1.CreateTexture(desc);
        var after = device.HeapIndexOf(third);
        run.Check(meanwhile != freed && after == freed,
            $"heap reuse: slot {freed.Value} freed; not reused while frames may read it (got {meanwhile.Value}), reused once the timeline passed it (got {after.Value})");
        v1.Destroy(second);
        v1.Destroy(third);
    }
}

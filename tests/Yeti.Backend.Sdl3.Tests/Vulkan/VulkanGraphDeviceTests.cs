using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend.Vulkan;
using Yeti.Testing;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23 A4 (D-077): contract v2 and the render graph on the native device (the full tier), on a real GPU without a
/// window: the whole graph self-test (transients, clear folding, aliasing, derived barriers, islands, depth conventions,
/// dependent dispatches, timestamps, with v2 programs since M23b B5c part 2); a read-only depth attachment sampled in the
/// same pass through the heap; and a steady graph frame that allocates nothing. (v2 passes' Y-down rows and winding are
/// <see cref="VulkanBindlessDeviceTests"/>'; the v1 programs drawn in v2 passes these tests once covered are gone.) With the validation layers installed (Debug), synchronization validation
/// is on and any validation error fails. Skipped where no GPU meets the native baseline. In the SDL3 device collection.
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class VulkanGraphDeviceTests
{
    private static readonly VertexLayout Positions = new(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));

    // v2 programs (shader interface v2): words 0..3 the colour, word 4 the clip depth; word 8 a texture's heap index.
    private const string FlatVertex = """
        in vec2 vertexPosition;
        void main() { gl_Position = vec4(vertexPosition, yetiPushF32(4), 1.0); }
        """;

    private const string FlatFragment = """
        out vec4 finalColor;
        void main() { finalColor = yetiPushVec4(0); }
        """;

    private const string DepthFragment = """
        out vec4 finalColor;
        void main() { finalColor = vec4(yetiTexelFetch(yetiPushU32(8), ivec2(32, 32), 0).r, 0.0, 0.0, 1.0); }
        """;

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

    private static GpuShader Program(VulkanGpuDevice device, string fragment)
    {
        var shader = device.CreateShader2(new ShaderDesc2(FlatVertex, fragment, "graph test"));
        Assert.True(shader.Ok, shader.Log);
        return shader.Shader;
    }

    private static TextureDesc Target(string name) => new(64, 64, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: name);

    [Fact]
    public void The_render_graph_self_test_passes_at_the_full_tier()
    {
        using var device = Make();
        Assert.Equal(GpuTier.Full, device.Caps2.Tier);
        Assert.Equal(GpuConventions2.Full, device.Conventions2);
        Assert.Same(device, GpuDevice2.For(device));

        var result = GraphSelfTest.Execute(device, 64, 64);

        Assert.True(result.Passed, result.Report);
        if (device.Caps2.Has(GpuFeatures2.Timestamps)) Assert.DoesNotContain("skipped", result.Report, StringComparison.Ordinal);
        AssertNoValidationErrors(device);
    }

    [Fact]
    public void A_read_only_depth_attachment_can_be_sampled_in_the_same_pass()
    {
        using var device = Make();
        var shader = Program(device, DepthFragment);
        var pipeline = device.GetPipeline2(new PipelineDesc(shader, Positions, Primitive.Triangles, BlendState.None, new DepthState(true, false, CompareOp.Always),
            CullMode.None, true, ColorMask.All, new TargetFormats(TextureFormat.Rgba8, Depth: TextureFormat.Depth24)));
        var full = device.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex, Name: "full"),
            MemoryMarshal.AsBytes((ReadOnlySpan<Vector2>)[new(-1, -1), new(3, -1), new(-1, 3)]));
        var result = device.CreateTexture(Target("depth read"));
        var g = new RenderGraph();
        var depth = g.CreateTexture(new TextureDesc(64, 64, TextureFormat.Depth24, TextureUsage.None, Name: "depth"));
        var output = g.Import(result, device.Describe(result));
        g.AddClear("depth", depth, 0.25f);
        g.AddRenderPass("prepass", null).Depth(depth);
        var read = g.AddRenderPass("decals", (ctx, _) =>
        {
            var e = ctx.Encoder;
            e.BindPipeline(pipeline);
            e.BindVertexBuffers(0, [new BufferSlice(full, 0, 24)]);
            var texture = ctx.Texture(depth);
            e.UseHeap([HeapUse.Sampled(texture)]);
            Span<uint> words = [0, 0, 0, 0, 0, 0, 0, 0, device.HeapIndexOf(texture).Value];
            e.PushConstants(MemoryMarshal.AsBytes(words));
            e.Draw(3);
        }).Color(output, LoadOp.Clear).DepthReadOnly(depth).Read(depth).Index;
        Assert.True(g.Compile(device.Caps2), string.Join("; ", g.Errors));
        Assert.Contains(g.BarriersBefore(read).ToArray(), b => b.To == GraphLayout.DepthReadOnly);
        ImageData? image = null;
        var cmd = device.BeginFrame(64, 64)!;
        g.Execute(device);
        cmd.Readback(result, i => image = i);
        device.EndFrame(cmd);

        Assert.NotNull(image);
        Assert.InRange(image.GetRgba8(32, 32).R, 63, 65); // 0.25 of 255
        Assert.Empty(g.Errors);
        AssertNoValidationErrors(device);
    }

    private sealed class SteadyState
    {
        public GpuPipeline Pipeline;
        public GpuComputePipeline Kernel;
        public uint ValuesIndex;
        public GpuBuffer ValuesBuffer;
        public GraphTexture Scene, Output;
        public GraphBuffer Values;
    }

    // A v2 kernel: values[i] += 1 (word 0: the buffer's heap index).
    private const string CountKernel = """
        layout(local_size_x = 16) in;
        void main() { uint i = gl_GlobalInvocationID.x; uint b = yetiPushU32(0); yetiStore(b, i, yetiLoad(b, i) + 1u); }
        """;

    private static readonly Action<GraphContext, object?> SteadyDispatch = static (ctx, state) =>
    {
        var s = (SteadyState)state!;
        var e = ctx.Encoder;
        e.UseHeap([HeapUse.ReadWrite(s.ValuesBuffer)]);
        Span<uint> push = [s.ValuesIndex];
        e.PushConstants(MemoryMarshal.AsBytes(push));
        e.BindComputePipeline(s.Kernel);
        e.Dispatch(4);
    };

    private static readonly Action<GraphContext, object?> SteadyDraw = static (ctx, state) =>
    {
        var s = (SteadyState)state!;
        var e = ctx.Encoder;
        var slice = e.Transient(24, BufferUsage.Vertex, out var data);
        var v = MemoryMarshal.Cast<byte, Vector2>(data);
        (v[0], v[1], v[2]) = (new Vector2(-1, -1), new Vector2(1, -1), new Vector2(-1, 1));
        e.BindPipeline(s.Pipeline);
        e.BindVertexBuffers(0, [slice]);
        Span<float> push = [0f, 1f, 0f, 1f, 0f];
        e.PushConstants(MemoryMarshal.AsBytes(push));
        e.Draw(3);
    };

    private static readonly Action<GraphContext, object?> SteadyCopy = static (ctx, state) =>
    {
        var s = (SteadyState)state!;
        ctx.Encoder.CopyTexture(new TextureCopy(ctx.Texture(s.Scene), ctx.Texture(s.Output), new RectI(0, 0, 64, 64)));
    };

    [Fact]
    public void A_steady_graph_frame_of_draws_copies_and_dispatches_allocates_nothing()
    {
        using var device = Make();
        var shader = Program(device, FlatFragment);
        var kernel = device.CreateComputeShader2(new ComputeShaderDesc2(CountKernel, "steady count", "#define YETI_HEAP_BUFFERS 1\n"));
        Assert.True(kernel.Ok, kernel.Log);
        var values = device.CreateBuffer(new BufferDesc(64 * 4, BufferUsage.Storage, Name: "steady values"), new byte[64 * 4]);
        var state = new SteadyState
        {
            Kernel = device.GetComputePipeline2(new ComputePipelineDesc(kernel.Shader)), ValuesBuffer = values, ValuesIndex = device.HeapIndexOf(values).Value,
            Pipeline = device.GetPipeline2(new PipelineDesc(shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true, ColorMask.All,
                new TargetFormats(TextureFormat.Rgba8))),
        };
        var result = device.CreateTexture(Target("steady"));
        var resultDesc = device.Describe(result);
        var g = new RenderGraph();
        void Frame()
        {
            g.Reset();
            state.Scene = g.CreateTexture(Target("scene"));
            state.Output = g.Import(result, resultDesc, "steady");
            state.Values = g.Import(values, new BufferDesc(64 * 4, BufferUsage.Storage), "steady values");
            g.AddComputePass("count", SteadyDispatch, state).Write(state.Values, 0);
            g.AddClear("clear", state.Scene, default(Color));
            g.AddRenderPass("draw", SteadyDraw, state).Color(state.Scene);
            g.AddCopyPass("copy", SteadyCopy, state).CopyFrom(state.Scene).CopyTo(state.Output);
            g.Compile(device.Caps2);
            var cmd = device.BeginFrame(64, 64)!;
            g.Execute(device);
            device.EndFrame(cmd);
        }
        Action run = () =>
        {
            for (var i = 0; i < 6; i++) Frame();
        };
        run(); // warm up: the pool, pipelines, ring chunks
        run();
        Allocations.AssertNone(run);
        Assert.Empty(g.Errors);
        // The kernel ran in every frame, ordered (18 frames: 1 + 1 + ... on every element).
        Assert.Equal(18u, MemoryMarshal.Read<uint>(device.ReadBufferForTests(values, 0, 4)));
        AssertNoValidationErrors(device);
    }
}

using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend.Vulkan;
using Yeti.Testing;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23 A4 (D-077): contract v2 and the render graph on the native device (the full tier), on a real GPU without a
/// window: the whole graph self-test (transients, clear folding, aliasing, derived barriers, islands, depth conventions,
/// dependent dispatches, timestamps); v2 passes Y-down (top row first) with v1 programs upright and their culling
/// right; a read-only depth attachment sampled in the same pass (the depth-read-only layout in the descriptor); and a
/// steady graph frame that allocates nothing. With the validation layers installed (Debug), synchronization validation
/// is on and any validation error fails. Skipped where no GPU meets the native baseline. In the SDL3 device collection.
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class VulkanGraphDeviceTests
{
    private static readonly VertexLayout Positions = new(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));

    private const string FlatVertex = """
        #version 330
        in vec2 vertexPosition;
        void main() { gl_Position = vec4(vertexPosition, 0.0, 1.0); }
        """;

    private const string FlatFragment = """
        #version 330
        uniform vec4 color;
        out vec4 finalColor;
        void main() { finalColor = color; }
        """;

    private const string DepthFragment = """
        #version 330
        uniform sampler2D texture0;
        out vec4 finalColor;
        void main() { finalColor = vec4(texture(texture0, vec2(0.5)).r, 0.0, 0.0, 1.0); }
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

    private static (GpuShader Shader, ShaderReflection Reflection) Program(IGpuDevice device, string fragment)
    {
        var shader = device.CreateShader(new ShaderDesc(ShaderPreprocessor.Prepare(FlatVertex, ShaderStage.Vertex, "", _ => null, device.Conventions),
            ShaderPreprocessor.Prepare(fragment, ShaderStage.Fragment, "", _ => null, device.Conventions), "graph test"));
        Assert.True(shader.Ok, shader.Log);
        return (shader.Shader, shader.Reflection!);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_v2_pass_is_y_down_and_draws_v1_programs_upright_with_their_front_faces(bool cullBack)
    {
        var cull = cullBack ? CullMode.Back : CullMode.None;
        using var device = Make();
        var (shader, reflection) = Program(device, FlatFragment);
        var pipeline = device.GetPipeline(new PipelineDesc(shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, cull, true, ColorMask.All,
            new TargetFormats(TextureFormat.Rgba8)));
        var result = device.CreateTexture(Target("y-down"));
        var g = new RenderGraph();
        var output = g.Import(result, device.Describe(result));
        g.AddRenderPass("upper left", (ctx, _) =>
        {
            var e = ctx.Encoder;
            var slice = e.Transient(24, BufferUsage.Vertex, out var data);
            var v = MemoryMarshal.Cast<byte, Vector2>(data);
            (v[0], v[1], v[2]) = (new Vector2(-1, 1), new Vector2(-1, 0), new Vector2(0, 1)); // counter-clockwise in GL: a front face
            e.BindPipeline(pipeline);
            e.BindVertexBuffers(0, [slice]);
            Span<byte> block = stackalloc byte[reflection.BlockSize];
            var uniforms = new UniformWriter(shader, reflection, block);
            uniforms.Set(reflection.Find("color"), new Color(255, 0, 0, 255));
            e.PushUniforms(uniforms.Done());
            e.Draw(3);
        }).Color(output, LoadOp.Clear, StoreOp.Store, new Color(0, 0, 255, 255));
        Assert.True(g.Compile(device.Caps2));
        ImageData? image = null;
        var cmd = device.BeginFrame(64, 64)!;
        g.Execute(device);
        cmd.Readback(result, i => image = i);
        device.EndFrame(cmd);

        Assert.NotNull(image);
        Assert.Equal(new Color(255, 0, 0, 255), image.GetRgba8(2, 2)); // memory row 2 is near the image's top
        Assert.Equal(new Color(0, 0, 255, 255), image.GetRgba8(2, 61));
        Assert.Equal(new Color(0, 0, 255, 255), image.GetRgba8(61, 2));
        AssertNoValidationErrors(device);
    }

    [Fact]
    public void A_read_only_depth_attachment_can_be_sampled_in_the_same_pass()
    {
        using var device = Make();
        var (shader, _) = Program(device, DepthFragment);
        var pipeline = device.GetPipeline(new PipelineDesc(shader, Positions, Primitive.Triangles, BlendState.None, new DepthState(true, false, CompareOp.Always),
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
            e.BindTextures([new TextureBinding(0, ctx.Texture(depth))]);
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
        public GpuShader Shader;
        public ShaderReflection Reflection = null!;
        public GpuPipeline Pipeline;
        public GraphTexture Scene, Output;
        public byte[] Block = [];
    }

    private static readonly Action<GraphContext, object?> SteadyDraw = static (ctx, state) =>
    {
        var s = (SteadyState)state!;
        var e = ctx.Encoder;
        var slice = e.Transient(24, BufferUsage.Vertex, out var data);
        var v = MemoryMarshal.Cast<byte, Vector2>(data);
        (v[0], v[1], v[2]) = (new Vector2(-1, -1), new Vector2(1, -1), new Vector2(-1, 1));
        e.BindPipeline(s.Pipeline);
        e.BindVertexBuffers(0, [slice]);
        var uniforms = new UniformWriter(s.Shader, s.Reflection, s.Block);
        uniforms.Set(s.Reflection.Find("color"), new Color(0, 255, 0, 255));
        e.PushUniforms(uniforms.Done());
        e.Draw(3);
    };

    private static readonly Action<GraphContext, object?> SteadyCopy = static (ctx, state) =>
    {
        var s = (SteadyState)state!;
        ctx.Encoder.CopyTexture(new TextureCopy(ctx.Texture(s.Scene), ctx.Texture(s.Output), new RectI(0, 0, 64, 64)));
    };

    [Fact]
    public void A_steady_graph_frame_allocates_nothing()
    {
        using var device = Make();
        var (shader, reflection) = Program(device, FlatFragment);
        var state = new SteadyState
        {
            Shader = shader, Reflection = reflection, Block = new byte[reflection.BlockSize],
            Pipeline = device.GetPipeline(new PipelineDesc(shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true, ColorMask.All,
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
        run(); // warm up: the pool, pipelines, ring chunks, descriptor pools
        run();
        Allocations.AssertNone(run);
        Assert.Empty(g.Errors);
        AssertNoValidationErrors(device);
    }
}

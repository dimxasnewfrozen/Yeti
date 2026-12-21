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

    private const string DepthVertex = """
        #version 330
        in vec2 vertexPosition;
        uniform float depth;
        void main() { gl_Position = vec4(vertexPosition, depth, 1.0); }
        """;

    private const string V2Vertex = """
        in vec2 vertexPosition;
        void main() { gl_Position = vec4(vertexPosition, yetiPushF32(4), 1.0); }
        """;

    private const string V2Fragment = """
        out vec4 finalColor;
        void main() { finalColor = yetiPushVec4(0); }
        """;

    /// <summary>
    /// M23 A6 (D-077 A5 answer 1): a v1 program drawn in a v2 graph pass gets reverse-Z (an inverted depth range plus a
    /// flipped compare in its upright variant), so v1 and v2 draws share one depth target: the target clears to the far
    /// plane (0), a v1 draw at GL depth 0 lands at 0.5, a farther v1 draw is rejected and a nearer one passes with the
    /// standard <c>Less</c> the v1 code wrote, and a v2 draw at reverse-Z 0.4 (farther than 0.5) is rejected by the v2
    /// pipeline's <c>Greater</c>, while one at 0.6 passes.
    /// </summary>
    [Fact]
    public void A_v1_program_in_a_v2_pass_gets_reverse_z_and_shares_depth_with_v2_programs()
    {
        using var device = Make();
        var v1 = device.CreateShader(new ShaderDesc(ShaderPreprocessor.Prepare(DepthVertex, ShaderStage.Vertex, "", _ => null, device.Conventions),
            ShaderPreprocessor.Prepare(FlatFragment, ShaderStage.Fragment, "", _ => null, device.Conventions), "reverse-z v1"));
        Assert.True(v1.Ok, v1.Log);
        var v2 = device.CreateShader2(new ShaderDesc2(V2Vertex, V2Fragment, "reverse-z v2"));
        Assert.True(v2.Ok, v2.Log);
        var targets = new TargetFormats(TextureFormat.Rgba8, Depth: TextureFormat.Depth32F);
        var v1Pipeline = device.GetPipeline(new PipelineDesc(v1.Shader, Positions, Primitive.Triangles, BlendState.None, new DepthState(true, true, CompareOp.Less),
            CullMode.None, true, ColorMask.All, targets));
        var v2Pipeline = device.GetPipeline2(new PipelineDesc(v2.Shader, Positions, Primitive.Triangles, BlendState.None,
            new DepthState(true, true, device.Conventions2.DepthCompare(CompareOp.Less)), CullMode.None, true, ColorMask.All, targets));
        var reflection = v1.Reflection!;
        var result = device.CreateTexture(Target("reverse-z"));
        var g = new RenderGraph();
        var output = g.Import(result, device.Describe(result));
        var depth = g.CreateTexture(new TextureDesc(64, 64, TextureFormat.Depth32F, TextureUsage.None, Name: "shared depth"));
        g.AddRenderPass("mixed", (ctx, _) =>
        {
            var e = ctx.Encoder;
            void Quad(float x0, float x1)
            {
                var slice = e.Transient(48, BufferUsage.Vertex, out var data);
                var v = MemoryMarshal.Cast<byte, Vector2>(data);
                (v[0], v[1], v[2], v[3], v[4], v[5]) = (new(x0, -1), new(x1, -1), new(x0, 1), new(x1, -1), new(x1, 1), new(x0, 1));
                e.BindVertexBuffers(0, [slice]);
                e.Draw(6);
            }
            void V1(float x0, float x1, float glDepth, Color color)
            {
                e.BindPipeline(v1Pipeline);
                Span<byte> block = stackalloc byte[reflection.BlockSize];
                var uniforms = new UniformWriter(v1.Shader, reflection, block);
                uniforms.Set(reflection.Find("depth"), glDepth);
                uniforms.Set(reflection.Find("color"), color);
                e.PushUniforms(uniforms.Done());
                Quad(x0, x1);
            }
            void V2(float x0, float x1, float reverseDepth, Vector4 color)
            {
                e.BindPipeline(v2Pipeline);
                Span<float> push = [color.X, color.Y, color.Z, color.W, reverseDepth];
                e.PushConstants(MemoryMarshal.AsBytes(push));
                Quad(x0, x1);
            }
            V1(-1, 1, 0f, new Color(255, 0, 0, 255)); // everywhere: GL depth 0 is 0.5 in 0..1, reverse-Z 0.5
            V1(-1, -0.5f, 0.5f, new Color(0, 255, 0, 255)); // farther (0.75 standard, 0.25 reversed): rejected
            V1(-0.5f, 0, -0.5f, new Color(0, 0, 255, 255)); // nearer (0.25 standard, 0.75 reversed): passes
            V2(0, 0.5f, 0.4f, new Vector4(1, 1, 0, 1)); // a v2 draw farther than the v1 one: rejected
            V2(0.5f, 1, 0.6f, new Vector4(1, 0, 1, 1)); // and nearer: passes
        }).Color(output, LoadOp.Clear, StoreOp.Store, new Color(0, 0, 0, 255)).Depth(depth, LoadOp.Clear, StoreOp.DontCare, device.Conventions2.FarDepth);
        Assert.True(g.Compile(device.Caps2), string.Join("; ", g.Errors));
        ImageData? image = null;
        var cmd = device.BeginFrame(64, 64)!;
        g.Execute(device);
        cmd.Readback(result, i => image = i);
        device.EndFrame(cmd);

        Assert.NotNull(image);
        Assert.Equal(new Color(255, 0, 0, 255), image.GetRgba8(4, 32));
        Assert.Equal(new Color(0, 0, 255, 255), image.GetRgba8(20, 32));
        Assert.Equal(new Color(255, 0, 0, 255), image.GetRgba8(36, 32));
        Assert.Equal(new Color(255, 0, 255, 255), image.GetRgba8(60, 32));
        Assert.Empty(g.Errors);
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

using System.Numerics;
using Yeti.Backend;
using static Yeti.Client.Tests.Graph.GraphTestKit;

namespace Yeti.Client.Tests.Graph;

/// <summary>
/// M23 A4 (D-077; docs/design/native-vulkan.md D3): the generic portable adapter on the <see cref="RecordingDevice"/>:
/// v2 graphs become v1 command streams that pass <see cref="RecordingDevice.Validate"/> (the SDL3 rules), with folded
/// clears as load operations, v2 rectangles flipped into GL window coordinates, dependent dispatches split into one v1
/// compute pass each with their bindings replayed, islands on the v1 list, timestamps where the v1 device has them, and
/// bindings checked against the declarations.
/// </summary>
public class PortableAdapterTests
{
    private const string Vertex = """
        #version 330
        in vec2 vertexPosition;
        void main() { gl_Position = vec4(vertexPosition, 0.0, 1.0); }
        """;

    private const string Fragment = """
        #version 330
        uniform sampler2D texture0;
        uniform vec4 tint;
        out vec4 finalColor;
        void main() { finalColor = tint * texture(texture0, vec2(0.5)); }
        """;

    private const string Compute = """
        #version 450
        layout(local_size_x = 64) in;
        layout(std430, binding = 0) buffer Values { uint values[]; };
        layout(std430, binding = 1) readonly buffer Input { uint inputs[]; };
        uniform int add;
        void main() { values[gl_GlobalInvocationID.x] += inputs[0] + uint(add); }
        """;

    private static readonly VertexLayout Positions = new(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));

    private static (RecordingDevice V1, PortableGpuDevice V2) Make(GpuCaps? caps = null)
    {
        var v1 = new RecordingDevice { Caps = caps ?? Sdl3Caps };
        return (v1, new PortableGpuDevice(v1));
    }

    private static (GpuShader Shader, GpuPipeline Pipeline) Program(IGpuDevice device)
    {
        var shader = device.CreateShader(new ShaderDesc(ShaderPreprocessor.Prepare(Vertex, ShaderStage.Vertex, "", _ => null, device.Conventions),
            ShaderPreprocessor.Prepare(Fragment, ShaderStage.Fragment, "", _ => null, device.Conventions), "adapter test"));
        Assert.True(shader.Ok, shader.Log);
        var pipeline = device.GetPipeline(new PipelineDesc(shader.Shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true,
            ColorMask.All, new TargetFormats(TextureFormat.Rgba8)));
        return (shader.Shader, pipeline);
    }

    private sealed record DrawState(GpuShader Shader, GpuPipeline Pipeline, GraphTexture Source, GpuTexture Fallback);

    private static void Draw(GraphContext ctx, object? state)
    {
        var s = (DrawState)state!;
        var e = ctx.Encoder;
        var slice = e.Transient(24, BufferUsage.Vertex, out var data);
        System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Vector2>(data)[0] = new Vector2(-1, -1);
        e.BindPipeline(s.Pipeline);
        e.BindVertexBuffers(0, [slice]);
        e.BindTextures([new TextureBinding(0, s.Source.IsValid ? ctx.Texture(s.Source) : s.Fallback)]);
        e.Draw(3);
    }

    [Fact]
    public void A_graph_becomes_a_v1_stream_that_passes_the_sdl3_rules()
    {
        var (v1, v2) = Make();
        var (shader, pipeline) = Program(v1);
        var result = v1.CreateTexture(Target("result"));
        var g = new RenderGraph();
        var scene = g.CreateTexture(Target("scene"));
        var output = g.Import(result, v1.Describe(result), "result");
        g.AddClear("clear", scene, new Color(9, 8, 7, 255));
        g.AddRenderPass("draw", Draw, new DrawState(shader, pipeline, default, v1.White)).Color(scene);
        g.AddRenderPass("post", Draw, new DrawState(shader, pipeline, scene, v1.White)).Color(output, LoadOp.DontCare).Read(scene);
        g.AddCopyPass("keep", (ctx, _) => { }).CopyFrom(scene);
        Assert.True(g.Compile(v2.Caps2), string.Join("; ", g.Errors));

        var cmd = v1.BeginFrame(64, 64)!;
        g.Execute(v2);
        v1.EndFrame(cmd);

        Assert.Empty(v1.Validate());
        Assert.Empty(g.Errors);
        var passes = v1.Commands.Where(c => c.Kind == RecordedKind.BeginPass).ToList();
        Assert.Equal(2, passes.Count);
        Assert.Equal(LoadOp.Clear, passes[0].Pass.Color0.Load); // the clear-only pass folded into the draw
        Assert.Equal(new Color(9, 8, 7, 255), passes[0].Pass.Color0.ClearColor);
        Assert.Equal(LoadOp.DontCare, passes[1].Pass.Color0.Load);
        Assert.Equal(result, passes[1].Pass.Color0.Texture);
        Assert.DoesNotContain(v1.Commands, c => c.Kind == RecordedKind.Timestamp); // SDL3-like: no timestamps
    }

    [Fact]
    public void V2_rectangles_are_flipped_into_gl_window_coordinates()
    {
        var (v1, v2) = Make();
        var result = v1.CreateTexture(Target("result"));
        var g = new RenderGraph();
        var output = g.Import(result, v1.Describe(result), "result");
        g.AddRenderPass("rects", (ctx, _) =>
        {
            ctx.Encoder.SetViewport(new RectI(0, 0, 16, 8));
            ctx.Encoder.SetScissor(new RectI(4, 10, 8, 4));
            ctx.Encoder.ClearRect(new RectI(0, 60, 64, 4), new Color(1, 1, 1, 255), null);
            ctx.Encoder.SetScissor(null);
        }).Color(output, LoadOp.Clear);
        Assert.True(g.Compile(v2.Caps2));
        var cmd = v1.BeginFrame(64, 64)!;
        g.Execute(v2);
        v1.EndFrame(cmd);

        Assert.Equal(new RectI(0, 56, 16, 8), v1.Commands.Single(c => c.Kind == RecordedKind.Viewport).Rect); // the top 8 rows
        Assert.Equal(new RectI(4, 50, 8, 4), v1.Commands.First(c => c.Kind == RecordedKind.Scissor).Rect);
        Assert.Equal(new RectI(0, 0, 64, 4), v1.Commands.Single(c => c.Kind == RecordedKind.ClearRect).Rect); // the bottom 4 rows
        Assert.Equal(0, v1.Commands.Last(c => c.Kind == RecordedKind.Scissor).Size); // none
        Assert.Empty(v1.Validate());
    }

    private sealed record ComputeState(GpuComputePipeline Pipeline, GpuShader Shader, GraphBuffer Input);

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public void Dependent_dispatches_each_get_a_v1_compute_pass_with_their_bindings_replayed(bool independent, int expected)
    {
        var (v1, v2) = Make();
        var shader = v1.CreateComputeShader(new ComputeShaderDesc(ShaderPreprocessor.PrepareCompute(Compute, "", _ => null, v1.Conventions), "adapter compute"));
        Assert.True(shader.Ok, shader.Log);
        var pipeline = v1.GetComputePipeline(new ComputePipelineDesc(shader.Shader));
        var values = v1.CreateBuffer(new BufferDesc(256, BufferUsage.Storage, Name: "values"));
        var input = v1.CreateBuffer(new BufferDesc(16, BufferUsage.Storage, Name: "input"));
        var g = new RenderGraph();
        var v = g.Import(values, new BufferDesc(256, BufferUsage.Storage), "values");
        var i = g.Import(input, new BufferDesc(16, BufferUsage.Storage), "input");
        var pass = g.AddComputePass("accumulate", (ctx, state) =>
        {
            var s = (ComputeState)state!;
            var e = ctx.Encoder;
            e.BindComputePipeline(s.Pipeline);
            e.BindStorage([StorageBinding.Of(1, ctx.Buffer(s.Input))]);
            var r = v1.Reflect(s.Shader);
            Span<byte> block = stackalloc byte[Math.Max(16, r.BlockSize)];
            var uniforms = new UniformWriter(s.Shader, r, block);
            uniforms.Set(r.Find("add"), 3);
            e.PushUniforms(uniforms.Done());
            e.Dispatch(1);
            e.Dispatch(1);
        }, new ComputeState(pipeline, shader.Shader, i)).Write(v, 0).Read(i, GraphUsage.StorageRead);
        if (independent) pass.IndependentDispatches();
        Assert.True(g.Compile(v2.Caps2), string.Join("; ", g.Errors));

        var cmd = v1.BeginFrame(64, 64)!;
        g.Execute(v2);
        v1.EndFrame(cmd);

        Assert.Empty(v1.Validate());
        Assert.Equal(expected, v1.Commands.Count(c => c.Kind == RecordedKind.BeginComputePass));
        Assert.Equal(expected, v1.Commands.Count(c => c.Kind == RecordedKind.BindComputePipeline));
        Assert.Equal(expected, v1.Commands.Count(c => c.Kind == RecordedKind.BindStorage));
        Assert.Equal(expected, v1.Commands.Count(c => c.Kind == RecordedKind.PushUniforms));
        Assert.Equal(expected - 1, v2.SplitComputePasses);
        // Each v1 pass declares the same write.
        Assert.All(v1.Commands.Where(c => c.Kind == RecordedKind.BeginComputePass), c => Assert.Equal(values, Assert.Single(c.Storage).Buffer));
    }

    [Fact]
    public void An_island_records_on_the_v1_command_list_itself()
    {
        var (v1, v2) = Make();
        var target = v1.CreateTexture(Target("island"));
        var g = new RenderGraph();
        var t = g.Import(target, v1.Describe(target), "island");
        ICommandList? seen = null;
        g.AddIsland("v1 code", (ctx, _) =>
        {
            seen = ctx.Island;
            ctx.Island.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(ctx.Texture(t), LoadOp.Clear), Name: "v1 pass"));
            ctx.Island.EndRenderPass();
        }).Writes(t);
        Assert.True(g.Compile(v2.Caps2));
        var cmd = v1.BeginFrame(64, 64)!;
        g.Execute(v2);
        v1.EndFrame(cmd);

        Assert.Same(v1, seen);
        Assert.Contains(v1.Commands, c => c.Kind == RecordedKind.BeginPass && c.Pass.Name == "v1 pass");
        Assert.Empty(v1.Validate());
    }

    [Fact]
    public void Binding_a_graph_resource_the_pass_did_not_declare_is_reported()
    {
        var (v1, v2) = Make();
        var (shader, pipeline) = Program(v1);
        var result = v1.CreateTexture(Target("result"));
        var material = v1.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, Name: "material"));
        var g = new RenderGraph();
        var scene = g.CreateTexture(Target("scene"));
        var output = g.Import(result, v1.Describe(result), "result");
        g.AddRenderPass("draw", Draw, new DrawState(shader, pipeline, default, v1.White)).Color(scene, LoadOp.Clear);
        g.AddRenderPass("sneaky", (ctx, _) =>
        {
            ctx.Encoder.BindTextures([new TextureBinding(0, ctx.Texture(scene)), new TextureBinding(1, material)]); // material: static data, fine
        }).Color(output, LoadOp.Clear).NeverCull();
        g.AddRenderPass("reads scene", Draw, new DrawState(shader, pipeline, scene, v1.White)).Color(output).Read(scene);
        Assert.True(g.Compile(v2.Caps2));
        var cmd = v1.BeginFrame(64, 64)!;
        g.Execute(v2);
        v1.EndFrame(cmd);

        var error = Assert.Single(g.Errors);
        Assert.Equal(GraphRule.UndeclaredResource, error.Rule);
        Assert.Equal("sneaky", error.Pass);
    }

    [Fact]
    public void Execute_needs_an_open_frame_and_a_device_of_the_compiled_tier()
    {
        var (v1, v2) = Make();
        var result = v1.CreateTexture(Target("result"));
        var g = new RenderGraph();
        g.AddRenderPass("draw", null).Color(g.Import(result, v1.Describe(result)), LoadOp.Clear);
        Assert.True(g.Compile(v2.Caps2));

        Assert.Throws<InvalidOperationException>(() => g.Execute(v2)); // no frame
        var cmd = v1.BeginFrame(64, 64)!;
        Assert.Throws<InvalidOperationException>(() => g.Execute(new RecordingDevice2(v1))); // compiled for the portable tier
        g.Execute(v2);
        v1.EndFrame(cmd);
    }

    [Fact]
    public void Timestamps_bracket_each_pass_where_the_v1_device_has_them_and_read_back_as_pass_times()
    {
        var (v1, v2) = Make(Sdl3Caps with { TimestampQueries = true });
        var result = v1.CreateTexture(Target("result"));
        var g = new RenderGraph();
        var timings = new List<(string Pass, double Milliseconds)>();
        for (var frame = 0; frame < 2; frame++)
        {
            g.Reset();
            var output = g.Import(result, v1.Describe(result), "result");
            g.AddRenderPass("first", null).Color(output, LoadOp.Clear);
            g.AddRenderPass("second", null).Color(output);
            Assert.True(g.Compile(v2.Caps2));
            var cmd = v1.BeginFrame(64, 64)!;
            g.ReadTimings(v2.CompletedTimestamps, timings);
            g.Execute(v2);
            v1.EndFrame(cmd);
        }

        Assert.Equal(["first", "second"], timings.Select(t => t.Pass));
        Assert.Equal([RenderGraph.DefaultTimestampBase, RenderGraph.DefaultTimestampBase + 1, RenderGraph.DefaultTimestampBase + 2, RenderGraph.DefaultTimestampBase + 3],
            v1.Commands.Where(c => c.Kind == RecordedKind.Timestamp && c.Frame == 1).Select(c => c.Offset));
    }

    [Fact]
    public void Gl_gets_no_compute_and_the_v1_caps_map_onto_the_portable_tier()
    {
        var gl = GpuCaps2.Portable(new GpuCaps(4096, 4, TimestampQueries: true, SamplerObjects: true, FramesInFlight: 1, DebugGroups: true));
        Assert.Equal(GpuTier.Portable, gl.Tier);
        Assert.Equal(GpuFeatures2.Timestamps, gl.Features);
        // M23 A5: the portable tier has contract v2's 128 B of push constants too (members of the v1 block) and 8 heap units per draw.
        Assert.Equal((4096, 4, PushConstants.Bytes, ShaderInterface2.PortableTextures), (gl.MaxTextureSize, gl.MaxMsaa, gl.MaxPushConstantBytes, gl.HeapTextures));

        var sdl3 = GpuCaps2.Portable(Sdl3Caps);
        Assert.Equal(GpuFeatures2.Compute | GpuFeatures2.StorageBuffers | GpuFeatures2.IndirectDraws | GpuFeatures2.Textures3D, sdl3.Features);
        Assert.Equal(0, sdl3.TimestampsPerFrame);
        Assert.False(sdl3.Has(GpuFeatures2.Blit));
    }

    [Fact]
    public void Blits_are_full_tier_only()
    {
        var (v1, v2) = Make();
        var a = v1.CreateTexture(Target("a"));
        var b = v1.CreateTexture(Target("b"));
        var g = new RenderGraph();
        var ga = g.Import(a, v1.Describe(a));
        var gb = g.Import(b, v1.Describe(b));
        g.AddCopyPass("blit", (ctx, _) => ctx.Encoder.BlitTexture(ctx.Texture(ga), new RectI(0, 0, 64, 64), ctx.Texture(gb), new RectI(0, 0, 64, 64), Filter.Linear, true))
            .CopyFrom(ga).CopyTo(gb);
        Assert.True(g.Compile(v2.Caps2));
        var cmd = v1.BeginFrame(64, 64)!;

        Assert.Throws<NotSupportedException>(() => g.Execute(v2));
        v1.EndFrame(cmd);
    }
}

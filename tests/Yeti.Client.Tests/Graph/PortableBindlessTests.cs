using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;
using static Yeti.Client.Tests.Graph.GraphTestKit;

namespace Yeti.Client.Tests.Graph;

/// <summary>
/// M23 A5 (D-077; docs/design/native-vulkan.md D3, D4): shader interface v2 through the portable adapter on the
/// <see cref="RecordingDevice"/>: v2 programs prepared with the portable <c>yeti.glsl</c>; per draw, the heap textures bound
/// to the units their samplers read and the push constants, frame constants, unit table and target size written into the
/// v1 block; heap buffers at storage slots (a kernel's at its pass's write slots). The recording device validates v2 misuse:
/// a stale heap index, more heap textures than units, heap buffers without storage, a kernel reading a heap buffer, a heap
/// buffer that isn't a declared write.
/// </summary>
public class PortableBindlessTests
{
    private const string Vertex = """
        in vec2 vertexPosition;
        void main() { gl_Position = vec4(vertexPosition, 0.5, 1.0); }
        """;

    private const string Fragment = """
        out vec4 finalColor;
        void main() { finalColor = yetiSample(yetiPushU32(0), yetiPushU32(1), vec2(0.5)) * yetiViewport.x; }
        """;

    private const string Kernel = """
        layout(local_size_x = 64) in;
        void main() { yetiStore(yetiPushU32(1), gl_GlobalInvocationID.x, packUnorm4x8(yetiTexelFetch(yetiPushU32(0), ivec2(0), 0))); }
        """;

    private static readonly VertexLayout Positions = new(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));

    private static (RecordingDevice V1, PortableGpuDevice V2) Make(GpuCaps? caps = null)
    {
        var v1 = new RecordingDevice { Caps = caps ?? Sdl3Caps };
        return (v1, new PortableGpuDevice(v1));
    }

    private static (GpuShader Shader, GpuPipeline Pipeline) Program(PortableGpuDevice v2)
    {
        var shader = v2.CreateShader2(new ShaderDesc2(Vertex, Fragment, "portable v2"));
        Assert.True(shader.Ok, shader.Log);
        var pipeline = v2.GetPipeline2(new PipelineDesc(shader.Shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true,
            ColorMask.All, new TargetFormats(TextureFormat.Rgba8)));
        return (shader.Shader, pipeline);
    }

    /// <summary>One frame of one render pass into a 64×64 import, running <paramref name="body"/>.</summary>
    private static RenderGraph Frame(RecordingDevice v1, PortableGpuDevice v2, Action<ICommandEncoder> body)
    {
        var result = v1.CreateTexture(Target("result"));
        var g = new RenderGraph();
        var output = g.Import(result, v1.Describe(result), "result");
        g.AddRenderPass("v2", (ctx, _) => body(ctx.Encoder)).Color(output, LoadOp.Clear);
        Assert.True(g.Compile(v2.Caps2), string.Join("; ", g.Errors));
        var cmd = v1.BeginFrame(64, 64)!;
        g.Execute(v2);
        v1.EndFrame(cmd);
        return g;
    }

    private static void PushWord(ICommandEncoder e, int word, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        e.PushConstants(bytes, word * 4);
    }

    private static int Int(ReadOnlySpan<byte> block, UniformMember member, int element) => BinaryPrimitives.ReadInt32LittleEndian(block[(member.Offset + element * 4)..]);

    private static List<GpuRule> Rules(RecordingDevice v1) => v1.Validate().Select(e => e.Rule).ToList();

    [Fact]
    public void A_v2_draw_binds_its_heap_textures_to_units_and_writes_push_and_frame_constants_into_the_v1_block()
    {
        var (v1, v2) = Make();
        var (shader, pipeline) = Program(v2);
        var a = v1.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, Name: "a"));
        var b = v1.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, Name: "b"));
        var sampler = v1.GetSampler(new SamplerDesc(Filter.Nearest, Filter.Nearest));
        var frame = new FrameConstants { Viewport = new Vector4(640, 360, 1f / 640, 1f / 360) };

        Frame(v1, v2, e =>
        {
            e.UseHeap([HeapUse.Sampled(a, sampler), HeapUse.Sampled(b)]);
            PushWord(e, 0, v2.HeapIndexOf(b).Value);
            PushWord(e, 1, v2.HeapIndexOf(sampler).Value);
            e.SetFrameConstants(frame);
            e.BindPipeline(pipeline);
            e.BindVertexBuffers(0, [e.Transient(24, BufferUsage.Vertex, out _)]);
            e.Draw(3);
        });

        Assert.Empty(v1.Validate());
        var r = v1.Reflect(shader);
        var bind = v1.Commands.Last(c => c.Kind == RecordedKind.BindTextures);
        Assert.Equal([new TextureBinding(r.FindTexture("yetiHeapTexture0"), a, sampler), new TextureBinding(r.FindTexture("yetiHeapTexture1"), b)], bind.Textures);
        var block = v1.Commands.Last(c => c.Kind == RecordedKind.PushUniforms).Uniforms;
        var push = r.Members[r.Find(ShaderInterface2.PushMember)];
        Assert.Equal((int)v2.HeapIndexOf(b).Value, Int(block, push, 0));
        Assert.Equal((int)sampler.Value, Int(block, push, 1));
        var units = r.Members[r.Find(ShaderInterface2.UnitsMember)];
        Assert.Equal([(int)v2.HeapIndexOf(a).Value, (int)v2.HeapIndexOf(b).Value, -1, -1], Enumerable.Range(0, 4).Select(i => Int(block, units, i)));
        var frameWords = r.Members[r.Find(ShaderInterface2.FrameMember)];
        Assert.Equal(640f, BinaryPrimitives.ReadSingleLittleEndian(block.AsSpan(frameWords.Offset + 17 * frameWords.Stride))); // yetiViewport.x
        var target = r.Members[r.Find(ShaderInterface2.TargetMember)];
        Assert.Equal(64f, BinaryPrimitives.ReadSingleLittleEndian(block.AsSpan(target.Offset + 4)));
    }

    [Fact]
    public void Push_constants_start_at_zero_in_each_pass_and_stay_within_128_bytes()
    {
        var (v1, v2) = Make();
        var (shader, pipeline) = Program(v2);
        Frame(v1, v2, e =>
        {
            PushWord(e, 31, 7); // the last word
            Assert.Throws<ArgumentOutOfRangeException>(() => e.PushConstants(new byte[8], 124));
            Assert.Throws<ArgumentOutOfRangeException>(() => e.PushConstants(new byte[4], 2));
        });
        Frame(v1, v2, e =>
        {
            e.BindPipeline(pipeline);
            e.BindVertexBuffers(0, [e.Transient(24, BufferUsage.Vertex, out _)]);
            e.Draw(3);
        });

        var r = v1.Reflect(shader);
        var block = v1.Commands.Last(c => c.Kind == RecordedKind.PushUniforms).Uniforms;
        Assert.Equal(0, Int(block, r.Members[r.Find(ShaderInterface2.PushMember)], 31));
    }

    [Fact]
    public void A_destroyed_texture_named_by_UseHeap_is_a_stale_heap_index()
    {
        var (v1, v2) = Make();
        var (_, pipeline) = Program(v2);
        var texture = v1.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8));
        v1.Destroy(texture);

        Frame(v1, v2, e =>
        {
            e.UseHeap([HeapUse.Sampled(texture)]);
            e.BindPipeline(pipeline);
            e.BindVertexBuffers(0, [e.Transient(24, BufferUsage.Vertex, out _)]);
            e.Draw(3);
        });

        Assert.Contains(GpuRule.StaleHeapIndex, Rules(v1));
    }

    [Fact]
    public void More_heap_textures_than_the_portable_units_is_unsupported()
    {
        var (v1, v2) = Make();
        var textures = Enumerable.Range(0, ShaderInterface2.PortableTextures + 1).Select(_ => HeapUse.Sampled(v1.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba8)))).ToArray();

        Frame(v1, v2, e => e.UseHeap(textures));

        Assert.Equal([GpuRule.UnsupportedFeature], Rules(v1));
    }

    [Fact]
    public void Heap_buffers_need_storage_on_the_portable_tier()
    {
        var gl = new GpuCaps(8192, 8, TimestampQueries: true, SamplerObjects: true, FramesInFlight: 1, DebugGroups: true);
        var (v1, v2) = Make(gl);
        var (v1s, v2s) = Make(Sdl3Caps);
        var buffer = v1s.CreateBuffer(new BufferDesc(64, BufferUsage.Storage));

        var plain = v1.CreateBuffer(new BufferDesc(64, BufferUsage.Vertex)); // GL has no storage buffers to make
        Frame(v1, v2, e => e.UseHeap([HeapUse.Read(plain)]));
        Frame(v1s, v2s, e => e.UseHeap([HeapUse.ReadWrite(buffer)])); // graphics stages only read storage

        Assert.Contains(GpuRule.UnsupportedFeature, Rules(v1));
        Assert.Contains(GpuRule.UnsupportedFeature, Rules(v1s));
    }

    private static (GpuComputePipeline Pipeline, GpuShader Shader) KernelProgram(PortableGpuDevice v2)
    {
        var shader = v2.CreateComputeShader2(new ComputeShaderDesc2(Kernel, "portable kernel", "#define YETI_HEAP_BUFFERS 1\n"));
        Assert.True(shader.Ok, shader.Log);
        Assert.Equal([new StorageSlot("YetiHeapBuffer0", 0, Texture: false, Writable: true)], shader.Reflection!.Storage);
        return (v2.GetComputePipeline2(new ComputePipelineDesc(shader.Shader)), shader.Shader);
    }

    private static void Dispatch(RecordingDevice v1, PortableGpuDevice v2, GpuComputePipeline pipeline, GpuBuffer written, HeapUse[] uses)
    {
        var g = new RenderGraph();
        var values = g.Import(written, new BufferDesc(256, BufferUsage.Storage), "values");
        g.AddComputePass("kernel", (ctx, _) =>
        {
            ctx.Encoder.UseHeap(uses);
            ctx.Encoder.BindComputePipeline(pipeline);
            ctx.Encoder.Dispatch(1);
        }).Write(values, 0);
        Assert.True(g.Compile(v2.Caps2), string.Join("; ", g.Errors));
        var cmd = v1.BeginFrame(64, 64)!;
        g.Execute(v2);
        v1.EndFrame(cmd);
    }

    [Fact]
    public void A_kernels_heap_buffer_takes_its_passs_write_slot()
    {
        var (v1, v2) = Make();
        var (pipeline, shader) = KernelProgram(v2);
        var texture = v1.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba8));
        var buffer = v1.CreateBuffer(new BufferDesc(256, BufferUsage.Storage));

        Dispatch(v1, v2, pipeline, buffer, [HeapUse.Sampled(texture), HeapUse.ReadWrite(buffer)]);

        Assert.Empty(v1.Validate());
        var r = v1.Reflect(shader);
        var block = v1.Commands.Last(c => c.Kind == RecordedKind.PushUniforms).Uniforms;
        Assert.Equal((int)v2.HeapIndexOf(buffer).Value, Int(block, r.Members[r.Find(ShaderInterface2.BuffersMember)], 0));
        Assert.Contains(v1.Commands, c => c.Kind == RecordedKind.BindTextures && c.Textures.Length == 1 && c.Textures[0].Texture == texture);
    }

    [Fact]
    public void A_kernel_must_write_its_heap_buffers_and_they_must_be_its_passs_declared_writes()
    {
        var (v1, v2) = Make();
        var (pipeline, _) = KernelProgram(v2);
        var declared = v1.CreateBuffer(new BufferDesc(256, BufferUsage.Storage));
        var other = v1.CreateBuffer(new BufferDesc(256, BufferUsage.Storage));

        Dispatch(v1, v2, pipeline, declared, [HeapUse.Read(declared)]);
        Assert.Equal([GpuRule.UnsupportedFeature], Rules(v1)); // read-only heap buffers are the full tier's in compute
        v1.Clear();
        Dispatch(v1, v2, pipeline, declared, [HeapUse.ReadWrite(other)]);
        Assert.Equal([GpuRule.StorageConflict], Rules(v1));
    }

    [Fact]
    public void V2_pipelines_need_v2_programs()
    {
        var (v1, v2) = Make();
        var v1Shader = v1.CreateShader(new ShaderDesc(
            ShaderPreprocessor.Prepare("#version 330\nin vec2 vertexPosition;\nvoid main() { gl_Position = vec4(vertexPosition, 0.0, 1.0); }", ShaderStage.Vertex, "", _ => null, v1.Conventions),
            ShaderPreprocessor.Prepare("#version 330\nout vec4 c;\nvoid main() { c = vec4(1.0); }", ShaderStage.Fragment, "", _ => null, v1.Conventions)));
        Assert.True(v1Shader.Ok);

        Assert.Throws<ArgumentException>(() => v2.GetPipeline2(new PipelineDesc(v1Shader.Shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None,
            CullMode.None, true, ColorMask.All, new TargetFormats(TextureFormat.Rgba8))));
        Assert.Throws<NotSupportedException>(() => new PortableGpuDevice(new RecordingDevice()).CreateComputeShader2(new ComputeShaderDesc2(Kernel)));
    }

    [Fact]
    public void A_graph_texture_used_through_the_heap_must_be_declared_by_the_pass()
    {
        var (v1, v2) = Make();
        var g = new RenderGraph();
        var scene = g.CreateTexture(Target("scene"));
        var sink = g.CreateTexture(Target("sink", 32)); // another size: it can't alias the scene's texture
        g.AddClear("scene", scene, default(Color));
        g.AddRenderPass("keep", null).Color(scene).NeverCull();
        g.AddRenderPass("reads it without declaring", (ctx, _) => ctx.Encoder.UseHeap([HeapUse.Sampled(ctx.Texture(scene))])).Color(sink, LoadOp.Clear).NeverCull();
        Assert.True(g.Compile(v2.Caps2));
        var cmd = v1.BeginFrame(64, 64)!;
        g.Execute(v2);
        v1.EndFrame(cmd);

        Assert.True(g.Has(GraphRule.UndeclaredResource));
    }

    [Fact]
    public void The_portable_prelude_converts_clip_space_and_keeps_the_sources_lines()
    {
        var vertex = ShaderInterface2.Prepare("#version 460\n" + Vertex, ShaderStage.Vertex, "", null, ShaderTarget2.Portable, GpuConventions.OpenGl);
        var compute = ShaderInterface2.PrepareCompute(Kernel, "#define YETI_HEAP_BUFFERS 2\n", null, ShaderTarget2.Portable, GpuConventions.OpenGl);

        Assert.StartsWith("#version 330\n", vertex, StringComparison.Ordinal);
        Assert.DoesNotContain("#version 460", vertex, StringComparison.Ordinal);
        Assert.Contains("gl_Position.y = -gl_Position.y;", vertex, StringComparison.Ordinal);
        Assert.Contains("gl_Position.z = 2.0 * gl_Position.z - gl_Position.w;", vertex, StringComparison.Ordinal);
        Assert.Contains("uniform ivec4 yetiPushWords[8];", vertex, StringComparison.Ordinal);
        Assert.Contains("#line 1 0\n\nlayout(location = 0) in vec2 vertexPosition;", vertex, StringComparison.Ordinal); // the #version line became an empty line 1
        Assert.Equal(2, ShaderInterface2.HeapBuffers("#define YETI_HEAP_BUFFERS 2\n"));
        Assert.Contains("buffer YetiHeapBuffer1", compute, StringComparison.Ordinal);
        Assert.DoesNotContain("YetiHeapBuffer2", compute, StringComparison.Ordinal);
        Assert.Equal(FrameConstants.Size, Marshal.SizeOf<FrameConstants>());
    }
}

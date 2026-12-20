using Yeti.Backend;

namespace Yeti.Client.Tests;

/// <summary>
/// M22 S1 (D-076; docs/design/advanced-visuals.md D3): the compute, storage and indirect additions to the device contract
/// on the <see cref="RecordingDevice"/>, with no GPU: the declarations it reflects, and every new rule
/// <see cref="RecordingDevice.Validate"/> enforces, each with a legal and an illegal stream.
/// </summary>
public class ComputeRecordingTests
{
    private static readonly GpuCaps Sdl3Like = new(8192, 4, TimestampQueries: false, SamplerObjects: true, FramesInFlight: 2, DebugGroups: true,
        Compute: true, StorageBuffers: true, IndirectDraws: true, Textures3D: true);

    private const string Fill = """
        #version 450
        layout(local_size_x = 64, local_size_y = 2) in;
        layout(std430, binding = 0) buffer Values { uint values[]; };
        layout(std430, binding = 3) readonly buffer Input { uint input[]; };
        layout(rgba8, binding = 1) writeonly uniform image2D image;
        uniform int scale;
        void main() { values[gl_GlobalInvocationID.x] = input[0] * uint(scale); }
        """;

    private const string StorageVs = """
        #version 450
        in vec2 vertexPosition;
        void main() { gl_Position = vec4(vertexPosition, 0.0, 1.0); }
        """;

    private const string StorageFs = """
        #version 450
        layout(std430, binding = 2) readonly buffer Lights { vec4 lights[]; };
        out vec4 finalColor;
        void main() { finalColor = lights[0]; }
        """;

    private static readonly VertexLayout Positions = new(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));

    private sealed class Scene
    {
        public required RecordingDevice Device { get; init; }
        public required GpuComputePipeline Compute { get; init; }
        public required GpuShader ComputeShader { get; init; }
        public required GpuPipeline Draw { get; init; }
        public required GpuBuffer Values { get; init; }
        public required GpuBuffer Input { get; init; }
        public required GpuBuffer Lights { get; init; }
        public required GpuBuffer Args { get; init; }
        public required GpuBuffer Vertices { get; init; }
        public required GpuTexture Image { get; init; }
        public required GpuTexture Target { get; init; }
    }

    private static Scene Make(GpuCaps? caps = null)
    {
        var device = new RecordingDevice { Caps = caps ?? Sdl3Like };
        var compute = device.CreateComputeShader(new ComputeShaderDesc(Fill, "fill"));
        Assert.True(compute.Ok, compute.Log);
        var draw = device.CreateShader(new ShaderDesc(StorageVs, StorageFs, "lights"));
        return new Scene
        {
            Device = device,
            ComputeShader = compute.Shader,
            Compute = device.GetComputePipeline(new ComputePipelineDesc(compute.Shader)),
            Draw = device.GetPipeline(new PipelineDesc(draw.Shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true,
                ColorMask.All, new TargetFormats(TextureFormat.Rgba8))),
            Values = device.CreateBuffer(new BufferDesc(256, BufferUsage.Storage, Name: "values")),
            Input = device.CreateBuffer(new BufferDesc(16, BufferUsage.Storage, Name: "input")),
            Lights = device.CreateBuffer(new BufferDesc(64, BufferUsage.Storage, Name: "lights")),
            Args = device.CreateBuffer(new BufferDesc(IndirectArgs.DrawBytes, BufferUsage.Storage | BufferUsage.Indirect, Name: "args")),
            Vertices = device.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex, Name: "vertices")),
            Image = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Rgba8, TextureUsage.Storage, Name: "image")),
            Target = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "target")),
        };
    }

    /// <summary>A legal frame: a compute pass writing values, args and the image, then an indirect draw reading lights.</summary>
    private static void LegalFrame(Scene s, Action<ICommandList>? beforeCompute = null, Action<ICommandList>? inCompute = null, Action<ICommandList>? inDraw = null)
    {
        var cmd = s.Device.BeginFrame(8, 8)!;
        beforeCompute?.Invoke(cmd);
        cmd.BeginComputePass([StorageBinding.Of(0, s.Values), StorageBinding.Of(1, s.Image), StorageBinding.Of(1, s.Args)], "fill");
        cmd.BindComputePipeline(s.Compute);
        cmd.BindStorage([StorageBinding.Of(3, s.Input)]);
        inCompute?.Invoke(cmd);
        cmd.Dispatch(4, 1, 1);
        cmd.EndComputePass();
        cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(s.Target, LoadOp.Clear)));
        cmd.BindPipeline(s.Draw);
        cmd.BindVertexBuffers(0, [new BufferSlice(s.Vertices, 0, 24)]);
        cmd.BindStorage([StorageBinding.Of(2, s.Lights)]);
        inDraw?.Invoke(cmd);
        cmd.DrawIndirect(new BufferSlice(s.Args, 0, IndirectArgs.DrawBytes));
        cmd.EndRenderPass();
        s.Device.EndFrame(cmd);
    }

    private static List<GpuRule> Rules(Scene s) => [.. s.Device.Validate().Select(e => e.Rule)];

    [Fact]
    public void Compute_shaders_reflect_their_storage_uniforms_and_workgroup_size_from_the_source()
    {
        var r = GlslDeclarations.ReflectCompute(Fill);
        Assert.Equal((64, 2, 1), r.WorkgroupSize);
        Assert.True(r.IsCompute);
        Assert.True(r.Find("scale") >= 0);
        Assert.Equal(
            [new StorageSlot("Values", 0, false, true), new StorageSlot("Input", 3, false, false), new StorageSlot("image", 1, true, true)],
            r.Storage.OrderBy(x => x.Texture).ThenBy(x => x.Slot == 3));
        var graphics = GlslDeclarations.Reflect(StorageVs, StorageFs);
        Assert.False(graphics.IsCompute);
        Assert.Equal([new StorageSlot("Lights", 2, false, false)], graphics.Storage);
    }

    [Fact]
    public void A_legal_compute_and_indirect_frame_validates_clean_and_records_every_call()
    {
        var s = Make();
        using var device = s.Device;
        LegalFrame(s);
        Assert.Empty(device.Validate());
        var kinds = device.Commands.Select(c => c.Kind).ToList();
        Assert.Contains(RecordedKind.BeginComputePass, kinds);
        Assert.Contains(RecordedKind.Dispatch, kinds);
        Assert.Contains(RecordedKind.DrawIndirect, kinds);
        Assert.Equal(3, device.Commands.Single(c => c.Kind == RecordedKind.BeginComputePass).Storage.Length);
        Assert.Equal(new byte[8], device.ReadBufferForTests(s.Values, 8, 8)); // zeros, as readbacks are
    }

    [Fact]
    public void Dispatch_and_a_compute_pipeline_outside_a_compute_pass_are_reported()
    {
        var s = Make();
        using var device = s.Device;
        var cmd = device.BeginFrame(8, 8)!;
        cmd.BindComputePipeline(s.Compute);
        cmd.Dispatch(1);
        device.EndFrame(cmd);
        Assert.Equal([GpuRule.OutsideComputePass, GpuRule.OutsideComputePass], Rules(s));
    }

    [Fact]
    public void A_compute_pass_and_a_render_pass_never_nest()
    {
        var s = Make();
        using var device = s.Device;
        var cmd = device.BeginFrame(8, 8)!;
        cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(s.Target)));
        cmd.BeginComputePass([StorageBinding.Of(0, s.Values)]);
        cmd.EndComputePass();
        cmd.BeginComputePass([StorageBinding.Of(0, s.Values)]);
        cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(s.Target)));
        cmd.EndRenderPass();
        device.EndFrame(cmd);
        var rules = Rules(s);
        Assert.Equal(2, rules.Count(r => r == GpuRule.UnbalancedPass));
        Assert.All(rules, r => Assert.Equal(GpuRule.UnbalancedPass, r));
    }

    [Fact]
    public void Draws_inside_a_compute_pass_and_uploads_inside_one_are_reported()
    {
        var s = Make();
        using var device = s.Device;
        LegalFrame(s, inCompute: cmd =>
        {
            cmd.UpdateBuffer(s.Lights, 0, new byte[16]);
            cmd.Draw(3);
        });
        var rules = Rules(s);
        Assert.Contains(GpuRule.UploadInsidePass, rules);
        Assert.Contains(GpuRule.OutsidePass, rules);
    }

    [Fact]
    public void Written_and_storage_bound_resources_need_the_storage_usage_and_indirect_arguments_the_indirect_usage()
    {
        var s = Make();
        using var device = s.Device;
        var plain = device.CreateBuffer(new BufferDesc(64, BufferUsage.Vertex, Name: "plain"));
        var sampled = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Rgba8, Name: "sampled"));
        var cmd = device.BeginFrame(8, 8)!;
        cmd.BeginComputePass([StorageBinding.Of(0, plain), StorageBinding.Of(1, sampled)]);
        cmd.BindComputePipeline(s.Compute);
        cmd.BindStorage([StorageBinding.Of(3, plain)]);
        cmd.EndComputePass();
        cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(s.Target)));
        cmd.BindPipeline(s.Draw);
        cmd.BindVertexBuffers(0, [new BufferSlice(s.Vertices, 0, 24)]);
        cmd.BindStorage([StorageBinding.Of(2, s.Lights)]);
        cmd.DrawIndirect(new BufferSlice(s.Lights, 0, 16)); // storage, but not indirect
        cmd.EndRenderPass();
        device.EndFrame(cmd);
        Assert.Equal(4, Rules(s).Count(r => r == GpuRule.MissingUsage));
    }

    [Fact]
    public void Transient_slices_cannot_hold_indirect_arguments()
    {
        var s = Make();
        using var device = s.Device;
        var cmd = device.BeginFrame(8, 8)!;
        var args = cmd.Transient(IndirectArgs.DrawBytes, BufferUsage.Indirect, out _);
        cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(s.Target)));
        cmd.BindPipeline(s.Draw);
        cmd.BindVertexBuffers(0, [new BufferSlice(s.Vertices, 0, 24)]);
        cmd.BindStorage([StorageBinding.Of(2, s.Lights)]);
        cmd.DrawIndirect(args);
        cmd.EndRenderPass();
        device.EndFrame(cmd);
        Assert.Equal([GpuRule.MissingUsage], Rules(s));
    }

    [Fact]
    public void A_write_the_pass_did_not_declare_and_a_written_resource_read_in_the_same_pass_are_conflicts()
    {
        var s = Make();
        using var device = s.Device;
        var cmd = device.BeginFrame(8, 8)!;
        cmd.BeginComputePass([StorageBinding.Of(0, s.Values), StorageBinding.Of(0, s.Input)]); // two buffer writes on slot 0
        cmd.BindComputePipeline(s.Compute);
        cmd.BindStorage([StorageBinding.Of(3, s.Values)]); // written by this pass
        cmd.Dispatch(1);                                    // the shader writes image slot 1: not declared
        cmd.EndComputePass();
        device.EndFrame(cmd);
        Assert.Equal(3, Rules(s).Count(r => r == GpuRule.StorageConflict));
    }

    [Fact]
    public void Read_only_storage_a_shader_uses_must_be_bound()
    {
        var s = Make();
        using var device = s.Device;
        var cmd = device.BeginFrame(8, 8)!;
        cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(s.Target)));
        cmd.BindPipeline(s.Draw);
        cmd.BindVertexBuffers(0, [new BufferSlice(s.Vertices, 0, 24)]);
        cmd.Draw(3); // Lights (slot 2) unbound
        cmd.EndRenderPass();
        device.EndFrame(cmd);
        Assert.Equal([GpuRule.InvalidHandle], Rules(s));
    }

    [Fact]
    public void A_sampled_storage_texture_bound_as_storage_in_a_render_pass_is_reported()
    {
        var s = Make();
        using var device = s.Device;
        var both = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.Storage, Name: "both"));
        LegalFrame(s, inDraw: cmd => cmd.BindStorage([StorageBinding.Of(0, both)]));
        Assert.Equal([GpuRule.MissingUsage], Rules(s));
    }

    [Fact]
    public void An_upload_after_a_compute_write_in_the_same_frame_is_a_write_after_access()
    {
        // SDL3 hoists uploads into the frame's leading copy pass: this one would land before the dispatch, not after it.
        var s = Make();
        using var device = s.Device;
        var cmd = device.BeginFrame(8, 8)!;
        cmd.BeginComputePass([StorageBinding.Of(0, s.Values), StorageBinding.Of(1, s.Image)]);
        cmd.BindComputePipeline(s.Compute);
        cmd.BindStorage([StorageBinding.Of(3, s.Input)]);
        cmd.Dispatch(1);
        cmd.EndComputePass();
        cmd.UpdateBuffer(s.Values, 0, new byte[16]);
        cmd.UpdateTexture(s.Image, new TextureRegion(0, 0, 1, 1), new byte[4]);
        device.EndFrame(cmd);
        Assert.Equal([GpuRule.WriteAfterAccess, GpuRule.WriteAfterAccess], Rules(s));
    }

    [Fact]
    public void An_upload_before_the_compute_pass_is_legal()
    {
        var s = Make();
        using var device = s.Device;
        LegalFrame(s, beforeCompute: cmd =>
        {
            cmd.UpdateBuffer(s.Input, 0, new byte[16]);
            cmd.UpdateBuffer(s.Values, 0, new byte[16]); // overwritten by the dispatch afterwards, in order
        });
        Assert.Empty(device.Validate());
    }

    [Fact]
    public void A_device_without_the_caps_reports_every_feature_used()
    {
        var gl = new GpuCaps(8192, 4, TimestampQueries: true, SamplerObjects: true, FramesInFlight: 1, DebugGroups: true);
        var s = Make(gl);
        using var device = s.Device;
        device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, Name: "volume", Depth: 4));
        LegalFrame(s);
        var unsupported = device.Validate().Where(e => e.Rule == GpuRule.UnsupportedFeature).Select(e => e.Message).ToList();
        // The compute shader, four storage buffers (one also indirect), the storage image, the volume, the pass and the draw.
        Assert.Contains(unsupported, m => m.Contains("CreateComputeShader", StringComparison.Ordinal));
        Assert.Contains(unsupported, m => m.Contains("Textures3D", StringComparison.Ordinal));
        Assert.Contains(unsupported, m => m.Contains("BeginComputePass", StringComparison.Ordinal));
        Assert.Contains(unsupported, m => m.Contains("DrawIndirect", StringComparison.Ordinal));
        Assert.Contains(unsupported, m => m.Contains("StorageBuffers", StringComparison.Ordinal));
    }

    [Fact]
    public void Destroying_a_compute_shader_destroys_its_pipeline_and_graphics_pipelines_refuse_compute_shaders()
    {
        var s = Make();
        using var device = s.Device;
        Assert.Equal(s.Compute, device.GetComputePipeline(new ComputePipelineDesc(s.ComputeShader))); // cached by value
        device.GetPipeline(new PipelineDesc(s.ComputeShader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true,
            ColorMask.All, new TargetFormats(TextureFormat.Rgba8)));
        Assert.Contains(device.Validate(), e => e.Rule == GpuRule.InvalidHandle && e.Message.Contains("compute shader", StringComparison.Ordinal));
        device.Destroy(s.ComputeShader);
        Assert.False(device.IsValid(s.Compute));
    }

    [Fact]
    public void Storage_slots_out_of_range_or_shared_fail_the_reflection()
    {
        Assert.Throws<ArgumentException>(() => ShaderReflection.Build([], [], [], [new StorageSlot("a", StorageSlots.Count, false, false)]));
        Assert.Throws<ArgumentException>(() => ShaderReflection.Build([], [], [], [new StorageSlot("a", 1, false, false), new StorageSlot("b", 1, false, true)]));
        var fine = ShaderReflection.Build([], [], [], [new StorageSlot("a", 1, false, false), new StorageSlot("b", 1, true, true)]); // one per kind
        Assert.Equal(2, fine.Storage.Count);
    }
}

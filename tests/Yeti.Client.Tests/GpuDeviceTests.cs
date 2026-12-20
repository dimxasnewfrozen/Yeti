using System.Buffers.Binary;
using System.Numerics;
using Yeti.Backend;

namespace Yeti.Client.Tests;

/// <summary>
/// M19 S3 (D-073): the GPU device contracts without a GPU: handle generations and deferred destruction, pipeline
/// caching and diffing, the transient ring, the uniform model, and every rule <see cref="RecordingDevice.Validate"/>
/// enforces (each with a legal and an illegal stream). The GL device itself is exercised on a real GPU by the
/// <c>YETI_DEBUG_DEVICE_SELFTEST</c> switch (Sandbox3D <c>--device-selftest</c>).
/// </summary>
public class GpuDeviceTests
{
    private const string Vs = """
        #version 330
        #define LIGHTS 4
        layout(location = 0) in vec3 vertexPosition;
        in vec2 vertexTexCoord;
        uniform mat4 mvp;
        uniform float strength;
        uniform vec3 lightDir[LIGHTS];
        void main() { gl_Position = mvp * vec4(vertexPosition, 1.0); }
        """;

    private const string Fs = """
        #version 330
        uniform sampler2D texture0;
        uniform sampler2D noise;
        uniform sampler2D shadowMap;
        uniform vec4 colDiffuse;
        uniform int mode;
        uniform float strength;
        out vec4 finalColor;
        void main() { finalColor = colDiffuse; }
        """;

    private static readonly VertexLayout Layout = new(new VertexStream(12, false, new VertexAttribute(0, VertexFormat.Float3)));

    // ------------------------------------------------------------------ handles

    [Fact]
    public void Handles_pack_index_and_generation_and_default_is_invalid()
    {
        var handle = GpuHandle.Pack(5, 7);
        Assert.Equal(5, GpuHandle.Index(handle));
        Assert.Equal(7, GpuHandle.Generation(handle));
        Assert.Equal(1, GpuHandle.Next(GpuHandle.MaxGeneration)); // wraps, skipping 0
        Assert.True(default(GpuTexture).IsNull);
        Assert.False(new HandlePool<int>().IsValid(0));
    }

    [Fact]
    public void A_destroyed_handle_is_stale_at_once_and_a_reused_slot_gets_a_new_generation()
    {
        var pool = new HandlePool<string>();
        var a = pool.Add("a");
        Assert.True(pool.Destroy(a, frame: 0));
        Assert.False(pool.IsValid(a));
        Assert.Throws<InvalidOperationException>(() => pool.Get(a));
        Assert.False(pool.Destroy(a, frame: 0)); // twice is harmless

        var b = pool.Add("b"); // the slot is still dying: b gets a new one
        Assert.NotEqual(GpuHandle.Index(a), GpuHandle.Index(b));

        pool.Collect(0);
        var c = pool.Add("c"); // now a's slot is free again, with a later generation
        Assert.Equal(GpuHandle.Index(a), GpuHandle.Index(c));
        Assert.NotEqual(a, c);
        Assert.False(pool.IsValid(a));
        Assert.Equal("c", pool.Get(c));
        Assert.Equal("b", pool.Get(b));
    }

    [Fact]
    public void Destruction_is_deferred_until_the_frame_is_collected()
    {
        var freed = new List<string>();
        var pool = new HandlePool<string>(freed.Add);
        var early = pool.Add("early");
        var late = pool.Add("late");
        pool.Destroy(early, frame: 3);
        pool.Destroy(late, frame: 4);

        pool.Collect(2);
        Assert.Empty(freed);
        Assert.Equal(2, pool.PendingCount);
        pool.Collect(3);
        Assert.Equal(new[] { "early" }, freed);
        pool.Collect(4);
        Assert.Equal(new[] { "early", "late" }, freed);
        Assert.Equal(0, pool.PendingCount);
        Assert.Equal(0, pool.LiveCount);
    }

    [Fact]
    public void A_minimized_window_still_frees_destroyed_objects()
    {
        using var device = new RecordingDevice();
        var texture = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8));
        for (var frame = 0; frame < 3; frame++)
        {
            var commands = device.BeginFrame(0, 0); // minimized: no frame
            Assert.Null(commands);
            if (frame == 0) device.Destroy(texture); // e.g. a streamed cell unloading while minimized
            ClientRunner.FinishDeviceFrame(device, commands);
            Assert.Equal(0, device.PendingDestroys);
        }
        var again = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8));
        Assert.Equal(GpuHandle.Index(texture.Value), GpuHandle.Index(again.Value)); // the slot was reused
        ClientRunner.FinishDeviceFrame(null, null); // no device: nothing to do
    }

    [Fact]
    public void CollectIdle_has_no_default_so_every_device_implements_it()
    {
        // A new device (the native Vulkan one) must not silently inherit a no-op.
        Assert.True(typeof(IGpuDevice).GetMethod(nameof(IGpuDevice.CollectIdle))!.IsAbstract);
        using var device = new RecordingDevice();
        var cmd = device.BeginFrame(8, 8)!;
        Assert.Throws<InvalidOperationException>(device.CollectIdle); // only between frames
        device.EndFrame(cmd);
        device.CollectIdle();
    }

    [Fact]
    public void Recording_device_frees_destroyed_objects_at_the_end_of_the_frame()
    {
        using var device = new RecordingDevice();
        var textures = device.LiveTextures;
        var texture = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8));
        var cmd = device.BeginFrame(8, 8)!;
        device.Destroy(texture);
        Assert.False(device.IsValid(texture));
        Assert.Equal(textures, device.LiveTextures);
        Assert.Equal(1, device.PendingDestroys);
        device.EndFrame(cmd);
        Assert.Equal(0, device.PendingDestroys);

        var again = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8));
        Assert.Equal(GpuHandle.Index(texture.Value), GpuHandle.Index(again.Value));
        Assert.NotEqual(texture, again);
        Assert.True(device.IsValid(again));
    }

    // ------------------------------------------------------------------ pipelines

    private static PipelineDesc Pipe(GpuShader shader, VertexLayout? layout = null) => new(
        shader, layout ?? Layout, Primitive.Triangles, BlendState.Alpha, DepthState.Default, CullMode.Back, true, ColorMask.All,
        new TargetFormats(TextureFormat.Rgba8, Depth: TextureFormat.Depth24));

    [Fact]
    public void Pipelines_are_cached_by_value_and_die_with_their_shader()
    {
        using var device = new RecordingDevice();
        var shader = device.CreateShader(new ShaderDesc(Vs, Fs)).Shader;
        var equalLayout = new VertexLayout(new VertexStream(12, false, new VertexAttribute(0, VertexFormat.Float3)));
        var a = device.GetPipeline(Pipe(shader));
        Assert.Equal(a, device.GetPipeline(Pipe(shader, equalLayout))); // a different but equal layout instance
        var b = device.GetPipeline(Pipe(shader) with { Blend = BlendState.Additive });
        Assert.NotEqual(a, b);
        Assert.Equal(2, device.PipelineCount);

        device.Destroy(shader);
        Assert.False(device.IsValid(a));
        Assert.False(device.IsValid(b));
        Assert.Equal(0, device.PipelineCount);
    }

    [Fact]
    public void Pipeline_diff_applies_everything_after_invalidation_and_nothing_for_the_same_state()
    {
        var p = Pipe(new GpuShader(1));
        Assert.Equal(PipelineChanges.All, PipelineDiff.Compute(null, p));
        Assert.Equal(PipelineChanges.None, PipelineDiff.Compute(p, p));
        var equalLayout = new VertexLayout(new VertexStream(12, false, new VertexAttribute(0, VertexFormat.Float3)));
        Assert.Equal(PipelineChanges.None, PipelineDiff.Compute(p, p with { Layout = equalLayout }));
    }

    [Fact]
    public void Pipeline_diff_touches_only_the_state_that_changed()
    {
        var p = Pipe(new GpuShader(1));
        Assert.Equal(PipelineChanges.Program, PipelineDiff.Compute(p, p with { Shader = new GpuShader(2) }));
        Assert.Equal(PipelineChanges.BlendFunction, PipelineDiff.Compute(p, p with { Blend = BlendState.Additive }));
        Assert.Equal(PipelineChanges.BlendEnable, PipelineDiff.Compute(p, p with { Blend = BlendState.None }));
        Assert.Equal(PipelineChanges.CullFace, PipelineDiff.Compute(p, p with { Cull = CullMode.Front }));
        Assert.Equal(PipelineChanges.CullEnable, PipelineDiff.Compute(p, p with { Cull = CullMode.None }));
        Assert.Equal(PipelineChanges.FrontFace, PipelineDiff.Compute(p, p with { FrontCcw = false }));
        Assert.Equal(PipelineChanges.DepthWrite, PipelineDiff.Compute(p, p with { Depth = DepthState.ReadOnly }));
        Assert.Equal(PipelineChanges.DepthCompare, PipelineDiff.Compute(p, p with { Depth = p.Depth with { Compare = CompareOp.Less } }));
        Assert.Equal(PipelineChanges.ColorWrite, PipelineDiff.Compute(p, p with { ColorWrite = ColorMask.None }));
        Assert.Equal(PipelineChanges.Layout, PipelineDiff.Compute(p, p with { Layout = VertexLayout.Empty }));
        // Targets and sample count are validated, not GL state.
        Assert.Equal(PipelineChanges.None, PipelineDiff.Compute(p, p with { Targets = new TargetFormats(TextureFormat.Rgba16F) }));
    }

    [Fact]
    public void Pipeline_diff_ignores_state_that_does_not_apply_and_remembers_what_the_context_holds()
    {
        var alpha = Pipe(new GpuShader(1));
        var off = alpha with { Blend = BlendState.None, Depth = DepthState.None };
        // Turning blending and the depth test off leaves their function in the context...
        var applied = PipelineDiff.Merge(alpha, off, PipelineDiff.Compute(alpha, off));
        Assert.Equal(alpha.Blend with { Enabled = false }, applied.Blend);
        Assert.Equal(alpha.Depth.Compare, applied.Depth.Compare);
        // ...so turning them back on needs no function change.
        Assert.Equal(PipelineChanges.BlendEnable | PipelineChanges.DepthTest | PipelineChanges.DepthWrite, PipelineDiff.Compute(applied, alpha));
        // A blend function change while blending is off isn't applied (nothing to see), only once it is on again.
        Assert.Equal(PipelineChanges.None, PipelineDiff.Compute(applied, applied with { Blend = BlendState.Additive with { Enabled = false } }));
        Assert.Equal(PipelineChanges.BlendEnable | PipelineChanges.BlendFunction, PipelineDiff.Compute(applied, applied with { Blend = BlendState.Additive }));
    }

    // ------------------------------------------------------------------ transient ring

    [Fact]
    public void Transient_ring_aligns_and_grows_without_moving_earlier_slices()
    {
        var ring = new TransientRing(1024);
        var added = new List<int>();
        ring.ChunkAdded += (_, size) => added.Add(size);
        Assert.Equal((0, 0), ring.Allocate(10));
        Assert.Equal((0, 16), ring.Allocate(100));            // aligned to 16
        Assert.Equal((0, 256), ring.Allocate(8, alignment: 256));
        var (chunk, offset) = ring.Allocate(1000);            // doesn't fit: a new, bigger chunk
        Assert.Equal((1, 0), (chunk, offset));
        Assert.Equal(new[] { 2048 }, added);
        Assert.Equal(1024, ring.Chunk(0).Length);             // earlier slices stay where they were
        Assert.Equal((2, 0), ring.Allocate(5000));            // larger than double: sized for the request
        Assert.Equal(5120, added[1]);
    }

    [Fact]
    public void Transient_ring_settles_on_one_chunk_big_enough_for_the_frame()
    {
        var ring = new TransientRing(1024);
        for (var i = 0; i < 10; i++) ring.Allocate(300);
        Assert.True(ring.ChunkCount > 1);
        Assert.True(ring.Reset());                            // merged: the device recreates its GPU buffers
        Assert.Equal(1, ring.ChunkCount);
        Assert.Equal(8192, ring.Chunk(0).Length);             // 1024 + 2048 + 4096 rounded up to a power of two
        for (var i = 0; i < 10; i++) ring.Allocate(300);      // the same frame again fits in one chunk
        Assert.Equal(1, ring.ChunkCount);
        Assert.False(ring.Reset());
        Assert.Equal(0, ring.FrameBytes);
        Assert.True(ring.PeakBytes >= 3000);
    }

    [Fact]
    public void Transient_slices_on_the_recording_device_are_distinct_and_writable()
    {
        using var device = new RecordingDevice(new DeviceOptions(TransientRingBytes: 256));
        var cmd = device.BeginFrame(8, 8)!;
        var a = cmd.Transient(64, BufferUsage.Vertex, out var da);
        var b = cmd.Transient(300, BufferUsage.Vertex, out var db); // past the first chunk
        da.Fill(1);
        db.Fill(2);
        Assert.NotEqual(a.Buffer, b.Buffer);
        Assert.Equal(64, a.Size);
        Assert.True(device.Ring.Chunk(0).AsSpan(0, 64).IndexOfAnyExcept((byte)1) < 0);
        device.EndFrame(cmd);
        Assert.Equal(1, device.Ring.ChunkCount);
    }

    // ------------------------------------------------------------------ uniforms

    [Fact]
    public void Reflection_lays_out_a_std140_block_and_assigns_texture_units()
    {
        var r = GlslDeclarations.Reflect(Vs, Fs);
        var mvp = r.Members[r.Find("mvp")];
        var strength = r.Members[r.Find("strength")];
        var lights = r.Members[r.Find("lightDir")];
        var color = r.Members[r.Find("colDiffuse")];
        Assert.Equal((UniformType.Mat4, 0, 64), (mvp.Type, mvp.Offset, mvp.Size));
        Assert.Equal((UniformType.Float, 64), (strength.Type, strength.Offset));
        Assert.Equal((4, 80, 16), (lights.ArrayLength, lights.Offset, lights.Stride)); // #define'd length, 16-byte stride
        Assert.Equal(144, color.Offset);
        Assert.Equal(1, r.Members.Count(m => m.Name == "strength"));                   // shared by both stages
        Assert.Equal(0, r.BlockSize % 16);
        Assert.Equal(-1, r.Find("missing"));
        Assert.Equal(0, r.FindTexture("texture0"));
        Assert.Equal(14, r.FindTexture("shadowMap"));
        Assert.Equal(1, r.FindTexture("noise"));                                        // lowest free unit
        Assert.Contains(new VertexInput("vertexPosition", 0), r.Inputs);
        Assert.Contains(new VertexInput("vertexTexCoord", AttributeLocations.TexCoord), r.Inputs);
    }

    [Fact]
    public void Uniform_writer_marks_what_it_sets_and_stores_matrices_as_raylib_does()
    {
        var r = GlslDeclarations.Reflect(Vs, Fs);
        Span<byte> block = new byte[r.BlockSize];
        var w = new UniformWriter(new GpuShader(1), r, block);
        var translate = Matrix4x4.CreateTranslation(1, 2, 3);
        w.Set(r.Find("mvp"), translate);
        w.Set(r.Find("colDiffuse"), new Color(255, 0, 0, 255));
        w.SetArray(r.Find("lightDir"), [new Vector3(1, 2, 3), new Vector3(4, 5, 6)]);
        w.Set(-1, 5f); // a name the program doesn't have: ignored
        var done = w.Done();

        Assert.True(done.IsSet(r.Find("mvp")));
        Assert.False(done.IsSet(r.Find("strength")));
        // GLSL m[3] (the fourth column) is (M14, M24, M34, M44) = (0, 0, 0, 1): Raylib-cs's SetShaderValueMatrix order.
        Assert.Equal(1f, F(block, 12 * 4 + 12));
        Assert.Equal(1f, F(block, 3 * 4));   // M41 lands in column 0, row 3
        Assert.Equal(2f, F(block, 7 * 4));
        Assert.Equal(1f, F(block, r.Members[r.Find("colDiffuse")].Offset));
        var lights = r.Members[r.Find("lightDir")];
        Assert.Equal(4f, F(block, lights.Offset + lights.Stride));
        Assert.Throws<ArgumentException>(() => new UniformWriter(new GpuShader(1), r, new byte[r.BlockSize]).Set(r.Find("mode"), 1f));
    }

    private static float F(Span<byte> block, int offset) => BinaryPrimitives.ReadSingleLittleEndian(block[offset..]);

    // ------------------------------------------------------------------ validation

    /// <summary>A device with a shader, a pipeline for an RGBA8+depth target, the target, and a vertex buffer.</summary>
    private sealed class Scene : IDisposable
    {
        public RecordingDevice Device { get; } = new();
        public GpuShader Shader { get; }
        public GpuPipeline Pipeline { get; }
        public GpuTexture Color { get; }
        public GpuTexture Depth { get; }
        public GpuTexture Albedo { get; }
        public GpuBuffer Vertices { get; }
        public ICommandList Cmd { get; private set; } = null!;

        public Scene()
        {
            Shader = Device.CreateShader(new ShaderDesc(Vs, Fs)).Shader;
            Pipeline = Device.GetPipeline(Pipe(Shader));
            Color = Device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Rgba8, TextureUsage.RenderTarget | TextureUsage.Sampled));
            Depth = Device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Depth24, TextureUsage.RenderTarget | TextureUsage.Sampled));
            Albedo = Device.CreateTexture(new TextureDesc(16, 16, TextureFormat.Rgba8));
            Vertices = Device.CreateBuffer(new BufferDesc(1024, BufferUsage.Vertex));
            Begin();
        }

        public RenderPassDesc Pass => new(1, new ColorAttachment(Color, LoadOp.Clear), new DepthAttachment(Depth, LoadOp.Clear), Name: "scene");

        public void Begin() => Cmd = Device.BeginFrame(64, 64)!;

        public void End() => Device.EndFrame(Cmd);

        public void DrawWith(GpuPipeline? pipeline = null, GpuTexture? texture = null)
        {
            Cmd.BindPipeline(pipeline ?? Pipeline);
            Cmd.BindVertexBuffers(0, [new BufferSlice(Vertices, 0, 36)]);
            Cmd.BindTextures([new TextureBinding(0, texture ?? Albedo)]);
            Cmd.Draw(3);
        }

        public IReadOnlyList<GpuValidationError> Validate()
        {
            End();
            return Device.Validate();
        }

        public void Dispose() => Device.Dispose();
    }

    private static void AssertOnly(GpuRule rule, IReadOnlyList<GpuValidationError> errors)
    {
        Assert.NotEmpty(errors);
        Assert.All(errors, e => Assert.Equal(rule, e.Rule));
    }

    [Fact]
    public void A_legal_frame_validates_clean()
    {
        using var s = new Scene();
        s.Cmd.UpdateBuffer(s.Vertices, 0, new byte[36]);
        s.Cmd.UpdateTexture(s.Albedo, new TextureRegion(0, 0, 16, 16), new byte[16 * 16 * 4]);
        s.Cmd.BeginRenderPass(s.Pass);
        s.Cmd.SetViewport(new RectI(0, 0, 64, 64));
        s.Cmd.ClearRect(new RectI(0, 0, 8, 8), new Color(1, 2, 3, 255), 1f);
        s.DrawWith();
        var ring = s.Cmd.Transient(36, BufferUsage.Vertex, out _); // ring writes inside a pass are fine
        s.Cmd.BindVertexBuffers(0, [ring]);
        s.Cmd.Draw(3);
        s.Cmd.EndRenderPass();
        s.Cmd.Readback(s.Color, _ => { });
        Assert.Empty(s.Validate());
    }

    [Fact]
    public void Uploads_inside_a_pass_are_rejected()
    {
        using var s = new Scene();
        s.Cmd.BeginRenderPass(s.Pass);
        s.Cmd.UpdateBuffer(s.Vertices, 512, new byte[16]);
        s.Cmd.UpdateTexture(s.Albedo, new TextureRegion(0, 0, 1, 1), new byte[4]);
        s.Cmd.GenerateMipmaps(s.Albedo);
        s.Cmd.EndRenderPass();
        var errors = s.Validate();
        AssertOnly(GpuRule.UploadInsidePass, errors);
        Assert.Equal(3, errors.Count);
    }

    [Fact]
    public void A_buffer_created_with_data_inside_a_pass_is_rejected()
    {
        using var s = new Scene();
        s.Device.CreateBuffer(new BufferDesc(16, BufferUsage.Index, Name: "between passes"), new byte[16]); // fine: no pass open
        s.Cmd.BeginRenderPass(s.Pass);
        s.Device.CreateBuffer(new BufferDesc(16, BufferUsage.Vertex, Name: "empty")); // fine: no data to upload
        s.Device.CreateBuffer(new BufferDesc(16, BufferUsage.Index, Name: "mid-pass"), new byte[16]);
        s.Cmd.EndRenderPass();
        var error = Assert.Single(s.Validate());
        Assert.Equal(GpuRule.UploadInsidePass, error.Rule);
        Assert.Contains("mid-pass", error.Message);
    }

    [Fact]
    public void A_readback_or_copy_inside_a_pass_is_rejected()
    {
        using var s = new Scene();
        s.Cmd.BeginRenderPass(s.Pass);
        s.Cmd.Readback(default, _ => { });
        s.Cmd.CopyTexture(new TextureCopy(s.Albedo, s.Color, new RectI(0, 0, 4, 4)));
        s.Cmd.EndRenderPass();
        var errors = s.Validate();
        Assert.Equal(2, errors.Count(e => e.Rule == GpuRule.UploadInsidePass));
    }

    [Fact]
    public void A_buffer_region_written_after_it_was_read_this_frame_is_rejected()
    {
        using var s = new Scene();
        s.Cmd.UpdateBuffer(s.Vertices, 0, new byte[36]);
        s.Cmd.BeginRenderPass(s.Pass);
        s.DrawWith();
        s.Cmd.EndRenderPass();
        s.Cmd.UpdateBuffer(s.Vertices, 16, new byte[8]); // overlaps what the draw read
        var errors = s.Validate();
        AssertOnly(GpuRule.WriteAfterAccess, errors);
        Assert.Contains("read", errors[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_buffer_region_written_twice_in_a_frame_is_rejected_but_disjoint_or_next_frame_writes_are_fine()
    {
        using var s = new Scene();
        s.Cmd.UpdateBuffer(s.Vertices, 0, new byte[64]);
        s.Cmd.UpdateBuffer(s.Vertices, 64, new byte[64]);  // disjoint: fine
        s.End();
        s.Begin();
        s.Cmd.UpdateBuffer(s.Vertices, 0, new byte[64]);   // a new frame: fine
        s.Cmd.UpdateBuffer(s.Vertices, 32, new byte[64]);  // overlaps the write above
        var errors = s.Validate();
        AssertOnly(GpuRule.WriteAfterAccess, errors);
        Assert.Single(errors);
        Assert.Equal(1, errors[0].Frame);
    }

    [Fact]
    public void A_texture_uploaded_after_it_was_sampled_or_rendered_is_rejected_but_other_levels_are_fine()
    {
        using var s = new Scene();
        var mipped = s.Device.CreateTexture(new TextureDesc(16, 16, TextureFormat.Rgba8, MipLevels: 2));
        s.Cmd.UpdateTexture(mipped, new TextureRegion(0, 0, 16, 16), new byte[16 * 16 * 4]);
        s.Cmd.UpdateTexture(mipped, new TextureRegion(0, 0, 8, 8, MipLevel: 1), new byte[8 * 8 * 4]); // another level: fine
        s.Cmd.BeginRenderPass(s.Pass);
        s.DrawWith(texture: s.Albedo);
        s.Cmd.EndRenderPass();
        s.Cmd.UpdateTexture(s.Albedo, new TextureRegion(0, 0, 1, 1), new byte[4]);   // sampled above
        s.Cmd.UpdateTexture(s.Color, new TextureRegion(0, 0, 1, 1), new byte[4]);    // rendered above
        var errors = s.Validate();
        AssertOnly(GpuRule.WriteAfterAccess, errors);
        Assert.Equal(2, errors.Count);
    }

    [Fact]
    public void Sampling_an_attachment_of_the_current_pass_is_rejected()
    {
        using var s = new Scene();
        s.Cmd.BeginRenderPass(s.Pass);
        s.DrawWith(texture: s.Depth);       // the decal depth-copy case
        s.Cmd.EndRenderPass();
        AssertOnly(GpuRule.SampledWhileAttachment, s.Validate());

        using var legal = new Scene();
        legal.Cmd.BeginRenderPass(legal.Pass);
        legal.Cmd.EndRenderPass();
        var other = legal.Device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Rgba8, TextureUsage.RenderTarget));
        legal.Cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(other)));
        var pipeline = legal.Device.GetPipeline(Pipe(legal.Shader) with { Targets = new TargetFormats(TextureFormat.Rgba8) });
        legal.DrawWith(pipeline, texture: legal.Depth); // sampled in a later pass: fine
        legal.Cmd.EndRenderPass();
        Assert.Empty(legal.Validate());
    }

    [Fact]
    public void A_pipeline_whose_formats_differ_from_the_pass_is_rejected()
    {
        using var s = new Scene();
        var hdr = s.Device.GetPipeline(Pipe(s.Shader) with { Targets = new TargetFormats(TextureFormat.Rgba16F, Depth: TextureFormat.Depth24) });
        var msaa = s.Device.GetPipeline(Pipe(s.Shader) with { SampleCount = 4 });
        s.Cmd.BeginRenderPass(s.Pass);
        s.DrawWith(hdr);
        s.DrawWith(msaa);
        s.Cmd.EndRenderPass();
        s.Cmd.BeginRenderPass(RenderPassDesc.Swapchain());
        s.DrawWith(); // RGBA8 + Depth24: the swapchain's formats
        s.Cmd.EndRenderPass();
        var errors = s.Validate();
        AssertOnly(GpuRule.PipelineTargetMismatch, errors);
        Assert.Equal(2, errors.Count);
    }

    [Fact]
    public void Draws_clears_and_bindings_outside_a_pass_are_rejected()
    {
        using var s = new Scene();
        s.DrawWith();
        s.Cmd.ClearRect(new RectI(0, 0, 1, 1), null, 1f);
        s.Cmd.SetScissor(null);
        var errors = s.Validate();
        AssertOnly(GpuRule.OutsidePass, errors);
        Assert.Equal(6, errors.Count); // pipeline, vertex buffers, textures, draw, clear, scissor
    }

    [Fact]
    public void Bindings_do_not_carry_over_into_the_next_pass()
    {
        using var s = new Scene();
        s.Cmd.BeginRenderPass(s.Pass);
        s.DrawWith();
        s.Cmd.EndRenderPass();
        s.Cmd.BeginRenderPass(s.Pass with { Color0 = new ColorAttachment(s.Color), Depth = new DepthAttachment(s.Depth) });
        s.Cmd.Draw(3); // nothing bound in this pass
        s.Cmd.EndRenderPass();
        var errors = s.Validate();
        AssertOnly(GpuRule.InvalidHandle, errors);
        Assert.Contains("no pipeline", errors[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Stale_handles_are_rejected_as_they_are_recorded()
    {
        using var s = new Scene();
        s.Device.Destroy(s.Albedo);
        s.Cmd.BeginRenderPass(s.Pass);
        s.DrawWith(); // binds the destroyed texture
        s.Cmd.BindIndexBuffer(default, IndexFormat.UInt16);
        s.Cmd.EndRenderPass();
        var errors = s.Validate();
        Assert.Equal(2, errors.Count(e => e.Rule == GpuRule.InvalidHandle));
    }

    [Fact]
    public void Unbalanced_passes_are_rejected()
    {
        using var s = new Scene();
        s.Cmd.EndRenderPass();
        s.Cmd.BeginRenderPass(s.Pass);
        s.Cmd.BeginRenderPass(s.Pass);
        var errors = s.Validate(); // and the frame ends inside a pass
        AssertOnly(GpuRule.UnbalancedPass, errors);
        Assert.Equal(3, errors.Count);
    }

    [Fact]
    public void Readbacks_and_timestamps_arrive_at_the_end_of_the_frame()
    {
        using var device = new RecordingDevice();
        var target = device.CreateTexture(new TextureDesc(4, 2, TextureFormat.Rgba8, TextureUsage.RenderTarget));
        ImageData? image = null;
        var cmd = device.BeginFrame(8, 8)!;
        cmd.Readback(target, i => image = i);
        cmd.Timestamp(7);
        Assert.Null(image);
        Assert.True(device.CompletedTimestamps.IsEmpty);
        device.EndFrame(cmd);
        Assert.Equal((4, 2, 32), (image!.Width, image.Height, image.Pixels.Length));
        Assert.Equal(7, device.CompletedTimestamps[0].Query);
        Assert.Null(device.BeginFrame(0, 0)); // a minimized window: nothing to draw
    }

    // ------------------------------------------------------------------ wiring

    [Fact]
    public void The_runner_creates_the_device_with_the_window()
    {
        var backend = new NullBackend();
        var app = new App(new AppConfig { Name = "Device" });
        app.AddPlugin(new ClientPlugin(new WindowConfig { Backend = backend }));
        Assert.False(app.Resources.Contains<IGpuDevice>()); // not before the window exists
        IGpuDevice? seen = null;
        app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
        {
            seen = app.Resources.Get<IGpuDevice>();
            app.RequestExit();
        }));
        app.Run();
        Assert.Same(backend.Platform!.Device, seen);
        Assert.IsType<RecordingDevice>(seen);
    }
}

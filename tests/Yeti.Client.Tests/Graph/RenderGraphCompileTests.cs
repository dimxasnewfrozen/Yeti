using Yeti.Backend;
using static Yeti.Client.Tests.Graph.GraphTestKit;

namespace Yeti.Client.Tests.Graph;

/// <summary>
/// M23 A4 (D-077; docs/design/native-vulkan.md D5): the render graph's compiler, pure, with no device: culling and
/// order, the barriers it derives for each read/write pattern (render→sample, compute→graphics, write-after-read,
/// write-after-write, MRT, read-only depth), transient pooling and aliasing by lifetime, compute splitting on the
/// portable tier, timestamp bracketing, clear folding into load operations, v1 island boundaries, and every
/// declaration rule the validator enforces.
/// </summary>
public class RenderGraphCompileTests
{
    private static readonly GpuTexture OutHandle = new(GpuHandle.Pack(1, 1));
    private static readonly GpuTexture SecondHandle = new(GpuHandle.Pack(2, 1));
    private static readonly GpuBuffer BufferHandle = new(GpuHandle.Pack(3, 1));

    private static readonly Action<GraphContext, object?> Nothing = static (_, _) => { };

    [Fact]
    public void Passes_that_reach_an_import_live_in_declaration_order_and_the_rest_are_culled()
    {
        var g = new RenderGraph();
        var scene = g.CreateTexture(Target("scene"));
        var orphan = g.CreateTexture(Target("orphan"));
        var output = g.Import(OutHandle, Target("out"));
        var draw = g.AddRenderPass("draw", Nothing).Color(scene, LoadOp.Clear).Index;
        var unread = g.AddRenderPass("unread", Nothing).Color(orphan, LoadOp.Clear).Index;
        var post = g.AddRenderPass("post", Nothing).Color(output, LoadOp.DontCare).Read(scene).Index;

        Assert.True(g.Compile(Full), string.Join("; ", g.Errors));

        Assert.True(g.IsLive(draw));
        Assert.False(g.IsLive(unread));
        Assert.True(g.IsLive(post));
        Assert.Equal(1, g.CulledPasses);
        Assert.True(g.TimestampOf(draw) < g.TimestampOf(post)); // declaration order is execution order
        Assert.Equal(-1, g.TimestampOf(unread));
    }

    [Fact]
    public void A_whole_overwrite_makes_the_earlier_writer_dead()
    {
        var g = new RenderGraph();
        var scene = g.CreateTexture(Target("scene"));
        var output = g.Import(OutHandle, Target("out"));
        var first = g.AddRenderPass("first", Nothing).Color(scene, LoadOp.Clear).Index;
        var second = g.AddRenderPass("second", Nothing).Color(scene, LoadOp.Clear).Index;
        var keep = g.AddRenderPass("loads", Nothing).Color(scene, LoadOp.Load).Index; // reads what second wrote
        g.AddRenderPass("post", Nothing).Color(output, LoadOp.DontCare).Read(scene);

        Assert.True(g.Compile(Full));

        Assert.False(g.IsLive(first));
        Assert.True(g.IsLive(second));
        Assert.True(g.IsLive(keep));
    }

    [Fact]
    public void Rendering_then_sampling_moves_the_target_to_shader_read_after_its_writes()
    {
        var g = new RenderGraph();
        var scene = g.CreateTexture(Target("scene"));
        var output = g.Import(OutHandle, Target("out"));
        var draw = g.AddRenderPass("draw", Nothing).Color(scene, LoadOp.Clear).Index;
        var post = g.AddRenderPass("post", Nothing).Color(output, LoadOp.DontCare).Read(scene).Index;
        Assert.True(g.Compile(Full));
        var physical = g.PhysicalOf(scene);

        var first = Assert.Single(g.On(draw, physical));
        Assert.Equal(GraphLayout.Undefined, first.From); // a transient starts undefined
        Assert.Equal(GraphLayout.ColorAttachment, first.To);

        var b = Assert.Single(g.On(post, physical));
        Assert.Equal((GraphLayout.ColorAttachment, GraphLayout.ShaderReadOnly), (b.From, b.To));
        Assert.Equal(GraphStage.ColorAttachmentOutput, b.SrcStage);
        Assert.Equal(GraphAccess.ColorAttachmentWrite, b.SrcAccess);
        Assert.Equal(GraphStage.VertexShader | GraphStage.FragmentShader, b.DstStage);
        Assert.Equal(GraphAccess.ShaderSampledRead, b.DstAccess);
    }

    [Fact]
    public void One_read_barrier_covers_every_reader_up_to_the_next_write()
    {
        var g = new RenderGraph();
        var scene = g.CreateTexture(Target("scene"));
        var output = g.Import(OutHandle, Target("out"));
        var values = g.Import(BufferHandle, new BufferDesc(256, BufferUsage.Storage), "values");
        g.AddRenderPass("draw", Nothing).Color(scene, LoadOp.Clear);
        var post = g.AddRenderPass("post", Nothing).Color(output, LoadOp.DontCare).Read(scene).Index;
        var measure = g.AddComputePass("measure", Nothing).Read(scene).Write(values, 0).Index;
        Assert.True(g.Compile(Full));
        var physical = g.PhysicalOf(scene);

        var b = Assert.Single(g.On(post, physical));
        Assert.Equal(GraphStage.VertexShader | GraphStage.FragmentShader | GraphStage.ComputeShader, b.DstStage);
        Assert.Empty(g.On(measure, physical));
    }

    [Fact]
    public void Compute_writes_reach_vertex_and_indirect_reads_through_one_buffer_barrier()
    {
        var g = new RenderGraph();
        var particles = g.Import(BufferHandle, new BufferDesc(1024, BufferUsage.Storage | BufferUsage.Vertex | BufferUsage.Indirect), "particles");
        var output = g.Import(OutHandle, Target("out"));
        var simulate = g.AddComputePass("simulate", Nothing).Write(particles, 0).Index;
        var draw = g.AddRenderPass("draw", Nothing).Color(output, LoadOp.Clear).Read(particles, GraphUsage.Vertex).Read(particles, GraphUsage.Indirect).Index;
        Assert.True(g.Compile(Full));
        var physical = g.PhysicalOf(particles);

        // The import's earlier readers (anywhere) must finish before the compute pass writes.
        var war = Assert.Single(g.On(simulate, physical));
        Assert.True(war.IsBuffer);
        Assert.Equal(GraphStage.AllCommands, war.SrcStage);
        Assert.Equal(GraphStage.ComputeShader, war.DstStage);

        var raw = Assert.Single(g.On(draw, physical));
        Assert.True(raw.IsBuffer);
        Assert.Equal(GraphStage.ComputeShader, raw.SrcStage);
        Assert.Equal(GraphAccess.ShaderStorageWrite, raw.SrcAccess);
        Assert.Equal(GraphStage.VertexInput | GraphStage.DrawIndirect, raw.DstStage);
        Assert.Equal(GraphAccess.VertexAttributeRead | GraphAccess.IndirectRead, raw.DstAccess);

        // And the write is made visible to everything after the graph (chained through its readers).
        var final = Assert.Single(g.FinalBarriers.ToArray(), f => f.Resource == physical);
        Assert.Equal((GraphStage.VertexInput | GraphStage.DrawIndirect, GraphStage.AllCommands), (final.SrcStage, final.DstStage));
    }

    [Fact]
    public void Writing_after_reading_waits_for_the_readers_and_writing_after_writing_makes_the_first_available()
    {
        var g = new RenderGraph();
        var values = g.Import(BufferHandle, new BufferDesc(256, BufferUsage.Storage), "values");
        var output = g.Import(OutHandle, Target("out"));
        g.AddComputePass("first", Nothing).Write(values, 0);
        var second = g.AddComputePass("second", Nothing).Write(values, 0).Index;
        var sample = g.AddRenderPass("sample", Nothing).Color(output, LoadOp.Clear).Read(values, GraphUsage.StorageRead).Index;
        var overwrite = g.AddComputePass("overwrite", Nothing).Write(values, 0).Index;
        Assert.True(g.Compile(Full));
        var physical = g.PhysicalOf(values);

        var waw = Assert.Single(g.On(second, physical));
        Assert.Equal((GraphStage.ComputeShader, GraphAccess.ShaderStorageWrite), (waw.SrcStage, waw.SrcAccess));
        Assert.Equal(GraphStage.ComputeShader, waw.DstStage);

        Assert.Single(g.On(sample, physical)); // read after write
        var war = Assert.Single(g.On(overwrite, physical));
        Assert.Equal(GraphStage.VertexShader | GraphStage.FragmentShader, war.SrcStage); // the sample pass's reads
        Assert.Equal(GraphAccess.None, war.SrcAccess); // nothing to make available: only an execution dependency
    }

    [Fact]
    public void Sampling_then_rendering_into_a_target_transitions_after_the_reads()
    {
        var g = new RenderGraph();
        var history = g.CreateTexture(Target("history"));
        var output = g.Import(OutHandle, Target("out"));
        var second = g.Import(SecondHandle, Target("second"));
        g.AddRenderPass("draw", Nothing).Color(history, LoadOp.Clear);
        g.AddRenderPass("resolve", Nothing).Color(output, LoadOp.Clear).Read(history);
        var write = g.AddRenderPass("write history", Nothing).Color(history, LoadOp.DontCare).Index;
        g.AddRenderPass("use it", Nothing).Color(second, LoadOp.Clear).Read(history);
        Assert.True(g.Compile(Full));

        var b = Assert.Single(g.On(write, g.PhysicalOf(history)));
        Assert.Equal((GraphLayout.ShaderReadOnly, GraphLayout.ColorAttachment), (b.From, b.To));
        Assert.Equal(GraphStage.VertexShader | GraphStage.FragmentShader, b.SrcStage);
        Assert.Equal(GraphAccess.None, b.SrcAccess);
        Assert.Equal(GraphStage.ColorAttachmentOutput, b.DstStage);
    }

    [Fact]
    public void Each_target_of_a_multiple_render_target_pass_gets_its_own_transition()
    {
        var g = new RenderGraph();
        var color = g.Import(OutHandle, Target("color"));
        var motion = g.Import(SecondHandle, Target("motion", format: TextureFormat.Rg16F));
        var pass = g.AddRenderPass("gbuffer", Nothing).Color(color, LoadOp.Clear).Color(motion, LoadOp.Clear).Index;
        Assert.True(g.Compile(Full));

        foreach (var target in (GraphTexture[])[color, motion])
        {
            var b = Assert.Single(g.On(pass, g.PhysicalOf(target)));
            Assert.Equal((GraphLayout.ShaderReadOnly, GraphLayout.ColorAttachment), (b.From, b.To));
        }
        Assert.Equal(2, g.FinalBarriers.Length); // both back to rest
    }

    [Fact]
    public void A_read_only_depth_attachment_that_is_also_sampled_uses_the_depth_read_only_layout()
    {
        var g = new RenderGraph();
        var depth = g.CreateTexture(DepthTarget("depth"));
        var output = g.Import(OutHandle, Target("out"));
        g.AddRenderPass("prepass", Nothing).Depth(depth, LoadOp.Clear, StoreOp.Store, 0f);
        var decals = g.AddRenderPass("decals", Nothing).Color(output, LoadOp.Clear).DepthReadOnly(depth).Read(depth).Index;
        Assert.True(g.Compile(Full), string.Join("; ", g.Errors));

        var b = Assert.Single(g.On(decals, g.PhysicalOf(depth)));
        Assert.Equal((GraphLayout.DepthAttachment, GraphLayout.DepthReadOnly), (b.From, b.To));
        Assert.Equal(GraphStage.EarlyFragmentTests | GraphStage.LateFragmentTests, b.SrcStage);
        Assert.True((b.DstStage & GraphStage.FragmentShader) != 0 && (b.DstStage & GraphStage.EarlyFragmentTests) != 0);
        Assert.Equal(GraphAccess.DepthStencilRead | GraphAccess.ShaderSampledRead, b.DstAccess);
    }

    [Fact]
    public void A_sampled_read_only_depth_attachment_is_unsupported_on_the_portable_tier()
    {
        var g = new RenderGraph();
        var depth = g.Import(SecondHandle, DepthTarget("depth"));
        var output = g.Import(OutHandle, Target("out"));
        g.AddRenderPass("decals", Nothing).Color(output, LoadOp.Clear).DepthReadOnly(depth).Read(depth);

        Assert.False(g.Compile(Portable));
        Assert.True(g.Has(GraphRule.UnsupportedOnTier));
        Assert.True(g.Compile(Full));
    }

    [Fact]
    public void Transients_of_one_description_share_a_texture_when_their_lifetimes_do_not_overlap()
    {
        var g = new RenderGraph();
        var a = g.CreateTexture(Target("a"));
        var b = g.CreateTexture(Target("b"));
        var c = g.CreateTexture(Target("c"));
        var small = g.CreateTexture(Target("small", size: 32));
        var output = g.Import(OutHandle, Target("out"));
        g.AddRenderPass("a", Nothing).Color(a, LoadOp.Clear);
        g.AddRenderPass("b from a", Nothing).Color(b, LoadOp.Clear).Read(a); // a ends here, b starts: they overlap
        var reuse = g.AddRenderPass("c from b", Nothing).Color(c, LoadOp.Clear).Read(b).Index; // c starts after a ended
        g.AddRenderPass("small from c", Nothing).Color(small, LoadOp.Clear).Read(c);
        g.AddRenderPass("out", Nothing).Color(output, LoadOp.Clear).Read(small);
        Assert.True(g.Compile(Full));

        Assert.NotEqual(g.PhysicalOf(a), g.PhysicalOf(b));
        Assert.Equal(g.PhysicalOf(a), g.PhysicalOf(c));
        Assert.NotEqual(g.PhysicalOf(a), g.PhysicalOf(small)); // another description
        Assert.Equal(1, g.AliasedTransients);
        Assert.Equal(3, g.PoolSize);

        // c takes the texture over from undefined, after a's last readers.
        var takeover = Assert.Single(g.On(reuse, g.PhysicalOf(c)));
        Assert.Equal((GraphLayout.Undefined, GraphLayout.ColorAttachment), (takeover.From, takeover.To));
        Assert.Equal(GraphStage.VertexShader | GraphStage.FragmentShader, takeover.SrcStage);

        // The pool persists: the next frame's identical graph creates nothing new.
        Assert.True(g.Compile(Full));
        Assert.Equal(3, g.PoolSize);
    }

    [Fact]
    public void Transients_get_the_usage_their_declarations_need()
    {
        var g = new RenderGraph();
        var scene = g.CreateTexture(new TextureDesc(64, 64, TextureFormat.Rgba16F, TextureUsage.None, Name: "scene"));
        var volume = g.CreateTexture(new TextureDesc(64, 64, TextureFormat.Rgba16F, TextureUsage.None, Name: "volume"));
        var particles = g.CreateBuffer(4096, "particles");
        var output = g.Import(OutHandle, Target("out"));
        g.AddComputePass("simulate", Nothing).Write(particles, 0).Write(volume, 0);
        g.AddRenderPass("draw", Nothing).Color(scene, LoadOp.Clear).Read(particles, GraphUsage.Vertex).Read(volume);
        g.AddRenderPass("post", Nothing).Color(output, LoadOp.Clear).Read(scene);
        Assert.True(g.Compile(Full));

        Assert.Equal(TextureUsage.Sampled | TextureUsage.RenderTarget, g.UsageOf(scene));
        Assert.Equal(TextureUsage.Sampled | TextureUsage.Storage, g.UsageOf(volume));
        Assert.Equal(BufferUsage.Storage | BufferUsage.Vertex, g.UsageOf(particles));
    }

    [Fact]
    public void The_portable_tier_records_no_barriers_and_orders_dependent_dispatches_by_splitting()
    {
        var g = new RenderGraph();
        var values = g.Import(BufferHandle, new BufferDesc(256, BufferUsage.Storage), "values");
        var other = g.Import(new GpuBuffer(GpuHandle.Pack(9, 1)), new BufferDesc(256, BufferUsage.Storage), "other");
        var dependent = g.AddComputePass("dependent", Nothing).Write(values, 0).Index;
        var independent = g.AddComputePass("independent", Nothing).Write(other, 0).IndependentDispatches().Index;

        Assert.True(g.Compile(Portable));
        Assert.True(g.AllBarriers.IsEmpty);
        Assert.True(g.HasDependentDispatches(dependent));
        Assert.False(g.HasDependentDispatches(independent));
    }

    [Fact]
    public void Compute_passes_are_skipped_with_a_warning_where_the_device_has_no_compute()
    {
        var g = new RenderGraph();
        var values = g.Import(BufferHandle, new BufferDesc(256, BufferUsage.Storage), "values");
        var pass = g.AddComputePass("simulate", Nothing).Write(values, 0).Index;

        Assert.True(g.Compile(Gl)); // a warning, not an error
        Assert.False(g.IsLive(pass));
        Assert.True(g.Has(GraphRule.UnsupportedOnTier));
        Assert.True(g.Errors[0].IsWarning);
    }

    [Fact]
    public void Every_live_pass_is_bracketed_by_two_timestamps_up_to_the_capacity()
    {
        var g = new RenderGraph(timestampBase: 1000);
        var output = g.Import(OutHandle, Target("out"));
        var passes = new int[5];
        for (var i = 0; i < passes.Length; i++) passes[i] = g.AddRenderPass($"pass {i}", Nothing).Color(output).Index;

        Assert.True(g.Compile(Full with { TimestampsPerFrame = 6 }));
        Assert.Equal([1000, 1002, 1004, -1, -1], Array.ConvertAll(passes, g.TimestampOf));
        Assert.Equal(2, g.TimestampOverflow);

        Assert.True(g.Compile(Full with { Features = Full.Features & ~GpuFeatures2.Timestamps }));
        Assert.All(passes, p => Assert.Equal(-1, g.TimestampOf(p)));
    }

    [Fact]
    public void A_clear_folds_into_the_next_pass_that_loads_the_target()
    {
        var g = new RenderGraph();
        var scene = g.CreateTexture(Target("scene"));
        var depth = g.CreateTexture(DepthTarget("depth"));
        var output = g.Import(OutHandle, Target("out"));
        g.AddClear("clear scene", scene, new Color(1, 2, 3, 255));
        g.AddClear("clear depth", depth, 0f);
        var draw = g.AddRenderPass("draw", Nothing).Color(scene).Depth(depth).Index;
        g.AddRenderPass("post", Nothing).Color(output, LoadOp.DontCare).Read(scene);

        Assert.True(g.Compile(Full), string.Join("; ", g.Errors));
        Assert.Equal(2, g.FoldedClears);
        Assert.Equal(LoadOp.Clear, g.LoadOf(draw, scene));
        Assert.Equal(LoadOp.Clear, g.LoadOf(draw, depth));
        Assert.False(g.IsLive(0));
        Assert.False(g.IsLive(1));

        // The device gets the clear value with the folded load operation.
        var device = new RecordingDevice2(new RecordingDevice());
        device.Recording.BeginFrame(64, 64);
        g.Execute(device);
        Assert.Contains("render draw 1 Clear depth Clear 64x64", device.Log);
    }

    [Fact]
    public void A_clear_the_next_pass_only_samples_runs_as_its_own_pass()
    {
        var g = new RenderGraph();
        var mask = g.Import(SecondHandle, Target("mask"));
        var output = g.Import(OutHandle, Target("out"));
        var clear = g.AddRenderPass("clear-like", Nothing).Index; // placeholder index 0
        g.AddClear("clear mask", mask, new Color(0, 0, 0, 0));
        g.AddRenderPass("post", Nothing).Color(output, LoadOp.Clear).Read(mask);

        Assert.True(g.Compile(Full));
        Assert.Equal(0, g.FoldedClears);
        Assert.False(g.IsLive(clear)); // writes nothing
        Assert.True(g.IsLive(1)); // the clear writes an import
        var b = Assert.Single(g.On(2, g.PhysicalOf(mask)));
        Assert.Equal((GraphLayout.ColorAttachment, GraphLayout.ShaderReadOnly), (b.From, b.To));
    }

    [Fact]
    public void An_island_gets_everything_at_rest_and_the_graph_assumes_nothing_of_it()
    {
        var g = new RenderGraph();
        var scene = g.CreateTexture(Target("scene"));
        var output = g.Import(OutHandle, Target("out"));
        g.AddRenderPass("draw", Nothing).Color(scene, LoadOp.Clear);
        var island = g.AddIsland("v1 overlay", Nothing).Reads(scene).Writes(output).Index;
        var after = g.AddRenderPass("after", Nothing).Color(output, LoadOp.Load).Read(scene).Index;
        Assert.True(g.Compile(Full));

        // Before the island: the transient goes back to its resting layout, its writes visible to everything.
        var export = Assert.Single(g.On(island, g.PhysicalOf(scene)));
        Assert.Equal((GraphLayout.ColorAttachment, GraphLayout.ShaderReadOnly), (export.From, export.To));
        Assert.Equal((GraphStage.AllCommands, GraphAccess.MemoryRead | GraphAccess.MemoryWrite), (export.DstStage, export.DstAccess));

        // After it: sampling the transient (in its resting layout) needs nothing; loading the island's target waits for it.
        Assert.Empty(g.On(after, g.PhysicalOf(scene)));
        var load = Assert.Single(g.On(after, g.PhysicalOf(output)));
        Assert.Equal((GraphLayout.ShaderReadOnly, GraphLayout.ColorAttachment), (load.From, load.To));
        Assert.Equal(GraphStage.AllCommands, load.SrcStage);
    }

    [Fact]
    public void Islands_are_never_culled_and_keep_their_inputs_alive()
    {
        var g = new RenderGraph();
        var scene = g.CreateTexture(Target("scene"));
        var draw = g.AddRenderPass("draw", Nothing).Color(scene, LoadOp.Clear).Index;
        var island = g.AddIsland("v1 debug", Nothing).Reads(scene).Index;

        Assert.True(g.Compile(Full));
        Assert.True(g.IsLive(island));
        Assert.True(g.IsLive(draw));
    }

    [Fact]
    public void Imports_end_at_rest_and_a_presented_import_is_handed_to_presentation()
    {
        var g = new RenderGraph();
        var back = g.Import(SecondHandle, Target("back buffer"));
        var window = g.Import(OutHandle, new TextureDesc(64, 64, TextureFormat.Rgba8, TextureUsage.RenderTarget, Name: "swapchain"), "swapchain",
            ImportFlags.Discard | ImportFlags.Present);
        var present = g.AddCopyPass("present", Nothing).CopyFrom(back).CopyTo(window).Index;
        Assert.True(g.Compile(Full));

        var enter = Assert.Single(g.On(present, g.PhysicalOf(window)));
        Assert.Equal((GraphLayout.Undefined, GraphLayout.TransferDestination), (enter.From, enter.To));
        var source = Assert.Single(g.On(present, g.PhysicalOf(back)));
        Assert.Equal((GraphLayout.ShaderReadOnly, GraphLayout.TransferSource), (source.From, source.To));

        var finals = g.FinalBarriers.ToArray();
        var handed = Assert.Single(finals, f => f.Resource == g.PhysicalOf(window));
        Assert.Equal((GraphLayout.TransferDestination, GraphLayout.Present), (handed.From, handed.To));
        Assert.Equal((GraphStage.None, GraphAccess.None), (handed.DstStage, handed.DstAccess));
        var rest = Assert.Single(finals, f => f.Resource == g.PhysicalOf(back));
        Assert.Equal((GraphLayout.TransferSource, GraphLayout.ShaderReadOnly), (rest.From, rest.To));
    }

    [Fact]
    public void Storage_textures_stay_in_the_general_layout()
    {
        var g = new RenderGraph();
        var volume = g.Import(SecondHandle, new TextureDesc(16, 16, TextureFormat.Rgba16F, TextureUsage.Storage, Name: "volume"));
        var output = g.Import(OutHandle, Target("out"));
        g.AddComputePass("integrate", Nothing).Write(volume, 0);
        var read = g.AddRenderPass("fog", Nothing).Color(output, LoadOp.Clear).Read(volume, GraphUsage.StorageRead).Index;
        Assert.True(g.Compile(Full));

        foreach (var b in g.AllBarriers)
            if (b.Resource == g.PhysicalOf(volume)) Assert.Equal((GraphLayout.General, GraphLayout.General), (b.From, b.To));
        var raw = Assert.Single(g.On(read, g.PhysicalOf(volume)));
        Assert.Equal(GraphAccess.ShaderStorageWrite, raw.SrcAccess);
    }

    // ------------------------------------------------------------------ the validator

    [Fact]
    public void Declarations_that_make_no_sense_are_errors()
    {
        var g = new RenderGraph();
        var output = g.Import(OutHandle, Target("out"));
        var values = g.Import(BufferHandle, new BufferDesc(256, BufferUsage.Storage), "values");
        g.AddComputePass("attachment in compute", Nothing).Color(output, LoadOp.Clear);
        var image = g.Import(new GpuTexture(GpuHandle.Pack(9, 1)), new TextureDesc(64, 64, TextureFormat.R32F, TextureUsage.Storage), "image");
        g.AddRenderPass("storage write in render", Nothing).Color(output, LoadOp.Clear).Write(image, 0);
        // M23b B0: a render pass's shaders may write a storage buffer (the meshlet task stage's visibility).
        g.AddRenderPass("buffer write in render", Nothing).Color(output, LoadOp.Load).Write(values, 0);
        g.AddRenderPass("vertex texture", Nothing).Color(output, LoadOp.Clear).Read(output, GraphUsage.Vertex);

        Assert.False(g.Compile(Full));
        Assert.Equal(3, g.Errors.Count(e => e.Rule == GraphRule.InvalidDeclaration));
        Assert.True(g.Has(GraphRule.ReadWriteConflict)); // the vertex "read" of the pass's own attachment
    }

    [Fact]
    public void Declaring_for_an_earlier_pass_after_adding_another_throws()
    {
        var g = new RenderGraph();
        var output = g.Import(OutHandle, Target("out"));
        var first = g.AddRenderPass("first", Nothing);
        g.AddRenderPass("second", Nothing);

        Assert.Throws<InvalidOperationException>(() => first.Color(output));
    }

    [Fact]
    public void Reading_a_transient_nothing_wrote_is_an_error()
    {
        var g = new RenderGraph();
        var never = g.CreateTexture(Target("never"));
        var loaded = g.CreateTexture(Target("loaded"));
        var output = g.Import(OutHandle, Target("out"));
        g.AddRenderPass("reads", Nothing).Color(output, LoadOp.Clear).Read(never);
        g.AddRenderPass("loads", Nothing).Color(loaded, LoadOp.Load).NeverCull();

        Assert.False(g.Compile(Full));
        Assert.Equal(2, g.Errors.Count(e => e.Rule == GraphRule.ReadBeforeWrite));
        Assert.Throws<InvalidOperationException>(() => g.Execute(new RecordingDevice2(new RecordingDevice())));
    }

    [Fact]
    public void Reading_and_writing_one_texture_in_a_pass_is_a_feedback_loop()
    {
        var g = new RenderGraph();
        var output = g.Import(OutHandle, Target("out"));
        g.AddRenderPass("feedback", Nothing).Color(output, LoadOp.Load).Read(output);

        Assert.False(g.Compile(Full));
        Assert.True(g.Has(GraphRule.ReadWriteConflict));
    }

    [Fact]
    public void Writing_a_read_only_import_is_an_error()
    {
        var g = new RenderGraph();
        var atlas = g.Import(OutHandle, Target("ibl atlas"), flags: ImportFlags.ReadOnly);
        g.AddRenderPass("overwrites", Nothing).Color(atlas, LoadOp.Clear);

        Assert.False(g.Compile(Full));
        Assert.True(g.Has(GraphRule.WriteToReadOnly));
    }

    [Fact]
    public void Attachments_must_agree_in_size_and_samples_and_resolve_into_one_sample()
    {
        var g = new RenderGraph();
        var color = g.CreateTexture(Target("color", samples: 4));
        var depth = g.CreateTexture(DepthTarget("depth", size: 32));
        var resolve = g.CreateTexture(Target("resolve", samples: 4));
        g.AddRenderPass("mismatch", Nothing).Color(color, LoadOp.Clear, StoreOp.Store, default, resolve).Depth(depth, LoadOp.Clear).NeverCull();

        Assert.False(g.Compile(Full));
        Assert.Equal(2, g.Errors.Count(e => e.Rule == GraphRule.AttachmentMismatch));
    }

    [Fact]
    public void An_unused_transient_is_only_a_warning()
    {
        var g = new RenderGraph();
        g.CreateTexture(Target("forgotten"));
        var output = g.Import(OutHandle, Target("out"));
        g.AddRenderPass("draw", Nothing).Color(output, LoadOp.Clear);

        Assert.True(g.Compile(Full));
        var warning = Assert.Single(g.Errors);
        Assert.Equal(GraphRule.UnusedResource, warning.Rule);
        Assert.True(warning.IsWarning);
    }

    [Fact]
    public void A_written_buffer_read_two_ways_in_graphics_breaks_sdl_gpus_one_consumer_rule_on_the_portable_tier_only()
    {
        var g = new RenderGraph();
        var particles = g.Import(BufferHandle, new BufferDesc(1024, BufferUsage.Storage | BufferUsage.Vertex | BufferUsage.Indirect), "particles");
        var output = g.Import(OutHandle, Target("out"));
        g.AddComputePass("simulate", Nothing).Write(particles, 0);
        g.AddRenderPass("draw", Nothing).Color(output, LoadOp.Clear).Read(particles, GraphUsage.Vertex).Read(particles, GraphUsage.Indirect);

        Assert.False(g.Compile(Portable));
        Assert.True(g.Has(GraphRule.SecondConsumer));
        Assert.True(g.Compile(Full));
    }

    // ------------------------------------------------------------------ rule 7

    private static readonly Action<GraphContext, object?> StaticBody = static (_, _) => { };

    private static void Declare(RenderGraph g)
    {
        g.Reset();
        var scene = g.CreateTexture(Target("scene"));
        var bloom = g.CreateTexture(Target("bloom", size: 32));
        var depth = g.CreateTexture(DepthTarget("depth"));
        var output = g.Import(OutHandle, Target("out"));
        var values = g.Import(BufferHandle, new BufferDesc(256, BufferUsage.Storage | BufferUsage.Vertex), "values");
        g.AddClear("clear", scene, default(Color));
        g.AddComputePass("simulate", StaticBody).Write(values, 0);
        g.AddRenderPass("scene", StaticBody).Color(scene).Depth(depth, LoadOp.Clear, StoreOp.DontCare, 0f).Read(values, GraphUsage.Vertex);
        g.AddRenderPass("bloom", StaticBody).Color(bloom, LoadOp.DontCare).Read(scene);
        g.AddIsland("v1 overlay", StaticBody).Reads(bloom).Writes(output);
        g.AddRenderPass("composite", StaticBody).Color(output).Read(scene).Read(bloom);
    }

    [Fact]
    public void A_steady_frame_declares_and_compiles_without_allocating()
    {
        var g = new RenderGraph();
        for (var i = 0; i < 3; i++)
        {
            Declare(g);
            Assert.True(g.Compile(Full), string.Join("; ", g.Errors));
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        Declare(g);
        g.Compile(Full);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }
}

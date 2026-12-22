using Yeti.Backend;

namespace Yeti.Client.Tests.Graph;

/// <summary>
/// M23b B4 (D-077): variable-rate shading in contract v2. The render graph declares a pass's shading-rate image as a read
/// in its own layout with a barrier into it (and back to rest), refuses it without VRS, in another pass kind or in another
/// format; the frame recorder attaches a recorded pass's image on the full tier and records draws' rates there only; the
/// rate encoding and the combiner fallbacks.
/// </summary>
public class ShadingRateGraphTests
{
    private static TextureDesc Rates(int tiles = 4, TextureFormat format = TextureFormat.R8Uint) =>
        new(tiles, tiles, format, TextureUsage.Storage | TextureUsage.ShadingRate, Name: "rates");

    [Fact]
    public void Rates_use_vulkans_encoding()
    {
        Assert.Equal((2, 2), ShadingRate.Rate2x2.Size());
        Assert.Equal((4, 2), ShadingRate.Rate4x2.Size());
        Assert.Equal((1, 2), ShadingRate.Rate1x2.Size());
        Assert.Equal(ShadingRate.Rate4x4, ShadingRates.FromLog2(2, 2));
        Assert.Equal(ShadingRate.Rate2x1, ShadingRates.FromLog2(1, 0));
        Assert.Equal(ShadingRate.Rate4x4, ShadingRates.FromLog2(5, 9)); // clamped
        Assert.Equal((2, 4), ShadingRate.Rate2x4.Size());
        Assert.True(ShadingRateSet.All.Contains(ShadingRate.Rate4x4));
        Assert.False((ShadingRateSet.Rate1x1 | ShadingRateSet.Rate2x2).Contains(ShadingRate.Rate4x4));
    }

    [Theory]
    [InlineData(3, true, true, 3)] // Max
    [InlineData(3, true, false, 1)] // Max without MIN/MAX: Replace
    [InlineData(2, true, false, 1)] // Min likewise
    [InlineData(3, false, true, 0)] // no image: Keep
    [InlineData(1, false, true, 0)]
    [InlineData(0, true, false, 0)]
    public void Combiners_fall_back_without_an_image_or_min_max(int wanted, bool image, bool minMax, int expected) =>
        Assert.Equal((ShadingRateCombiner)expected, ShadingRates.Effective((ShadingRateCombiner)wanted, image, minMax));

    [Fact]
    public void A_render_pass_reads_its_shading_rate_image_in_the_shading_rate_layout()
    {
        var v1 = new RecordingDevice();
        var v2 = new RecordingDevice2(v1) { Caps2 = GraphTestKit.FullVrs };
        var color = v1.CreateTexture(GraphTestKit.Target("scene"));
        var depth = v1.CreateTexture(GraphTestKit.DepthTarget("depth"));
        var rates = v1.CreateTexture(Rates());
        var graph = new RenderGraph();
        var r = graph.Import(rates, v1.Describe(rates), "rates");
        graph.AddComputePass("build rates", null).Write(r, 0);
        var pass = graph.AddRenderPass("camera", (ctx, _) => ctx.Encoder.SetShadingRate(ShadingRate.Rate2x2))
            .Color(graph.Import(color, v1.Describe(color), "scene"))
            .Depth(graph.Import(depth, v1.Describe(depth), "depth"))
            .ShadingRate(r);
        Assert.True(graph.Compile(v2.Caps2), string.Join("; ", graph.Errors));
        Assert.Contains("ShadingRateAttachment:rates", graph.DescribePass(pass.Index), StringComparison.Ordinal);

        var into = Assert.Single(graph.On(pass.Index, graph.PhysicalOf(r)));
        Assert.Equal(GraphLayout.General, into.From); // storage rests in General
        Assert.Equal(GraphLayout.ShadingRateAttachment, into.To);
        Assert.Equal(GraphStage.ComputeShader, into.SrcStage & GraphStage.ComputeShader); // the build's writes
        Assert.True((into.SrcAccess & GraphAccess.ShaderStorageWrite) != 0);
        Assert.Equal(GraphStage.FragmentShadingRateAttachment, into.DstStage);
        Assert.Equal(GraphAccess.FragmentShadingRateAttachmentRead, into.DstAccess);
        Assert.Contains(graph.FinalBarriers.ToArray(), b => b.Resource == graph.PhysicalOf(r) && b.From == GraphLayout.ShadingRateAttachment && b.To == GraphLayout.General);

        var cmd = v1.BeginFrame(64, 64)!;
        graph.Execute(v2);
        v1.EndFrame(cmd);
        Assert.Contains(v2.Log, l => l.StartsWith("render camera", StringComparison.Ordinal) && l.EndsWith($" rates {rates.Value}", StringComparison.Ordinal));
        Assert.Contains("shading rate 2x2 Max", v2.Log);
    }

    [Fact]
    public void The_graph_refuses_rates_without_vrs_in_a_compute_pass_or_in_another_format()
    {
        var v1 = new RecordingDevice();
        var color = v1.CreateTexture(GraphTestKit.Target("scene"));
        var rates = v1.CreateTexture(Rates());

        var graph = new RenderGraph();
        graph.AddRenderPass("camera", null).Color(graph.Import(color, v1.Describe(color), "scene")).ShadingRate(graph.Import(rates, v1.Describe(rates), "rates"));
        Assert.False(graph.Compile(GraphTestKit.Full)); // no VariableRateShading
        Assert.True(graph.Has(GraphRule.UnsupportedOnTier));

        graph = new RenderGraph();
        graph.AddComputePass("kernel", null).ShadingRate(graph.Import(rates, v1.Describe(rates), "rates"));
        Assert.False(graph.Compile(GraphTestKit.FullVrs));
        Assert.True(graph.Has(GraphRule.InvalidDeclaration));

        var r8 = v1.CreateTexture(Rates(format: TextureFormat.R8));
        graph = new RenderGraph();
        graph.AddRenderPass("camera", null).Color(graph.Import(color, v1.Describe(color), "scene")).ShadingRate(graph.Import(r8, v1.Describe(r8), "r8"));
        Assert.False(graph.Compile(GraphTestKit.FullVrs));
        Assert.True(graph.Has(GraphRule.InvalidDeclaration));

        // Sampled and attached in one pass: two layouts at once.
        graph = new RenderGraph();
        var rg = graph.Import(rates, v1.Describe(rates), "rates");
        graph.AddRenderPass("camera", null).Color(graph.Import(color, v1.Describe(color), "scene")).ShadingRate(rg).Read(rg);
        Assert.False(graph.Compile(GraphTestKit.FullVrs));
        Assert.True(graph.Has(GraphRule.ReadWriteConflict));
    }

    [Fact]
    public void The_recorder_attaches_a_recorded_passs_image_and_draw_rates_on_the_full_tier()
    {
        var v1 = new RecordingDevice { Caps = GraphTestKit.Sdl3Caps };
        var v2 = new RecordingDevice2(v1) { Caps2 = GraphTestKit.FullVrs };
        var color = v1.CreateTexture(GraphTestKit.Target("scene"));
        var depth = v1.CreateTexture(GraphTestKit.DepthTarget("depth"));
        var rates = v1.CreateTexture(Rates());
        var recorder = new FrameRecorder(v2);
        var cmd = v1.BeginFrame(64, 64)!;
        recorder.Begin(cmd);
        recorder.BeginComputePass([StorageBinding.Of(0, rates)], "rates");
        recorder.EndComputePass();
        recorder.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(color), new DepthAttachment(depth), Name: "camera", ShadingRate: rates));
        recorder.SetShadingRate(ShadingRate.Rate2x2);
        recorder.SetShadingRate(ShadingRate.Rate1x1, ShadingRateCombiner.Keep);
        recorder.EndRenderPass();
        recorder.Execute();
        v1.EndFrame(cmd);

        Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));
        var graph = recorder.Graph;
        var camera = Enumerable.Range(0, graph.PassCount).Select(graph.DescribePass).Single(d => d.StartsWith("Render camera", StringComparison.Ordinal));
        Assert.Contains("ShadingRateAttachment:", camera, StringComparison.Ordinal);
        Assert.Contains(graph.AllBarriers.ToArray(), b => b.To == GraphLayout.ShadingRateAttachment && (b.SrcAccess & GraphAccess.ShaderStorageWrite) != 0);
        Assert.Contains("shading rate 2x2 Max", v2.Log);
        Assert.Contains("shading rate 1x1 Keep", v2.Log);
    }

    [Fact]
    public void Without_vrs_the_recorder_ignores_the_image_and_records_no_rates()
    {
        var v1 = new RecordingDevice { Caps = GraphTestKit.Sdl3Caps };
        var v2 = new RecordingDevice2(v1); // the full tier, no VariableRateShading
        var color = v1.CreateTexture(GraphTestKit.Target("scene"));
        var rates = v1.CreateTexture(Rates());
        var recorder = new FrameRecorder(v2);
        var cmd = v1.BeginFrame(64, 64)!;
        recorder.Begin(cmd);
        recorder.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(color), Name: "camera", ShadingRate: rates));
        recorder.SetShadingRate(ShadingRate.Rate2x2);
        recorder.EndRenderPass();
        recorder.Execute();
        v1.EndFrame(cmd);

        Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));
        Assert.DoesNotContain("ShadingRateAttachment", recorder.Graph.DescribePass(0), StringComparison.Ordinal);
        Assert.DoesNotContain(v2.Log, l => l.StartsWith("shading rate", StringComparison.Ordinal));

        // The portable tier (SDL3, GL): the pass is an island, the image and the rate are nothing.
        var portable = new RecordingDevice { Caps = GraphTestKit.Sdl3Caps };
        var target = portable.CreateTexture(GraphTestKit.Target("scene"));
        var portableRecorder = new FrameRecorder(GpuDevice2.For(portable));
        cmd = portable.BeginFrame(64, 64)!;
        portableRecorder.Begin(cmd);
        portableRecorder.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(target), Name: "camera", ShadingRate: rates));
        portableRecorder.SetShadingRate(ShadingRate.Rate2x2);
        portableRecorder.EndRenderPass();
        portableRecorder.Execute();
        portable.EndFrame(cmd);
        Assert.Empty(portable.Validate());
    }
}

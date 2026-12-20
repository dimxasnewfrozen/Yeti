using System.Numerics;
using Yeti.Backend;
using static Yeti.Client.Tests.Graph.GraphTestKit;

namespace Yeti.Client.Tests.Graph;

/// <summary>
/// M23 A4 (D-077): running a compiled graph on a full-tier device (a recording one, no GPU): the order of barriers,
/// timestamps, labels and passes; barriers handed over with their physical handles; the transient pool across frames;
/// the row order of contents across v1 islands, v2 passes and copies (islands own whole targets).
/// </summary>
public class GraphExecuteTests
{
    private static (RecordingDevice V1, RecordingDevice2 V2) Make()
    {
        var v1 = new RecordingDevice { Caps = Sdl3Caps };
        return (v1, new RecordingDevice2(v1));
    }

    [Fact]
    public void Each_pass_runs_after_its_barriers_inside_its_timestamps_and_label()
    {
        var (v1, v2) = Make();
        var result = v1.CreateTexture(Target("result"));
        var g = new RenderGraph(timestampBase: 100);
        var scene = g.CreateTexture(Target("scene"));
        var output = g.Import(result, v1.Describe(result), "result");
        g.AddRenderPass("draw", (ctx, _) => ctx.Encoder.Draw(3)).Color(scene, LoadOp.Clear);
        g.AddRenderPass("post", (ctx, _) => ctx.Encoder.Draw(3)).Color(output, LoadOp.DontCare).Read(scene);
        Assert.True(g.Compile(v2.Caps2));
        v1.BeginFrame(64, 64);
        g.Execute(v2);

        var transient = g.PhysicalOf(scene);
        var sceneTexture = v2.Recorded.First(b => b.Resource == transient).Texture;
        Assert.False(sceneTexture.IsNull);
        Assert.True(v1.IsValid(sceneTexture)); // the pool's texture, made through v1
        Assert.Equal(TextureUsage.Sampled | TextureUsage.RenderTarget, v1.Describe(sceneTexture).Usage);
        Assert.Equal(
        [
            $"barrier texture {sceneTexture.Value} Undefined->ColorAttachment",
            "timestamp 100", "label draw", "render draw 1 Clear depth Load 64x64", "draw", "end render", "end label", "timestamp 101",
            $"barrier texture {result.Value} ShaderReadOnly->ColorAttachment",
            $"barrier texture {sceneTexture.Value} ColorAttachment->ShaderReadOnly",
            "timestamp 102", "label post", "render post 1 DontCare depth Load 64x64", "draw", "end render", "end label", "timestamp 103",
            $"barrier texture {result.Value} ColorAttachment->ShaderReadOnly",
        ], v2.Log);
    }

    [Fact]
    public void The_transient_pool_keeps_textures_across_frames_and_frees_ones_left_unused()
    {
        var (v1, v2) = Make();
        var result = v1.CreateTexture(Target("result"));
        var g = new RenderGraph();
        GpuTexture first = default;
        for (var frame = 0; frame < 8; frame++)
        {
            g.Reset();
            var output = g.Import(result, v1.Describe(result), "result");
            if (frame < 2)
            {
                var scene = g.CreateTexture(Target("scene"));
                g.AddRenderPass("draw", null).Color(scene, LoadOp.Clear);
                g.AddRenderPass("post", null).Color(output, LoadOp.DontCare).Read(scene);
            }
            else g.AddRenderPass("plain", null).Color(output, LoadOp.Clear);
            Assert.True(g.Compile(v2.Caps2));
            var cmd = v1.BeginFrame(64, 64)!;
            g.Execute(v2);
            v1.EndFrame(cmd);
            if (frame == 0) first = v2.Recorded.First(b => b.Texture != result).Texture;
            if (frame == 1) Assert.Equal(first, v2.Recorded.Last(b => b.Texture != result).Texture); // reused
        }

        Assert.False(v1.IsValid(first)); // unused for more than the frames in flight: destroyed
        Assert.Equal(1, g.PoolSize); // the slot stays, empty, for a later frame
    }

    [Fact]
    public void A_v2_pass_loading_an_islands_target_on_the_full_tier_breaks_the_row_order_rule()
    {
        foreach (var full in (bool[])[true, false])
        {
            var v1 = new RecordingDevice { Caps = Sdl3Caps };
            IGpuDevice2 v2 = full ? new RecordingDevice2(v1) : new PortableGpuDevice(v1);
            var target = v1.CreateTexture(Target("hud"));
            var g = new RenderGraph();
            var hud = g.Import(target, v1.Describe(target), "hud");
            g.AddIsland("v1 hud", (ctx, _) =>
            {
                ctx.Island.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(ctx.Texture(hud), LoadOp.Clear)));
                ctx.Island.EndRenderPass();
            }).Writes(hud);
            g.AddRenderPass("v2 on top", null).Color(hud, LoadOp.Load);
            Assert.True(g.Compile(v2.Caps2));
            v1.BeginFrame(64, 64);
            g.Execute(v2);

            Assert.Equal(full, g.Has(GraphRule.MixedRowOrder)); // the portable tier keeps v1's row order everywhere
        }
    }

    [Fact]
    public void The_row_order_of_contents_follows_their_last_writer()
    {
        var (v1, v2) = Make();
        var island = v1.CreateTexture(Target("island"));
        var copied = v1.CreateTexture(Target("copied"));
        var flipped = v1.CreateTexture(Target("flipped"));
        var drawn = v1.CreateTexture(Target("drawn"));
        var g = new RenderGraph();
        var a = g.Import(island, v1.Describe(island), "island");
        var b = g.Import(copied, v1.Describe(copied), "copied");
        var c = g.Import(flipped, v1.Describe(flipped), "flipped");
        var d = g.Import(drawn, v1.Describe(drawn), "drawn");
        var seen = new List<bool>();
        g.AddIsland("v1", (ctx, _) => { }).Writes(a);
        g.AddCopyPass("copy", (ctx, _) => seen.Add(ctx.TopRowFirst(a))).CopyFrom(a).CopyTo(b);
        g.AddCopyPass("blit", (ctx, _) =>
        {
            ctx.Encoder.BlitTexture(ctx.Texture(a), new RectI(0, 0, 64, 64), ctx.Texture(c), new RectI(0, 0, 64, 64), Filter.Nearest, flipY: true);
            ctx.MarkFlipped();
        }).CopyFrom(a).CopyTo(c);
        g.AddRenderPass("draw", null).Color(d, LoadOp.Clear);
        g.AddIsland("v1 reads", (ctx, _) =>
        {
            seen.Add(ctx.TopRowFirst(b));
            seen.Add(ctx.TopRowFirst(c));
            seen.Add(ctx.TopRowFirst(d));
        }).Reads(b).Reads(c).Reads(d);
        Assert.True(g.Compile(v2.Caps2));
        v1.BeginFrame(64, 64);
        g.Execute(v2);

        // The island wrote in v1's (GL's) order; a copy keeps it, a flipped blit and a v2 pass write top row first.
        Assert.Equal([false, false, true, true], seen);
        Assert.Contains("blit flip True", v2.Log);
    }

    [Fact]
    public void A_pass_body_gets_its_size_and_physical_resources()
    {
        var (v1, v2) = Make();
        var target = v1.CreateTexture(Target("target", size: 32));
        var values = v1.CreateBuffer(new BufferDesc(64, BufferUsage.Storage, Name: "values"));
        var g = new RenderGraph();
        var t = g.Import(target, v1.Describe(target));
        var v = g.Import(values, new BufferDesc(64, BufferUsage.Storage));
        (int, int, GpuTexture, GpuBuffer, string) got = default;
        g.AddRenderPass("sized", (ctx, _) => got = (ctx.Width, ctx.Height, ctx.Texture(t), ctx.Buffer(v), ctx.PassName))
            .Color(t, LoadOp.Clear).Read(v, GraphUsage.StorageRead);
        Assert.True(g.Compile(v2.Caps2));
        v1.BeginFrame(64, 64);
        g.Execute(v2);

        Assert.Equal((32, 32, target, values, "sized"), got);
    }

    [Fact]
    public void A_v2_pass_cannot_record_through_the_island_list_nor_an_island_through_an_encoder()
    {
        var (v1, v2) = Make();
        var target = v1.CreateTexture(Target("target"));
        var g = new RenderGraph();
        var t = g.Import(target, v1.Describe(target));
        g.AddRenderPass("v2", (ctx, _) => _ = ctx.Island).Color(t, LoadOp.Clear);
        Assert.True(g.Compile(v2.Caps2));
        v1.BeginFrame(64, 64);

        Assert.Throws<InvalidOperationException>(() => g.Execute(v2));
    }
}

/// <summary>M23 A4 (D-077; design D4, Conventions): contract v2's conventions and the projections C# builds in them.</summary>
public class GpuConventions2Tests
{
    [Fact]
    public void The_full_tier_is_top_row_first_with_reverse_z_and_the_portable_tier_keeps_v1s_layout()
    {
        var full = GpuConventions2.Full;
        Assert.True(full.TopRowFirst && full.ReverseZ);
        Assert.Equal((0f, 1f), (full.FarDepth, full.NearDepth));
        Assert.Equal(CompareOp.GreaterEqual, full.DepthCompare(CompareOp.LessEqual));
        Assert.Equal(CompareOp.Greater, full.DepthCompare(CompareOp.Less));
        Assert.Equal(CompareOp.Always, full.DepthCompare(CompareOp.Always));

        var gl = GpuConventions2.Portable(GpuConventions.OpenGl);
        var sdl3 = GpuConventions2.Portable(GpuConventions.Sdl3);
        Assert.Equal(gl, sdl3);
        Assert.False(gl.TopRowFirst || gl.ReverseZ);
        Assert.Equal((1f, 0f), (gl.FarDepth, gl.NearDepth));
        Assert.Equal(CompareOp.LessEqual, gl.DepthCompare(CompareOp.LessEqual));
    }

    [Fact]
    public void Rectangles_keep_their_rows_on_the_full_tier_and_flip_into_gl_window_coordinates_on_the_portable_one()
    {
        var rect = new RectI(2, 0, 10, 8); // the top 8 rows
        Assert.Equal(rect, GpuConventions2.Full.ToMemoryRows(rect, 64));
        Assert.Equal(new RectI(2, 56, 10, 8), GpuConventions2.Portable(GpuConventions.OpenGl).ToMemoryRows(rect, 64));
    }

    private static Vector3 Project(Matrix4x4 m, Vector3 view)
    {
        var clip = Vector4.Transform(new Vector4(view, 1), m);
        return new Vector3(clip.X, clip.Y, clip.Z) / clip.W;
    }

    [Fact]
    public void A_reverse_z_projection_puts_the_near_plane_at_1_and_infinity_at_0_with_y_down()
    {
        var m = GpuConventions2.Full.Perspective(MathF.PI / 2, 2f, 0.5f, 100f);
        Assert.Equal(1f, Project(m, new Vector3(0, 0, -0.5f)).Z, 5);
        Assert.Equal(0.005f, Project(m, new Vector3(0, 0, -100f)).Z, 5); // no far plane: still above 0 at 100
        Assert.True(Project(m, new Vector3(0, 0, -1e9f)).Z is >= 0 and < 1e-6f);
        var top = Project(m, new Vector3(0, 1, -1)); // 45° up at distance 1: the top edge
        Assert.Equal(-1f, top.Y, 5); // Y down: the image's top is NDC −1
        Assert.Equal(1f, Project(m, new Vector3(2, 0, -1)).X, 5); // aspect 2
    }

    [Fact]
    public void A_standard_projection_puts_near_at_0_and_far_at_1()
    {
        var m = GpuConventions2.Portable(GpuConventions.OpenGl).Perspective(MathF.PI / 2, 1f, 0.5f, 100f);
        Assert.Equal(0f, Project(m, new Vector3(0, 0, -0.5f)).Z, 5);
        Assert.Equal(1f, Project(m, new Vector3(0, 0, -100f)).Z, 4);
        Assert.Equal(-1f, Project(m, new Vector3(0, 1, -1)).Y, 5);
    }
}

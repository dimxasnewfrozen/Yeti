using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M19 S6 (D-073): Yeti's 2D batcher and text renderer on the device, without a GPU. <see cref="Batch2D"/> is raylib's
/// rlgl batch ported line for line, so these check the batch output on the <see cref="RecordingDevice"/>: quads (raylib's
/// vertex order, texcoords, colours and depth increment), draw calls split by texture within one flush, a new flush on a
/// blend, shader or scissor change and when the batch is full, the vertex alignment between primitive modes, and the draw
/// order. <see cref="TextRenderer"/>'s measuring is checked against values captured from raylib 6.0's own
/// <c>MeasureTextEx</c> with its default font before the port (a hidden raylib window, 2026-12-19).
/// </summary>
public class Batch2DTests
{
    private const int W = 320, H = 200;

    private static Batch2DTarget Window() => new(RenderPassDesc.Swapchain(), new RectI(0, 0, W, H),
        RlMath.Multiply(RlMatrix.Identity, RlMath.Ortho(0, W, H, 0, 0.0f, 1.0f)), RlMatrix.Identity, CullMode.Back, DepthState.None);

    private static (RecordingDevice Device, Batch2D Batch, GpuTexture A, GpuTexture B) Start()
    {
        var device = new RecordingDevice();
        var batch = new Batch2D(device);
        var a = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, Name: "a"));
        var b = device.CreateTexture(new TextureDesc(8, 2, TextureFormat.Rgba8, Name: "b"));
        Assert.NotNull(device.BeginFrame(W, H));
        batch.Begin(Window());
        return (device, batch, a, b);
    }

    private static void Finish(RecordingDevice device, Batch2D batch)
    {
        batch.End();
        device.EndFrame(device.FrameCommands!);
        Assert.Empty(device.Validate());
    }

    private static List<RecordedCommand> Of(RecordingDevice device, params RecordedKind[] kinds) =>
        device.Commands.Where(c => kinds.Contains(c.Kind)).ToList();

    // ------------------------------------------------------------------ quads

    [Fact]
    public void A_textured_quad_has_raylibs_corners_texcoords_colour_and_depth()
    {
        var (device, batch, a, _) = Start();
        var tex = new TextureView(a, 4, 4);
        Shapes2D.TexturePro(batch, tex, new Rect(1, 0, 2, 4), new Rect(10, 20, 30, 40), Vector2.Zero, 0f, new Color(10, 20, 30, 40));
        Shapes2D.TexturePro(batch, tex, new Rect(1, 0, -2, 4), new Rect(10, 20, 30, 40), Vector2.Zero, 0f, Color.White); // mirrored

        var v = batch.PendingVertices.ToArray();
        Assert.Equal(8, v.Length);
        // DrawTexturePro: top-left, bottom-left, bottom-right, top-right; z is rlgl's depth, -1 then +1/20000 per primitive.
        Assert.Equal((10f, 20f, -1f, 0.25f, 0f), (v[0].X, v[0].Y, v[0].Z, v[0].U, v[0].V));
        Assert.Equal((10f, 60f, 0.25f, 1f), (v[1].X, v[1].Y, v[1].U, v[1].V));
        Assert.Equal((40f, 60f, 0.75f, 1f), (v[2].X, v[2].Y, v[2].U, v[2].V));
        Assert.Equal((40f, 20f, 0.75f, 0f), (v[3].X, v[3].Y, v[3].U, v[3].V));
        Assert.Equal(new Color(10, 20, 30, 40), MemoryMarshal.Cast<uint, Color>(new[] { v[0].Color })[0]);
        Assert.Equal((0f, 0f, 1f), (v[0].Nx, v[0].Ny, v[0].Nz));
        Assert.Equal(-1f + 1f / 20000f, v[4].Z);
        Assert.Equal((0.75f, 0f), (v[4].U, v[4].V)); // flipped: u runs right to left
        Assert.Equal((0.25f, 0f), (v[7].U, v[7].V));

        Finish(device, batch);
        var draw = Assert.Single(Of(device, RecordedKind.DrawIndexed));
        Assert.Equal((12, 1, 0), (draw.Counts.Count, draw.Counts.Instances, draw.Counts.First)); // two quads, one draw: same texture
        Assert.Equal(8 * Vertex2D.Size, Assert.Single(Of(device, RecordedKind.Transient)).Size);
        var pass = Assert.Single(Of(device, RecordedKind.BeginPass));
        Assert.True(pass.Pass.IsSwapchain);
        Assert.Equal(LoadOp.Load, pass.Pass.Color0.Load); // 2D draws over what is there
        Assert.Single(Of(device, RecordedKind.EndPass));
        Assert.Contains(Of(device, RecordedKind.BindTextures), c => c.Textures[0] == new TextureBinding(TextureUnits.Albedo, a));
    }

    [Fact]
    public void Shapes_sample_the_shapes_texture_and_tessellate_like_raylib()
    {
        var (device, batch, _, _) = Start();
        Shapes2D.RectangleRec(batch, new Rect(0, 0, 5, 5), Color.Red);
        Assert.Equal(4, batch.PendingVertices.Length);
        Shapes2D.CircleV(batch, new Vector2(50, 50), 10, Color.Red); // 36 segments: 18 quads
        Assert.Equal(4 + 18 * 4, batch.PendingVertices.Length);
        Shapes2D.Ring(batch, new Vector2(50, 50), 5, 10, 0, 360, 48, Color.Red); // one quad per segment
        Assert.Equal(4 + 72 + 48 * 4, batch.PendingVertices.Length);
        Shapes2D.RectangleLinesEx(batch, new Rect(0, 0, 8, 6), 2, Color.Red); // four rectangles
        Assert.Equal(4 + 72 + 192 + 16, batch.PendingVertices.Length);
        Assert.Equal(1, batch.PendingDrawCalls); // all on the shapes texture, in quads mode: one draw call
        Finish(device, batch);
        Assert.Equal(device.White, Of(device, RecordedKind.BindTextures).Single().Textures[0].Texture); // the white texture off GL
    }

    // ------------------------------------------------------------------ draw calls, flushes, order

    [Fact]
    public void A_texture_change_starts_a_draw_call_in_the_same_flush_and_draws_keep_their_order()
    {
        var (device, batch, a, b) = Start();
        Shapes2D.RectangleRec(batch, new Rect(0, 0, 5, 5), Color.Red);                                               // quads, white
        Shapes2D.TexturePro(batch, new TextureView(a, 4, 4), new Rect(0, 0, 4, 4), new Rect(5, 5, 4, 4), Vector2.Zero, 0, Color.White); // quads, a
        Shapes2D.LineEx(batch, new Vector2(0, 0), new Vector2(10, 10), 2, Color.Blue);                                // triangles (6 vertices)
        Shapes2D.TexturePro(batch, new TextureView(b, 8, 2), new Rect(0, 0, 8, 2), new Rect(5, 5, 8, 2), Vector2.Zero, 0, Color.White); // quads, b
        Shapes2D.CircleLinesV(batch, new Vector2(30, 30), 5, Color.Green);                                            // lines (72 vertices)
        Finish(device, batch);

        // One flush: the batch's vertices, then the lines expanded to triangles (M20: 36 segments x 6 vertices).
        var transients = Of(device, RecordedKind.Transient);
        Assert.Equal(2, transients.Count);
        Assert.Equal(36 * LineQuads.VerticesPerSegment * Vertex2D.Size, transients[1].Size);
        var draws = Of(device, RecordedKind.Draw, RecordedKind.DrawIndexed);
        Assert.Equal(5, draws.Count);
        // Offsets follow rlgl's alignment: after 6 triangle vertices, 2 padding vertices keep the next quads on a multiple of 4.
        Assert.Equal((RecordedKind.DrawIndexed, 6, 0), (draws[0].Kind, draws[0].Counts.Count, draws[0].Counts.First));
        Assert.Equal((RecordedKind.DrawIndexed, 6, 6), (draws[1].Kind, draws[1].Counts.Count, draws[1].Counts.First));
        Assert.Equal((RecordedKind.Draw, 6, 8), (draws[2].Kind, draws[2].Counts.Count, draws[2].Counts.First));
        Assert.Equal((RecordedKind.DrawIndexed, 6, 16 / 4 * 6), (draws[3].Kind, draws[3].Counts.Count, draws[3].Counts.First));
        Assert.Equal((RecordedKind.Draw, 36 * LineQuads.VerticesPerSegment, 0), (draws[4].Kind, draws[4].Counts.Count, draws[4].Counts.First));

        var textures = Of(device, RecordedKind.BindTextures).Select(c => c.Textures[0].Texture).ToList();
        Assert.Equal([device.White, a, device.White, b, device.White], textures);
        // Quads, triangles and lines (as triangles, M20) share the triangle-list pipeline; the lines rebind it after
        // their own vertex buffer and matrices, then the batch's are restored.
        var pipelines = Of(device, RecordedKind.BindPipeline).Select(c => device.Describe(new GpuPipeline(c.Handle)).Primitive).ToList();
        Assert.All(pipelines, p => Assert.Equal(Primitive.Triangles, p));
    }

    [Fact]
    public void A_blend_change_flushes_and_draws_with_raylibs_blend_factors()
    {
        var (device, batch, _, _) = Start();
        Shapes2D.RectangleRec(batch, new Rect(0, 0, 5, 5), Color.Red);
        batch.SetBlend(Batch2D.Blend.Alpha); // unchanged: no flush
        Assert.Equal(4, batch.PendingVertices.Length);
        batch.SetBlend(Batch2D.Blend.Additive);
        Assert.Equal(0, batch.PendingVertices.Length);
        Shapes2D.RectangleRec(batch, new Rect(0, 0, 5, 5), Color.Red);
        batch.SetBlend(Batch2D.Blend.Alpha);
        Finish(device, batch);

        Assert.Equal(2, Of(device, RecordedKind.Transient).Count);
        Assert.Equal(2, batch.Flushes);
        var bound = Of(device, RecordedKind.BindPipeline).Select(c => c.Handle).ToList();
        Assert.Equal(2, bound.Count);
        Assert.NotEqual(bound[0], bound[1]);
        // raylib's BLEND_ALPHA is glBlendFunc(SRC_ALPHA, ONE_MINUS_SRC_ALPHA): the alpha channel uses the same factors.
        Assert.Equal(BlendFactor.SrcAlpha, Batch2D.Blend.Alpha.SrcAlpha);
        Assert.Equal(BlendFactor.OneMinusSrcAlpha, Batch2D.Blend.Alpha.DstAlpha);
        Assert.Equal(BlendFactor.One, Batch2D.Blend.Additive.DstRgb);
    }

    [Fact]
    public void The_scissor_flushes_and_applies_to_the_draws_after_it()
    {
        var (device, batch, _, _) = Start();
        Shapes2D.RectangleRec(batch, new Rect(0, 0, 5, 5), Color.Red);
        var clip = Batch2D.ScissorMode(10, 20, 30, 40, H); // BeginScissorMode: GL's bottom-left origin
        Assert.Equal(new RectI(10, H - 60, 30, 40), clip);
        batch.SetScissor(clip);
        Shapes2D.RectangleRec(batch, new Rect(0, 0, 5, 5), Color.Red);
        batch.SetScissor(null);
        Shapes2D.RectangleRec(batch, new Rect(0, 0, 5, 5), Color.Red);
        Finish(device, batch);

        var scissors = Of(device, RecordedKind.Scissor).Select(c => c.Rect).ToList();
        var draws = device.Commands.Select((c, i) => (c, i)).Where(x => x.c.Kind == RecordedKind.DrawIndexed).Select(x => x.i).ToList();
        Assert.Equal(3, draws.Count);
        RectI ScissorBefore(int index) => device.Commands.Take(index).Last(c => c.Kind == RecordedKind.Scissor).Rect;
        Assert.Equal(default, ScissorBefore(draws[0])); // none: the recording stores an empty rectangle
        Assert.Equal(clip, ScissorBefore(draws[1]));
        Assert.Equal(default, ScissorBefore(draws[2]));
        Assert.Single(Of(device, RecordedKind.BeginPass)); // one pass for the whole section
        _ = scissors;
    }

    [Fact]
    public void A_full_batch_flushes_and_the_section_ends_its_pass()
    {
        var (device, batch, _, _) = Start();
        for (var i = 0; i < Batch2D.BufferElements + 1; i++) Shapes2D.RectangleRec(batch, new Rect(i, 0, 1, 1), Color.Red);
        Assert.Equal(4, batch.PendingVertices.Length); // the last quad, after the full batch went out
        Finish(device, batch);
        var transients = Of(device, RecordedKind.Transient);
        Assert.Equal(2, transients.Count);
        Assert.Equal(Batch2D.BufferElements * 4 * Vertex2D.Size, transients[0].Size); // full: rlSetTexture(0) after the last quad flushes
        Assert.False(batch.Active);
    }

    [Fact]
    public void The_mvp_is_raylibs_modelview_times_projection()
    {
        var (device, batch, _, _) = Start();
        var camera = RlMath.CameraMatrix2D(new Vector2(160, 100), new Vector2(10, 20), 30f, 2f);
        batch.SetModelview(camera);
        Shapes2D.RectangleRec(batch, new Rect(0, 0, 5, 5), Color.Red);
        Finish(device, batch);

        var push = Of(device, RecordedKind.PushUniforms).Last();
        var expected = RlMath.Multiply(camera, Window().Projection);
        var floats = MemoryMarshal.Cast<byte, float>(push.Uniforms.AsSpan(0, 64)).ToArray(); // mvp is the first member
        // raylib uploads rlMatrixToFloat(mvp): m0, m1, m2, ... (column-major for glUniformMatrix4fv).
        Assert.Equal(new[] { expected.m0, expected.m1, expected.m2, expected.m3, expected.m4, expected.m5, expected.m6, expected.m7,
            expected.m8, expected.m9, expected.m10, expected.m11, expected.m12, expected.m13, expected.m14, expected.m15 }, floats);
    }

    [Fact]
    public void A_pushed_matrix_transforms_vertices_on_the_cpu_like_DrawTextPro()
    {
        var (device, batch, _, _) = Start();
        batch.PushMatrix();
        batch.Translate(100, 50, 0);
        batch.Rotate(90, 0, 0, 1);
        Shapes2D.RectangleRec(batch, new Rect(0, 0, 10, 0), Color.Red);
        batch.PopMatrix();
        var v = batch.PendingVertices.ToArray();
        Assert.Equal(100f, v[3].X, 3); // (10, 0) rotated by 90 degrees, then moved
        Assert.Equal(60f, v[3].Y, 3);
        Shapes2D.RectangleRec(batch, new Rect(0, 0, 10, 0), Color.Red);
        Assert.Equal(10f, batch.PendingVertices[7].X); // popped: untransformed again
        Finish(device, batch);
    }

    // ------------------------------------------------------------------ text

    // raylib 6.0's default font (rtext.c LoadFontDefault, read back from GetFontDefault): 224 glyphs from codepoint 32,
    // 10 px, no offsets, advances or padding, in a 128x128 atlas. The rectangles as raylib laid them out (zlib licence,
    // Copyright (c) 2013-2026 Ramon Santamaria).
    private static readonly int[] DefaultRecs =
    [
        1, 1, 3, 10, 5, 1, 1, 10, 7, 1, 4, 10, 12, 1, 6, 10, 19, 1, 5, 10, 25, 1, 7, 10, 33, 1, 6, 10, 40, 1, 2, 10, 43, 1, 3, 10, 47, 1, 3, 10, 51, 1, 5, 10, 57, 1, 5, 10, 63, 1, 2, 10, 66, 1, 4, 10, 71, 1, 1, 10, 73, 1, 7, 10,
        81, 1, 5, 10, 87, 1, 2, 10, 90, 1, 5, 10, 96, 1, 5, 10, 102, 1, 5, 10, 108, 1, 5, 10, 114, 1, 5, 10, 120, 1, 5, 10, 1, 12, 5, 10, 7, 12, 5, 10, 13, 12, 1, 10, 15, 12, 1, 10, 17, 12, 3, 10, 21, 12, 4, 10, 26, 12, 3, 10, 30, 12, 6, 10,
        37, 12, 7, 10, 45, 12, 6, 10, 52, 12, 6, 10, 59, 12, 6, 10, 66, 12, 6, 10, 73, 12, 6, 10, 80, 12, 6, 10, 87, 12, 6, 10, 94, 12, 6, 10, 101, 12, 3, 10, 105, 12, 5, 10, 111, 12, 6, 10, 118, 12, 5, 10, 1, 23, 7, 10, 9, 23, 6, 10, 16, 23, 6, 10,
        23, 23, 6, 10, 30, 23, 6, 10, 37, 23, 6, 10, 44, 23, 6, 10, 51, 23, 7, 10, 59, 23, 6, 10, 66, 23, 7, 10, 74, 23, 7, 10, 82, 23, 6, 10, 89, 23, 6, 10, 96, 23, 6, 10, 103, 23, 2, 10, 106, 23, 7, 10, 114, 23, 2, 10, 117, 23, 3, 10, 121, 23, 5, 10,
        1, 34, 2, 10, 4, 34, 5, 10, 10, 34, 5, 10, 16, 34, 5, 10, 22, 34, 5, 10, 28, 34, 5, 10, 34, 34, 4, 10, 39, 34, 5, 10, 45, 34, 5, 10, 51, 34, 1, 10, 53, 34, 2, 10, 56, 34, 5, 10, 62, 34, 2, 10, 65, 34, 5, 10, 71, 34, 5, 10, 77, 34, 5, 10,
        83, 34, 5, 10, 89, 34, 5, 10, 95, 34, 5, 10, 101, 34, 5, 10, 107, 34, 4, 10, 112, 34, 5, 10, 118, 34, 5, 10, 1, 45, 5, 10, 7, 45, 5, 10, 13, 45, 5, 10, 19, 45, 5, 10, 25, 45, 3, 10, 29, 45, 1, 10, 31, 45, 3, 10, 35, 45, 4, 10, 40, 45, 4, 10,
        45, 45, 1, 10, 47, 45, 1, 10, 49, 45, 1, 10, 51, 45, 1, 10, 53, 45, 1, 10, 55, 45, 1, 10, 57, 45, 1, 10, 59, 45, 1, 10, 61, 45, 1, 10, 63, 45, 1, 10, 65, 45, 1, 10, 67, 45, 1, 10, 69, 45, 1, 10, 71, 45, 1, 10, 73, 45, 1, 10, 75, 45, 1, 10,
        77, 45, 1, 10, 79, 45, 1, 10, 81, 45, 1, 10, 83, 45, 1, 10, 85, 45, 1, 10, 87, 45, 1, 10, 89, 45, 1, 10, 91, 45, 1, 10, 93, 45, 1, 10, 95, 45, 1, 10, 97, 45, 1, 10, 99, 45, 1, 10, 101, 45, 1, 10, 103, 45, 1, 10, 105, 45, 1, 10, 107, 45, 1, 10,
        109, 45, 1, 10, 111, 45, 1, 10, 113, 45, 5, 10, 119, 45, 5, 10, 1, 56, 5, 10, 7, 56, 7, 10, 15, 56, 1, 10, 17, 56, 5, 10, 23, 56, 3, 10, 27, 56, 7, 10, 35, 56, 3, 10, 39, 56, 5, 10, 45, 56, 4, 10, 50, 56, 1, 10, 52, 56, 7, 10, 60, 56, 4, 10,
        65, 56, 3, 10, 69, 56, 5, 10, 75, 56, 3, 10, 79, 56, 3, 10, 83, 56, 2, 10, 86, 56, 5, 10, 92, 56, 6, 10, 99, 56, 1, 10, 101, 56, 2, 10, 104, 56, 2, 10, 107, 56, 3, 10, 111, 56, 5, 10, 117, 56, 6, 10, 1, 67, 6, 10, 8, 67, 6, 10, 15, 67, 6, 10,
        22, 67, 6, 10, 29, 67, 6, 10, 36, 67, 6, 10, 43, 67, 6, 10, 50, 67, 6, 10, 57, 67, 6, 10, 64, 67, 7, 10, 72, 67, 6, 10, 79, 67, 6, 10, 86, 67, 6, 10, 93, 67, 6, 10, 100, 67, 6, 10, 107, 67, 3, 10, 111, 67, 3, 10, 115, 67, 3, 10, 119, 67, 3, 10,
        1, 78, 7, 10, 9, 78, 6, 10, 16, 78, 6, 10, 23, 78, 6, 10, 30, 78, 6, 10, 37, 78, 6, 10, 44, 78, 6, 10, 51, 78, 5, 10, 57, 78, 6, 10, 64, 78, 6, 10, 71, 78, 6, 10, 78, 78, 6, 10, 85, 78, 6, 10, 92, 78, 6, 10, 99, 78, 4, 10, 104, 78, 6, 10,
        111, 78, 5, 10, 117, 78, 5, 10, 1, 89, 5, 10, 7, 89, 5, 10, 13, 89, 5, 10, 19, 89, 5, 10, 25, 89, 9, 10, 35, 89, 5, 10, 41, 89, 5, 10, 47, 89, 5, 10, 53, 89, 5, 10, 59, 89, 5, 10, 65, 89, 2, 10, 68, 89, 2, 10, 71, 89, 3, 10, 75, 89, 3, 10,
        79, 89, 5, 10, 85, 89, 5, 10, 91, 89, 5, 10, 97, 89, 5, 10, 103, 89, 5, 10, 109, 89, 5, 10, 115, 89, 5, 10, 121, 89, 5, 10, 1, 100, 5, 10, 7, 100, 5, 10, 13, 100, 5, 10, 19, 100, 5, 10, 25, 100, 5, 10, 31, 100, 5, 10, 37, 100, 3, 10, 41, 100, 5, 10,
    ];

    internal static FontGlyphs DefaultFont(GpuTexture atlas = default)
    {
        var glyphs = new GlyphMetrics[224];
        var recs = new Rect[224];
        for (var i = 0; i < 224; i++)
        {
            glyphs[i] = new GlyphMetrics(32 + i, 0, 0, 0);
            recs[i] = new Rect(DefaultRecs[i * 4], DefaultRecs[i * 4 + 1], DefaultRecs[i * 4 + 2], DefaultRecs[i * 4 + 3]);
        }
        return new FontGlyphs(10, 0, glyphs, recs, new TextureView(atlas.IsNull ? new GpuTexture(1) : atlas, 128, 128));
    }

    // MeasureTextEx(GetFontDefault(), text, size, spacing) from raylib 6.0, captured before the port: text, size, spacing, x, y.
    public static readonly TheoryData<string, float, float, float, float> RaylibMeasurements = new()
    {
        { "Hello", 10f, 1f, 24f, 10f },
        { "Hello", 10f, 0f, 20f, 10f },
        { "Hello", 10f, 1.5f, 26f, 10f },
        { "Hello", 13.5f, 1f, 31f, 13.5f },
        { "Hello", 13.5f, 0f, 27f, 13.5f },
        { "Hello", 13.5f, 1.5f, 33f, 13.5f },
        { "Hello", 20f, 2f, 48f, 20f },
        { "Hello", 20f, 0f, 40f, 20f },
        { "Hello", 20f, 1.5f, 46f, 20f },
        { "Hello", 32.7f, 3f, 77.4f, 32.7f },
        { "Hello", 32.7f, 0f, 65.4f, 32.7f },
        { "Hello", 32.7f, 1.5f, 71.4f, 32.7f },
        { "Hello", 8f, 1f, 20f, 8f },
        { "Hello", 8f, 0f, 16f, 8f },
        { "Hello", 8f, 1.5f, 22f, 8f },
        { "Hello, World!", 10f, 1f, 62f, 10f },
        { "Hello, World!", 10f, 0f, 50f, 10f },
        { "Hello, World!", 10f, 1.5f, 68f, 10f },
        { "Hello, World!", 13.5f, 1f, 79.5f, 13.5f },
        { "Hello, World!", 13.5f, 0f, 67.5f, 13.5f },
        { "Hello, World!", 13.5f, 1.5f, 85.5f, 13.5f },
        { "Hello, World!", 20f, 2f, 124f, 20f },
        { "Hello, World!", 20f, 0f, 100f, 20f },
        { "Hello, World!", 20f, 1.5f, 118f, 20f },
        { "Hello, World!", 32.7f, 3f, 199.5f, 32.7f },
        { "Hello, World!", 32.7f, 0f, 163.5f, 32.7f },
        { "Hello, World!", 32.7f, 1.5f, 181.5f, 32.7f },
        { "Hello, World!", 8f, 1f, 52f, 8f },
        { "Hello, World!", 8f, 0f, 40f, 8f },
        { "Hello, World!", 8f, 1.5f, 58f, 8f },
        { "", 10f, 1f, 0f, 0f },
        { "", 10f, 0f, 0f, 0f },
        { "", 10f, 1.5f, 0f, 0f },
        { "", 13.5f, 1f, 0f, 0f },
        { "", 13.5f, 0f, 0f, 0f },
        { "", 13.5f, 1.5f, 0f, 0f },
        { "", 20f, 2f, 0f, 0f },
        { "", 20f, 0f, 0f, 0f },
        { "", 20f, 1.5f, 0f, 0f },
        { "", 32.7f, 3f, 0f, 0f },
        { "", 32.7f, 0f, 0f, 0f },
        { "", 32.7f, 1.5f, 0f, 0f },
        { "", 8f, 1f, 0f, 0f },
        { "", 8f, 0f, 0f, 0f },
        { "", 8f, 1.5f, 0f, 0f },
        { " ", 10f, 1f, 3f, 10f },
        { " ", 10f, 0f, 3f, 10f },
        { " ", 10f, 1.5f, 3f, 10f },
        { " ", 13.5f, 1f, 4.05f, 13.5f },
        { " ", 13.5f, 0f, 4.05f, 13.5f },
        { " ", 13.5f, 1.5f, 4.05f, 13.5f },
        { " ", 20f, 2f, 6f, 20f },
        { " ", 20f, 0f, 6f, 20f },
        { " ", 20f, 1.5f, 6f, 20f },
        { " ", 32.7f, 3f, 9.809999f, 32.7f },
        { " ", 32.7f, 0f, 9.809999f, 32.7f },
        { " ", 32.7f, 1.5f, 9.809999f, 32.7f },
        { " ", 8f, 1f, 2.4f, 8f },
        { " ", 8f, 0f, 2.4f, 8f },
        { " ", 8f, 1.5f, 2.4f, 8f },
        { "a\nbb\nccc", 10f, 1f, 17f, 34f },
        { "a\nbb\nccc", 10f, 0f, 15f, 34f },
        { "a\nbb\nccc", 10f, 1.5f, 18f, 34f },
        { "a\nbb\nccc", 13.5f, 1f, 22.25f, 44.5f },
        { "a\nbb\nccc", 13.5f, 0f, 20.25f, 44.5f },
        { "a\nbb\nccc", 13.5f, 1.5f, 23.25f, 44.5f },
        { "a\nbb\nccc", 20f, 2f, 34f, 64f },
        { "a\nbb\nccc", 20f, 0f, 30f, 64f },
        { "a\nbb\nccc", 20f, 1.5f, 33f, 64f },
        { "a\nbb\nccc", 32.7f, 3f, 55.05f, 102.100006f },
        { "a\nbb\nccc", 32.7f, 0f, 49.05f, 102.100006f },
        { "a\nbb\nccc", 32.7f, 1.5f, 52.05f, 102.100006f },
        { "a\nbb\nccc", 8f, 1f, 14f, 28f },
        { "a\nbb\nccc", 8f, 0f, 12f, 28f },
        { "a\nbb\nccc", 8f, 1.5f, 15f, 28f },
        { "line one\nline", 10f, 1f, 38f, 22f },
        { "line one\nline", 10f, 0f, 31f, 22f },
        { "line one\nline", 10f, 1.5f, 41.5f, 22f },
        { "line one\nline", 13.5f, 1f, 48.850002f, 29f },
        { "line one\nline", 13.5f, 0f, 41.850002f, 29f },
        { "line one\nline", 13.5f, 1.5f, 52.350002f, 29f },
        { "line one\nline", 20f, 2f, 76f, 42f },
        { "line one\nline", 20f, 0f, 62f, 42f },
        { "line one\nline", 20f, 1.5f, 72.5f, 42f },
        { "line one\nline", 32.7f, 3f, 122.37f, 67.4f },
        { "line one\nline", 32.7f, 0f, 101.37f, 67.4f },
        { "line one\nline", 32.7f, 1.5f, 111.87f, 67.4f },
        { "line one\nline", 8f, 1f, 31.800001f, 18f },
        { "line one\nline", 8f, 0f, 24.800001f, 18f },
        { "line one\nline", 8f, 1.5f, 35.300003f, 18f },
        { "Ünïcødé ✓ €", 10f, 1f, 62f, 10f },
        { "Ünïcødé ✓ €", 10f, 0f, 52f, 10f },
        { "Ünïcødé ✓ €", 10f, 1.5f, 67f, 10f },
        { "Ünïcødé ✓ €", 13.5f, 1f, 80.200005f, 13.5f },
        { "Ünïcødé ✓ €", 13.5f, 0f, 70.200005f, 13.5f },
        { "Ünïcødé ✓ €", 13.5f, 1.5f, 85.200005f, 13.5f },
        { "Ünïcødé ✓ €", 20f, 2f, 124f, 20f },
        { "Ünïcødé ✓ €", 20f, 0f, 104f, 20f },
        { "Ünïcødé ✓ €", 20f, 1.5f, 119f, 20f },
        { "Ünïcødé ✓ €", 32.7f, 3f, 200.04f, 32.7f },
        { "Ünïcødé ✓ €", 32.7f, 0f, 170.04f, 32.7f },
        { "Ünïcødé ✓ €", 32.7f, 1.5f, 185.04f, 32.7f },
        { "Ünïcødé ✓ €", 8f, 1f, 51.600002f, 8f },
        { "Ünïcødé ✓ €", 8f, 0f, 41.600002f, 8f },
        { "Ünïcødé ✓ €", 8f, 1.5f, 56.600002f, 8f },
        { "tab\there", 10f, 1f, 47f, 10f },
        { "tab\there", 10f, 0f, 40f, 10f },
        { "tab\there", 10f, 1.5f, 50.5f, 10f },
        { "tab\there", 13.5f, 1f, 61f, 13.5f },
        { "tab\there", 13.5f, 0f, 54f, 13.5f },
        { "tab\there", 13.5f, 1.5f, 64.5f, 13.5f },
        { "tab\there", 20f, 2f, 94f, 20f },
        { "tab\there", 20f, 0f, 80f, 20f },
        { "tab\there", 20f, 1.5f, 90.5f, 20f },
        { "tab\there", 32.7f, 3f, 151.8f, 32.7f },
        { "tab\there", 32.7f, 0f, 130.8f, 32.7f },
        { "tab\there", 32.7f, 1.5f, 141.3f, 32.7f },
        { "tab\there", 8f, 1f, 39f, 8f },
        { "tab\there", 8f, 0f, 32f, 8f },
        { "tab\there", 8f, 1.5f, 42.5f, 8f },
        { "WWWWiiii", 10f, 1f, 39f, 10f },
        { "WWWWiiii", 10f, 0f, 32f, 10f },
        { "WWWWiiii", 10f, 1.5f, 42.5f, 10f },
        { "WWWWiiii", 13.5f, 1f, 50.2f, 13.5f },
        { "WWWWiiii", 13.5f, 0f, 43.2f, 13.5f },
        { "WWWWiiii", 13.5f, 1.5f, 53.7f, 13.5f },
        { "WWWWiiii", 20f, 2f, 78f, 20f },
        { "WWWWiiii", 20f, 0f, 64f, 20f },
        { "WWWWiiii", 20f, 1.5f, 74.5f, 20f },
        { "WWWWiiii", 32.7f, 3f, 125.64f, 32.7f },
        { "WWWWiiii", 32.7f, 0f, 104.64f, 32.7f },
        { "WWWWiiii", 32.7f, 1.5f, 115.14f, 32.7f },
        { "WWWWiiii", 8f, 1f, 32.6f, 8f },
        { "WWWWiiii", 8f, 0f, 25.6f, 8f },
        { "WWWWiiii", 8f, 1.5f, 36.1f, 8f },
        { "0123456789", 10f, 1f, 56f, 10f },
        { "0123456789", 10f, 0f, 47f, 10f },
        { "0123456789", 10f, 1.5f, 60.5f, 10f },
        { "0123456789", 13.5f, 1f, 72.45f, 13.5f },
        { "0123456789", 13.5f, 0f, 63.45f, 13.5f },
        { "0123456789", 13.5f, 1.5f, 76.95f, 13.5f },
        { "0123456789", 20f, 2f, 112f, 20f },
        { "0123456789", 20f, 0f, 94f, 20f },
        { "0123456789", 20f, 1.5f, 107.5f, 20f },
        { "0123456789", 32.7f, 3f, 180.69f, 32.7f },
        { "0123456789", 32.7f, 0f, 153.69f, 32.7f },
        { "0123456789", 32.7f, 1.5f, 167.19f, 32.7f },
        { "0123456789", 8f, 1f, 46.600002f, 8f },
        { "0123456789", 8f, 0f, 37.600002f, 8f },
        { "0123456789", 8f, 1.5f, 51.100002f, 8f },
        { "?", 10f, 1f, 6f, 10f },
        { "?", 10f, 0f, 6f, 10f },
        { "?", 10f, 1.5f, 6f, 10f },
        { "?", 13.5f, 1f, 8.1f, 13.5f },
        { "?", 13.5f, 0f, 8.1f, 13.5f },
        { "?", 13.5f, 1.5f, 8.1f, 13.5f },
        { "?", 20f, 2f, 12f, 20f },
        { "?", 20f, 0f, 12f, 20f },
        { "?", 20f, 1.5f, 12f, 20f },
        { "?", 32.7f, 3f, 19.619999f, 32.7f },
        { "?", 32.7f, 0f, 19.619999f, 32.7f },
        { "?", 32.7f, 1.5f, 19.619999f, 32.7f },
        { "?", 8f, 1f, 4.8f, 8f },
        { "?", 8f, 0f, 4.8f, 8f },
        { "?", 8f, 1.5f, 4.8f, 8f },
        { "\U0001F600x", 10f, 1f, 12f, 10f },
        { "\U0001F600x", 10f, 0f, 11f, 10f },
        { "\U0001F600x", 10f, 1.5f, 12.5f, 10f },
        { "\U0001F600x", 13.5f, 1f, 15.85f, 13.5f },
        { "\U0001F600x", 13.5f, 0f, 14.85f, 13.5f },
        { "\U0001F600x", 13.5f, 1.5f, 16.35f, 13.5f },
        { "\U0001F600x", 20f, 2f, 24f, 20f },
        { "\U0001F600x", 20f, 0f, 22f, 20f },
        { "\U0001F600x", 20f, 1.5f, 23.5f, 20f },
        { "\U0001F600x", 32.7f, 3f, 38.97f, 32.7f },
        { "\U0001F600x", 32.7f, 0f, 35.97f, 32.7f },
        { "\U0001F600x", 32.7f, 1.5f, 37.47f, 32.7f },
        { "\U0001F600x", 8f, 1f, 9.8f, 8f },
        { "\U0001F600x", 8f, 0f, 8.8f, 8f },
        { "\U0001F600x", 8f, 1.5f, 10.3f, 8f },
        { "Score: 12345", 10f, 1f, 63f, 10f },
        { "Score: 12345", 10f, 0f, 52f, 10f },
        { "Score: 12345", 10f, 1.5f, 68.5f, 10f },
        { "Score: 12345", 13.5f, 1f, 81.200005f, 13.5f },
        { "Score: 12345", 13.5f, 0f, 70.200005f, 13.5f },
        { "Score: 12345", 13.5f, 1.5f, 86.700005f, 13.5f },
        { "Score: 12345", 20f, 2f, 126f, 20f },
        { "Score: 12345", 20f, 0f, 104f, 20f },
        { "Score: 12345", 20f, 1.5f, 120.5f, 20f },
        { "Score: 12345", 32.7f, 3f, 203.04f, 32.7f },
        { "Score: 12345", 32.7f, 0f, 170.04f, 32.7f },
        { "Score: 12345", 32.7f, 1.5f, 186.54f, 32.7f },
        { "Score: 12345", 8f, 1f, 52.600002f, 8f },
        { "Score: 12345", 8f, 0f, 41.600002f, 8f },
        { "Score: 12345", 8f, 1.5f, 58.100002f, 8f },
        { "trailing\n", 10f, 1f, 35f, 22f },
        { "trailing\n", 10f, 0f, 28f, 22f },
        { "trailing\n", 10f, 1.5f, 38.5f, 22f },
        { "trailing\n", 13.5f, 1f, 44.8f, 29f },
        { "trailing\n", 13.5f, 0f, 37.8f, 29f },
        { "trailing\n", 13.5f, 1.5f, 48.3f, 29f },
        { "trailing\n", 20f, 2f, 70f, 42f },
        { "trailing\n", 20f, 0f, 56f, 42f },
        { "trailing\n", 20f, 1.5f, 66.5f, 42f },
        { "trailing\n", 32.7f, 3f, 112.56f, 67.4f },
        { "trailing\n", 32.7f, 0f, 91.56f, 67.4f },
        { "trailing\n", 32.7f, 1.5f, 102.06f, 67.4f },
        { "trailing\n", 8f, 1f, 29.4f, 18f },
        { "trailing\n", 8f, 0f, 22.4f, 18f },
        { "trailing\n", 8f, 1.5f, 32.9f, 18f },
        { "\nlead", 10f, 1f, 20f, 22f },
        { "\nlead", 10f, 0f, 17f, 22f },
        { "\nlead", 10f, 1.5f, 21.5f, 22f },
        { "\nlead", 13.5f, 1f, 25.95f, 29f },
        { "\nlead", 13.5f, 0f, 22.95f, 29f },
        { "\nlead", 13.5f, 1.5f, 27.45f, 29f },
        { "\nlead", 20f, 2f, 40f, 42f },
        { "\nlead", 20f, 0f, 34f, 42f },
        { "\nlead", 20f, 1.5f, 38.5f, 42f },
        { "\nlead", 32.7f, 3f, 64.59f, 67.4f },
        { "\nlead", 32.7f, 0f, 55.59f, 67.4f },
        { "\nlead", 32.7f, 1.5f, 60.09f, 67.4f },
        { "\nlead", 8f, 1f, 16.6f, 18f },
        { "\nlead", 8f, 0f, 13.6f, 18f },
        { "\nlead", 8f, 1.5f, 18.1f, 18f },
        { "The quick brown fox jumps over the lazy dog.", 10f, 1f, 233f, 10f },
        { "The quick brown fox jumps over the lazy dog.", 10f, 0f, 190f, 10f },
        { "The quick brown fox jumps over the lazy dog.", 10f, 1.5f, 254.5f, 10f },
        { "The quick brown fox jumps over the lazy dog.", 13.5f, 1f, 299.5f, 13.5f },
        { "The quick brown fox jumps over the lazy dog.", 13.5f, 0f, 256.5f, 13.5f },
        { "The quick brown fox jumps over the lazy dog.", 13.5f, 1.5f, 321f, 13.5f },
        { "The quick brown fox jumps over the lazy dog.", 20f, 2f, 466f, 20f },
        { "The quick brown fox jumps over the lazy dog.", 20f, 0f, 380f, 20f },
        { "The quick brown fox jumps over the lazy dog.", 20f, 1.5f, 444.5f, 20f },
        { "The quick brown fox jumps over the lazy dog.", 32.7f, 3f, 750.3f, 32.7f },
        { "The quick brown fox jumps over the lazy dog.", 32.7f, 0f, 621.3f, 32.7f },
        { "The quick brown fox jumps over the lazy dog.", 32.7f, 1.5f, 685.8f, 32.7f },
        { "The quick brown fox jumps over the lazy dog.", 8f, 1f, 195f, 8f },
        { "The quick brown fox jumps over the lazy dog.", 8f, 0f, 152f, 8f },
        { "The quick brown fox jumps over the lazy dog.", 8f, 1.5f, 216.5f, 8f },
    };

    [Theory]
    [MemberData(nameof(RaylibMeasurements))]
    public void Measuring_matches_raylibs_MeasureTextEx(string text, float size, float spacing, float x, float y)
    {
        var measured = TextRenderer.Measure(DefaultFont(), text, size, spacing);
        Assert.Equal(x, measured.X);
        Assert.Equal(y, measured.Y);
    }

    [Fact]
    public void Glyph_lookup_is_raylibs_first_match_with_the_last_question_mark_as_fallback()
    {
        var glyphs = new GlyphMetrics[] { new('A', 0, 0, 5), new('?', 0, 0, 6), new('A', 0, 0, 7), new('\u00e9', 0, 0, 8), new('?', 0, 0, 9) };
        var font = new FontGlyphs(10, 0, glyphs, new Rect[glyphs.Length], new TextureView(new GpuTexture(1), 8, 8));
        Assert.Equal(0, font.IndexOf('A'));
        Assert.Equal(3, font.IndexOf('\u00e9'));
        Assert.Equal(4, font.IndexOf('z'));
        Assert.Equal(4, font.IndexOf(0x1F600));
        Assert.Equal(0, FontGlyphs.Empty.IndexOf('A'));
        Assert.Equal(Vector2.Zero, TextRenderer.Measure(FontGlyphs.Empty, "abc", 10, 1));
    }

    [Fact]
    public void A_glyph_quad_is_its_padded_atlas_box_scaled_to_the_text_size()
    {
        var (device, batch, _, _) = Start();
        var font = DefaultFont(device.CreateTexture(new TextureDesc(128, 128, TextureFormat.Rgba8, Name: "font")));
        TextRenderer.DrawCodepoint(batch, font, 'A', new Vector2(3, 4), 20, Color.White);
        var i = font.IndexOf('A');
        var rec = font.Rec(i);
        var v = batch.PendingVertices.ToArray();
        Assert.Equal((3f, 4f), (v[0].X, v[0].Y));
        Assert.Equal((3f + rec.Width * 2, 4f + rec.Height * 2), (v[2].X, v[2].Y));
        Assert.Equal((rec.X / 128f, rec.Y / 128f), (v[0].U, v[0].V));
        Assert.Equal(((rec.X + rec.Width) / 128f, (rec.Y + rec.Height) / 128f), (v[2].U, v[2].V));

        // DrawTextEx skips spaces but advances over them (width x scale + spacing), and starts a line 2 px below on \n.
        TextRenderer.Draw(batch, font, "A A\nA", new Vector2(0, 0), 10, 1, Color.White);
        v = batch.PendingVertices.ToArray();
        Assert.Equal(4 + 3 * 4, v.Length);
        var space = font.Rec(font.IndexOf(' ')).Width;
        Assert.Equal(rec.Width + 1 + space + 1, v[8].X);
        Assert.Equal(12f, v[12].Y); // size 10 + line spacing 2
        Finish(device, batch);
    }

    [Fact]
    public void Text_reads_utf16_as_raylib_reads_its_utf8()
    {
        var font = DefaultFont();
        // A lone surrogate is U+FFFD in UTF-8 (one unknown glyph: the '?' fallback); a NUL ends the C string.
        Assert.Equal(TextRenderer.Measure(font, "a?", 10, 1), TextRenderer.Measure(font, "a\ud800", 10, 1));
        Assert.Equal(TextRenderer.Measure(font, "ab", 10, 1), TextRenderer.Measure(font, "ab\0cd", 10, 1));
        Assert.Equal(Vector2.Zero, TextRenderer.Measure(font, "\0ab", 10, 1));
    }
}

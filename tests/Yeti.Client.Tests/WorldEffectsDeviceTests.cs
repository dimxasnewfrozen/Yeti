using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M19 S7d (D-073): world and effects on the device, recorded without a GPU. <see cref="Batch3D"/> (billboards, ribbons,
/// raylib's 3D shapes) draws inside a 3D camera's open pass with raylib's vertices and flush points; terrain chunks bind
/// their grid once and draw each chunk's index range; the decal depth copy is recorded between the camera's sections,
/// never inside a pass. On a real GPU the goldens check the pixels.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class WorldEffectsDeviceTests
{
    private const string Vertex = """
        #version 330
        in vec3 vertexPosition;
        uniform mat4 mvp;
        uniform mat4 matView;
        uniform mat4 matProjection;
        uniform vec2 terrainChunk;
        void main() { gl_Position = mvp * matView * matProjection * vec4(vertexPosition + vec3(terrainChunk, 0.0), 1.0); }
        """;

    private const string Fragment = """
        #version 330
        uniform vec4 colDiffuse;
        out vec4 finalColor;
        void main() { finalColor = colDiffuse; }
        """;

    private static readonly RectI Target = new(0, 0, 640, 480);

    /// <summary>A recording device with a 3D camera open on it (the window, or an off-screen colour + depth target).</summary>
    private sealed class Scene : IDisposable
    {
        public readonly RecordingDevice Device = new();
        public readonly MeshDraw Camera = new();
        public readonly Batch3D Batch;
        public readonly GpuTexture Color, Depth;

        /// <param name="offscreen">Draw into an off-screen colour + depth target instead of the window.</param>
        /// <param name="eye">The camera's position (default 0,0,10).</param>
        /// <param name="attach">Attach the device to <see cref="GpuInterop"/> first, at load time as the runner does.</param>
        public Scene(bool offscreen = false, Vector3? eye = null, bool attach = false)
        {
            if (attach) GpuInterop.Attach(Device);
            Batch = new Batch3D(new Batch2D(Device));
            if (offscreen)
            {
                Color = Device.CreateTexture(new TextureDesc(Target.Width, Target.Height, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget));
                Depth = Device.CreateTexture(new TextureDesc(Target.Width, Target.Height, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget));
            }
            Assert.NotNull(Device.BeginFrame(Target.Width, Target.Height));
            var view = Matrix4x4.CreateLookAt(eye ?? new Vector3(0, 0, 10), Vector3.Zero, Vector3.UnitY);
            var projection = Matrix4x4.CreatePerspectiveFieldOfView(1f, 4f / 3f, 0.1f, 500f);
            Assert.True(Camera.BeginCamera(Device, Color, Depth, Target, ViewState.Create(view, projection, offscreen, Device.Conventions, Target, null),
                fullTarget: true, clearColor: null));
        }

        public void Finish()
        {
            Camera.EndCamera();
            Device.EndFrame(Device.FrameCommands!);
            Assert.Empty(Device.Validate());
        }

        public List<RecordedCommand> Of(params RecordedKind[] kinds) => Device.Commands.Where(c => kinds.Contains(c.Kind)).ToList();

        public PipelineDesc Pipeline(RecordedCommand bind) => Device.Describe(new GpuPipeline(bind.Handle));

        public void Dispose() => Device.Dispose();
    }

    private readonly record struct RibbonPoint(Vector3 Left, Vector3 Right, Color Color, float U);

    private static Vector3 Position(in Vertex2D v) => new(v.X, v.Y, v.Z);

    private static void Billboard(Batch3D batch, GpuTexture texture, Vector3 center, Vector3 axisX, Vector3 axisY, Vector4 uv, Color color) =>
        Batch3D.EmitBillboard(batch.Core, texture, center, axisX, axisY, uv, color.R, color.G, color.B, color.A);

    // ------------------------------------------------------------------ Batch3D: billboards

    [Fact]
    public void A_billboard_spans_its_axes_with_raylibs_corner_order_and_faces_the_viewer()
    {
        using var s = new Scene();
        var texture = s.Device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Rgba8));
        s.Batch.Begin(Batch3DTarget.ForCamera(s.Camera), DepthState.ReadOnly);
        // The camera looks down -Z: its right is +X, its up +Y. A quarter sheet frame, half extents 2 x 1.
        Billboard(s.Batch, texture, new Vector3(1, 2, 3), new Vector3(2, 0, 0), new Vector3(0, 1, 0), new Vector4(0.25f, 0.5f, 0.25f, 0.5f),
            new Color(10, 20, 30, 40));
        var v = s.Batch.PendingVertices.ToArray();
        Assert.Equal(4, v.Length);
        // Top-left, bottom-left, bottom-right, top-right, with v growing downwards.
        Assert.Equal(new Vector3(-1, 3, 3), Position(v[0]));
        Assert.Equal(new Vector3(-1, 1, 3), Position(v[1]));
        Assert.Equal(new Vector3(3, 1, 3), Position(v[2]));
        Assert.Equal(new Vector3(3, 3, 3), Position(v[3]));
        Assert.Equal((0.25f, 0.5f), (v[0].U, v[0].V));
        Assert.Equal((0.25f, 1f), (v[1].U, v[1].V));
        Assert.Equal((0.5f, 1f), (v[2].U, v[2].V));
        Assert.Equal((0.5f, 0.5f), (v[3].U, v[3].V));
        Assert.All(v, x => Assert.Equal(new Color(10, 20, 30, 40), MemoryMarshal.Cast<uint, Color>(new[] { x.Color })[0]));
        // Counter-clockwise towards the eye (+Z): front-facing, so the camera's back-face culling keeps it.
        var normal = Vector3.Cross(Position(v[1]) - Position(v[0]), Position(v[2]) - Position(v[0]));
        Assert.True(normal.Z > 0);
        s.Batch.End();
        s.Finish();

        // One indexed draw (two triangles) with the texture, in the camera's pass, depth-tested without a depth write.
        var draw = Assert.Single(s.Of(RecordedKind.DrawIndexed));
        Assert.Equal(6, draw.Counts.Count);
        Assert.Contains(s.Of(RecordedKind.BindTextures), c => c.Textures[0] == new TextureBinding(TextureUnits.Albedo, texture));
        var pipeline = s.Pipeline(s.Of(RecordedKind.BindPipeline).Last());
        Assert.Equal(DepthState.ReadOnly, pipeline.Depth);
        Assert.Equal(CullMode.Back, pipeline.Cull);
        Assert.Single(s.Of(RecordedKind.BeginPass)); // the batch drew inside the camera's section and opened none of its own
    }

    [Fact]
    public void Billboards_off_screen_keep_their_winding_and_cull_like_the_flipped_camera()
    {
        using var s = new Scene(offscreen: true);
        s.Batch.Begin(Batch3DTarget.ForCamera(s.Camera), DepthState.ReadOnly);
        Billboard(s.Batch, default, Vector3.Zero, Vector3.UnitX, Vector3.UnitY, new Vector4(0, 0, 1, 1), Color.White);
        s.Batch.End();
        s.Finish();
        var pipeline = s.Pipeline(s.Of(RecordedKind.BindPipeline).Last());
        Assert.Equal(CullMode.Front, pipeline.Cull); // the projection is flipped off-screen, which reverses the winding
        Assert.Equal(TextureFormat.Rgba16F, pipeline.Targets.Color0);
        Assert.Equal(TextureFormat.Depth24, pipeline.Targets.Depth);
    }

    // ------------------------------------------------------------------ Batch3D: ribbons

    [Fact]
    public void A_ribbon_is_a_strip_of_quads_sharing_their_edges()
    {
        using var s = new Scene();
        RibbonPoint[] points =
        [
            new(new Vector3(0, 0, 0), new Vector3(0, 1, 0), new Color(255, 0, 0, 255), 0f),
            new(new Vector3(1, 0, 0), new Vector3(1, 1, 0), new Color(0, 255, 0, 128), 0.5f),
            new(new Vector3(2, 0, 0), new Vector3(2, 1, 0), new Color(0, 0, 255, 0), 1f),
        ];
        s.Batch.Begin(Batch3DTarget.ForCamera(s.Camera), DepthState.ReadOnly, twoSided: true);
        for (var i = 1; i < points.Length; i++)
        {
            var (from, to) = (points[i - 1], points[i]);
            s.Batch.RibbonSegment(default, from.Left, from.Right, from.Color, from.U, to.Left, to.Right, to.Color, to.U);
        }
        var v = s.Batch.PendingVertices.ToArray();
        Assert.Equal(8, v.Length); // two segments, one quad each
        for (var segment = 0; segment < 2; segment++)
        {
            ref readonly var a = ref points[segment];
            ref readonly var b = ref points[segment + 1];
            var q = v.AsSpan(segment * 4, 4);
            Assert.Equal((a.Left, a.U, 0f), (Position(q[0]), q[0].U, q[0].V));
            Assert.Equal((b.Left, b.U, 0f), (Position(q[1]), q[1].U, q[1].V));
            Assert.Equal((b.Right, b.U, 1f), (Position(q[2]), q[2].U, q[2].V));
            Assert.Equal((a.Right, a.U, 1f), (Position(q[3]), q[3].U, q[3].V));
            Assert.Equal(a.Color, MemoryMarshal.Cast<uint, Color>(new[] { q[0].Color })[0]);
            Assert.Equal(b.Color, MemoryMarshal.Cast<uint, Color>(new[] { q[1].Color })[0]);
        }
        // The second segment starts on the first one's far edge: no gap.
        Assert.Equal(Position(v[1]), Position(v[4]));
        Assert.Equal(Position(v[2]), Position(v[7]));
        s.Batch.End();
        s.Finish();
        Assert.Equal(12, Assert.Single(s.Of(RecordedKind.DrawIndexed)).Counts.Count);
        Assert.Equal(CullMode.None, s.Pipeline(s.Of(RecordedKind.BindPipeline).Last()).Cull); // ribbons show both faces
    }

    // ------------------------------------------------------------------ Batch3D: flush rules

    [Fact]
    public void The_batch_flushes_where_raylib_did_and_on_pipeline_state_changes()
    {
        using var s = new Scene();
        var a = s.Device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8));
        var b = s.Device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8));
        var batch = s.Batch;
        batch.Begin(Batch3DTarget.ForCamera(s.Camera), DepthState.Default);
        var uv = new Vector4(0, 0, 1, 1);

        // A texture switch is a new draw call in the same flush (rlSetTexture).
        Billboard(batch, a, Vector3.Zero, Vector3.UnitX, Vector3.UnitY, uv, Color.White);
        Billboard(batch, b, Vector3.Zero, Vector3.UnitX, Vector3.UnitY, uv, Color.White);
        Assert.Equal(0, batch.Flushes);
        // A section with another depth state (pipeline state) draws what the last one batched.
        batch.Begin(Batch3DTarget.ForCamera(s.Camera), DepthState.ReadOnly);
        Assert.Equal(1, batch.Flushes);
        Assert.Equal(2, batch.DrawCalls);
        // A blend change flushes (rlSetBlendMode); the same blend again doesn't.
        Billboard(batch, a, Vector3.Zero, Vector3.UnitX, Vector3.UnitY, uv, Color.White);
        batch.SetBlend(Batch2D.Blend.Additive);
        batch.SetBlend(Batch2D.Blend.Additive);
        Assert.Equal(2, batch.Flushes);
        // A two-sided section flushes too and starts with the default blend.
        batch.Line(Vector3.Zero, Vector3.One, Color.White);
        batch.Begin(Batch3DTarget.ForCamera(s.Camera), DepthState.ReadOnly, twoSided: true);
        Assert.Equal(3, batch.Flushes);
        batch.Cube(Vector3.Zero, Vector3.One, Color.White);
        batch.End();
        Assert.Equal(4, batch.Flushes);
        s.Finish();

        var pipelines = s.Of(RecordedKind.BindPipeline).Select(s.Pipeline).ToList();
        Assert.Equal(DepthState.Default, pipelines[0].Depth);
        // The line draws as triangles (M20), with the section's state.
        Assert.Contains(pipelines, p => p.Depth == DepthState.ReadOnly && p.Blend == Batch2D.Blend.Additive && p.Primitive == Primitive.Triangles);
        Assert.DoesNotContain(pipelines, p => p.Primitive == Primitive.Lines);
        Assert.Equal(CullMode.None, pipelines[^1].Cull);
        Assert.Equal(Batch2D.Blend.Alpha, pipelines[^1].Blend);
        Assert.Single(s.Of(RecordedKind.BeginPass)); // every flush drew in the camera's one section
    }

    [Fact]
    public void Begin_refuses_while_the_2D_batch_has_a_section_open()
    {
        using var s = new Scene();
        var core = s.Batch.Core;
        core.Begin(new Batch2DTarget(RenderPassDesc.Swapchain(), Target, RlMatrix.Identity, RlMatrix.Identity, CullMode.None, DepthState.None));
        Assert.Throws<InvalidOperationException>(() => s.Batch.Begin(Batch3DTarget.ForCamera(s.Camera), DepthState.Default));
        core.End();
        s.Finish();
    }

    // ------------------------------------------------------------------ Batch3D: raylib's shapes

    [Fact]
    public void The_debug_shapes_tessellate_like_raylibs_rmodels()
    {
        using var s = new Scene();
        var batch = s.Batch;
        batch.Begin(Batch3DTarget.ForCamera(s.Camera), DepthState.Default);
        batch.Line(Vector3.Zero, Vector3.One, Color.Red);
        Assert.Equal(2, batch.PendingVertices.Length);
        batch.Cube(new Vector3(10, 0, 0), new Vector3(2, 4, 6), Color.Red); // 12 triangles, translated on the CPU (rlPushMatrix)
        var cube = batch.PendingVertices.ToArray()[^36..];
        Assert.Equal(new Vector3(9, -2, 3), Position(cube[0])); // front face, bottom left
        Assert.Equal((0f, 0f, 1f), (cube[0].Nx, cube[0].Ny, cube[0].Nz));
        batch.Flush();
        batch.CubeWires(Vector3.Zero, Vector3.One, Color.Red);
        Assert.Equal(24, batch.PendingVertices.Length);
        batch.Flush();
        batch.Sphere(new Vector3(0, 5, 0), 2f, 16, 16, Color.Red); // (rings + 1) x slices x 2 triangles
        Assert.Equal(17 * 16 * 6, batch.PendingVertices.Length);
        Assert.Equal(new Vector3(0, 7, 0), Position(batch.PendingVertices[0])); // the north pole, scaled and translated
        batch.Flush();
        batch.SphereWires(Vector3.Zero, 1f, 12, 16, Color.Red);
        Assert.Equal(14 * 16 * 6, batch.PendingVertices.Length);
        batch.Flush();
        batch.Grid(10, 1f);
        var grid = batch.PendingVertices.ToArray();
        Assert.Equal(11 * 4, grid.Length);
        Assert.Equal(new Color(191, 191, 191, 255), MemoryMarshal.Cast<uint, Color>(new[] { grid[0].Color })[0]); // rlColor3f(0.75)
        Assert.Equal(new Color(127, 127, 127, 255), MemoryMarshal.Cast<uint, Color>(new[] { grid[20].Color })[0]); // the centre line, 0.5
        batch.End();
        s.Finish();
    }

    // ------------------------------------------------------------------ terrain

    [Fact]
    public void Terrain_chunks_bind_the_grid_once_and_draw_each_chunks_index_range()
    {
        using var s = new Scene(attach: true);
        try
        {
            var program = GpuProgram.Compile(s.Device, Vertex, Fragment, "", "terrain test", out var log) ?? throw new InvalidOperationException(log);
            const int n = 16;
            var table = TerrainIndexTable.Build(n);
            var vertices = s.Device.CreateBuffer(new BufferDesc((n + 1) * (n + 1) * 12, BufferUsage.Vertex));
            var indices = s.Device.CreateBuffer(new BufferDesc(table.Indices.Length * 2, BufferUsage.Index));
            var height = s.Device.CreateTexture(new TextureDesc(n + 1, n + 1, TextureFormat.R32F));
            var shadow = s.Device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Depth24));
            s.Camera.SetShadowMaps(shadow, default);
            var chunk = program.Find("terrainChunk", UniformType.Vec2);

            var cmd = TerrainKind.BindChunks(s.Camera, program, vertices, n, indices, table.Indices.Length,
                [new TextureBinding(TextureUnits.TerrainHeight, height)], new BufferSlice[1]);
            (int Cx, int Cz, int Level, int Mask)[] chunks = [(0, 0, 0, 0), (1, 0, 1, 0b0001), (0, 1, 2, 0b1010)];
            foreach (var c in chunks) TerrainKind.DrawChunk(cmd, program, chunk, table, n, c.Cx, c.Cz, c.Level, c.Mask);
            s.Finish();

            // One pipeline, one position stream, one 16-bit index buffer and one texture set for the run.
            var pipeline = s.Pipeline(Assert.Single(s.Of(RecordedKind.BindPipeline)));
            Assert.Equal(Primitive.Triangles, pipeline.Primitive);
            Assert.Equal(CullMode.Back, pipeline.Cull);
            Assert.Equal(DepthState.Default, pipeline.Depth);
            var stream = Assert.Single(pipeline.Layout.Streams.ToArray());
            Assert.Equal(12, stream.Stride);
            Assert.Equal(new VertexAttribute(AttributeLocations.Position, VertexFormat.Float3, 0), Assert.Single(stream.Attributes.ToArray()));
            var vb = Assert.Single(s.Of(RecordedKind.BindVertexBuffers));
            Assert.Equal(new BufferSlice(vertices, 0, (n + 1) * (n + 1) * 12), Assert.Single(vb.Slices));
            var ib = Assert.Single(s.Of(RecordedKind.BindIndexBuffer));
            Assert.Equal(IndexFormat.UInt16, ib.IndexFormat);
            var textures = Assert.Single(s.Of(RecordedKind.BindTextures)).Textures;
            Assert.Contains(new TextureBinding(TextureUnits.TerrainHeight, height), textures);
            Assert.Contains(new TextureBinding(TextureUnits.ShadowMap, shadow), textures); // the camera's shadow atlas comes along

            // One draw per chunk, over its level's and seams' range of the shared index buffer, after its corner.
            var draws = s.Of(RecordedKind.DrawIndexed);
            Assert.Equal(chunks.Length, draws.Count);
            for (var i = 0; i < chunks.Length; i++)
            {
                var (offset, count) = table.Range(chunks[i].Level, chunks[i].Mask);
                Assert.Equal((count, 1, offset), (draws[i].Counts.Count, draws[i].Counts.Instances, draws[i].Counts.First));
            }
            var pushes = s.Of(RecordedKind.PushUniforms);
            var member = program.Reflection.Members[chunk];
            var last = MemoryMarshal.Read<Vector2>(pushes[^1].Uniforms.AsSpan(member.Offset, 8));
            Assert.Equal(new Vector2(0, n), last);
            // Everything in the camera's one section.
            Assert.Single(s.Of(RecordedKind.BeginPass));
        }
        finally
        {
            GpuInterop.Detach(s.Device);
        }
    }

    [Fact]
    public void Terrain_chunks_cast_into_a_shadow_atlas_with_depth_pipelines()
    {
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            var program = GpuProgram.Compile(device, Vertex, Fragment, "", "terrain depth test", out var log) ?? throw new InvalidOperationException(log);
            const int n = 8;
            var table = TerrainIndexTable.Build(n);
            var vertices = device.CreateBuffer(new BufferDesc((n + 1) * (n + 1) * 12, BufferUsage.Vertex));
            var indices = device.CreateBuffer(new BufferDesc(table.Indices.Length * 2, BufferUsage.Index));
            var atlas = device.CreateTexture(new TextureDesc(512, 512, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget));
            var draws = new MeshDraw();
            Assert.NotNull(device.BeginFrame(Target.Width, Target.Height));
            var light = Matrix4x4.CreateLookAt(new Vector3(0, 50, 0), Vector3.Zero, Vector3.UnitZ);
            var ortho = Matrix4x4.CreateOrthographic(64, 64, 1, 100);
            Assert.True(draws.BeginDepthTarget(device, atlas, ViewState.Create(light, ortho, true, device.Conventions, new RectI(0, 0, 256, 256), null)));
            var cmd = TerrainKind.BindChunks(draws, program, vertices, n, indices, table.Indices.Length, [], new BufferSlice[1]);
            TerrainKind.DrawChunk(cmd, program, program.Find("terrainChunk", UniformType.Vec2), table, n, 1, 1, 0, 0);
            draws.EndCamera();
            device.EndFrame(device.FrameCommands!);
            Assert.Empty(device.Validate());

            var pipeline = device.Describe(new GpuPipeline(device.Commands.Single(c => c.Kind == RecordedKind.BindPipeline).Handle));
            Assert.Equal(ColorMask.None, pipeline.ColorWrite); // depth only: no colour, no blending
            Assert.Equal(BlendState.None, pipeline.Blend);
            Assert.Equal(TextureFormat.Depth24, pipeline.Targets.Depth);
            Assert.DoesNotContain(device.Commands, c => c.Kind == RecordedKind.BindTextures
                && c.Textures.Any(t => t.Unit is TextureUnits.ShadowMap or TextureUnits.LocalShadowMap)); // the atlas is the target
            Assert.Equal(table.Range(0, 0).Count, device.Commands.Single(c => c.Kind == RecordedKind.DrawIndexed).Counts.Count);
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    // ------------------------------------------------------------------ decals

    [Fact]
    public void The_decal_depth_copy_happens_between_sections_outside_any_pass()
    {
        using var s = new Scene(offscreen: true);
        var copy = s.Device.CreateTexture(new TextureDesc(1024, 1024, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget));
        // Something already drew in the camera's section (the receivers).
        s.Batch.Begin(Batch3DTarget.ForCamera(s.Camera), DepthState.Default);
        s.Batch.Cube(Vector3.Zero, Vector3.One, Color.White);
        s.Batch.End();
        Assert.True(s.Camera.InSection);

        Assert.True(DecalRenderer.HasSceneDepth(s.Camera));
        Assert.True(DecalRenderer.CopyDepth(s.Device, s.Camera, copy, Target.Width, Target.Height));
        Assert.False(s.Camera.InSection);
        // The decals then draw in a new section that loads the target.
        s.Batch.Begin(Batch3DTarget.ForCamera(s.Camera), DepthState.None);
        s.Batch.Cube(Vector3.Zero, Vector3.One, Color.White);
        s.Batch.End();
        s.Finish(); // Validate: no upload inside a pass

        var kinds = s.Device.Commands.Select(c => c.Kind).Where(k => k is RecordedKind.BeginPass or RecordedKind.EndPass or RecordedKind.CopyTexture).ToList();
        Assert.Equal([RecordedKind.BeginPass, RecordedKind.EndPass, RecordedKind.CopyTexture, RecordedKind.BeginPass, RecordedKind.EndPass], kinds);
        var c = Assert.Single(s.Of(RecordedKind.CopyTexture));
        Assert.Equal((s.Depth.Value, copy.Value, new RectI(0, 0, Target.Width, Target.Height)), (c.Handle, c.Handle2, c.Rect));
        Assert.All(s.Of(RecordedKind.BeginPass), p => Assert.Equal(LoadOp.Load, p.Pass.Depth.Load));
    }

    [Fact]
    public void The_window_has_no_scene_depth_to_copy()
    {
        using var s = new Scene();
        var copy = s.Device.CreateTexture(new TextureDesc(16, 16, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget));
        Assert.False(DecalRenderer.HasSceneDepth(s.Camera));
        Assert.False(DecalRenderer.CopyDepth(s.Device, s.Camera, copy, 16, 16));
        s.Finish();
        Assert.Empty(s.Of(RecordedKind.CopyTexture));
    }
}

using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M19 S7a (D-073): the 3D core on the device, recorded without a GPU. A camera draws in render passes that load its
/// target (sections, between which other passes may come), the first clearing its viewport with a scissored
/// <c>ClearRect</c>; mesh draws push the uniforms raylib's <c>DrawMesh</c> set (computed with raylib's own matrix
/// math), bind 16- or 32-bit indices, cull by the pipeline (front faces off-screen, where the projection is flipped),
/// and instances come from one transient slice drawn with <c>firstInstance</c>. On a real GPU the device self-test
/// checks the matrices against raylib's <c>DrawMesh</c> bit for bit, and the goldens the pixels.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class MeshDrawTests
{
    private const string Vertex = """
        #version 330
        in vec3 vertexPosition;
        in vec3 vertexNormal;
        in mat4 instanceTransform;
        in vec4 instanceColor;
        uniform mat4 mvp;
        uniform mat4 matModel;
        uniform mat4 matNormal;
        uniform mat4 matView;
        uniform mat4 matProjection;
        uniform int instancing;
        void main() { gl_Position = mvp * vec4(vertexPosition, 1.0); }
        """;

    private const string Fragment = """
        #version 330
        uniform sampler2D texture0;
        uniform vec4 colDiffuse;
        out vec4 finalColor;
        void main() { finalColor = colDiffuse; }
        """;

    private static readonly RectI Target = new(0, 0, 640, 480);

    private sealed class Scene : IDisposable
    {
        public readonly RecordingDevice Device = new();
        public readonly MeshDraw Draws = new();
        public readonly GpuProgram Program;
        public readonly MeshGpu Mesh;

        public Scene(IndexFormat format = IndexFormat.UInt16, int indices = 36)
        {
            Program = GpuProgram.Compile(Device, Vertex, Fragment, "", "test", out var log) ?? throw new InvalidOperationException(log);
            Mesh = new MeshGpu { VertexCount = 24, IndexCount = indices, IndexFormat = format };
            Mesh.Streams[0] = Device.CreateBuffer(new BufferDesc(24 * 12, BufferUsage.Vertex));
            Mesh.Streams[2] = Device.CreateBuffer(new BufferDesc(24 * 12, BufferUsage.Vertex));
            if (indices > 0) Mesh.Indices = Device.CreateBuffer(new BufferDesc(indices * (format == IndexFormat.UInt16 ? 2 : 4), BufferUsage.Index));
        }

        public ICommandList Frame() => Device.BeginFrame(Target.Width, Target.Height)!;

        public void Dispose() => Device.Dispose();

        public IEnumerable<RecordedCommand> Of(RecordedKind kind) => Device.Commands.Where(c => c.Kind == kind);
    }

    private static ViewState View(bool offscreen = false, GpuConventions? conventions = null, RectI? viewport = null, bool scissor = false)
    {
        var view = Matrix4x4.CreateLookAt(new Vector3(3, 4, 9), Vector3.Zero, Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(1f, 4f / 3f, 0.1f, 500f);
        var rect = viewport ?? Target;
        return ViewState.Create(view, projection, offscreen, conventions ?? GpuConventions.OpenGl, rect, scissor ? rect : null);
    }

    /// <summary>Reads a pushed <c>mat4</c> back in the order it was written (raylib's).</summary>
    private static Matrix4x4 PushedMatrix(RecordedCommand push, GpuProgram program, string name)
    {
        var member = program.Reflection.Members[program.Find(name)];
        return Matrix4x4.Transpose(MemoryMarshal.Read<Matrix4x4>(push.Uniforms.AsSpan(member.Offset, 64)));
    }

    private static bool IsSet(RecordedCommand push, GpuProgram program, string name) => (push.UniformMask & (1UL << program.Find(name))) != 0;

    [Fact]
    public void A_mesh_draw_pushes_raylibs_DrawMesh_uniforms_each_draw()
    {
        using var s = new Scene();
        var frame = s.Frame();
        var state = View();
        Assert.True(s.Draws.BeginCamera(s.Device, default, default, Target, state, fullTarget: true, new Color(10, 20, 30)));
        var world = Matrix4x4.CreateScale(2f, 1f, 0.5f) * Matrix4x4.CreateRotationY(0.7f) * Matrix4x4.CreateTranslation(1, 2, 3);
        var transform = Matrix4x4.Transpose(world); // raylib's order, as MeshRendererKind keeps it
        s.Draws.Draw(s.Mesh, s.Program, transform, new Color(255, 128, 0, 255), [new TextureBinding(0, s.Device.White)], twoSided: false);
        s.Draws.Draw(s.Mesh, s.Program, Matrix4x4.Identity, Color.White, [new TextureBinding(0, s.Device.White)], twoSided: false);
        s.Draws.EndCamera();
        s.Device.EndFrame(frame);

        var pushes = s.Of(RecordedKind.PushUniforms).ToList();
        Assert.Equal(2, pushes.Count); // one block per draw
        var (model, mvp, normal) = RaylibMath.MeshMatrices(transform, state.View, state.Projection, normal: true);
        foreach (var name in new[] { "mvp", "matModel", "matNormal", "matView", "matProjection", "colDiffuse", "instancing" })
            Assert.True(IsSet(pushes[0], s.Program, name), name);
        Assert.Equal(mvp, PushedMatrix(pushes[0], s.Program, "mvp"));
        Assert.Equal(model, PushedMatrix(pushes[0], s.Program, "matModel"));
        Assert.Equal(normal, PushedMatrix(pushes[0], s.Program, "matNormal"));
        Assert.Equal(state.View, PushedMatrix(pushes[0], s.Program, "matView"));
        Assert.Equal(state.Projection, PushedMatrix(pushes[0], s.Program, "matProjection"));
        var color = s.Program.Reflection.Members[s.Program.Find("colDiffuse")];
        Assert.Equal(new Vector4(1f, 128 / 255f, 0f, 1f), MemoryMarshal.Read<Vector4>(pushes[0].Uniforms.AsSpan(color.Offset, 16)));
        // The second draw's matrices are its own (nothing carried over from a matrix stack).
        Assert.Equal(RaylibMath.MeshMatrices(Matrix4x4.Identity, state.View, state.Projection, true).Mvp, PushedMatrix(pushes[1], s.Program, "mvp"));

        // Each draw binds its pipeline, streams, indices and textures, inside the pass: the stream validates.
        Assert.Equal(2, s.Of(RecordedKind.DrawIndexed).Count());
        Assert.All(s.Of(RecordedKind.DrawIndexed), d => Assert.Equal((36, 1, 0, 0, 0), d.Counts));
        Assert.Empty(s.Device.Validate());
    }

    [Fact]
    public void The_matrix_math_is_raylibs()
    {
        // System.Numerics row vectors vs raylib's column vectors: raylib's MatrixMultiply(a, b) applies a, then b.
        var a = Matrix4x4.CreateFromYawPitchRoll(0.3f, -0.2f, 0.9f) * Matrix4x4.CreateTranslation(1, -2, 5);
        var b = Matrix4x4.CreatePerspectiveFieldOfView(1.2f, 1.5f, 0.2f, 90f);
        var product = RaylibMath.Multiply(Matrix4x4.Transpose(a), Matrix4x4.Transpose(b));
        AssertClose(Matrix4x4.Transpose(a * b), product);
        // rlLoadIdentity + rlMultMatrixf: the transpose, through a multiply by the identity.
        AssertClose(Matrix4x4.Transpose(a), RaylibMath.Load(a));
        Matrix4x4.Invert(a, out var inverse);
        AssertClose(Matrix4x4.Transpose(inverse), RaylibMath.Invert(Matrix4x4.Transpose(a)));
        // matNormal = transpose(inverse(matModel)), mvp = model then view then projection.
        var view = RaylibMath.Load(Matrix4x4.CreateLookAt(new Vector3(0, 2, 6), Vector3.Zero, Vector3.UnitY));
        var (model, mvp, normal) = RaylibMath.MeshMatrices(Matrix4x4.Transpose(a), view, Matrix4x4.Transpose(b), normal: true);
        AssertClose(Matrix4x4.Transpose(a), model);
        AssertClose(RaylibMath.Multiply(RaylibMath.Multiply(model, view), Matrix4x4.Transpose(b)), mvp);
        AssertClose(inverse, normal);
    }

    private static void AssertClose(in Matrix4x4 expected, in Matrix4x4 actual)
    {
        for (var r = 0; r < 4; r++)
            for (var c = 0; c < 4; c++)
                Assert.True(MathF.Abs(expected[r, c] - actual[r, c]) < 1e-4f, $"[{r},{c}]: {expected[r, c]} vs {actual[r, c]}");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void A_camera_loads_its_target_and_clears_its_viewport(bool fullTarget, bool clearColor)
    {
        using var s = new Scene();
        var frame = s.Frame();
        var viewport = fullTarget ? Target : new RectI(100, 50, 300, 200);
        var state = View(viewport: viewport, scissor: !fullTarget);
        Color? clear = clearColor ? new Color(1, 2, 3, 255) : null;
        s.Draws.BeginCamera(s.Device, default, default, Target, state, fullTarget, clear);
        s.Draws.EndCamera();
        s.Device.EndFrame(frame);

        var begin = Assert.Single(s.Of(RecordedKind.BeginPass));
        Assert.True(begin.Pass.IsSwapchain);
        Assert.Equal(LoadOp.Load, begin.Pass.Color0.Load); // earlier cameras' pixels stay
        Assert.Equal(LoadOp.Load, begin.Pass.Depth.Load);
        var cleared = Assert.Single(s.Of(RecordedKind.ClearRect));
        Assert.Equal(fullTarget ? Target : viewport, cleared.Rect); // scissored to the viewport unless it is the whole target
        Assert.Equal(clear, cleared.ClearColor); // no clear colour: depth only
        Assert.Equal(1f, cleared.ClearDepth);
        Assert.Equal(viewport, s.Of(RecordedKind.Viewport).Last().Rect);
        var scissor = s.Of(RecordedKind.Scissor).Last();
        Assert.Equal(fullTarget ? 0 : 1, scissor.Size); // a scissor only for a part of the target
        if (!fullTarget) Assert.Equal(viewport, scissor.Rect);
        Assert.Single(s.Of(RecordedKind.EndPass));
        Assert.Empty(s.Device.Validate());
    }

    [Fact]
    public void Instances_draw_from_one_transient_slice_with_firstInstance_per_chunk()
    {
        using var s = new Scene();
        var frame = s.Frame();
        s.Draws.BeginCamera(s.Device, default, default, Target, View(), true, null);
        var instances = new InstanceData[10];
        for (var i = 0; i < instances.Length; i++)
            instances[i] = new InstanceData { World = Matrix4x4.CreateTranslation(i, 0, 0), Color = uint.MaxValue };
        var calls = s.Draws.DrawInstanced(s.Mesh, s.Program, Color.White, [], twoSided: false, instances, maxPerDraw: 4);
        s.Draws.EndCamera();
        s.Device.EndFrame(frame);

        Assert.Equal(3, calls);
        Assert.Equal(3, s.Draws.DeviceDraws);
        var transient = Assert.Single(s.Of(RecordedKind.Transient)); // all instances in one slice ...
        Assert.Equal(10 * MeshDraw.InstanceStride, transient.Size);
        // ... bound after the mesh's two streams, as the per-instance stream of the layout ...
        var instanceBind = s.Of(RecordedKind.BindVertexBuffers).Single(b => b.Offset == 2);
        Assert.Equal(transient.Handle, instanceBind.Slices[0].Buffer.Value);
        Assert.Equal(transient.Offset, instanceBind.Slices[0].Offset);
        // ... and drawn in chunks that start at firstInstance (GL: the stream re-pointed by firstInstance × stride).
        Assert.Equal([(36, 4, 0, 0, 0), (36, 4, 0, 0, 4), (36, 2, 0, 0, 8)], s.Of(RecordedKind.DrawIndexed).Select(d => d.Counts).ToArray());
        var pipeline = s.Device.Describe(new GpuPipeline(s.Of(RecordedKind.BindPipeline).Single().Handle));
        Assert.Equal(s.Mesh.InstancedLayout, pipeline.Layout);
        Assert.True(pipeline.Layout.Streams[2].PerInstance);
        Assert.Equal(72, pipeline.Layout.Streams[2].Stride);
        Assert.Equal([10, 11, 12, 13, 14, 15], pipeline.Layout.Streams[2].Attributes.Select(a => a.Location).ToArray());
        // instancing on for the draws, off again after (raylib's draws with the program don't set it).
        var pushes = s.Of(RecordedKind.PushUniforms).ToList();
        var instancing = s.Program.Reflection.Members[s.Program.Find("instancing")].Offset;
        Assert.Equal(1, BitConverter.ToInt32(pushes[0].Uniforms, instancing));
        Assert.Equal(0, BitConverter.ToInt32(pushes[^1].Uniforms, instancing));
        Assert.Empty(s.Device.Validate()); // no upload inside the pass: the ring is fine
    }

    [Fact]
    public void Off_screen_targets_flip_the_projection_and_cull_front_faces()
    {
        using var s = new Scene();
        var color = s.Device.CreateTexture(new TextureDesc(640, 480, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget));
        var depth = s.Device.CreateTexture(new TextureDesc(640, 480, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget));
        var window = View();
        var offscreen = View(offscreen: true);
        Assert.False(window.FlipY);
        Assert.True(offscreen.FlipY);
        Assert.Equal(-window.Projection.M22, offscreen.Projection.M22); // raylib order: row 1 is Y
        Assert.Equal(CullMode.Back, window.Cull);
        Assert.Equal(CullMode.Front, offscreen.Cull);
        // A backend whose off-screen images are already top-down (SDL3) doesn't flip, so it culls back faces.
        var topDown = View(offscreen: true, conventions: new GpuConventions(false, true, true));
        Assert.False(topDown.FlipY);
        Assert.Equal(window.Projection, topDown.Projection);
        Assert.Equal(CullMode.Back, topDown.Cull);

        var frame = s.Frame();
        s.Draws.BeginCamera(s.Device, color, depth, Target, offscreen, true, new Color(0, 0, 0, 255));
        s.Draws.Draw(s.Mesh, s.Program, Matrix4x4.Identity, Color.White, [], twoSided: false);
        s.Draws.Draw(s.Mesh, s.Program, Matrix4x4.Identity, Color.White, [], twoSided: true);
        s.Draws.EndCamera();
        s.Device.EndFrame(frame);

        var pass = Assert.Single(s.Of(RecordedKind.BeginPass)).Pass;
        Assert.Equal((color, depth), (pass.Color0.Texture, pass.Depth.Texture));
        var pipelines = s.Of(RecordedKind.BindPipeline).Select(p => s.Device.Describe(new GpuPipeline(p.Handle))).ToList();
        Assert.Equal(CullMode.Front, pipelines[0].Cull);
        Assert.Equal(CullMode.None, pipelines[1].Cull); // two-sided
        Assert.All(pipelines, p =>
        {
            Assert.True(p.FrontCcw);
            Assert.Equal(new TargetFormats(TextureFormat.Rgba16F, Depth: TextureFormat.Depth24), p.Targets);
            Assert.Equal(MeshDraw.RaylibAlpha, p.Blend); // rlgl's glBlendFunc(SRC_ALPHA, ONE_MINUS_SRC_ALPHA), colour and alpha
            Assert.Equal(DepthState.Default, p.Depth);
        });
        Assert.Empty(s.Device.Validate()); // the pipelines' formats match the pass
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 4)]
    public void Indices_bind_in_the_meshs_format(bool wide, int bytes)
    {
        var format = wide ? IndexFormat.UInt32 : IndexFormat.UInt16;
        using var s = new Scene(format, indices: 300_000);
        var frame = s.Frame();
        s.Draws.BeginCamera(s.Device, default, default, Target, View(), true, null);
        s.Draws.Draw(s.Mesh, s.Program, Matrix4x4.Identity, Color.White, [], false);
        s.Draws.EndCamera();
        s.Device.EndFrame(frame);

        var bind = Assert.Single(s.Of(RecordedKind.BindIndexBuffer));
        Assert.Equal(format, bind.IndexFormat);
        Assert.Equal(300_000 * bytes, bind.Slices[0].Size);
        Assert.Equal((300_000, 1, 0, 0, 0), Assert.Single(s.Of(RecordedKind.DrawIndexed)).Counts);
        Assert.Empty(s.Device.Validate());
    }

    [Fact]
    public void A_mesh_without_indices_draws_its_vertices()
    {
        using var s = new Scene(indices: 0);
        var frame = s.Frame();
        s.Draws.BeginCamera(s.Device, default, default, Target, View(), true, null);
        s.Draws.Draw(s.Mesh, s.Program, Matrix4x4.Identity, Color.White, [], false);
        s.Draws.EndCamera();
        s.Device.EndFrame(frame);

        Assert.Empty(s.Of(RecordedKind.BindIndexBuffer));
        Assert.Equal((24, 1, 0, 0, 0), Assert.Single(s.Of(RecordedKind.Draw)).Counts);
        Assert.Empty(s.Device.Validate());
    }

    [Fact]
    public void A_camera_draws_in_sections_that_other_passes_can_come_between()
    {
        using var s = new Scene();
        var frame = s.Frame();
        var viewport = new RectI(100, 50, 300, 200);
        s.Draws.BeginCamera(s.Device, default, default, Target, View(viewport: viewport, scissor: true), false, new Color(1, 2, 3, 255));
        s.Draws.Draw(s.Mesh, s.Program, Matrix4x4.Identity, Color.White, [], false); // continues the first section
        s.Draws.EndSection(); // a hook's 2D drawing would open its own pass on the target here
        Assert.False(s.Draws.InSection);
        s.Device.BeginRenderPass(RenderPassDesc.Swapchain());
        s.Device.EndRenderPass();
        s.Draws.Draw(s.Mesh, s.Program, Matrix4x4.Identity, Color.White, [], false); // opens a new section
        s.Draws.Yield();
        s.Draws.EndCamera();
        s.Device.EndFrame(frame);

        var passes = s.Of(RecordedKind.BeginPass).ToList();
        Assert.Equal(3, passes.Count); // section, the other pass, section
        Assert.All(passes, p => Assert.Equal(LoadOp.Load, p.Pass.Color0.Load));
        Assert.Single(s.Of(RecordedKind.ClearRect)); // the camera clears once, in its first section
        // Each section sets the camera's viewport and scissor again (a pass starts with the whole target).
        var commands = s.Device.Commands.ToList();
        var second = commands.FindLastIndex(c => c.Kind == RecordedKind.BeginPass);
        Assert.Equal(viewport, commands.Skip(second).First(c => c.Kind == RecordedKind.Viewport).Rect);
        Assert.Equal(viewport, commands.Skip(second).First(c => c.Kind == RecordedKind.Scissor).Rect);
        Assert.Equal(2, s.Of(RecordedKind.DrawIndexed).Count());
        Assert.Empty(s.Device.Validate());
    }

    [Fact]
    public void Two_d_in_a_3D_stage_draws_inside_the_cameras_section()
    {
        using var s = new Scene();
        var batch = new Batch2D(s.Device);
        var frame = s.Frame();
        s.Draws.BeginCamera(s.Device, default, default, Target, View(), true, null);
        s.Draws.Draw(s.Mesh, s.Program, Matrix4x4.Identity, Color.White, [], false);
        // What RenderPass's 2D calls do with the camera on the device: join its section instead of opening a pass.
        s.Draws.EnsureSection();
        batch.Begin(new Batch2DTarget(s.Draws.Pass, Target, RlMatrix.Identity, RlMatrix.Identity, CullMode.Back, DepthState.Default,
            ExternalPass: true));
        Shapes2D.Rectangle(batch, 10, 10, 50, 20, Color.Red);
        batch.End(); // flushes into the section, and leaves it open
        Assert.True(s.Draws.InSection);
        s.Draws.Draw(s.Mesh, s.Program, Matrix4x4.Identity, Color.White, [], false);
        s.Draws.EndCamera();
        s.Device.EndFrame(frame);

        Assert.Single(s.Of(RecordedKind.BeginPass)); // one pass for the meshes and the 2D between them
        Assert.Single(s.Of(RecordedKind.EndPass));
        Assert.Equal(3, s.Of(RecordedKind.DrawIndexed).Count()); // mesh, the 2D quad, mesh
        Assert.Empty(s.Device.Validate()); // the 2D pipelines match the camera's targets
    }

    [Fact]
    public void Blending_is_raylibs_BLEND_ALPHA_for_colour_and_alpha()
    {
        // rlgl: glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA), so alpha uses the colour factors (not One for alpha).
        var alpha = BlendState.Alpha;
        Assert.Equal((BlendFactor.SrcAlpha, BlendFactor.OneMinusSrcAlpha), (alpha.SrcRgb, alpha.DstRgb));
        Assert.Equal((BlendFactor.SrcAlpha, BlendFactor.OneMinusSrcAlpha), (alpha.SrcAlpha, alpha.DstAlpha));
        Assert.Equal(alpha, MeshDraw.RaylibAlpha); // opaque and transparent 3D
        Assert.Equal(alpha, Batch2D.Blend.Alpha); // 2D, also inside 3D stages
    }

    [Fact]
    public void Draws_need_an_open_camera_and_a_kind_that_allows_the_device()
    {
        using var s = new Scene();
        Assert.False(s.Draws.BeginCamera(s.Device, default, default, Target, View(), true, null)); // no frame
        Assert.Throws<InvalidOperationException>(() => s.Draws.Draw(s.Mesh, s.Program, Matrix4x4.Identity, Color.White, [], false));
        var frame = s.Frame();
        s.Draws.BeginCamera(s.Device, default, default, Target, View(), true, null);
        Assert.True(s.Draws.Active);
        var previous = s.Draws.Allow(false); // a kind still on raylib's path (S7b–S7d)
        Assert.True(previous);
        Assert.False(s.Draws.Active);
        s.Draws.Allow(previous);
        s.Draws.EndCamera();
        Assert.False(s.Draws.Active);
        s.Device.EndFrame(frame);
    }

    [Fact]
    public void Mesh_layouts_are_made_once_and_hash_by_value()
    {
        var mesh = new MeshGpu { VertexCount = 3 };
        mesh.Streams[0] = new GpuBuffer(1);
        mesh.Streams[1] = new GpuBuffer(2);
        Assert.Same(mesh.Layout, mesh.Layout); // no allocation per draw
        Assert.Same(mesh.InstancedLayout, mesh.InstancedLayout);
        var other = new MeshGpu { VertexCount = 9 };
        other.Streams[0] = new GpuBuffer(7);
        other.Streams[1] = new GpuBuffer(8);
        Assert.Equal(mesh.Layout, other.Layout); // same streams: one pipeline for both
        Assert.Equal(mesh.Layout.GetHashCode(), other.Layout.GetHashCode());
        Assert.NotEqual(mesh.Layout, mesh.InstancedLayout);
        Assert.Equal(3, mesh.InstancedLayout.Streams.Count);
    }
}

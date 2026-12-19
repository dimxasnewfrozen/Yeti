using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M19 S7b (D-073): shadow atlases on the device, recorded without a GPU. An atlas is one depth-only render pass that
/// clears it (load op, no <c>ClearRect</c>); every tile (cascade, spot light, point light face) is a viewport in that
/// pass, drawn with depth pipelines (no colour writes, no blending, back faces culled: an atlas is never flipped) and
/// the light camera's unflipped matrices; casters raylib still draws end the section, and the next device draw reopens
/// it loading the depth. Nothing uploads inside the pass, and the atlases being drawn are never bound for sampling.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class ShadowAtlasPassTests
{
    private const string Vertex = """
        #version 330
        in vec3 vertexPosition;
        in vec2 vertexTexCoord;
        in mat4 instanceTransform;
        in vec4 instanceColor;
        uniform mat4 mvp;
        uniform mat4 matModel;
        uniform mat4 matView;
        uniform mat4 matProjection;
        uniform int instancing;
        out vec2 fragTexCoord;
        void main() { fragTexCoord = vertexTexCoord; gl_Position = mvp * vec4(vertexPosition, 1.0); }
        """;

    private const string Fragment = """
        #version 330
        in vec2 fragTexCoord;
        uniform sampler2D texture0;
        uniform vec4 colDiffuse;
        out vec4 finalColor;
        void main() { finalColor = vec4(1.0); }
        """;

    private const int Tile = 256;

    private sealed class Scene : IDisposable
    {
        public readonly RecordingDevice Device = new();
        public readonly MeshDraw Draws = new();
        public readonly GpuProgram Program;
        public readonly MeshGpu Mesh;
        public readonly GpuTexture Atlas;

        public Scene(int columns = 2, int rows = 2)
        {
            Program = GpuProgram.Compile(Device, Vertex, Fragment, "", "depth", out var log) ?? throw new InvalidOperationException(log);
            Mesh = new MeshGpu { VertexCount = 24, IndexCount = 36, IndexFormat = IndexFormat.UInt16 };
            Mesh.Streams[0] = Device.CreateBuffer(new BufferDesc(24 * 12, BufferUsage.Vertex));
            Mesh.Streams[1] = Device.CreateBuffer(new BufferDesc(24 * 8, BufferUsage.Vertex));
            Mesh.Indices = Device.CreateBuffer(new BufferDesc(36 * 2, BufferUsage.Index));
            Atlas = Device.CreateTexture(new TextureDesc(columns * Tile, rows * Tile, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget));
        }

        public ICommandList Frame() => Device.BeginFrame(1280, 720)!;

        public void Dispose() => Device.Dispose();

        public IEnumerable<RecordedCommand> Of(RecordedKind kind) => Device.Commands.Where(c => c.Kind == kind);

        public List<PipelineDesc> Pipelines() => Of(RecordedKind.BindPipeline).Select(p => Device.Describe(new GpuPipeline(p.Handle))).ToList();

        /// <summary>The commands recorded inside render passes.</summary>
        public IEnumerable<RecordedCommand> InsidePasses()
        {
            var inside = false;
            foreach (var c in Device.Commands)
            {
                if (c.Kind == RecordedKind.BeginPass) inside = true;
                else if (c.Kind == RecordedKind.EndPass) inside = false;
                else if (inside) yield return c;
            }
        }
    }

    private static Matrix4x4 PushedMatrix(RecordedCommand push, GpuProgram program, string name)
    {
        var member = program.Reflection.Members[program.Find(name)];
        return Matrix4x4.Transpose(MemoryMarshal.Read<Matrix4x4>(push.Uniforms.AsSpan(member.Offset, 64)));
    }

    private static (Matrix4x4 View, Matrix4x4 Projection) Cascade(int k)
    {
        var view = Matrix4x4.CreateLookAt(new Vector3(10 + k, 40, 5), new Vector3(k, 0, 0), Vector3.UnitY);
        return (view, CameraView.GlOrthographic(8f * (k + 1), 8f * (k + 1), 0f, 120f));
    }

    [Fact]
    public void Cascades_are_viewports_of_one_depth_pass_that_clears_the_atlas()
    {
        using var s = new Scene();
        var frame = s.Frame();
        Assert.True(ShadowAtlasPass.Begin(s.Draws, s.Device, s.Atlas));
        Assert.True(s.Draws.DepthOnly);
        var instances = new InstanceData[5];
        for (var i = 0; i < instances.Length; i++) instances[i] = new InstanceData { World = Matrix4x4.CreateTranslation(i, 0, 0), Color = uint.MaxValue };
        for (var k = 0; k < 4; k++)
        {
            var (view, projection) = Cascade(k);
            ShadowAtlasPass.SetTile(s.Draws, view, projection, ShadowAtlasPass.Tile(k, 2, Tile));
            s.Draws.Draw(s.Mesh, s.Program, Matrix4x4.Identity, Color.White, [new TextureBinding(0, s.Device.White)], twoSided: false);
            s.Draws.DrawInstanced(s.Mesh, s.Program, Color.White, [new TextureBinding(0, s.Device.White)], twoSided: false, instances, 64);
        }
        s.Draws.EndCamera();
        Assert.False(s.Draws.DepthOnly);
        s.Device.EndFrame(frame);

        // One pass on the atlas: depth only, cleared by its load op (no ClearRect), stored.
        var begin = Assert.Single(s.Of(RecordedKind.BeginPass)).Pass;
        Assert.Equal(0, begin.ColorCount);
        Assert.False(begin.IsSwapchain);
        Assert.Equal(s.Atlas, begin.Depth.Texture);
        Assert.Equal(LoadOp.Clear, begin.Depth.Load);
        Assert.Equal(1f, begin.Depth.ClearDepth);
        Assert.Equal(StoreOp.Store, begin.Depth.Store);
        Assert.Empty(s.Of(RecordedKind.ClearRect));
        Assert.Single(s.Of(RecordedKind.EndPass));

        // The whole atlas first, then each cascade's tile (GL rows from the bottom), with no scissor.
        Assert.Equal(
            [new RectI(0, 0, 512, 512), new RectI(0, 0, Tile, Tile), new RectI(Tile, 0, Tile, Tile), new RectI(0, Tile, Tile, Tile), new RectI(Tile, Tile, Tile, Tile)],
            s.Of(RecordedKind.Viewport).Select(v => v.Rect).ToArray());
        Assert.All(s.Of(RecordedKind.Scissor), c => Assert.Equal(0, c.Size));

        // Depth pipelines: no colour target or writes, no blending, raylib's depth test, back faces culled.
        Assert.All(s.Pipelines(), p =>
        {
            Assert.Equal(new TargetFormats(TextureFormat.None, Depth: TextureFormat.Depth24), p.Targets);
            Assert.Equal(ColorMask.None, p.ColorWrite);
            Assert.Equal(BlendState.None, p.Blend);
            Assert.Equal(DepthState.Default, p.Depth);
            Assert.Equal(CullMode.Back, p.Cull);
            Assert.True(p.FrontCcw);
        });

        // Each tile's draws get its light camera, unflipped (the depth range and the biases stay GL's).
        var pushes = s.Of(RecordedKind.PushUniforms).Where(p => (p.UniformMask & (1UL << s.Program.Find("matView"))) != 0).ToList();
        Assert.Equal(8, pushes.Count);
        for (var k = 0; k < 4; k++)
        {
            var (view, projection) = Cascade(k);
            Assert.Equal(RaylibMath.Load(view), PushedMatrix(pushes[2 * k], s.Program, "matView"));
            Assert.Equal(RaylibMath.Load(projection), PushedMatrix(pushes[2 * k], s.Program, "matProjection"));
            Assert.Equal(RaylibMath.Load(projection), PushedMatrix(pushes[2 * k + 1], s.Program, "matProjection"));
        }

        // No uploads in the pass (instances come from the transient ring), and the atlas isn't bound for sampling.
        Assert.DoesNotContain(s.InsidePasses(), c => c.Kind is RecordedKind.UpdateBuffer or RecordedKind.UpdateTexture
            or RecordedKind.GenerateMipmaps or RecordedKind.CopyTexture);
        Assert.All(s.Of(RecordedKind.BindTextures), b => Assert.DoesNotContain(b.Textures, t => t.Texture == s.Atlas || t.Unit >= LitShader.ShadowSlot));
        Assert.Empty(s.Device.Validate());
    }

    [Fact]
    public void A_point_lights_six_faces_are_six_viewports_of_the_same_pass()
    {
        using var s = new Scene(columns: 3, rows: 3); // 2 spot tiles + 6 faces: a 3×3 grid
        Assert.Equal((3, 3), ShadowMath.Grid(8));
        var frame = s.Frame();
        ShadowAtlasPass.Begin(s.Draws, s.Device, s.Atlas);
        var light = new Vector3(2, 3, -1);
        const int first = 2;
        for (var face = 0; face < 6; face++)
        {
            var fit = ShadowMath.PointFace(light, face, 15f, 0.1f, Tile);
            ShadowAtlasPass.SetTile(s.Draws, fit.View, fit.Projection, ShadowAtlasPass.Tile(first + face, 3, Tile));
            s.Draws.Draw(s.Mesh, s.Program, Matrix4x4.Identity, Color.White, [], twoSided: false);
        }
        s.Draws.EndCamera();
        s.Device.EndFrame(frame);

        Assert.Single(s.Of(RecordedKind.BeginPass));
        var tiles = s.Of(RecordedKind.Viewport).Skip(1).Select(v => v.Rect).ToArray();
        Assert.Equal(
            [new RectI(2 * Tile, 0, Tile, Tile), new RectI(0, Tile, Tile, Tile), new RectI(Tile, Tile, Tile, Tile),
             new RectI(2 * Tile, Tile, Tile, Tile), new RectI(0, 2 * Tile, Tile, Tile), new RectI(Tile, 2 * Tile, Tile, Tile)],
            tiles);
        var pushes = s.Of(RecordedKind.PushUniforms).ToList();
        for (var face = 0; face < 6; face++)
            Assert.Equal(RaylibMath.Load(ShadowMath.PointFace(light, face, 15f, 0.1f, Tile).View), PushedMatrix(pushes[face], s.Program, "matView"));
        Assert.Equal(6, s.Of(RecordedKind.DrawIndexed).Count());
        Assert.Empty(s.Device.Validate());
    }

    [Fact]
    public void Casters_raylib_draws_end_the_section_and_the_next_device_draw_reopens_it_loading_the_depth()
    {
        using var s = new Scene();
        var frame = s.Frame();
        ShadowAtlasPass.Begin(s.Draws, s.Device, s.Atlas);
        var (view, projection) = Cascade(0);
        ShadowAtlasPass.SetTile(s.Draws, view, projection, ShadowAtlasPass.Tile(0, 2, Tile));
        s.Draws.Draw(s.Mesh, s.Program, Matrix4x4.Identity, Color.White, [], twoSided: false);
        s.Draws.EndSection(); // a pass of its own on the target (a hook's 2D section) between tiles
        ShadowAtlasPass.SetTile(s.Draws, view, projection, ShadowAtlasPass.Tile(1, 2, Tile)); // no section: set when it opens
        Assert.False(s.Draws.InSection);
        s.Draws.Draw(s.Mesh, s.Program, Matrix4x4.Identity, Color.White, [], twoSided: true);
        s.Draws.EndCamera();
        s.Device.EndFrame(frame);

        var passes = s.Of(RecordedKind.BeginPass).Select(b => b.Pass).ToList();
        Assert.Equal(2, passes.Count);
        Assert.Equal(LoadOp.Clear, passes[0].Depth.Load); // the atlas is cleared once ...
        Assert.Equal(LoadOp.Load, passes[1].Depth.Load); // ... and the second section keeps what the first drew
        Assert.Equal(passes[0].Depth.Texture, passes[1].Depth.Texture);
        var commands = s.Device.Commands.ToList();
        var second = commands.FindLastIndex(c => c.Kind == RecordedKind.BeginPass);
        Assert.Equal(ShadowAtlasPass.Tile(1, 2, Tile), commands.Skip(second).First(c => c.Kind == RecordedKind.Viewport).Rect);
        Assert.Equal(CullMode.None, s.Pipelines()[^1].Cull); // two-sided casters: no culling, as raylib's path turned it off
        Assert.Empty(s.Device.Validate());
    }

    [Fact]
    public void A_camera_after_an_atlas_draws_colour_again()
    {
        using var s = new Scene();
        var frame = s.Frame();
        ShadowAtlasPass.Begin(s.Draws, s.Device, s.Atlas);
        s.Draws.Draw(s.Mesh, s.Program, Matrix4x4.Identity, Color.White, [], twoSided: false);
        s.Draws.EndCamera();
        var camera = ViewState.Create(Matrix4x4.Identity, Matrix4x4.Identity, false, GpuConventions.OpenGl, new RectI(0, 0, 1280, 720), null);
        s.Draws.BeginCamera(s.Device, default, default, new RectI(0, 0, 1280, 720), camera, true, null);
        s.Draws.SetShadowMaps(s.Atlas, default);
        s.Draws.Draw(s.Mesh, s.Program, Matrix4x4.Identity, Color.White, [], twoSided: false);
        s.Draws.EndCamera();
        s.Device.EndFrame(frame);

        var pipelines = s.Pipelines();
        Assert.Equal(ColorMask.None, pipelines[0].ColorWrite);
        Assert.Equal(ColorMask.All, pipelines[1].ColorWrite);
        Assert.Equal(MeshDraw.RaylibAlpha, pipelines[1].Blend);
        // The lit pass samples the atlas on unit 14.
        Assert.Contains(s.Of(RecordedKind.BindTextures).Last().Textures, t => t.Unit == LitShader.ShadowSlot && t.Texture == s.Atlas);
        Assert.Empty(s.Device.Validate());
    }

    [Fact]
    public void A_shadow_view_is_never_flipped()
    {
        var (view, projection) = Cascade(1);
        var state = ViewState.Shadow(view, projection, new RectI(0, 0, Tile, Tile));
        Assert.False(state.FlipY);
        Assert.Equal(CullMode.Back, state.Cull);
        Assert.Equal(RaylibMath.Load(projection), state.Projection);
        Assert.Null(state.Scissor);
    }
}

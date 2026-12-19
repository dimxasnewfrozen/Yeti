using System.Numerics;
using System.Text;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Testing;

namespace Yeti.Client.Tests;

/// <summary>
/// M19 S11 (docs/design/backend-abstraction.md 5.1): command-stream snapshots. A small deterministic frame is recorded on
/// the <see cref="RecordingDevice"/> through the real renderers (the window clear, <see cref="Batch2D"/> sections,
/// <see cref="MeshDraw"/> cameras and a shadow atlas, <see cref="Batch3D"/>, a depth copy between sections), written
/// as text (passes, pipelines, bindings, uniform members, draw counts) and compared with the snapshot in git
/// (<c>Snapshots/*.txt</c>). A change that alters what a frame records shows up as a diff of that file.
/// </summary>
/// <remarks>
/// The text holds no vertex or uniform bytes, only sizes and member names: those depend on the platform's float math
/// (sin and cos), and the goldens check the pixels. Handles are named by their first appearance (t1, b1, s1, p1).
/// To accept a change, run the tests with <c>YETI_UPDATE_SNAPSHOTS=1</c>: the snapshots in the source tree are rewritten.
/// </remarks>
[Collection(GpuInteropCollection.Name)]
public class CommandStreamSnapshotTests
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

    [Fact]
    public void A_2D_frame_records_the_snapshot()
    {
        using var device = new RecordingDevice();
        var start = device.Commands.Count;
        var commands = device.BeginFrame(Target.Width, Target.Height)!;
        ClientRunner.ClearWindow(commands, new Color(20, 30, 40));
        var batch = new Batch2D(device);
        var texture = device.CreateTexture(new TextureDesc(16, 8, TextureFormat.Rgba8, Name: "sprite"));

        // The window: shapes, a textured quad, a scissored additive section.
        batch.Begin(Batch2D.ForSurface(Window()));
        Shapes2D.Rectangle(batch, 10, 20, 100, 50, new Color(255, 0, 0));
        Shapes2D.CircleV(batch, new Vector2(300, 200), 40, new Color(0, 255, 0));
        Shapes2D.LineEx(batch, new Vector2(0, 0), new Vector2(640, 480), 3, Color.White);
        Shapes2D.TexturePro(batch, new TextureView(texture, 16, 8), new Rect(0, 0, 16, 8), new Rect(400, 50, 64, 32), Vector2.Zero, 30f, Color.White);
        batch.SetScissor(new RectI(100, 100, 200, 100));
        batch.SetBlend(Batch2D.Blend.Additive);
        Shapes2D.Rectangle(batch, 150, 150, 60, 60, new Color(10, 20, 200, 128));
        batch.End();

        // An off-screen target cleared by its first section.
        var color = device.CreateTexture(new TextureDesc(128, 64, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "target"));
        var depth = device.CreateTexture(new TextureDesc(128, 64, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "target depth"));
        batch.Begin(Batch2D.ForSurface(RenderSurface.Target(new DeviceTarget(color, depth, 128, 64), 128, 64).WithClear(new Color(0, 0, 0, 0))));
        Shapes2D.Rectangle(batch, 4, 4, 32, 16, new Color(255, 255, 0));
        batch.End();

        device.EndFrame(commands);
        Assert.Empty(device.Validate());
        Snapshot.Match("frame-2d", CommandStream.Describe(device, start));
    }

    [Fact]
    public void A_3D_frame_records_the_snapshot()
    {
        using var device = new RecordingDevice();
        var program = GpuProgram.Compile(device, Vertex, Fragment, "", "lit", out var log) ?? throw new InvalidOperationException(log);
        var mesh = new MeshGpu { VertexCount = 24, IndexCount = 36 };
        mesh.Streams[0] = device.CreateBuffer(new BufferDesc(24 * 12, BufferUsage.Vertex, Name: "positions"));
        mesh.Streams[2] = device.CreateBuffer(new BufferDesc(24 * 12, BufferUsage.Vertex, Name: "normals"));
        mesh.Indices = device.CreateBuffer(new BufferDesc(36 * 2, BufferUsage.Index, Name: "indices"));
        var atlas = device.CreateTexture(new TextureDesc(1024, 512, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "atlas"));
        var color = device.CreateTexture(new TextureDesc(640, 480, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene"));
        var depth = device.CreateTexture(new TextureDesc(640, 480, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene depth"));
        var copy = device.CreateTexture(new TextureDesc(640, 480, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "depth copy"));
        var start = device.Commands.Count;
        var commands = device.BeginFrame(Target.Width, Target.Height)!;
        var draws = new MeshDraw();
        var world = Matrix4x4.CreateScale(2f, 1f, 0.5f) * Matrix4x4.CreateRotationY(0.7f) * Matrix4x4.CreateTranslation(1, 2, 3);
        var transform = Matrix4x4.Transpose(world);

        // A shadow atlas: one depth pass, two tiles.
        Assert.True(ShadowAtlasPass.Begin(draws, device, atlas));
        for (var tile = 0; tile < 2; tile++)
        {
            var lightView = Matrix4x4.CreateLookAt(new Vector3(5, 10, 5 - tile), Vector3.Zero, Vector3.UnitY);
            ShadowAtlasPass.SetTile(draws, lightView, Matrix4x4.CreateOrthographic(20, 20, 0.1f, 50), ShadowAtlasPass.Tile(tile, 2, 512));
            draws.Draw(mesh, program, transform, Color.White, [new TextureBinding(TextureUnits.Albedo, device.White)], twoSided: false);
        }
        draws.EndCamera();

        // The camera: off-screen (flipped), cleared on first use, with the atlas bound.
        var view = Matrix4x4.CreateLookAt(new Vector3(3, 4, 9), Vector3.Zero, Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(1f, 4f / 3f, 0.1f, 500f);
        Assert.True(draws.BeginCamera(device, color, depth, Target, ViewState.Create(view, projection, offscreen: true, device.Conventions, Target, null),
            fullTarget: true, clearColor: new Color(10, 20, 30), targetClear: new Color(0, 0, 0)));
        draws.SetShadowMaps(atlas, default);
        draws.Draw(mesh, program, transform, new Color(255, 128, 0), [new TextureBinding(TextureUnits.Albedo, device.White)], twoSided: true);
        InstanceData[] instances =
        [
            new() { World = Matrix4x4.CreateTranslation(0, 0, 0), Color = InstanceData.Pack(Color.White) },
            new() { World = Matrix4x4.CreateTranslation(2, 0, 0), Color = InstanceData.Pack(Color.White) },
            new() { World = Matrix4x4.CreateTranslation(4, 0, 0), Color = InstanceData.Pack(Color.White) },
        ];
        draws.DrawInstanced(mesh, program, Color.White, [new TextureBinding(TextureUnits.Albedo, device.White)], false, instances, maxPerDraw: 2);
        // The decal depth copy between two sections, then 3D debug shapes in the camera's next section.
        Assert.True(DecalRenderer.CopyDepth(device, draws, copy, 640, 480));
        var batch = new Batch3D(new Batch2D(device));
        batch.Begin(Batch3DTarget.ForCamera(draws), DepthState.Default);
        batch.Line(Vector3.Zero, Vector3.UnitY, Color.White);
        batch.Cube(new Vector3(0, 1, 0), Vector3.One, new Color(0, 0, 255));
        batch.End();
        draws.EndCamera();

        device.EndFrame(commands);
        Assert.Empty(device.Validate());
        Snapshot.Match("frame-3d", CommandStream.Describe(device, start));
    }

    private static RenderSurface Window()
    {
        var window = new Window("snapshot", Target.Width, Target.Height);
        return RenderSurface.Window(window);
    }

    /// <summary>The recorded commands as text (see the class remarks).</summary>
    private static class CommandStream
    {
        private static readonly IFormatProvider Inv = System.Globalization.CultureInfo.InvariantCulture;

        public static string Describe(RecordingDevice device, int from)
        {
            var names = new Dictionary<(char, uint), string>();
            string Name(char kind, uint handle)
            {
                if (handle == 0) return "-";
                if (!names.TryGetValue((kind, handle), out var name))
                    names[(kind, handle)] = name = kind + (names.Keys.Count(k => k.Item1 == kind) + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                return name;
            }
            string Tex(GpuTexture t) => Name('t', t.Value);
            static string R(RectI r) => $"{r.X},{r.Y} {r.Width}x{r.Height}";
            static string C(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}{c.A:X2}";

            var text = new StringBuilder();
            var indent = "";
            var commands = device.Commands;
            for (var i = from; i < commands.Count; i++)
            {
                var c = commands[i];
                var line = c.Kind switch
                {
                    RecordedKind.BeginFrame => $"frame {c.Rect.Width}x{c.Rect.Height}",
                    RecordedKind.EndFrame => "end frame",
                    RecordedKind.BeginPass => Pass(c.Pass, Tex),
                    RecordedKind.EndPass => "end pass",
                    RecordedKind.Viewport => $"viewport {R(c.Rect)}",
                    RecordedKind.Scissor => c.Size == 0 ? "scissor off" : $"scissor {R(c.Rect)}",
                    RecordedKind.ClearRect => $"clear {R(c.Rect)} color {(c.ClearColor is { } cc ? C(cc) : "-")} depth {(c.ClearDepth is { } d ? d.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : "-")}",
                    RecordedKind.BindPipeline => Pipeline(device.Describe(new GpuPipeline(c.Handle)), s => Name('s', s.Value)),
                    RecordedKind.BindVertexBuffers => $"vertex buffers @{c.Offset}: " + string.Join(", ", c.Slices.Select(s => $"{Name('b', s.Buffer.Value)}+{s.Offset}:{s.Size}")),
                    RecordedKind.BindIndexBuffer => $"index buffer {Name('b', c.Slices[0].Buffer.Value)}+{c.Slices[0].Offset}:{c.Slices[0].Size} {c.IndexFormat}",
                    RecordedKind.BindTextures => "textures " + string.Join(", ", c.Textures.Select(t => $"{t.Unit}={Tex(t.Texture)}{(t.Sampler.IsNull ? "" : "/" + Name('m', t.Sampler.Value))}")),
                    RecordedKind.PushUniforms => $"uniforms {Name('s', c.Handle)}: " + string.Join(" ", Members(device, c)),
                    RecordedKind.Draw => $"draw {c.Counts.Count} x{c.Counts.Instances} first {c.Counts.First} instance {c.Counts.FirstInstance}",
                    RecordedKind.DrawIndexed => $"draw indexed {c.Counts.Count} x{c.Counts.Instances} first {c.Counts.First} base {c.Counts.BaseVertex} instance {c.Counts.FirstInstance}",
                    RecordedKind.Transient => $"transient {c.Size} bytes",
                    RecordedKind.UpdateBuffer => $"update buffer {Name('b', c.Handle)}+{c.Offset}:{c.Size}",
                    RecordedKind.UpdateTexture => $"update texture {Name('t', c.Handle)} {R(c.Rect)} mip {c.Mip}",
                    RecordedKind.GenerateMipmaps => $"mipmaps {Name('t', c.Handle)}",
                    RecordedKind.CopyTexture => $"copy {Name('t', c.Handle)} -> {Name('t', c.Handle2)} {R(c.Rect)}",
                    RecordedKind.Readback => $"readback {Name('t', c.Handle)}",
                    RecordedKind.Timestamp => $"timestamp {c.Offset}",
                    RecordedKind.Destroy => $"destroy {c.Text}",
                    _ => c.Kind.ToString(),
                };
                if (c.Kind == RecordedKind.EndPass) indent = "";
                text.Append(indent).Append(line).Append('\n');
                if (c.Kind == RecordedKind.BeginPass) indent = "  ";
            }
            return text.ToString();
        }

        private static string Pass(in RenderPassDesc pass, Func<GpuTexture, string> tex)
        {
            var text = new StringBuilder($"pass \"{pass.Name}\"");
            if (pass.IsSwapchain) text.Append(" swapchain");
            for (var i = 0; i < pass.ColorCount; i++)
            {
                var a = pass.Color(i);
                text.Append(Inv, $" color{i}={(a.Texture.IsNull ? "window" : tex(a.Texture))}:{a.Load}");
                if (a.Load == LoadOp.Clear) text.Append(Inv, $"(#{a.ClearColor.R:X2}{a.ClearColor.G:X2}{a.ClearColor.B:X2}{a.ClearColor.A:X2})");
            }
            if (!pass.Depth.Texture.IsNull || pass.IsSwapchain)
                text.Append(Inv, $" depth={(pass.Depth.Texture.IsNull ? "window" : tex(pass.Depth.Texture))}:{pass.Depth.Load}");
            return text.ToString();
        }

        private static string Pipeline(in PipelineDesc p, Func<GpuShader, string> shader)
        {
            var layout = string.Join(" | ", p.Layout.Streams.Select(s =>
                (s.PerInstance ? "instance " : "") + string.Join(",", s.Attributes.Select(a => $"{a.Location}:{a.Format}"))));
            var blend = p.Blend.Enabled ? $"{p.Blend.SrcRgb}/{p.Blend.DstRgb}" : "off";
            var depth = p.Depth.Test ? $"{p.Depth.Compare}{(p.Depth.Write ? "+write" : "")}" : p.Depth.Write ? "write" : "off";
            return $"pipeline {shader(p.Shader)} [{layout}] {p.Primitive} blend {blend} depth {depth} cull {p.Cull} colour {p.ColorWrite} targets {p.Targets.Color0}/{p.Targets.Depth}";
        }

        private static IEnumerable<string> Members(RecordingDevice device, RecordedCommand c)
        {
            var members = device.Reflect(new GpuShader(c.Handle)).Members;
            for (var m = 0; m < members.Count && m < 64; m++)
                if ((c.UniformMask & (1UL << m)) != 0) yield return members[m].Name;
        }
    }

    /// <summary>Compares text with a snapshot file (<c>Snapshots/&lt;name&gt;.txt</c>), or rewrites it with <c>YETI_UPDATE_SNAPSHOTS=1</c>.</summary>
    private static class Snapshot
    {
        public static void Match(string name, string actual)
        {
            var file = name + ".txt";
            if (Environment.GetEnvironmentVariable("YETI_UPDATE_SNAPSHOTS") == "1")
            {
                var root = SdkBoundary.FindRepoRoot(AppContext.BaseDirectory) ?? throw new InvalidOperationException("Yeti.slnx not found.");
                var path = Path.Combine(root, "tests", "Yeti.Client.Tests", "Snapshots", file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, actual);
                return;
            }
            var expectedPath = Path.Combine(AppContext.BaseDirectory, "Snapshots", file);
            Assert.True(File.Exists(expectedPath), $"No snapshot {file}: run the tests with YETI_UPDATE_SNAPSHOTS=1 to write it.");
            var expected = File.ReadAllText(expectedPath).Replace("\r\n", "\n", StringComparison.Ordinal);
            if (expected == actual) return;
            var actualPath = Path.Combine(AppContext.BaseDirectory, "Snapshots", name + ".actual.txt");
            File.WriteAllText(actualPath, actual);
            var e = expected.Split('\n');
            var a = actual.Split('\n');
            var line = 0;
            while (line < e.Length && line < a.Length && e[line] == a[line]) line++;
            Assert.Fail($"The {name} command stream differs from its snapshot at line {line + 1}:\n  expected: {(line < e.Length ? e[line] : "(end)")}\n"
                + $"  actual:   {(line < a.Length ? a[line] : "(end)")}\nThe whole stream is in {actualPath}. If the change is intended, run with YETI_UPDATE_SNAPSHOTS=1.");
        }
    }
}

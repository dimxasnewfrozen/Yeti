using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests.Graph;

/// <summary>
/// M23b B0 (D-077): two-pass Hi-Z occlusion of meshlet draws as recorded, with no GPU. A camera with an occlusion key
/// draws its meshlet draws as early passes; <see cref="MeshDraw.FinishOcclusion"/> ends the section, builds the Hi-Z
/// pyramid (one compute pass per level, from the camera's depth) and replays them as late passes in a new section, with
/// the pyramid's levels and the visibility buffer in their push words. The graph orders it: the pyramid's levels written
/// by compute and read by the late pass, the visibility read by the early pass and written by the late one. The first
/// frame has no history; the next one does. Atlases and cameras without a key draw in one pass.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class MeshletOcclusionTests
{
    private const string Vertex = """
        #version 330
        in vec3 vertexPosition;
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
        uniform vec4 colDiffuse;
        uniform vec3 viewPos;
        out vec4 finalColor;
        void main() { finalColor = colDiffuse; }
        """;

    private static readonly RectI Target = new(0, 0, 320, 200);

    private sealed record Scene(RecordingDevice Device, RecordingDevice2 V2, FrameRecorder Recorder, GpuProgram Lit, GpuProgram Depth, MeshGpu Mesh,
        GpuTexture Color, GpuTexture DepthTarget, GpuTexture Atlas);

    private static Scene Make()
    {
        var device = new RecordingDevice
        {
            Caps = new GpuCaps(8192, 4, TimestampQueries: false, SamplerObjects: true, FramesInFlight: 2, DebugGroups: true, Compute: true, StorageBuffers: true,
                IndirectDraws: true, Textures3D: true),
            Conventions = GpuConventions.Native,
        };
        var v2 = new RecordingDevice2(device) { Caps2 = GraphTestKit.Full with { Features = GraphTestKit.Full.Features | GpuFeatures2.MeshShaders | GpuFeatures2.DrawIndirectCount } };
        GpuProgram Program(string name, V2ProgramKind kind)
        {
            var program = GpuProgram.Compile(device, Vertex, Fragment, "", name, out var log) ?? throw new InvalidOperationException(log);
            program.V2 = new V2Twin(v2.CreateShader2(new ShaderDesc2("", "", name + " (v2)")).Shader, kind, false, program, "")
            {
                Meshlet = v2.CreateShader2(new ShaderDesc2("", "", name + " (meshlets, v2)")).Shader,
            };
            return program;
        }
        var (positions, indices) = Yeti.Tests.Shared.MeshletTestMeshes.Grid(16);
        var data = new MeshData { VertexCount = positions.Length / 3, TriangleCount = indices.Length / 3, Vertices = positions, Indices = [.. indices.Select(i => (ushort)i)] };
        var meshlets = Graphics.MeshletBuilder.Build(data)!;
        var words = MeshletBuffer.Build(data, meshlets, meshIndices: false);
        var mesh = new MeshGpu { VertexCount = data.VertexCount, IndexCount = indices.Length };
        mesh.Streams[0] = device.CreateBuffer(new BufferDesc(positions.Length * 4, BufferUsage.Vertex, Name: "positions"));
        mesh.Indices = device.CreateBuffer(new BufferDesc(indices.Length * 2, BufferUsage.Index, Name: "indices"));
        mesh.Meshlets = new MeshletGpu
        {
            Buffer = device.CreateBuffer(new BufferDesc(words.Length * 4, BufferUsage.Storage, Name: "meshlets"), MemoryMarshal.AsBytes(words.AsSpan())),
            Count = meshlets.Meshlets.Length, Cpu = meshlets, OpaqueColors = true,
        };
        return new Scene(device, v2, new FrameRecorder(v2), Program("lit", V2ProgramKind.Lit), Program("shadow", V2ProgramKind.Depth), mesh,
            device.CreateTexture(new TextureDesc(Target.Width, Target.Height, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene")),
            device.CreateTexture(new TextureDesc(Target.Width, Target.Height, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene depth")),
            device.CreateTexture(new TextureDesc(512, 512, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "atlas")));
    }

    private static ViewState View(RecordingDevice device) => ViewState.Create(Matrix4x4.CreateLookAt(new Vector3(8, 6, 30), new Vector3(8, 0, 8), Vector3.UnitY),
        Matrix4x4.CreatePerspectiveFieldOfView(1f, 1.6f, 0.1f, 500f), offscreen: true, device.Conventions, Target, null);

    /// <summary>The push words of every meshlet draw in the log, in order (32 words each).</summary>
    private static List<uint[]> Pushes(Scene s) =>
        [.. s.V2.Log.Where(l => l.StartsWith("push 0 128 ", StringComparison.Ordinal))
            .Select(l => MemoryMarshal.Cast<byte, uint>(Convert.FromHexString(l["push 0 128 ".Length..]).AsSpan()).ToArray())];

    /// <summary>Records one frame: an atlas with one meshlet draw, then the camera (key 5 unless <paramref name="key"/>) with two.</summary>
    private static void Frame(Scene s, MeshDraw draws, int key = 5)
    {
        var frame = s.Device.BeginFrame(Target.Width, Target.Height)!;
        s.Recorder.Begin(frame);
        Assert.True(ShadowAtlasPass.Begin(draws, s.Device, s.Atlas));
        ShadowAtlasPass.SetTile(draws, Matrix4x4.CreateLookAt(new Vector3(5, 10, 5), Vector3.Zero, Vector3.UnitY), Matrix4x4.CreateOrthographic(40, 40, 0.1f, 50),
            ShadowAtlasPass.Tile(0, 2, 256));
        draws.Draw(s.Mesh, s.Depth, Matrix4x4.Identity, Color.White, [], twoSided: false);
        draws.EndCamera();
        draws.OcclusionKey = key;
        Assert.True(draws.BeginCamera(s.Device, s.Color, s.DepthTarget, Target, View(s.Device), fullTarget: true, clearColor: new Color(0, 0, 0)));
        draws.Draw(s.Mesh, s.Lit, Matrix4x4.Identity, Color.White, [], twoSided: false);
        draws.DrawInstanced(s.Mesh, s.Lit, Color.White, [], twoSided: false,
            [new InstanceData { World = Matrix4x4.CreateTranslation(20, 0, 0) }, new InstanceData { World = Matrix4x4.CreateTranslation(-20, 0, 0) }], 64);
        draws.EndCamera(); // the late passes run here
        Assert.Equal(-1, draws.OcclusionKey); // one camera's key
        s.Recorder.Execute();
        s.Device.EndFrame(frame);
    }

    [Fact]
    public void A_camera_draws_its_meshlets_in_an_early_and_a_late_pass_around_the_hi_z_pyramid()
    {
        var s = Make();
        var draws = new MeshDraw { Meshlets = new MeshletRendering { Mode = MeshletRenderingMode.Auto } };
        GpuInterop.Recorder = s.Recorder;
        try
        {
            Frame(s, draws);
            Assert.True(s.Recorder.LastFrameUsedGraph, string.Join("; ", s.Recorder.Graph.Errors));
            var count = (uint)s.Mesh.Meshlets!.Count;
            var pushes = Pushes(s);
            Assert.Equal(5, pushes.Count); // the atlas's draw, two early, two late
            const uint early = MeshDraw.MeshletEarly, late = MeshDraw.MeshletLate, none = MeshDraw.MeshletNoHistory;
            Assert.Equal(0u, pushes[0][4] & (early | late)); // the atlas: one pass
            Assert.Equal(early | none, pushes[1][4] & (early | late | none)); // the first frame has no history
            Assert.Equal(early | none, pushes[2][4] & (early | late | none));
            Assert.Equal(late | none, pushes[3][4] & (early | late | none));
            Assert.Equal(late | none, pushes[4][4] & (early | late | none));
            // Each draw's visibility words: the single draw's meshlets, then the instanced draw's meshlets × 2 instances.
            Assert.Equal(0u, pushes[1][MeshletOcclusion.BaseWord]);
            Assert.Equal(count, pushes[2][MeshletOcclusion.BaseWord]);
            Assert.Equal(pushes[1][MeshletOcclusion.BaseWord], pushes[3][MeshletOcclusion.BaseWord]);
            Assert.Equal(pushes[2][MeshletOcclusion.BaseWord], pushes[4][MeshletOcclusion.BaseWord]);
            // The late passes name the pyramid: 80×50 level-0 texels (4×4 blocks of 320×200) down to 1×1, 7 levels.
            var (levels, w0, h0) = MeshletOcclusion.Pyramid(Target.Width, Target.Height);
            Assert.Equal((7, 80, 50), (levels, w0, h0));
            Assert.Equal((uint)levels, pushes[3][MeshletOcclusion.LevelsWord]);
            Assert.Equal(80u | 50u << 16, pushes[3][MeshletOcclusion.SizeWord]);
            Assert.Equal(80f, BitConverter.UInt32BitsToSingle(pushes[3][MeshletOcclusion.ScaleWord]));
            Assert.Equal(0u, pushes[1][MeshletOcclusion.LevelsWord]); // the early pass doesn't read it
            Assert.Equal(2, s.V2.Log.Count(l => l.StartsWith("draw mesh tasks", StringComparison.Ordinal) && l.EndsWith("x2x1", StringComparison.Ordinal))); // early and late
            Assert.Equal(1, draws.Occlusion!.Builds);

            // The passes: the camera's early section, one compute pass per level, the camera's late section.
            var graph = s.Recorder.Graph;
            var names = Enumerable.Range(0, graph.PassCount).Select(graph.DescribePass).ToList();
            var first = names.FindIndex(p => p.StartsWith("Render camera", StringComparison.Ordinal));
            var second = names.FindLastIndex(p => p.StartsWith("Render camera", StringComparison.Ordinal));
            Assert.True(second > first);
            for (var k = 0; k < levels; k++) Assert.StartsWith($"Compute meshlet hi-z {k}", names[first + 1 + k], StringComparison.Ordinal);
            Assert.Equal(first + 1 + levels, second);
            Assert.Contains("Sampled:scene depth", names[first + 1], StringComparison.Ordinal); // level 0 reads the camera's depth
            Assert.Contains("StorageRead:#", names[first], StringComparison.Ordinal); // the visibility (buffers are imported unnamed)
            Assert.Contains("StorageWrite:#", names[second], StringComparison.Ordinal);
            Assert.Contains("StorageRead:meshlet hi-z 0", names[second], StringComparison.Ordinal);
            // The late pass waits for the pyramid's last level (written by compute, read by the task stage) and for the
            // early pass's reads of the visibility before it writes it.
            Assert.Contains(graph.BarriersBefore(second).ToArray(), b => !b.IsBuffer && (b.SrcStage & GraphStage.ComputeShader) != 0
                && (b.DstStage & GraphStage.VertexShader) != 0);
            Assert.Contains(graph.BarriersBefore(second).ToArray(), b => b.IsBuffer && (b.SrcStage & GraphStage.VertexShader) != 0
                && (b.DstAccess & GraphAccess.ShaderStorageWrite) != 0);

            // The next frame has a history: no NoHistory flag, the same visibility words.
            s.V2.Log.Clear();
            Frame(s, draws);
            Assert.True(s.Recorder.LastFrameUsedGraph, string.Join("; ", s.Recorder.Graph.Errors));
            pushes = Pushes(s);
            Assert.Equal(early, pushes[1][4] & (early | late | none));
            Assert.Equal(late, pushes[3][4] & (early | late | none));
            Assert.Equal(count, pushes[2][MeshletOcclusion.BaseWord]);
            Assert.Equal(2, draws.Occlusion.Builds);
            // A frame without the key draws in one pass and builds nothing.
            s.V2.Log.Clear();
            Frame(s, draws, key: -1);
            pushes = Pushes(s);
            Assert.Equal(3, pushes.Count);
            Assert.All(pushes, p => Assert.Equal(0u, p[4] & (early | late)));
            Assert.Equal(2, draws.Occlusion.Builds);
            Assert.Equal(1, draws.Occlusion.ViewCount);
        }
        finally
        {
            GpuInterop.Recorder = null;
            draws.Unload();
        }
    }

    [Fact]
    public void Occlusion_stays_off_without_its_setting_and_for_draws_that_do_not_write_depth()
    {
        var s = Make();
        var draws = new MeshDraw { Meshlets = new MeshletRendering { Mode = MeshletRenderingMode.Auto, OcclusionCulling = false } };
        GpuInterop.Recorder = s.Recorder;
        try
        {
            Frame(s, draws);
            Assert.All(Pushes(s), p => Assert.Equal(0u, p[4] & (MeshDraw.MeshletEarly | MeshDraw.MeshletLate)));
            Assert.Null(draws.Occlusion);

            draws.Meshlets.OcclusionCulling = true;
            s.V2.Log.Clear();
            var frame = s.Device.BeginFrame(Target.Width, Target.Height)!;
            s.Recorder.Begin(frame);
            draws.OcclusionKey = 9;
            Assert.True(draws.BeginCamera(s.Device, s.Color, s.DepthTarget, Target, View(s.Device), fullTarget: true, clearColor: new Color(0, 0, 0)));
            draws.DrawWithState(s.Mesh, s.Lit, Matrix4x4.Identity, Color.White, [], DepthState.ReadOnly, draws.View.Cull);
            Assert.Equal(0, draws.PendingLateDraws);
            draws.EndCamera();
            s.Recorder.Execute();
            s.Device.EndFrame(frame);
            Assert.Equal(0, draws.Occlusion!.Builds);
        }
        finally
        {
            GpuInterop.Recorder = null;
            draws.Unload();
        }
    }
}

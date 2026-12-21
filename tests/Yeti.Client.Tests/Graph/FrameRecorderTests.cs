using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests.Graph;

/// <summary>
/// M23 A6 (D-077; docs/design/native-vulkan.md D6 step 3): the frame skeleton on the render graph. A deterministic frame
/// (the window clear, a compute pass, a shadow atlas and a 3D camera drawn by <see cref="MeshDraw"/>, a decal depth copy,
/// a pass reading the compute pass's buffer, the scene composited on the window, then UI) is recorded by the
/// <see cref="FrameRecorder"/> through the real renderers and run as one graph: on the portable tier as v1 islands whose
/// stream is exactly the one the device got before; on the full tier as graph render and compute passes in v1's
/// conventions with derived barriers, the window's passes and the work outside passes as islands. M23 A6b: on a device that
/// hands the graph its back buffer (the native one), the window's passes are graph passes too, and the renderer draws the
/// window flipped like an off-screen target, so the back buffer is top row first.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class FrameRecorderTests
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

    private const string Kernel = """
        #version 450
        layout(local_size_x = 64) in;
        layout(std430, binding = 0) buffer Values { uint values[]; };
        layout(std430, binding = 3) readonly buffer Input { uint input[]; };
        uniform int scale;
        void main() { values[gl_GlobalInvocationID.x] = input[0] * uint(scale); }
        """;

    private const string StorageVertex = """
        #version 450
        in vec2 vertexPosition;
        void main() { gl_Position = vec4(vertexPosition, 0.0, 1.0); }
        """;

    private const string StorageFragment = """
        #version 450
        layout(std430, binding = 2) readonly buffer Lights { vec4 lights[]; };
        out vec4 finalColor;
        void main() { finalColor = lights[0]; }
        """;

    private static readonly GpuCaps Sdl3Like = new(8192, 4, TimestampQueries: false, SamplerObjects: true, FramesInFlight: 2, DebugGroups: true,
        Compute: true, StorageBuffers: true, IndirectDraws: true, Textures3D: true);

    private static readonly RectI Target = new(0, 0, 640, 480);

    private sealed class Scene
    {
        public required RecordingDevice Device { get; init; }
        public required GpuProgram Program { get; init; }
        public required MeshGpu Mesh { get; init; }
        public required GpuTexture Atlas { get; init; }
        public required GpuTexture Color { get; init; }
        public required GpuTexture Depth { get; init; }
        public required GpuTexture Copy { get; init; }
        public required GpuShader Kernel { get; init; }
        public required GpuComputePipeline Compute { get; init; }
        public required GpuPipeline Lights { get; init; }
        public required GpuBuffer Values { get; init; }
        public required GpuBuffer Input { get; init; }
    }

    private static Scene Make(GpuConventions? conventions = null, GpuCaps? caps = null)
    {
        var device = new RecordingDevice { Caps = caps ?? Sdl3Like, Conventions = conventions ?? GpuConventions.OpenGl };
        var program = GpuProgram.Compile(device, Vertex, Fragment, "", "lit", out var log) ?? throw new InvalidOperationException(log);
        var mesh = new MeshGpu { VertexCount = 24, IndexCount = 36 };
        mesh.Streams[0] = device.CreateBuffer(new BufferDesc(24 * 12, BufferUsage.Vertex, Name: "positions"));
        mesh.Streams[2] = device.CreateBuffer(new BufferDesc(24 * 12, BufferUsage.Vertex, Name: "normals"));
        mesh.Indices = device.CreateBuffer(new BufferDesc(36 * 2, BufferUsage.Index, Name: "indices"));
        var kernel = device.CreateComputeShader(new ComputeShaderDesc(Kernel, "simulate"));
        Assert.True(kernel.Ok, kernel.Log);
        var lights = device.CreateShader(new ShaderDesc(StorageVertex, StorageFragment, "lights"));
        Assert.True(lights.Ok, lights.Log);
        var positions = new VertexLayout(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));
        return new Scene
        {
            Device = device,
            Program = program,
            Mesh = mesh,
            Atlas = device.CreateTexture(new TextureDesc(1024, 512, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "atlas")),
            Color = device.CreateTexture(new TextureDesc(640, 480, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene")),
            Depth = device.CreateTexture(new TextureDesc(640, 480, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene depth")),
            Copy = device.CreateTexture(new TextureDesc(640, 480, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "depth copy")),
            Kernel = kernel.Shader,
            Compute = device.GetComputePipeline(new ComputePipelineDesc(kernel.Shader)),
            Lights = device.GetPipeline(new PipelineDesc(lights.Shader, positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true,
                ColorMask.All, new TargetFormats(TextureFormat.Rgba16F, Depth: TextureFormat.Depth24))),
            Values = device.CreateBuffer(new BufferDesc(256, BufferUsage.Storage, Name: "values")),
            Input = device.CreateBuffer(new BufferDesc(16, BufferUsage.Storage, Name: "input")),
        };
    }

    /// <summary>One frame of the scene, recorded on whatever <see cref="GpuInterop.Commands"/> gives (the recorder, or the device itself).</summary>
    private static void DrawFrame(Scene s)
    {
        var device = s.Device;
        var cmd = GpuInterop.Commands(device)!;
        ClientRunner.ClearWindow(cmd, new Color(20, 30, 40));

        // A compute pass (GPU particles), its buffer read by a later draw.
        cmd.BeginComputePass([StorageBinding.Of(0, s.Values)], "simulate");
        cmd.BindComputePipeline(s.Compute);
        cmd.BindStorage([StorageBinding.Of(3, s.Input)]);
        var reflection = device.Reflect(s.Kernel);
        Span<byte> block = stackalloc byte[reflection.BlockSize];
        var uniforms = new UniformWriter(s.Kernel, reflection, block);
        uniforms.Set(reflection.Find("scale"), 3);
        cmd.PushUniforms(uniforms.Done());
        cmd.Dispatch(1);
        cmd.EndComputePass();

        // A draw reading the compute pass's buffer as storage (the next pass: a buffer barrier on the full tier).
        cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(s.Color), new DepthAttachment(s.Depth), Name: "particles"));
        cmd.BindPipeline(s.Lights);
        cmd.BindStorage([StorageBinding.Of(2, s.Values)]);
        var slice = cmd.Transient(24, BufferUsage.Vertex, out var data);
        MemoryMarshal.Cast<byte, Vector2>(data)[0] = new Vector2(-1, -1);
        cmd.BindVertexBuffers(0, [slice]);
        cmd.Draw(3);
        cmd.EndRenderPass();

        // A shadow atlas, then the camera reading it (the snapshot test's 3D frame).
        var draws = new MeshDraw();
        var transform = Matrix4x4.Transpose(Matrix4x4.CreateScale(2f, 1f, 0.5f) * Matrix4x4.CreateTranslation(1, 2, 3));
        Assert.True(ShadowAtlasPass.Begin(draws, device, s.Atlas));
        ShadowAtlasPass.SetTile(draws, Matrix4x4.CreateLookAt(new Vector3(5, 10, 5), Vector3.Zero, Vector3.UnitY),
            Matrix4x4.CreateOrthographic(20, 20, 0.1f, 50), ShadowAtlasPass.Tile(0, 2, 512));
        draws.Draw(s.Mesh, s.Program, transform, Color.White, [new TextureBinding(TextureUnits.Albedo, device.White)], twoSided: false);
        draws.EndCamera();
        var view = Matrix4x4.CreateLookAt(new Vector3(3, 4, 9), Vector3.Zero, Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(1f, 4f / 3f, 0.1f, 500f);
        Assert.True(draws.BeginCamera(device, s.Color, s.Depth, Target, ViewState.Create(view, projection, offscreen: true, device.Conventions, Target, null),
            fullTarget: true, clearColor: new Color(10, 20, 30), targetClear: new Color(0, 0, 0)));
        draws.SetShadowMaps(s.Atlas, default);
        draws.Draw(s.Mesh, s.Program, transform, new Color(255, 128, 0), [new TextureBinding(TextureUnits.Albedo, device.White)], twoSided: true);
        Assert.True(DecalRenderer.CopyDepth(device, draws, s.Copy, 640, 480)); // work outside passes: an island on both tiers
        draws.EndCamera();

        // The scene on the window (the post composite), then UI.
        var batch = new Batch2D(device);
        batch.Begin(Batch2D.ForSurface(Window()));
        Shapes2D.TexturePro(batch, new TextureView(s.Color, 640, 480), new Rect(0, 0, 640, -480), new Rect(0, 0, 640, 480), Vector2.Zero, 0f, Color.White);
        batch.End();
        batch.Begin(Batch2D.ForSurface(Window()));
        Shapes2D.Rectangle(batch, 10, 20, 100, 50, new Color(255, 0, 0));
        batch.End();
    }

    private static RenderSurface Window() => RenderSurface.Window(new Window("frame graph", Target.Width, Target.Height));

    /// <summary>Records one frame through <paramref name="recorder"/> (null: straight to the device) and returns its commands as text.</summary>
    private static List<string> Frame(Scene s, FrameRecorder? recorder, bool markers = false)
    {
        var device = s.Device;
        var start = device.Commands.Count;
        GpuInterop.Recorder = recorder;
        try
        {
            var cmd = device.BeginFrame(Target.Width, Target.Height)!;
            recorder?.Begin(cmd);
            DrawFrame(s);
            recorder?.Execute();
            device.EndFrame(cmd);
        }
        finally
        {
            GpuInterop.Recorder = null;
        }
        return Describe(device, start, markers);
    }

    /// <summary>
    /// The device's commands from <paramref name="start"/> as text: everything that reaches the GPU, the set uniform members'
    /// bytes included; debug groups, timestamps and transient allocations left out.
    /// </summary>
    private static List<string> Describe(RecordingDevice device, int start, bool markers = false)
    {
        var lines = new List<string>();
        var commands = device.Commands;
        for (var i = start; i < commands.Count; i++)
        {
            var c = commands[i];
            // The full tier's graph labels and times its passes (not the renderer's marks); transient allocations happen as
            // the frame records (CPU-side, before the passes replay). With markers, labels and timestamps are compared too.
            if (c.Kind is RecordedKind.Transient) continue;
            if (!markers && c.Kind is RecordedKind.PushDebugGroup or RecordedKind.PopDebugGroup or RecordedKind.Timestamp) continue;
            var line = new StringBuilder();
            line.Append(c.Kind).Append(' ').Append(c.Text).Append(' ').Append(c.Handle).Append(' ').Append(c.Handle2).Append(' ').Append(c.Offset).Append(' ').Append(c.Size)
                .Append(' ').Append(c.Rect).Append(' ').Append(c.Mip).Append(' ').Append(c.IndexFormat).Append(' ').Append(c.Counts).Append(' ')
                .Append(c.ClearColor).Append(' ').Append(c.ClearDepth).Append(' ').Append(c.UniformMask);
            if (c.Kind == RecordedKind.BeginPass) line.Append(' ').Append(c.Pass);
            foreach (var x in c.Slices) line.Append(' ').Append(x);
            foreach (var x in c.Textures) line.Append(' ').Append(x);
            foreach (var x in c.Storage) line.Append(' ').Append(x);
            if (c.Kind == RecordedKind.PushUniforms)
            {
                var members = device.Reflect(new GpuShader(c.Handle)).Members;
                for (var m = 0; m < members.Count; m++)
                    if (m < 64 && (c.UniformMask & (1UL << m)) != 0)
                        line.Append(' ').Append(Convert.ToHexString(c.Uniforms, members[m].Offset, members[m].Size));
            }
            lines.Add(line.ToString());
        }
        return lines;
    }

    private static List<string> Passes(RenderGraph graph)
    {
        var passes = new List<string>();
        for (var i = 0; i < graph.PassCount; i++) passes.Add(graph.DescribePass(i));
        return passes;
    }

    [Fact]
    public void On_the_portable_tier_every_pass_is_an_island_and_the_device_gets_the_same_stream()
    {
        // Two fresh scenes, so handles match: one drawn straight to its device, one through the recorder's graph.
        // The renderer's own debug groups and timestamps included: by default the graph adds none (M23a review).
        var direct = Frame(Make(), null, markers: true);
        var s = Make();
        var recorder = new FrameRecorder(GpuDevice2.For(s.Device));
        Assert.Equal(GpuTier.Portable, recorder.Device.Caps2.Tier);

        var graphed = Frame(s, recorder, markers: true);

        Assert.True(recorder.LastFrameUsedGraph);
        Assert.Equal(direct, graphed);
        Assert.Empty(s.Device.Validate());
        // Only what the frame writes is declared (static meshes and textures need no barriers); buffers have no names in
        // the graph (#n); the window's passes are named after the swapchain.
        Assert.Equal(
        [
            "Island window clear",
            "Island simulate: IslandWrite:#1",
            "Island particles: IslandWrite:scene, IslandWrite:scene depth, IslandRead:#1",
            "Island shadow atlas: IslandWrite:atlas",
            "Island camera: IslandWrite:scene, IslandWrite:scene depth, IslandRead:atlas",
            "Island commands: IslandRead:scene depth, IslandWrite:depth copy",
            "Island swapchain: IslandRead:scene",
            "Island swapchain",
        ], Passes(recorder.Graph));
    }

    /// <summary>
    /// A small steady frame recorded straight on <paramref name="cmd"/>: the profiler's marks and a debug group around a
    /// compute pass, then a draw reading its buffer (no renderer objects, so the frame itself allocates nothing).
    /// </summary>
    private static void SteadyFrame(Scene s, ICommandList cmd)
    {
        cmd.Timestamp(0);
        cmd.PushDebugGroup("simulate group");
        cmd.BeginComputePass([StorageBinding.Of(0, s.Values)], "simulate");
        cmd.BindComputePipeline(s.Compute);
        cmd.BindStorage([StorageBinding.Of(3, s.Input)]);
        cmd.Dispatch(1);
        cmd.EndComputePass();
        cmd.PopDebugGroup();
        cmd.Timestamp(1);
        cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(s.Color), new DepthAttachment(s.Depth), Name: "particles"));
        cmd.BindPipeline(s.Lights);
        cmd.BindStorage([StorageBinding.Of(2, s.Values)]);
        var slice = cmd.Transient(24, BufferUsage.Vertex, out _);
        cmd.BindVertexBuffers(0, [slice]);
        cmd.Draw(3);
        cmd.EndRenderPass();
    }

    private static void RunSteady(Scene s, FrameRecorder? recorder)
    {
        s.Device.Clear(); // the device's command list keeps its capacity
        var cmd = s.Device.BeginFrame(Target.Width, Target.Height)!;
        recorder?.Begin(cmd);
        SteadyFrame(s, recorder ?? cmd);
        recorder?.Execute();
        s.Device.EndFrame(cmd);
    }

    [Fact]
    public void A_steady_portable_frame_adds_no_labels_timestamps_or_allocations_by_default()
    {
        var timed = Sdl3Like with { TimestampQueries = true, TimestampsPerFrame = 64 }; // GL's capacity, with compute
        var direct = Make(caps: timed);
        var s = Make(caps: timed);
        var recorder = new FrameRecorder(GpuDevice2.For(s.Device));
        Assert.Equal(GpuTier.Portable, recorder.Device.Caps2.Tier);
        Assert.True(recorder.Device.Caps2.Has(GpuFeatures2.Timestamps)); // GL-like: it could time its passes, and doesn't
        for (var i = 0; i < 4; i++)
        {
            RunSteady(direct, null);
            RunSteady(s, recorder);
        }

        // Exactly the renderer's stream: its own two timestamps and one group, nothing of the graph's.
        Assert.True(recorder.LastFrameUsedGraph);
        Assert.Equal(Describe(direct.Device, 0, markers: true), Describe(s.Device, 0, markers: true));
        Assert.Equal(2, s.Device.Commands.Count(c => c.Kind == RecordedKind.Timestamp));
        Assert.Equal(1, s.Device.Commands.Count(c => c.Kind == RecordedKind.PushDebugGroup));
        // The recorder, the graph and the adapter allocate nothing on top of what the recording device itself does.
        Assert.Equal(Yeti.Testing.Allocations.Fewest(() => RunSteady(direct, null)), Yeti.Testing.Allocations.Fewest(() => RunSteady(s, recorder)));

        // The debug report's switch turns the graph's labels and timings on: two passes, a label and two marks each.
        recorder.PortableMarkers = true;
        RunSteady(s, recorder);
        Assert.Equal(2 + 4, s.Device.Commands.Count(c => c.Kind == RecordedKind.Timestamp));
        Assert.Equal(1 + 2, s.Device.Commands.Count(c => c.Kind == RecordedKind.PushDebugGroup));
    }

    [Fact]
    public void The_portable_tier_times_passes_within_the_v1_devices_real_capacity()
    {
        var gl = new GpuCaps(8192, 8, TimestampQueries: true, SamplerObjects: true, FramesInFlight: 1, DebugGroups: true, TimestampsPerFrame: 64);
        Assert.Equal(64 - GpuCaps2.ReservedTimestamps, GpuCaps2.Portable(gl).TimestampsPerFrame);
        Assert.Equal(0, GpuCaps2.Portable(gl with { TimestampQueries = false }).TimestampsPerFrame);
        Assert.Equal(DeviceOptions.DefaultTimestampsPerFrame - GpuCaps2.ReservedTimestamps, GpuCaps2.Portable(gl with { TimestampsPerFrame = 0 }).TimestampsPerFrame);
    }

    [Fact]
    public void On_the_full_tier_off_screen_passes_get_graph_barriers_and_the_window_stays_an_island()
    {
        var s = Make();
        var v2 = new RecordingDevice2(s.Device);
        var recorder = new FrameRecorder(v2);

        Frame(s, recorder);

        Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));
        var graph = recorder.Graph;
        var passes = Passes(graph);
        Assert.Equal(
        [
            "Island window clear",
            "Compute simulate: StorageWrite:#1",
            "Render particles [v1]: ColorAttachment:scene, DepthAttachment:scene depth, StorageRead:#1",
            "Render shadow atlas [v1]: DepthAttachment:atlas",
            "Render camera [v1]: ColorAttachment:scene, DepthAttachment:scene depth, Sampled:atlas",
            "Island commands: IslandRead:scene depth, IslandWrite:depth copy",
            "Island swapchain: IslandRead:scene",
            "Island swapchain",
        ], passes);

        // The atlas leaves its depth-attachment layout for the camera that samples it; the compute pass's buffer is made
        // visible to the draw that reads it as storage; the scene goes back to rest before the next island (the depth copy).
        var atlas = graph.PhysicalOf(new GraphTexture(IdOf(graph, "atlas")));
        Assert.Contains(graph.BarriersBefore(4).ToArray(), b => b.Resource == atlas && b.From == GraphLayout.DepthAttachment && b.To == GraphLayout.ShaderReadOnly);
        var values = graph.PhysicalOf(new GraphBuffer(IdOf(graph, "#1")));
        Assert.Contains(graph.BarriersBefore(2).ToArray(), b => b.Resource == values && b.IsBuffer && (b.SrcAccess & GraphAccess.ShaderStorageWrite) != 0
            && (b.DstAccess & GraphAccess.ShaderStorageRead) != 0);
        var scene = graph.PhysicalOf(new GraphTexture(IdOf(graph, "scene")));
        Assert.Contains(graph.BarriersBefore(5).ToArray(), b => b.Resource == scene && b.From == GraphLayout.ColorAttachment && b.To == GraphLayout.ShaderReadOnly);
        Assert.Empty(graph.BarriersBefore(6).ToArray()); // the island before it left everything at rest

        // The graph passes replay the recorded draws through the encoder, in v1's conventions.
        Assert.Contains(v2.Log, l => l.StartsWith("render camera", StringComparison.Ordinal) && l.EndsWith(" v1", StringComparison.Ordinal));
        Assert.Contains("compute simulate writes 1 dependent True", v2.Log);
        Assert.Contains("draw indexed", v2.Log);
        Assert.Empty(s.Device.Validate());
    }

    [Fact]
    public void On_the_full_tier_with_the_devices_back_buffer_the_whole_chain_is_graph_passes_and_the_window_is_drawn_flipped()
    {
        // M23 A6b (D-077 A6 answer 1): the native device's v1 conventions, and its back buffer handed to the graph.
        var s = Make(GpuConventions.Native);
        var back = s.Device.CreateTexture(new TextureDesc(640, 480, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "back buffer"));
        var backDepth = s.Device.CreateTexture(new TextureDesc(640, 480, TextureFormat.Depth24, TextureUsage.RenderTarget, Name: "back depth"));
        var v2 = new RecordingDevice2(s.Device) { Window = (back, backDepth) };
        var recorder = new FrameRecorder(v2);
        GpuInterop.Attach(s.Device);
        try
        {
            // The window is drawn like an off-screen target there: Y flipped (row 0 at the top), rectangles from the top.
            var window = Window();
            Assert.True(window.FlipY && !window.Offscreen);
            Assert.Equal(new RectI(10, 20, 100, 50), window.GlRect(10, 20, 100, 50));
            var target = Batch2D.ForSurface(window);
            Assert.Equal(CullMode.None, target.Cull);
            var top = Vector4.Transform(new Vector4(0, 0, 0, 1), Matrix4x4.Transpose(target.Projection.ToNumerics())); // raylib order: rows as declared
            Assert.Equal(-1f, top.Y, 5); // y = 0 (the top) is clip -1, which the device puts on memory row 0
            Assert.Equal(-1f, window.Projection(Matrix4x4.Identity).M22); // camera projections flip like a target's

            Frame(s, recorder);
        }
        finally
        {
            GpuInterop.Detach(s.Device);
        }

        Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));
        // (Buffers have no names: #3 is the third resource imported, after the back buffer's two.) Every pass that draws is a graph pass now, the window's included (on the back buffer, a graph resource); only the
        // work outside passes (the decal's depth copy) stays an island.
        Assert.Equal(
        [
            "Render window clear [v1]: ColorAttachment:back buffer, DepthAttachment:back depth",
            "Compute simulate: StorageWrite:#3",
            "Render particles [v1]: ColorAttachment:scene, DepthAttachment:scene depth, StorageRead:#3",
            "Render shadow atlas [v1]: DepthAttachment:atlas",
            "Render camera [v1]: ColorAttachment:scene, DepthAttachment:scene depth, Sampled:atlas",
            "Island commands: IslandRead:scene depth, IslandWrite:depth copy",
            "Render swapchain [v1]: ColorAttachment:back buffer, DepthAttachment:back depth, Sampled:scene",
            "Render swapchain [v1]: ColorAttachment:back buffer, DepthAttachment:back depth",
        ], Passes(recorder.Graph));
        // The back buffer gets graph barriers like any target: after the island (which left everything at rest) it goes back
        // to its attachment layout for the composite; the window passes begin as graph passes.
        var graph = recorder.Graph;
        var backBuffer = graph.PhysicalOf(new GraphTexture(IdOf(graph, "back buffer")));
        Assert.Contains(graph.BarriersBefore(6).ToArray(), b => b.Resource == backBuffer && b.To == GraphLayout.ColorAttachment);
        Assert.Contains(v2.Log, l => l.StartsWith("render swapchain 1 Load depth Load 640x480", StringComparison.Ordinal));
        Assert.DoesNotContain(v2.Log, l => l.StartsWith("island swapchain", StringComparison.Ordinal));
        Assert.Empty(s.Device.Validate());
    }

    [Fact]
    public void A_window_readback_reads_the_back_buffer_the_graph_wrote()
    {
        var s = Make(GpuConventions.Native);
        var back = s.Device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "back buffer"));
        var v2 = new RecordingDevice2(s.Device) { Window = (back, default) };
        var recorder = new FrameRecorder(v2);
        var cmd = s.Device.BeginFrame(64, 64)!;
        recorder.Begin(cmd);
        recorder.BeginRenderPass(RenderPassDesc.Swapchain(LoadOp.Clear, new Color(1, 2, 3)));
        recorder.EndRenderPass();
        recorder.Readback(default, _ => { });
        recorder.Execute();
        s.Device.EndFrame(cmd);

        Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));
        Assert.Equal(["Render swapchain [v1]: ColorAttachment:back buffer", "Island commands: IslandRead:back buffer"], Passes(recorder.Graph));
    }

    /// <summary>The graph id of the resource named <paramref name="name"/> in the last frame's graph.</summary>
    private static int IdOf(RenderGraph graph, string name)
    {
        for (var id = 1; id <= graph.ResourceCount; id++)
            if ((graph.ResourceName(id) ?? $"#{id}") == name) return id;
        throw new InvalidOperationException($"No resource '{name}' in the graph.");
    }

    [Fact]
    public void A_frame_whose_graph_does_not_compile_is_drawn_straight_and_reported()
    {
        var s = Make();
        var v2 = new RecordingDevice2(s.Device);
        var recorder = new FrameRecorder(v2);
        var start = s.Device.Commands.Count;
        GpuInterop.Recorder = recorder;
        try
        {
            var cmd = s.Device.BeginFrame(64, 64)!;
            recorder.Begin(cmd);
            // A feedback loop: the pass samples its own colour attachment (the graph refuses it).
            var rec = GpuInterop.Commands(s.Device)!;
            rec.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(s.Color), default, Name: "feedback"));
            rec.BindTextures([new TextureBinding(0, s.Color)]);
            rec.EndRenderPass();
            recorder.Execute();
            s.Device.EndFrame(cmd);
        }
        finally
        {
            GpuInterop.Recorder = null;
        }

        Assert.False(recorder.LastFrameUsedGraph);
        Assert.True(recorder.Graph.Has(GraphRule.ReadWriteConflict));
        Assert.Contains(s.Device.Commands.Skip(start), c => c.Kind == RecordedKind.BeginPass && c.Pass.Name == "feedback"); // drawn straight
        Assert.Contains(s.Device.Validate(), f => f.Message.Contains("Frame recorder", StringComparison.Ordinal));
    }

    [Fact]
    public void The_recorder_refuses_what_a_device_refuses_and_replays_nothing_outside_a_frame()
    {
        var s = Make();
        var recorder = new FrameRecorder(GpuDevice2.For(s.Device));
        Assert.Throws<InvalidOperationException>(() => recorder.Draw(3)); // not recording
        var cmd = s.Device.BeginFrame(64, 64)!;
        recorder.Begin(cmd);
        Assert.Throws<InvalidOperationException>(() => recorder.ClearRect(new RectI(0, 0, 1, 1), Color.White, null)); // outside a pass
        recorder.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(s.Color), default));
        Assert.Throws<InvalidOperationException>(() => recorder.BeginComputePass([], "inner"));
        Assert.Throws<InvalidOperationException>(() => recorder.GenerateMipmaps(s.Color));
        Assert.Throws<InvalidOperationException>(recorder.Execute); // the frame ended inside a pass
        Assert.False(recorder.Recording);
        s.Device.EndFrame(cmd);
    }

    [Fact]
    public void Destruction_while_a_frame_records_waits_until_its_graph_has_run()
    {
        var pool = new HandlePool<string>();
        var handle = pool.Add("target");
        var s = Make();
        var recorder = new FrameRecorder(GpuDevice2.For(s.Device));
        var cmd = s.Device.BeginFrame(64, 64)!;
        recorder.Begin(cmd);

        Assert.True(DeferredDestroys.Active);
        Assert.True(pool.Destroy(handle, frame: 7));
        Assert.True(pool.IsValid(handle)); // recorded commands may still name it
        Assert.Equal(1, DeferredDestroys.Pending);
        recorder.Execute();
        s.Device.EndFrame(cmd);

        Assert.False(DeferredDestroys.Active);
        Assert.False(pool.IsValid(handle));
        Assert.Equal(1, pool.PendingCount); // freed once frame 7 completes, as before
        Assert.False(pool.Destroy(handle, 8)); // destroying twice stays harmless
    }

    /// <summary>
    /// M23 A7: the meshlet draws record and replay through the graph: a mesh-shader draw as the encoder's DrawMeshTasks, and
    /// a draw count an earlier compute pass wrote, with its commands, as indirect reads behind an indirect barrier. The
    /// portable tier (no mesh shaders, no draw counts) refuses both.
    /// </summary>
    [Fact]
    public void Meshlet_draws_replay_on_the_full_tier_with_their_counts_as_indirect_reads()
    {
        var s = Make();
        var args = s.Device.CreateBuffer(new BufferDesc(64, BufferUsage.Storage | BufferUsage.Indirect, Name: "commands"));
        var count = s.Device.CreateBuffer(new BufferDesc(16, BufferUsage.Storage | BufferUsage.Indirect, Name: "count"));
        var v2 = new RecordingDevice2(s.Device) { Caps2 = GraphTestKit.Full with { Features = GraphTestKit.Full.Features | GpuFeatures2.MeshShaders | GpuFeatures2.DrawIndirectCount } };
        var recorder = new FrameRecorder(v2);
        var cmd = s.Device.BeginFrame(64, 64)!;
        recorder.Begin(cmd);
        var reflection = s.Device.Reflect(s.Kernel);
        recorder.BeginComputePass([StorageBinding.Of(0, args), StorageBinding.Of(1, count)], "cull");
        recorder.BindComputePipeline(s.Compute);
        recorder.BindStorage([StorageBinding.Of(3, s.Input)]);
        recorder.PushUniforms(new UniformWriter(s.Kernel, reflection, new byte[reflection.BlockSize]).Done());
        recorder.Dispatch(4);
        recorder.EndComputePass();
        recorder.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(s.Color), new DepthAttachment(s.Depth), Name: "meshlets"));
        recorder.BindPipeline(s.Lights);
        recorder.DrawIndexedIndirectCount(new BufferSlice(args, 0, 64), new BufferSlice(count, 4, 4), 3);
        recorder.DrawMeshTasks(5, 2);
        recorder.EndRenderPass();
        recorder.Execute();
        s.Device.EndFrame(cmd);

        Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));
        var pass = recorder.Graph.DescribePass(1);
        Assert.Contains("Indirect:#", pass, StringComparison.Ordinal);
        Assert.Equal(2, recorder.Graph.BarriersBefore(1).ToArray().Count(b => b.IsBuffer && (b.SrcAccess & GraphAccess.ShaderStorageWrite) != 0
            && (b.DstAccess & GraphAccess.IndirectRead) != 0 && (b.DstStage & GraphStage.DrawIndirect) != 0));
        Assert.Contains($"draw indexed indirect count {args.Value} {count.Value}@4 max 3", v2.Log);
        Assert.Contains("draw mesh tasks 5x2x1", v2.Log);

        // The portable tier has neither.
        var portable = new FrameRecorder(new RecordingDevice2(s.Device) { Caps2 = GraphTestKit.Full with { Tier = GpuTier.Portable, Features = GpuFeatures2.Compute } });
        var cmd2 = s.Device.BeginFrame(64, 64)!;
        portable.Begin(cmd2);
        portable.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(s.Color), Name: "portable"));
        Assert.Throws<NotSupportedException>(() => portable.DrawMeshTasks(1));
        Assert.Throws<NotSupportedException>(() => portable.DrawIndexedIndirectCount(new BufferSlice(args, 0, 64), new BufferSlice(count, 0, 4), 3));
        portable.EndRenderPass();
        portable.Execute();
        s.Device.EndFrame(cmd2);
    }

    [Fact]
    public void A_dispatch_with_arguments_an_earlier_pass_wrote_gets_an_indirect_barrier_on_the_full_tier()
    {
        var s = Make();
        var args = s.Device.CreateBuffer(new BufferDesc(64, BufferUsage.Storage | BufferUsage.Indirect, Name: "args"));
        var v2 = new RecordingDevice2(s.Device);
        var recorder = new FrameRecorder(v2);
        var cmd = s.Device.BeginFrame(64, 64)!;
        recorder.Begin(cmd);
        var reflection = s.Device.Reflect(s.Kernel);
        var block = new byte[reflection.BlockSize];
        foreach (var (written, indirect) in new[] { (args, false), (s.Values, true) })
        {
            recorder.BeginComputePass([StorageBinding.Of(0, written)], indirect ? "consume" : "count");
            recorder.BindComputePipeline(s.Compute);
            recorder.BindStorage([StorageBinding.Of(3, s.Input)]);
            recorder.PushUniforms(new UniformWriter(s.Kernel, reflection, block).Done());
            if (indirect) recorder.DispatchIndirect(new BufferSlice(args, 0, 12));
            else recorder.Dispatch(1);
            recorder.EndComputePass();
        }
        recorder.Execute();
        s.Device.EndFrame(cmd);

        Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));
        Assert.Equal("Compute consume: StorageWrite:#2, Indirect:#1", recorder.Graph.DescribePass(1));
        Assert.Contains(recorder.Graph.BarriersBefore(1).ToArray(), b => b.IsBuffer && (b.SrcAccess & GraphAccess.ShaderStorageWrite) != 0
            && (b.DstAccess & GraphAccess.IndirectRead) != 0 && (b.DstStage & GraphStage.DrawIndirect) != 0);
        Assert.Contains("dispatch indirect", v2.Log);
    }
}

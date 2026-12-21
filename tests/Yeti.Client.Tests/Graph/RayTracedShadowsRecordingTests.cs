using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests.Graph;

/// <summary>
/// M23b B2 (D-077): ray-traced shadows on a recording full-tier device with ray queries. A camera that traces its shadows
/// draws its lit twins with their ray-traced variant (compiled once, on first use), declares the frame's top level as an
/// acceleration-structure read of its pass (so the graph puts a barrier after the frame's build), and gives the lit twins'
/// view constants the top level's and the records' addresses and the effect's values; a camera after it that doesn't
/// trace keeps the plain twin and declares nothing. Depth programs never trace.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class RayTracedShadowsRecordingTests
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
        uniform sampler2D texture0;
        uniform vec4 colDiffuse;
        uniform vec3 viewPos;
        uniform float shadowStrength;
        out vec4 finalColor;
        void main() { finalColor = colDiffuse; }
        """;

    private static readonly RectI Target = new(0, 0, 320, 240);

    [Fact]
    public void A_tracing_camera_draws_the_ray_traced_variant_declares_the_top_level_and_writes_the_view_constants()
    {
        var device = new RecordingDevice { Caps = GraphTestKit.Sdl3Caps, Conventions = GpuConventions.Native };
        var v2 = new RecordingDevice2(device) { Caps2 = GraphTestKit.FullRayQuery };
        var lit = GpuProgram.Compile(device, Vertex, Fragment, "", "lit", out var log) ?? throw new InvalidOperationException(log);
        var twin = new V2Twin(v2.CreateShader2(new ShaderDesc2("", "", "lit (v2)")).Shader, V2ProgramKind.Lit, false, lit, "");
        twin.Source = ("lit.vert", "lit.frag", "", LitInterface2.Include, "lit (v2)");
        lit.V2 = twin;
        var programsBefore = v2.Programs2.Count;
        var mesh = new MeshGpu { VertexCount = 3, IndexCount = 3 };
        mesh.Streams[0] = device.CreateBuffer(new BufferDesc(36, BufferUsage.Vertex, Name: "positions"));
        mesh.Streams[2] = device.CreateBuffer(new BufferDesc(36, BufferUsage.Vertex, Name: "normals"));
        mesh.Indices = device.CreateBuffer(new BufferDesc(GpuInterop.IndexBufferBytes(3, 2), BufferUsage.Index, Name: "indices"));
        var color = device.CreateTexture(new TextureDesc(320, 240, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene"));
        var depth = device.CreateTexture(new TextureDesc(320, 240, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene depth"));
        var noise = device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Rgba8, Name: "blue noise"));
        var tlas = v2.CreateAccelerationStructure(AccelerationStructureDesc.Top(4));
        var recorder = new FrameRecorder(v2);
        var draws = new MeshDraw();
        var view = ViewState.Create(Matrix4x4.CreateLookAt(new Vector3(3, 4, 9), Vector3.Zero, Vector3.UnitY),
            Matrix4x4.CreatePerspectiveFieldOfView(1f, 4f / 3f, 0.1f, 500f), offscreen: true, device.Conventions, Target, null);
        var shadows = new RayTracedShadowView(tlas, 0x1234_5678_9ABCUL, 0x42_0000_1000UL, noise, new Vector4(0.0046f, 2, 500, 1), new Vector4(0.05f, 1, 0.8f, 0),
            new Vector4(0.25f, 0.5f, 0, 0), RayTracedShadowView.SunFlag | RayTracedShadowView.LocalFlag);
        GpuInterop.Recorder = recorder;
        try
        {
            var frame = device.BeginFrame(Target.Width, Target.Height)!;
            recorder.Begin(frame);
            var instances = recorder.Transient(AccelerationStructureInstance.Size, BufferUsage.Storage, out _);
            recorder.BeginComputePass([], "ray tracing: top level");
            recorder.BuildTopLevel(tlas, instances, 1);
            recorder.EndComputePass();

            Assert.True(draws.BeginCamera(device, color, depth, Target, view, fullTarget: true, clearColor: new Color(0, 0, 0)));
            draws.SetRayTracedShadows(shadows);
            Assert.True(draws.RayTracedShadowsActive);
            draws.Draw(mesh, lit, Matrix4x4.Identity, Color.White, [], twoSided: false);
            draws.Draw(mesh, lit, Matrix4x4.Identity, Color.White, [], twoSided: false);
            draws.EndCamera();
            Assert.False(draws.RayTracedShadowsActive); // each camera sets its own

            Assert.True(draws.BeginCamera(device, color, depth, Target, view, fullTarget: false, clearColor: null));
            draws.Draw(mesh, lit, Matrix4x4.Identity, Color.White, [], twoSided: false);
            draws.EndCamera();
            recorder.Execute();
            device.EndFrame(frame);
        }
        finally
        {
            GpuInterop.Recorder = null;
        }

        Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));
        Assert.Equal(programsBefore + 1, v2.Programs2.Count); // the ray-traced variant, compiled once for both draws
        var graph = recorder.Graph;
        var passes = Enumerable.Range(0, graph.PassCount).Select(graph.DescribePass).ToList();
        var renders = passes.Where(p => p.StartsWith("Render", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, renders.Count);
        Assert.Contains("AccelerationStructureRead:", renders[0], StringComparison.Ordinal);
        Assert.DoesNotContain("AccelerationStructureRead:", renders[1], StringComparison.Ordinal);
        // The build reaches the tracing camera's fragment stage.
        Assert.Contains(graph.AllBarriers.ToArray(), b => (b.SrcAccess & GraphAccess.AccelerationStructureWrite) != 0
            && (b.DstAccess & GraphAccess.AccelerationStructureRead) != 0 && (b.DstStage & GraphStage.FragmentShader) != 0);

        // The view constants: set once for the tracing pass's two draws, then again (without the members) for the other camera.
        var views = v2.Log.Where(l => l.StartsWith("view ", StringComparison.Ordinal)).Select(l => Convert.FromHexString(l["view ".Length..])).ToList();
        Assert.Equal(2, views.Count);
        var layout = twin.ViewLayout!;
        int At(byte[] v, string member, int word) => MemoryMarshal.Read<int>(v.AsSpan(layout.OffsetOf(member) + word * 4));
        Assert.Equal(0x5678_9ABC, At(views[0], LitInterface2.RtScene, 0));
        Assert.Equal(0x1234, At(views[0], LitInterface2.RtScene, 1));
        Assert.Equal(0x0000_1000, At(views[0], LitInterface2.RtScene, 2));
        Assert.Equal(0x42, At(views[0], LitInterface2.RtScene, 3));
        Assert.Equal(new Vector4(0.0046f, 2, 500, 1), MemoryMarshal.Read<Vector4>(views[0].AsSpan(layout.OffsetOf(LitInterface2.RtSun))));
        Assert.Equal(new Vector4(0.05f, 1, 0.8f, 0), MemoryMarshal.Read<Vector4>(views[0].AsSpan(layout.OffsetOf(LitInterface2.RtLocal))));
        Assert.Equal(new Vector4(0.25f, 0.5f, 0, 0), MemoryMarshal.Read<Vector4>(views[0].AsSpan(layout.OffsetOf(LitInterface2.RtFrame))));
        Assert.Equal((int)v2.CombinedHeapIndexOf(noise).Value, At(views[0], LitInterface2.RtFlags, 0));
        Assert.Equal(3, At(views[0], LitInterface2.RtFlags, 1));
        Assert.Equal(0, At(views[1], LitInterface2.RtFlags, 1)); // the second camera doesn't trace
        Assert.Equal(0, At(views[1], LitInterface2.RtScene, 0));
        Assert.Empty(device.Validate());
    }

    [Fact]
    public void A_twin_without_a_source_or_a_failed_variant_keeps_its_shadow_maps()
    {
        var device = new RecordingDevice { Caps = GraphTestKit.Sdl3Caps };
        var v2 = new RecordingDevice2(device) { Caps2 = GraphTestKit.FullRayQuery };
        var lit = GpuProgram.Compile(device, Vertex, Fragment, "", "lit", out var log) ?? throw new InvalidOperationException(log);
        var depthTwin = new V2Twin(v2.CreateShader2(new ShaderDesc2("", "", "shadow (v2)")).Shader, V2ProgramKind.Depth, false, lit, "");
        Assert.Null(depthTwin.Source);
        Assert.Null(depthTwin.RayTraced(v2, meshlet: false, log: null));
        var litTwin = new V2Twin(v2.CreateShader2(new ShaderDesc2("", "", "lit (v2)")).Shader, V2ProgramKind.Lit, false, lit, "")
        {
            Source = ("lit.vert", "lit.frag", "", LitInterface2.Include, "lit (v2)"),
        };
        Assert.Null(litTwin.RayTraced(v2, meshlet: true, log: null)); // no meshlet variant to trace
        var traced = litTwin.RayTraced(v2, meshlet: false, log: null);
        Assert.NotNull(traced);
        Assert.Equal(traced, litTwin.RayTraced(v2, meshlet: false, log: null)); // compiled once
    }
}

using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests.Graph;

/// <summary>
/// M23b B3a, B3b (D-077): ray-traced global illumination on a recording full-tier device with ray queries. The probe
/// volume updates once per frame in three compute passes (the rays into the ray texture; the probes' states, relocation
/// and classification, into the probe data, from the rays; the blend into the irradiance and visibility atlases, which
/// reads the rays and the states), and a camera that samples it draws its lit twins with the GI variant, declares the
/// atlases and the probe data as sampled reads of its pass (so the graph puts a barrier after the blend) and gives the
/// view constants the volume. A camera after it that doesn't sample it keeps the plain twin.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class RayTracedGlobalIlluminationRecordingTests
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
        out vec4 finalColor;
        void main() { finalColor = colDiffuse; }
        """;

    private static readonly RectI Target = new(0, 0, 320, 240);

    [Fact]
    public void The_volume_updates_once_in_three_passes_and_a_sampling_camera_draws_the_gi_variant_after_them()
    {
        var device = new RecordingDevice { Caps = GraphTestKit.Sdl3Caps, Conventions = GpuConventions.Native };
        var v2 = new RecordingDevice2(device) { Caps2 = GraphTestKit.FullRayQuery };
        var lit = GpuProgram.Compile(device, Vertex, Fragment, "", "lit", out var log) ?? throw new InvalidOperationException(log);
        var twin = new V2Twin(v2.CreateShader2(new ShaderDesc2("", "", "lit (v2)")).Shader, V2ProgramKind.Lit, false, lit, "");
        twin.Source = ("lit.vert", "lit.frag", "", LitInterface2.Include, "lit (v2)");
        lit.V2 = twin;
        var mesh = new MeshGpu { VertexCount = 3, IndexCount = 3 };
        mesh.Streams[0] = device.CreateBuffer(new BufferDesc(36, BufferUsage.Vertex, Name: "positions"));
        mesh.Streams[2] = device.CreateBuffer(new BufferDesc(36, BufferUsage.Vertex, Name: "normals"));
        mesh.Indices = device.CreateBuffer(new BufferDesc(GpuInterop.IndexBufferBytes(3, 2), BufferUsage.Index, Name: "indices"));
        var color = device.CreateTexture(new TextureDesc(320, 240, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene"));
        var depth = device.CreateTexture(new TextureDesc(320, 240, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene depth"));
        var settings = new RayTracing { Mode = RayTracingMode.Auto };
        settings.GlobalIllumination.ProbeCountX = 4;
        settings.GlobalIllumination.ProbeCountY = 2;
        settings.GlobalIllumination.ProbeCountZ = 3;
        settings.GlobalIllumination.RaysPerProbe = 32;
        settings.GlobalIllumination.SpecularOcclusion = 0.75f;
        var frame = new RayTracedFrame(settings, new RayTracingScene(settings));
        var recorder = new FrameRecorder(v2);
        var draws = new MeshDraw();
        var view = ViewState.Create(Matrix4x4.CreateLookAt(new Vector3(3, 4, 9), Vector3.Zero, Vector3.UnitY),
            Matrix4x4.CreatePerspectiveFieldOfView(1f, 4f / 3f, 0.1f, 500f), offscreen: true, device.Conventions, Target, null);
        var lighting = new RayTracedFrame.HitLighting(Vector3.UnitY, Vector3.One, new Vector3(0.3f), new Vector3(0.1f));
        var programsBefore = v2.Programs2.Count;
        RayTracedGiView? gi;
        GpuInterop.Recorder = recorder;
        try
        {
            var f = device.BeginFrame(Target.Width, Target.Height)!;
            recorder.Begin(f);
            frame.BeginGlobalIlluminationForTests(v2, 7);
            Assert.True(frame.UpdateGlobalIllumination(recorder, new Vector3(5, 1, -3), lighting, default));
            Assert.True(frame.UpdateGlobalIllumination(recorder, new Vector3(50, 1, -3), lighting, default)); // once per frame: the second camera reuses it
            Assert.Equal(new ProbeCell(0, -1, -3), frame.GiOrigin); // centred on the first camera: cells (2, 0, -2) less half the counts
            gi = frame.GlobalIlluminationView();
            Assert.NotNull(gi);

            Assert.True(draws.BeginCamera(device, color, depth, Target, view, fullTarget: true, clearColor: new Color(0, 0, 0)));
            draws.SetRayTracedGlobalIllumination(gi);
            Assert.True(draws.RayTracedGlobalIlluminationActive);
            Assert.False(draws.RayTracedShadowsActive);
            draws.Draw(mesh, lit, Matrix4x4.Identity, Color.White, [], twoSided: false);
            draws.EndCamera();
            Assert.False(draws.RayTracedGlobalIlluminationActive); // each camera sets its own

            Assert.True(draws.BeginCamera(device, color, depth, Target, view, fullTarget: false, clearColor: null));
            draws.Draw(mesh, lit, Matrix4x4.Identity, Color.White, [], twoSided: false);
            draws.EndCamera();
            recorder.Execute();
            device.EndFrame(f);
        }
        finally
        {
            GpuInterop.Recorder = null;
        }

        Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));
        Assert.Equal(programsBefore + 4, v2.Programs2.Count); // the three kernels and the lit twin's GI variant, each compiled once
        var graph = recorder.Graph;
        var passes = Enumerable.Range(0, graph.PassCount).Select(graph.DescribePass).ToList();
        var trace = Assert.Single(passes, p => p.Contains(RayTracedFrame.GiTracePass, StringComparison.Ordinal));
        var states = Assert.Single(passes, p => p.Contains(RayTracedFrame.GiProbesPass, StringComparison.Ordinal));
        var blend = Assert.Single(passes, p => p.Contains(RayTracedFrame.GiBlendPass, StringComparison.Ordinal));
        Assert.Contains("StorageWrite:rt gi rays", trace, StringComparison.Ordinal);
        Assert.DoesNotContain("rt gi irradiance", trace, StringComparison.Ordinal); // the first frame has no history to bounce
        Assert.Contains("StorageWrite:rt gi irradiance", blend, StringComparison.Ordinal);
        Assert.Contains("StorageWrite:rt gi visibility", blend, StringComparison.Ordinal);
        Assert.Contains("Sampled:rt gi rays", blend, StringComparison.Ordinal);
        Assert.Contains("StorageWrite:rt gi probes", states, StringComparison.Ordinal);
        Assert.Contains("Sampled:rt gi rays", states, StringComparison.Ordinal);
        Assert.Contains("Sampled:rt gi probes", blend, StringComparison.Ordinal);
        Assert.DoesNotContain("rt gi probes", trace, StringComparison.Ordinal); // no history yet: every probe starts at its grid point
        Assert.True(passes.IndexOf(trace) < passes.IndexOf(states));
        Assert.True(passes.IndexOf(states) < passes.IndexOf(blend));
        var renders = passes.Where(p => p.StartsWith("Render", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, renders.Count);
        Assert.Contains("Sampled:rt gi irradiance", renders[0], StringComparison.Ordinal);
        Assert.Contains("Sampled:rt gi visibility", renders[0], StringComparison.Ordinal);
        Assert.Contains("Sampled:rt gi probes", renders[0], StringComparison.Ordinal);
        Assert.DoesNotContain("rt gi", renders[1], StringComparison.Ordinal);
        // The blend's writes reach the sampling camera's fragment stage, and the rays reach the blend.
        Assert.Contains(graph.AllBarriers.ToArray(), b => (b.SrcAccess & GraphAccess.ShaderStorageWrite) != 0
            && (b.DstStage & GraphStage.FragmentShader) != 0 && (b.DstAccess & GraphAccess.ShaderSampledRead) != 0);
        Assert.Contains(graph.AllBarriers.ToArray(), b => (b.SrcAccess & GraphAccess.ShaderStorageWrite) != 0
            && (b.DstStage & GraphStage.ComputeShader) != 0 && (b.DstAccess & GraphAccess.ShaderSampledRead) != 0);

        // The view constants: the volume for the sampling camera, none for the other.
        var views = v2.Log.Where(l => l.StartsWith("view ", StringComparison.Ordinal)).Select(l => Convert.FromHexString(l["view ".Length..])).ToList();
        Assert.Equal(2, views.Count);
        var layout = twin.ViewLayout!;
        int At(byte[] v, string member, int word) => MemoryMarshal.Read<int>(v.AsSpan(layout.OffsetOf(member) + word * 4));
        Assert.Equal(new Vector4(0, -2, -6, 2), MemoryMarshal.Read<Vector4>(views[0].AsSpan(layout.OffsetOf(LitInterface2.GiVolume))));
        Assert.Equal([4, 2, 3, 24], Enumerable.Range(0, 4).Select(w => At(views[0], LitInterface2.GiCounts, w)));
        Assert.Equal([0, -1, -3, 1], Enumerable.Range(0, 4).Select(w => At(views[0], LitInterface2.GiCells, w)));
        Assert.Equal(gi!.Value.IrradianceSlot, At(views[0], LitInterface2.GiAtlas, 0));
        Assert.Equal(gi.Value.VisibilitySlot, At(views[0], LitInterface2.GiAtlas, 1));
        Assert.Equal(gi.Value.ProbeDataSlot, At(views[0], LitInterface2.GiAtlas, 2));
        Assert.Equal(0.75f, BitConverter.Int32BitsToSingle(At(views[0], LitInterface2.GiAtlas, 3))); // M23b B7a: the specular occlusion
        Assert.Equal(new Vector4(0.1f, 0.3f, 1f, RayTracedFrame.VisibilityDistance(2f)), MemoryMarshal.Read<Vector4>(views[0].AsSpan(layout.OffsetOf(LitInterface2.GiBias))));
        Assert.Equal(0, At(views[1], LitInterface2.GiCells, 3)); // the second camera doesn't sample it
        Assert.Empty(device.Validate());
    }

    [Fact]
    public void A_twin_compiles_each_ray_traced_variant_once()
    {
        var device = new RecordingDevice { Caps = GraphTestKit.Sdl3Caps };
        var v2 = new RecordingDevice2(device) { Caps2 = GraphTestKit.FullRayQuery };
        var lit = GpuProgram.Compile(device, Vertex, Fragment, "", "lit", out var log) ?? throw new InvalidOperationException(log);
        var twin = new V2Twin(v2.CreateShader2(new ShaderDesc2("", "", "lit (v2)")).Shader, V2ProgramKind.Lit, false, lit, "")
        {
            Source = ("lit.vert", "lit.frag", "", LitInterface2.Include, "lit (v2)"),
        };
        var shadows = twin.RayTraced(v2, false, null, V2Twin.ShadowsVariant);
        var gi = twin.RayTraced(v2, false, null, V2Twin.GlobalIlluminationVariant);
        var both = twin.RayTraced(v2, false, null, V2Twin.ShadowsVariant | V2Twin.GlobalIlluminationVariant);
        Assert.NotNull(shadows);
        Assert.NotNull(gi);
        Assert.NotNull(both);
        Assert.Equal(3, new[] { shadows, gi, both }.Distinct().Count());
        Assert.Equal(gi, twin.RayTraced(v2, false, null, V2Twin.GlobalIlluminationVariant));
        Assert.Null(twin.RayTraced(v2, false, null, 0));
        Assert.Contains("#define YETI_RT_GI 1", LitInterface2.RayTracedDefines(V2Twin.GlobalIlluminationVariant), StringComparison.Ordinal);
        Assert.DoesNotContain("YETI_RAY_QUERY", LitInterface2.RayTracedDefines(V2Twin.GlobalIlluminationVariant), StringComparison.Ordinal); // sampling needs no ray queries
        Assert.Contains("YETI_RT_SHADOWS", LitInterface2.RayTracedDefines(3), StringComparison.Ordinal);
        Assert.Contains("YETI_RT_GI", LitInterface2.RayTracedDefines(3), StringComparison.Ordinal);
    }
}

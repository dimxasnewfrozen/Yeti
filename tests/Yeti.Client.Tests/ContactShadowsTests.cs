using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;
using Yeti.Client.Tests.Graph;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M24 A4 (D-078): the sun's screen-space contact shadows. The settings' defaults (off on <see cref="Lighting"/>, the
/// documented values with <c>new ContactShadows()</c>), the quality tiers' cap, the A/B switch, what the view constants
/// carry (<see cref="ContactShadowMath"/>), a recording full-tier camera that marches them (its view constants and the
/// depth's sampled read) and the shader's wiring (v2 only, the darker of the two shadows, no contact shadow on a
/// transmitting leaf).
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class ContactShadowsTests
{
    [Fact]
    public void They_are_off_on_the_lighting_and_new_gives_the_documented_defaults()
    {
        Assert.False(new Lighting().ContactShadows.Enabled);
        Assert.False(new Lighting().ContactShadows.Active);
        Assert.False(default(ContactShadows).Active);
        var s = new ContactShadows();
        Assert.True(s.Enabled);
        Assert.True(s.Active);
        Assert.Equal(0.3f, s.Length);
        Assert.Equal(0.15f, s.Thickness);
        Assert.Equal(12, s.Steps);
        Assert.Equal(1f, s.Intensity);
        Assert.Equal(40f, s.Distance);
        Assert.False((s with { Intensity = 0f }).Active);
        Assert.False((s with { Length = float.NaN }).Active);
        Assert.Equal(new Lighting().ContactShadows with { Enabled = true }, s); // the lighting keeps the defaults, off
    }

    [Fact]
    public void The_quality_tiers_turn_them_off_at_low_only()
    {
        var tiers = QualityTiers.Defaults.ToDictionary(t => t.Name);
        Assert.False(tiers["Low"].ContactShadows);
        Assert.True(tiers["Medium"].ContactShadows && tiers["High"].ContactShadows && tiers["Ultra"].ContactShadows);
        var quality = new RenderQuality();
        Assert.True(quality.ContactShadows);
        quality.Apply(tiers["Low"]);
        Assert.False(quality.ContactShadows);
        quality.Reset();
        Assert.True(quality.ContactShadows);
    }

    [Fact]
    public void The_switch_and_the_tier_decide_the_effective_settings()
    {
        var on = new ContactShadows { Length = 0.5f };
        var off = new Lighting().ContactShadows;
        var low = new RenderQuality { ContactShadows = false };
        Assert.Equal(on, new ContactShadowDepth { Switch = null }.Effective(on, null));
        Assert.False(new ContactShadowDepth { Switch = null }.Effective(on, low).Enabled);
        Assert.False(new ContactShadowDepth { Switch = false }.Effective(on, null).Enabled);
        Assert.Equal(new ContactShadows(), new ContactShadowDepth { Switch = true }.Effective(off, null)); // the defaults where the game left them off
        Assert.Equal(on, new ContactShadowDepth { Switch = true }.Effective(on, null)); // the game's own values stay
        Assert.False(new ContactShadowDepth { Switch = true }.Effective(off, low).Enabled); // the tier still caps
    }

    [Fact]
    public void Depth_copies_are_freed_once_nothing_uses_them()
    {
        using var device = new RecordingDevice();
        var contact = new ContactShadowDepth();
        var before = device.LiveTextures;
        contact.StateOf(device, 1, 320, 240);
        Assert.Equal(before + 1, device.LiveTextures);
        for (var i = 0; i < 125; i++) // contact shadows are off: only the eviction runs
        {
            contact.Evict(device);
            if (i == 100) Assert.Equal(before + 1, device.LiveTextures);
            device.EndFrame(device.BeginFrame(320, 240)!);
        }
        Assert.Equal(before, device.LiveTextures);
    }

    [Fact]
    public void The_view_constants_are_clamped_and_the_jitter_moves_only_with_temporal_anti_aliasing()
    {
        var (contact, fade) = ContactShadowMath.Pack(new ContactShadows(), 7, temporal: true);
        Assert.Equal(new Vector4(0.3f, 0.15f, 1f, 12f), contact);
        Assert.Equal(32f, fade.X, 4);
        Assert.Equal(40f, fade.Y);
        Assert.Equal(ContactShadowMath.FrameOffset(7), fade.Z);
        Assert.InRange(fade.Z, 0f, 1f);
        Assert.NotEqual(ContactShadowMath.FrameOffset(7), ContactShadowMath.FrameOffset(8));
        Assert.Equal(0f, ContactShadowMath.Pack(new ContactShadows(), 7, temporal: false).Fade.Z); // a still pattern without TAA

        var wild = new ContactShadows { Length = 50f, Thickness = -1f, Steps = 1000, Intensity = 3f, Distance = 0f };
        var (c, f) = ContactShadowMath.Pack(wild, 0, false);
        Assert.Equal(new Vector4(2f, 0.005f, 1f, ContactShadows.MaxSteps), c);
        Assert.Equal(1f, f.Y);
        var (n, _) = ContactShadowMath.Pack(new ContactShadows { Length = float.NaN, Thickness = float.PositiveInfinity, Steps = 0 }, 0, false);
        Assert.Equal(new Vector4(0.3f, 0.15f, 1f, 1f), n);
    }

    [Fact]
    public void The_depth_row_gives_a_points_distance_in_front_of_the_camera()
    {
        var view = Matrix4x4.CreateLookAt(new Vector3(3, 4, 9), new Vector3(0, 1, 0), Vector3.UnitY);
        var row = ContactShadowMath.DepthRow(view);
        var forward = Vector3.Normalize(new Vector3(0, 1, 0) - new Vector3(3, 4, 9));
        foreach (var p in (Vector3[])[new(0, 1, 0), new(5, -2, 3), new Vector3(3, 4, 9) + forward * 7f])
        {
            var expected = Vector3.Dot(p - new Vector3(3, 4, 9), forward);
            Assert.Equal(expected, Vector3.Dot(new Vector3(row.X, row.Y, row.Z), p) + row.W, 3);
        }
    }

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
    public void A_camera_with_contact_shadows_reads_last_frames_depth_and_writes_the_view_constants()
    {
        var device = new RecordingDevice { Caps = GraphTestKit.Sdl3Caps, Conventions = GpuConventions.Native };
        var v2 = new RecordingDevice2(device) { Caps2 = GraphTestKit.FullRayQuery };
        var lit = GpuProgram.Compile(device, Vertex, Fragment, "", "lit", out var log) ?? throw new InvalidOperationException(log);
        var twin = new V2Twin(v2.CreateShader2(new ShaderDesc2("", "", "lit (v2)")).Shader, V2ProgramKind.Lit, false, lit, "");
        lit.V2 = twin;
        var mesh = new MeshGpu { VertexCount = 3, IndexCount = 3 };
        mesh.Streams[0] = device.CreateBuffer(new BufferDesc(36, BufferUsage.Vertex, Name: "positions"));
        mesh.Streams[2] = device.CreateBuffer(new BufferDesc(36, BufferUsage.Vertex, Name: "normals"));
        mesh.Indices = device.CreateBuffer(new BufferDesc(GpuInterop.IndexBufferBytes(3, 2), BufferUsage.Index, Name: "indices"));
        var color = device.CreateTexture(new TextureDesc(320, 240, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene"));
        var depth = device.CreateTexture(new TextureDesc(320, 240, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene depth"));
        var last = device.CreateTexture(new TextureDesc(320, 240, TextureFormat.R32F, TextureUsage.Sampled | TextureUsage.Storage, Name: "contact shadow depth"));
        var recorder = new FrameRecorder(v2);
        var draws = new MeshDraw();
        var lookAt = Matrix4x4.CreateLookAt(new Vector3(3, 4, 9), Vector3.Zero, Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(1f, 4f / 3f, 0.1f, 500f);
        var view = ViewState.Create(lookAt, projection, offscreen: true, device.Conventions, Target, null);
        var (packed, fade) = ContactShadowMath.Pack(new ContactShadows(), 3, temporal: true);
        var contact = new ContactShadowView(last, lookAt * projection, ContactShadowMath.DepthRow(lookAt), packed, fade, 320, 240);
        GpuInterop.Recorder = recorder;
        try
        {
            var frame = device.BeginFrame(Target.Width, Target.Height)!;
            recorder.Begin(frame);
            recorder.BeginComputePass([StorageBinding.Of(0, last)], "contact shadow depth"); // last frame's copy stands in
            recorder.EndComputePass();

            Assert.True(draws.BeginCamera(device, color, depth, Target, view, fullTarget: true, clearColor: new Color(0, 0, 0)));
            draws.SetContactShadows(contact);
            Assert.True(draws.ContactShadowsActive);
            draws.Draw(mesh, lit, Matrix4x4.Identity, Color.White, [], twoSided: false);
            draws.EndCamera();
            Assert.False(draws.ContactShadowsActive); // each camera sets its own

            Assert.True(draws.BeginCamera(device, color, depth, Target, view, fullTarget: false, clearColor: null));
            draws.SetContactShadows(null);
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
        var graph = recorder.Graph;
        // The copy's write reaches the marching camera's fragment stage.
        Assert.Contains(graph.AllBarriers.ToArray(), b => (b.SrcAccess & GraphAccess.ShaderStorageWrite) != 0 && (b.DstStage & GraphStage.FragmentShader) != 0);

        var views = v2.Log.Where(l => l.StartsWith("view ", StringComparison.Ordinal)).Select(l => Convert.FromHexString(l["view ".Length..])).ToList();
        Assert.Equal(2, views.Count);
        var layout = twin.ViewLayout!;
        int At(byte[] v, string member, int word) => MemoryMarshal.Read<int>(v.AsSpan(layout.OffsetOf(member) + word * 4));
        Assert.Equal((int)v2.CombinedHeapIndexOf(last).Value, At(views[0], LitInterface2.ContactDepth, 0));
        Assert.Equal(320, At(views[0], LitInterface2.ContactDepth, 1));
        Assert.Equal(240, At(views[0], LitInterface2.ContactDepth, 2));
        Assert.Equal(1, At(views[0], LitInterface2.ContactDepth, 3));
        Assert.Equal(packed, MemoryMarshal.Read<Vector4>(views[0].AsSpan(layout.OffsetOf(LitInterface2.Contact))));
        Assert.Equal(fade, MemoryMarshal.Read<Vector4>(views[0].AsSpan(layout.OffsetOf(LitInterface2.ContactFade))));
        Assert.Equal(ContactShadowMath.DepthRow(lookAt), MemoryMarshal.Read<Vector4>(views[0].AsSpan(layout.OffsetOf(LitInterface2.ContactRow))));
        // The System.Numerics matrix's rows are GLSL's columns, so yetiContactVP * vec4(p, 1) is p times the matrix.
        Assert.Equal(lookAt * projection, MemoryMarshal.Read<Matrix4x4>(views[0].AsSpan(layout.OffsetOf(LitInterface2.ContactVP))));
        Assert.Equal(0, At(views[1], LitInterface2.ContactDepth, 3)); // the second camera doesn't march them
        Assert.Empty(device.Validate());
    }

    [Fact]
    public void The_lighting_include_marches_them_on_v2_only_for_the_sun_and_spares_a_transmitting_leaf()
    {
        var glsl = LitShader.ReadResourceRaw("yeti_lighting.glsl");
        var contact = glsl.IndexOf("float yetiContactShadow(", StringComparison.Ordinal);
        Assert.True(contact > 0);
        Assert.True(glsl.LastIndexOf("#ifdef YETI_V2", contact, StringComparison.Ordinal) > glsl.LastIndexOf("#endif", contact, StringComparison.Ordinal));
        Assert.Contains("if (lit > 0.0) lit = min(lit, yetiContactShadow(position, n, l));", glsl, StringComparison.Ordinal);
        Assert.Contains("if (!transmits && sun > 0.0) sun = min(sun, yetiContactShadow(position, n, -dirDirection[i]));", glsl, StringComparison.Ordinal);
        // Point and spot lights never call it.
        Assert.Equal(3, glsl.Split("yetiContactShadow(").Length - 1);
        foreach (var member in (string[])[LitInterface2.ContactVP, LitInterface2.Contact, LitInterface2.ContactFade, LitInterface2.ContactRow, LitInterface2.ContactDepth])
            Assert.Contains($"#define {member} (yetiLitView.{member})", LitInterface2.LitGlsl, StringComparison.Ordinal);
    }
}

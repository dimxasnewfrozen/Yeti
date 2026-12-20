using System.Numerics;
using SDL3;
using Yeti.Graphics;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M22 S2 (D-076 D2): PBR lights in linear light and encodes the result back, so a diffuse surface facing a white light
/// keeps its albedo's hue (and roughly the brightness <see cref="LightingModel.Classic"/> gives it). The built-in lit
/// shader draws a saturated yellow quad facing a white directional light, with white ambient, on a real SDL_gpu device
/// in both models, and the pixels are read back. Skips where SDL can't create a GPU device, as
/// <see cref="TemporalDeviceTests"/>'s do.
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public sealed class PbrHueDeviceTests
{
    private const int Size = 32;

    private static Sdl3GpuDevice? RealDevice()
    {
        if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("DISPLAY") == null && Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") == null
            && Environment.GetEnvironmentVariable("SDL_VIDEO_DRIVER") == null)
            SDL.SetHint(SDL.Hints.VideoDriver, "offscreen");
        Assert.SkipUnless(SDL.InitSubSystem(SDL.InitFlags.Video), "SDL3 has no video driver here: " + SDL.GetError());
        try
        {
            return new Sdl3GpuDevice(SdlGpu.Create(0, debug: true), null, new DeviceOptions(Debug: true, ShaderCacheDirectory: ""));
        }
        catch (InvalidOperationException e)
        {
            SDL.QuitSubSystem(SDL.InitFlags.Video);
            Assert.Skip("No SDL3 GPU device here: " + e.Message);
            return null;
        }
    }

    /// <summary>A 4 m quad in the XY plane facing +Z, with texture coordinates, normals and white vertex colours.</summary>
    private static MeshGpu Quad(IGpuDevice device)
    {
        Vector3[] positions = [new(-2, -2, 0), new(2, -2, 0), new(2, 2, 0), new(-2, -2, 0), new(2, 2, 0), new(-2, 2, 0)];
        Vector2[] uvs = [new(0, 1), new(1, 1), new(1, 0), new(0, 1), new(1, 0), new(0, 0)];
        var normals = Enumerable.Repeat(Vector3.UnitZ, 6).ToArray();
        var colors = Enumerable.Repeat((byte)255, 6 * 4).ToArray();
        var mesh = new MeshGpu { VertexCount = positions.Length };
        mesh.Streams[0] = device.CreateBuffer(new BufferDesc(6 * 12, BufferUsage.Vertex, Name: "positions"), System.Runtime.InteropServices.MemoryMarshal.AsBytes(positions.AsSpan()));
        mesh.Streams[1] = device.CreateBuffer(new BufferDesc(6 * 8, BufferUsage.Vertex, Name: "uvs"), System.Runtime.InteropServices.MemoryMarshal.AsBytes(uvs.AsSpan()));
        mesh.Streams[2] = device.CreateBuffer(new BufferDesc(6 * 12, BufferUsage.Vertex, Name: "normals"), System.Runtime.InteropServices.MemoryMarshal.AsBytes(normals.AsSpan()));
        mesh.Streams[3] = device.CreateBuffer(new BufferDesc(6 * 4, BufferUsage.Vertex, Name: "colors"), colors);
        return mesh;
    }

    /// <summary>Draws the quad in <paramref name="albedo"/> lit by <paramref name="model"/> and returns the centre pixel.</summary>
    private static Color Shade(Sdl3GpuDevice device, GpuProgram lit, MeshGpu quad, LightingModel model, Color albedo)
    {
        var color = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene"));
        var depth = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "depth"));
        var view = Matrix4x4.CreateLookAt(new Vector3(0, 0, 5), Vector3.Zero, Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(1f, 1f, 0.1f, 100f);
        var target = new RectI(0, 0, Size, Size);


        var draws = new MeshDraw();
        ImageData? image = null;
        var cmd = device.BeginFrame(Size, Size)!;
        var fogOff = new FroxelFog { DeviceSource = () => device }.Bindings(active: false);
        Assert.True(draws.BeginCamera(device, color, depth, target, ViewState.Create(view, projection, offscreen: true, device.Conventions, target, null),
            fullTarget: true, null, targetClear: Color.Black));
        var off = new ClusteredLights { DeviceSource = () => device }.Bindings(active: false);
        draws.SetClusters(off.Lights, off.Cells, off.Indices);
        draws.SetFog(fogOff.Header, fogOff.Volume);
        // The view's lighting, as LitShader uploads it: one white directional light shining on the quad at 45° (from
        // the right, off the view so the highlight stays out of the centre), white hemispheric ambient, no image-based lighting, fog or shadows.
        var w = lit.Begin();
        w.Set(lit.Find("viewPos"), new Vector3(0, 0, 5));
        w.Set(lit.Find("viewDir"), -Vector3.UnitZ);
        w.Set(lit.Find("flipFacing"), 1); // an off-screen pass, as the renderer says for one
        w.Set(lit.Find("ambient"), new Vector3(0.1f));
        w.Set(lit.Find("ambientGround"), new Vector3(0.1f));
        w.Set(lit.Find("dirCount"), 1);
        w.SetArray(lit.Find("dirDirection"), [Vector3.Normalize(new Vector3(-1, 0, -1))]);
        w.SetArray(lit.Find("dirColor"), [new Vector3(0.7f)]);
        w.Set(lit.Find("pointCount"), 0);
        w.Set(lit.Find("spotCount"), 0);
        w.Set(lit.Find("fogEnabled"), 0);
        w.Set(lit.Find("receiveShadows"), 0);
        w.Set(lit.Find("shadowLight"), -1);
        w.Set(lit.Find("yetiLightModel"), model == LightingModel.Classic ? 0 : 1);
        w.Set(lit.Find("yetiIblParams"), Vector4.Zero);
        w.Set(lit.Find("yetiPbr"), new Vector4(0f, PbrFactors.DefaultRoughness, 1f, 1f)); // a new Material's dielectric
        w.Set(lit.Find("yetiPbrMaps"), 0);
        w.Set(lit.Find("unlit"), 0);
        w.Set(lit.Find("emissive"), 0f);
        cmd.PushUniforms(w.Done()); // inside the pass, as the device contract wants (D-076 S1)
        draws.Draw(quad, lit, Matrix4x4.Identity, albedo, [new TextureBinding(0, device.White)], twoSided: true);
        draws.EndCamera();
        cmd.Readback(color, i => image = i);
        device.EndFrame(cmd);
        for (var i = 0; i < 4 && image == null; i++) device.EndFrame(device.BeginFrame(Size, Size)!);
        Assert.NotNull(image);
        device.Destroy(color);
        device.Destroy(depth);
        var p = (Size / 2 * Size + Size / 2) * 4;
        return new Color(image.Pixels[p], image.Pixels[p + 1], image.Pixels[p + 2], image.Pixels[p + 3]);
    }

    /// <summary>The hue of a colour in degrees (HSV).</summary>
    internal static float Hue(Color c)
    {
        float r = c.R, g = c.G, b = c.B;
        var max = MathF.Max(r, MathF.Max(g, b));
        var d = max - MathF.Min(r, MathF.Min(g, b));
        if (d <= 0f) return 0f;
        var h = max == r ? (g - b) / d : max == g ? 2f + (b - r) / d : 4f + (r - g) / d;
        return (h * 60f + 360f) % 360f;
    }

    private static float Luma(Color c) => 0.2126f * c.R + 0.7152f * c.G + 0.0722f * c.B;

    [Fact]
    public void A_diffuse_surface_facing_a_white_light_keeps_its_hue_and_roughly_its_classic_brightness_under_pbr_on_a_real_gpu()
    {
        using var device = RealDevice();
        if (device == null) return;
        var lit = GpuProgram.Compile(device, LitShader.ReadResource("lit.vert"), LitShader.ReadResource("lit.frag"), new Lighting().FreezeDefines(), "lit", out var log);
        Assert.True(lit != null, log);
        var quad = Quad(device);
        // Yellow, the Sandbox3D platform's orange, the robot's glTF base colour as a display colour (GltfExtras.ToDisplay)
        // and the Forest hills' green. Measured on SDL3 Vulkan, RTX 4060 (M22 hue fix): yellow (255, 220, 0) is (156, 135, 4), hue 51.7°,
        // under Classic and (153, 132, 27), hue 50.0°, under PBR; the others within 1° of their albedo, brightness within 2%.
        // PBR's few degrees come from its grey specular, added in linear light and encoded with the diffuse.
        foreach (var albedo in (Color[])[new(255, 220, 0), new(230, 150, 60), new(222, 161, 64), new(96, 128, 70)])
        {
            var classic = Shade(device, lit, quad, LightingModel.Classic, albedo);
            var pbr = Shade(device, lit, quad, LightingModel.Pbr, albedo);
            var expected = Hue(albedo);
            Assert.True(MathF.Abs(Hue(classic) - expected) < 2.5f, $"Classic {classic} hue {Hue(classic)} vs albedo {albedo} hue {expected}");
            Assert.True(MathF.Abs(Hue(pbr) - expected) < 2.5f, $"PBR {pbr} hue {Hue(pbr)} vs albedo {albedo} hue {expected}");
            var ratio = Luma(pbr) / Luma(classic);
            Assert.True(ratio is > 0.9f and < 1.1f, $"PBR {pbr} vs Classic {classic}: brightness ratio {ratio}");
        }
        foreach (var s in quad.Streams)
            if (!s.IsNull) device.Destroy(s);
    }
}

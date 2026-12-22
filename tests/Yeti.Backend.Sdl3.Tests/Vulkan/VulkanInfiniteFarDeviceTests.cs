using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Graphics;
using Yeti.Tools.Sdl3ShaderSeed;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23b B5c part 3: a perspective camera on the native full tier draws with an infinite far plane. The lit twin draws a
/// quad far beyond the camera's <see cref="Camera3D.Far"/> through <see cref="CameraView.From3D"/>'s projection, as the
/// renderer does: it lands in the depth buffer at <c>near / distance</c> (reverse-Z), where the finite projection clips it.
/// On a real GPU, with the validation layers when installed; skipped where no GPU meets the native baseline.
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class VulkanInfiniteFarDeviceTests
{
    private const int Size = 64;
    private const float Near = 0.1f, Far = 100f, Distance = 2000f;

    private static MeshGpu Quad(IGpuDevice device)
    {
        var mesh = new MeshGpu { VertexCount = 4, IndexCount = 6 };
        ReadOnlySpan<Vector3> positions = [new(-1, -1, 0), new(1, -1, 0), new(1, 1, 0), new(-1, 1, 0)];
        ReadOnlySpan<Vector2> uvs = [new(0, 1), new(1, 1), new(1, 0), new(0, 0)];
        ReadOnlySpan<Vector3> normals = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ];
        ReadOnlySpan<ushort> indices = [0, 1, 2, 0, 2, 3];
        mesh.Streams[0] = device.CreateBuffer(new BufferDesc(48, BufferUsage.Vertex), MemoryMarshal.AsBytes(positions));
        mesh.Streams[1] = device.CreateBuffer(new BufferDesc(32, BufferUsage.Vertex), MemoryMarshal.AsBytes(uvs));
        mesh.Streams[2] = device.CreateBuffer(new BufferDesc(48, BufferUsage.Vertex), MemoryMarshal.AsBytes(normals));
        mesh.Indices = device.CreateBuffer(new BufferDesc(12, BufferUsage.Index), MemoryMarshal.AsBytes(indices));
        return mesh;
    }

    private static GpuTexture Target(IGpuDevice device, TextureFormat format) =>
        device.CreateTexture(new TextureDesc(Size, Size, format, TextureUsage.Sampled | TextureUsage.RenderTarget));

    [Fact]
    public void A_quad_far_beyond_the_cameras_far_plane_is_drawn_and_stores_reverse_z_depth()
    {
        using var device = NativeReference.Native(syncValidation: true);
        var defines = EnginePrograms.LightDefines();
        var program = GpuProgram.Compile(device, EnginePrograms.Read("lit.vert"), EnginePrograms.Read("lit.frag"), defines, "lit", out var log)
            ?? throw new InvalidOperationException(log);
        var (_, vertex2, fragment2, defines2) = LitInterface2.Programs(defines)[0];
        var compiled = device.CreateShader2(new ShaderDesc2(vertex2, fragment2, "lit (v2)", defines2, LitInterface2.Include));
        Assert.True(compiled.Ok, compiled.Log);
        program.V2 = new V2Twin(compiled.Shader, V2ProgramKind.Lit, false, program, defines);

        var w = program.Begin();
        w.Set(program.Find("viewPos"), Vector3.Zero);
        w.Set(program.Find("viewDir"), -Vector3.UnitZ);
        w.Set(program.Find("ambient"), new Vector3(0.6f, 0.6f, 0.6f));
        w.Set(program.Find("ambientGround"), new Vector3(0.6f, 0.6f, 0.6f));
        w.Set(program.Find("dirCount"), 0);
        w.Set(program.Find("shadowLight"), -1);
        w.Set(program.Find("yetiLightModel"), 0);
        w.Set(program.Find("flipFacing"), 1);
        w.Set(program.Find("fogEnabled"), 0);
        program.Push(w);
        program.ViewVersion++;

        var mesh = Quad(device);
        var white = device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba8, Name: "white"));
        device.UploadTexture(white, new TextureRegion(0, 0, 1, 1), [255, 255, 255, 255]);
        var lights = device.CreateBuffer(new BufferDesc(64, BufferUsage.Storage), new byte[64]);
        var cells = device.CreateBuffer(new BufferDesc(256, BufferUsage.Storage), new byte[256]);
        var indices = device.CreateBuffer(new BufferDesc(16, BufferUsage.Storage), new byte[16]);
        var fogHeader = device.CreateBuffer(new BufferDesc(128, BufferUsage.Storage), new byte[128]);
        var fogVolume = device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba16F, TextureUsage.Storage, Depth: 2));
        TextureBinding[] textures = [new TextureBinding(TextureUnits.Albedo, white)];
        // A quad 20 times farther than the far plane, filling the middle of the view.
        var transform = Matrix4x4.Transpose(Matrix4x4.CreateScale(600f) * Matrix4x4.CreateTranslation(0, 0, -Distance));
        var camera = new Camera3D { FieldOfView = 60f, Near = Near, Far = Far, LayerMask = uint.MaxValue };
        var rect = new RectI(0, 0, Size, Size);

        (ImageData Color, ImageData Depth) Draw(bool infinite)
        {
            var view = CameraView.From3D(default, camera, Matrix4x4.Identity, Size, Size, infinite);
            Assert.Equal(infinite, view.InfiniteFar);
            var state = ViewState.Create(view.View, view.Projection, offscreen: true, device.Conventions, rect, null);
            var (color, depth) = (Target(device, TextureFormat.Rgba8), Target(device, TextureFormat.Depth24));
            var draws = new MeshDraw();
            var images = NativeReference.Frame(device, _ =>
            {
                Assert.True(draws.BeginCamera(device, color, depth, rect, state, fullTarget: true, clearColor: new Color(0, 0, 0, 255), targetClear: new Color(0, 0, 0, 255)));
                draws.SetClusters(lights, cells, indices);
                draws.SetFog(fogHeader, fogVolume);
                var all = program.Begin();
                all.Include(ulong.MaxValue, true);
                GpuInterop.Commands(device)!.PushUniforms(all.Done());
                draws.Draw(mesh, program, transform, new Color(255, 255, 255, 255), textures, twoSided: true);
                draws.EndCamera();
            }, Size, Size, color, depth);
            return (images[0], images[1]);
        }

        // The finite projection (SDL3's and raylib's, and native's before B5c part 3) clips the quad: nothing drawn.
        var finite = Draw(infinite: false);
        Assert.Equal(new Color(0, 0, 0, 255), finite.Color.GetRgba8(Size / 2, Size / 2));
        Assert.Equal(1f, MemoryMarshal.Cast<byte, float>(finite.Depth.Pixels)[Size / 2 * Size + Size / 2]);

        // The infinite one draws it, and its depth is near / distance stored (read back as 1 − stored, standard depth).
        var drawn = Draw(infinite: true);
        Assert.NotEqual(new Color(0, 0, 0, 255), drawn.Color.GetRgba8(Size / 2, Size / 2));
        var readBack = MemoryMarshal.Cast<byte, float>(drawn.Depth.Pixels)[Size / 2 * Size + Size / 2];
        var stored = 1f - readBack;
        Assert.True(stored > 0f, "the quad's depth is the far clear value");
        Assert.True(MathF.Abs(stored - Near / Distance) <= 4 * NativeReference.DepthStep,
            $"stored depth {stored}, expected near / distance = {Near / Distance} (within four 24-bit steps)");
        // Linear depth from it, as yetiLinearDepth decodes reverse-Z: one 24-bit step is about 0.1 % of it at 2 km.
        Assert.Equal(Distance, Near / stored, Distance * 5e-3f);
        NativeReference.Clean(device);
    }
}

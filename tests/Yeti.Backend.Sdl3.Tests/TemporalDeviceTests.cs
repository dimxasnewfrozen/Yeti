using System.Numerics;
using SDL3;
using Yeti.Graphics;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M22 S4 (D-076): the temporal anti-aliasing programs and the reflection trace through the SDL3 toolchain (SPIR-V and
/// MSL, no GPU), then the motion vectors on a real SDL_gpu device: the built-in lit shader drawing a quad into a camera
/// with its G-buffer, read back. A static camera and a static quad write zero; a quad that moved writes where it was,
/// as <see cref="TemporalMath.Velocity"/> computes it. The device tests skip where SDL can't create a GPU device, as
/// <see cref="FoliageDeviceTests"/>'s do.
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public sealed class TemporalDeviceTests
{
    private const int Size = 64;

    [Fact]
    public void The_taa_programs_and_the_reflection_trace_compile_to_spirv_and_msl_within_the_limits()
    {
        var vert = LitShader.ReadResource("post.vert");
        foreach (var target in (Sdl3ShaderTarget[])[Sdl3ShaderTarget.Spirv, Sdl3ShaderTarget.Msl])
        {
            foreach (var file in new[] { "taa_resolve.frag", "taa_sharpen.frag", "ao_temporal.frag" })
            {
                var desc = new ShaderDesc(ShaderPreprocessor.Prepare(vert, ShaderStage.Vertex, "", GpuProgram.EngineInclude, GpuConventions.Sdl3),
                    ShaderPreprocessor.Prepare(LitShader.ReadResource(file), ShaderStage.Fragment, "", GpuProgram.EngineInclude, GpuConventions.Sdl3), file);
                var program = Sdl3ShaderCompiler.CompileUncached(desc, target);
                Assert.True(program.Program != null, file + ": " + program.Log);
            }
            foreach (var file in PostProcessor.TemporalKernelFiles)
            {
                var result = Sdl3ShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(PostProcessor.PrepareKernel(file, GpuConventions.Sdl3), file), target);
                Assert.True(result.Shader != null, file + ": " + result.Log);
                Assert.True(result.Shader.ReadOnlyTextures.Length <= StorageSlots.PerStage && result.Shader.ReadWriteTextures.Length <= StorageSlots.PerStage, file);
            }
        }
    }

    /// <summary>A real SDL_gpu device (debug, validation on where the driver has it), or a skip.</summary>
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

    /// <summary>A 2 m quad in the XY plane around the origin (positions only: the lit shader's other inputs read their defaults).</summary>
    private static MeshGpu Quad(IGpuDevice device)
    {
        Vector3[] positions = [new(-1, -1, 0), new(1, -1, 0), new(1, 1, 0), new(-1, -1, 0), new(1, 1, 0), new(-1, 1, 0)];
        var mesh = new MeshGpu { VertexCount = positions.Length };
        mesh.Streams[0] = device.CreateBuffer(new BufferDesc(positions.Length * 12, BufferUsage.Vertex, Name: "quad"),
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(positions.AsSpan()));
        return mesh;
    }

    /// <summary>Draws the quad at <paramref name="now"/> (last frame at <paramref name="before"/>) with the lit shader into a G-buffer camera; returns the motion vectors and the surface.</summary>
    private static (Vector2[] Velocity, Vector4[] Surface) Draw(Sdl3GpuDevice device, GpuProgram lit, MeshGpu quad, Matrix4x4 before, Matrix4x4 now,
        in Matrix4x4 view, in Matrix4x4 projection, in Matrix4x4 previousView)
    {
        var color = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene"));
        var depth = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "depth"));
        var velocity = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rg16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "motion vectors"));
        var surface = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "surface"));
        var motion = new MotionVectors();
        motion.BeginFrame(true);
        motion.Track(1, before, -1, out _);
        motion.BeginFrame(true);
        var drawn = previousView * ViewState.Flipped(projection); // the scene buffer's projection as drawn (Y flipped)
        var camera = motion.AddView(drawn, Vector2.Zero, Vector4.Zero);
        var slot = motion.Track(1, now, -1, out _);
        var target = new RectI(0, 0, Size, Size);
        var draws = new MeshDraw();
        ImageData? motionImage = null, surfaceImage = null;
        var cmd = device.BeginFrame(Size, Size)!;
        motion.Upload(cmd, device);
        // M22 S8: and the volumetric fog's header and volume; placeholders (made outside the pass) say "off".
        var fogOff = new FroxelFog { DeviceSource = () => device }.Bindings(active: false);
        Assert.True(draws.BeginCamera(device, color, depth, target, ViewState.Create(view, projection, offscreen: true, device.Conventions, target, null),
            fullTarget: true, null, targetClear: Color.Black, new GBufferTargets(velocity, surface, camera, motion.Texture)));
        // The lit program reads the light cluster buffers on SDL3 (M22 S5); Renderer3D binds placeholders when a view isn't clustered.
        var off = new ClusteredLights { DeviceSource = () => device }.Bindings(active: false);
        draws.SetClusters(off.Lights, off.Cells, off.Indices);
        draws.SetFog(fogOff.Header, fogOff.Volume);
        if (slot >= 0) draws.BeginMotion(slot);
        draws.Draw(quad, lit, Matrix4x4.Transpose(now), Color.White, [new TextureBinding(0, device.White)], twoSided: true);
        draws.EndMotion();
        draws.EndCamera();
        cmd.Readback(velocity, image => motionImage = image);
        cmd.Readback(surface, image => surfaceImage = image);
        device.EndFrame(cmd);
        for (var i = 0; i < 4 && (motionImage == null || surfaceImage == null); i++) device.EndFrame(device.BeginFrame(Size, Size)!);
        Assert.NotNull(motionImage);
        Assert.NotNull(surfaceImage);
        foreach (var t in (ReadOnlySpan<GpuTexture>)[color, depth, velocity, surface]) device.Destroy(t);
        motion.Unload(device);

        var v = new Vector2[Size * Size];
        var s = new Vector4[Size * Size];
        for (var i = 0; i < v.Length; i++)
        {
            v[i] = new Vector2((float)BitConverter.ToHalf(motionImage.Pixels, i * 4), (float)BitConverter.ToHalf(motionImage.Pixels, i * 4 + 2));
            s[i] = new Vector4((float)BitConverter.ToHalf(surfaceImage.Pixels, i * 8), (float)BitConverter.ToHalf(surfaceImage.Pixels, i * 8 + 2),
                (float)BitConverter.ToHalf(surfaceImage.Pixels, i * 8 + 4), (float)BitConverter.ToHalf(surfaceImage.Pixels, i * 8 + 6));
        }
        return (v, s);
    }

    [Fact]
    public void The_lit_shader_writes_zero_motion_for_a_static_quad_and_its_offset_for_a_moved_one_on_a_real_gpu()
    {
        using var device = RealDevice();
        if (device == null) return;
        var lit = GpuProgram.Compile(device, LitShader.ReadResource("lit.vert"), LitShader.ReadResource("lit.frag"), new Lighting().FreezeDefines(), "lit", out var log);
        Assert.True(lit != null, log);
        var quad = Quad(device);
        var view = Matrix4x4.CreateLookAt(new Vector3(0, 0, 5), Vector3.Zero, Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(1f, 1f, 0.1f, 100f);
        var center = (Size / 2) * Size + Size / 2;

        // A static camera and a static quad: zero everywhere, the quad and the cleared background alike.
        var (still, surface) = Draw(device, lit, quad, Matrix4x4.Identity, Matrix4x4.Identity, view, projection, view);
        Assert.All(still, v => Assert.Equal(Vector2.Zero, v));
        Assert.Equal(1f, surface[center].W); // the quad wrote its surface (alpha 1)...
        Assert.Equal(Vector4.Zero, surface[0]); // ...the corner is the clear: no surface

        // The camera moved, the quad didn't: the camera's motion isn't the quad's own, so still zero.
        var moved = Matrix4x4.CreateLookAt(new Vector3(0.4f, 0, 5), new Vector3(0.4f, 0, 0), Vector3.UnitY);
        (still, _) = Draw(device, lit, quad, Matrix4x4.Identity, Matrix4x4.Identity, view, projection, moved);
        Assert.True(MathF.Abs(still[center].X) < 1e-3f && MathF.Abs(still[center].Y) < 1e-3f, still[center].ToString());

        // The quad moved 0.5 m to +X: it writes where it was, as the CPU maths says (in uv as drawn).
        var before = Matrix4x4.Identity;
        var now = Matrix4x4.CreateTranslation(0.5f, 0, 0);
        var (velocity, _) = Draw(device, lit, quad, before, now, view, projection, view);
        var drawn = view * ViewState.Flipped(projection);
        var expected = TemporalMath.Velocity(Vector3.Zero, new Vector3(0.5f, 0, 0), drawn);
        Assert.True(expected.X < -0.01f);
        Assert.True(TemporalMath.ToUv(new Vector3(0.5f, 0, 0), drawn, out var uv)); // the quad's centre this frame
        var pixel = (int)(uv.Y * Size) * Size + (int)(uv.X * Size);
        Assert.Equal(expected.X, velocity[pixel].X, 2);
        Assert.Equal(expected.Y, velocity[pixel].Y, 2);
        Assert.Equal(Vector2.Zero, velocity[0]); // the background moved with nothing
        device.Destroy(quad.Streams[0]);
        device.Destroy(lit.Handle);
    }
}

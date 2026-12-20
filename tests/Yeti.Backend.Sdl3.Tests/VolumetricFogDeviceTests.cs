using System.Numerics;
using System.Runtime.InteropServices;
using SDL3;
using Yeti.Graphics;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M22 S8 (D-076): volumetric fog through the SDL3 toolchain (SPIR-V and MSL, no GPU): the three kernels, and every
/// program that includes yeti_fog.glsl reading the header and the volume at slot 12 within SDL3's per-stage limits; then
/// on a real SDL_gpu device a tiny volume of homogeneous fog lit by the ambient only, its integrated volume read back
/// through a compute pass that copies it into a buffer (3D textures can't be read back, D-076 S1), compared with the
/// closed form (<see cref="FroxelMath.Integrate"/>). The device test skips where SDL can't create a GPU device, as
/// <see cref="ClusteredLightingDeviceTests"/>'s do.
/// </summary>
public sealed class VolumetricFogDeviceTests
{
    private static readonly string[] FoggedPrograms = ["lit", "lit (skinned)", "terrain", "decal", "impostor", "foliage", "sky", "particles gpu"];

    [Fact]
    public void The_kernels_and_every_fogged_program_compile_to_spirv_and_msl_within_the_limits()
    {
        var programs = Yeti.Tools.Sdl3ShaderSeed.EnginePrograms.All();
        foreach (var target in (Sdl3ShaderTarget[])[Sdl3ShaderTarget.Spirv, Sdl3ShaderTarget.Msl])
        {
            foreach (var file in FroxelFog.KernelFiles)
            {
                var kernel = Sdl3ShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(FroxelFog.PrepareKernel(file, GpuConventions.Sdl3), file), target);
                Assert.True(kernel.Shader != null, file + ": " + kernel.Log);
                Assert.True(kernel.Shader.ReadOnlyBuffers.Length + kernel.Shader.ReadWriteBuffers.Length <= StorageSlots.PerStage, file);
            }
            foreach (var name in FoggedPrograms)
            {
                var p = programs.Single(x => x.Name == name);
                var result = Sdl3ShaderCompiler.CompileUncached(Sdl3ShaderSeed.Prepare(p, Yeti.Tools.Sdl3ShaderSeed.EnginePrograms.Include), target);
                Assert.True(result.Program != null, name + ": " + result.Log);
                var program = result.Program;
                Assert.True(program.Vertex.UniformBytes <= Sdl3ShaderCompiler.MaxStageUniformBytes, name);
                Assert.True(program.Fragment.UniformBytes <= Sdl3ShaderCompiler.MaxStageUniformBytes, name);
                // The header (buffer 12) and the volume (texture 12), read-only; the sky reads nothing else.
                Assert.Contains(program.Reflection.Storage, s => s is { Slot: FroxelFog.SlotHeader, Texture: false, Writable: false });
                Assert.Contains(program.Reflection.Storage, s => s is { Slot: FroxelFog.SlotVolume, Texture: true, Writable: false });
                Assert.True(program.Reflection.Storage.Count(s => !s.Texture) <= StorageSlots.PerStage, name);
                if (name == "sky") Assert.Equal(2, program.Reflection.Storage.Count);
            }
            // The IBL capture variant of the sky reads no fog (it draws outside any camera).
            var capture = Sdl3ShaderCompiler.CompileUncached(Sdl3ShaderSeed.Prepare(programs.Single(x => x.Name == "sky capture"),
                Yeti.Tools.Sdl3ShaderSeed.EnginePrograms.Include), target);
            Assert.Empty(capture.Program!.Reflection.Storage);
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

    // Copies a 3D storage volume into a buffer (x fastest, then y, then z), since SDL_gpu reads no 3D texture back.
    private const string CopyKernel = """
        #version 450
        layout(local_size_x = 4, local_size_y = 4, local_size_z = 4) in;
        layout(rgba16f, binding = 0) readonly uniform image3D volume;
        layout(std430, binding = 0) writeonly buffer Texels { vec4 texels[]; };
        uniform ivec4 size;
        void main()
        {
            ivec3 id = ivec3(gl_GlobalInvocationID);
            if (any(greaterThanEqual(id, size.xyz))) return;
            texels[(id.z * size.y + id.y) * size.x + id.x] = imageLoad(volume, id);
        }
        """;

    [Fact]
    public void Homogeneous_fog_lit_by_the_ambient_integrates_on_the_gpu_to_the_closed_form()
    {
        var device = RealDevice()!;
        Assert.SkipUnless(device.Caps.StorageTextures3D, "This GPU has no 3D storage textures (the fog falls back to the distance fog).");
        var fog = new FroxelFog { DeviceSource = () => device, Warning = m => Assert.Fail(m) };
        var clusters = new ClusteredLights { DeviceSource = () => device };
        try
        {
            const int gx = 8, gy = 4, gz = 8;
            const float sigma = 0.1f;
            var settings = new VolumetricFog
            {
                Mode = VolumetricFogMode.On, Resolution = VolumetricFogResolution.Full, TilesX = gx, TilesY = gy, Slices = gz, Distance = 40f,
                Density = sigma, HeightFalloff = 0f, NoiseStrength = 0f, Albedo = Color.White, AmbientIntensity = 1f, DirectIntensity = 0f,
            };
            var camera = new CameraView
            {
                Position = new Vector3(0, 2, 0), Forward = -Vector3.UnitZ, Up = Vector3.UnitY, Near = 0.1f, Far = 100f, Is3D = true,
                View = Matrix4x4.CreateLookAt(new Vector3(0, 2, 0), new Vector3(0, 2, -1), Vector3.UnitY),
                Projection = CameraView.GlPerspective(MathF.PI / 3f, 2f, 0.1f, 100f),
            };
            var ambient = new Vector3(0.5f); // display: linear 0.5^2.2 from above and below
            var placeholders = clusters.Bindings(active: false);
            var copy = device.CreateComputeShader(new ComputeShaderDesc(ShaderPreprocessor.PrepareCompute(CopyKernel, "", _ => null, device.Conventions), "fog copy"));
            Assert.True(copy.Ok, copy.Log);
            var copyPipeline = device.GetComputePipeline(new ComputePipelineDesc(copy.Shader));
            var texels = device.CreateBuffer(new BufferDesc(gx * gy * gz * 16, BufferUsage.Storage, Name: "fog texels"));

            var cmd = device.BeginFrame(64, 64)!;
            Assert.True(fog.Upload(cmd, settings, [], camera.Position));
            var inputs = new FogLightInputs
            {
                ShadowLight = -1, AmbientUp = ambient, AmbientDown = ambient, FullResolution = true, CameraKey = 1,
                ClusterLights = placeholders.Lights, ClusterCells = placeholders.Cells, ClusterIndices = placeholders.Indices,
            };
            Assert.True(fog.Build(cmd, camera, inputs));
            var (_, _, integrated, header, _) = fog.Resources;
            cmd.BeginComputePass([StorageBinding.Of(0, texels)], "fog copy");
            cmd.BindComputePipeline(copyPipeline);
            cmd.BindStorage([StorageBinding.Of(0, integrated)]);
            var block = new byte[Math.Max(16, copy.Reflection!.BlockSize)];
            var w = new UniformWriter(copy.Shader, copy.Reflection, block);
            w.Set(copy.Reflection.Find("size"), gx, gy, gz, 0);
            cmd.PushUniforms(w.Done());
            cmd.Dispatch(2, 1, 2);
            cmd.EndComputePass();
            device.EndFrame(cmd);

            var values = MemoryMarshal.Cast<byte, Vector4>(device.ReadBufferForTests(texels, 0, gx * gy * gz * 16)).ToArray();
            var view = fog.View;
            var light = MathF.Pow(0.5f, 2.2f); // the ambient in linear light; the fog's albedo is white
            for (var y = 0; y < gy; y++)
                for (var x = 0; x < gx; x++)
                {
                    var (a, b) = FroxelMath.Ray(view, (x + 0.5f) / gx, (y + 0.5f) / gy);
                    var perDepth = FroxelMath.RayLengthPerDepth(view, a, b);
                    for (var z = 0; z < gz; z++)
                    {
                        var length = FroxelMath.BoundaryDepth(view, z + 1) * perDepth; // homogeneous: only the total length matters
                        var t = MathF.Exp(-sigma * length);
                        var v = values[(z * gy + y) * gx + x];
                        Assert.Equal(t, v.W, 0.004f); // half floats
                        Assert.Equal(light * (1f - t), v.X, 0.004f);
                        Assert.Equal(v.X, v.Z, 0.002f); // grey
                    }
                }
            // The view header the surfaces read: the view-projection, the eye with the "active" flag, the far depth, the grid.
            var bytes = device.ReadBufferForTests(header, 0, FroxelFog.HeaderBytes);
            var viewProj = MemoryMarshal.Read<Matrix4x4>(bytes);
            for (var i = 0; i < 16; i++) Assert.Equal(view.ViewProjection[i / 4, i % 4], viewProj[i / 4, i % 4], 4);
            Assert.Equal(new Vector4(camera.Position, 1f), MemoryMarshal.Read<Vector4>(bytes.AsSpan(64)));
            Assert.Equal(new Vector4(camera.Forward, 40f), MemoryMarshal.Read<Vector4>(bytes.AsSpan(80)));
            Assert.Equal(new Vector4(view.Near, view.SliceScale, view.FirstBoundary, 0f), MemoryMarshal.Read<Vector4>(bytes.AsSpan(96)));
            Assert.Equal([gx, gy, gz, 0], MemoryMarshal.Cast<byte, int>(bytes.AsSpan(112, 16)).ToArray());
            device.Destroy(texels);
            device.Destroy(copy.Shader);
        }
        finally
        {
            fog.Unload();
            clusters.Unload();
            device.Dispose();
            SDL.QuitSubSystem(SDL.InitFlags.Video);
        }
    }
}

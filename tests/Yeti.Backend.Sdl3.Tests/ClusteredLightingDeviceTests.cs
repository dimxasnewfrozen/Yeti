using System.Numerics;
using System.Runtime.InteropServices;
using SDL3;
using Yeti.Graphics;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M22 S5 (D-076): clustered lighting through the SDL3 toolchain (SPIR-V and MSL, no GPU): the build kernel, and every
/// program that includes yeti_lighting.glsl compiled with the light clusters' storage buffers within SDL3's per-stage
/// limits; then on a real SDL_gpu device a tiny scene's clusters built and read back, compared with the CPU reference
/// (<see cref="ClusterMath.Assign"/>). The device test skips where SDL can't create a GPU device, as
/// <see cref="GpuParticleDeviceTests"/>'s do.
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public sealed class ClusteredLightingDeviceTests
{
    private static readonly string[] LitPrograms = ["lit", "lit (skinned)", "terrain", "decal", "impostor", "foliage", "particles gpu"];

    [Fact]
    public void The_kernel_and_every_clustered_program_compile_to_spirv_and_msl_within_the_limits()
    {
        var programs = Yeti.Tools.Sdl3ShaderSeed.EnginePrograms.All();
        foreach (var target in (Sdl3ShaderTarget[])[Sdl3ShaderTarget.Spirv, Sdl3ShaderTarget.Msl])
        {
            var kernel = Sdl3ShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(ClusteredLights.PrepareKernel(GpuConventions.Sdl3), "clusters"), target);
            Assert.True(kernel.Shader != null, kernel.Log);
            Assert.Single(kernel.Shader.ReadOnlyBuffers);
            Assert.Equal(2, kernel.Shader.ReadWriteBuffers.Length);
            foreach (var name in LitPrograms)
            {
                var p = programs.Single(x => x.Name == name);
                var desc = Sdl3ShaderSeed.Prepare(p, Yeti.Tools.Sdl3ShaderSeed.EnginePrograms.Include);
                var result = Sdl3ShaderCompiler.CompileUncached(desc, target);
                Assert.True(result.Program != null, name + ": " + result.Log);
                var program = result.Program;
                Assert.True(program.Vertex.UniformBytes <= Sdl3ShaderCompiler.MaxStageUniformBytes, name);
                Assert.True(program.Fragment.UniformBytes <= Sdl3ShaderCompiler.MaxStageUniformBytes, name);
                // The three cluster buffers, read-only, at slots 13..15 (fragment for the lit shaders, vertex for particles).
                var slots = program.Reflection.Storage.Where(s => !s.Texture && s.Slot >= ClusteredLights.SlotLights).Select(s => s.Slot).Order().ToArray();
                Assert.Equal([ClusteredLights.SlotLights, ClusteredLights.SlotCells, ClusteredLights.SlotIndices], slots);
                Assert.All(program.Reflection.Storage, s => Assert.False(s.Writable));
                // SDL3's limit is per kind: M22 S8 adds the fog's header (buffer 12) and volume (texture 12).
                Assert.True(program.Reflection.Storage.Count(s => !s.Texture) <= StorageSlots.PerStage, name);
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

    private static LightData Point(Vector3 p, float range, float intensity = 1f) =>
        new() { Position = p, Range = range, Intensity = intensity, Color = new Vector3(intensity) };

    private static LightData Spot(Vector3 p, Vector3 direction, float range, float outer) =>
        new() { Position = p, Range = range, Intensity = 1f, Color = Vector3.One, Direction = Vector3.Normalize(direction), Cone = LightSelection.SpotCone(0f, outer), Spot = true };

    [Fact]
    public void A_tiny_scene_builds_on_the_gpu_as_the_cpu_reference_does()
    {
        var device = RealDevice()!;
        var clusters = new ClusteredLights { DeviceSource = () => device, Warning = m => Assert.Fail(m) };
        try
        {
            var points = new[]
            {
                Point(new Vector3(0, 1, -6), 2f, 3f), Point(new Vector3(-4, 0, -12), 3f, 2f), Point(new Vector3(5, 2, -20), 6f),
                Point(new Vector3(0, 0, 3), 2f), Point(new Vector3(2, -1, -2.5f), 1f, 0.5f), Point(new Vector3(-8, 3, -40), 10f, 4f),
            };
            var spots = new[]
            {
                Spot(new Vector3(0, 4, -8), new Vector3(0, -1, -0.2f), 8f, 25f), Spot(new Vector3(-3, 1, -5), new Vector3(1, 0, -1), 12f, 40f),
            };
            var settings = new ClusteredLighting { TilesX = 8, TilesY = 4, Slices = 6, MaxLightsPerCluster = 8 };
            var camera = new CameraView
            {
                Position = Vector3.Zero, Forward = -Vector3.UnitZ, Up = Vector3.UnitY, Near = 0.1f, Far = 60f, Is3D = true,
                View = Matrix4x4.CreateLookAt(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY),
                Projection = CameraView.GlPerspective(MathF.PI / 3f, 2f, 0.1f, 60f),
            };
            var view = ClusteredLights.ViewOf(settings.Clamped(), camera);
            var cmd = device.BeginFrame(64, 64)!;
            Assert.True(clusters.Upload(cmd, settings, points, spots, camera.Position));
            Assert.True(clusters.Build(cmd, view, [clusters.SpotSlot(1)], [clusters.PointSlot(0)], 1f / 16f));
            device.EndFrame(cmd);
            Assert.Equal(8, clusters.LightCount);

            // The uploaded order (strongest first), as the CPU reference sees it.
            var ordered = new LightData[8];
            for (var i = 0; i < points.Length; i++) ordered[clusters.PointSlot(i)] = points[i];
            for (var i = 0; i < spots.Length; i++) ordered[clusters.SpotSlot(i)] = spots[i];

            var (_, cellBuffer, indexBuffer) = clusters.Buffers;
            var cells = MemoryMarshal.Cast<byte, uint>(device.ReadBufferForTests(cellBuffer, ClusteredLights.HeaderBytes, view.Count * 8)).ToArray();
            // The view header the lit shaders read instead of uniforms.
            var header = device.ReadBufferForTests(cellBuffer, 0, ClusteredLights.HeaderBytes);
            var viewProj = MemoryMarshal.Read<Matrix4x4>(header);
            var expected = view.View * view.Projection; // GLSL column-major: the numerics matrix in memory order
            for (var i = 0; i < 16; i++) Assert.Equal(expected[i / 4, i % 4], viewProj[i / 4, i % 4], 5);
            Assert.Equal([8, 4, 6, 8], MemoryMarshal.Cast<byte, int>(header.AsSpan(64, 16)).ToArray());
            Assert.Equal(new Vector4(view.Near, view.SliceScale, 1f / 16f, 0f), MemoryMarshal.Read<Vector4>(header.AsSpan(80, 16)));
            var shadows = MemoryMarshal.Cast<byte, int>(header.AsSpan(96, 96)).ToArray();
            Assert.Equal(clusters.SpotSlot(1), shadows[0]);
            Assert.Equal(clusters.PointSlot(0), shadows[16]);
            Assert.Equal(22, shadows.Count(v => v == -1));
            var indices = MemoryMarshal.Cast<byte, uint>(device.ReadBufferForTests(indexBuffer, 0, view.Count * 8 * 4)).ToArray();

            // The GPU's lists sit between the reference built a hair tighter and a hair looser (float rounding at the edges).
            var tightCounts = new uint[view.Count];
            var looseCounts = new uint[view.Count];
            var tight = new uint[view.Count * 8];
            var loose = new uint[view.Count * 8];
            ClusterMath.Assign(view, ordered, 8, tightCounts, tight, grow: -1e-3f);
            ClusterMath.Assign(view, ordered, 8, looseCounts, loose, grow: 1e-3f);
            var total = 0;
            for (var c = 0; c < view.Count; c++)
            {
                Assert.Equal((uint)(c * 8), cells[c * 2]);
                var count = cells[c * 2 + 1];
                Assert.InRange(count, tightCounts[c], looseCounts[c]);
                var gpu = indices.AsSpan(c * 8, (int)Math.Min(count, 8u)).ToArray();
                Assert.Equal(gpu.Order().ToArray(), gpu); // in light order
                foreach (var i in tight.AsSpan(c * 8, (int)Math.Min(tightCounts[c], 8u))) Assert.Contains(i, gpu);
                foreach (var i in gpu) Assert.Contains(i, loose.AsSpan(c * 8, (int)Math.Min(looseCounts[c], 8u)).ToArray());
                total += (int)count;
            }
            Assert.InRange(total, 8, view.Count * 8); // the scene does light clusters
        }
        finally
        {
            clusters.Unload();
            device.Dispose();
            SDL.QuitSubSystem(SDL.InitFlags.Video);
        }
    }
}

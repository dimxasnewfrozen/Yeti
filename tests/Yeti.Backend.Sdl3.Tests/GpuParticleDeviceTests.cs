using System.Numerics;
using System.Runtime.InteropServices;
using SDL3;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M22 S6 (D-076): the GPU particle kernels and draw program through the SDL3 toolchain (SPIR-V and MSL, no GPU), then
/// on a real SDL_gpu device: a small emit and simulate read back and compared with the CPU simulation, the alpha sort,
/// and a draw read back as pixels. The device tests skip where SDL can't create a GPU device, as
/// <see cref="Sdl3ComputeDeviceTests"/>'s do.
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public sealed class GpuParticleDeviceTests
{
    private const float Dt = 0.05f;

    [Fact]
    public void Every_kernel_and_the_draw_program_compile_to_spirv_and_msl()
    {
        foreach (var target in (Sdl3ShaderTarget[])[Sdl3ShaderTarget.Spirv, Sdl3ShaderTarget.Msl])
        {
            foreach (var file in GpuParticles.KernelFiles)
            {
                var result = Sdl3ShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(GpuParticles.PrepareKernel(file, GpuConventions.Sdl3), file), target);
                Assert.True(result.Shader != null, result.Log);
                Assert.True(result.Shader.ReadWriteBuffers.Length + result.Shader.ReadOnlyBuffers.Length <= StorageSlots.PerStage, file);
            }
            var (vertex, fragment) = GpuParticles.PrepareDraw(GpuConventions.Sdl3);
            var draw = Sdl3ShaderCompiler.CompileUncached(new ShaderDesc(vertex, fragment, "particles gpu"), target);
            Assert.True(draw.Program != null, draw.Log);
            Assert.True(draw.Program.Vertex.UniformBytes <= Sdl3ShaderCompiler.MaxStageUniformBytes);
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

    private sealed class Scene(Sdl3GpuDevice device, App app, Particles particles, GpuParticles gpu) : IDisposable
    {
        public Sdl3GpuDevice Device { get; } = device;
        public App App { get; } = app;
        public Particles Particles { get; } = particles;
        public GpuParticles Gpu { get; } = gpu;

        public void Frame(Action<ICommandList>? after = null)
        {
            App.Update(Dt);
            var cmd = Device.BeginFrame(64, 64)!;
            Gpu.Simulate(cmd);
            after?.Invoke(cmd);
            Device.EndFrame(cmd);
        }

        public int[] Counters() => MemoryMarshal.Cast<byte, int>(Device.ReadBufferForTests(Gpu.Buffers.Counters, 0, 16)).ToArray();

        /// <summary>The live particles' positions, in alive-list order.</summary>
        public List<Vector3> Positions()
        {
            var alive = Counters()[1];
            var list = MemoryMarshal.Cast<byte, uint>(Device.ReadBufferForTests(Gpu.Buffers.Alive, 0, Math.Max(8, alive * 8))).ToArray();
            var data = MemoryMarshal.Cast<byte, float>(Device.ReadBufferForTests(Gpu.Buffers.Particles, 0, Gpu.Capacity * GpuParticles.ParticleStride)).ToArray();
            var result = new List<Vector3>();
            for (var i = 0; i < alive; i++)
            {
                var p = (int)list[i * 2] * (GpuParticles.ParticleStride / 4);
                result.Add(new Vector3(data[p], data[p + 1], data[p + 2]));
            }
            return result;
        }

        public void Dispose()
        {
            Gpu.Unload();
            Device.Dispose();
            SDL.QuitSubSystem(SDL.InitFlags.Video);
        }
    }

    private static Scene? NewScene(int capacity = 1024)
    {
        var device = RealDevice();
        if (device == null) return null;
        var app = new App(new AppConfig { FixedHz = 60 });
        var particles = app.Resources.Insert(new Particles());
        particles.Gpu.Capacity = capacity;
        var gpu = new GpuParticles(particles.Gpu) { DeviceSource = () => device, Warning = m => Assert.Fail(m) };
        particles.GpuSim = gpu;
        app.AddSystem(Phase.PostUpdate, new ParticleSystem(particles), SystemOrder.Late);
        app.Startup();
        return new Scene(device, app, particles, gpu);
    }

    /// <summary>Particles with no randomness: one point, one speed and direction, one lifetime.</summary>
    private static ParticleEmitter Deterministic(ParticleSimulation simulation) => new()
    {
        Simulation = simulation,
        PlayOnStart = false,
        Loop = false,
        Rate = 0,
        MaxParticles = 500,
        Shape = ParticleShape.Point,
        Direction = new Vector3(1, 2, 0),
        Speed = new ParticleRange(3f),
        Lifetime = new ParticleRange(5f),
        Gravity = new Vector3(0, -9.8f, 0),
        Drag = 0.5f,
    };

    [Fact]
    public void Emitted_and_simulated_particles_match_the_cpu_simulation_on_a_real_gpu()
    {
        using var s = NewScene();
        if (s == null) return;
        var transform = new Transform3D(new Vector3(1, 2, 3), Quaternion.CreateFromYawPitchRoll(0.6f, 0.2f, 0f), Vector3.One);
        var cpu = s.App.World.CreateEntity(transform, Deterministic(ParticleSimulation.Cpu));
        var gpu = s.App.World.CreateEntity(transform, Deterministic(ParticleSimulation.Gpu));
        s.Frame(); // the pools exist from here
        Assert.True(s.Particles.Pools.Single(p => p.Owner == gpu).GpuSlot >= 0);
        s.Particles.Emit(cpu, 8);
        s.Particles.Emit(gpu, 8);
        for (var i = 0; i < 12; i++) s.Frame();

        var counters = s.Counters();
        Assert.Equal((1024 - 8, 8), (counters[0], counters[1]));
        var expected = s.Particles.Pools.Single(p => p.Owner == cpu).Items[0].Position;
        var positions = s.Positions();
        Assert.Equal(8, positions.Count);
        Assert.All(positions, p => Assert.True(Vector3.Distance(p, expected) < 1e-3f, $"GPU {p} vs CPU {expected}"));
        Assert.Equal(8, s.Particles.Count(gpu));

        // Clear kills them on the GPU; the dead list gets every index back.
        s.Particles.Clear(gpu);
        s.Frame();
        Assert.Equal((1024, 0), (s.Counters()[0], s.Counters()[1]));
    }

    [Fact]
    public void Particles_die_after_their_lifetime_and_a_full_pool_drops_spawns_on_a_real_gpu()
    {
        using var s = NewScene(capacity: 64);
        if (s == null) return;
        var config = Deterministic(ParticleSimulation.Gpu);
        config.Lifetime = new ParticleRange(0.12f);
        var e = s.App.World.CreateEntity(new Transform3D(), config);
        s.Frame();
        s.Particles.Emit(e, 40);
        s.Frame();
        Assert.Equal((24, 40), (s.Counters()[0], s.Counters()[1]));
        s.Frame();
        s.Frame(); // 0.15 s: all dead
        Assert.Equal((64, 0), (s.Counters()[0], s.Counters()[1]));
    }

    [Fact]
    public void The_alpha_sort_orders_each_emitters_range_far_to_near_on_a_real_gpu()
    {
        using var s = NewScene(capacity: 4096);
        if (s == null) return;
        var config = Deterministic(ParticleSimulation.Gpu);
        config.Shape = ParticleShape.Box;
        config.BoxSize = new Vector3(20, 20, 20);
        config.Speed = new ParticleRange(0f);
        config.Gravity = Vector3.Zero;
        config.MaxParticles = 3000;
        var e = s.App.World.CreateEntity(new Transform3D(), config);
        s.Frame();
        s.Particles.Emit(e, 1500);
        var eye = new Vector3(0, 0, 30);
        var forward = -Vector3.UnitZ;
        var passes = 0;
        s.Frame(cmd => passes = s.Gpu.Sort(cmd, eye, forward));
        Assert.True(passes > 3);

        var alive = s.Counters()[1];
        Assert.Equal(1500, alive);
        var list = MemoryMarshal.Cast<byte, uint>(s.Device.ReadBufferForTests(s.Gpu.Buffers.DrawList, 0, alive * 4)).ToArray();
        var data = MemoryMarshal.Cast<byte, float>(s.Device.ReadBufferForTests(s.Gpu.Buffers.Particles, 0, 4096 * GpuParticles.ParticleStride)).ToArray();
        Assert.Equal(alive, list.Distinct().Count()); // a permutation
        var previous = float.MaxValue;
        foreach (var index in list)
        {
            var o = (int)index * (GpuParticles.ParticleStride / 4);
            var depth = Vector3.Dot(new Vector3(data[o], data[o + 1], data[o + 2]) - eye, forward);
            Assert.True(depth <= previous + 1e-3f, $"{depth} after {previous}");
            previous = depth;
        }
    }

    [Fact]
    public void Gpu_particles_draw_into_a_camera_target_on_a_real_gpu()
    {
        using var s = NewScene();
        if (s == null) return;
        var config = Deterministic(ParticleSimulation.Gpu);
        config.Speed = new ParticleRange(0f);
        config.Gravity = Vector3.Zero;
        config.Size = new ParticleRange(2f);
        config.Look = ParticleLook.Square;
        config.Blend = ParticleBlend.Additive;
        config.Tint = new Color(255, 128, 0);
        var e = s.App.World.CreateEntity(new Transform3D(), config);
        s.Frame();
        s.Particles.Emit(e, 1); // one: additive particles add up
        var device = s.Device;
        var color = device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "color"));
        var depth = device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "depth"));
        var draws = new MeshDraw();
        var view = Matrix4x4.CreateLookAt(new Vector3(0, 0, 10), Vector3.Zero, Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(0.5f, 1f, 0.1f, 100f);
        var target = new RectI(0, 0, 64, 64);
        ImageData? image = null;
        s.Frame(cmd =>
        {
            Assert.True(draws.BeginCamera(device, color, depth, target, ViewState.Create(view, projection, offscreen: true, device.Conventions, target, null),
                fullTarget: true, Color.Black));
            Assert.True(s.Gpu.Draw(draws, s.Particles.Pools.Single(p => p.Owner == e), device.White, Vector3.UnitX, Vector3.UnitY, new Vector3(0, 0, 10),
                default, null, [], []));
            draws.EndCamera();
            cmd.Readback(color, data => image = data);
        });
        for (var i = 0; i < 4 && image == null; i++) s.Frame();
        Assert.NotNull(image);
        // The 2-unit quad covers the middle; the corners stay black.
        var center = (32 * 64 + 32) * 4;
        Assert.Equal((255, 128, 0), (image.Pixels[center], image.Pixels[center + 1], image.Pixels[center + 2]));
        Assert.Equal((0, 0, 0), (image.Pixels[0], image.Pixels[1], image.Pixels[2]));
    }
}

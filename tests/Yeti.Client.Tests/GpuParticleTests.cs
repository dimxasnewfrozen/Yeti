using System.Numerics;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Yeti.Client.Tests;

/// <summary>
/// M22 S6 (D-076): GPU particles on the <see cref="RecordingDevice"/>, with no GPU: which emitters go to the GPU and
/// which fall back to the CPU (GL has no compute), the spawn batches and the live-count estimate, the quality tiers'
/// budget, and the compute passes, sorting and indirect draw a frame records, validated against the SDL3 rules.
/// </summary>
public sealed class GpuParticleTests
{
    private const float Dt = 0.05f;

    private static readonly GpuCaps Sdl3Like = new(8192, 4, TimestampQueries: false, SamplerObjects: true, FramesInFlight: 2, DebugGroups: true,
        Compute: true, StorageBuffers: true, IndirectDraws: true, Textures3D: true);

    private sealed class Scene : IDisposable
    {
        public required App App { get; init; }
        public required Particles Particles { get; init; }
        public required GpuParticles Gpu { get; init; }
        public required RecordingDevice Device { get; init; }
        public List<string> Warnings { get; } = [];

        public void Dispose() => Device.Dispose();
    }

    private static Scene NewScene(GpuCaps? caps = null, int capacity = 4096)
    {
        var device = new RecordingDevice { Caps = caps ?? Sdl3Like };
        var app = new App(new AppConfig { FixedHz = 60 });
        var particles = app.Resources.Insert(new Particles());
        particles.Gpu.Capacity = capacity;
        var gpu = new GpuParticles(particles.Gpu) { DeviceSource = () => device };
        particles.GpuSim = gpu;
        var scene = new Scene { App = app, Particles = particles, Gpu = gpu, Device = device };
        particles.Warning = scene.Warnings.Add;
        gpu.Warning = scene.Warnings.Add;
        app.AddSystem(Phase.PostUpdate, new ParticleSystem(particles), SystemOrder.Late);
        app.Startup();
        return scene;
    }

    private static ParticleEmitter Emitter(ParticleSimulation simulation, float rate = 0) => new()
    {
        Simulation = simulation,
        Rate = rate,
        Loop = true,
        PlayOnStart = rate > 0,
        Lifetime = new ParticleRange(1f),
        Speed = new ParticleRange(1f),
        MaxParticles = 1000,
    };

    private static Entity Spawn(Scene s, in ParticleEmitter emitter) => s.App.World.CreateEntity(new Transform3D(new Vector3(1, 2, 3)), emitter);

    private static ParticlePool Pool(Scene s, Entity e) => s.Particles.Pools.Single(p => p.Owner == e);

    /// <summary>One app frame, then the frame's GPU simulation on the recording device.</summary>
    private static void Frame(Scene s, Action<ICommandList>? after = null)
    {
        s.App.Update(Dt);
        var cmd = s.Device.BeginFrame(64, 64)!;
        s.Gpu.Simulate(cmd);
        after?.Invoke(cmd);
        s.Device.EndFrame(cmd);
    }

    private static List<string?> PassNames(RecordingDevice device, long frame) =>
        [.. device.Commands.Where(c => c.Kind == RecordedKind.BeginComputePass && c.Frame == frame).Select(c => c.Text)];

    // ---------------------------------------------------------------- routing and fallback

    [Fact]
    public void Gpu_and_auto_emitters_take_gpu_slots_and_cpu_emitters_stay()
    {
        using var s = NewScene();
        var gpu = Spawn(s, Emitter(ParticleSimulation.Gpu));
        var auto = Spawn(s, Emitter(ParticleSimulation.Auto));
        var cpu = Spawn(s, Emitter(ParticleSimulation.Cpu));
        Frame(s);
        Assert.Equal(0, Pool(s, gpu).GpuSlot);
        Assert.Equal(1, Pool(s, auto).GpuSlot);
        Assert.Equal(-1, Pool(s, cpu).GpuSlot);
        Assert.Equal(ParticleSimulation.Cpu, new ParticleEmitter().Simulation); // the default stays the CPU
        Assert.Empty(s.Warnings);
        var stats = s.Particles.GpuStats;
        Assert.True(stats.Active);
        Assert.Equal((4096, 2), (stats.Capacity, stats.Emitters));
    }

    [Fact]
    public void On_gl_gpu_emitters_run_on_the_cpu_and_a_forced_one_warns_once()
    {
        using var s = NewScene(new GpuCaps(16384, 8, TimestampQueries: true, SamplerObjects: true, FramesInFlight: 1, DebugGroups: true));
        var auto = Spawn(s, Emitter(ParticleSimulation.Auto, rate: 20));
        Frame(s);
        Assert.Empty(s.Warnings); // Auto falls back quietly
        var forced = Spawn(s, Emitter(ParticleSimulation.Gpu, rate: 20));
        Spawn(s, Emitter(ParticleSimulation.Gpu, rate: 20));
        for (var i = 0; i < 4; i++) Frame(s);
        Assert.Equal(-1, Pool(s, auto).GpuSlot);
        Assert.Equal(-1, Pool(s, forced).GpuSlot);
        Assert.True(s.Particles.Count(forced) > 0); // simulated on the CPU
        Assert.Single(s.Warnings);
        Assert.Contains("no compute", s.Warnings[0], StringComparison.Ordinal);
        Assert.False(s.Particles.GpuStats.Active);
        Assert.DoesNotContain(s.Device.Commands, c => c.Kind == RecordedKind.BeginComputePass);
        Assert.Empty(s.Device.Validate());
    }

    [Fact]
    public void Two_d_and_mesh_emitters_stay_on_the_cpu()
    {
        using var s = NewScene();
        var flat = s.App.World.CreateEntity(new Transform2D(), Emitter(ParticleSimulation.Gpu));
        var mesh = Emitter(ParticleSimulation.Auto);
        mesh.Mesh = new Mesh(1);
        var meshes = Spawn(s, mesh);
        Frame(s);
        Assert.Equal(-1, Pool(s, flat).GpuSlot);
        Assert.Equal(-1, Pool(s, meshes).GpuSlot);
        Assert.Single(s.Warnings); // the forced 2D one
    }

    [Fact]
    public void Emitters_past_the_slot_limit_run_on_the_cpu()
    {
        using var s = NewScene();
        s.Particles.Gpu.MaxEmitters = 2;
        var e = new[] { Spawn(s, Emitter(ParticleSimulation.Auto)), Spawn(s, Emitter(ParticleSimulation.Auto)), Spawn(s, Emitter(ParticleSimulation.Auto)) };
        Frame(s);
        Assert.Equal([0, 1, -1], e.Select(x => Pool(s, x).GpuSlot));
        Assert.Empty(s.Warnings); // Auto: quietly
    }

    // ---------------------------------------------------------------- settings and tiers

    [Fact]
    public void Quality_tiers_set_the_gpu_budget_and_zero_sends_emitters_to_the_cpu()
    {
        Assert.Equal([0, 0, 1_000_000, 2_000_000], QualityTiers.Defaults.Select(t => t.GpuParticleCapacity));
        Assert.Equal(GpuParticleSettings.DefaultCapacity, new QualityTier("Custom").GpuParticleCapacity);
        var quality = new RenderQuality();
        Assert.Equal(int.MaxValue, quality.MaxGpuParticles);
        quality.Apply(QualityTiers.Defaults[0]);
        Assert.Equal(0, quality.MaxGpuParticles);
        quality.Reset();
        Assert.Equal(int.MaxValue, quality.MaxGpuParticles);

        using var s = NewScene(capacity: 3000);
        s.Gpu.Quality = new RenderQuality { MaxGpuParticles = 2000 };
        Assert.Equal(2000, s.Gpu.Capacity);
        var e = Spawn(s, Emitter(ParticleSimulation.Auto, rate: 10));
        Frame(s);
        Assert.Equal(0, Pool(s, e).GpuSlot);
        Assert.Equal(2000, Pool(s, e).Limit);
        s.Gpu.Quality.MaxGpuParticles = 0; // Low: no GPU particles
        Frame(s);
        Assert.Equal(-1, Pool(s, e).GpuSlot);
        Assert.Equal(0, s.Particles.GpuStats.Capacity);
    }

    [Fact]
    public void Settings_reject_out_of_range_values_and_document_their_defaults()
    {
        var settings = new GpuParticleSettings();
        Assert.Equal((1_000_000, 256, true, true), (settings.Capacity, settings.MaxEmitters, settings.SortAlpha, settings.WindowCamerasUsePostBuffer));
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.Capacity = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.Capacity = GpuParticleSettings.MaxCapacity + 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.MaxEmitters = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.MaxEmitters = 257);
        var emitter = new ParticleEmitter();
        Assert.Equal((0f, 0.5f, 0.3f, ParticleCollision.None, 0.5f, 0.5f),
            (emitter.Turbulence, emitter.TurbulenceFrequency, emitter.TurbulenceScroll, emitter.Collision, emitter.Bounciness, emitter.CollisionThickness));
    }

    // ---------------------------------------------------------------- spawns and the estimate

    [Fact]
    public void Spawns_become_batches_and_the_estimate_expires_after_the_longest_lifetime()
    {
        using var s = NewScene();
        var e = Spawn(s, Emitter(ParticleSimulation.Gpu, rate: 100));
        s.App.Update(Dt); // 5 spawns, not simulated yet
        Assert.Equal(5, s.Particles.Count(e));
        Assert.Equal((1, 5), (s.Gpu.PendingBatches, s.Gpu.PendingSpawns));
        s.Particles.Emit(e, 7, new Vector3(10, 0, 0));
        Assert.Equal((2, 12), (s.Gpu.PendingBatches, s.Gpu.PendingSpawns));
        var cmd = s.Device.BeginFrame(64, 64)!;
        Assert.True(s.Gpu.Simulate(cmd));
        s.Device.EndFrame(cmd);
        Assert.Equal((0, 0), (s.Gpu.PendingBatches, s.Gpu.PendingSpawns));
        Assert.Equal(12, s.Particles.GpuStats.Spawned);

        s.Particles.Stop(e);
        for (var i = 0; i < 19; i++) Frame(s);
        Assert.Equal(12, s.Particles.Count(e)); // 0.95 s: all could still be alive
        Frame(s);
        Frame(s);
        Assert.Equal(0, s.Particles.Count(e));
        Assert.Equal(0, s.Particles.TotalCount);
    }

    [Fact]
    public void A_gpu_emitter_respects_max_particles_and_the_pool_capacity()
    {
        using var s = NewScene(capacity: 50);
        var config = Emitter(ParticleSimulation.Gpu);
        config.MaxParticles = 30;
        var e = Spawn(s, config);
        Frame(s);
        s.Particles.Emit(e, 100);
        Assert.Equal(30, s.Particles.Count(e));
        var big = Emitter(ParticleSimulation.Gpu);
        big.MaxParticles = 1_000_000;
        var b = Spawn(s, big);
        Frame(s);
        s.Particles.Emit(b, 1000);
        Assert.Equal(50, s.Particles.Count(b)); // capped by the GPU capacity, not MaxParticlesPerEmitter
    }

    [Fact]
    public void Bursts_across_emitters_past_the_pool_keep_the_emit_dispatch_within_the_vulkan_limit()
    {
        using var s = NewScene(capacity: 4096);
        var emitters = Enumerable.Range(0, 4).Select(_ => Spawn(s, Emitter(ParticleSimulation.Gpu))).ToList();
        Frame(s);
        s.App.Update(Dt);
        // 4 × 2,000,000 queued spawns: unclamped, the emit pass would dispatch 125,000 groups of 64.
        foreach (var e in emitters) s.Gpu.AddSpawn(Pool(s, e).GpuSlot, 2_000_000, null, 0, 1u);
        s.Gpu.AddSpawn(Pool(s, emitters[0]).GpuSlot, int.MaxValue, new Vector3(1, 0, 0), 0, 2u); // and the total stays an int
        Assert.Equal(int.MaxValue, s.Gpu.PendingSpawns);
        var start = s.Device.Commands.Count;
        var cmd = s.Device.BeginFrame(64, 64)!;
        Assert.True(s.Gpu.Simulate(cmd));
        s.Device.EndFrame(cmd);
        var emit = s.Device.Commands.Skip(start).SkipWhile(c => !(c.Kind == RecordedKind.BeginComputePass && c.Text == "particles emit"))
            .First(c => c.Kind == RecordedKind.Dispatch);
        Assert.InRange(emit.Counts.Count, 1, GpuParticles.MaxDispatchGroups);
        Assert.Equal(4096 / GpuParticles.EmitGroup, emit.Counts.Count); // the spawns the pool can hold
        Assert.Equal(4096, s.Particles.GpuStats.Spawned);
        Assert.InRange((GpuParticleSettings.MaxCapacity + GpuParticles.EmitGroup - 1) / GpuParticles.EmitGroup, 1, GpuParticles.MaxDispatchGroups);
        Assert.Empty(s.Device.Validate());
    }

    [Fact]
    public void Spawns_from_a_frame_that_was_never_simulated_are_dropped()
    {
        using var s = NewScene();
        var e = Spawn(s, Emitter(ParticleSimulation.Gpu, rate: 100));
        s.App.Update(Dt);
        s.App.Update(Dt); // no 3D camera drew: the first frame's batch goes
        Assert.Equal((1, 5), (s.Gpu.PendingBatches, s.Gpu.PendingSpawns));
        s.Particles.Emit(e, 3); // queued during the next frame's update: kept
        s.App.Update(Dt);
        Assert.Equal(8, s.Gpu.PendingSpawns);
    }

    [Fact]
    public void Clear_drops_pending_spawns_and_kills_live_particles_and_destroying_the_entity_frees_the_slot()
    {
        using var s = NewScene();
        var e = Spawn(s, Emitter(ParticleSimulation.Gpu));
        Frame(s);
        s.Particles.Emit(e, 10);
        s.Particles.Clear(e);
        Assert.Equal(0, s.Gpu.PendingSpawns);
        Assert.Equal(0, s.Particles.Count(e));
        Frame(s);
        Assert.Equal(0, s.Particles.GpuStats.Spawned);

        e.Delete();
        Frame(s);
        Assert.Equal(0, s.Particles.GpuStats.Emitters);
        var next = Spawn(s, Emitter(ParticleSimulation.Gpu));
        Frame(s); // the slot was retired for one simulation, then reused
        Assert.Equal(0, Pool(s, next).GpuSlot);
    }

    [Fact]
    public void Prewarm_spawns_carry_their_age_and_count_at_once()
    {
        using var s = NewScene();
        var config = Emitter(ParticleSimulation.Gpu, rate: 30);
        config.Prewarm = true;
        config.Lifetime = new ParticleRange(2f);
        config.Duration = 1f;
        var e = Spawn(s, config);
        var cpu = Emitter(ParticleSimulation.Cpu, rate: 30);
        cpu.Prewarm = true;
        cpu.Lifetime = new ParticleRange(2f);
        var c = Spawn(s, cpu);
        s.App.Update(Dt);
        Assert.InRange(s.Particles.Count(e), s.Particles.Count(c) - 2, s.Particles.Count(c) + 3); // the estimate tracks the CPU's count
        Assert.True(s.Gpu.PendingBatches > 2); // one per prewarm age
    }

    // ---------------------------------------------------------------- the recorded passes

    [Fact]
    public void A_frame_records_emit_args_simulate_prefix_and_scatter_and_validates_clean()
    {
        using var s = NewScene();
        var e = Spawn(s, Emitter(ParticleSimulation.Gpu, rate: 100));
        Frame(s);
        Assert.Equal(["particles emit", "particles args", "particles simulate", "particles prefix", "particles scatter"], PassNames(s.Device, 0));
        var indirect = s.Device.Commands.Where(c => c.Kind == RecordedKind.DispatchIndirect).ToList();
        Assert.Equal(2, indirect.Count);
        Assert.Equal([0, IndirectArgs.DispatchBytes], indirect.Select(c => c.Slices[0].Offset));
        Assert.Equal(5, s.Particles.GpuStats.ComputePasses);
        Assert.Empty(s.Device.Validate());

        s.Particles.Stop(e);
        Frame(s); // nothing to spawn: no emit pass
        Assert.Equal(["particles args", "particles simulate", "particles prefix", "particles scatter"], PassNames(s.Device, 1));
        Assert.Empty(s.Device.Validate());
    }

    [Fact]
    public void Each_pass_declares_what_its_kernel_writes_and_the_args_buffers_are_indirect_only()
    {
        using var s = NewScene();
        Spawn(s, Emitter(ParticleSimulation.Gpu, rate: 100));
        Frame(s);
        var simulate = s.Device.Commands.Single(c => c.Kind == RecordedKind.BeginComputePass && c.Text == "particles simulate");
        Assert.Equal([GpuParticles.SlotParticles, GpuParticles.SlotDead, GpuParticles.SlotNext, GpuParticles.SlotCounters, GpuParticles.SlotRanges],
            simulate.Storage.Select(b => b.Slot));
        foreach (var c in s.Device.Commands.Where(c => c.Kind is RecordedKind.DispatchIndirect or RecordedKind.DrawIndexedIndirect))
            Assert.NotEqual(simulate.Storage[0].Buffer, c.Slices[0].Buffer);
        Assert.All(s.Device.Commands.Where(c => c.Kind == RecordedKind.BeginComputePass), c => Assert.InRange(c.Storage.Length, 1, StorageSlots.PerStage));
    }

    [Fact]
    public void Alpha_emitters_sort_per_camera_with_local_and_global_bitonic_passes()
    {
        using var s = NewScene();
        var config = Emitter(ParticleSimulation.Gpu);
        config.Lifetime = new ParticleRange(10f);
        config.MaxParticles = 5000;
        var e = Spawn(s, config);
        Frame(s);
        s.Particles.Emit(e, 3000); // sorted as 4096 pairs
        var passes = 0;
        Frame(s, cmd => passes = s.Gpu.Sort(cmd, Vector3.Zero, -Vector3.UnitZ));
        // keys, the first local pass, then for k = 1024, 2048, 4096: 1, 2 and 3 global steps, each followed by a local pass; unpack.
        Assert.Equal(1 + 1 + (1 + 1) + (2 + 1) + (3 + 1) + 1, passes);
        var names = PassNames(s.Device, 1);
        Assert.Equal("particles keys", names[5]);
        Assert.Equal("particles unpack", names[^1]);
        Assert.Empty(s.Device.Validate());

        config.Blend = ParticleBlend.Additive; // additive emitters need no order
        e.Set(config);
        Frame(s, cmd => passes = s.Gpu.Sort(cmd, Vector3.Zero, -Vector3.UnitZ));
        Frame(s, cmd => passes = s.Gpu.Sort(cmd, Vector3.Zero, -Vector3.UnitZ));
        Assert.Equal(0, passes);
        s.Particles.Gpu.SortAlpha = false;
    }

    [Fact]
    public void An_emitter_draws_with_one_indexed_indirect_draw_from_its_slot_and_validates_clean()
    {
        using var s = NewScene();
        var config = Emitter(ParticleSimulation.Gpu, rate: 100);
        config.Lighting = ParticleLighting.Lit | ParticleLighting.Fog;
        var first = Spawn(s, config);
        var second = Spawn(s, Emitter(ParticleSimulation.Gpu, rate: 100));
        var device = s.Device;
        var color = device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "color"));
        var depth = device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "depth"));
        var draws = new MeshDraw();
        var view = Matrix4x4.CreateLookAt(new Vector3(0, 2, 10), Vector3.Zero, Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(1f, 1f, 0.1f, 100f);
        var target = new RectI(0, 0, 64, 64);
        Frame(s, cmd =>
        {
            Assert.True(draws.BeginCamera(device, color, depth, target, ViewState.Create(view, projection, offscreen: true, device.Conventions, target, null),
                fullTarget: true, Color.Black));
            var lighting = new GpuParticles.DrawLighting { Lit = true, Fogged = true, Ambient = new Vector3(0.2f), FogEnd = 50 };
            Assert.True(s.Gpu.Draw(draws, Pool(s, second), device.White, Vector3.UnitX, Vector3.UnitY, new Vector3(0, 2, 10), lighting, null, [], []));
            s.Gpu.CaptureDepth(device, draws);
            draws.EndCamera();
        });
        var draw = device.Commands.Single(c => c.Kind == RecordedKind.DrawIndexedIndirect);
        Assert.Equal((IndirectArgs.DrawIndexedBytes, IndirectArgs.DrawIndexedBytes), (draw.Slices[0].Offset, draw.Slices[0].Size)); // slot 1
        // The particle buffers, then the light clusters (M22 S5: a placeholder here, the camera has none).
        Assert.Equal(4, device.Commands.Last(c => c.Kind == RecordedKind.BindStorage && c.Storage[0].Slot == GpuParticles.SlotParticles).Storage.Length);
        Assert.Equal(3, device.Commands.Last(c => c.Kind == RecordedKind.BindStorage).Storage.Length);
        Assert.Empty(device.Validate());

        // Next frame, a colliding emitter reads that depth in the simulate pass.
        config.Collision = ParticleCollision.Bounce;
        first.Set(config);
        Frame(s);
        Assert.True(s.Gpu.WantsDepth);
        var frame = device.Frame - 1;
        var simulate = device.Commands.ToList().FindIndex(c => c.Frame == frame && c.Kind == RecordedKind.BeginComputePass && c.Text == "particles simulate");
        var bound = device.Commands.Skip(simulate).First(c => c.Kind == RecordedKind.BindTextures);
        Assert.Equal(depth, bound.Textures[0].Texture);
        Assert.Empty(device.Validate());
    }

    [Fact]
    public void Every_kernel_reflects_at_most_eight_storage_buffers_and_the_draw_reads_seven_in_the_vertex_stage()
    {
        foreach (var file in GpuParticles.KernelFiles)
        {
            var reflection = GlslDeclarations.ReflectCompute(GpuParticles.PrepareKernel(file, GpuConventions.Sdl3));
            Assert.InRange(reflection.Storage.Count, 1, StorageSlots.PerStage);
            Assert.True(reflection.WorkgroupSize.X is 64 or 256, file);
        }
        var (vertex, fragment) = GpuParticles.PrepareDraw(GpuConventions.Sdl3);
        var draw = GlslDeclarations.Reflect(vertex, fragment);
        // Its own four, M22 S5's light clusters (13..15) for lit emitters in a clustered view, and M22 S8's volumetric fog
        // header (12): all 8 of SDL3's storage buffers per stage; plus the fog's volume, storage texture 12.
        Assert.Equal([0, 5, 6, 10, 12, 13, 14, 15], draw.Storage.Where(x => !x.Texture).Select(x => x.Slot).Order());
        Assert.Equal([FroxelFog.SlotVolume], draw.Storage.Where(x => x.Texture).Select(x => x.Slot));
        var (noFogVertex, noFogFragment) = GpuParticles.PrepareDraw(GpuConventions.Sdl3, fogVolume: false); // a GPU without 3D storage writes
        Assert.Equal(7, GlslDeclarations.Reflect(noFogVertex, noFogFragment).Storage.Count);
        Assert.All(draw.Storage, x => Assert.False(x.Writable));
    }
}

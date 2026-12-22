using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend.Vulkan;
using Yeti.Graphics;
using Yeti.Scatter;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23b B5a: the volumetric fog's, GPU foliage's and GPU particles' v2 twins on the native device, through the frame
/// recorder as the renderer records them, give the v1 kernels' results bit for bit. On a real GPU, with the validation
/// layers (and synchronization validation) when installed; skipped where no GPU meets the native baseline. In the SDL3
/// device collection (serial: the tests switch the v2 moves off through their environment variables).
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class VulkanFeatureV2DeviceTests
{
    private const int Size = 64;

    private static VulkanGpuDevice Make()
    {
        VulkanDevice native;
        try
        {
            native = VulkanDevice.Create(new VulkanDeviceOptions { Debug = true, SyncValidation = true, AppName = "Yeti tests" });
        }
        catch (VulkanUnsupportedException e)
        {
            Assert.Skip("No native Vulkan device here: " + e.Message);
            throw; // unreachable: Skip throws
        }
        return new VulkanGpuDevice(native, null, new DeviceOptions(Debug: true, ShaderCacheDirectory: ""));
    }

    /// <summary>Runs <paramref name="body"/> with <paramref name="variable"/> set to 1 (the v1 path) or unset.</summary>
    private static T With<T>(string variable, bool v1, Func<T> body)
    {
        var old = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, v1 ? "1" : null);
        try
        {
            return body();
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, old);
        }
    }

    /// <summary>Records one frame through a frame recorder (as the renderer does) and submits it.</summary>
    private static void Frame(VulkanGpuDevice device, Action<ICommandList> record)
    {
        var recorder = new FrameRecorder(device);
        GpuInterop.Recorder = recorder;
        try
        {
            var cmd = device.BeginFrame(Size, Size)!;
            recorder.Begin(cmd);
            record(recorder);
            recorder.Execute();
            Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));
            device.EndFrame(cmd);
            device.Native.WaitIdle();
        }
        finally
        {
            GpuInterop.Recorder = null;
        }
    }

    private static void NoValidationErrors(VulkanGpuDevice device)
    {
        device.Native.WaitIdle();
        Assert.True(device.Native.Instance.ValidationErrors == 0, $"{device.Native.Instance.ValidationErrors} Vulkan validation errors (see the log)");
    }

    // Copies a 3D storage volume into a buffer (x fastest, then y, then z).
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
    public void The_fog_kernels_v2_twins_integrate_the_same_volume_and_header_as_the_v1_kernels()
    {
        using var device = Make();
        const int gx = 8, gy = 4, gz = 8;
        var settings = new VolumetricFog
        {
            Mode = VolumetricFogMode.On, Resolution = VolumetricFogResolution.Full, TilesX = gx, TilesY = gy, Slices = gz, Distance = 40f,
            Density = 0.08f, HeightFalloff = 0.05f, NoiseStrength = 0.4f, Albedo = Color.White, AmbientIntensity = 1f, DirectIntensity = 1f,
            TemporalBlend = 0.6f,
        };
        var copy = device.CreateComputeShader(new ComputeShaderDesc(ShaderPreprocessor.PrepareCompute(CopyKernel, "", _ => null, device.Conventions), "fog copy"));
        Assert.True(copy.Ok, copy.Log);
        var copyPipeline = device.GetComputePipeline(new ComputePipelineDesc(copy.Shader));

        (byte[] Volume, byte[] Header, int Dispatches) Run(bool v1) => With(FroxelFog.NoV2Variable, v1, () =>
        {
            var fog = new FroxelFog { DeviceSource = () => device, Warning = m => Assert.Fail(m), Clock = () => 1.25 };
            var clusters = new ClusteredLights { DeviceSource = () => device };
            var texels = device.CreateBuffer(new BufferDesc(gx * gy * gz * 16, BufferUsage.Storage, Name: "fog texels"));
            try
            {
                var placeholders = clusters.Bindings(active: false);
                Vector3[] dirs = [Vector3.Normalize(new Vector3(0.3f, -1f, 0.2f))];
                Vector3[] colors = [new Vector3(1f, 0.9f, 0.7f)];
                // Two frames, the second blending with the first's history (the sampled 3D history of the scatter pass).
                for (var frame = 0; frame < 2; frame++)
                {
                    var eye = new Vector3(0.1f * frame, 2, 0);
                    var camera = new CameraView
                    {
                        Position = eye, Forward = -Vector3.UnitZ, Up = Vector3.UnitY, Near = 0.1f, Far = 100f, Is3D = true,
                        View = Matrix4x4.CreateLookAt(eye, eye - Vector3.UnitZ, Vector3.UnitY),
                        Projection = CameraView.GlPerspective(MathF.PI / 3f, 2f, 0.1f, 100f),
                    };
                    var last = frame == 1;
                    Frame(device, cmd =>
                    {
                        Assert.True(fog.Upload(cmd, settings, [], camera.Position));
                        var inputs = new FogLightInputs
                        {
                            DirDirection = dirs, DirColor = colors, ShadowLight = -1, AmbientUp = new Vector3(0.5f), AmbientDown = new Vector3(0.3f),
                            FullResolution = true, CameraKey = 1, Temporal = true, CutDistance = 10f, CutAngle = 1f,
                            ClusterLights = placeholders.Lights, ClusterCells = placeholders.Cells, ClusterIndices = placeholders.Indices,
                        };
                        Assert.True(fog.Build(cmd, camera, inputs));
                        if (!last) return;
                        var (_, _, integrated, _, _) = fog.Resources;
                        cmd.BeginComputePass([StorageBinding.Of(0, texels)], "fog copy");
                        cmd.BindComputePipeline(copyPipeline);
                        cmd.BindStorage([StorageBinding.Of(0, integrated)]);
                        var block = new byte[Math.Max(16, copy.Reflection!.BlockSize)];
                        var w = new UniformWriter(copy.Shader, copy.Reflection, block);
                        w.Set(copy.Reflection.Find("size"), gx, gy, gz, 0);
                        cmd.PushUniforms(w.Done());
                        cmd.Dispatch(2, 1, 2);
                        cmd.EndComputePass();
                    });
                    if (last) Assert.True(fog.LastUsedHistory);
                }
                var header = fog.Resources.Header;
                return (device.ReadBufferForTests(texels, 0, gx * gy * gz * 16), device.ReadBufferForTests(header, 0, FroxelFog.HeaderBytes),
                    fog.V2Dispatches);
            }
            finally
            {
                device.Destroy(texels);
                fog.Unload();
                clusters.Unload();
            }
        });

        var (volume1, header1, d1) = Run(v1: true);
        var (volume2, header2, d2) = Run(v1: false);
        Assert.Equal(0, d1);
        Assert.Equal(6, d2); // three kernels, two frames
        var values = MemoryMarshal.Cast<byte, Vector4>(volume1);
        Assert.Contains(values.ToArray(), v => v.W < 0.999f && v.X > 0f); // fog was integrated
        Assert.Equal(volume1, volume2);
        Assert.Equal(header1, header2);
        device.Destroy(copy.Shader);
        NoValidationErrors(device);
    }
    [Fact]
    public void The_foliage_kernels_v2_twins_place_the_same_instances_and_args_carry_each_slots_first_instance()
    {
        using var device = Make();
        var data = new TerrainData(33, 33, new Vector2(32), 40f, chunkSize: 16);
        for (var z = 0; z < 33; z++)
            for (var x = 0; x < 33; x++) data.SetHeight(x, z, 5f + MathF.Sin(x * 0.3f) * 0.8f + MathF.Cos(z * 0.25f) * 0.6f);
        data.MarkHeightsChanged();
        var origin = new Vector3(-10, 1, 4);
        var eye = origin + new Vector3(14, 6, 15);
        var quad = new MeshGpu { VertexCount = 4, IndexCount = 6, IndexFormat = IndexFormat.UInt16 };

        (List<float[]>[] Slots, uint[] Args, GpuFoliage.SlotInfo[] Info, bool FirstInArgs, int Dispatches) Run(bool v1) => With(GpuFoliage.NoV2Variable, v1, () =>
        {
            var gpu = new GpuFoliage(new FoliageSettings()) { DeviceSource = () => device, Warning = m => Assert.Fail(m) };
            try
            {
                var state = new FoliageLayerState { OnGpu = true, Terrain = data, Ring = 14f, Density = 3f, ProtoCount = 2 };
                var rules = state.Rules;
                rules.Terrain = data;
                rules.Origin = origin;
                rules.TileSize = 8f;
                rules.Seed = 1234;
                rules.Set(new ScatterBrushSettings { Density = 3f, SlopeMax = 35f, ScaleMin = 0.7f, ScaleMax = 1.3f, AlignToNormal = 0.4f }, 1f);
                Assert.True(rules.SetWeights([new FoliagePrototype { Weight = 3f }, new FoliagePrototype { Weight = 1f }]));
                for (var i = 0; i < 2; i++)
                {
                    var p = state.Protos[i];
                    p.Valid = true;
                    p.Bounds = new ScatterBounds
                    {
                        Valid = true, Center = new Vector3(0, 0.4f, 0), Radius = 0.5f, DrawDistance = float.PositiveInfinity,
                        DrawDistanceSquared = float.PositiveInfinity, FadeStart = float.PositiveInfinity,
                    };
                    p.MeshLevels = 1;
                    p.SlotCount = 2; // + an impostor slot drawn with the quad, so each slot has a draw
                    p.Share = i == 0 ? 0.75f : 0.25f;
                }
                var view = Matrix4x4.CreateLookAt(eye + new Vector3(0, 60, 0), eye, -Vector3.UnitZ) * Matrix4x4.CreateOrthographic(80, 80, 1f, 200f);
                Frame(device, cmd =>
                {
                    Assert.True(gpu.Prepare(cmd, [state], quad, null, null));
                    gpu.Cull(cmd, new GpuFoliage.View { Camera = 3, Eye = eye, ViewProjection = view, ProjScale = 1f, LodEnabled = true, ForceLevel = -1, LodBias = 1f });
                });
                var counters = MemoryMarshal.Cast<byte, uint>(device.ReadBufferForTests(gpu.Buffers.Counters, 0, gpu.Slots.Length * 4)).ToArray();
                var slots = new List<float[]>[gpu.Slots.Length];
                for (var s = 0; s < slots.Length; s++)
                {
                    var info = gpu.Slots[s];
                    var n = (int)Math.Min(counters[s], (uint)info.Capacity);
                    slots[s] = [];
                    if (n == 0) continue;
                    var floats = MemoryMarshal.Cast<byte, float>(device.ReadBufferForTests(gpu.Buffers.Instances, info.Base * GpuFoliage.InstanceStride, n * GpuFoliage.InstanceStride));
                    for (var i = 0; i < n; i++) slots[s].Add(floats.Slice(i * 18, 18).ToArray());
                    slots[s].Sort((a, b) => a[12] != b[12] ? a[12].CompareTo(b[12]) : a[14].CompareTo(b[14])); // the GPU appends in any order
                }
                var args = MemoryMarshal.Cast<byte, uint>(device.ReadBufferForTests(gpu.Buffers.Args, 0, gpu.DrawCount * IndirectArgs.DrawIndexedBytes)).ToArray();
                return (slots, args, gpu.Slots.ToArray(), gpu.FirstInstanceInArgs, gpu.V2Dispatches);
            }
            finally
            {
                gpu.Unload();
            }
        });

        var a = Run(v1: true);
        var b = Run(v1: false);
        Assert.False(a.FirstInArgs);
        Assert.Equal(0, a.Dispatches);
        Assert.True(b.FirstInArgs);
        Assert.Equal(3, b.Dispatches); // reset, place (one layer), args
        Assert.True(a.Slots.Sum(s => s.Count) > 100, "instances placed");
        Assert.Equal(a.Slots.Length, b.Slots.Length);
        for (var s = 0; s < a.Slots.Length; s++)
        {
            Assert.Equal(a.Slots[s].Count, b.Slots[s].Count);
            for (var i = 0; i < a.Slots[s].Count; i++) Assert.Equal(a.Slots[s][i], b.Slots[s][i]);
        }
        // Indexed arguments: index count, instance count, first index, vertex offset, first instance (v1: 0; v2: the slot's base).
        for (var d = 0; d < a.Args.Length / 5; d++)
        {
            Assert.Equal(a.Args.AsSpan(d * 5, 4).ToArray(), b.Args.AsSpan(d * 5, 4).ToArray());
            Assert.Equal(0u, a.Args[d * 5 + 4]);
        }
        foreach (var info in b.Info)
            for (var d = info.FirstDraw; d < info.FirstDraw + info.DrawCount; d++) Assert.Equal((uint)info.Base, b.Args[d * 5 + 4]);
        NoValidationErrors(device);
    }
    [Fact]
    public void The_gpu_particles_v2_twins_simulate_sort_and_draw_as_the_v1_kernels_and_program()
    {
        using var device = Make();
        (int[] Counters, List<byte[]> Alive, float[] Depths, byte[] Pixels, int Dispatches) Run(bool v1) => With(GpuParticles.NoV2Variable, v1, () =>
        {
            var app = new App(new AppConfig { FixedHz = 60 });
            var particles = app.Resources.Insert(new Particles());
            particles.Gpu.Capacity = 4096;
            var gpu = new GpuParticles(particles.Gpu) { DeviceSource = () => device, Warning = m => Assert.Fail(m) };
            particles.GpuSim = gpu;
            app.AddSystem(Phase.PostUpdate, new ParticleSystem(particles), SystemOrder.Late);
            app.Startup();
            var color = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "color"));
            var depth = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "depth"));
            try
            {
                var config = new ParticleEmitter
                {
                    Simulation = ParticleSimulation.Gpu, PlayOnStart = false, Loop = false, Rate = 0, MaxParticles = 3000, Shape = ParticleShape.Box,
                    BoxSize = new Vector3(8, 8, 8), Direction = new Vector3(0, 1, 0), Speed = new ParticleRange(0.5f, 1.5f), Lifetime = new ParticleRange(5f),
                    Gravity = new Vector3(0, -1f, 0), Drag = 0.2f, Size = new ParticleRange(0.3f, 0.6f), Look = ParticleLook.Square, Blend = ParticleBlend.Alpha,
                    Tint = new Color(255, 160, 64, 200),
                };
                var e = app.World.CreateEntity(new Transform3D(), config);
                var eye = new Vector3(0, 0, 20);
                var draws = new MeshDraw();
                var view = Matrix4x4.CreateLookAt(eye, Vector3.Zero, Vector3.UnitY);
                var projection = Matrix4x4.CreatePerspectiveFieldOfView(0.6f, 1f, 0.1f, 100f);
                var target = new RectI(0, 0, Size, Size);
                ImageData? image = null;
                for (var frame = 0; frame < 4; frame++)
                {
                    if (frame == 1) particles.Emit(e, 1200);
                    app.Update(0.05f);
                    var last = frame == 3;
                    Frame(device, cmd =>
                    {
                        gpu.Simulate(cmd);
                        if (!last) return;
                        Assert.True(gpu.Sort(cmd, eye, -Vector3.UnitZ) > 3);
                        Assert.True(draws.BeginCamera(device, color, depth, target, ViewState.Create(view, projection, offscreen: true, device.Conventions, target, null),
                            fullTarget: true, Color.Black));
                        Assert.True(gpu.Draw(draws, particles.Pools.Single(p => p.Owner == e), device.White, Vector3.UnitX, Vector3.UnitY, eye, default, null, [], []));
                        draws.EndCamera();
                        cmd.Readback(color, data => image = data);
                    });
                }
                device.EndFrame(device.BeginFrame(Size, Size)!); // the readback arrives
                Assert.NotNull(image);
                var counters = MemoryMarshal.Cast<byte, int>(device.ReadBufferForTests(gpu.Buffers.Counters, 0, 16)).ToArray();
                var alive = counters[1];
                var data = device.ReadBufferForTests(gpu.Buffers.Particles, 0, 4096 * GpuParticles.ParticleStride);
                var list = MemoryMarshal.Cast<byte, uint>(device.ReadBufferForTests(gpu.Buffers.DrawList, 0, alive * 4)).ToArray();
                var aliveData = new List<byte[]>();
                var depths = new float[alive];
                for (var i = 0; i < alive; i++)
                {
                    var o = (int)list[i] * GpuParticles.ParticleStride;
                    var particle = data.AsSpan(o, GpuParticles.ParticleStride).ToArray();
                    particle.AsSpan(44, 4).Clear(); // meta: the dead-list index order isn't fixed (atomics), the rest is
                    aliveData.Add(particle);
                    depths[i] = MemoryMarshal.Read<float>(particle.AsSpan(8)); // z, in sorted draw order
                }
                aliveData.Sort((a, b) => a.AsSpan().SequenceCompareTo(b));
                return (counters, aliveData, depths, image!.Pixels.ToArray(), gpu.V2Dispatches);
            }
            finally
            {
                gpu.Unload();
                device.Destroy(color);
                device.Destroy(depth);
            }
        });

        var a = Run(v1: true);
        var b = Run(v1: false);
        Assert.Equal(0, a.Dispatches);
        Assert.True(b.Dispatches > 10, $"{b.Dispatches} v2 dispatches");
        Assert.Equal(1200, a.Counters[1]);
        Assert.Equal(a.Counters, b.Counters);
        Assert.Equal(a.Alive.Count, b.Alive.Count);
        for (var i = 0; i < a.Alive.Count; i++) Assert.Equal(a.Alive[i], b.Alive[i]);
        // Back to front on both: the sort keys are quantized, and particles with equal keys keep the alive list's order, which
        // the emit kernel's atomics leave unordered (on v1 too), so near-equal depths may swap.
        Assert.Equal(a.Depths.Order(), b.Depths.Order());
        for (var i = 1; i < b.Depths.Length; i++) Assert.True(b.Depths[i] >= b.Depths[i - 1] - 1e-3f, $"{b.Depths[i]} after {b.Depths[i - 1]}");
        Assert.Contains(a.Pixels.Chunk(4), p => p[0] > 50); // particles were drawn
        // The same pixels, but where two overlapping particles with near-equal depths swapped (see above).
        var differ = 0;
        for (var i = 0; i < a.Pixels.Length; i++) differ += a.Pixels[i] != b.Pixels[i] ? 1 : 0;
        Assert.True(differ <= a.Pixels.Length / 100, $"{differ} of {a.Pixels.Length} channels differ");
        NoValidationErrors(device);
    }
}

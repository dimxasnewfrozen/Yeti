using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend.Vulkan;
using Yeti.Graphics;
using Yeti.Scatter;
using Yeti.Terrains;
using Yeti.Tools.Sdl3ShaderSeed;
using Yeti.Transforms;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23b B5a: the volumetric fog's, GPU foliage's and GPU particles' v2 twins on the native device, through the frame
/// recorder as the renderer records them, give the v1 kernels' results; B5b: the light clusters' build, and the impostors'
/// draw. Since B5c part 2 (no v1 path on the native device) the v1 reference runs on SDL3's device on the same GPU
/// (<see cref="NativeReference"/>). On a real GPU, with the validation layers (and synchronization validation) when
/// installed; skipped where no GPU meets the native baseline. In the SDL3 device collection (serial).
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class VulkanFeatureV2DeviceTests
{
    private const int Size = 64;

    /// <summary>Records one frame through a frame recorder (as the renderer does) and submits it.</summary>
    private static void Frame(IGpuDevice device, Action<ICommandList> record) => NativeReference.Frame(device, record, Size, Size);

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

    // The same copy on the native device (v2 kernels only): the volume through the heap's 3D storage images, as the fog's
    // own kernels read it. Words 0, 1: the volume's and the buffer's heap indices; 2..4: the size.
    private const string CopyKernel2 = """
        layout(local_size_x = 4, local_size_y = 4, local_size_z = 4) in;
        layout(set = 0, binding = 2, rgba16f) uniform readonly image3D copyVolumes[];
        void main()
        {
            ivec3 id = ivec3(gl_GlobalInvocationID);
            ivec3 size = ivec3(yetiPushU32(2), yetiPushU32(3), yetiPushU32(4));
            if (any(greaterThanEqual(id, size))) return;
            vec4 v = imageLoad(copyVolumes[yetiPushU32(0)], id);
            uint o = uint((id.z * size.y + id.y) * size.x + id.x) * 4u;
            uint b = yetiPushU32(1);
            yetiStore(b, o, floatBitsToUint(v.x));
            yetiStore(b, o + 1u, floatBitsToUint(v.y));
            yetiStore(b, o + 2u, floatBitsToUint(v.z));
            yetiStore(b, o + 3u, floatBitsToUint(v.w));
        }
        """;

    /// <summary>A gx×gy×gz rgba16f storage volume's texels as floats (x fastest): a v1 kernel on SDL3, a v2 kernel in a graph natively.</summary>
    private static byte[] ReadVolume(IGpuDevice device, GpuTexture volume, int gx, int gy, int gz)
    {
        var bytes = gx * gy * gz * 16;
        var texels = device.CreateBuffer(new BufferDesc(bytes, BufferUsage.Storage, Name: "fog texels"));
        try
        {
            if (device is VulkanGpuDevice native)
            {
                var copy = native.CreateComputeShader2(new ComputeShaderDesc2(CopyKernel2, "fog copy (v2)", "#define YETI_HEAP_BUFFERS 1\n"));
                Assert.True(copy.Ok, copy.Log);
                var pipeline = native.GetComputePipeline2(new ComputePipelineDesc(copy.Shader));
                var graph = new RenderGraph();
                var source = graph.Import(volume, native.Describe(volume), "volume");
                var target = graph.Import(texels, new BufferDesc(bytes, BufferUsage.Storage), "texels");
                graph.AddComputePass("fog copy", (ctx, _) =>
                {
                    var e = ctx.Encoder;
                    e.UseHeap([HeapUse.Sampled(volume), HeapUse.ReadWrite(texels)]);
                    Span<uint> words = [native.HeapIndexOf(volume).Value, native.HeapIndexOf(texels).Value, (uint)gx, (uint)gy, (uint)gz];
                    e.PushConstants(MemoryMarshal.AsBytes(words));
                    e.BindComputePipeline(pipeline);
                    e.Dispatch((gx + 3) / 4, (gy + 3) / 4, (gz + 3) / 4);
                }).Read(source, GraphUsage.StorageRead).Write(target, 0);
                Assert.True(graph.Compile(native.Caps2), string.Join("; ", graph.Errors));
                var cmd = native.BeginFrame(Size, Size)!;
                graph.Execute(native);
                native.EndFrame(cmd);
                Assert.Empty(graph.Errors);
                native.Destroy(copy.Shader);
            }
            else
            {
                var copy = device.CreateComputeShader(new ComputeShaderDesc(ShaderPreprocessor.PrepareCompute(CopyKernel, "", _ => null, device.Conventions), "fog copy"));
                Assert.True(copy.Ok, copy.Log);
                var cmd = device.BeginFrame(Size, Size)!;
                cmd.BeginComputePass([StorageBinding.Of(0, texels)], "fog copy");
                cmd.BindComputePipeline(device.GetComputePipeline(new ComputePipelineDesc(copy.Shader)));
                cmd.BindStorage([StorageBinding.Of(0, volume)]);
                var block = new byte[Math.Max(16, copy.Reflection!.BlockSize)];
                var w = new UniformWriter(copy.Shader, copy.Reflection, block);
                w.Set(copy.Reflection.Find("size"), gx, gy, gz, 0);
                cmd.PushUniforms(w.Done());
                cmd.Dispatch((gx + 3) / 4, (gy + 3) / 4, (gz + 3) / 4);
                cmd.EndComputePass();
                device.EndFrame(cmd);
                device.Destroy(copy.Shader);
            }
            return device.ReadBufferForTests(texels, 0, bytes);
        }
        finally
        {
            device.Destroy(texels);
        }
    }

    /// <summary>Asserts two buffers of halves or floats read back from both devices match bit for bit, or within <paramref name="steps"/> ULPs on at most <paramref name="share"/> of the values.</summary>
    private static void AssertFloats(byte[] expected, byte[] actual, int steps, double share, string what)
    {
        Assert.Equal(expected.Length, actual.Length);
        var a = MemoryMarshal.Cast<byte, int>(expected);
        var b = MemoryMarshal.Cast<byte, int>(actual);
        var (differ, worst) = (0, 0L);
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i] == b[i]) continue;
            differ++;
            worst = Math.Max(worst, Math.Abs((long)a[i] - b[i]));
        }
        Assert.True(worst <= steps && differ <= a.Length * share, $"{what}: {differ} of {a.Length} values differ, by up to {worst} ULPs (at most {steps} on {share:P1})");
    }

    [Fact]
    public void The_fog_kernels_v2_twins_integrate_the_same_volume_and_header_as_the_v1_kernels()
    {
        const int gx = 8, gy = 4, gz = 8;
        var settings = new VolumetricFog
        {
            Mode = VolumetricFogMode.On, Resolution = VolumetricFogResolution.Full, TilesX = gx, TilesY = gy, Slices = gz, Distance = 40f,
            Density = 0.08f, HeightFalloff = 0.05f, NoiseStrength = 0.4f, Albedo = Color.White, AmbientIntensity = 1f, DirectIntensity = 1f,
            TemporalBlend = 0.6f,
        };
        (byte[] Volume, byte[] Header, int Dispatches) Run(IGpuDevice device)
        {
            var fog = new FroxelFog { DeviceSource = () => device, Warning = m => Assert.Fail(m), Clock = () => 1.25 };
            var clusters = new ClusteredLights { DeviceSource = () => device };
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
                    });
                    if (last) Assert.True(fog.LastUsedHistory);
                }
                var (_, _, integrated, header, _) = fog.Resources;
                return (ReadVolume(device, integrated, gx, gy, gz), device.ReadBufferForTests(header, 0, FroxelFog.HeaderBytes), fog.V2Dispatches);
            }
            finally
            {
                fog.Unload();
                clusters.Unload();
            }
        }

        var (volume1, header1, d1) = NativeReference.OnSdl3(Run);
        using var device = NativeReference.Native(syncValidation: true);
        var (volume2, header2, d2) = Run(device);
        Assert.Equal(0, d1);
        Assert.Equal(6, d2); // three kernels, two frames
        var values = MemoryMarshal.Cast<byte, Vector4>(volume1);
        Assert.Contains(values.ToArray(), v => v.W < 0.999f && v.X > 0f); // fog was integrated
        AssertFloats(volume1, volume2, VolumeUlps, VolumeShare, "the integrated volume");
        AssertFloats(header1, header2, HeaderUlps, 1, "the view header");
        NativeReference.Clean(device);
    }
    [Fact]
    public void The_foliage_kernels_v2_twins_place_the_same_instances_and_args_carry_each_slots_first_instance()
    {
        var data = new TerrainData(33, 33, new Vector2(32), 40f, chunkSize: 16);
        for (var z = 0; z < 33; z++)
            for (var x = 0; x < 33; x++) data.SetHeight(x, z, 5f + MathF.Sin(x * 0.3f) * 0.8f + MathF.Cos(z * 0.25f) * 0.6f);
        data.MarkHeightsChanged();
        var origin = new Vector3(-10, 1, 4);
        var eye = origin + new Vector3(14, 6, 15);
        var quad = new MeshGpu { VertexCount = 4, IndexCount = 6, IndexFormat = IndexFormat.UInt16 };

        (List<float[]>[] Slots, uint[] Args, GpuFoliage.SlotInfo[] Info, bool FirstInArgs, int Dispatches) Run(IGpuDevice device)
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
        }

        var a = NativeReference.OnSdl3(Run);
        using var device = NativeReference.Native(syncValidation: true);
        var b = Run(device);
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
        NativeReference.Clean(device);
    }
    [Fact]
    public void The_gpu_particles_v2_twins_simulate_sort_and_draw_as_the_v1_kernels_and_program()
    {
        (int[] Counters, List<byte[]> Alive, float[] Depths, byte[] Pixels, int Dispatches) Run(IGpuDevice device)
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
        }

        var a = NativeReference.OnSdl3(Run);
        using var device = NativeReference.Native(syncValidation: true);
        var b = Run(device);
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
        NativeReference.Clean(device);
    }

    /// <summary>M23b B5b: the light clusters' build through its v2 twin writes the v1 kernel's cells, indices and view header bit for bit.</summary>
    [Fact]
    public void The_cluster_builds_v2_twin_writes_the_same_cells_indices_and_header_as_the_v1_kernel()
    {
        var settings = new ClusteredLighting { Mode = ClusteredLightingMode.On, TilesX = 8, TilesY = 4, Slices = 6, MaxLights = 64, MaxLightsPerCluster = 16 };
        var points = new LightData[24];
        var spots = new LightData[8];
        for (var i = 0; i < points.Length; i++)
            points[i] = new LightData { Position = new Vector3(i % 6 * 3f - 8f, 1f, -2f - i / 6 * 4f), Color = new Vector3(1f, 0.8f, 0.6f), Range = 3f + i % 3, Intensity = 1f };
        for (var i = 0; i < spots.Length; i++)
            spots[i] = new LightData
            {
                Position = new Vector3(i * 2f - 7f, 4f, -6f), Direction = Vector3.Normalize(new Vector3(0.1f * i, -1f, -0.3f)), Color = Vector3.One, Range = 9f,
                Intensity = 2f, Cone = new Vector2(0.95f, 0.85f), Spot = true, CastShadows = i < 2,
            };
        var eye = new Vector3(0, 2, 6);
        var camera = new CameraView
        {
            Position = eye, Forward = -Vector3.UnitZ, Up = Vector3.UnitY, Near = 0.1f, Far = 60f, Is3D = true,
            View = Matrix4x4.CreateLookAt(eye, eye - Vector3.UnitZ, Vector3.UnitY), Projection = CameraView.GlPerspective(MathF.PI / 3f, 2f, 0.1f, 60f),
        };

        (byte[] Cells, byte[] Indices, int Dispatches) Run(IGpuDevice device)
        {
            var clusters = new ClusteredLights { DeviceSource = () => device, Warning = m => Assert.Fail(m) };
            try
            {
                var view = ClusteredLights.ViewOf(settings, camera);
                Frame(device, cmd =>
                {
                    Assert.True(clusters.Upload(cmd, settings, points, spots, eye));
                    Assert.True(clusters.Build(cmd, view, [clusters.SpotSlot(0), clusters.SpotSlot(1)], [clusters.PointSlot(3)], heatScale: 0.25f));
                });
                var (_, cells, indices) = clusters.Buffers;
                return (device.ReadBufferForTests(cells, 0, ClusteredLights.HeaderBytes + view.Count * 8),
                    device.ReadBufferForTests(indices, 0, view.Count * 16 * sizeof(uint)), clusters.V2Dispatches);
            }
            finally
            {
                clusters.Unload();
            }
        }

        var a = NativeReference.OnSdl3(Run);
        using var device = NativeReference.Native(syncValidation: true);
        var b = Run(device);
        Assert.Equal(0, a.Dispatches);
        Assert.Equal(1, b.Dispatches);
        var counts = MemoryMarshal.Cast<byte, uint>(a.Cells.AsSpan(ClusteredLights.HeaderBytes)).ToArray();
        Assert.Contains(counts.Where((_, i) => i % 2 == 1), n => n > 2); // clusters list several lights
        Assert.Equal(a.Cells, b.Cells);
        // Each cluster's own list (beyond its count the slots hold whatever an earlier build left).
        var indicesA = MemoryMarshal.Cast<byte, uint>(a.Indices);
        var indicesB = MemoryMarshal.Cast<byte, uint>(b.Indices);
        for (var c = 0; c < counts.Length / 2; c++)
        {
            var (first, n) = ((int)counts[c * 2], (int)Math.Min(counts[c * 2 + 1], 16u));
            Assert.True(indicesA.Slice(first, n).SequenceEqual(indicesB.Slice(first, n)), $"cluster {c}");
        }
        NativeReference.Clean(device);
    }

    /// <summary>The impostor program on <paramref name="device"/>, with its v2 twin attached on the native device.</summary>
    private static GpuProgram Impostor(IGpuDevice device)
    {
        var defines = EnginePrograms.LightDefines();
        var program = GpuProgram.Compile(device, EnginePrograms.Read(ImpostorRenderer.VertexFile), EnginePrograms.Read("impostor.frag"), defines, "impostor", out var log)
            ?? throw new InvalidOperationException(log);
        if (device is VulkanGpuDevice native)
        {
            var (_, vertex2, fragment2, defines2, include2) = LitInterface2.AllPrograms(defines).Single(p => p.Name == "impostor (v2)");
            var compiled = native.CreateShader2(new ShaderDesc2(vertex2, fragment2, "impostor (v2)", defines2, include2));
            Assert.True(compiled.Ok, compiled.Log);
            program.V2 = new V2Twin(compiled.Shader, V2ProgramKind.Lit, false, program, defines, LitInterface2.Impostor);
        }
        return program;
    }

    /// <summary>The light clusters' and the fog's placeholders (every lit draw on a storage device reads their slots).</summary>
    private static (GpuBuffer Lights, GpuBuffer Cells, GpuBuffer Indices, GpuBuffer FogHeader, GpuTexture FogVolume) Placeholders(IGpuDevice device) => (
        device.CreateBuffer(new BufferDesc(64, BufferUsage.Storage), new byte[64]), device.CreateBuffer(new BufferDesc(256, BufferUsage.Storage), new byte[256]),
        device.CreateBuffer(new BufferDesc(16, BufferUsage.Storage), new byte[16]), device.CreateBuffer(new BufferDesc(128, BufferUsage.Storage), new byte[128]),
        device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba16F, TextureUsage.Storage, Depth: 2)));

    /// <summary>
    /// M23b B5b: the impostor's v2 twin samples a mipmapped atlas as its v1 program does, pixel for pixel, through the fade
    /// and cutout discards (instanced, crossfade codes, 8 views, partial coverage). Before the twin discarded by demoting,
    /// its SPIR-V 1.6 discard terminated invocations and the implicit mip level of the later samples in the 2x2 quad
    /// changed (the Forest goldens' impostor trees: 3.8 % of pixels). The v1 program draws on SDL3's device.
    /// </summary>
    [Fact]
    public void The_impostors_v2_twin_samples_a_mipmapped_atlas_as_the_v1_program_through_its_discards()
    {
        const int size = 256, atlas = 96, mips = 7;
        ImageData Run(IGpuDevice device)
        {
            var program = Impostor(device);
            var w = program.Begin();
            w.Set(program.Find("viewPos"), new Vector3(0f, 6f, 14f));
            w.Set(program.Find("viewDir"), Vector3.Normalize(new Vector3(0f, -6f, -14f)));
            w.Set(program.Find("ambient"), new Vector3(0.25f, 0.27f, 0.3f));
            w.Set(program.Find("ambientGround"), new Vector3(0.1f, 0.08f, 0.05f));
            w.Set(program.Find("dirCount"), 1);
            w.SetArray(program.Find("dirDirection"), [Vector3.Normalize(new Vector3(-0.3f, -0.6f, -1f))]);
            w.SetArray(program.Find("dirColor"), [new Vector3(1f, 0.9f, 0.8f)]);
            w.Set(program.Find("shadowLight"), -1);
            w.Set(program.Find("flipFacing"), 1);
            w.Set(program.Find("impostorCenter"), new Vector3(0.1f, 0.9f, -0.05f));
            w.Set(program.Find("impostorRadius"), 1.3f);
            w.Set(program.Find("impostorViews"), 8);
            w.Set(program.Find("impostorGrid"), new Vector4(3f, 3f, 1f / 64f, 0f));
            w.Set(program.Find("alphaCutoff"), 0.5f);
            w.Set(program.Find("lodFade"), 1);
            program.Push(w);
            program.ViewVersion++;

            var mesh = PlaneXz(device);
            var rng = new Random(5);
            var pixels = new byte[atlas * atlas * 4];
            rng.NextBytes(pixels); // random colours, normals and coverage
            GpuTexture Atlas(string name)
            {
                var t = device.CreateTexture(new TextureDesc(atlas, atlas, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, MipLevels: mips, Name: name));
                device.UploadTexture(t, new TextureRegion(0, 0, atlas, atlas), pixels);
                device.UploadMipmaps(t);
                device.SetTextureSampler(t, new SamplerDesc(Filter.Linear, Filter.Linear, MipFilter.Linear)); // as the bake leaves it
                return t;
            }
            var (albedo, normals) = (Atlas("impostor albedo"), Atlas("impostor normals"));
            var (lights, cells, indices, fogHeader, fogVolume) = Placeholders(device);
            var rect = new RectI(0, 0, size, size);
            var color = device.CreateTexture(new TextureDesc(size, size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
            var depth = device.CreateTexture(new TextureDesc(size, size, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget));
            var view = Matrix4x4.CreateLookAt(new Vector3(0f, 6f, 14f), Vector3.Zero, Vector3.UnitY);
            var state = ViewState.Create(view, Matrix4x4.CreatePerspectiveFieldOfView(0.9f, 1f, 0.1f, 80f), offscreen: true, device.Conventions, rect, null);
            var items = new InstanceData[60];
            for (var i = 0; i < items.Length; i++)
            {
                var scale = 0.6f + (float)rng.NextDouble();
                items[i] = new InstanceData
                {
                    World = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateRotationY((float)rng.NextDouble() * 6.28f)
                        * Matrix4x4.CreateTranslation(i % 10 * 1.7f - 8f, 0f, i / 10 * 2.1f - 6f),
                    Color = InstanceData.Pack(new Color((byte)rng.Next(150, 256), (byte)rng.Next(150, 256), (byte)rng.Next(150, 256), (byte)rng.Next(256))), // alpha: the crossfade code
                };
            }
            TextureBinding[] textures = [new TextureBinding(TextureUnits.Albedo, albedo), new TextureBinding(1, normals)];
            var draws = new MeshDraw();
            return NativeReference.Frame(device, cmd =>
            {
                Assert.True(draws.BeginCamera(device, color, depth, rect, state, fullTarget: true, clearColor: new Color(0, 0, 0, 255), targetClear: new Color(0, 0, 0, 255)));
                draws.SetClusters(lights, cells, indices);
                draws.SetFog(fogHeader, fogVolume);
                var all = program.Begin();
                all.Include(ulong.MaxValue, true);
                GpuInterop.Commands(device)!.PushUniforms(all.Done());
                draws.DrawInstanced(mesh, program, Color.White, textures, true, items, 1000);
                draws.EndCamera();
            }, size, size, color)[0];
        }

        var v1 = NativeReference.OnSdl3(Run);
        using var device = NativeReference.Native(syncValidation: true);
        var v2 = Run(device);
        var drawn = 0;
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++) drawn += v1.GetRgba8(x, y) != new Color(0, 0, 0, 255) ? 1 : 0;
        Assert.True(drawn > size * size / 8, $"The impostors cover only {drawn} pixels.");
        NativeReference.AssertColors(v1, v2, ImpostorTolerance, ImpostorPixels, "the impostors over a mipmapped atlas");
        NativeReference.Clean(device);
    }

    /// <summary>A 2×2 quad in the XZ plane (raylib's generated plane, as impostors draw it): positions, texture coordinates, normals, 16-bit indices.</summary>
    private static MeshGpu PlaneXz(IGpuDevice device)
    {
        var mesh = new MeshGpu { VertexCount = 4, IndexCount = 6 };
        ReadOnlySpan<Vector3> positions = [new(-1, 0, -1), new(1, 0, -1), new(1, 0, 1), new(-1, 0, 1)];
        ReadOnlySpan<Vector2> uvs = [new(0, 0), new(1, 0), new(1, 1), new(0, 1)];
        ReadOnlySpan<Vector3> normals = [Vector3.UnitY, Vector3.UnitY, Vector3.UnitY, Vector3.UnitY];
        ReadOnlySpan<ushort> indices = [0, 2, 1, 0, 3, 2];
        mesh.Streams[0] = device.CreateBuffer(new BufferDesc(48, BufferUsage.Vertex), MemoryMarshal.AsBytes(positions));
        mesh.Streams[1] = device.CreateBuffer(new BufferDesc(32, BufferUsage.Vertex), MemoryMarshal.AsBytes(uvs));
        mesh.Streams[2] = device.CreateBuffer(new BufferDesc(48, BufferUsage.Vertex), MemoryMarshal.AsBytes(normals));
        mesh.Indices = device.CreateBuffer(new BufferDesc(12, BufferUsage.Index), MemoryMarshal.AsBytes(indices));
        return mesh;
    }

    /// <summary>
    /// M23b B5b: the impostor's v2 twin is depth-tested and stores depth as its v1 program does (the B5a particle draw was
    /// wrongly occluded where it missed v1's depth fix-up, caught only by goldens): a near impostor in front of a far one,
    /// both through the twin, gives the v1 program's pixels and depth on SDL3's device (B5c part 2: no v1 draws natively, so
    /// the twin no longer shares a target with its v1 program).
    /// </summary>
    [Fact]
    public void The_impostors_v2_twin_depth_tests_and_stores_depth_as_the_v1_program()
    {
        (ImageData Color, ImageData Depth) Run(IGpuDevice device)
        {
            var program = Impostor(device);
            // The view's lighting and the atlas's values, as LitShader and ImpostorRenderer write them into the v1 block.
            var w = program.Begin();
            w.Set(program.Find("viewPos"), new Vector3(0f, 0.5f, 6f));
            w.Set(program.Find("viewDir"), Vector3.Normalize(new Vector3(0f, -0.08f, -1f)));
            w.Set(program.Find("ambient"), new Vector3(0.25f, 0.27f, 0.3f));
            w.Set(program.Find("ambientGround"), new Vector3(0.1f, 0.08f, 0.05f));
            w.Set(program.Find("dirCount"), 1);
            w.SetArray(program.Find("dirDirection"), [Vector3.Normalize(new Vector3(-0.3f, -0.6f, -1f))]);
            w.SetArray(program.Find("dirColor"), [new Vector3(1f, 0.9f, 0.8f)]);
            w.Set(program.Find("shadowLight"), -1);
            w.Set(program.Find("flipFacing"), 1);
            w.Set(program.Find("impostorCenter"), Vector3.Zero);
            w.Set(program.Find("impostorRadius"), 1f);
            w.Set(program.Find("impostorViews"), 1);
            w.Set(program.Find("impostorGrid"), new Vector4(1f, 1f, 0.25f, 0f));
            w.Set(program.Find("alphaCutoff"), 0.5f);
            program.Push(w);
            program.ViewVersion++;

            var mesh = PlaneXz(device);
            var albedo = device.CreateTexture(new TextureDesc(2, 2, TextureFormat.Rgba8, Name: "impostor albedo"));
            device.UploadTexture(albedo, new TextureRegion(0, 0, 2, 2), [255, 255, 255, 255, 200, 200, 200, 255, 255, 255, 255, 255, 220, 220, 220, 255]);
            var normals = device.CreateTexture(new TextureDesc(2, 2, TextureFormat.Rgba8, Name: "impostor normals"));
            device.UploadTexture(normals, new TextureRegion(0, 0, 2, 2), [128, 128, 255, 255, 128, 160, 230, 255, 128, 128, 255, 255, 150, 128, 230, 255]);
            var (lights, cells, indices, fogHeader, fogVolume) = Placeholders(device);
            var rect = new RectI(0, 0, Size, Size);
            var color = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
            var depth = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget));
            var view = Matrix4x4.CreateLookAt(new Vector3(0f, 0.5f, 6f), Vector3.Zero, Vector3.UnitY);
            var state = ViewState.Create(view, Matrix4x4.CreatePerspectiveFieldOfView(0.8f, 1f, 0.1f, 50f), offscreen: true, device.Conventions, rect, null);
            // The far impostor at the origin; the near one covers part of it, drawn first so the far one is depth-tested against it.
            var far = Matrix4x4.Transpose(Matrix4x4.CreateTranslation(0f, 0f, 0f));
            var near = Matrix4x4.Transpose(Matrix4x4.CreateScale(0.6f) * Matrix4x4.CreateTranslation(0.7f, -0.3f, 2f));
            TextureBinding[] textures = [new TextureBinding(TextureUnits.Albedo, albedo), new TextureBinding(1, normals)];
            var draws = new MeshDraw();
            var images = NativeReference.Frame(device, cmd =>
            {
                Assert.True(draws.BeginCamera(device, color, depth, rect, state, fullTarget: true, clearColor: new Color(0, 0, 0, 255), targetClear: new Color(0, 0, 0, 255)));
                draws.SetClusters(lights, cells, indices);
                draws.SetFog(fogHeader, fogVolume);
                var all = program.Begin();
                all.Include(ulong.MaxValue, true);
                GpuInterop.Commands(device)!.PushUniforms(all.Done()); // the v1 program's block, as LitShader's upload pushes it
                draws.Draw(mesh, program, near, new Color(255, 60, 60, 255), textures, twoSided: true);
                draws.Draw(mesh, program, far, new Color(60, 255, 60, 255), textures, twoSided: true);
                draws.EndCamera();
            }, Size, Size, color, depth);
            return (images[0], images[1]);
        }

        var v1 = NativeReference.OnSdl3(Run);
        using var device = NativeReference.Native(syncValidation: true);
        var v2 = Run(device);
        int occluder = 0, behind = 0;
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
            {
                var r = v1.Color.GetRgba8(x, y);
                if (r == new Color(0, 0, 0, 255)) continue;
                if (r.R > r.G) occluder++;
                else behind++;
            }
        Assert.True(occluder > 20 && behind > 100, $"occluder {occluder}, far impostor {behind} pixels");
        NativeReference.AssertColors(v1.Color, v2.Color, ImpostorTolerance, ImpostorPixels, "the near impostor over the far one");
        NativeReference.AssertDepths(v1.Depth, v2.Depth, 1, "the impostors' depth");
        NativeReference.Clean(device);
    }

    // The tolerances against SDL3's v1 output (measured on the RTX 4060, M23b B5c part 2; see the test results).
    private const int ImpostorTolerance = 0, ImpostorPixels = 0, VolumeUlps = 0, HeaderUlps = 0;
    private const double VolumeShare = 0;
}

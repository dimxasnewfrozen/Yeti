using System.Numerics;
using System.Runtime.InteropServices;
using SDL3;
using Yeti.Graphics;
using Yeti.Scatter;
using Yeti.Terrains;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M22 S7 (D-076): the GPU foliage kernels and the foliage programs through the SDL3 toolchain (SPIR-V and MSL, no GPU),
/// then on a real SDL_gpu device: a tiny terrain placed on the GPU and read back, compared with the CPU placement
/// (same seed, same spots within float tolerance), frustum culling counts, Hi-Z occlusion from a captured depth, and
/// the indirect arguments. The device tests skip where SDL can't create a GPU device, as
/// <see cref="GpuParticleDeviceTests"/>'s do.
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public sealed class FoliageDeviceTests
{
    [Fact]
    public void Every_kernel_and_foliage_program_compiles_to_spirv_and_msl_within_the_limits()
    {
        var defines = new Lighting().FreezeDefines();
        var vert = LitShader.ReadResource(FoliagePrograms.VertexFile);
        var depthVert = LitShader.InjectDefines(vert, FoliagePrograms.ShadowDefine);
        foreach (var target in (Sdl3ShaderTarget[])[Sdl3ShaderTarget.Spirv, Sdl3ShaderTarget.Msl])
        {
            foreach (var file in GpuFoliage.KernelFiles)
            {
                var result = Sdl3ShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(GpuFoliage.PrepareKernel(file, GpuConventions.Sdl3), file), target);
                Assert.True(result.Shader != null, file + ": " + result.Log);
                Assert.True(result.Shader.ReadWriteBuffers.Length + result.Shader.ReadOnlyBuffers.Length <= StorageSlots.PerStage, file);
            }
            foreach (var (name, v, f) in new[] { ("foliage", vert, "lit.frag"), ("foliage depth", depthVert, "shadow.frag"), ("foliage depth cutout", depthVert, "shadow_cutout.frag") })
            {
                var desc = new ShaderDesc(ShaderPreprocessor.Prepare(v, ShaderStage.Vertex, defines, GpuProgram.EngineInclude, GpuConventions.Sdl3),
                    ShaderPreprocessor.Prepare(LitShader.ReadResource(f), ShaderStage.Fragment, defines, GpuProgram.EngineInclude, GpuConventions.Sdl3), name);
                var program = Sdl3ShaderCompiler.CompileUncached(desc, target);
                Assert.True(program.Program != null, name + ": " + program.Log);
                Assert.True(program.Program.Vertex.UniformBytes <= Sdl3ShaderCompiler.MaxStageUniformBytes, name);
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

    private static TerrainData Hills()
    {
        var data = new TerrainData(33, 33, new Vector2(32), 40f, chunkSize: 16);
        for (var z = 0; z < 33; z++)
            for (var x = 0; x < 33; x++)
                data.SetHeight(x, z, 5f + MathF.Sin(x * 0.3f) * 0.8f + MathF.Cos(z * 0.25f) * 0.6f + (x > 24 ? (x - 24) * 2.5f : 0f));
        data.MarkHeightsChanged();
        for (var z = 0; z < data.SplatDepth; z++)
            for (var x = 0; x < data.SplatWidth; x++) data.SetWeight(x, z, 0, (byte)(255 - z * 6));
        data.MarkSplatChanged();
        return data;
    }

    private static FoliageLayerState Layer(TerrainData data, Vector3 origin, float ring = 14f)
    {
        var state = new FoliageLayerState { OnGpu = true, Terrain = data, Ring = ring, Density = 3f, ProtoCount = 2 };
        var rules = state.Rules;
        rules.Terrain = data;
        rules.Origin = origin;
        rules.TileSize = 8f;
        rules.Seed = 1234;
        rules.SplatLayer = 0;
        rules.Map = new FoliageDensityMap(8, 8, new Vector2(origin.X, origin.Z), new Vector2(32));
        rules.Map.Fill((x, z) => (x + z) % 5 == 0 ? 0.3f : 1f);
        rules.Set(new ScatterBrushSettings { Density = 3f, SlopeMax = 35f, ScaleMin = 0.7f, ScaleMax = 1.3f, AlignToNormal = 0.4f, Offset = -0.05f }, 1f);
        Assert.True(rules.SetWeights([new FoliagePrototype { Weight = 3f }, new FoliagePrototype { Weight = 1f }]));
        for (var i = 0; i < 2; i++)
        {
            var p = state.Protos[i];
            p.Valid = true;
            p.Bounds = new ScatterBounds
            {
                Valid = true, Center = new Vector3(0, 0.4f, 0), Radius = 0.5f, DrawDistance = float.PositiveInfinity, DrawDistanceSquared = float.PositiveInfinity,
                FadeStart = float.PositiveInfinity,
            };
            p.MeshLevels = 1;
            p.SlotCount = 1;
            p.Share = i == 0 ? 0.75f : 0.25f;
        }
        state.Exclusions[0] = new Vector4(origin.X + 20f, 0f, origin.Z + 12f, 3f);
        state.ExclusionCount = 1;
        return state;
    }

    /// <summary>The CPU path's instances for an eye (tiles in the ring, then the per-instance ring and exclusions), with their prototypes.</summary>
    private static List<(Matrix4x4 World, int Prototype)> Cpu(FoliageLayerState state, Vector3 eye)
    {
        var result = new List<(Matrix4x4, int)>();
        var rules = state.Rules;
        var (gx, gz, cx, cz) = FoliageMath.Grid(eye, state.Ring, rules.TileSize);
        var tile = new FoliageTile();
        for (var z = gz; z < gz + cz; z++)
            for (var x = gx; x < gx + cx; x++)
            {
                if (!FoliageMath.TileInRing(x, z, rules.TileSize, eye, state.Ring)) continue;
                FoliageKind3D.Fill(tile, rules, x, z);
                for (var i = 0; i < tile.Count; i++)
                {
                    var w = tile.Worlds[i];
                    if (Vector2.Distance(new Vector2(w.M41, w.M43), new Vector2(eye.X, eye.Z)) > state.Ring) continue;
                    if (FoliageMath.Excluded(state.ExclusionSpan, new Vector2(w.M41, w.M43))) continue;
                    result.Add((w, tile.Prototypes[i]));
                }
            }
        return result;
    }

    private static GpuFoliage.View TopDown(Vector3 eye, int camera = 3)
    {
        var view = Matrix4x4.CreateLookAt(eye + new Vector3(0, 60, 0), eye, -Vector3.UnitZ);
        var projection = Matrix4x4.CreateOrthographic(80, 80, 1f, 200f);
        return new GpuFoliage.View { Camera = camera, Eye = eye, ViewProjection = view * projection, ProjScale = 1f, LodEnabled = true, ForceLevel = -1, LodBias = 1f };
    }

    /// <summary>Slot <paramref name="slot"/>'s instance matrices, read back.</summary>
    private static List<Matrix4x4> ReadSlot(Sdl3GpuDevice device, GpuFoliage gpu, int slot, out int count)
    {
        var counters = MemoryMarshal.Cast<byte, uint>(device.ReadBufferForTests(gpu.Buffers.Counters, 0, gpu.Slots.Length * 4)).ToArray();
        var info = gpu.Slots[slot];
        count = (int)counters[slot];
        var n = Math.Min(count, info.Capacity);
        var result = new List<Matrix4x4>();
        if (n == 0) return result;
        var data = MemoryMarshal.Cast<byte, float>(device.ReadBufferForTests(gpu.Buffers.Instances, info.Base * GpuFoliage.InstanceStride, n * GpuFoliage.InstanceStride)).ToArray();
        for (var i = 0; i < n; i++) result.Add(MemoryMarshal.Read<Matrix4x4>(MemoryMarshal.AsBytes(data.AsSpan(i * 18, 16))));
        return result;
    }

    [Fact]
    public void Gpu_placement_matches_the_cpu_placement_on_a_real_gpu()
    {
        var device = RealDevice();
        if (device == null) return;
        try
        {
            var gpu = new GpuFoliage(new FoliageSettings()) { DeviceSource = () => device, Warning = m => Assert.Fail(m) };
            var origin = new Vector3(-10, 1, 4);
            var state = Layer(Hills(), origin);
            var eye = origin + new Vector3(14, 6, 15);
            var cmd = device.BeginFrame(64, 64)!;
            Assert.True(gpu.Prepare(cmd, [state], null, null, null));
            gpu.Cull(cmd, TopDown(eye));
            device.EndFrame(cmd);

            var cpu = Cpu(state, eye);
            Assert.True(cpu.Count > 300, $"{cpu.Count} instances");
            for (var p = 0; p < 2; p++)
            {
                var expected = cpu.Where(c => c.Prototype == p).Select(c => c.World).OrderBy(m => m.M41).ThenBy(m => m.M43).ToList();
                var placed = ReadSlot(device, gpu, state.Protos[p].CameraSlot, out var count).OrderBy(m => m.M41).ThenBy(m => m.M43).ToList();
                // Candidates right at a rule's edge (a slope or density threshold) may land either way in float math.
                Assert.InRange(count, expected.Count - 3, expected.Count + 3);
                var matched = 0;
                foreach (var m in placed)
                {
                    var best = expected.MinBy(e => Vector3.DistanceSquared(e.Translation, m.Translation));
                    if (Vector3.Distance(best.Translation, m.Translation) > 1e-3f) continue;
                    matched++;
                    for (var k = 0; k < 16; k++) Assert.Equal(Element(best, k), Element(m, k), 2e-3f);
                }
                Assert.InRange(matched, placed.Count - 3, placed.Count);
            }
        }
        finally
        {
            device.Dispose();
            SDL.QuitSubSystem(SDL.InitFlags.Video);
        }

        static float Element(in Matrix4x4 m, int k) => m[k / 4, k % 4];
    }

    [Fact]
    public void Frustum_and_hi_z_culling_drop_hidden_instances_and_the_args_carry_the_count_on_a_real_gpu()
    {
        var device = RealDevice();
        if (device == null) return;
        try
        {
            var gpu = new GpuFoliage(new FoliageSettings { HiZMinRadius = 0f }) { DeviceSource = () => device, Warning = m => Assert.Fail(m) }; // test the small ones too
            var origin = Vector3.Zero;
            var state = Layer(Hills(), origin);
            state.Rules.SplatLayer = -1;
            state.Rules.Map = null;
            state.ExclusionCount = 0;
            var quad = new MeshGpu { VertexCount = 4, IndexCount = 6, IndexFormat = IndexFormat.UInt16 };
            state.Protos[0].SlotCount = 2; // + an impostor slot drawn with the quad, so slot 1 gets a draw entry
            var eye = new Vector3(16, 9, 16);
            var all = Cpu(state, eye).Count(c => c.Prototype == 0);

            // A camera looking along +X sees the instances in front of it, as the CPU frustum test says.
            var view = Matrix4x4.CreateLookAt(eye, eye + new Vector3(1, -0.4f, 0), Vector3.UnitY);
            var projection = Matrix4x4.CreatePerspectiveFieldOfView(0.9f, 1f, 0.1f, 200f);
            var frustum = Frustum.From(view * projection);
            var inView = Cpu(state, eye).Count(c => c.Prototype == 0 && frustum.Intersects(Vector3.Transform(new Vector3(0, 0.4f, 0), c.World),
                0.5f * new Vector3(c.World.M11, c.World.M12, c.World.M13).Length()));
            Assert.InRange(inView, 10, all - 10);
            var camera = new GpuFoliage.View
            {
                Camera = 9, Eye = eye, ViewProjection = view * projection, ProjScale = MathF.Abs(projection.M22), LodEnabled = true, ForceLevel = -1, LodBias = 1f,
            };

            // Frame 1: no depth yet. Draw a depth wall 2 m in front of the camera (cleared to a depth) and capture it.
            var color = device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
            var depth = device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget));
            var target = new RectI(0, 0, 64, 64);
            var draws = new MeshDraw();
            var ndcZ = (200f + 0.1f) / (200f - 0.1f) - 2f * 200f * 0.1f / ((200f - 0.1f) * 2f); // GL's NDC depth of a point 2 m away
            var wall = ndcZ * 0.5f + 0.5f; // stored depth: GL's range mapped to 0..1 on every backend
            // Two real walls 2 m in front of the camera, facing it and drawn like any mesh: one over the lower half of the
            // picture (where every instance in view is: the camera looks down) and one over the upper half.
            var program = GpuProgram.Compile(device, """
                #version 330
                in vec3 vertexPosition;
                uniform mat4 mvp;
                void main() { gl_Position = mvp * vec4(vertexPosition, 1.0); }
                """, """
                #version 330
                out vec4 finalColor;
                void main() { finalColor = vec4(1.0); }
                """, "", "wall", out var log) ?? throw new InvalidOperationException(log);
            var forward = Vector3.Normalize(new Vector3(1, -0.4f, 0));
            var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
            var up = Vector3.Cross(right, forward);
            MeshGpu Wall(float y0, float y1)
            {
                var c = eye + forward * 2f;
                Vector3[] corners = [c - right * 5f + up * y0, c + right * 5f + up * y0, c + right * 5f + up * y1, c - right * 5f + up * y1];
                var mesh = new MeshGpu { VertexCount = 4, IndexCount = 6, IndexFormat = IndexFormat.UInt16 };
                mesh.Streams[0] = device.CreateBuffer(new BufferDesc(48, BufferUsage.Vertex), MemoryMarshal.AsBytes(corners.AsSpan()));
                mesh.Indices = device.CreateBuffer(new BufferDesc(12, BufferUsage.Index), MemoryMarshal.AsBytes(new ushort[] { 0, 1, 2, 0, 2, 3 }.AsSpan()));
                return mesh;
            }
            var lowerWallMesh = Wall(-5f, 0.25f);
            var upperWallMesh = Wall(0.3f, 5f);
            void Frame(float clearDepth, MeshGpu? wallMesh = null)
            {
                var cmd = device.BeginFrame(64, 64)!;
                Assert.True(gpu.Prepare(cmd, [state], quad, null, null));
                gpu.Cull(cmd, camera);
                Assert.True(draws.BeginCamera(device, color, depth, target, ViewState.Create(view, projection, true, device.Conventions, target, null), true, Color.Black));
                cmd.ClearRect(target, null, clearDepth);
                if (wallMesh != null) draws.Draw(wallMesh, program, Matrix4x4.Identity, Color.White, [], twoSided: true);
                gpu.CaptureDepth(device, draws, camera.Camera);
                draws.EndCamera();
                device.EndFrame(cmd);
            }
            Frame(wall);
            Assert.False(gpu.LastHiZ);
            ReadSlot(device, gpu, 0, out var frustumCount);
            Assert.InRange(frustumCount, inView - 3, inView + 3);
            var args = MemoryMarshal.Cast<byte, uint>(device.ReadBufferForTests(gpu.Buffers.Args, 0, IndirectArgs.DrawIndexedBytes)).ToArray();
            Assert.Equal((6u, 0u, 0u), (args[0], args[2], args[4])); // the quad's index count; slot 1 (fading) holds no instances
            Assert.Equal(0u, args[1]);

            // Frame 2: the wall hides everything farther than 2 m.
            Frame(1f);
            Assert.True(gpu.LastHiZ);
            // Only instances whose screen rectangle leaves the screen survive (the test is conservative there: last frame
            // saw nothing beyond its edges).
            var survivors = ReadSlot(device, gpu, 0, out var hidden);
            Assert.True(hidden < frustumCount * 2 / 3, $"{hidden} of {frustumCount} survived the wall");
            foreach (var m in survivors)
            {
                var c = Vector4.Transform(new Vector4(m.Translation + new Vector3(0, 0.4f, 0), 1), view * projection);
                Assert.True(MathF.Max(MathF.Abs(c.X / c.W), MathF.Abs(c.Y / c.W)) > 0.7f, $"({c.X / c.W}, {c.Y / c.W}) survived the wall");
            }

            // Frame 3: last frame's depth was the sky: nothing is hidden.
            Frame(1f);
            Assert.True(gpu.LastHiZ);
            ReadSlot(device, gpu, 0, out var open);
            Assert.InRange(open, frustumCount - 3, frustumCount + 3);

            // The lower wall hides the instances whose rectangle it covers; the upper one hides none. Rows read upside down
            // would swap the two (a uniform depth, like the cleared wall above, can't tell).
            Frame(1f, lowerWallMesh);
            Frame(1f);
            ReadSlot(device, gpu, 0, out var lowerWall);
            Frame(1f, upperWallMesh);
            Frame(1f);
            ReadSlot(device, gpu, 0, out var upperWall);
            Assert.InRange(lowerWall, 0, open - 20); // 32 of 71 hidden on the developer's GPU; the rest reach past its edges
            Assert.InRange(upperWall, open - 1, open + 1);
            Assert.InRange(upperWall, open - 3, open + 3);
            gpu.Unload();
        }
        finally
        {
            device.Dispose();
            SDL.QuitSubSystem(SDL.InitFlags.Video);
        }
    }
}

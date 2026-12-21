using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend.Vulkan;
using Yeti.Graphics;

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
}

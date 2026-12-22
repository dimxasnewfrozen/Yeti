using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend.Vulkan;
using Yeti.Graphics;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23b B2 (D-077): the ray-traced effects' shared GLSL (yeti_rt.glsl) on the native device, on a tiny scene: a 20 m
/// ground plane, a 2 m box floating 2 m above it and a 2 m box resting on it. A kernel traces the effects' queries with
/// stratified samples: the shadow term under the floating box matches the analytic visibility of a sun of known cone
/// (fully shadowed in the middle, half at the edge, the disc segment's share just outside, lit far away); a reflection
/// ray's closest hit returns the hit instance's base colour through its record; cosine-weighted occlusion rays are darker
/// in the corner by the resting box than on open ground, and pass through the inside of a one-sided surface (M24). On a GPU with ray queries (lavapipe too), with the validation
/// layers and synchronization validation when installed; skipped elsewhere. In the SDL3 device collection (serial).
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class VulkanRayTracedEffectsDeviceTests
{
    private const string Kernel = """
        layout(local_size_x = 1) in;
        #include "yeti_rt.glsl"

        void put(uint word, float value) { yetiStore(yetiPushU32(4), word, floatBitsToUint(value)); }

        float sunVisibility(uvec2 tlas, uvec2 records, vec3 at)
        {
            float lit = 0.0;
            for (int a = 0; a < 16; a++)
                for (int b = 0; b < 16; b++)
                {
                    vec3 dir = yetiRtCone(vec3(0.0, 1.0, 0.0), 0.1, (vec2(a, b) + 0.5) / 16.0);
                    if (!yetiRtOccluded(tlas, records, at, dir, 0.0, 100.0, YETI_RT_SHADOW_RAYS)) lit += 1.0;
                }
            return lit / 256.0;
        }

        vec4 hitColour(uvec2 tlas, uvec2 records, vec3 origin, vec3 dir)
        {
            rayQueryEXT q;
            rayQueryInitializeEXT(q, yetiTlas(tlas), gl_RayFlagsNoneEXT, YETI_RT_SURFACE_RAYS, origin, 0.0, dir, 100.0);
            while (rayQueryProceedEXT(q)) { }
            if (rayQueryGetIntersectionTypeEXT(q, true) == gl_RayQueryCommittedIntersectionNoneEXT) return vec4(-1.0);
            YetiRtRecord r = yetiRtRecord(records, uint(rayQueryGetIntersectionInstanceCustomIndexEXT(q, true)));
            uvec3 tri = yetiRtTriangle(r, uint(rayQueryGetIntersectionPrimitiveIndexEXT(q, true)));
            return yetiRtBaseColor(r, tri, rayQueryGetIntersectionBarycentricsEXT(q, true));
        }

        float visibility(uvec2 tlas, uvec2 records, vec3 at)
        {
            float occlusion = 0.0;
            for (int a = 0; a < 16; a++)
                for (int b = 0; b < 16; b++)
                {
                    vec3 dir = yetiRtCosine(vec3(0.0, 1.0, 0.0), (vec2(a, b) + 0.5) / 16.0);
                    if (yetiRtOccluded(tlas, records, at, dir, 0.0, 1.0, YETI_RT_SURFACE_RAYS)) occlusion += 1.0;
                }
            return 1.0 - occlusion / 256.0;
        }

        // The occlusion kernel's rays (YETI_RT_OCCLUSION_FLAGS) from inside a surface: the share that hits something.
        float enclosed(uvec2 tlas, vec3 at)
        {
            float hits = 0.0;
            for (int a = 0; a < 16; a++)
                for (int b = 0; b < 16; b++)
                {
                    rayQueryEXT q;
                    rayQueryInitializeEXT(q, yetiTlas(tlas), YETI_RT_OCCLUSION_FLAGS, YETI_RT_SURFACE_RAYS, at, 0.0,
                        yetiRtCosine(vec3(0.0, 1.0, 0.0), (vec2(a, b) + 0.5) / 16.0), 1.0);
                    while (rayQueryProceedEXT(q)) { }
                    if (rayQueryGetIntersectionTypeEXT(q, true) != gl_RayQueryCommittedIntersectionNoneEXT) hits += 1.0;
                }
            return hits / 256.0;
        }

        void main()
        {
            uvec2 tlas = yetiPushAddress(0), records = yetiPushAddress(2);
            put(0u, sunVisibility(tlas, records, vec3(0.0, 0.01, 0.0)));
            put(1u, sunVisibility(tlas, records, vec3(1.0, 0.01, 0.0)));
            put(2u, sunVisibility(tlas, records, vec3(1.1, 0.01, 0.0)));
            put(3u, sunVisibility(tlas, records, vec3(-3.0, 0.01, 0.0)));
            vec4 box = hitColour(tlas, records, vec3(5.0, 3.0, 0.0), vec3(-1.0, 0.0, 0.0));
            vec4 ground = hitColour(tlas, records, vec3(8.0, 3.0, 0.0), vec3(0.0, -1.0, 0.0));
            put(4u, box.r); put(5u, box.g); put(6u, ground.r); put(7u, ground.g);
            put(8u, visibility(tlas, records, vec3(3.95, 0.01, 0.0)));
            put(9u, visibility(tlas, records, vec3(-6.0, 0.01, 6.0)));
            put(10u, enclosed(tlas, vec3(0.0, 3.95, 0.0)));
            put(11u, enclosed(tlas, vec3(0.0, 3.95, 8.0)));
            put(12u, enclosed(tlas, vec3(3.95, 0.01, 0.0)));
        }
        """;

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
        var device = new VulkanGpuDevice(native, null, new DeviceOptions(Debug: true, ShaderCacheDirectory: ""));
        if (!device.Caps2.Has(GpuFeatures2.RayQuery))
        {
            device.Dispose();
            Assert.Skip("This GPU has no acceleration structures and ray queries.");
        }
        return device;
    }

    [Fact]
    public void Shadows_reflections_and_occlusion_trace_the_analytic_answers()
    {
        using var device = Make();
        var kernel = device.CreateComputeShader2(new ComputeShaderDesc2(Kernel, "rt effects", RayTracedFrame.KernelDefines + "#define YETI_HEAP_BUFFERS 1\n",
            RayTracedFrame.Include));
        Assert.True(kernel.Ok, kernel.Log);
        var pipeline = device.GetComputePipeline2(new ComputePipelineDesc(kernel.Shader));

        // A unit cube and a unit quad (in xz), 16-bit indices padded to whole words.
        ReadOnlySpan<Vector3> cube = [new(-0.5f, -0.5f, -0.5f), new(0.5f, -0.5f, -0.5f), new(0.5f, 0.5f, -0.5f), new(-0.5f, 0.5f, -0.5f),
            new(-0.5f, -0.5f, 0.5f), new(0.5f, -0.5f, 0.5f), new(0.5f, 0.5f, 0.5f), new(-0.5f, 0.5f, 0.5f)];
        ReadOnlySpan<ushort> cubeIndices = [0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7, 0, 1, 5, 0, 5, 4, 3, 7, 6, 3, 6, 2, 0, 4, 7, 0, 7, 3, 1, 2, 6, 1, 6, 5];
        ReadOnlySpan<Vector3> quad = [new(-0.5f, 0, -0.5f), new(0.5f, 0, -0.5f), new(0.5f, 0, 0.5f), new(-0.5f, 0, 0.5f)];
        ReadOnlySpan<ushort> quadIndices = [0, 2, 1, 0, 3, 2];
        var usage = BufferUsage.Vertex | BufferUsage.Storage;
        var cubePositions = device.CreateBuffer(new BufferDesc(8 * 12, usage), MemoryMarshal.AsBytes(cube));
        var cubeIndexBuffer = device.CreateBuffer(new BufferDesc(GpuInterop.IndexBufferBytes(36, 2), BufferUsage.Index | BufferUsage.Storage), MemoryMarshal.AsBytes(cubeIndices));
        var quadPositions = device.CreateBuffer(new BufferDesc(4 * 12, usage), MemoryMarshal.AsBytes(quad));
        var quadIndexBuffer = device.CreateBuffer(new BufferDesc(GpuInterop.IndexBufferBytes(6, 2), BufferUsage.Index | BufferUsage.Storage), MemoryMarshal.AsBytes(quadIndices));
        var cubeBlas = device.CreateAccelerationStructure(AccelerationStructureDesc.Bottom(AccelerationStructureFlags.None, "cube",
            new AccelerationStructureGeometry(new BufferSlice(cubePositions, 0, 96), 12, 8, new BufferSlice(cubeIndexBuffer, 0, 72), IndexFormat.UInt16, 12)));
        var quadBlas = device.CreateAccelerationStructure(AccelerationStructureDesc.Bottom(AccelerationStructureFlags.None, "quad",
            new AccelerationStructureGeometry(new BufferSlice(quadPositions, 0, 48), 12, 4, new BufferSlice(quadIndexBuffer, 0, 12), IndexFormat.UInt16, 2)));
        var tlas = device.CreateAccelerationStructure(AccelerationStructureDesc.Top(4));

        RayTracingRecord Record(GpuBuffer positions, GpuBuffer indices, int vertices, uint rgba) => new()
        {
            Positions = device.DeviceAddressOf(positions),
            Indices = device.DeviceAddressOf(indices),
            Flags = RayTracingRecord.Indices16,
            BaseColor = rgba,
            VertexCount = (uint)vertices,
        };
        RayTracingRecord[] records =
        [
            Record(quadPositions, quadIndexBuffer, 4, 0xFF00FF00), // the ground, green
            Record(cubePositions, cubeIndexBuffer, 8, 0xFF0000FF), // the floating box, red
            Record(cubePositions, cubeIndexBuffer, 8, 0xFFFF0000), // the resting box, blue
        ];
        var recordBuffer = device.CreateBuffer(new BufferDesc(records.Length * RayTracingRecord.Size, BufferUsage.Storage), MemoryMarshal.AsBytes(records.AsSpan()));
        var results = device.CreateBuffer(new BufferDesc(16 * 4, BufferUsage.Storage), new byte[64]);

        const byte solid = RayTracingMask.Opaque | RayTracingMask.CastsShadows;
        var recorder = new FrameRecorder(device);
        var cmd = device.BeginFrame(64, 64)!;
        recorder.Begin(cmd);
        var slice = recorder.Transient(4 * AccelerationStructureInstance.Size, BufferUsage.Storage, out var data);
        var instances = MemoryMarshal.Cast<byte, AccelerationStructureInstance>(data);
        instances[0] = AccelerationStructureInstance.Create(Matrix4x4.CreateScale(20, 1, 20), device.DeviceAddressOf(quadBlas), 0, solid, InstanceFlags.ForceOpaque);
        instances[1] = AccelerationStructureInstance.Create(Matrix4x4.CreateScale(2) * Matrix4x4.CreateTranslation(0, 3, 0), device.DeviceAddressOf(cubeBlas), 1, solid,
            InstanceFlags.ForceOpaque);
        instances[2] = AccelerationStructureInstance.Create(Matrix4x4.CreateScale(2) * Matrix4x4.CreateTranslation(5, 1, 0), device.DeviceAddressOf(cubeBlas), 2, solid,
            InstanceFlags.ForceOpaque);
        // M24: the floating box again, two-sided.
        instances[3] = AccelerationStructureInstance.Create(Matrix4x4.CreateScale(2) * Matrix4x4.CreateTranslation(0, 3, 8), device.DeviceAddressOf(cubeBlas), 1, solid,
            InstanceFlags.ForceOpaque | InstanceFlags.TriangleCullDisable);
        recorder.BeginComputePass([], "build");
        recorder.BuildBottomLevel(cubeBlas);
        recorder.BuildBottomLevel(quadBlas);
        recorder.BuildTopLevel(tlas, slice, 4);
        recorder.EndComputePass();
        recorder.BeginComputePass([StorageBinding.Of(0, results)], "trace");
        recorder.UseHeap([HeapUse.ReadWrite(results), HeapUse.Traced(tlas)]);
        Span<uint> words = stackalloc uint[5];
        var address = device.DeviceAddressOf(tlas);
        var recordAddress = device.DeviceAddressOf(recordBuffer);
        (words[0], words[1], words[2], words[3], words[4]) = ((uint)address, (uint)(address >> 32), (uint)recordAddress, (uint)(recordAddress >> 32),
            device.HeapIndexOf(results).Value);
        recorder.PushConstants(MemoryMarshal.AsBytes(words));
        recorder.BindComputePipeline(pipeline);
        recorder.Dispatch(1);
        recorder.EndComputePass();
        recorder.Execute();
        device.EndFrame(cmd);

        var read = MemoryMarshal.Cast<byte, float>(device.ReadBufferForTests(results, 0, 64)).ToArray();
        Assert.Equal(0f, read[0]);                    // under the middle of the floating box: in its umbra
        Assert.InRange(read[1], 0.45f, 0.55f);        // under its edge: half the sun's disc
        Assert.InRange(read[2], 0.64f, 0.69f);        // 0.1 m out: rays leaning more than 0.1 m in 4 m (the box's top edge) hit its side: the disc beyond x = -0.25 (1 - 0.3425)
        Assert.Equal(1f, read[3]);                    // far away: lit
        Assert.Equal((1f, 0f), (read[4], read[5]));   // the reflection ray finds the floating box, red
        Assert.Equal((0f, 1f), (read[6], read[7]));   // and the ground, green
        Assert.True(read[8] < read[9] - 0.1f, $"corner {read[8]} vs open {read[9]}");
        Assert.Equal(1f, read[9]);                    // nothing within a meter of open ground
        Assert.Equal(0f, read[10]);                   // 5 cm under a one-sided box's top: its inside doesn't occlude (M24, the black patches)
        Assert.Equal(1f, read[11]);                   // a two-sided one's does
        Assert.True(read[12] > 0.1f, $"{read[12]}");  // and front faces still occlude: the corner by the resting box
        foreach (var structure in (ReadOnlySpan<GpuAccelerationStructure>)[tlas, cubeBlas, quadBlas]) device.Destroy(structure);
        device.Native.WaitIdle();
        Assert.True(device.Native.Instance.ValidationErrors == 0, $"{device.Native.Instance.ValidationErrors} Vulkan validation errors (see the log)");
    }
}

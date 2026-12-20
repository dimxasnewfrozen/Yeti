using System.Runtime.InteropServices;
using SDL3;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M22 S1 (D-076; docs/design/advanced-visuals.md D3): the SDL3 device's compute, storage and indirect additions. Most
/// tests run on the fake SDL layer with no GPU (what is recorded and replayed); one dispatches on a real SDL_gpu device
/// and reads the buffer back, and is skipped where SDL can't create one (no Vulkan driver or display).
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class Sdl3ComputeDeviceTests
{
    // Writes buffer slot 2 and texture slot 0, reads buffer slot 1; one uniform.
    private const string Fill = """
        #version 450
        layout(local_size_x = 16) in;
        layout(std430, binding = 2) buffer Out { uint outValues[]; };
        layout(std430, binding = 1) readonly buffer In { uint inValues[]; };
        layout(rgba8, binding = 0) writeonly uniform image2D image;
        uniform int scale;
        void main()
        {
            uint i = gl_GlobalInvocationID.x;
            outValues[i] = inValues[i] * uint(scale);
            imageStore(image, ivec2(int(i), 0), vec4(1.0));
        }
        """;

    // Writes only buffer slot 0.
    private const string Count = """
        #version 450
        layout(local_size_x = 1) in;
        layout(std430, binding = 0) buffer Args { uint args[]; };
        void main() { args[0] = 3u; args[1] = 1u; args[2] = 0u; args[3] = 0u; }
        """;

    private const string StorageVertex = """
        #version 450
        layout(std430, binding = 3) readonly buffer Offsets { vec4 offsets[]; };
        in vec2 vertexPosition;
        void main() { gl_Position = vec4(vertexPosition, 0.0, 1.0) + offsets[0]; }
        """;

    private const string StorageFragment = """
        #version 450
        layout(std430, binding = 5) readonly buffer Colors { vec4 colors[]; };
        layout(std430, binding = 3) readonly buffer Offsets { vec4 offsets[]; };
        out vec4 finalColor;
        void main() { finalColor = colors[0] + offsets[1]; }
        """;

    private static readonly VertexLayout Positions = new(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));

    private static (Sdl3GpuDevice Device, FakeSdlGpu Api) Make()
    {
        var api = new FakeSdlGpu();
        return (new Sdl3GpuDevice(api, null, new DeviceOptions(ShaderCacheDirectory: "")), api);
    }

    private static GpuShader Compute(IGpuDevice device, string source)
    {
        var result = device.CreateComputeShader(new ComputeShaderDesc(ShaderPreprocessor.PrepareCompute(source, "", _ => null, device.Conventions), "test"));
        Assert.True(result.Ok, result.Log);
        return result.Shader;
    }

    private static GpuBuffer Storage(IGpuDevice device, int bytes, string name, BufferUsage extra = BufferUsage.None) =>
        device.CreateBuffer(new BufferDesc(bytes, BufferUsage.Storage | extra, Name: name));

    private static List<string> From(FakeSdlGpu api, params string[] kinds) =>
        api.Log.Select(l => l.Split(' ')[0]).Where(k => kinds.Contains(k)).ToList();

    [Fact]
    public void The_device_reports_compute_storage_indirect_and_3d_caps()
    {
        var (device, _) = Make();
        using (device)
        {
            var caps = device.Caps;
            Assert.True(caps.Compute && caps.StorageBuffers && caps.IndirectDraws && caps.Textures3D);
        }
    }

    [Fact]
    public void Storage_indirect_and_3d_resources_get_sdls_usage_flags_and_types()
    {
        var (device, api) = Make();
        using (device)
        {
            var storage = device.NativeOf(Storage(device, 64, "storage"));
            var indirect = device.NativeOf(device.CreateBuffer(new BufferDesc(16, BufferUsage.Indirect, Name: "args")));
            // Only what was asked for (SDL synchronizes a compute-written buffer for its first usage: vertex would win).
            Assert.Equal(SDL.GPUBufferUsageFlags.GraphicsStorageRead | SDL.GPUBufferUsageFlags.ComputeStorageRead | SDL.GPUBufferUsageFlags.ComputeStorageWrite,
                api.Buffers[storage].Usage);
            Assert.Equal(SDL.GPUBufferUsageFlags.Indirect, api.Buffers[indirect].Usage);
            var plain = device.NativeOf(device.CreateBuffer(new BufferDesc(16, BufferUsage.Vertex)));
            Assert.Equal(SDL.GPUBufferUsageFlags.Vertex | SDL.GPUBufferUsageFlags.Index, api.Buffers[plain].Usage);
            var particles = device.NativeOf(device.CreateBuffer(new BufferDesc(16, BufferUsage.Vertex | BufferUsage.Storage)));
            Assert.True((api.Buffers[particles].Usage & SDL.GPUBufferUsageFlags.Vertex) != 0);

            // SDL forbids SAMPLER with GRAPHICS_STORAGE_READ: a sampled storage texture is sampled in graphics stages.
            var both = device.NativeOf(device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.Storage)));
            Assert.Equal(SDL.GPUTextureUsageFlags.Sampler | SDL.GPUTextureUsageFlags.ComputeStorageRead | SDL.GPUTextureUsageFlags.ComputeStorageWrite, api.Textures[both].Usage);
            var only = device.NativeOf(device.CreateTexture(new TextureDesc(4, 4, TextureFormat.R32F, TextureUsage.Storage)));
            Assert.True((api.Textures[only].Usage & SDL.GPUTextureUsageFlags.GraphicsStorageRead) != 0);

            var volume = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.Storage, Depth: 8));
            var info = api.Textures[device.NativeOf(volume)];
            Assert.Equal(SDL.GPUTextureType.TextureType3D, info.Type);
            Assert.Equal(8u, info.LayerCountOrDepth);
            Assert.Throws<ArgumentException>(() => device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, TextureUsage.RenderTarget, Depth: 2)));
            api.Unsupported.Add(SDL.GPUTextureFormat.R8Unorm);
            Assert.Throws<NotSupportedException>(() => device.CreateTexture(new TextureDesc(4, 4, TextureFormat.R8, TextureUsage.Storage)));

            // A 3D upload names its slices.
            device.UploadTexture(volume, new TextureRegion(0, 0, 4, 4, Z: 2, Depth: 3), new byte[4 * 4 * 3 * 8]);
            Assert.Throws<ArgumentOutOfRangeException>(() => device.UploadTexture(volume, new TextureRegion(0, 0, 4, 4, Z: 6, Depth: 3), new byte[4 * 4 * 3 * 8]));
        }
    }

    [Fact]
    public void A_compute_shader_becomes_an_sdl_compute_pipeline_with_its_counts_and_workgroup_size()
    {
        var (device, api) = Make();
        using (device)
        {
            var shader = Compute(device, Fill);
            Assert.Equal((16, 1, 1), device.Reflect(shader).WorkgroupSize);
            Assert.Empty(api.ComputePipelines); // created with the pipeline, not the shader
            var pipeline = device.GetComputePipeline(new ComputePipelineDesc(shader));
            Assert.Equal(pipeline, device.GetComputePipeline(new ComputePipelineDesc(shader)));
            var (info, entry, code) = Assert.Single(api.ComputePipelines);
            Assert.Equal("main", entry);
            Assert.Equal(0x07230203u, BitConverter.ToUInt32(code, 0));
            Assert.Equal((0u, 1u, 1u, 1u, 1u), (info.NumReadonlyStorageTextures, info.NumReadonlyStorageBuffers, info.NumReadwriteStorageTextures,
                info.NumReadwriteStorageBuffers, info.NumUniformBuffers));
            Assert.Equal((16u, 1u, 1u), (info.ThreadcountX, info.ThreadcountY, info.ThreadcountZ));
            Assert.Throws<ArgumentException>(() => device.GetPipeline(new PipelineDesc(shader, Positions, Primitive.Triangles, BlendState.None,
                DepthState.None, CullMode.None, true, ColorMask.All, new TargetFormats(TextureFormat.Rgba8))));

            device.Destroy(shader);
            var cmd = device.BeginFrame(8, 8)!;
            device.EndFrame(cmd);
            Assert.Contains(api.Log, l => l.StartsWith("ReleaseComputePipeline", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void A_compute_pass_replays_with_its_writes_ordered_as_the_shader_declares_them_then_the_indirect_draw()
    {
        var (device, api) = Make();
        using (device)
        {
            var fill = device.GetComputePipeline(new ComputePipelineDesc(Compute(device, Fill)));
            var input = Storage(device, 64, "in");
            var output = Storage(device, 64, "out");
            var image = device.CreateTexture(new TextureDesc(16, 1, TextureFormat.Rgba8, TextureUsage.Storage, Name: "image"));
            var args = device.CreateBuffer(new BufferDesc(16, BufferUsage.Storage | BufferUsage.Indirect, Name: "args"));
            var count = device.GetComputePipeline(new ComputePipelineDesc(Compute(device, Count)));
            var draw = device.CreateShader(new ShaderDesc(ShaderPreprocessor.Prepare(StorageVertex, ShaderStage.Vertex, "", _ => null, device.Conventions),
                ShaderPreprocessor.Prepare(StorageFragment, ShaderStage.Fragment, "", _ => null, device.Conventions), "storage draw"));
            Assert.True(draw.Ok, draw.Log);
            var pipeline = device.GetPipeline(new PipelineDesc(draw.Shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None,
                true, ColorMask.All, new TargetFormats(TextureFormat.Rgba8)));
            var offsets = Storage(device, 32, "offsets");
            var colors = Storage(device, 16, "colors");
            var vertices = device.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex));
            var target = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
            Assert.Contains(api.Log, l => l.StartsWith("CreateShader Fragment", StringComparison.Ordinal) && l.Contains("storage=0/2 ", StringComparison.Ordinal));
            api.Log.Clear();

            var cmd = device.BeginFrame(8, 8)!;
            cmd.BeginComputePass([StorageBinding.Of(0, args), StorageBinding.Of(0, image), StorageBinding.Of(2, output)], "compute");
            cmd.BindComputePipeline(fill);
            cmd.BindStorage([StorageBinding.Of(1, input)]);
            cmd.Dispatch(4);
            cmd.Dispatch(4);            // same pipeline and bindings: nothing rebound
            cmd.BindComputePipeline(count);
            cmd.Dispatch(1);            // writes buffer slot 0 only: a second SDL compute pass
            cmd.EndComputePass();
            cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(target, LoadOp.Clear)));
            cmd.BindPipeline(pipeline);
            cmd.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 24)]);
            cmd.BindStorage([StorageBinding.Of(3, offsets), StorageBinding.Of(5, colors)]);
            cmd.DrawIndirect(new BufferSlice(args, 0, IndirectArgs.DrawBytes), 2);
            cmd.EndRenderPass();
            device.EndFrame(cmd);

            Assert.Equal(
            [
                "BeginComputePass", "BindComputePipeline", "BindComputeStorageBuffers", "Dispatch", "Dispatch", "EndComputePass",
                "BeginComputePass", "BindComputePipeline", "Dispatch", "EndComputePass",
                "BeginRenderPass", "BindVertexStorageBuffers", "BindFragmentStorageBuffers", "DrawIndirect", "EndRenderPass",
            ], From(api, "BeginComputePass", "EndComputePass", "BindComputePipeline", "BindComputeStorageBuffers", "Dispatch", "BeginRenderPass",
                "EndRenderPass", "BindVertexStorageBuffers", "BindFragmentStorageBuffers", "DrawIndirect"));
            var passes = api.Log.Where(l => l.StartsWith("BeginComputePass", StringComparison.Ordinal)).ToList();
            Assert.Equal($"BeginComputePass textures=[{device.NativeOf(image)}@0] buffers=[{device.NativeOf(output)}]", passes[0]);
            Assert.Equal($"BeginComputePass textures=[] buffers=[{device.NativeOf(args)}]", passes[1]);
            Assert.Contains($"BindComputeStorageBuffers {device.NativeOf(input)}", api.Log);
            // Vertex reads slot 3; fragment reads slots 3 and 5, in slot order.
            Assert.Contains($"BindVertexStorageBuffers {device.NativeOf(offsets)}", api.Log);
            Assert.Contains($"BindFragmentStorageBuffers {device.NativeOf(offsets)},{device.NativeOf(colors)}", api.Log);
            Assert.Contains($"DrawIndirect {device.NativeOf(args)}+0 x2", api.Log);
        }
    }

    [Fact]
    public void Compute_uniforms_are_pushed_once_per_change_before_the_dispatch()
    {
        var (device, api) = Make();
        using (device)
        {
            var shader = Compute(device, Fill);
            var fill = device.GetComputePipeline(new ComputePipelineDesc(shader));
            var image = device.CreateTexture(new TextureDesc(16, 1, TextureFormat.Rgba8, TextureUsage.Storage));
            var reflection = device.Reflect(shader);
            var block = new byte[reflection.BlockSize];
            api.Log.Clear();
            var cmd = device.BeginFrame(8, 8)!;
            cmd.BeginComputePass([StorageBinding.Of(0, image), StorageBinding.Of(2, Storage(device, 64, "out"))]);
            cmd.BindComputePipeline(fill);
            cmd.BindStorage([StorageBinding.Of(1, Storage(device, 64, "in"))]);
            for (var scale = 1; scale <= 2; scale++)
            {
                var w = new UniformWriter(shader, reflection, block);
                w.Set(reflection.Find("scale"), scale);
                cmd.PushUniforms(w.Done());
                cmd.Dispatch(1);
                cmd.Dispatch(1);
            }
            cmd.EndComputePass();
            device.EndFrame(cmd);
            Assert.Equal(["PushComputeUniforms", "Dispatch", "Dispatch", "PushComputeUniforms", "Dispatch", "Dispatch"], From(api, "PushComputeUniforms", "Dispatch"));
        }
    }

    [Fact]
    public void Misuse_throws_with_the_rule_it_breaks()
    {
        var (device, _) = Make();
        using (device)
        {
            var fill = device.GetComputePipeline(new ComputePipelineDesc(Compute(device, Fill)));
            var plain = device.CreateBuffer(new BufferDesc(64, BufferUsage.Vertex, Name: "plain"));
            var output = Storage(device, 64, "out");
            var input = Storage(device, 64, "in");
            var sampledStorage = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.Storage, Name: "both"));
            var target = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
            var cmd = device.BeginFrame(8, 8)!;

            Assert.Throws<InvalidOperationException>(() => cmd.Dispatch(1));                                  // outside a compute pass
            Assert.Throws<ArgumentException>(() => cmd.BeginComputePass([StorageBinding.Of(0, plain)]));       // no Storage usage
            cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(target)));
            Assert.Throws<InvalidOperationException>(() => cmd.BeginComputePass([]));                         // inside a render pass
            Assert.Throws<ArgumentException>(() => cmd.BindStorage([StorageBinding.Of(0, sampledStorage)]));  // sampled storage in graphics
            Assert.Throws<ArgumentException>(() => cmd.DrawIndirect(new BufferSlice(output, 0, 16)));         // no Indirect usage
            var transient = cmd.Transient(IndirectArgs.DrawBytes, BufferUsage.Indirect, out _);
            Assert.Throws<ArgumentException>(() => cmd.DrawIndirect(transient));                              // the ring isn't synchronized for it
            cmd.EndRenderPass();

            cmd.BeginComputePass([StorageBinding.Of(2, output)]);
            Assert.Throws<InvalidOperationException>(() => cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(target))));
            cmd.BindComputePipeline(fill);
            cmd.BindStorage([StorageBinding.Of(1, input)]);
            Assert.Throws<InvalidOperationException>(() => cmd.Dispatch(1));                                  // image slot 0 not declared
            Assert.Throws<InvalidOperationException>(() => cmd.Readback(target, _ => { }));                   // inside a compute pass
            cmd.EndComputePass();

            cmd.BeginComputePass([StorageBinding.Of(2, output), StorageBinding.Of(0, sampledStorage)]);
            cmd.BindComputePipeline(fill);
            cmd.BindStorage([StorageBinding.Of(1, output)]);
            Assert.Throws<InvalidOperationException>(() => cmd.Dispatch(1));                                  // written and read-only at once
            cmd.BindStorage([StorageBinding.Of(1, input)]);
            cmd.Dispatch(1);
            Assert.Throws<InvalidOperationException>(() => device.EndFrame(cmd));                              // inside a compute pass
            cmd.EndComputePass();
            device.EndFrame(cmd);
            Assert.Throws<ArgumentOutOfRangeException>(() => device.ReadBufferForTests(output, 0, 65));
        }
    }

    [Fact]
    public void ReadBufferForTests_downloads_the_range_and_waits_for_the_gpu()
    {
        var (device, api) = Make();
        using (device)
        {
            var buffer = Storage(device, 64, "values");
            api.BufferDownload = (region, bytes) =>
            {
                for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)(region.Offset + i);
            };
            api.Log.Clear();
            var bytes = device.ReadBufferForTests(buffer, 8, 4);
            Assert.Equal(new byte[] { 8, 9, 10, 11 }, bytes);
            Assert.Equal(["DownloadFromBuffer", "SubmitAndAcquireFence", "WaitForFence"], From(api, "DownloadFromBuffer", "SubmitAndAcquireFence", "WaitForFence"));
            Assert.Contains(api.Log, l => l.StartsWith("ReleaseTransfer", StringComparison.Ordinal));
            var cmd = device.BeginFrame(8, 8)!;
            Assert.Throws<InvalidOperationException>(() => device.ReadBufferForTests(buffer, 0, 4));
            device.EndFrame(cmd);
        }
    }

    /// <summary>
    /// A real dispatch: a compute shader fills a storage buffer from a read-only one and a uniform, and the buffer is read
    /// back. Runs wherever SDL can create a GPU device without a window (a Vulkan driver, lavapipe included, and a video
    /// driver: headless Linux uses SDL's offscreen one); skipped otherwise.
    /// </summary>
    [Fact]
    public void A_compute_dispatch_fills_a_storage_buffer_on_a_real_gpu()
    {
        if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("DISPLAY") == null && Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") == null
            && Environment.GetEnvironmentVariable("SDL_VIDEO_DRIVER") == null)
            SDL.SetHint(SDL.Hints.VideoDriver, "offscreen");
        Assert.SkipUnless(SDL.InitSubSystem(SDL.InitFlags.Video), "SDL3 has no video driver here: " + SDL.GetError());
        try
        {
            SdlGpu gpu;
            try
            {
                gpu = SdlGpu.Create(0, debug: true);
            }
            catch (InvalidOperationException e)
            {
                Assert.Skip("No SDL3 GPU device here: " + e.Message);
                return;
            }
            using var device = new Sdl3GpuDevice(gpu, null, new DeviceOptions(Debug: true, ShaderCacheDirectory: ""));
            var shader = Compute(device, Fill);
            var pipeline = device.GetComputePipeline(new ComputePipelineDesc(shader));
            var input = new uint[16];
            for (var i = 0; i < input.Length; i++) input[i] = (uint)(i + 1);
            var inBuffer = device.CreateBuffer(new BufferDesc(64, BufferUsage.Storage, Name: "in"), MemoryMarshal.AsBytes(input.AsSpan()));
            var outBuffer = Storage(device, 64, "out");
            var image = device.CreateTexture(new TextureDesc(16, 1, TextureFormat.Rgba8, TextureUsage.Storage, Name: "image"));
            var reflection = device.Reflect(shader);
            var block = new byte[reflection.BlockSize];

            var cmd = device.BeginFrame(8, 8)!;
            cmd.BeginComputePass([StorageBinding.Of(2, outBuffer), StorageBinding.Of(0, image)], "fill");
            cmd.BindComputePipeline(pipeline);
            cmd.BindStorage([StorageBinding.Of(1, inBuffer)]);
            var w = new UniformWriter(shader, reflection, block);
            w.Set(reflection.Find("scale"), 5);
            cmd.PushUniforms(w.Done());
            cmd.Dispatch(1);
            cmd.EndComputePass();
            device.EndFrame(cmd);

            var output = MemoryMarshal.Cast<byte, uint>(device.ReadBufferForTests(outBuffer, 0, 64)).ToArray();
            Assert.Equal(input.Select(v => v * 5), output);
        }
        finally
        {
            SDL.QuitSubSystem(SDL.InitFlags.Video);
        }
    }
}

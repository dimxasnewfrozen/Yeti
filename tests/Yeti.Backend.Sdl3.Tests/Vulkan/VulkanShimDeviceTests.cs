using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend.Vulkan;
using Yeti.Testing;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23 A3 (D-077): the v1 shim on a real GPU, without a window: the whole v1 device self-test (draws, uploads, clears,
/// MRT, compressed textures, compute, storage, indirect draws, 3D textures, readback), the window's back buffer with
/// MSAA read back top row first (A6b), v1 depth stored reverse-Z (A6b), a GLSL 330 user shader drawn upright on the window
/// with reverse-Z, GPU timestamps through the v1 contract, the persistent pipeline cache, and a steady
/// frame that allocates nothing (rule 7). Skipped where there is no Vulkan driver or no GPU meets the baseline. In the
/// SDL3 device collection, never beside another real device. With the validation layers installed (Debug), any
/// validation error fails the test.
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class VulkanShimDeviceTests
{
    private static readonly VertexLayout Positions = new(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));

    private const string FlatVertex = """
        #version 330
        in vec2 vertexPosition;
        uniform vec2 offset;
        void main() { gl_Position = vec4(vertexPosition + offset, 0.0, 1.0); }
        """;

    private const string FlatFragment = """
        #version 330
        uniform sampler2D texture0;
        uniform vec4 color;
        out vec4 finalColor;
        void main() { finalColor = color * texture(texture0, vec2(0.5)); }
        """;

    private const string Count = """
        #version 450
        layout(local_size_x = 16) in;
        layout(std430, binding = 0) buffer Values { uint values[]; };
        uniform int add;
        void main() { values[gl_GlobalInvocationID.x] += uint(add); }
        """;

    private static VulkanGpuDevice Make(string? pipelineCache = null)
    {
        VulkanDevice native;
        try
        {
            native = VulkanDevice.Create(new VulkanDeviceOptions { Debug = true, AppName = "Yeti tests", PipelineCacheFile = pipelineCache });
        }
        catch (VulkanUnsupportedException e)
        {
            Assert.Skip("No native Vulkan device here: " + e.Message);
            throw; // unreachable: Skip throws
        }
        return new VulkanGpuDevice(native, null, new DeviceOptions(Debug: true, ShaderCacheDirectory: ""));
    }

    private static void AssertNoValidationErrors(VulkanGpuDevice device) =>
        Assert.True(device.Native.Instance.ValidationErrors == 0, $"{device.Native.Instance.ValidationErrors} Vulkan validation errors (see the log)");

    private static GpuShader Flat(IGpuDevice device)
    {
        var shader = device.CreateShader(new ShaderDesc(
            ShaderPreprocessor.Prepare(FlatVertex, ShaderStage.Vertex, "", _ => null, device.Conventions),
            ShaderPreprocessor.Prepare(FlatFragment, ShaderStage.Fragment, "", _ => null, device.Conventions), "shim test"));
        Assert.True(shader.Ok, shader.Log);
        return shader.Shader;
    }

    [Fact]
    public void The_whole_v1_device_self_test_passes_on_the_native_device()
    {
        using var device = Make();
        Assert.Equal(GpuConventions.Native, device.Conventions); // M23 A6b: the window drawn like a target, reverse-Z
        Assert.True(device.Caps.Compute && device.Caps.StorageBuffers && device.Caps.IndirectDraws && device.Caps.Textures3D);

        var result = DeviceSelfTest.Run(device, 64, 64);

        Assert.True(result.Passed, result.Report);
        Assert.DoesNotContain("skipped", result.Report, StringComparison.Ordinal); // compute and every compressed format ran
        device.Native.WaitIdle();
        AssertNoValidationErrors(device);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void The_window_is_read_back_top_down_with_or_without_msaa(int samples)
    {
        using var device = Make();
        device.WindowlessMsaa = samples;
        var shader = Flat(device);
        var reflection = device.Reflect(shader);
        var pipeline = device.GetPipeline(new PipelineDesc(shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true,
            ColorMask.All, new TargetFormats(TextureFormat.Rgba8, Depth: TextureFormat.Depth24)));
        ImageData? image = null;
        var cmd = device.BeginFrame(64, 48)!;
        Assert.Equal(samples, device.BackBufferSamples);
        cmd.BeginRenderPass(RenderPassDesc.Swapchain(LoadOp.Clear, new Color(0, 0, 255, 255)));
        cmd.BindPipeline(pipeline);
        var slice = cmd.Transient(3 * 8, BufferUsage.Vertex, out var data);
        MemoryMarshal.Cast<byte, Vector2>(data)[0] = new Vector2(-1, -1); // the lower-left corner in NDC (GL: the bottom)
        MemoryMarshal.Cast<byte, Vector2>(data)[1] = new Vector2(0, -1);
        MemoryMarshal.Cast<byte, Vector2>(data)[2] = new Vector2(-1, 0);
        cmd.BindVertexBuffers(0, [slice]);
        cmd.BindTextures([new TextureBinding(0, device.White)]);
        Span<byte> block = stackalloc byte[reflection.BlockSize];
        var uniforms = new UniformWriter(shader, reflection, block);
        uniforms.Set(reflection.Find("offset"), Vector2.Zero);
        uniforms.Set(reflection.Find("color"), new Color(255, 0, 0, 255));
        cmd.PushUniforms(uniforms.Done());
        cmd.Draw(3);
        cmd.EndRenderPass();
        cmd.Readback(default, i => image = i);
        device.EndFrame(cmd);

        Assert.NotNull(image);
        Assert.Equal((64, 48), (image.Width, image.Height));
        // M23 A6b: the window is drawn like an off-screen target (the renderer flips its projection there), so NDC -1 lands
        // on row 0, the image's top, as it does in any off-screen target on GL and SDL3; the readback isn't flipped.
        Assert.Equal(new Color(255, 0, 0, 255), image.GetRgba8(2, 2));
        Assert.Equal(new Color(0, 0, 255, 255), image.GetRgba8(2, 45));
        Assert.Equal(new Color(0, 0, 255, 255), image.GetRgba8(60, 2));
        device.Destroy(shader);
        device.Native.WaitIdle();
        AssertNoValidationErrors(device);
    }

    // A GLSL 330 user surface shader as a game writes it (D-077 Q5: v1 user shaders keep working unchanged): raylib's
    // names, the mvp the renderer hands it, yeti_platform.glsl's helpers.
    private const string UserVertex = """
        #version 330
        in vec3 vertexPosition;
        uniform mat4 mvp;
        void main() { gl_Position = mvp * vec4(vertexPosition, 1.0); }
        """;

    private const string UserFragment = """
        #version 330
        #include "yeti_platform.glsl"
        uniform vec4 colDiffuse;
        out vec4 finalColor;
        void main() { finalColor = yetiFrontFacing() ? colDiffuse : vec4(1.0, 0.0, 1.0, 1.0); }
        """;

    [Fact]
    public void A_v1_user_shader_draws_upright_on_the_window_with_reverse_z_and_standard_depth_tests()
    {
        // M23 A6b: the renderer draws the window like an off-screen target (its projection flipped: y = 0, the top, at clip
        // -1); the device stores reverse-Z while v1 code keeps standard depth (clear 1, LessEqual), and depth readbacks
        // come back as standard depth.
        using var device = Make();
        var shader = device.CreateShader(new ShaderDesc(ShaderPreprocessor.Prepare(UserVertex, ShaderStage.Vertex, "", _ => null, device.Conventions),
            ShaderPreprocessor.Prepare(UserFragment, ShaderStage.Fragment, "", _ => null, device.Conventions), "user shader"));
        Assert.True(shader.Ok, shader.Log);
        var reflection = device.Reflect(shader.Shader);
        var layout = new VertexLayout(new VertexStream(12, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float3)));
        var formats = new TargetFormats(TextureFormat.Rgba8, Depth: TextureFormat.Depth24);
        var pipeline = device.GetPipeline(new PipelineDesc(shader.Shader, layout, Primitive.Triangles, BlendState.None, new DepthState(true, true, CompareOp.LessEqual),
            CullMode.Front, true, ColorMask.All, formats)); // the flipped projection reverses the winding: drawing flipped, 3D culls front faces
        var color = device.CreateTexture(new TextureDesc(64, 48, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "user target"));
        var depth = device.CreateTexture(new TextureDesc(64, 48, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "user depth"));
        // Pixels (y down from the top) and GL view depth to GL clip space, flipped as the renderer flips it: y = 0 at clip -1.
        var mvp = new Matrix4x4(2f / 64, 0, 0, -1, 0, 2f / 48, 0, -1, 0, 0, 1, 0, 0, 0, 0, 1); // rows as math writes them (raylib order)
        ImageData? window = null, target = null;
        var cmd = device.BeginFrame(64, 48)!;
        foreach (var pass in new[] { RenderPassDesc.Swapchain(LoadOp.Clear, new Color(0, 0, 255, 255)),
            new RenderPassDesc(1, new ColorAttachment(color, LoadOp.Clear, StoreOp.Store, new Color(0, 0, 255, 255)), new DepthAttachment(depth, LoadOp.Clear, ClearDepth: 1f)) })
        {
            cmd.BeginRenderPass(pass);
            cmd.BindPipeline(pipeline);
            // The near quad (GL z -0.5: standard depth 0.25) over the top-left quarter, then the far one (z 0.5: 0.75) over everything.
            Quad(cmd, reflection, shader.Shader, 0, 0, 32, 24, -0.5f, new Color(0, 255, 0, 255));
            Quad(cmd, reflection, shader.Shader, 0, 0, 64, 48, 0.5f, new Color(255, 0, 0, 255));
            cmd.EndRenderPass();
        }
        cmd.Readback(default, i => window = i);
        cmd.Readback(depth, i => target = i);
        device.EndFrame(cmd);

        Assert.NotNull(window);
        Assert.Equal(new Color(0, 255, 0, 255), window.GetRgba8(2, 2)); // the near quad, at the top-left: upright, and it won the depth test
        Assert.Equal(new Color(255, 0, 0, 255), window.GetRgba8(60, 45));
        Assert.Equal(new Color(255, 0, 0, 255), window.GetRgba8(2, 45));
        Assert.NotNull(target);
        Assert.Equal(0.25f, BitConverter.ToSingle(target.Pixels, (2 * 64 + 2) * 4), 3); // standard depth, though stored reversed
        Assert.Equal(0.75f, BitConverter.ToSingle(target.Pixels, (45 * 64 + 60) * 4), 3);
        device.Destroy(shader.Shader);
        device.Destroy(color);
        device.Destroy(depth);
        device.Native.WaitIdle();
        AssertNoValidationErrors(device);

        void Quad(ICommandList cmd, ShaderReflection reflection, GpuShader shader, float x, float y, float w, float h, float z, Color color)
        {
            var slice = cmd.Transient(6 * 12, BufferUsage.Vertex, out var data);
            var v = MemoryMarshal.Cast<byte, Vector3>(data);
            // Counter-clockwise in y-up pixels before the flip, as a mesh's front faces are.
            v[0] = new(x, y, z);
            v[1] = new(x, y + h, z);
            v[2] = new(x + w, y, z);
            v[3] = new(x + w, y, z);
            v[4] = new(x, y + h, z);
            v[5] = new(x + w, y + h, z);
            cmd.BindVertexBuffers(0, [slice]);
            Span<byte> block = stackalloc byte[reflection.BlockSize];
            var uniforms = new UniformWriter(shader, reflection, block);
            uniforms.Set(reflection.Find("mvp"), mvp);
            uniforms.Set(reflection.Find("colDiffuse"), color);
            uniforms.Set(reflection.Find("flipFacing"), 1); // the renderer's value where it draws flipped
            cmd.PushUniforms(uniforms.Done());
            cmd.Draw(6);
        }
    }

    private const string FragCoordFragment = """
        #version 330
        #include "yeti_platform.glsl"
        out vec4 finalColor;
        void main() { finalColor = yetiFragCoord().y < 12.0 ? vec4(1.0, 1.0, 0.0, 1.0) : vec4(0.0, 0.0, 0.0, 1.0); }
        """;

    [Fact]
    public void Yeti_frag_coord_counts_the_windows_rows_from_its_bottom_and_a_targets_from_row_zero()
    {
        // M23 A6b: the window is drawn like an off-screen target, so the device fills yetiFragCoordFlip to keep
        // yetiFragCoord's GL meaning there (lower-left origin); in an off-screen target it is gl_FragCoord, as on GL.
        using var device = Make();
        var shader = device.CreateShader(new ShaderDesc(ShaderPreprocessor.Prepare(FlatVertex, ShaderStage.Vertex, "", _ => null, device.Conventions),
            ShaderPreprocessor.Prepare(FragCoordFragment, ShaderStage.Fragment, "", _ => null, device.Conventions), "frag coord"));
        Assert.True(shader.Ok, shader.Log);
        var reflection = device.Reflect(shader.Shader);
        var pipeline = device.GetPipeline(new PipelineDesc(shader.Shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true,
            ColorMask.All, new TargetFormats(TextureFormat.Rgba8, Depth: TextureFormat.Depth24)));
        var target = device.CreateTexture(new TextureDesc(64, 48, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "frag coord target"));
        ImageData? window = null, image = null;
        var block = new byte[Math.Max(16, reflection.BlockSize)];
        var cmd = device.BeginFrame(64, 48)!;
        foreach (var pass in new[] { RenderPassDesc.Swapchain(LoadOp.Clear), new RenderPassDesc(1, new ColorAttachment(target, LoadOp.Clear)) })
        {
            cmd.BeginRenderPass(pass);
            cmd.BindPipeline(pipeline);
            var slice = cmd.Transient(3 * 8, BufferUsage.Vertex, out var data);
            var v = MemoryMarshal.Cast<byte, Vector2>(data);
            (v[0], v[1], v[2]) = (new Vector2(-1, -1), new Vector2(3, -1), new Vector2(-1, 3)); // the whole target
            cmd.BindVertexBuffers(0, [slice]);
            cmd.PushUniforms(new UniformWriter(shader.Shader, reflection, block).Done());
            cmd.Draw(3);
            cmd.EndRenderPass();
        }
        cmd.Readback(default, i => window = i);
        cmd.Readback(target, i => image = i);
        device.EndFrame(cmd);

        Assert.NotNull(window);
        Assert.NotNull(image);
        Assert.Equal(new Color(255, 255, 0, 255), window.GetRgba8(5, 45)); // the window's bottom rows, as on GL
        Assert.Equal(new Color(0, 0, 0, 255), window.GetRgba8(5, 2));
        Assert.Equal(new Color(255, 255, 0, 255), image.GetRgba8(5, 2)); // a target's row 0 (its top in a readback), as on GL
        Assert.Equal(new Color(0, 0, 0, 255), image.GetRgba8(5, 45));
        device.Destroy(shader.Shader);
        device.Destroy(target);
        device.Native.WaitIdle();
        AssertNoValidationErrors(device);
    }

    [Fact]
    public void Timestamps_through_the_v1_contract_come_back_in_a_later_frame_with_no_wait()
    {
        using var device = Make();
        if (!device.Caps.TimestampQueries) Assert.Skip($"{device.Name} has no GPU timestamps.");
        var cmd = device.BeginFrame(64, 64)!;
        var frame = device.Frame;
        cmd.Timestamp(4);
        cmd.BeginRenderPass(RenderPassDesc.Swapchain(LoadOp.Clear, new Color(1, 2, 3, 255)));
        cmd.EndRenderPass();
        cmd.Timestamp(5);
        device.EndFrame(cmd);

        GpuTimestamp? begin = null, end = null;
        for (var n = 0; n < FramePacing.FramesInFlight && end == null; n++)
        {
            var next = device.BeginFrame(64, 64)!;
            foreach (var t in device.CompletedTimestamps)
            {
                if (t.Frame != frame) continue;
                if (t.Query == 4) begin = t;
                if (t.Query == 5) end = t;
            }
            device.EndFrame(next);
        }
        Assert.NotNull(begin);
        Assert.NotNull(end);
        Assert.True(end.Value.Nanoseconds >= begin.Value.Nanoseconds);
        AssertNoValidationErrors(device);
    }

    [Fact]
    public void The_pipeline_cache_is_saved_for_this_gpu_and_loaded_again()
    {
        var folder = Path.Combine(Path.GetTempPath(), "yeti-shim-cache-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(folder, VulkanDeviceFactory.PipelineCacheFileName);
        try
        {
            using (var device = Make(file))
            {
                var shader = Flat(device);
                device.GetPipeline(new PipelineDesc(shader, Positions, Primitive.Triangles, BlendState.Alpha, DepthState.None, CullMode.None, true,
                    ColorMask.All, new TargetFormats(TextureFormat.Rgba8)));
            }
            Assert.True(File.Exists(file), "the cache was saved at disposal");
            var data = File.ReadAllBytes(file);
            using (var again = Make(file))
            {
                var header = PipelineCacheHeader.Of(again.Native.InstanceApi, again.Native.PhysicalDevice);
                Assert.True(PipelineCacheHeader.Matches(data, header), "the file starts with this GPU and driver's header");
                Assert.False(again.Native.PipelineCache.IsNull);
            }
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void A_steady_frame_of_passes_draws_uploads_and_compute_allocates_nothing()
    {
        using var device = Make();
        var shader = Flat(device);
        var reflection = device.Reflect(shader);
        var compute = device.CreateComputeShader(new ComputeShaderDesc(ShaderPreprocessor.PrepareCompute(Count, "", _ => null, device.Conventions), "shim count"));
        Assert.True(compute.Ok, compute.Log);
        var countPipeline = device.GetComputePipeline(new ComputePipelineDesc(compute.Shader));
        var values = device.CreateBuffer(new BufferDesc(64 * 4, BufferUsage.Storage, Name: "shim values"), new byte[64 * 4]);
        var target = device.CreateTexture(new TextureDesc(32, 32, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "shim target"));
        var depth = device.CreateTexture(new TextureDesc(32, 32, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "shim depth"));
        var vertices = device.CreateBuffer(new BufferDesc(3 * 8, BufferUsage.Vertex, Name: "shim vertices"));
        var pipeline = device.GetPipeline(new PipelineDesc(shader, Positions, Primitive.Triangles, BlendState.Alpha, DepthState.Default, CullMode.None, true,
            ColorMask.All, new TargetFormats(TextureFormat.Rgba8, Depth: TextureFormat.Depth24)));
        var windowPipeline = device.GetPipeline(new PipelineDesc(shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true,
            ColorMask.All, new TargetFormats(TextureFormat.Rgba8, Depth: TextureFormat.Depth24)));
        var linear = device.GetSampler(SamplerDesc.ClampedLinear);
        var block = new byte[Math.Max(16, reflection.BlockSize)];
        var computeBlock = new byte[Math.Max(16, compute.Reflection!.BlockSize)];
        var triangle = new byte[3 * 8];
        MemoryMarshal.Cast<byte, Vector2>(triangle.AsSpan())[1] = new Vector2(1, 0);
        MemoryMarshal.Cast<byte, Vector2>(triangle.AsSpan())[2] = new Vector2(0, 1);
        int offsetMember = reflection.Find("offset"), colorMember = reflection.Find("color"), addMember = compute.Reflection.Find("add");
        var writes = new[] { StorageBinding.Of(0, values) };
        var frameIndex = 0;

        void Frame()
        {
            var cmd = device.BeginFrame(64, 64)!;
            cmd.UpdateBuffer(vertices, 0, triangle);
            cmd.Timestamp(0);
            cmd.BeginComputePass(writes);
            cmd.BindComputePipeline(countPipeline);
            var c = new UniformWriter(compute.Shader, compute.Reflection, computeBlock);
            c.Set(addMember, 1);
            cmd.PushUniforms(c.Done());
            cmd.Dispatch(4);
            cmd.Dispatch(4);
            cmd.EndComputePass();
            cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(target, LoadOp.Clear, StoreOp.Store, new Color(0, 0, 0, 255)),
                new DepthAttachment(depth, LoadOp.Clear, StoreOp.Store, 1f)));
            cmd.BindPipeline(pipeline);
            cmd.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 3 * 8)]);
            cmd.BindTextures([new TextureBinding(0, device.White, linear)]);
            for (var i = 0; i < 8; i++)
            {
                var u = new UniformWriter(shader, reflection, block);
                u.Set(offsetMember, new Vector2(i * 0.01f, 0));
                u.Set(colorMember, new Color((byte)(i * 20 + frameIndex), 0, 0, 255));
                cmd.PushUniforms(u.Done());
                cmd.Draw(3);
            }
            cmd.ClearRect(new RectI(4, 4, 8, 8), new Color(0, 255, 0, 255), 1f);
            cmd.EndRenderPass();
            cmd.BeginRenderPass(RenderPassDesc.Swapchain(LoadOp.Clear, new Color(0, 0, 40, 255)));
            cmd.BindPipeline(windowPipeline);
            var slice = cmd.Transient(3 * 8, BufferUsage.Vertex, out var data);
            triangle.CopyTo(data);
            cmd.BindVertexBuffers(0, [slice]);
            cmd.BindTextures([new TextureBinding(0, target)]);
            cmd.Draw(3);
            cmd.EndRenderPass();
            cmd.Timestamp(1);
            device.EndFrame(cmd);
            frameIndex++;
        }
        Action run = () =>
        {
            for (var i = 0; i < 6; i++) Frame();
        };
        run(); // warm up: pipelines, pools and ring chunks
        run();
        Allocations.AssertNone(run);

        // The compute pass ran twice per frame, ordered (16 + 16 per frame on every element).
        var read = device.ReadBufferForTests(values, 0, 4);
        Assert.Equal((uint)(device.Frame * 2), MemoryMarshal.Read<uint>(read));
        device.Native.WaitIdle();
        AssertNoValidationErrors(device);
    }
}

using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend.Vulkan;
using Yeti.Graphics;
using Yeti.Testing;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23 A3 (D-077): the native GPU device's v1 contract on a real GPU, without a window: the device self-test (passes,
/// clears, uploads, MRT, compressed textures, unfed inputs, readback; with v2 twins of its programs since M23b B5c part 2),
/// the window's back buffer with MSAA read back top row first (A6b), standard depth stored reverse-Z in v1 passes (A6b),
/// <c>yetiFragCoord</c>'s rows on the window and in a target, GPU timestamps through the v1 contract, the persistent
/// pipeline cache, a steady frame that allocates nothing (rule 7), and (B5c part 2) a v1 program's draws and dispatches
/// skipped with one warning. Skipped where there is no Vulkan driver or no GPU meets the baseline. In the SDL3 device
/// collection, never beside another real device. With the validation layers installed (Debug), any validation error
/// fails the test.
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class VulkanGpuDeviceTests
{
    private static readonly VertexLayout Positions = new(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));

    // A v2 program (shader interface v2): words 0..3 the colour, 4..5 an offset, 6 the clip depth. In a v1 pass its Y-down
    // clip space lands on the rows a v1 program's GL clip space did (NDC -1 on row 0 of the target).
    private const string FlatVertex2 = """
        in vec2 vertexPosition;
        void main() { gl_Position = vec4(vertexPosition + vec2(yetiPushF32(4), yetiPushF32(5)), yetiPushF32(6), 1.0); }
        """;

    private const string FlatFragment2 = """
        out vec4 finalColor;
        void main() { finalColor = yetiPushVec4(0); }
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

    private static GpuShader Flat(VulkanGpuDevice device)
    {
        var shader = device.CreateShader2(new ShaderDesc2(FlatVertex2, FlatFragment2, "device test flat"));
        Assert.True(shader.Ok, shader.Log);
        return shader.Shader;
    }

    /// <summary>The flat program's values for the next draw, as push constants.</summary>
    private static void Push(ICommandList cmd, Color color, Vector2 offset = default, float depth = 0f)
    {
        Span<float> words = [color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f, offset.X, offset.Y, depth];
        ((ICommandListV2)cmd).PushConstants(MemoryMarshal.AsBytes(words), 0);
    }

    [Fact]
    public void The_device_self_test_passes_on_the_native_device_with_v2_twins_of_its_programs()
    {
        using var device = Make();
        Assert.Equal(GpuConventions.Native, device.Conventions); // M23 A6b: the window drawn like a target, reverse-Z
        Assert.True(device.Caps.Compute && device.Caps.StorageBuffers && device.Caps.IndirectDraws && device.Caps.Textures3D);

        var result = DeviceSelfTest.Run(device, 64, 64);

        Assert.True(result.Passed, result.Report);
        Assert.Contains("v2 twins", result.Report, StringComparison.Ordinal); // M23b B5c part 2: no v1 programs drawn natively
        Assert.Contains("compressed: a Bc7 block samples as its colour", result.Report, StringComparison.Ordinal);
        Assert.Contains("unfed inputs: an unfed vertexColor reads white", result.Report, StringComparison.Ordinal);
        Assert.Empty(device.SkippedPrograms);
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
        var pipeline = device.GetPipeline2(new PipelineDesc(shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true,
            ColorMask.All, new TargetFormats(TextureFormat.Rgba8, Depth: TextureFormat.Depth24)));
        ImageData? image = null;
        var cmd = device.BeginFrame(64, 48)!;
        Assert.Equal(samples, device.BackBufferSamples);
        cmd.BeginRenderPass(RenderPassDesc.Swapchain(LoadOp.Clear, new Color(0, 0, 255, 255)));
        cmd.BindPipeline(pipeline);
        var slice = cmd.Transient(3 * 8, BufferUsage.Vertex, out var data);
        MemoryMarshal.Cast<byte, Vector2>(data)[0] = new Vector2(-1, -1); // the corner at NDC -1: row 0, as v1 programs drew it
        MemoryMarshal.Cast<byte, Vector2>(data)[1] = new Vector2(0, -1);
        MemoryMarshal.Cast<byte, Vector2>(data)[2] = new Vector2(-1, 0);
        cmd.BindVertexBuffers(0, [slice]);
        Push(cmd, new Color(255, 0, 0, 255));
        cmd.Draw(3);
        cmd.EndRenderPass();
        cmd.Readback(default, i => image = i);
        device.EndFrame(cmd);

        Assert.NotNull(image);
        Assert.Equal((64, 48), (image.Width, image.Height));
        // M23 A6b: the window is drawn like an off-screen target (the renderer flips its projection there), so NDC -1 lands
        // on row 0, the image's top, as it does in any off-screen target; the readback isn't flipped.
        Assert.Equal(new Color(255, 0, 0, 255), image.GetRgba8(2, 2));
        Assert.Equal(new Color(0, 0, 255, 255), image.GetRgba8(2, 45));
        Assert.Equal(new Color(0, 0, 255, 255), image.GetRgba8(60, 2));
        Assert.Empty(device.SkippedPrograms);
        device.Destroy(shader);
        device.Native.WaitIdle();
        AssertNoValidationErrors(device);
    }

    [Fact]
    public void V1_passes_store_standard_depth_reverse_z_and_read_it_back_standard()
    {
        // M23 A6b/A6c: in a v1 pass (the window's or a target's) the device stores v1's standard depth reversed (clear 1
        // becomes 0), so a v2 program drawn there writes standard depth and tests it with the full tier's compare; depth
        // readbacks come back as standard depth.
        using var device = Make();
        var shader = Flat(device);
        var compare = GpuConventions2.Full.DepthCompare(CompareOp.LessEqual);
        Assert.Equal(CompareOp.GreaterEqual, compare);
        var pipeline = device.GetPipeline2(new PipelineDesc(shader, Positions, Primitive.Triangles, BlendState.None, new DepthState(true, true, compare),
            CullMode.None, true, ColorMask.All, new TargetFormats(TextureFormat.Rgba8, Depth: TextureFormat.Depth24)));
        var color = device.CreateTexture(new TextureDesc(64, 48, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "depth test target"));
        var depth = device.CreateTexture(new TextureDesc(64, 48, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "depth test depth"));
        ImageData? window = null, target = null, colors = null;
        var cmd = device.BeginFrame(64, 48)!;
        foreach (var pass in new[] { RenderPassDesc.Swapchain(LoadOp.Clear, new Color(0, 0, 255, 255)),
            new RenderPassDesc(1, new ColorAttachment(color, LoadOp.Clear, StoreOp.Store, new Color(0, 0, 255, 255)), new DepthAttachment(depth, LoadOp.Clear, ClearDepth: 1f)) })
        {
            cmd.BeginRenderPass(pass);
            cmd.BindPipeline(pipeline);
            // The near quad (standard depth 0.25) over the top-left quarter, then the far one (0.75) over everything.
            Quad(cmd, -1, -1, 1, 1, 0.25f, new Color(0, 255, 0, 255));
            Quad(cmd, -1, -1, 2, 2, 0.75f, new Color(255, 0, 0, 255));
            cmd.EndRenderPass();
        }
        cmd.Readback(default, i => window = i);
        cmd.Readback(depth, i => target = i);
        cmd.Readback(color, i => colors = i);
        device.EndFrame(cmd);

        Assert.NotNull(window);
        Assert.Equal(new Color(0, 255, 0, 255), window.GetRgba8(2, 2)); // the near quad, at the top-left, won the depth test
        Assert.Equal(new Color(255, 0, 0, 255), window.GetRgba8(60, 45));
        Assert.Equal(new Color(255, 0, 0, 255), window.GetRgba8(2, 45));
        Assert.Equal(window.Pixels, colors!.Pixels);
        Assert.NotNull(target);
        Assert.Equal(0.25f, BitConverter.ToSingle(target.Pixels, (2 * 64 + 2) * 4), 3); // standard depth, though stored reversed
        Assert.Equal(0.75f, BitConverter.ToSingle(target.Pixels, (45 * 64 + 60) * 4), 3);
        device.Destroy(shader);
        device.Destroy(color);
        device.Destroy(depth);
        device.Native.WaitIdle();
        AssertNoValidationErrors(device);

        static void Quad(ICommandList cmd, float x, float y, float w, float h, float z, Color color)
        {
            var slice = cmd.Transient(6 * 8, BufferUsage.Vertex, out var data);
            var v = MemoryMarshal.Cast<byte, Vector2>(data);
            (v[0], v[1], v[2], v[3], v[4], v[5]) = (new(x, y), new(x, y + h), new(x + w, y), new(x + w, y), new(x, y + h), new(x + w, y + h));
            cmd.BindVertexBuffers(0, [slice]);
            Push(cmd, color, default, z);
            cmd.Draw(6);
        }
    }

    private const string FragCoordScreen = """
        #version 330
        #include "yeti_platform.glsl"
        in vec2 fragTexCoord;
        uniform sampler2D texture0;
        out vec4 finalColor;
        void main() { finalColor = yetiFragCoord().y < 12.0 ? vec4(1.0, 1.0, 0.0, 1.0) : vec4(0.0, 0.0, 0.0, 1.0); }
        """;

    [Fact]
    public void Yeti_frag_coord_counts_the_windows_rows_from_its_bottom_and_a_targets_from_row_zero()
    {
        // M23 A6b: the window is drawn like an off-screen target, so yetiFragCoord keeps its GL meaning there (lower-left
        // origin) through the row flip the draw record carries (Batch2D's yetiFragCoordFlip for a user screen shader's
        // twin); in an off-screen target it is gl_FragCoord, as on GL.
        using var device = Make();
        GpuInterop.Attach(device);
        try
        {
            var program = ShaderLoader.CompileVariant(device, new ShaderAsset { Source = FragCoordScreen }, ShaderVariant.None, "", "frag coord", out var log)
                ?? throw new InvalidOperationException(log);
            Assert.NotNull(program.V2);
            var batch = new Batch2D(device);
            var target = device.CreateTexture(new TextureDesc(64, 48, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "frag coord target"));
            var images = NativeReference.Frame(device, _ =>
            {
                foreach (var surface in new[] { RenderSurface.Window(64, 48, 64, 48), RenderSurface.Target(target, default, 64, 48, 64, 48) })
                {
                    batch.Begin(Batch2D.ForSurface(surface.WithClear(new Color(255, 0, 255, 255))));
                    batch.SetShader(program);
                    batch.SetBlend(Batch2D.Blend.None);
                    Shapes2D.TexturePro(batch, new TextureView(device.White, 1, 1), new Rect(0, 0, 1, 1), new Rect(0, 0, 64, 48), Vector2.Zero, 0f, Color.White);
                    batch.End();
                }
            }, 64, 48, default, target);
            var (window, image) = (images[0], images[1]);
            Assert.True(batch.V2DrawCalls >= 2);
            Assert.Equal(new Color(255, 255, 0, 255), window.GetRgba8(5, 45)); // the window's bottom rows, as on GL
            Assert.Equal(new Color(0, 0, 0, 255), window.GetRgba8(5, 2));
            Assert.Equal(new Color(255, 255, 0, 255), image.GetRgba8(5, 2)); // a target's row 0 (its top in a readback), as on GL
            Assert.Equal(new Color(0, 0, 0, 255), image.GetRgba8(5, 45));
            NativeReference.Clean(device);
        }
        finally
        {
            GpuInterop.Detach(device);
        }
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
        var folder = Path.Combine(Path.GetTempPath(), "yeti-device-cache-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(folder, VulkanDeviceFactory.PipelineCacheFileName);
        try
        {
            using (var device = Make(file))
            {
                var shader = Flat(device);
                device.GetPipeline2(new PipelineDesc(shader, Positions, Primitive.Triangles, BlendState.Alpha, DepthState.None, CullMode.None, true,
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
    public void A_steady_frame_of_passes_draws_and_uploads_allocates_nothing()
    {
        using var device = Make();
        var shader = Flat(device);
        var target = device.CreateTexture(new TextureDesc(32, 32, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "steady target"));
        var depth = device.CreateTexture(new TextureDesc(32, 32, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "steady depth"));
        var vertices = device.CreateBuffer(new BufferDesc(3 * 8, BufferUsage.Vertex, Name: "steady vertices"));
        var pipeline = device.GetPipeline2(new PipelineDesc(shader, Positions, Primitive.Triangles, BlendState.Alpha, DepthState.Default with
        {
            Compare = GpuConventions2.Full.DepthCompare(DepthState.Default.Compare),
        }, CullMode.None, true, ColorMask.All, new TargetFormats(TextureFormat.Rgba8, Depth: TextureFormat.Depth24)));
        var windowPipeline = device.GetPipeline2(new PipelineDesc(shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true,
            ColorMask.All, new TargetFormats(TextureFormat.Rgba8, Depth: TextureFormat.Depth24)));
        var triangle = new byte[3 * 8];
        MemoryMarshal.Cast<byte, Vector2>(triangle.AsSpan())[1] = new Vector2(1, 0);
        MemoryMarshal.Cast<byte, Vector2>(triangle.AsSpan())[2] = new Vector2(0, 1);
        var frameIndex = 0;

        void Frame()
        {
            var cmd = device.BeginFrame(64, 64)!;
            cmd.UpdateBuffer(vertices, 0, triangle);
            cmd.Timestamp(0);
            cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(target, LoadOp.Clear, StoreOp.Store, new Color(0, 0, 0, 255)),
                new DepthAttachment(depth, LoadOp.Clear, StoreOp.Store, 1f)));
            cmd.BindPipeline(pipeline);
            cmd.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 3 * 8)]);
            for (var i = 0; i < 8; i++)
            {
                Push(cmd, new Color((byte)(i * 20 + frameIndex), 0, 0, 255), new Vector2(i * 0.01f, 0));
                cmd.Draw(3);
            }
            cmd.ClearRect(new RectI(4, 4, 8, 8), new Color(0, 255, 0, 255), 1f);
            cmd.EndRenderPass();
            cmd.BeginRenderPass(RenderPassDesc.Swapchain(LoadOp.Clear, new Color(0, 0, 40, 255)));
            cmd.BindPipeline(windowPipeline);
            var slice = cmd.Transient(3 * 8, BufferUsage.Vertex, out var data);
            triangle.CopyTo(data);
            cmd.BindVertexBuffers(0, [slice]);
            Push(cmd, Color.White);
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
        run(); // warm up: pipelines and ring chunks
        run();
        Allocations.AssertNone(run);
        device.Native.WaitIdle();
        AssertNoValidationErrors(device);
    }

    [Fact]
    public void A_v1_programs_draws_and_dispatches_are_skipped_with_one_warning_naming_it()
    {
        // M23b B5c part 2: the native device has no v1 drawing path. A v1 program still compiles (its reflection is what the
        // twins copy from), but its draws and dispatches record nothing, and the device says so once per program.
        using var device = Make();
        var warnings = new List<string>();
        device.Warning = warnings.Add;
        var v1 = device.CreateShader(new ShaderDesc(
            ShaderPreprocessor.Prepare("#version 330\nin vec2 vertexPosition;\nuniform vec2 offset;\nvoid main() { gl_Position = vec4(vertexPosition + offset, 0.0, 1.0); }\n",
                ShaderStage.Vertex, "", _ => null, device.Conventions),
            ShaderPreprocessor.Prepare("#version 330\nuniform vec4 color;\nout vec4 finalColor;\nvoid main() { finalColor = color; }\n", ShaderStage.Fragment, "", _ => null,
                device.Conventions), "an old program"));
        Assert.True(v1.Ok, v1.Log);
        Assert.True(v1.Reflection!.Find("color") >= 0 && v1.Reflection.Find("offset") >= 0, "the reflection is there");
        var compute = device.CreateComputeShader(new ComputeShaderDesc(ShaderPreprocessor.PrepareCompute(
            "#version 450\nlayout(local_size_x = 16) in;\nlayout(std430, binding = 0) buffer Values { uint values[]; };\nvoid main() { values[gl_GlobalInvocationID.x] = 7u; }\n",
            "", _ => null, device.Conventions), "an old kernel"));
        Assert.True(compute.Ok, compute.Log);
        var pipeline = device.GetPipeline(new PipelineDesc(v1.Shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true,
            ColorMask.All, new TargetFormats(TextureFormat.Rgba8)));
        var computePipeline = device.GetComputePipeline(new ComputePipelineDesc(compute.Shader));
        var values = device.CreateBuffer(new BufferDesc(64, BufferUsage.Storage, Name: "untouched values"), new byte[64]);
        var target = device.CreateTexture(new TextureDesc(16, 16, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "untouched target"));
        ImageData? image = null;
        for (var frame = 0; frame < 2; frame++)
        {
            var cmd = device.BeginFrame(16, 16)!;
            cmd.BeginComputePass([StorageBinding.Of(0, values)]);
            cmd.BindComputePipeline(computePipeline);
            cmd.Dispatch(1);
            cmd.EndComputePass();
            cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(target, LoadOp.Clear, StoreOp.Store, new Color(0, 0, 255, 255))));
            cmd.BindPipeline(pipeline);
            var slice = cmd.Transient(3 * 8, BufferUsage.Vertex, out var data);
            var v = MemoryMarshal.Cast<byte, Vector2>(data);
            (v[0], v[1], v[2]) = (new Vector2(-1, -1), new Vector2(3, -1), new Vector2(-1, 3));
            cmd.BindVertexBuffers(0, [slice]);
            cmd.BindTextures([new TextureBinding(0, device.White)]); // checked, then ignored
            cmd.Draw(3);
            cmd.EndRenderPass();
            cmd.Readback(target, i => image = i);
            device.EndFrame(cmd);
        }
        Assert.NotNull(image);
        Assert.Equal(new Color(0, 0, 255, 255), image.GetRgba8(8, 8)); // the clear ran, the draw didn't
        Assert.All(device.ReadBufferForTests(values, 0, 64), b => Assert.Equal(0, b));
        Assert.Equal(["an old kernel", "an old program"], device.SkippedPrograms);
        Assert.Equal(2, warnings.Count); // once per program, not per draw
        Assert.Contains(warnings, w => w.Contains("'an old program'", StringComparison.Ordinal) && w.Contains("docs/guides/shader-migration.md", StringComparison.Ordinal));
        device.Native.WaitIdle();
        AssertNoValidationErrors(device);
    }
}

using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend.Vulkan;
using Yeti.Testing;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23 A5 (D-077): the bindless heap and shader interface v2 on the native device (the full tier), on a real GPU without
/// a window: the whole bindless self-test (non-uniform heap indexing over 16 textures in one draw, push constants, the
/// frame constants with reverse-Z and an infinite far plane, a heap kernel, a buffer read through its address, slot reuse
/// after the timeline); the heap's capacity and placeholders; slots of destroyed buffers and textures held while frames
/// may read them; v2 culling (Vulkan's counter-clockwise is the screen's); misuse refused (a v2 program in a v1 pass, a
/// v1 pipeline call for a v2 program); a steady v2 frame that allocates nothing. With the validation layers installed
/// (Debug), synchronization validation is on and any validation error fails. Skipped where no GPU meets the native
/// baseline. In the SDL3 device collection (serial).
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class VulkanBindlessDeviceTests
{
    private static readonly VertexLayout Positions = new(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));

    private const string FlatVertex = """
        in vec2 vertexPosition;
        void main() { gl_Position = vec4(vertexPosition, 0.5, 1.0); }
        """;

    private const string PushFragment = """
        out vec4 finalColor;
        void main() { finalColor = yetiPushVec4(0); }
        """;

    private static VulkanGpuDevice Make(DeviceOptions options = default)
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
        return new VulkanGpuDevice(native, null, options with { Debug = true, ShaderCacheDirectory = "" });
    }

    private static void AssertNoValidationErrors(VulkanGpuDevice device)
    {
        device.Native.WaitIdle();
        Assert.True(device.Native.Instance.ValidationErrors == 0, $"{device.Native.Instance.ValidationErrors} Vulkan validation errors (see the log)");
    }

    private static void Frames(VulkanGpuDevice device, int count)
    {
        for (var i = 0; i < count; i++) device.EndFrame(device.BeginFrame(64, 64)!);
    }

    [Fact]
    public void The_bindless_self_test_passes_at_the_full_tier()
    {
        using var device = Make();
        Assert.True(device.Caps2.Has(GpuFeatures2.Bindless | GpuFeatures2.DeviceAddress));
        Assert.Equal(device.Heap.Capacity.Textures, device.Caps2.HeapTextures);

        var result = BindlessSelfTest.Execute(device, 64, 64);

        Assert.True(result.Passed, result.Report);
        Assert.DoesNotContain("skipped", result.Report, StringComparison.Ordinal);
        Assert.Contains("16 heap textures by non-uniform index", result.Report, StringComparison.Ordinal);
        AssertNoValidationErrors(device);
    }

    [Fact]
    public void The_heap_is_sized_from_the_options_and_slot_zero_holds_the_placeholders()
    {
        using var device = Make(new DeviceOptions(HeapTextures: 64, HeapBuffers: 16, HeapSamplers: 8));

        Assert.Equal(new HeapCapacity(64, 8, 16), device.Heap.Capacity);
        Assert.Equal(new HeapIndex(0), device.HeapIndexOf(device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, TextureUsage.RenderTarget))));
        var sampled = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8));
        Assert.True(device.HeapIndexOf(sampled).Value > 0); // slot 0 is the white placeholder
        Assert.False(device.HeapIndexOf(device.CreateBuffer(new BufferDesc(16, BufferUsage.Vertex))).IsValid); // only storage buffers
        var storage = device.CreateBuffer(new BufferDesc(16, BufferUsage.Storage));
        Assert.True(device.HeapIndexOf(storage).Value > 0);
        Assert.NotEqual(0UL, device.DeviceAddressOf(storage));
        Assert.True(device.HeapIndexOf(device.GetSampler(new SamplerDesc(Filter.Linear, Filter.Linear))).Value > 0);
        AssertNoValidationErrors(device);
    }

    [Fact]
    public void A_full_heap_gives_no_index_and_warns_once()
    {
        using var device = Make(new DeviceOptions(HeapTextures: 8));
        var warnings = new List<string>();
        device.Warning = warnings.Add;
        var live = device.Heap.Textures.LiveCount;
        var free = device.Heap.Textures.FreeCount;

        for (var i = 0; i < free + 2; i++) device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba8));

        Assert.Equal(live + free, device.Heap.Textures.LiveCount);
        Assert.Single(warnings, w => w.Contains("bindless heap is full", StringComparison.Ordinal));
        Assert.Equal(new HeapIndex(0), device.HeapIndexOf(device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba8)))); // the placeholder
        AssertNoValidationErrors(device);
    }

    [Fact]
    public void Destroyed_textures_and_buffers_keep_their_slots_until_the_timeline_passes_their_frame()
    {
        using var device = Make();
        var texture = device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba8));
        var buffer = device.CreateBuffer(new BufferDesc(64, BufferUsage.Storage));
        var (textureSlot, bufferSlot) = (device.HeapIndexOf(texture), device.HeapIndexOf(buffer));
        var cmd = device.BeginFrame(64, 64)!;
        device.Destroy(texture); // inside the frame that may still read them
        device.Destroy(buffer);
        device.EndFrame(cmd);

        Assert.Equal(1, device.Heap.Textures.PendingCount);
        Assert.Equal(1, device.Heap.Buffers.PendingCount);
        Assert.False(device.Heap.Textures.IsLive(textureSlot));
        Assert.NotEqual(textureSlot, device.HeapIndexOf(device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba8))));

        Frames(device, device.Caps2.FramesInFlight + 1);

        Assert.Equal(0, device.Heap.Textures.PendingCount);
        Assert.Equal(textureSlot, device.HeapIndexOf(device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba8))));
        Assert.Equal(bufferSlot, device.HeapIndexOf(device.CreateBuffer(new BufferDesc(64, BufferUsage.Storage))));
        AssertNoValidationErrors(device);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_v2_program_draws_y_down_and_culls_by_the_screens_winding(bool clockwise)
    {
        using var device = Make();
        var shader = device.CreateShader2(new ShaderDesc2(FlatVertex, PushFragment, "cull"));
        Assert.True(shader.Ok, shader.Log);
        var pipeline = device.GetPipeline2(new PipelineDesc(shader.Shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.Back, true,
            ColorMask.All, new TargetFormats(TextureFormat.Rgba8)));
        var result = device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
        var g = new RenderGraph();
        var output = g.Import(result, device.Describe(result));
        g.AddRenderPass("upper left", (ctx, _) =>
        {
            var e = ctx.Encoder;
            var slice = e.Transient(24, BufferUsage.Vertex, out var data);
            var v = MemoryMarshal.Cast<byte, Vector2>(data);
            // v2 clip space is Y-down: (-1,-1) is the top-left. Top-left, bottom-left, top-right is counter-clockwise on screen.
            (v[0], v[1], v[2]) = clockwise ? (new Vector2(-1, -1), new Vector2(0, -1), new Vector2(-1, 0)) : (new Vector2(-1, -1), new Vector2(-1, 0), new Vector2(0, -1));
            var red = new Vector4(1, 0, 0, 1);
            e.PushConstants(MemoryMarshal.AsBytes(new ReadOnlySpan<Vector4>(in red)));
            e.BindPipeline(pipeline);
            e.BindVertexBuffers(0, [slice]);
            e.Draw(3);
        }).Color(output, LoadOp.Clear, StoreOp.Store, new Color(0, 0, 255, 255));
        Assert.True(g.Compile(device.Caps2));
        ImageData? image = null;
        var cmd = device.BeginFrame(64, 64)!;
        g.Execute(device);
        cmd.Readback(result, i => image = i);
        device.EndFrame(cmd);

        Assert.NotNull(image);
        Assert.Equal(clockwise ? new Color(0, 0, 255, 255) : new Color(255, 0, 0, 255), image.GetRgba8(2, 2)); // memory row 2: the top
        Assert.Equal(new Color(0, 0, 255, 255), image.GetRgba8(2, 61));
        AssertNoValidationErrors(device);
    }

    [Fact]
    public void V2_programs_are_refused_where_v1_is_expected()
    {
        using var device = Make();
        var shader = device.CreateShader2(new ShaderDesc2(FlatVertex, PushFragment, "misuse"));
        Assert.True(shader.Ok, shader.Log);
        var desc = new PipelineDesc(shader.Shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true, ColorMask.All,
            new TargetFormats(TextureFormat.Rgba8));
        Assert.Throws<ArgumentException>(() => device.GetPipeline(desc));
        var pipeline = device.GetPipeline2(desc);
        var target = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
        var vertices = device.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex), new byte[24]);
        var cmd = device.BeginFrame(64, 64)!;
        cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(target, LoadOp.Clear, StoreOp.Store, default)));
        cmd.BindPipeline(pipeline);
        cmd.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 24)]);
        var refused = Assert.Throws<InvalidOperationException>(() => cmd.Draw(3));
        Assert.Contains("v1 render pass", refused.Message, StringComparison.Ordinal);
        cmd.EndRenderPass();
        device.EndFrame(cmd);
        AssertNoValidationErrors(device);
    }

    private sealed class SteadyState
    {
        public GpuPipeline Pipeline;
        public GpuBuffer Vertices;
        public GpuTexture Texture;
        public HeapUse[] Uses = [];
        public uint Index;
    }

    private static readonly Action<GraphContext, object?> SteadyDraw = static (ctx, state) =>
    {
        var s = (SteadyState)state!;
        var e = ctx.Encoder;
        e.UseHeap(s.Uses);
        e.PushConstants(MemoryMarshal.AsBytes(new ReadOnlySpan<uint>(in s.Index)));
        e.SetFrameConstants(default);
        e.BindPipeline(s.Pipeline);
        e.BindVertexBuffers(0, [new BufferSlice(s.Vertices, 0, 24)]);
        e.Draw(3);
    };

    [Fact]
    public void A_steady_v2_frame_allocates_nothing()
    {
        using var device = Make();
        var shader = device.CreateShader2(new ShaderDesc2(FlatVertex, "out vec4 finalColor;\nvoid main() { finalColor = yetiTexelFetch(yetiPushU32(0), ivec2(0), 0) * yetiViewport.x; }", "steady"));
        Assert.True(shader.Ok, shader.Log);
        var texture = device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba8));
        var state = new SteadyState
        {
            Pipeline = device.GetPipeline2(new PipelineDesc(shader.Shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true,
                ColorMask.All, new TargetFormats(TextureFormat.Rgba8))),
            Vertices = device.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex), MemoryMarshal.AsBytes((ReadOnlySpan<Vector2>)[new(-1, -1), new(3, -1), new(-1, 3)])),
            Texture = texture,
            Uses = [HeapUse.Sampled(texture)],
            Index = device.HeapIndexOf(texture).Value,
        };
        var g = new RenderGraph();
        void Frame()
        {
            g.Reset();
            var scene = g.CreateTexture(new TextureDesc(64, 64, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene"));
            g.AddRenderPass("v2 draw", SteadyDraw, state).Color(scene, LoadOp.Clear).NeverCull();
            g.Compile(device.Caps2);
            var cmd = device.BeginFrame(64, 64)!;
            g.Execute(device);
            device.EndFrame(cmd);
        }
        Action run = () =>
        {
            for (var i = 0; i < 6; i++) Frame();
        };
        run(); // warm up: the pool, the pipeline, ring chunks
        run();
        Allocations.AssertNone(run);
        Assert.Empty(g.Errors);
        AssertNoValidationErrors(device);
    }
}

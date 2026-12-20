using System.Numerics;
using System.Runtime.InteropServices;
using SDL3;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M20 G1 (D-074 addendum; docs/design/sdl3-backend.md 2.3, 2.4): the SDL3 device's recording and replay on a fake SDL
/// layer, with no GPU: uploads hoisted into the leading copy pass, copies and readbacks in place, readbacks delivered at
/// EndFrame, clear folding, the stale-handle policy, the defaults stream, load batches and deferred destruction.
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class Sdl3GpuDeviceTests
{
    private const string Vertex = """
        #version 330
        in vec2 vertexPosition;
        in vec4 vertexColor;
        uniform vec2 offset;
        out vec4 tint;
        void main() { tint = vertexColor; gl_Position = vec4(vertexPosition + offset, 0.0, 1.0); }
        """;

    private const string Fragment = """
        #version 330
        in vec4 tint;
        uniform sampler2D texture0;
        uniform vec4 color;
        out vec4 finalColor;
        void main() { finalColor = texture(texture0, vec2(0.5)) * color * tint; }
        """;

    private static readonly VertexLayout Positions = new(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));

    private static (Sdl3GpuDevice Device, FakeSdlGpu Api) Make()
    {
        var api = new FakeSdlGpu();
        return (new Sdl3GpuDevice(api, null, new DeviceOptions(ShaderCacheDirectory: "")), api);
    }

    private static GpuShader Shader(Sdl3GpuDevice device)
    {
        var c = device.Conventions;
        var result = device.CreateShader(new ShaderDesc(ShaderPreprocessor.Prepare(Vertex, ShaderStage.Vertex, "", _ => null, c),
            ShaderPreprocessor.Prepare(Fragment, ShaderStage.Fragment, "", _ => null, c), "test"));
        Assert.True(result.Ok, result.Log);
        return result.Shader;
    }

    private static GpuPipeline Pipeline(Sdl3GpuDevice device, GpuShader shader, VertexLayout? layout = null) =>
        device.GetPipeline(new PipelineDesc(shader, layout ?? Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true,
            ColorMask.All, new TargetFormats(TextureFormat.Rgba8)));

    private static GpuTexture Target(Sdl3GpuDevice device) =>
        device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));

    private static RenderPassDesc Pass(GpuTexture target, LoadOp load = LoadOp.Load) => new(1, new ColorAttachment(target, load, StoreOp.Store, new Color(0, 0, 255, 255)));

    private static void Push(ICommandList cmd, Sdl3GpuDevice device, GpuShader shader)
    {
        var reflection = device.Reflect(shader);
        var block = new byte[reflection.BlockSize];
        var w = new UniformWriter(shader, reflection, block);
        w.Set(reflection.Find("color"), new Color(255, 0, 0, 255));
        cmd.PushUniforms(w.Done());
    }

    /// <summary>The kinds of the logged calls that matter for ordering, from the frame's command buffer on.</summary>
    private static List<string> Kinds(FakeSdlGpu api, params string[] kinds) =>
        api.Log.Select(l => l.Split(' ')[0]).Where(k => kinds.Contains(k)).ToList();

    [Fact]
    public void A_copy_that_would_resolve_multisampling_is_refused_with_the_way_to_do_it()
    {
        var (device, _) = Make();
        using (device)
        {
            var msaa = device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Rgba8, TextureUsage.RenderTarget, SampleCount: 4));
            var single = Target(device);
            var cmd = device.BeginFrame(64, 64)!;
            var e = Assert.Throws<ArgumentException>(() => cmd.CopyTexture(new TextureCopy(msaa, single, new RectI(0, 0, 64, 64))));
            Assert.Contains("StoreOp.Resolve", e.Message, StringComparison.Ordinal);
            device.EndFrame(cmd);
        }
    }

    [Fact]
    public void A_frame_that_fails_mid_replay_cancels_its_command_buffer_and_a_failed_load_batch_says_so()
    {
        var (device, api) = Make();
        using (device)
        {
            var warnings = new List<string>();
            device.Warning = warnings.Add;
            var buffer = device.CreateBuffer(new BufferDesc(64, BufferUsage.Vertex));
            var cmd = device.BeginFrame(64, 64)!;
            cmd.UpdateBuffer(buffer, 0, new byte[16]); // needs the frame's staging buffer
            api.FailTransfers = true;
            Assert.Throws<InvalidOperationException>(() => device.EndFrame(cmd));
            var acquired = api.Log.Last(l => l.StartsWith("CreateCommandBuffer", StringComparison.Ordinal)).Split(' ')[1];
            Assert.Contains($"Cancel {acquired}", api.Log);
            Assert.DoesNotContain($"Submit {acquired}", api.Log);

            // The device still works: the next frame begins and ends.
            api.FailTransfers = false;
            device.EndFrame(device.BeginFrame(64, 64)!);

            // A load-time batch that can't get its staging buffer is reported, not dropped silently.
            device.UploadBuffer(buffer, 0, new byte[16]);
            api.FailTransfers = true;
            Assert.Throws<InvalidOperationException>(() => device.BeginFrame(64, 64));
            Assert.Contains(warnings, w => w.Contains("load-time upload(s)", StringComparison.Ordinal) && w.Contains("dropped", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void A_cache_entry_SDL_rejects_is_deleted_and_compiled_again_once()
    {
        var dir = Path.Combine(Path.GetTempPath(), "yeti-sdl3-reject-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = new DeviceOptions(ShaderCacheDirectory: dir);
            using (var first = new Sdl3GpuDevice(new FakeSdlGpu(), null, options)) Shader(first); // compiled, written to the cache
            var file = Assert.Single(Directory.GetFiles(dir));
            var written = File.GetLastWriteTimeUtc(file);

            var api = new FakeSdlGpu { RejectShaders = 1 }; // SDL refuses the cache's SPIR-V once
            using var device = new Sdl3GpuDevice(api, null, options);
            var warnings = new List<string>();
            device.Warning = warnings.Add;
            Shader(device);
            Assert.Contains(warnings, w => w.Contains("rejected the shader cache's copy", StringComparison.Ordinal));
            Assert.Single(api.Log, l => l.StartsWith("RejectShader", StringComparison.Ordinal));
            Assert.True(File.Exists(file)); // rewritten by the recompile
            Assert.True(File.GetLastWriteTimeUtc(file) >= written);

            // Compiled programs SDL rejects aren't retried: the error is reported.
            var refusing = new FakeSdlGpu { RejectShaders = 10 };
            using var none = new Sdl3GpuDevice(refusing, null, new DeviceOptions(ShaderCacheDirectory: ""));
            var c = none.Conventions;
            var result = none.CreateShader(new ShaderDesc(ShaderPreprocessor.Prepare(Vertex, ShaderStage.Vertex, "", _ => null, c),
                ShaderPreprocessor.Prepare(Fragment, ShaderStage.Fragment, "", _ => null, c), "test"));
            Assert.False(result.Ok);
            Assert.Contains("SDL3 rejected the compiled SPIR-V", result.Log, StringComparison.Ordinal);
            Assert.Equal(1, refusing.Log.Count(l => l.StartsWith("RejectShader", StringComparison.Ordinal)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Uploads_are_hoisted_into_one_leading_copy_pass_while_copies_and_readbacks_stay_in_place()
    {
        var (device, api) = Make();
        var shader = Shader(device);
        var pipeline = Pipeline(device, shader);
        var target = Target(device);
        var copy = Target(device);
        var late = device.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex));
        var texture = device.CreateTexture(new TextureDesc(2, 2, TextureFormat.Rgba8));
        var vertices = device.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex), MemoryMarshal.AsBytes<Vector2>([new(-1, -1), new(1, -1), new(-1, 1)]));

        var cmd = device.BeginFrame(64, 64)!;
        api.Log.Clear();
        cmd.BeginRenderPass(Pass(target, LoadOp.Clear));
        cmd.BindPipeline(pipeline);
        cmd.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 24)]);
        Push(cmd, device, shader);
        cmd.Draw(3);
        cmd.EndRenderPass();
        cmd.UpdateBuffer(late, 0, new byte[24]);
        cmd.CopyTexture(new TextureCopy(target, copy, new RectI(0, 0, 64, 64)));
        var slice = cmd.Transient(24, BufferUsage.Vertex, out var data);
        data.Clear();
        cmd.BeginRenderPass(Pass(target));
        cmd.BindPipeline(pipeline);
        cmd.BindVertexBuffers(0, [slice]);
        cmd.Draw(3);
        cmd.EndRenderPass();
        cmd.UpdateTexture(texture, new TextureRegion(0, 0, 2, 2), new byte[16]);
        ImageData? image = null;
        cmd.Readback(copy, i => image = i);
        device.EndFrame(cmd);

        Assert.Equal(
        [
            "BeginCopyPass", "UploadToBuffer", "UploadToBuffer", "UploadToTexture", "EndCopyPass", // ring, late, texture: hoisted
            "BeginRenderPass", "Draw", "EndRenderPass",
            "BeginCopyPass", "CopyTexture", "EndCopyPass",                                          // in place, between the passes
            "BeginRenderPass", "Draw", "EndRenderPass",
            "BeginCopyPass", "DownloadFromTexture", "EndCopyPass",                                  // in place, at the end
            "SubmitAndAcquireFence", "WaitForFence",
        ], Kinds(api, "BeginCopyPass", "EndCopyPass", "UploadToBuffer", "UploadToTexture", "CopyTexture", "DownloadFromTexture",
            "BeginRenderPass", "EndRenderPass", "Draw", "SubmitAndAcquireFence", "WaitForFence", "Submit"));
        Assert.Contains($"UploadToBuffer {device.NativeOf(late)} offset=0 size=24 from=", string.Join("\n", api.Log), StringComparison.Ordinal);
        Assert.Contains(api.Log, l => l.StartsWith("UploadToBuffer", StringComparison.Ordinal) && l.EndsWith("cycle=True", StringComparison.Ordinal)); // the ring
        Assert.NotNull(image);
        Assert.Equal((64, 64, TextureFormat.Rgba8), (image!.Width, image.Height, image.Format));
        Assert.All(image.Pixels, b => Assert.Equal(api.DownloadFill, b));
        Assert.Contains(api.Log, l => l.StartsWith("ReleaseTransfer", StringComparison.Ordinal)); // the readback buffer is freed
    }

    [Fact]
    public void A_full_target_clear_at_the_start_of_a_pass_becomes_the_load_op_and_a_partial_one_draws_a_clear_quad()
    {
        var (device, api) = Make();
        var target = Target(device);
        var cmd = device.BeginFrame(64, 64)!;
        cmd.BeginRenderPass(Pass(target));
        cmd.ClearRect(new RectI(0, 0, 64, 64), new Color(0, 255, 0, 255), null);
        cmd.EndRenderPass();
        cmd.BeginRenderPass(Pass(target));
        cmd.ClearRect(new RectI(8, 8, 8, 8), new Color(0, 255, 0, 255), null);
        cmd.EndRenderPass();
        api.Log.Clear();
        device.EndFrame(cmd);

        var passes = api.Log.Where(l => l.StartsWith("BeginRenderPass", StringComparison.Ordinal)).ToList();
        Assert.Contains(":Clear/", passes[0], StringComparison.Ordinal);
        Assert.Contains(":Load/", passes[1], StringComparison.Ordinal);
        var second = api.From(passes[1]);
        Assert.Contains("SetScissor 8,8 8x8", second);
        Assert.Contains("SetViewport 8,8 8x8 depth=0..1", second);
        Assert.Contains("PushFragmentUniforms 0 16", second);
        Assert.Contains("Draw 3 x1 from 0", second);
        Assert.Single(api.Log, l => l.StartsWith("Draw ", StringComparison.Ordinal)); // the folded clear drew nothing
        Assert.Equal("SetScissor 0,0 64x64", second[second.IndexOf("Draw 3 x1 from 0") + 2]); // the pass's scissor (none) back
    }

    [Fact]
    public void A_stale_texture_binds_white_and_warns_once_and_unbound_units_read_the_black_texture()
    {
        var (device, api) = Make();
        var warnings = new List<string>();
        device.Warning = warnings.Add;
        var shader = Shader(device);
        var pipeline = Pipeline(device, shader);
        var target = Target(device);
        var gone = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8));
        device.Destroy(gone);
        var vertices = device.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex));

        var cmd = device.BeginFrame(64, 64)!;
        cmd.BeginRenderPass(Pass(target));
        cmd.BindPipeline(pipeline);
        cmd.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 24)]);
        cmd.Draw(3); // texture0 unbound: the black unit texture
        cmd.BindTextures([new TextureBinding(TextureUnits.Albedo, gone)]);
        cmd.Draw(3);
        cmd.BindTextures([new TextureBinding(TextureUnits.Albedo, gone)]);
        cmd.Draw(3);
        cmd.EndRenderPass();
        api.Log.Clear();
        device.EndFrame(cmd);

        var samplers = api.Log.Where(l => l.StartsWith("BindFragmentSamplers", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, samplers.Count); // the second binding of the same handle changed nothing
        Assert.NotEqual($"BindFragmentSamplers {device.NativeOf(device.White)}", samplers[0]);
        Assert.Equal($"BindFragmentSamplers {device.NativeOf(device.White)}", samplers[1]);
        Assert.Single(warnings);
        Assert.Contains("white", warnings[0], StringComparison.Ordinal);
    }

    [Fact]
    public void A_shader_input_with_no_stream_reads_the_pitch_zero_defaults_stream()
    {
        var (device, api) = Make();
        var shader = Shader(device);
        var pipeline = Pipeline(device, shader);
        var (buffers, attributes, info) = api.Pipelines[^1];
        Assert.Equal(2, buffers.Length);
        Assert.Equal((1u, 0u, SDL.GPUVertexInputRate.Vertex), (buffers[1].Slot, buffers[1].Pitch, buffers[1].InputRate));
        var color = Assert.Single(attributes, a => a.Location == AttributeLocations.Color);
        Assert.Equal((1u, SDL.GPUVertexElementFormat.Float4, 32u), (color.BufferSlot, color.Format, color.Offset)); // white, as on GL
        Assert.Equal(SDL.GPUFrontFace.Clockwise, info.RasterizerState.FrontFace); // FrontCcw, inverted for the flipped clip Y

        var target = Target(device);
        var vertices = device.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex));
        var cmd = device.BeginFrame(64, 64)!;
        cmd.BeginRenderPass(Pass(target));
        cmd.BindPipeline(pipeline);
        cmd.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 24)]);
        cmd.Draw(3);
        cmd.EndRenderPass();
        api.Log.Clear();
        device.EndFrame(cmd);
        Assert.Contains(api.Log, l => l.StartsWith("BindVertexBuffers 1 ", StringComparison.Ordinal) && l.EndsWith("+0", StringComparison.Ordinal));
    }

    [Fact]
    public void An_unfed_instance_matrix_gets_a_defaults_attribute_on_each_of_its_four_locations()
    {
        // Vulkan requires an attribute for every location a vertex input occupies (VUID-...-Input-07904): lavapipe's
        // validation caught the instance mat4 (10..13) fed only at 10 on a non-instanced draw.
        const string vertex = """
            #version 330
            in vec2 vertexPosition;
            in mat4 instanceTransform;
            uniform int instancing;
            void main() { vec4 p = vec4(vertexPosition, 0.0, 1.0); gl_Position = instancing == 1 ? instanceTransform * p : p; }
            """;
        const string fragment = """
            #version 330
            out vec4 finalColor;
            void main() { finalColor = vec4(1.0); }
            """;
        var (device, api) = Make();
        var c = device.Conventions;
        var result = device.CreateShader(new ShaderDesc(ShaderPreprocessor.Prepare(vertex, ShaderStage.Vertex, "", _ => null, c),
            ShaderPreprocessor.Prepare(fragment, ShaderStage.Fragment, "", _ => null, c), "matrix"));
        Assert.True(result.Ok, result.Log);
        Pipeline(device, result.Shader);
        var (_, attributes, _) = api.Pipelines[^1];
        for (var location = AttributeLocations.InstanceTransform; location < AttributeLocations.InstanceTransform + 4; location++)
        {
            var column = Assert.Single(attributes, a => a.Location == (uint)location);
            Assert.Equal((1u, SDL.GPUVertexElementFormat.Float4), (column.BufferSlot, column.Format));
        }
    }

    [Fact]
    public void Per_instance_streams_are_offset_by_the_first_instance_and_draws_start_at_instance_zero()
    {
        var (device, api) = Make();
        var shader = Shader(device);
        var layout = new VertexLayout(Positions.Streams[0],
            new VertexStream(16, true, new VertexAttribute(AttributeLocations.Color, VertexFormat.Float4)));
        var pipeline = Pipeline(device, shader, layout);
        var target = Target(device);
        var vertices = device.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex));
        var instances = device.CreateBuffer(new BufferDesc(256, BufferUsage.Vertex));
        var cmd = device.BeginFrame(64, 64)!;
        cmd.BeginRenderPass(Pass(target));
        cmd.BindPipeline(pipeline);
        cmd.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 24), new BufferSlice(instances, 32, 224)]);
        cmd.Draw(3, 2, 0, firstInstance: 5);
        cmd.EndRenderPass();
        api.Log.Clear();
        device.EndFrame(cmd);
        Assert.Contains($"BindVertexBuffers 1 {device.NativeOf(instances)}+{32 + 5 * 16}", api.Log);
        Assert.Contains("Draw 3 x2 from 0", api.Log);
    }

    [Fact]
    public void Load_time_uploads_go_in_their_own_command_buffer_submitted_before_the_next_frame()
    {
        var (device, api) = Make();
        var buffer = device.CreateBuffer(new BufferDesc(16, BufferUsage.Vertex));
        var texture = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, MipLevels: 3));
        device.EndFrame(device.BeginFrame(64, 64)!); // submits the device's own start-up uploads (white, black, defaults)
        api.Log.Clear();
        device.UploadBuffer(buffer, 0, new byte[16]);
        device.UploadTexture(texture, new TextureRegion(0, 0, 4, 4), new byte[64]);
        device.UploadMipmaps(texture);
        Assert.DoesNotContain(api.Log, l => l.StartsWith("Submit", StringComparison.Ordinal)); // batched, not yet submitted

        var cmd = device.BeginFrame(64, 64)!;
        Assert.Equal(["CreateTransfer", "BeginCopyPass", "UploadToBuffer", "UploadToTexture", "EndCopyPass", "GenerateMipmaps", "Submit"],
            Kinds(api, "CreateTransfer", "BeginCopyPass", "UploadToBuffer", "UploadToTexture", "EndCopyPass", "GenerateMipmaps", "Submit"));
        api.Log.Clear();
        device.EndFrame(cmd);
        Assert.DoesNotContain(api.Log, l => l.StartsWith("UploadToTexture", StringComparison.Ordinal)); // not uploaded again
    }

    [Fact]
    public void Destroyed_objects_are_released_only_after_the_frame_that_destroyed_them_is_submitted()
    {
        var (device, api) = Make();
        var shader = Shader(device);
        var pipeline = Pipeline(device, shader);
        var target = Target(device);
        var vertices = device.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex));
        var native = device.NativeOf(vertices);
        var cmd = device.BeginFrame(64, 64)!;
        cmd.BeginRenderPass(Pass(target));
        cmd.BindPipeline(pipeline);
        cmd.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 24)]);
        cmd.Draw(3);
        cmd.EndRenderPass();
        device.Destroy(vertices);
        device.Destroy(shader);
        Assert.Contains(native, api.Live);
        Assert.Throws<InvalidOperationException>(() => device.NativeOf(vertices)); // the handle is dead at once
        api.Log.Clear();
        device.EndFrame(cmd);
        var submit = api.Log.FindIndex(l => l.StartsWith("Submit", StringComparison.Ordinal));
        var release = api.Log.IndexOf($"ReleaseBuffer {native}");
        Assert.True(submit >= 0 && release > submit, string.Join("\n", api.Log));
        Assert.Contains(api.Log, l => l.StartsWith("ReleasePipeline", StringComparison.Ordinal)); // the shader's pipelines go too
        Assert.Contains(api.Log, l => l.StartsWith("ReleaseShader", StringComparison.Ordinal));
    }

    private static GpuPipeline WindowPipeline(Sdl3GpuDevice device, GpuShader shader) =>
        device.GetPipeline(new PipelineDesc(shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true,
            ColorMask.All, new TargetFormats(TextureFormat.Rgba8, Depth: TextureFormat.Depth24)));

    private static void DrawIn(ICommandList cmd, in RenderPassDesc pass, GpuPipeline pipeline, GpuBuffer vertices)
    {
        cmd.BeginRenderPass(pass);
        cmd.BindPipeline(pipeline);
        cmd.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 24)]);
        cmd.Draw(3);
        cmd.EndRenderPass();
    }

    [Fact]
    public void An_empty_clear_pass_folds_into_the_next_window_pass_and_the_last_window_pass_resolves_msaa_as_it_stores()
    {
        // M21: no clear-only window pass and no separate resolve pass (each loaded and stored every sample again).
        var (device, api) = Make();
        device.WindowlessMsaa = 4;
        api.Swapchain = (64, 64);
        var shader = Shader(device);
        var window = WindowPipeline(device, shader);
        var offscreen = Pipeline(device, shader);
        var target = Target(device);
        var vertices = device.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex));

        var cmd = device.BeginFrame(64, 64)!;
        Assert.Equal(4, device.BackBufferSamples);
        cmd.BeginRenderPass(RenderPassDesc.Swapchain(LoadOp.Load)); // the runner's clear at the start of the frame
        cmd.ClearRect(new RectI(0, 0, 64, 64), new Color(1, 2, 3, 255), 1f);
        cmd.EndRenderPass();
        DrawIn(cmd, Pass(target), offscreen, vertices); // another target in between: the window isn't read
        DrawIn(cmd, RenderPassDesc.Swapchain(), window, vertices);
        DrawIn(cmd, RenderPassDesc.Swapchain(), window, vertices);
        api.Log.Clear();
        device.EndFrame(cmd);

        var passes = api.Log.Where(l => l.StartsWith("BeginRenderPass", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, passes.Count); // the offscreen pass and the two drawing window passes: nothing else
        Assert.Contains(":Clear/Store]", passes[1], StringComparison.Ordinal); // the colour and depth clears moved here
        Assert.EndsWith(":Clear", passes[1], StringComparison.Ordinal);
        var last = passes[2];
        Assert.Contains(":Load/ResolveAndStore>", last, StringComparison.Ordinal);
        var resolve = last.Split('>')[1].Split(']')[0];
        Assert.Equal($"Blit {resolve}->9000 flip=Vertical", Assert.Single(api.Log, l => l.StartsWith("Blit", StringComparison.Ordinal)));
        Assert.Equal(1, api.Log.Count(l => l.Contains("ResolveAndStore", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_window_readback_keeps_the_clear_pass_and_resolves_only_what_is_not_resolved_yet()
    {
        var (device, api) = Make();
        device.WindowlessMsaa = 4;
        var shader = Shader(device);
        var window = WindowPipeline(device, shader);
        var vertices = device.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex));

        // Clear, read back, draw: the clear can't move past the readback, which needs its own resolve.
        var cmd = device.BeginFrame(64, 64)!;
        cmd.BeginRenderPass(RenderPassDesc.Swapchain(LoadOp.Clear, new Color(1, 2, 3, 255)));
        cmd.EndRenderPass();
        cmd.Readback(default, _ => { });
        DrawIn(cmd, RenderPassDesc.Swapchain(), window, vertices);
        api.Log.Clear();
        device.EndFrame(cmd);
        Assert.Equal(["BeginRenderPass", "BeginRenderPass", "DownloadFromTexture", "BeginRenderPass"],
            Kinds(api, "BeginRenderPass", "DownloadFromTexture"));
        var passes = api.Log.Where(l => l.StartsWith("BeginRenderPass", StringComparison.Ordinal)).ToList();
        Assert.Contains(":Clear/Store]", passes[0], StringComparison.Ordinal);
        Assert.Contains(":Load/ResolveAndStore>", passes[1], StringComparison.Ordinal); // the readback's resolve
        Assert.Contains(":Load/ResolveAndStore>", passes[2], StringComparison.Ordinal); // the last window pass

        // Draw, then read back: the last window pass already resolved, so neither the readback nor the present resolves again.
        cmd = device.BeginFrame(64, 64)!;
        DrawIn(cmd, RenderPassDesc.Swapchain(LoadOp.Clear), window, vertices);
        cmd.Readback(default, _ => { });
        api.Log.Clear();
        device.EndFrame(cmd);
        Assert.Equal(["BeginRenderPass", "DownloadFromTexture"], Kinds(api, "BeginRenderPass", "DownloadFromTexture"));

        // Without MSAA nothing resolves.
        var (plain, plainApi) = Make();
        var plainWindow = WindowPipeline(plain, Shader(plain));
        var plainVertices = plain.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex));
        cmd = plain.BeginFrame(64, 64)!;
        DrawIn(cmd, RenderPassDesc.Swapchain(LoadOp.Clear), plainWindow, plainVertices);
        plainApi.Log.Clear();
        plain.EndFrame(cmd);
        Assert.DoesNotContain(plainApi.Log, l => l.Contains("Resolve", StringComparison.Ordinal));
    }

    [Fact]
    public void Uniforms_are_pushed_again_only_when_their_bytes_change()
    {
        var (device, api) = Make();
        var shader = Shader(device);
        var pipeline = Pipeline(device, shader);
        var target = Target(device);
        var vertices = device.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex));
        var reflection = device.Reflect(shader);
        var block = new byte[reflection.BlockSize];
        var color = reflection.Find("color");

        void PushColor(ICommandList cmd, Color c)
        {
            var w = new UniformWriter(shader, reflection, block);
            w.Set(color, c);
            cmd.PushUniforms(w.Done());
        }

        var cmd = device.BeginFrame(64, 64)!;
        cmd.BeginRenderPass(Pass(target));
        cmd.BindPipeline(pipeline);
        cmd.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 24)]);
        PushColor(cmd, new Color(255, 0, 0, 255));
        cmd.Draw(3);
        PushColor(cmd, new Color(255, 0, 0, 255)); // the same bytes: nothing to push
        cmd.Draw(3);
        PushColor(cmd, new Color(0, 255, 0, 255));
        cmd.Draw(3);
        cmd.EndRenderPass();
        cmd.BeginRenderPass(Pass(target)); // a new pass starts with nothing pushed
        cmd.BindPipeline(pipeline);
        cmd.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 24)]);
        PushColor(cmd, new Color(0, 255, 0, 255));
        cmd.Draw(3);
        cmd.EndRenderPass();
        api.Log.Clear();
        device.EndFrame(cmd);
        Assert.Equal(3, api.Log.Count(l => l.StartsWith("PushFragmentUniforms", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_steady_frame_allocates_nothing()
    {
        // M21: recording, replay, staging, the MSAA resolve and the present blit reuse their memory from frame to frame.
        var (device, api) = Make();
        device.WindowlessMsaa = 4;
        api.Swapchain = (64, 64);
        var shader = Shader(device);
        var window = WindowPipeline(device, shader);
        var offscreen = Pipeline(device, shader);
        var target = Target(device);
        var texture = device.CreateTexture(new TextureDesc(2, 2, TextureFormat.Rgba8));
        var dynamic = device.CreateBuffer(new BufferDesc(64, BufferUsage.Vertex));
        var vertices = device.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex));
        var reflection = device.Reflect(shader);
        var block = new byte[reflection.BlockSize];
        var color = reflection.Find("color");
        var upload = new byte[64];
        var frame = 0;

        void Frame()
        {
            var cmd = device.BeginFrame(64, 64)!;
            cmd.BeginRenderPass(RenderPassDesc.Swapchain(LoadOp.Clear, new Color(1, 2, 3, 255)));
            cmd.EndRenderPass();
            cmd.UpdateBuffer(dynamic, 0, upload);
            cmd.PushDebugGroup("offscreen");
            cmd.BeginRenderPass(Pass(target, LoadOp.Clear));
            cmd.BindPipeline(offscreen);
            cmd.BindTextures([new TextureBinding(TextureUnits.Albedo, texture)]);
            for (var i = 0; i < 8; i++)
            {
                var slice = cmd.Transient(24, BufferUsage.Vertex, out var data);
                data.Clear();
                cmd.BindVertexBuffers(0, [slice]);
                var w = new UniformWriter(shader, reflection, block);
                w.Set(color, new Color((byte)(i * 30), (byte)frame, 0, 255));
                cmd.PushUniforms(w.Done());
                cmd.SetScissor(new RectI(i, i, 8, 8));
                cmd.Draw(3);
            }
            cmd.ClearRect(new RectI(4, 4, 8, 8), new Color(0, 0, 0, 255), null);
            cmd.EndRenderPass();
            cmd.PopDebugGroup();
            cmd.BeginRenderPass(RenderPassDesc.Swapchain());
            cmd.BindPipeline(window);
            cmd.BindTextures([new TextureBinding(TextureUnits.Albedo, target)]);
            cmd.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 24)]);
            cmd.SetViewport(new RectI(0, 0, 32, 32));
            cmd.Draw(3);
            cmd.EndRenderPass();
            device.EndFrame(cmd);
            frame++;
        }

        for (var i = 0; i < 50; i++) Frame(); // warm up: arenas, the ring, the staging buffer, pipelines for 4x
        api.Quiet = true;
        for (var i = 0; i < 50; i++) Frame();
        Yeti.Testing.Allocations.AssertNone(() =>
        {
            for (var i = 0; i < 20; i++) Frame();
        });
        api.Quiet = false;
        api.Log.Clear();
        Frame();
        Assert.Single(api.Log, l => l.StartsWith("Blit", StringComparison.Ordinal)); // the frame did reach the present
        device.Dispose();
    }

    [Fact]
    public void The_window_pass_draws_to_the_back_buffer_and_depth24_falls_back_to_d32f_without_d24()
    {
        var api = new FakeSdlGpu { HasD24 = false };
        var device = new Sdl3GpuDevice(api, null, new DeviceOptions(ShaderCacheDirectory: ""));
        var depth = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Depth24, TextureUsage.RenderTarget | TextureUsage.Sampled));
        Assert.Contains(api.Log, l => l.StartsWith("CreateTexture D32Float 8x8", StringComparison.Ordinal));
        Assert.Equal(TextureFormat.Depth24, device.Describe(depth).Format);

        var cmd = device.BeginFrame(32, 16)!;
        cmd.BeginRenderPass(RenderPassDesc.Swapchain(LoadOp.Clear, new Color(1, 2, 3, 255)));
        cmd.EndRenderPass();
        ImageData? image = null;
        cmd.Readback(default, i => image = i);
        api.Log.Clear();
        device.EndFrame(cmd);
        Assert.Contains(api.Log, l => l.StartsWith("BeginRenderPass [", StringComparison.Ordinal) && l.Contains(":Clear/Store] depth=", StringComparison.Ordinal));
        Assert.Contains(api.Log, l => l.StartsWith("DownloadFromTexture", StringComparison.Ordinal) && l.EndsWith(" 32x16", StringComparison.Ordinal));
        Assert.Contains("AcquireSwapchain", api.Log); // no swapchain in the fake: no blit, still submitted
        Assert.Equal((32, 16), (image!.Width, image.Height));
        Assert.False(device.Caps.TimestampQueries);
        device.Dispose();
        Assert.Equal("DisposeDevice", api.Log[^1]);
    }
}

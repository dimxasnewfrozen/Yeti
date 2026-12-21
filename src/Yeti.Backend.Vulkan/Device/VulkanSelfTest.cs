using System.Globalization;
using System.Text;
using Vortice.Vulkan;

namespace Yeti.Backend.Vulkan;

/// <summary>A self-test's lines: PASS/FAIL checks and plain information, in the format of <c>DeviceSelfTest</c>'s report.</summary>
internal sealed class SelfTestReport
{
    private readonly StringBuilder _text = new();

    /// <summary>Whether every check passed.</summary>
    public bool Passed { get; private set; } = true;

    /// <summary>The failed checks' descriptions, for test assertions.</summary>
    public List<string> Failures { get; } = [];

    /// <summary>Records a check.</summary>
    public bool Check(bool ok, string what)
    {
        Passed &= ok;
        if (!ok) Failures.Add(what);
        _text.Append(ok ? "  PASS " : "  FAIL ").AppendLine(what);
        return ok;
    }

    /// <summary>Records a line of information (not a check).</summary>
    public void Info(string what) => _text.Append("  INFO ").AppendLine(what);

    /// <summary>Records a check that could not run here (a missing optional feature).</summary>
    public void Skip(string what) => _text.Append("  SKIP ").AppendLine(what);

    /// <inheritdoc />
    public override string ToString() => _text.ToString();
}

/// <summary>
/// The native device's self-test (Sandbox3D's <c>--device-selftest --backend vulkan</c>, CI's lavapipe job): the
/// instance, device and caps report; an allocation and free through VMA (GPU memory with a device address, and mapped
/// memory); a clear with dynamic rendering into an off-screen image, read back; a GPU timestamp round trip, both
/// directly and through the frame loop's no-wait read; frames that clear and present on the window; and deferred
/// destruction against the timeline. With validation on, any validation error fails it. Each case is also a device test.
/// </summary>
internal static unsafe class VulkanSelfTest
{
    /// <summary>The off-screen image's edge, in pixels.</summary>
    private const int Size = 64;

    /// <summary>Runs every case on <paramref name="device"/> (between frames; it leaves none open).</summary>
    public static SelfTestReport Run(VulkanDevice device)
    {
        var report = new SelfTestReport();
        Describe(device, report);
        Allocation(device, report);
        OffscreenClear(device, report);
        TimestampRoundTrip(device, report);
        FrameLoop(device, report, frames: 3);
        DeferredDestruction(device, report);
        device.WaitIdle();
        if (device.Instance.Validation)
            report.Check(device.Instance.ValidationErrors == 0, $"no validation errors ({device.Instance.ValidationErrors} errors, {device.Instance.ValidationWarnings} warnings{(device.Instance.SyncValidation ? ", synchronization validation on" : "")})");
        else
            report.Info("validation layers off (Debug builds with the layers installed turn them on)");
        return report;
    }

    /// <summary>The instance, device, baseline and caps, as information lines (and the baseline as a check).</summary>
    public static void Describe(VulkanDevice device, SelfTestReport report)
    {
        var i = device.Instance;
        report.Info($"instance: Vulkan loader {i.LoaderVersion.Major}.{i.LoaderVersion.Minor}.{i.LoaderVersion.Patch}, validation {(i.Validation ? i.SyncValidation ? "on, synchronization validation on" : "on" : "off")}");
        report.Info($"device: {device.Description}, chosen as {device.PickReason}");
        report.Check(VulkanBaseline.Meets(device.Features, device.Swapchain != null), "the device meets the baseline (Vulkan 1.3, descriptor indexing, buffer device address, drawIndirectCount)");
        var c = device.Caps;
        report.Info($"caps: {c.FlagsText()}");
        report.Info(string.Create(CultureInfo.InvariantCulture,
            $"limits: max texture {c.MaxTextureSize}, max MSAA {c.MaxMsaa}x, push constants {c.MaxPushConstantBytes} B, bindless textures {c.MaxBindlessTextures}, device-local {c.DeviceLocalBytes >> 20} MB, timestamp period {c.TimestampPeriod} ns ({c.TimestampValidBits} bits)"));
        if (c.Has(NativeCaps.MeshShaders)) report.Info($"mesh shaders: {c.MaxMeshOutputVertices} vertices, {c.MaxMeshOutputPrimitives} primitives per workgroup");
        if (c.Has(NativeCaps.RayTracingPipeline)) report.Info($"ray tracing pipeline: handle {c.RayTracingHandleSize} B");
        if (c.Has(NativeCaps.VariableRateShading)) report.Info($"variable-rate shading: attachment texel up to {c.ShadingRateTexelSize}");
    }

    /// <summary>Allocates and frees through VMA: GPU memory with a device address, and a mapped buffer written and read back.</summary>
    public static void Allocation(VulkanDevice device, SelfTestReport report)
    {
        var gpu = device.CreateBuffer(1 << 20, VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.ShaderDeviceAddress | VkBufferUsageFlags.TransferDst, BufferMemory.DeviceLocal);
        report.Check(gpu.Handle.IsNotNull && gpu.Address != 0, $"VMA: a 1 MB storage buffer in GPU memory with a device address (0x{gpu.Address:X})");
        var mapped = device.CreateBuffer(4096, VkBufferUsageFlags.TransferSrc, BufferMemory.Upload);
        var ok = mapped.Mapped != 0;
        if (ok)
        {
            var span = new Span<uint>((void*)mapped.Mapped, 1024);
            for (var n = 0; n < span.Length; n++) span[n] = (uint)n * 2654435761u;
            for (var n = 0; n < span.Length && ok; n++) ok = span[n] == (uint)n * 2654435761u;
        }
        report.Check(ok, "VMA: a mapped upload buffer, written and read by the CPU");
        var (usage, budget) = device.DeviceLocalBudget();
        report.Check(budget > 0, $"VMA: device-local budget {budget >> 20} MB, {usage >> 20} MB in use{(device.Caps.Has(NativeCaps.MemoryBudget) ? " (VK_EXT_memory_budget)" : " (estimated)")}");
        device.Destroy(gpu);
        device.Destroy(mapped);
        device.WaitIdle();
        report.Check(device.PendingReleases == 0, "VMA: both buffers freed once the GPU was idle");
    }

    /// <summary>
    /// Clears an off-screen image with dynamic rendering, copies it to a mapped buffer (synchronization2 barriers in
    /// between) and checks the pixels.
    /// </summary>
    public static void OffscreenClear(VulkanDevice device, SelfTestReport report)
    {
        var image = device.CreateImage(Size, Size, VkFormat.R8G8B8A8Unorm, VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc);
        var readback = device.CreateBuffer(Size * Size * 4, VkBufferUsageFlags.TransferDst, BufferMemory.Readback);
        device.Submit(cmd =>
        {
            device.ImageBarrier(cmd, image.Handle, VkImageLayout.Undefined, VkImageLayout.ColorAttachmentOptimal,
                VkPipelineStageFlags2.None, VkAccessFlags2.None, VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);
            var attachment = new VkRenderingAttachmentInfo
            {
                imageView = image.View,
                imageLayout = VkImageLayout.ColorAttachmentOptimal,
                loadOp = VkAttachmentLoadOp.Clear,
                storeOp = VkAttachmentStoreOp.Store,
                clearValue = new VkClearValue(0.25f, 0.5f, 0.75f, 1f),
            };
            var rendering = new VkRenderingInfo
            {
                renderArea = new VkRect2D(0, 0, Size, Size),
                layerCount = 1,
                colorAttachmentCount = 1,
                pColorAttachments = &attachment,
            };
            device.Api.vkCmdBeginRendering(cmd, &rendering);
            device.Api.vkCmdEndRendering(cmd);
            device.ImageBarrier(cmd, image.Handle, VkImageLayout.ColorAttachmentOptimal, VkImageLayout.TransferSrcOptimal,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite, VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferRead);
            var region = new VkBufferImageCopy
            {
                imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                imageExtent = new VkExtent3D(Size, Size, 1),
            };
            device.Api.vkCmdCopyImageToBuffer(cmd, image.Handle, VkImageLayout.TransferSrcOptimal, readback.Handle, 1, &region);
            HostReadBarrier(device, cmd);
        });
        var pixels = new ReadOnlySpan<byte>((void*)readback.Mapped, Size * Size * 4);
        var first = Near(pixels[..4]);
        var last = Near(pixels[^4..]);
        report.Check(first && last, $"an off-screen clear with dynamic rendering, read back (first pixel {pixels[0]},{pixels[1]},{pixels[2]},{pixels[3]}; expected about 64,128,191,255)");
        device.Destroy(image);
        device.Destroy(readback);
    }

    /// <summary>
    /// Timestamps around a 16 MB fill, read with a wait (the direct round trip), then two timestamps in a frame read
    /// through the frame loop with no wait, once their frame slot comes round again.
    /// </summary>
    public static void TimestampRoundTrip(VulkanDevice device, SelfTestReport report)
    {
        if (!device.Caps.Has(NativeCaps.Timestamps))
        {
            report.Skip("GPU timestamps: the device has none (timestampComputeAndGraphics or timestamp bits missing)");
            return;
        }
        const ulong fillBytes = 16 << 20;
        var buffer = device.CreateBuffer(fillBytes, VkBufferUsageFlags.TransferDst, BufferMemory.DeviceLocal);
        var pool = device.CreateTimestampPool(2);
        device.Submit(cmd =>
        {
            device.Api.vkCmdResetQueryPool(cmd, pool, 0, 2);
            device.Api.vkCmdWriteTimestamp2(cmd, VkPipelineStageFlags2.AllCommands, pool, 0);
            device.Api.vkCmdFillBuffer(cmd, buffer.Handle, 0, fillBytes, 0x5EED5EED);
            device.Api.vkCmdWriteTimestamp2(cmd, VkPipelineStageFlags2.AllCommands, pool, 1);
        });
        var ticks = stackalloc ulong[2];
        var result = device.Api.vkGetQueryPoolResults(pool, 0, 2, 2 * sizeof(ulong), ticks, sizeof(ulong), VkQueryResultFlags.Bit64 | VkQueryResultFlags.Wait);
        var elapsed = TimestampMath.Elapsed(ticks[0], ticks[1], device.Caps.TimestampValidBits, device.Caps.TimestampPeriod);
        report.Check(result == VkResult.Success && elapsed > 0,
            string.Create(CultureInfo.InvariantCulture, $"GPU timestamps around a 16 MB fill: {elapsed / 1000.0:0.0} us ({result})"));
        device.Destroy(pool);
        device.Destroy(buffer);

        // Through the frame loop: written in one frame, surfaced when that frame's slot is reused.
        var frame = device.BeginFrame(Size, Size);
        if (frame is not { } f)
        {
            report.Skip("timestamps through the frame loop: no frame (the window is minimised)");
            return;
        }
        device.WriteTimestamp(7);
        device.WriteTimestamp(8);
        device.EndFrame();
        var found = false;
        ulong start = 0, end = 0;
        for (var n = 0; n < FramePacing.FramesInFlight && !found; n++)
        {
            if (device.BeginFrame(Size, Size) == null) break;
            foreach (var t in device.CompletedTimestamps)
            {
                if (t.Frame != f.Number) continue;
                if (t.Query == 7) start = t.Nanoseconds;
                if (t.Query == 8) { end = t.Nanoseconds; found = true; }
            }
            device.EndFrame();
        }
        report.Check(found && end >= start, $"timestamps written in frame {f.Number} are read back {FramePacing.FramesInFlight} frames later with no wait");
    }

    /// <summary>
    /// Runs <paramref name="frames"/> frames: on a window each clears its swapchain image and presents it; without one
    /// the frames still go through the timeline.
    /// </summary>
    public static void FrameLoop(VulkanDevice device, SelfTestReport report, int frames)
    {
        var started = device.Frame;
        var presented = 0;
        for (var n = 0; n < frames; n++)
        {
            var frame = device.BeginFrame(Size, Size);
            if (frame is not { } f) continue;
            var t = n / (float)Math.Max(1, frames - 1);
            device.ClearSwapchain(f, 0.1f, 0.2f + 0.5f * t, 0.4f, 1f);
            device.EndFrame();
            if (f.HasImage && device.LastPresent is VkResult.Success or VkResult.SuboptimalKHR) presented++;
        }
        if (device.Swapchain is { } swapchain)
        {
            report.Check(presented == frames, $"{presented}/{frames} frames cleared and presented ({swapchain.Extent.width}x{swapchain.Extent.height} {swapchain.Format}, {swapchain.Images.Length} images, {swapchain.PresentMode})");
        }
        else
        {
            report.Check(device.Frame - started == frames, $"{device.Frame - started}/{frames} frames submitted on the timeline (no window)");
        }
    }

    /// <summary>
    /// A buffer destroyed during a frame is not freed before that frame's timeline value completes, even by
    /// <c>CollectIdle</c>, and is freed once the GPU passes it.
    /// </summary>
    public static void DeferredDestruction(VulkanDevice device, SelfTestReport report)
    {
        device.WaitIdle();
        var buffer = device.CreateBuffer(4096, VkBufferUsageFlags.StorageBuffer, BufferMemory.DeviceLocal);
        if (device.BeginFrame(Size, Size) == null)
        {
            report.Skip("deferred destruction: no frame (the window is minimised)");
            device.Destroy(buffer);
            device.WaitIdle();
            return;
        }
        device.Destroy(buffer);
        device.CollectIdle();
        var heldInFrame = device.PendingReleases == 1;
        device.EndFrame();
        device.WaitIdle();
        report.Check(heldInFrame && device.PendingReleases == 0,
            "deferred destruction: a buffer destroyed in a frame is held until that frame's timeline value, then freed");
    }

    /// <summary>Whether an RGBA8 pixel is the off-screen clear colour (0.25, 0.5, 0.75, 1) within one step.</summary>
    private static bool Near(ReadOnlySpan<byte> pixel) =>
        Math.Abs(pixel[0] - 64) <= 1 && Math.Abs(pixel[1] - 128) <= 1 && Math.Abs(pixel[2] - 191) <= 1 && pixel[3] == 255;

    /// <summary>Makes transfer writes visible to the host (a mapped readback after the timeline wait).</summary>
    internal static void HostReadBarrier(VulkanDevice device, VkCommandBuffer cmd)
    {
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.Copy | VkPipelineStageFlags2.Clear,
            srcAccessMask = VkAccessFlags2.TransferWrite,
            dstStageMask = VkPipelineStageFlags2.Host,
            dstAccessMask = VkAccessFlags2.HostRead,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        device.Api.vkCmdPipelineBarrier2(cmd, &dependency);
    }
}

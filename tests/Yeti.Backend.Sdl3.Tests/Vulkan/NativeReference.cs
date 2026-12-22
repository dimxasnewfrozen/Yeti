using System.Runtime.InteropServices;
using SDL3;
using Yeti.Backend.Vulkan;
using Yeti.Graphics;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// The native device tests' references (M23b B5c part 2). The native device no longer draws v1 programs, so a v2 twin's
/// output is compared with the same v1 program on SDL3's device (<see cref="Sdl3GpuDevice"/>, the portable tier, which
/// draws it as the native device's v1 shim did: the same SDL3 toolchain, on the same GPU). A scene is written once
/// against <see cref="IGpuDevice"/>, run on SDL3 first (the device is disposed before the native one is made: two debug
/// Vulkan devices at once could hang the driver) and then natively, where its programs take their twins. Off-screen
/// colour is in the same row order on both; depth reads back as standard depth on both (the native device stores it
/// reverse-Z, so a value may differ by one 24-bit step).
/// </summary>
internal static class NativeReference
{
    /// <summary>One 24-bit depth step, as a read-back float.</summary>
    public const float DepthStep = 1f / 16777215f;

    /// <summary>The native device (debug, synchronization validation when asked), or a skip where none meets the baseline.</summary>
    public static VulkanGpuDevice Native(bool syncValidation = false)
    {
        VulkanDevice native;
        try
        {
            native = VulkanDevice.Create(new VulkanDeviceOptions { Debug = true, SyncValidation = syncValidation, AppName = "Yeti tests" });
        }
        catch (VulkanUnsupportedException e)
        {
            Assert.Skip("No native Vulkan device here: " + e.Message);
            throw; // unreachable: Skip throws
        }
        return new VulkanGpuDevice(native, null, new DeviceOptions(Debug: true, ShaderCacheDirectory: ""));
    }

    /// <summary>
    /// Runs <paramref name="scene"/> on a real SDL3 device (the v1 programs' reference) and disposes it; skips where
    /// there is no native Vulkan device either (the comparison needs both), or no SDL3 GPU device.
    /// </summary>
    public static T OnSdl3<T>(Func<IGpuDevice, T> scene)
    {
        var probe = VulkanSupport.Probe();
        if (probe.Level != VulkanSupportLevel.Baseline) Assert.Skip("No native Vulkan device here to compare with SDL3: " + probe.Reason);
        if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("DISPLAY") == null && Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") == null
            && Environment.GetEnvironmentVariable("SDL_VIDEO_DRIVER") == null)
            SDL.SetHint(SDL.Hints.VideoDriver, "offscreen");
        Assert.SkipUnless(SDL.InitSubSystem(SDL.InitFlags.Video), "SDL3 has no video driver here: " + SDL.GetError());
        Sdl3GpuDevice device;
        try
        {
            device = new Sdl3GpuDevice(SdlGpu.Create(0, debug: true), null, new DeviceOptions(Debug: true, ShaderCacheDirectory: ""));
        }
        catch (InvalidOperationException e)
        {
            SDL.QuitSubSystem(SDL.InitFlags.Video);
            Assert.Skip("No SDL3 GPU device here: " + e.Message);
            throw; // unreachable: Skip throws
        }
        try
        {
            return scene(device);
        }
        finally
        {
            device.Dispose();
            SDL.QuitSubSystem(SDL.InitFlags.Video);
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IGpuDevice, IGpuDevice2> Adapters = [];

    /// <summary>Contract v2 on <paramref name="device"/>: the native device itself, or one portable adapter per SDL3 device.</summary>
    public static IGpuDevice2 V2(IGpuDevice device) => device as IGpuDevice2 ?? Adapters.GetValue(device, GpuDevice2.For);

    /// <summary>Whether <paramref name="device"/> is the native one (its programs take their v2 twins).</summary>
    public static bool IsNative(IGpuDevice device) => device is VulkanGpuDevice;

    /// <summary>Waits for the GPU (the native device; SDL3's readbacks and buffer reads wait on their own).</summary>
    public static void Idle(IGpuDevice device)
    {
        if (device is VulkanGpuDevice native) native.Native.WaitIdle();
    }

    /// <summary>
    /// One frame through a frame recorder (as the renderer records it) of <paramref name="width"/>×<paramref name="height"/>,
    /// then <paramref name="readbacks"/>' pixels, in order (none: an empty list).
    /// </summary>
    public static List<ImageData> Frame(IGpuDevice device, Action<ICommandList> record, int width, int height, params GpuTexture[] readbacks) =>
        FrameWith(device, record, null, width, height, readbacks);

    /// <summary><see cref="Frame"/>, with <paramref name="executed"/> called on the recorder once it executed (its statistics).</summary>
    public static List<ImageData> FrameWith(IGpuDevice device, Action<ICommandList> record, Action<FrameRecorder>? executed, int width, int height,
        params GpuTexture[] readbacks)
    {
        var recorder = new FrameRecorder(V2(device));
        var images = new ImageData?[readbacks.Length];
        GpuInterop.Recorder = recorder;
        try
        {
            var cmd = device.BeginFrame(width, height)!;
            recorder.Begin(cmd);
            record(recorder);
            recorder.Execute();
            Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));
            executed?.Invoke(recorder);
            for (var i = 0; i < readbacks.Length; i++)
            {
                var at = i;
                cmd.Readback(readbacks[i], image => images[at] = image);
            }
            device.EndFrame(cmd);
            Idle(device);
            device.EndFrame(device.BeginFrame(width, height)!); // the readbacks arrive
        }
        finally
        {
            GpuInterop.Recorder = null;
        }
        var list = new List<ImageData>(images.Length);
        foreach (var image in images) list.Add(image ?? throw new InvalidOperationException("No readback."));
        return list;
    }

    /// <summary>
    /// Asserts two RGBA8 images match: no channel more than <paramref name="tolerance"/> apart, and at most
    /// <paramref name="maxPixels"/> pixels differing at all.
    /// </summary>
    public static void AssertColors(ImageData expected, ImageData actual, int tolerance, int maxPixels, string what)
    {
        Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));
        int differ = 0, worst = 0;
        string? first = null;
        for (var y = 0; y < expected.Height; y++)
            for (var x = 0; x < expected.Width; x++)
            {
                var a = expected.GetRgba8(x, y);
                var b = actual.GetRgba8(x, y);
                var d = Math.Max(Math.Max(Math.Abs(a.R - b.R), Math.Abs(a.G - b.G)), Math.Max(Math.Abs(a.B - b.B), Math.Abs(a.A - b.A)));
                if (d == 0) continue;
                differ++;
                worst = Math.Max(worst, d);
                first ??= $"({x}, {y}): SDL3 v1 {a}, native v2 {b}";
            }
        Assert.True(worst <= tolerance && differ <= maxPixels, $"{what}: {differ} pixels differ (at most {maxPixels}), by up to {worst} (at most {tolerance}); first {first}");
    }

    /// <summary>Asserts two read-back depth images (floats, standard depth) match within <paramref name="steps"/> 24-bit steps.</summary>
    public static void AssertDepths(ImageData expected, ImageData actual, int steps, string what)
    {
        var a = MemoryMarshal.Cast<byte, float>(expected.Pixels);
        var b = MemoryMarshal.Cast<byte, float>(actual.Pixels);
        Assert.Equal(a.Length, b.Length);
        var worst = 0f;
        var at = -1;
        for (var i = 0; i < a.Length; i++)
        {
            var d = Math.Abs(a[i] - b[i]);
            if (d <= worst) continue;
            (worst, at) = (d, i);
        }
        Assert.True(worst <= steps * DepthStep * 1.001f,
            $"{what}: depth differs by {worst / DepthStep:0.##} 24-bit steps (at most {steps}) at pixel {at % expected.Width}, {at / Math.Max(1, expected.Width)}"
            + (at >= 0 ? $": SDL3 v1 {a[at]}, native v2 {b[at]}" : ""));
    }

    /// <summary>Asserts <paramref name="device"/> reported no validation errors (native) and skipped no v1 program.</summary>
    public static void Clean(VulkanGpuDevice device)
    {
        device.Native.WaitIdle();
        Assert.True(device.Native.Instance.ValidationErrors == 0, $"{device.Native.Instance.ValidationErrors} Vulkan validation errors (see the log)");
        Assert.True(device.SkippedPrograms.Count == 0, "v1 programs drawn natively (skipped): " + string.Join(", ", device.SkippedPrograms));
    }
}

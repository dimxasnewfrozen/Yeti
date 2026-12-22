using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// Variable-rate shading's frame (M23b B4, D-077; <see cref="VariableRateShading"/>): decides once per frame whether it runs,
/// keeps each 3D camera's rate image (and the debug view's), and records the compute pass that builds it before the
/// camera's scene pass (vrs_rate.comp), from what the camera's targets still hold of last frame: its colour, motion
/// vectors and depth, plus this frame's volumetric fog. Main thread only.
/// </summary>
internal sealed class ShadingRateImages(VariableRateShading settings)
{
    /// <summary>The kernel's file.</summary>
    public const string KernelFile = "vrs_rate.comp";

    /// <summary>The kernel's graph pass (its GPU time is the rate image's cost).</summary>
    public const string PassName = "variable rate shading: rate image";

    /// <summary>A camera's rate image, its debug image and last frame's view.</summary>
    private sealed class CameraState
    {
        public GpuTexture Rates, Debug;
        public int Columns, Rows, TileSize;
        public bool Valid; // the targets hold a frame this camera drew (the inputs mean something)
        public long LastFrame = -10;
        public Matrix4x4 PreviousViewProjection;
        public RectI Pixels;
        public int TargetWidth, TargetHeight;
        public sbyte[] Bias = [];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public Matrix4x4 InversePreviousViewProjection;
        public Int4 Grid, Target, Viewport;
        public UInt4 Images, More;
        public Vector4 Tuning;
        public UInt4 Bias;
    }

    private readonly Dictionary<int, CameraState> _states = [];
    private readonly List<int> _evict = [];
    private readonly uint[] _push = new uint[2];
    private GpuShader _shader;
    private GpuComputePipeline _pipeline;
    private int _kernel; // 0 not compiled, 1 ok, -1 failed
    private IGpuDevice2? _device;
    private bool _warned;
    private Action<string>? _warn;

    private const string Fallback =
        "Variable-rate shading needs the native Vulkan backend on a GPU with VK_KHR_fragment_shading_rate; on {0} every pixel is shaded.";
    private long _frame;

    /// <summary>The quality caps (<see cref="RenderQuality.VariableRateShading"/>); null: none.</summary>
    public RenderQuality? Quality { get; init; }

    /// <summary>Where the one-line fallback and a failed kernel are logged.</summary>
    public ILogger? Log { get; init; }

    /// <summary>Whether the debug view is drawn (<see cref="VariableRateShading.DebugView"/>; tests set it).</summary>
    public bool DebugView { get; init; } = VariableRateShading.DebugView;

    /// <summary>The settings.</summary>
    public VariableRateShading Settings => settings;

    /// <summary>Whether it runs this frame.</summary>
    public bool Active { get; private set; }

    /// <summary>Rate images built this frame (tests).</summary>
    internal int Builds { get; private set; }

    /// <summary>Whether <paramref name="device"/> can: the native full tier with VRS and compute.</summary>
    internal static bool DeviceSupports(IGpuDevice? device) => device is IGpuDevice2 d && Supports(d.Caps2);

    /// <summary>Whether a v2 device with <paramref name="caps"/> can: the full tier, VRS, compute, tiles of 8 pixels or more.</summary>
    internal static bool Supports(in GpuCaps2 caps) =>
        caps.IsFull && caps.Has(GpuFeatures2.VariableRateShading | GpuFeatures2.Compute) && caps.ShadingRateTexelSize >= 8;

    /// <summary>
    /// Whether it runs: <see cref="VariableRateShadingMode.On"/>, or <see cref="VariableRateShadingMode.Auto"/> where the tier
    /// allows (<paramref name="tierAllows"/>), on a device that can; wanted where it can't, it logs <paramref name="fallback"/>
    /// once through <paramref name="warning"/> (<paramref name="warned"/> remembers).
    /// </summary>
    internal static bool Decide(VariableRateShadingMode mode, bool tierAllows, bool supported, ref bool warned, Action<string>? warning, string fallback)
    {
        var wanted = mode == VariableRateShadingMode.On || (mode == VariableRateShadingMode.Auto && tierAllows);
        if (!wanted) return false;
        if (supported) return true;
        if (!warned)
        {
            warned = true;
            warning?.Invoke(fallback);
        }
        return false;
    }

    /// <summary>Logs the fallback line: <paramref name="format"/> with the device's name for <c>{0}</c>.</summary>
    private void Warn(string format) =>
        Log?.LogWarning("{Message}", string.Format(CultureInfo.InvariantCulture, format, GpuInterop.HasDevice ? GpuInterop.Device.Name : "this device"));

    /// <summary>Decides the frame (before any camera).</summary>
    public void BeginFrame()
    {
        Builds = 0;
        var device = GpuInterop.HasDevice ? GpuInterop.Device : null;
        var supported = DeviceSupports(device);
        settings.Supported = supported;
        settings.TileSize = supported ? ((IGpuDevice2)device!).Caps2.ShadingRateTexelSize : 0;
        // Rule 7: the fallback line is a constant format, filled in only when it is logged, through a delegate made once.
        Active = Decide(settings.Mode, Quality?.VariableRateShading ?? true, supported, ref _warned, _warn ??= Warn, Fallback);
        settings.Active = Active;
        if (!Active)
        {
            if (_states.Count > 0) FreeStates();
            return;
        }
        var device2 = (IGpuDevice2)device!;
        if (!ReferenceEquals(device2, _device)) Release();
        _device = device2;
        _frame = device2.V1.Frame;
        _evict.Clear();
        foreach (var (key, s) in _states)
            if (_frame - s.LastFrame > 300) _evict.Add(key);
        foreach (var key in _evict)
        {
            Free(_states[key]);
            _states.Remove(key);
        }
    }

    /// <summary>What the kernel reads this frame for a camera (heap textures and buffers; default where it has none).</summary>
    internal readonly record struct Inputs(GpuTexture Color, GpuTexture Velocity, GpuTexture Depth, GpuBuffer FogHeader, GpuTexture FogVolume);

    /// <summary>
    /// Builds the rate image of the camera <paramref name="view"/> drawing into a <paramref name="width"/>×<paramref name="height"/>
    /// target at <paramref name="pixels"/> with <paramref name="viewProjection"/> (as drawn) and returns it for the camera's
    /// pass; default when it can't (the camera then shades every pixel). Outside any pass, before the camera begins.
    /// </summary>
    public GpuTexture Build(ICommandList cmd, in CameraView view, int width, int height, RectI pixels, in Inputs inputs, in Matrix4x4 viewProjection)
    {
        if (!Active || cmd is not ICommandListV2 { DrawsV2: true } list || _device is not { } device || !Compile(device)) return default;
        var tile = device.Caps2.ShadingRateTexelSize;
        int columns = (width + tile - 1) / tile, rows = (height + tile - 1) / tile;
        var key = view.Entity.IsAlive ? view.Entity.Id : -1;
        if (!_states.TryGetValue(key, out var s)) _states[key] = s = new CameraState();
        if (s.Rates.IsNull || s.Columns != columns || s.Rows != rows || s.TileSize != tile || s.Debug.IsNull == DebugView)
        {
            if (!Ensure(device.V1, s, columns, rows, tile)) return default;
        }
        // The targets hold last frame's picture only when this camera drew them last frame at this size.
        var valid = s.Valid && s.LastFrame == _frame - 1 && s.TargetWidth == width && s.TargetHeight == height && s.Pixels == pixels;
        var flags = 0u;
        var colorDesc = inputs.Color.IsNull ? default : device.V1.Describe(inputs.Color);
        var depthDesc = inputs.Depth.IsNull ? default : device.V1.Describe(inputs.Depth);
        if (valid && settings.Contrast && Sampled(colorDesc))
        {
            flags |= ShadingRateMath.ContrastFlag;
            if (colorDesc.Format is TextureFormat.Rgba16F or TextureFormat.Rgba32F) flags |= ShadingRateMath.HdrFlag;
        }
        if (valid && settings.Motion && !inputs.Velocity.IsNull) flags |= ShadingRateMath.MotionFlag;
        var inverted = Matrix4x4.Invert(s.PreviousViewProjection, out var inversePrevious);
        var hasFog = valid && inverted && settings.Fog && !inputs.FogHeader.IsNull && !inputs.FogVolume.IsNull && Sampled(depthDesc);
        if (hasFog) flags |= ShadingRateMath.FogFlag;
        if (settings.ScreenEdges) flags |= ShadingRateMath.EdgesFlag;
        if (DebugView) flags |= ShadingRateMath.DebugFlag;
        ulong biasAddress = 0;
        if (settings.Source is { } source)
        {
            if (s.Bias.Length != columns * rows) s.Bias = new sbyte[columns * rows];
            Array.Clear(s.Bias);
            source.Write(new ShadingRateTiles(s.Bias, columns, rows, tile, view.Entity, pixels.X, pixels.Y, pixels.Width, pixels.Height));
            var bytes = (s.Bias.Length + 15) & ~15;
            var slice = cmd.Transient(bytes, BufferUsage.Storage, out var data);
            data.Clear();
            MemoryMarshal.AsBytes(s.Bias.AsSpan()).CopyTo(data);
            biasAddress = device.DeviceAddressOf(slice.Buffer) + (ulong)slice.Offset;
            flags |= ShadingRateMath.BiasFlag;
        }
        var a = settings.Aggressiveness;
        var p = new Params
        {
            InversePreviousViewProjection = hasFog ? inversePrevious : Matrix4x4.Identity,
            Grid = new Int4(columns, rows, tile, (int)flags),
            Target = new Int4(width, height, 0, 0),
            Viewport = new Int4(pixels.X, pixels.Y, Math.Max(1, pixels.Width), Math.Max(1, pixels.Height)),
            Images = new UInt4(Index(device, inputs.Color, flags, ShadingRateMath.ContrastFlag), Index(device, inputs.Velocity, flags, ShadingRateMath.MotionFlag),
                Index(device, inputs.Depth, flags, ShadingRateMath.FogFlag), device.HeapIndexOf(s.Rates).Value),
            More = new UInt4(DebugView ? device.HeapIndexOf(s.Debug).Value : 0, hasFog ? device.HeapIndexOf(inputs.FogHeader).Value : 0,
                hasFog ? device.HeapIndexOf(inputs.FogVolume).Value : 0, (uint)ShadingRateMath.LevelOf(settings.MaxRate)),
            Tuning = new Vector4(ShadingRateMath.ContrastThreshold(a), ShadingRateMath.MotionPixels(a), ShadingRateMath.FogTransmittance(a), settings.EdgeStart),
            Bias = new UInt4((uint)biasAddress, (uint)(biasAddress >> 32), 0, 0),
        };
        var size = (Marshal.SizeOf<Params>() + 15) & ~15;
        var parameters = cmd.Transient(size, BufferUsage.Storage, out var bytesOut);
        bytesOut.Clear();
        MemoryMarshal.Write(bytesOut, in p);
        var address = device.DeviceAddressOf(parameters.Buffer) + (ulong)parameters.Offset;
        if (DebugView) cmd.BeginComputePass([StorageBinding.Of(0, s.Rates), StorageBinding.Of(1, s.Debug)], PassName);
        else cmd.BeginComputePass([StorageBinding.Of(0, s.Rates)], PassName);
        try
        {
            Span<HeapUse> uses = stackalloc HeapUse[5];
            var n = 0;
            if ((flags & ShadingRateMath.ContrastFlag) != 0) uses[n++] = HeapUse.Sampled(inputs.Color);
            if ((flags & ShadingRateMath.MotionFlag) != 0) uses[n++] = HeapUse.Sampled(inputs.Velocity);
            if (hasFog)
            {
                uses[n++] = HeapUse.Sampled(inputs.Depth);
                uses[n++] = HeapUse.Read(inputs.FogHeader);
                uses[n++] = HeapUse.Sampled(inputs.FogVolume);
            }
            list.UseHeap(uses[..n]);
            (_push[0], _push[1]) = ((uint)address, (uint)(address >> 32));
            list.PushConstants(MemoryMarshal.AsBytes(_push.AsSpan()));
            cmd.BindComputePipeline(_pipeline);
            cmd.Dispatch(columns, rows);
        }
        finally
        {
            cmd.EndComputePass();
        }
        Builds++;
        s.PreviousViewProjection = viewProjection;
        s.Pixels = pixels;
        (s.TargetWidth, s.TargetHeight) = (width, height);
        s.LastFrame = _frame;
        s.Valid = true;
        return s.Rates;
    }

    private static bool Sampled(in TextureDesc desc) =>
        desc.Width > 0 && (desc.Usage & TextureUsage.Sampled) != 0 && Math.Max(1, desc.SampleCount) == 1;

    private static uint Index(IGpuDevice2 device, GpuTexture texture, uint flags, uint flag) => (flags & flag) != 0 ? device.HeapIndexOf(texture).Value : 0u;

    /// <summary>
    /// Draws the debug view of <paramref name="view"/>'s rate image over <paramref name="output"/> (after the camera and its
    /// post stack, outside any pass): each tile tinted by its rate.
    /// </summary>
    public void DrawDebug(in CameraView view, in RenderSurface output, Batch2D batch)
    {
        if (!Active || !DebugView || view.ViewportWidth <= 0 || view.ViewportHeight <= 0) return;
        var key = view.Entity.IsAlive ? view.Entity.Id : -1;
        if (!_states.TryGetValue(key, out var s) || s.LastFrame != _frame || s.Debug.IsNull) return;
        float gridWidth = s.Columns * s.TileSize, gridHeight = s.Rows * s.TileSize;
        float u0 = s.Pixels.X / gridWidth, v0 = s.Pixels.Y / gridHeight;
        float u1 = (s.Pixels.X + s.Pixels.Width) / gridWidth, v1 = (s.Pixels.Y + s.Pixels.Height) / gridHeight;
        batch.Begin(Batch2D.ForSurface(output));
        try
        {
            float x = view.ViewportX, y = view.ViewportY, w = view.ViewportWidth, h = view.ViewportHeight;
            batch.CheckRenderBatchLimit(4);
            batch.SetTexture(s.Debug);
            batch.BeginPrimitive(Batch2D.Quads);
            batch.SetColor(255, 255, 255, 255);
            batch.TexCoord(u0, v0);
            batch.Vertex2(x, y);
            batch.TexCoord(u0, v1);
            batch.Vertex2(x, y + h);
            batch.TexCoord(u1, v1);
            batch.Vertex2(x + w, y + h);
            batch.TexCoord(u1, v0);
            batch.Vertex2(x + w, y);
            batch.EndPrimitive();
        }
        finally
        {
            batch.End();
        }
    }

    private bool Ensure(IGpuDevice device, CameraState s, int columns, int rows, int tile)
    {
        Free(s);
        s.Rates = device.CreateTexture(new TextureDesc(columns, rows, TextureFormat.R8Uint, TextureUsage.Storage | TextureUsage.ShadingRate, Name: "shading rate image"));
        if (DebugView)
            s.Debug = device.CreateTexture(new TextureDesc(columns, rows, TextureFormat.Rgba8, TextureUsage.Storage | TextureUsage.Sampled, Name: "shading rate debug view"));
        (s.Columns, s.Rows, s.TileSize, s.Valid) = (columns, rows, tile, false);
        if (!s.Rates.IsNull && (!DebugView || !s.Debug.IsNull)) return true;
        Free(s);
        return false;
    }

    /// <summary>Compiles the kernel on first use; false (logged once) when it fails.</summary>
    private bool Compile(IGpuDevice2 device)
    {
        if (_kernel != 0) return _kernel > 0;
        var result = device.CreateComputeShader2(new ComputeShaderDesc2(LitShader.ReadResourceRaw(KernelFile), KernelFile));
        if (!result.Ok)
        {
            _kernel = -1;
            Log?.LogWarning("The variable-rate shading kernel {Kernel} failed to compile; every pixel is shaded. {Log}", KernelFile, result.Log);
            return false;
        }
        _shader = result.Shader;
        _pipeline = device.GetComputePipeline2(new ComputePipelineDesc(_shader));
        _kernel = 1;
        return true;
    }

    private static void Free(CameraState s)
    {
        GpuInterop.Destroy(s.Rates);
        GpuInterop.Destroy(s.Debug);
        s.Rates = s.Debug = default;
        s.Columns = s.Rows = 0;
        s.Valid = false;
    }

    private void FreeStates()
    {
        foreach (var s in _states.Values) Free(s);
        _states.Clear();
    }

    /// <summary>Frees the kernel and the images (shutdown, or another device).</summary>
    public void Release()
    {
        FreeStates();
        if (_kernel == 1 && GpuInterop.HasDevice) GpuInterop.Device.Destroy(_shader);
        _kernel = 0;
        _shader = default;
        _device = null;
    }

    /// <summary>Starts a frame on <paramref name="device"/> as <see cref="BeginFrame"/> would where it runs (tests: no attached device).</summary>
    internal void BeginForTests(IGpuDevice2 device, long frame)
    {
        _device = device;
        _frame = frame;
        Active = settings.Active = true;
        settings.Supported = Supports(device.Caps2);
        Builds = 0;
    }

    /// <summary>A camera's rate image for tests (default when it has none).</summary>
    internal GpuTexture RatesOf(int camera) => _states.TryGetValue(camera, out var s) ? s.Rates : default;

    /// <summary>An <c>ivec4</c>.</summary>
    private readonly record struct Int4(int X, int Y, int Z, int W);

    /// <summary>A <c>uvec4</c>.</summary>
    private readonly record struct UInt4(uint X, uint Y, uint Z, uint W);
}

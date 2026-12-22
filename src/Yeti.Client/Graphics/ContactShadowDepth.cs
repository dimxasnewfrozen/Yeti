using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// The contact shadows' depth (M24 A4, <see cref="ContactShadows"/>): after each 3D camera draws, a compute pass copies
/// its depth as linear view depth into a per-camera R32F texture (the shared Hi-Z kernel at one texel per block, as the
/// reflections' level 0), with the view it was drawn with; the next frame's lit draws of that camera march their rays
/// through it (<see cref="MeshDraw.SetContactShadows"/>). Native full tier only (the kernel's v2 twin).
/// </summary>
internal sealed class ContactShadowDepth
{
    /// <summary>An A/B switch for measurements: <c>1</c> turns contact shadows on with their defaults where the game left them off, <c>0</c> off.</summary>
    public const string EnableVariable = "YETI_CONTACT_SHADOWS";

    private const string Kernel = "foliage_hiz_depth.comp";
    private const int EvictFrames = 120;

    internal sealed class CameraState
    {
        public GpuTexture Depth;
        public int Width, Height;
        public long Frame = long.MinValue;
        public Matrix4x4 View, Projection;
    }

    private readonly Dictionary<int, CameraState> _states = [];
    private readonly List<int> _evict = [];
    private IGpuDevice? _device;
    private GpuShader _shader;
    private ShaderReflection? _reflection;
    private KernelTwin? _twin;
    private byte[] _block = [];
    private int _compiled; // 0 not yet, 1 ok, -1 failed

    /// <summary>Where a failed kernel is logged.</summary>
    public ILogger? Log { get; set; }

    /// <summary>The A/B switch's value (<see cref="EnableVariable"/>): null when unset.</summary>
    public bool? Switch { get; init; } = Environment.GetEnvironmentVariable(EnableVariable) switch { "1" => true, "0" => false, _ => null };

    /// <summary>Depth copies made (tests, stats).</summary>
    internal int Copies { get; private set; }

    /// <summary>The settings in effect: <paramref name="settings"/>, the A/B switch and the quality tier applied.</summary>
    public ContactShadows Effective(in ContactShadows settings, RenderQuality? quality)
    {
        var s = settings;
        if (Switch == true && !s.Enabled) s = new ContactShadows();
        if (Switch == false || !(quality?.ContactShadows ?? true)) s.Enabled = false;
        return s;
    }

    /// <summary>Whether <paramref name="device"/> can: the native full tier with compute.</summary>
    internal static bool Supports(IGpuDevice? device) => device is IGpuDevice2 { Caps2.IsFull: true } d && d.Caps2.Has(GpuFeatures2.Compute);

    /// <summary>
    /// The view for camera <paramref name="camera"/>'s lit draws this frame: its depth from last frame, if it drew one at
    /// the same size; null otherwise (the first frame, a resize, a camera that skipped a frame).
    /// </summary>
    public ContactShadowView? View(int camera, RectI viewport, in ContactShadows settings, bool temporal)
    {
        var device = _device;
        if (device == null || camera < 0 || !_states.TryGetValue(camera, out var state) || state.Depth.IsNull) return null;
        if (state.Frame != device.Frame - 1 || state.Width != viewport.Width || state.Height != viewport.Height) return null;
        var (contact, fade) = ContactShadowMath.Pack(settings, device.Frame, temporal);
        return new ContactShadowView(state.Depth, state.View * state.Projection, ContactShadowMath.DepthRow(state.View), contact, fade, state.Width, state.Height);
    }

    /// <summary>
    /// Copies the camera's depth (after its pass, outside any pass) for next frame's view, if it can be read: sampled, one
    /// sample, on a device that can. <paramref name="view"/> is the camera's view state as drawn (raylib order).
    /// </summary>
    public void Capture(IGpuDevice device, int camera, GpuTexture depth, in ViewState view)
    {
        if (camera < 0 || depth.IsNull || !Supports(device) || GpuInterop.Commands(device) is not { } cmd || cmd is not ICommandListV2 { DrawsV2: true } list) return;
        if (!ReferenceEquals(device, _device))
        {
            Release();
            _device = device;
        }
        if (_compiled == 0) Compile(device);
        if (_compiled < 0 || _twin == null) return;
        var desc = device.Describe(depth);
        var vp = view.Viewport;
        if ((desc.Usage & TextureUsage.Sampled) == 0 || desc.SampleCount > 1 || vp.Width <= 0 || vp.Height <= 0 || vp.X < 0 || vp.Y < 0
            || vp.X + vp.Width > desc.Width || vp.Y + vp.Height > desc.Height) return;
        var state = StateOf(device, camera, vp.Width, vp.Height);
        state.View = Matrix4x4.Transpose(view.View);
        state.Projection = Matrix4x4.Transpose(view.Projection);
        Matrix4x4.Invert(state.Projection, out var inverse);

        ReadOnlySpan<StorageBinding> writes = [StorageBinding.Of(0, state.Depth)];
        cmd.BeginComputePass(writes, "contact shadow depth");
        var u = new UniformWriter(_shader, _reflection!, _block);
        u.Set(_reflection!.Find("source"), vp.X, vp.Y, vp.Width, vp.Height);
        u.Set(_reflection.Find("size"), vp.Width, vp.Height);
        u.Set(_reflection.Find("inverseProjection"), Matrix4x4.Transpose(inverse));
        u.Set(_reflection.Find("block"), 1);
        u.Set(_reflection.Find("nearest"), 1);
        var unit = _reflection.FindTexture("sceneDepth");
        _twin.Dispatch(cmd, list, _block, [new TextureBinding(unit, depth)], writes, writes, (vp.Width + 7) / 8, (vp.Height + 7) / 8, 1, device.Frame);
        cmd.EndComputePass();
        Copies++;
    }

    /// <summary>Camera <paramref name="camera"/>'s state, used this frame, with its depth texture at the viewport's size.</summary>
    internal CameraState StateOf(IGpuDevice device, int camera, int width, int height)
    {
        if (!_states.TryGetValue(camera, out var state)) _states[camera] = state = new CameraState();
        if (state.Depth.IsNull || state.Width != width || state.Height != height)
        {
            if (!state.Depth.IsNull) device.Destroy(state.Depth);
            state.Depth = device.CreateTexture(new TextureDesc(width, height, TextureFormat.R32F, TextureUsage.Sampled | TextureUsage.Storage,
                Name: "contact shadow depth"));
            state.Width = width;
            state.Height = height;
        }
        state.Frame = device.Frame;
        return state;
    }

    private void Compile(IGpuDevice device)
    {
        _compiled = -1;
        var result = device.CreateComputeShader(new ComputeShaderDesc(GpuFoliage.PrepareKernel(Kernel, device.Conventions), Kernel));
        if (!result.Ok)
        {
            Log?.LogWarning("The contact shadows' depth kernel failed to compile; contact shadows are off. {Log}", result.Log);
            return;
        }
        _shader = result.Shader;
        _reflection = result.Reflection!;
        _block = new byte[Math.Max(16, _reflection.BlockSize)];
        _twin = KernelTwin.Create(device, Kernel, _reflection, Log);
        if (_twin != null) _compiled = 1;
    }

    /// <summary>Frees the depth of cameras that haven't drawn with contact shadows for a while. Call once per frame.</summary>
    internal void Evict(IGpuDevice device)
    {
        if (_states.Count == 0) return;
        _evict.Clear();
        foreach (var (key, state) in _states)
            if (device.Frame - state.Frame > EvictFrames) _evict.Add(key);
        foreach (var key in _evict)
        {
            if (!_states[key].Depth.IsNull) device.Destroy(_states[key].Depth);
            _states.Remove(key);
        }
    }

    /// <summary>Frees every GPU resource (shutdown, or another device).</summary>
    public void Release()
    {
        if (_device != null)
        {
            foreach (var state in _states.Values)
                if (!state.Depth.IsNull) _device.Destroy(state.Depth);
            if (!_shader.IsNull) _device.Destroy(_shader);
            _twin?.Release(_device);
        }
        _states.Clear();
        _shader = default;
        _reflection = null;
        _twin = null;
        _compiled = 0;
        _device = null;
    }
}

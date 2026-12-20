using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// A full-viewport fragment pass inside an open render pass (M22 S2: the image-based lighting bakes): one triangle that
/// covers the viewport in clip space, so <c>sky.vert</c>'s <c>fragNdc</c> spans it from -1 to 1 (-1 on its first memory
/// row on every backend). No blending, depth or culling.
/// </summary>
internal static class FullscreenPass
{
    /// <summary>The vertex layout: a position stream (vec3 at location 0).</summary>
    public static readonly VertexLayout Layout = new([new VertexStream(12, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float3, 0))]);

    private static readonly Vector3[] Triangle = [new(-1f, -1f, 0f), new(3f, -1f, 0f), new(-1f, 3f, 0f)];

    /// <summary>Binds <paramref name="program"/>'s pipeline for <paramref name="targets"/>, the viewport and scissor, and the triangle.</summary>
    public static void Begin(ICommandList cmd, IGpuDevice device, GpuProgram program, TargetFormats targets, RectI viewport)
    {
        cmd.BindPipeline(device.GetPipeline(new PipelineDesc(program.Handle, Layout, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None,
            FrontCcw: true, ColorMask.All, targets, 1)));
        cmd.SetViewport(viewport);
        cmd.SetScissor(viewport);
        var slice = cmd.Transient(Triangle.Length * 12, BufferUsage.Vertex, out var data);
        MemoryMarshal.AsBytes(Triangle.AsSpan()).CopyTo(data);
        cmd.BindVertexBuffers(0, [slice]);
    }

    /// <summary>Changes the viewport (and scissor) of the bound pass.</summary>
    public static void Viewport(ICommandList cmd, RectI viewport)
    {
        cmd.SetViewport(viewport);
        cmd.SetScissor(viewport);
    }

    /// <summary>Draws the triangle.</summary>
    public static void Draw(ICommandList cmd) => cmd.Draw(3);
}

/// <summary>
/// Image-based lighting (M22 S2, D-076 D2): the atlas the lit shaders sample on unit 12 (<see cref="IblAtlas"/>), the
/// sky's bake and the reflection probes' filtering. Fragment passes only, so it runs on every backend. Each bake takes
/// two frames: a capture into an octahedral environment (the sky, or a probe's six views resampled), then, the next
/// frame, its mipmaps and the filtering of every level into the environment's atlas row. The BRDF lookup table is drawn
/// once, with the first sky bake. Main thread, outside render passes.
/// </summary>
internal sealed class IblRenderer
{
    /// <summary>The number of GGX samples per texel of the specular levels above 0, and of the irradiance.</summary>
    public const int SpecularSamples = 48, IrradianceSamples = 64, LutSamples = 256;

    private GpuProgram? _filter;
    private int _locMode, _locRoughness, _locSourceSize, _locSamples;
    private GpuTexture _atlas, _skyEnv, _probeEnv, _faces, _facesDepth;
    private int _rows, _faceSize;
    private bool _atlasCleared, _lutDone;
    private int _skyStage; // 0 idle, 1 captured: filter at the next frame
    private int _skyHash, _capturedHash;
    private long _lastCapture = long.MinValue / 2;
    private int _probeStage, _probeRow = -1;

    /// <summary>Whether the filter program compiled (the bakes run).</summary>
    public bool Ok => _filter != null;

    /// <summary>The atlas (default until the first bake).</summary>
    public GpuTexture Atlas => _atlas;

    /// <summary>The atlas's rows: 1 (the sky) plus the probe rows.</summary>
    public int Rows => _rows;

    /// <summary>Whether row 0 holds a baked sky.</summary>
    public bool SkyReady { get; private set; }

    /// <summary>Sky bakes finished (for tests and stats).</summary>
    public int SkyBakes { get; private set; }

    /// <summary>Probe bakes finished.</summary>
    public int ProbeBakes { get; private set; }

    /// <summary>The probe row being baked (its capture done, its filtering at the next frame), or -1.</summary>
    public int PendingProbeRow => _probeStage == 1 ? _probeRow : -1;

    /// <summary>Compiles the filter program (sky.vert + ibl_filter.frag).</summary>
    public void Load(ILogger log)
    {
        _filter = GpuProgram.Compile(LitShader.ReadResource("sky.vert"), LitShader.ReadResource("ibl_filter.frag"), "", "ibl filter", out var glsl);
        if (_filter == null)
        {
            log.LogWarning("The image-based lighting filter shader failed to compile; PBR surfaces use the hemispheric ambient. {Log}", glsl);
            return;
        }
        _locMode = _filter.Find("mode");
        _locRoughness = _filter.Find("roughness");
        _locSourceSize = _filter.Find("sourceSize");
        _locSamples = _filter.Find("samples");
    }

    /// <summary>Frees the programs and textures.</summary>
    public void Unload()
    {
        _filter?.Release();
        _filter = null;
        Free();
    }

    private void Free()
    {
        GpuInterop.Destroy(_atlas);
        GpuInterop.Destroy(_skyEnv);
        GpuInterop.Destroy(_probeEnv);
        GpuInterop.Destroy(_faces);
        GpuInterop.Destroy(_facesDepth);
        _atlas = _skyEnv = _probeEnv = _faces = _facesDepth = default;
        _rows = _faceSize = 0;
        _atlasCleared = _lutDone = false;
        SkyReady = false;
        _skyStage = _probeStage = 0;
        _capturedHash = 0;
    }

    /// <summary>
    /// Makes sure the atlas has room for <paramref name="probeRows"/> probe rows (re-creating it, which drops every
    /// baked environment, when the count changes). True when the atlas exists.
    /// </summary>
    public bool Ensure(IGpuDevice device, int probeRows)
    {
        var rows = 1 + Math.Max(0, probeRows);
        if (!_atlas.IsNull && rows == _rows) return true;
        GpuInterop.Destroy(_atlas);
        _atlas = device.CreateTexture(new TextureDesc(IblAtlas.RowWidth, IblAtlas.RowHeight * rows, TextureFormat.Rgba16F,
            TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "ibl atlas"));
        device.SetTextureSampler(_atlas, SamplerDesc.ClampedLinear);
        _rows = rows;
        _atlasCleared = _lutDone = false;
        SkyReady = false;
        _skyStage = 0;
        _capturedHash = 0;
        if (_skyEnv.IsNull) _skyEnv = CreateEnvironment(device, "ibl sky environment");
        return true;
    }

    private static GpuTexture CreateEnvironment(IGpuDevice device, string name)
    {
        var size = IblAtlas.EnvironmentSize;
        var texture = device.CreateTexture(new TextureDesc(size, size, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget,
            GpuInterop.FullMipLevels(size, size), Name: name));
        device.SetTextureSampler(texture, new SamplerDesc(Filter.Linear, Filter.Linear, MipFilter.Linear, WrapMode.Clamp, WrapMode.Clamp));
        return texture;
    }

    /// <summary>Forgets the sky (no sky this frame): the lit shaders fall back to the hemispheric ambient.</summary>
    public void DropSky()
    {
        SkyReady = false;
        _skyStage = 0;
        _capturedHash = 0;
    }

    /// <summary>
    /// The sky's step this frame: filter last frame's capture into row 0 (and the lookup table the first time; returns
    /// true), or, when the sky changed (<paramref name="hash"/>) and at least <paramref name="minFrames"/> frames passed
    /// since the last capture, hand back the environment to capture into now (<paramref name="captureInto"/>; call
    /// <see cref="SkyCaptured"/> once drawn).
    /// </summary>
    public bool StepSky(ICommandList cmd, IGpuDevice device, long frame, int hash, int minFrames, out GpuTexture captureInto)
    {
        captureInto = default;
        if (!Ok || _atlas.IsNull) return false;
        if (_skyStage == 1)
        {
            cmd.GenerateMipmaps(_skyEnv);
            FilterRow(cmd, device, _skyEnv, row: 0, lut: !_lutDone);
            _lutDone = true;
            _skyStage = 0;
            _skyHash = _capturedHash;
            SkyReady = true;
            SkyBakes++;
            return true;
        }
        if (SkyReady && hash == _skyHash) return false;
        if (frame - _lastCapture < Math.Clamp(minFrames, 1, 600)) return false;
        captureInto = _skyEnv;
        return false;
    }

    /// <summary>Records that the sky of <paramref name="hash"/> was captured at <paramref name="frame"/>: its filtering follows at the next frame.</summary>
    public void SkyCaptured(int hash, long frame)
    {
        _capturedHash = hash;
        _lastCapture = frame;
        _skyStage = 1;
    }

    /// <summary>
    /// A probe's capture views, a 3 × 2 grid of <paramref name="faceSize"/> squares (colour HDR, depth), made on first use
    /// or when the size changes.
    /// </summary>
    public (GpuTexture Color, GpuTexture Depth) Faces(IGpuDevice device, int faceSize)
    {
        if (_faces.IsNull || _faceSize != faceSize)
        {
            GpuInterop.Destroy(_faces);
            GpuInterop.Destroy(_facesDepth);
            _faces = device.CreateTexture(new TextureDesc(3 * faceSize, 2 * faceSize, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget,
                Name: "probe faces"));
            device.SetTextureSampler(_faces, SamplerDesc.ClampedLinear);
            _facesDepth = device.CreateTexture(new TextureDesc(3 * faceSize, 2 * faceSize, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget,
                Name: "probe faces depth"));
            _faceSize = faceSize;
        }
        return (_faces, _facesDepth);
    }

    /// <summary>
    /// After a probe's six views were drawn into <see cref="Faces"/>: resamples them into the probe environment (an
    /// octahedral map in linear light); its filtering into <paramref name="row"/> follows at the next frame
    /// (<see cref="StepProbe"/>).
    /// </summary>
    public void CaptureProbe(ICommandList cmd, IGpuDevice device, int row)
    {
        if (!Ok || _faces.IsNull) return;
        if (_probeEnv.IsNull) _probeEnv = CreateEnvironment(device, "ibl probe environment");
        var size = IblAtlas.EnvironmentSize;
        cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(_probeEnv, LoadOp.Clear, StoreOp.Store, new Color(0, 0, 0, 255)), Name: "probe capture"));
        FullscreenPass.Begin(cmd, device, _filter!, new TargetFormats(TextureFormat.Rgba16F), new RectI(0, 0, size, size));
        cmd.BindTextures([new TextureBinding(0, _faces, device.GetSampler(SamplerDesc.ClampedLinear))]);
        Uniforms(mode: 3, roughness: 0f, sourceSize: _faceSize, samples: 1);
        FullscreenPass.Draw(cmd);
        cmd.EndRenderPass();
        _probeRow = row;
        _probeStage = 1;
    }

    /// <summary>The probe's step this frame: filter last frame's capture into its row. Returns the row, or -1.</summary>
    public int StepProbe(ICommandList cmd, IGpuDevice device)
    {
        if (_probeStage != 1 || !Ok || _atlas.IsNull) return -1;
        _probeStage = 0;
        if (_probeRow <= 0 || _probeRow >= _rows) return -1;
        cmd.GenerateMipmaps(_probeEnv);
        FilterRow(cmd, device, _probeEnv, _probeRow, lut: false);
        ProbeBakes++;
        return _probeRow;
    }

    /// <summary>The atlas rows' render pass: one pass on the atlas, a viewport per tile.</summary>
    private void FilterRow(ICommandList cmd, IGpuDevice device, GpuTexture source, int row, bool lut)
    {
        // The first pass on a new atlas clears it, so unbaked rows read black rather than undefined memory.
        var load = _atlasCleared ? LoadOp.Load : LoadOp.Clear;
        _atlasCleared = true;
        cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(_atlas, load, StoreOp.Store, new Color(0, 0, 0, 0)), Name: "ibl filter"));
        FullscreenPass.Begin(cmd, device, _filter!, new TargetFormats(TextureFormat.Rgba16F), IblAtlas.Level(row, 0));
        cmd.BindTextures([new TextureBinding(0, source, device.GetSampler(new SamplerDesc(Filter.Linear, Filter.Linear, MipFilter.Linear, WrapMode.Clamp, WrapMode.Clamp)))]);
        for (var level = 0; level < IblAtlas.Levels; level++)
        {
            FullscreenPass.Viewport(cmd, IblAtlas.Level(row, level));
            Uniforms(0, IblAtlas.Roughness(level), IblAtlas.EnvironmentSize, level == 0 ? 1 : SpecularSamples);
            FullscreenPass.Draw(cmd);
        }
        FullscreenPass.Viewport(cmd, IblAtlas.Irradiance(row));
        Uniforms(1, 1f, IblAtlas.EnvironmentSize, IrradianceSamples);
        FullscreenPass.Draw(cmd);
        if (lut)
        {
            FullscreenPass.Viewport(cmd, IblAtlas.Lut);
            Uniforms(2, 0f, IblAtlas.LutSize, LutSamples);
            FullscreenPass.Draw(cmd);
        }
        cmd.EndRenderPass();
    }

    private void Uniforms(int mode, float roughness, float sourceSize, int samples)
    {
        var w = _filter!.Begin();
        w.Set(_locMode, mode);
        w.Set(_locRoughness, roughness);
        w.Set(_locSourceSize, sourceSize);
        w.Set(_locSamples, samples);
        _filter.Push(w);
    }
}

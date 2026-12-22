using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// Draws a camera's <see cref="Sky"/> as a full-viewport quad at the far plane, right after the camera clears (called by
/// <see cref="Renderer3D.DrawView"/>), with depth test and writes off so the scene draws over it.
/// </summary>
internal sealed class SkyRenderer(Textures textures)
{
    /// <summary>
    /// The first texture unit the sky's images use (5..10). The sky draws before the scene, so it borrows the custom units
    /// 5..8 and units 9..10, which carry the motion data and last frame's bones only later, while the scene draws.
    /// </summary>
    public const int FirstUnit = TextureUnits.FirstFree;

    /// <summary>The define that turns sky.frag into the image-based lighting capture (M22 S2).</summary>
    public const string CaptureDefine = "#define YETI_SKY_CAPTURE 1\n";

    /// <summary>A sky program and its uniform members.</summary>
    private sealed class SkyProgram(GpuProgram program)
    {
        public readonly GpuProgram Program = program;
        public readonly int InvViewProj = program.Find("invViewProj"), Mode = program.Find("mode"), Zenith = program.Find("zenith"),
            Horizon = program.Find("horizon"), Ground = program.Find("ground"), Curve = program.Find("horizonCurve"), SunDir = program.Find("sunDir"),
            SunColor = program.Find("sunColor"), SunCos = program.Find("sunCos"), SunGlow = program.Find("sunGlow"), Rotation = program.Find("rotation"),
            Tint = program.Find("tint"), Fog = program.Find("fog");
        // panorama and faces[0..5] read units 5 and 5..10 from the device's table (TextureUnits).
    }

    private SkyProgram? _sky, _capture;
    private bool _ok;
    private readonly FullscreenPassV2 _captureV2 = new(LitInterface2.Sky);
    private readonly BufferSlice[] _quad = new BufferSlice[1];

    /// <summary>The camera quad's six vertices (two triangles, as the batch splits a quad: 0 1 2, 0 2 3), in clip space.</summary>
    private static readonly Vector3[] Quad = [new(-1f, -1f, 0f), new(1f, -1f, 0f), new(1f, 1f, 0f), new(-1f, -1f, 0f), new(1f, 1f, 0f), new(-1f, 1f, 0f)];

    /// <summary>Sky draws made with the v2 twin (M23 A6d; tests).</summary>
    public int V2Draws { get; private set; }

    /// <summary>The capture's v2 draws (tests).</summary>
    internal FullscreenPassV2 CaptureV2 => _captureV2;

    /// <summary>The camera sky's program (tests), or null before <see cref="Load"/>.</summary>
    internal GpuProgram? CameraProgram => _sky?.Program;

    /// <summary>The capture's program (tests), or null.</summary>
    internal GpuProgram? CaptureProgram => _capture?.Program;

    /// <summary>Whether the image-based lighting capture program compiled.</summary>
    public bool CanCapture => _capture != null;

    public void Load(ILogger log)
    {
        var shader = GpuProgram.Compile(LitShader.ReadResource("sky.vert"), LitShader.ReadResource("sky.frag"), "", "sky", out var glsl);
        _ok = shader != null;
        if (!_ok)
        {
            log.LogWarning("The built-in sky shader failed to compile; Sky components are ignored. {Log}", glsl);
            return;
        }
        _sky = new SkyProgram(shader!);
        var capture = GpuProgram.Compile(LitShader.ReadResource("sky.vert"), LitShader.ReadResource("sky.frag"), CaptureDefine, "sky capture", out glsl);
        if (capture == null) log.LogWarning("The sky capture shader failed to compile; image-based lighting is off. {Log}", glsl);
        else _capture = new SkyProgram(capture);
        // M23 A6d: on the native device's full tier the sky and its capture draw through their v2 twins (LitInterface2.Sky).
        AttachTwins(_sky.Program, _capture?.Program, log);
    }

    /// <summary>Compiles the v2 twins of the sky program and its capture (full tier only; see <see cref="LitInterface2.AttachTwin"/>).</summary>
    internal static void AttachTwins(GpuProgram sky, GpuProgram? capture, ILogger? log)
    {
        LitInterface2.AttachTwin(sky, V2ProgramKind.Plain, false, "sky.vert", "sky.frag", "", "sky (v2)", log, LitInterface2.Sky);
        if (capture != null)
            LitInterface2.AttachTwin(capture, V2ProgramKind.Plain, false, "sky.vert", "sky.frag", "", "sky capture (v2)", log, LitInterface2.Sky, CaptureDefine);
    }

    public void Unload()
    {
        _sky?.Program.Release();
        _capture?.Program.Release();
        _ok = false;
        _sky = _capture = null;
    }

    /// <summary>
    /// sky.frag's <c>fog</c>: the fog colour as the lit shaders mix it, and 1 when the sky shows it below the horizon
    /// (<see cref="Sky.FogBelowHorizon"/> with fog on); zero otherwise.
    /// </summary>
    internal static Vector4 FogBelowHorizon(in Sky sky, Fog? fog) =>
        sky.FogBelowHorizon && fog is { } f ? new Vector4(LitShader.ToVector(f.Color, 1f), 1f) : Vector4.Zero;

    /// <summary>
    /// Draws <paramref name="sky"/> for a camera whose view and (surface) projection are <paramref name="view"/> and
    /// <paramref name="projection"/>. <paramref name="sunTravel"/>/<paramref name="sunColor"/> are the scene's sun light
    /// (direction of travel; color times intensity), used with <see cref="Sky.SunFromLight"/> when
    /// <paramref name="hasSun"/>. With <paramref name="fog"/> and <see cref="Sky.FogBelowHorizon"/>, the sky below the horizon is the fog colour (infinitely far,
    /// fully fogged ground). Must run inside the camera's viewport, before anything else is drawn.
    /// </summary>
    /// <remarks>
    /// The quad draws through <paramref name="batch"/> in the camera's pass on the device (<paramref name="camera"/>, M19
    /// S7d: no depth test or write, both faces, the images on their units through a clamped sampler); nothing without
    /// an open camera.
    /// </remarks>
    public void Draw(in Sky sky, in Matrix4x4 view, in Matrix4x4 projection, bool hasSun, Vector3 sunTravel, Vector3 sunColor,
        Batch3D batch, MeshDraw camera, Fog? fog = null)
    {
        if (!_ok || !sky.Enabled || !camera.InCamera) return;
        Span<GpuTexture> faces = stackalloc GpuTexture[6];
        var mode = Images(sky, out var panorama, faces);
        Matrix4x4.Invert(view * projection, out var inverse);
        var v2 = _sky!.Program.V2 != null && camera.DrawsV2;
        Push(_sky!, sky, mode, inverse, hasSun, sunTravel, sunColor, fog, disk: true, v2);
        if (v2 && DrawV2(camera, mode, panorama, faces)) return;

        batch.Begin(Batch3DTarget.ForCamera(camera), DepthState.None, twoSided: true);
        batch.SetShader(_sky!.Program);
        var clamped = GpuInterop.Device.GetSampler(SamplerDesc.ClampedLinear);
        if (mode == SkyMode.Panorama) batch.Core.SetExtraTexture(FirstUnit, panorama, clamped);
        else if (mode == SkyMode.Cubemap)
            for (var i = 0; i < 6; i++) batch.Core.SetExtraTexture(FirstUnit + i, faces[i], clamped);
        batch.ClipQuad();
        batch.End();
    }

    /// <summary>Puts the images <paramref name="mode"/> samples in <paramref name="bindings"/>, from <see cref="FirstUnit"/>; returns how many.</summary>
    private static int Bind(Span<TextureBinding> bindings, SkyMode mode, GpuTexture panorama, ReadOnlySpan<GpuTexture> faces, GpuSampler sampler)
    {
        var n = 0;
        if (mode == SkyMode.Panorama) bindings[n++] = new TextureBinding(FirstUnit, panorama, sampler);
        else if (mode == SkyMode.Cubemap)
            for (var i = 0; i < 6; i++) bindings[n++] = new TextureBinding(FirstUnit + i, faces[i], sampler);
        return n;
    }

    /// <summary>
    /// The camera's sky with the v2 twin (M23 A6d): the batch's quad (two triangles, no depth test or write, both faces,
    /// alpha blending) through the camera's custom v2 path, its values and images in one draw record. False when the
    /// camera can't draw it (nothing is bound): the batch draws it.
    /// </summary>
    private bool DrawV2(MeshDraw camera, SkyMode mode, GpuTexture panorama, ReadOnlySpan<GpuTexture> faces)
    {
        var program = _sky!.Program;
        var pipeline = camera.Pipeline(program.Handle, FullscreenPass.Layout, twoSided: true) with { Blend = BlendState.Alpha, Depth = DepthState.None };
        // The quad in the frame's ring; the camera's custom path binds it.
        var cmd = camera.CameraCommands;
        if (cmd == null) return false;
        _quad[0] = cmd.Transient(Quad.Length * 12, BufferUsage.Vertex, out var data);
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(Quad.AsSpan()).CopyTo(data);
        if (!camera.BindCustomV2(program, pipeline, _quad, default, IndexFormat.UInt16)) return false;
        var clamped = GpuInterop.Device.GetSampler(SamplerDesc.ClampedLinear);
        Span<TextureBinding> bindings = stackalloc TextureBinding[6];
        var n = Bind(bindings, mode, panorama, faces, clamped);
        camera.CustomRecordV2(bindings[..n]);
        camera.DrawCustomV2(Quad.Length);
        camera.CountDraws(1);
        V2Draws++;
        return true;
    }

    /// <summary>
    /// Draws <paramref name="sky"/> as seen from everywhere into <paramref name="target"/> (an octahedral map, linear
    /// light, no sun disk: the direct light already has the sun) for the image-based lighting bake (M22 S2): one render
    /// pass on <paramref name="cmd"/>, outside any other. False when the capture program isn't available.
    /// </summary>
    public bool Capture(ICommandList cmd, IGpuDevice device, GpuTexture target, int size, in Sky sky, bool hasSun, Vector3 sunTravel, Vector3 sunColor,
        Fog? fog)
    {
        if (_capture == null) return false;
        Span<GpuTexture> faces = stackalloc GpuTexture[6];
        var mode = Images(sky, out var panorama, faces);
        cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(target, LoadOp.Clear, StoreOp.Store, new Color(0, 0, 0, 255)), Name: "sky capture"));
        var rect = new RectI(0, 0, size, size);
        var clamped = device.GetSampler(SamplerDesc.ClampedLinear);
        Span<TextureBinding> bindings = stackalloc TextureBinding[6];
        var n = Bind(bindings, mode, panorama, faces, clamped);
        var formats = new TargetFormats(device.Describe(target).Format);
        if (FullscreenPassV2.For(cmd, _capture.Program) is { } list)
        {
            // M23 A6d: the capture's v2 twin, its values in a draw record.
            _captureV2.Begin(cmd, list, _capture.Program, formats, rect, bindings[..n]);
            Push(_capture, sky, mode, Matrix4x4.Identity, hasSun, sunTravel, sunColor, fog, disk: false, v2: true);
            _captureV2.Draw(cmd, list, _capture.Program, device.Frame);
            cmd.EndRenderPass();
            return true;
        }
        FullscreenPass.Begin(cmd, device, _capture.Program, formats, rect);
        if (n > 0) cmd.BindTextures(bindings[..n]);
        Push(_capture, sky, mode, Matrix4x4.Identity, hasSun, sunTravel, sunColor, fog, disk: false); // inside the pass
        FullscreenPass.Draw(cmd);
        cmd.EndRenderPass();
        return true;
    }

    /// <summary>The mode the sky can draw now (an image that isn't loaded yet falls back to procedural) and its images.</summary>
    private SkyMode Images(in Sky sky, out GpuTexture panorama, Span<GpuTexture> faces)
    {
        var mode = sky.Mode;
        panorama = default;
        if (mode == SkyMode.Panorama)
        {
            panorama = textures.Native(sky.Panorama.Id).Handle;
            if (panorama.IsNull) mode = SkyMode.Procedural; // not loaded (yet): the procedural sky meanwhile
        }
        else if (mode == SkyMode.Cubemap)
        {
            ref readonly var f = ref sky.Faces;
            faces[0] = textures.Native(f.PositiveX.Id).Handle;
            faces[1] = textures.Native(f.NegativeX.Id).Handle;
            faces[2] = textures.Native(f.PositiveY.Id).Handle;
            faces[3] = textures.Native(f.NegativeY.Id).Handle;
            faces[4] = textures.Native(f.PositiveZ.Id).Handle;
            faces[5] = textures.Native(f.NegativeZ.Id).Handle;
            foreach (var face in faces)
                if (face.IsNull) mode = SkyMode.Procedural;
        }
        return mode;
    }

    /// <summary>
    /// Writes a sky program's uniforms (pushed now inside a frame, else with its next push; with <paramref name="v2"/> only
    /// kept in the block, where the v2 twin's draw record takes them from).
    /// </summary>
    private static void Push(SkyProgram p, in Sky sky, SkyMode mode, in Matrix4x4 inverse, bool hasSun, Vector3 sunTravel, Vector3 sunColor, Fog? fog,
        bool disk, bool v2 = false)
    {
        var sunDir = SkyMath.TowardsSun(sky, hasSun, sunTravel);
        var sunRgb = sky.SunFromLight && hasSun ? sunColor : LitShader.ToVector(sky.SunColor, 1f);
        var exposure = float.IsFinite(sky.Exposure) && sky.Exposure > 0 ? sky.Exposure : 1f;

        var program = p.Program;
        var w = program.Begin();
        w.Set(p.InvViewProj, Matrix4x4.Transpose(inverse));
        w.Set(p.Mode, (int)mode);
        w.Set(p.Zenith, LitShader.ToVector(sky.Zenith, 1f));
        w.Set(p.Horizon, LitShader.ToVector(sky.Horizon, 1f));
        w.Set(p.Ground, LitShader.ToVector(sky.Ground, 1f));
        w.Set(p.Curve, Math.Clamp(float.IsFinite(sky.HorizonCurve) ? sky.HorizonCurve : 0.5f, 0.1f, 4f));
        w.Set(p.SunDir, sunDir);
        w.Set(p.SunColor, sunRgb);
        w.Set(p.SunCos, disk && sky.SunDisk ? SkyMath.SunCos(sky.SunSize) : 2f);
        w.Set(p.SunGlow, Math.Clamp(sky.SunGlow, 0f, 4f));
        w.Set(p.Rotation, sky.Rotation * (MathF.PI / 180f));
        w.Set(p.Tint, LitShader.ToVector(sky.Tint, exposure));
        w.Set(p.Fog, FogBelowHorizon(sky, fog));
        if (v2) program.Stage(w);
        else program.Push(w);
    }

    /// <summary>
    /// A hash of everything that changes what <see cref="Capture"/> draws: the sky's fields, the sun it uses, its images
    /// and the fog colour below the horizon. Equal hashes mean the bake can be skipped.
    /// </summary>
    internal int CaptureHash(in Sky sky, bool hasSun, Vector3 sunTravel, Vector3 sunColor, Fog? fog)
    {
        Span<GpuTexture> faces = stackalloc GpuTexture[6];
        var mode = Images(sky, out var panorama, faces);
        var h = new HashCode();
        h.Add(mode);
        h.Add(sky.Zenith);
        h.Add(sky.Horizon);
        h.Add(sky.Ground);
        h.Add(sky.HorizonCurve);
        h.Add(sky.SunGlow);
        h.Add(sky.SunFromLight);
        h.Add(SkyMath.TowardsSun(sky, hasSun, sunTravel));
        h.Add(sky.SunFromLight && hasSun ? sunColor : LitShader.ToVector(sky.SunColor, 1f));
        h.Add(sky.Rotation);
        h.Add(sky.Exposure);
        h.Add(sky.Tint);
        h.Add(FogBelowHorizon(sky, fog));
        h.Add(panorama.Value);
        foreach (var f in faces) h.Add(f.Value);
        return h.ToHashCode();
    }
}

/// <summary>Pure sky maths shared by the renderer, the fog and ambient system and tests.</summary>
internal static class SkyMath
{
    /// <summary>The direction towards the sun: from the scene's light, or the sky's own <see cref="Sky.SunDirection"/>.</summary>
    public static Vector3 TowardsSun(in Sky sky, bool hasSun, Vector3 lightTravel)
    {
        var travel = sky.SunFromLight && hasSun ? lightTravel : sky.SunDirection;
        return travel.LengthSquared() > 1e-12f ? -Vector3.Normalize(travel) : Vector3.UnitY;
    }

    /// <summary>The cosine of the disk's angular radius for a diameter in degrees (clamped to 0.05..30°).</summary>
    public static float SunCos(float diameterDegrees)
    {
        var d = Math.Clamp(float.IsFinite(diameterDegrees) ? diameterDegrees : 2f, 0.05f, 30f);
        return MathF.Cos(d * 0.5f * (MathF.PI / 180f));
    }

    /// <summary>The ambient light from above a procedural sky: the zenith and horizon colours blended (one third horizon).</summary>
    public static Color AmbientSky(in Sky sky) => Color.Lerp(sky.Zenith, sky.Horizon, 1f / 3f);
}

using System.Numerics;
using Microsoft.Extensions.Logging;
using Raylib_cs;
using Yeti.Backend;
using GlSamplers = Yeti.Backend.Raylib.GlSamplers;
using RlTexture = Raylib_cs.Texture2D;

namespace Yeti.Graphics;

/// <summary>
/// Draws a camera's <see cref="Sky"/> as a full-viewport quad at the far plane, right after the camera clears (called by
/// <see cref="Renderer3D.DrawView"/>), with depth test and writes off so the scene draws over it.
/// </summary>
internal sealed class SkyRenderer(Textures textures)
{
    /// <summary>The first texture unit the sky's images use (5..10: free for custom renderables while the scene draws).</summary>
    public const int FirstUnit = TextureUnits.FirstFree;

    private GpuProgram? _shader;
    private bool _ok;
    private int _locInvViewProj, _locMode, _locZenith, _locHorizon, _locGround, _locCurve, _locSunDir, _locSunColor, _locSunCos,
        _locSunGlow, _locRotation, _locTint;
    private readonly Dictionary<uint, int> _clamped = []; // fallback without sampler objects: GL id -> texture asset id

    public void Load(ILogger log)
    {
        _shader = GpuProgram.Compile(LitShader.ReadResource("sky.vert"), LitShader.ReadResource("sky.frag"), "", "sky", out var glsl);
        _ok = _shader != null;
        if (!_ok)
        {
            log.LogWarning("The built-in sky shader failed to compile; Sky components are ignored. {Log}", glsl);
            return;
        }
        _locInvViewProj = _shader!.Find("invViewProj");
        _locMode = _shader.Find("mode");
        _locZenith = _shader.Find("zenith");
        _locHorizon = _shader.Find("horizon");
        _locGround = _shader.Find("ground");
        _locCurve = _shader.Find("horizonCurve");
        _locSunDir = _shader.Find("sunDir");
        _locSunColor = _shader.Find("sunColor");
        _locSunCos = _shader.Find("sunCos");
        _locSunGlow = _shader.Find("sunGlow");
        _locRotation = _shader.Find("rotation");
        _locTint = _shader.Find("tint");
        // panorama and faces[0..5] read units 5 and 5..10 from the device's table (TextureUnits).
    }

    public void Unload()
    {
        _shader?.Release();
        _ok = false;
        _shader = null;
        _clamped.Clear();
    }

    /// <summary>
    /// Draws <paramref name="sky"/> for a camera whose view and (surface) projection are <paramref name="view"/> and
    /// <paramref name="projection"/>. <paramref name="sunTravel"/>/<paramref name="sunColor"/> are the scene's sun light
    /// (direction of travel; color times intensity), used with <see cref="Sky.SunFromLight"/> when
    /// <paramref name="hasSun"/>. Must run inside the camera's viewport, before anything else is drawn.
    /// </summary>
    /// <remarks>
    /// With <paramref name="batch"/> and a camera open on the device (<paramref name="camera"/>, M19 S7d) the quad draws
    /// through <see cref="Batch3D"/> in the camera's pass (no depth test or write, both faces, the images on their units
    /// through a clamped sampler); otherwise through raylib.
    /// </remarks>
    public void Draw(in Sky sky, in Matrix4x4 view, in Matrix4x4 projection, bool hasSun, Vector3 sunTravel, Vector3 sunColor,
        Batch3D? batch = null, MeshDraw? camera = null)
    {
        if (!_ok || !sky.Enabled) return;
        var mode = sky.Mode;
        RlTexture panorama = default;
        Span<uint> faces = stackalloc uint[6];
        if (mode == SkyMode.Panorama)
        {
            panorama = textures.Native(sky.Panorama.Id);
            if (panorama.Id == 0) mode = SkyMode.Procedural; // not loaded (yet): the procedural sky meanwhile
        }
        else if (mode == SkyMode.Cubemap)
        {
            ref readonly var f = ref sky.Faces;
            faces[0] = textures.Native(f.PositiveX.Id).Id;
            faces[1] = textures.Native(f.NegativeX.Id).Id;
            faces[2] = textures.Native(f.PositiveY.Id).Id;
            faces[3] = textures.Native(f.NegativeY.Id).Id;
            faces[4] = textures.Native(f.PositiveZ.Id).Id;
            faces[5] = textures.Native(f.NegativeZ.Id).Id;
            foreach (var id in faces)
                if (id == 0) mode = SkyMode.Procedural;
        }

        Matrix4x4.Invert(view * projection, out var inverse);
        var sunDir = SkyMath.TowardsSun(sky, hasSun, sunTravel);
        var sunRgb = sky.SunFromLight && hasSun ? sunColor : LitShader.ToVector(sky.SunColor, 1f);
        var exposure = float.IsFinite(sky.Exposure) && sky.Exposure > 0 ? sky.Exposure : 1f;

        var device = batch != null && camera is { InCamera: true };
        if (!device) Rlgl.DrawRenderBatchActive(); // whatever was batched before lands first
        var program = _shader!;
        var w = program.Begin();
        w.Set(_locInvViewProj, Matrix4x4.Transpose(inverse));
        w.Set(_locMode, (int)mode);
        w.Set(_locZenith, LitShader.ToVector(sky.Zenith, 1f));
        w.Set(_locHorizon, LitShader.ToVector(sky.Horizon, 1f));
        w.Set(_locGround, LitShader.ToVector(sky.Ground, 1f));
        w.Set(_locCurve, Math.Clamp(float.IsFinite(sky.HorizonCurve) ? sky.HorizonCurve : 0.5f, 0.1f, 4f));
        w.Set(_locSunDir, sunDir);
        w.Set(_locSunColor, sunRgb);
        w.Set(_locSunCos, sky.SunDisk ? SkyMath.SunCos(sky.SunSize) : 2f);
        w.Set(_locSunGlow, Math.Clamp(sky.SunGlow, 0f, 4f));
        w.Set(_locRotation, sky.Rotation * (MathF.PI / 180f));
        w.Set(_locTint, LitShader.ToVector(sky.Tint, exposure));
        program.Push(w);

        if (device)
        {
            var b = batch!;
            b.Begin(Batch3DTarget.ForCamera(camera!), DepthState.None, twoSided: true);
            b.SetShader(program);
            var clamped = GpuInterop.Device.GetSampler(SamplerDesc.ClampedLinear);
            if (mode == SkyMode.Panorama) b.Core.SetExtraTexture(FirstUnit, GpuInterop.HandleOf(panorama.Id), clamped);
            else if (mode == SkyMode.Cubemap)
                for (var i = 0; i < 6; i++) b.Core.SetExtraTexture(FirstUnit + i, GpuInterop.HandleOf(faces[i]), clamped);
            b.ClipQuad();
            b.End();
            return;
        }

        if (mode == SkyMode.Panorama) Bind(FirstUnit, Clamped(panorama.Id, sky.Panorama.Id));
        else if (mode == SkyMode.Cubemap)
        {
            ref readonly var f = ref sky.Faces;
            Bind(FirstUnit, Clamped(faces[0], f.PositiveX.Id));
            Bind(FirstUnit + 1, Clamped(faces[1], f.NegativeX.Id));
            Bind(FirstUnit + 2, Clamped(faces[2], f.PositiveY.Id));
            Bind(FirstUnit + 3, Clamped(faces[3], f.NegativeY.Id));
            Bind(FirstUnit + 4, Clamped(faces[4], f.PositiveZ.Id));
            Bind(FirstUnit + 5, Clamped(faces[5], f.NegativeZ.Id));
        }

        Rlgl.DisableDepthTest();
        Rlgl.DisableDepthMask();
        Rlgl.DisableBackfaceCulling();
        Raylib.BeginShaderMode(program.Native);
        Rlgl.Begin(DrawMode.Quads);
        Rlgl.Color4ub(255, 255, 255, 255);
        Rlgl.Vertex3f(-1f, -1f, 0f);
        Rlgl.Vertex3f(1f, -1f, 0f);
        Rlgl.Vertex3f(1f, 1f, 0f);
        Rlgl.Vertex3f(-1f, 1f, 0f);
        Rlgl.End();
        Rlgl.DrawRenderBatchActive();
        Raylib.EndShaderMode();
        Rlgl.EnableBackfaceCulling();
        Rlgl.EnableDepthMask();
        Rlgl.EnableDepthTest();

        if (mode == SkyMode.Panorama) Bind(FirstUnit, 0);
        else if (mode == SkyMode.Cubemap)
            for (var i = 0; i < 6; i++) Bind(FirstUnit + i, 0);
    }

    /// <summary>
    /// A sky image's GL id, sampled with clamped edges so faces and the panorama's poles don't bleed. The clamp is a
    /// sampler object bound to the image's unit for the sky draw only (<see cref="Bind"/>), so a texture the game also
    /// draws elsewhere keeps its own wrapping. Only without sampler objects (contexts older than GL 3.3) is the
    /// texture's own wrap set, once per GL texture (a reload makes a new one).
    /// </summary>
    private uint Clamped(uint id, int asset)
    {
        if (id == 0 || GlSamplers.Available) return id;
        if (!_clamped.TryGetValue(id, out var owner) || owner != asset)
        {
            _clamped[id] = asset;
            Rlgl.TextureParameters(id, 0x2802, 0x812F); // GL_TEXTURE_WRAP_S = GL_CLAMP_TO_EDGE
            Rlgl.TextureParameters(id, 0x2803, 0x812F); // GL_TEXTURE_WRAP_T
        }
        return id;
    }

    private static void Bind(int unit, uint id)
    {
        Rlgl.ActiveTextureSlot(unit);
        if (id != 0) Rlgl.EnableTexture(id);
        else Rlgl.DisableTexture();
        GlSamplers.Bind(unit, id != 0 ? GlSamplers.ClampedLinear : 0);
        Rlgl.ActiveTextureSlot(0);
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

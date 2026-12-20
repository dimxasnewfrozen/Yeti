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
    /// <summary>The first texture unit the sky's images use (5..10: free for custom renderables while the scene draws).</summary>
    public const int FirstUnit = TextureUnits.FirstFree;

    private GpuProgram? _shader;
    private bool _ok;
    private int _locInvViewProj, _locMode, _locZenith, _locHorizon, _locGround, _locCurve, _locSunDir, _locSunColor, _locSunCos,
        _locSunGlow, _locRotation, _locTint, _locFog;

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
        _locFog = _shader.Find("fog");
        // panorama and faces[0..5] read units 5 and 5..10 from the device's table (TextureUnits).
    }

    public void Unload()
    {
        _shader?.Release();
        _ok = false;
        _shader = null;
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
        var mode = sky.Mode;
        GpuTexture panorama = default;
        Span<GpuTexture> faces = stackalloc GpuTexture[6];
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

        Matrix4x4.Invert(view * projection, out var inverse);
        var sunDir = SkyMath.TowardsSun(sky, hasSun, sunTravel);
        var sunRgb = sky.SunFromLight && hasSun ? sunColor : LitShader.ToVector(sky.SunColor, 1f);
        var exposure = float.IsFinite(sky.Exposure) && sky.Exposure > 0 ? sky.Exposure : 1f;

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
        w.Set(_locFog, FogBelowHorizon(sky, fog));
        program.Push(w);

        batch.Begin(Batch3DTarget.ForCamera(camera), DepthState.None, twoSided: true);
        batch.SetShader(program);
        var clamped = GpuInterop.Device.GetSampler(SamplerDesc.ClampedLinear);
        if (mode == SkyMode.Panorama) batch.Core.SetExtraTexture(FirstUnit, panorama, clamped);
        else if (mode == SkyMode.Cubemap)
            for (var i = 0; i < 6; i++) batch.Core.SetExtraTexture(FirstUnit + i, faces[i], clamped);
        batch.ClipQuad();
        batch.End();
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

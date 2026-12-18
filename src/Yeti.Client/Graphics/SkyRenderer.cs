using System.Numerics;
using Microsoft.Extensions.Logging;
using Raylib_cs;
using RlShader = Raylib_cs.Shader;
using RlTexture = Raylib_cs.Texture2D;

namespace Yeti.Graphics;

/// <summary>
/// Draws a camera's <see cref="Sky"/> as a full-viewport quad at the far plane, right after the camera clears (called by
/// <see cref="Renderer3D.DrawView"/>), with depth test and writes off so the scene draws over it.
/// </summary>
internal sealed unsafe class SkyRenderer(Textures textures)
{
    /// <summary>The first texture unit the sky's images use (5..10: free for custom renderables while the scene draws).</summary>
    public const int FirstUnit = 5;

    private RlShader _shader;
    private bool _ok;
    private int _locInvViewProj, _locMode, _locZenith, _locHorizon, _locGround, _locCurve, _locSunDir, _locSunColor, _locSunCos,
        _locSunGlow, _locRotation, _locTint;
    private readonly HashSet<uint> _clamped = [];

    public void Load(ILogger log)
    {
        _shader = Raylib.LoadShaderFromMemory(LitShader.ReadResource("sky.vert"), LitShader.ReadResource("sky.frag"));
        _ok = _shader.Id != 0 && _shader.Id != Rlgl.GetShaderIdDefault();
        if (!_ok)
        {
            log.LogWarning("The built-in sky shader failed to compile; Sky components are ignored.");
            return;
        }
        _locInvViewProj = Location("invViewProj");
        _locMode = Location("mode");
        _locZenith = Location("zenith");
        _locHorizon = Location("horizon");
        _locGround = Location("ground");
        _locCurve = Location("horizonCurve");
        _locSunDir = Location("sunDir");
        _locSunColor = Location("sunColor");
        _locSunCos = Location("sunCos");
        _locSunGlow = Location("sunGlow");
        _locRotation = Location("rotation");
        _locTint = Location("tint");
        var unit = FirstUnit;
        SetInt(Location("panorama"), unit);
        for (var i = 0; i < 6; i++) SetInt(Location($"faces[{i}]"), FirstUnit + i);
    }

    public void Unload()
    {
        if (_ok) Raylib.UnloadShader(_shader);
        _ok = false;
        _shader = default;
        _clamped.Clear();
    }

    private int Location(string name) => Raylib.GetShaderLocation(_shader, name);

    private void SetInt(int location, int value)
    {
        if (location >= 0) Raylib.SetShaderValue(_shader, location, &value, ShaderUniformDataType.Int);
    }

    private void SetFloat(int location, float value)
    {
        if (location >= 0) Raylib.SetShaderValue(_shader, location, &value, ShaderUniformDataType.Float);
    }

    private void SetVec3(int location, Vector3 value)
    {
        if (location >= 0) Raylib.SetShaderValue(_shader, location, &value, ShaderUniformDataType.Vec3);
    }

    /// <summary>
    /// Draws <paramref name="sky"/> for a camera whose view and (surface) projection are <paramref name="view"/> and
    /// <paramref name="projection"/>. <paramref name="sunTravel"/>/<paramref name="sunColor"/> are the scene's sun light
    /// (direction of travel; color times intensity), used with <see cref="Sky.SunFromLight"/> when
    /// <paramref name="hasSun"/>. Must run inside the camera's viewport, before anything else is drawn.
    /// </summary>
    public void Draw(in Sky sky, in Matrix4x4 view, in Matrix4x4 projection, bool hasSun, Vector3 sunTravel, Vector3 sunColor)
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

        Rlgl.DrawRenderBatchActive(); // whatever was batched before lands first
        Raylib.SetShaderValueMatrix(_shader, _locInvViewProj, Matrix4x4.Transpose(inverse));
        SetInt(_locMode, (int)mode);
        SetVec3(_locZenith, LitShader.ToVector(sky.Zenith, 1f));
        SetVec3(_locHorizon, LitShader.ToVector(sky.Horizon, 1f));
        SetVec3(_locGround, LitShader.ToVector(sky.Ground, 1f));
        SetFloat(_locCurve, Math.Clamp(float.IsFinite(sky.HorizonCurve) ? sky.HorizonCurve : 0.5f, 0.1f, 4f));
        SetVec3(_locSunDir, sunDir);
        SetVec3(_locSunColor, sunRgb);
        SetFloat(_locSunCos, sky.SunDisk ? SkyMath.SunCos(sky.SunSize) : 2f);
        SetFloat(_locSunGlow, Math.Clamp(sky.SunGlow, 0f, 4f));
        SetFloat(_locRotation, sky.Rotation * (MathF.PI / 180f));
        SetVec3(_locTint, LitShader.ToVector(sky.Tint, exposure));

        if (mode == SkyMode.Panorama) Bind(FirstUnit, ClampOnce(panorama));
        else if (mode == SkyMode.Cubemap)
            for (var i = 0; i < 6; i++) Bind(FirstUnit + i, ClampOnce(faces[i]));

        Rlgl.DisableDepthTest();
        Rlgl.DisableDepthMask();
        Rlgl.DisableBackfaceCulling();
        Raylib.BeginShaderMode(_shader);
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

    /// <summary>Clamps a sky image's edges once (so faces and the panorama's poles don't bleed); returns its id.</summary>
    private uint ClampOnce(RlTexture texture) => ClampOnce(texture.Id);

    private uint ClampOnce(uint id)
    {
        if (id != 0 && _clamped.Add(id))
        {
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

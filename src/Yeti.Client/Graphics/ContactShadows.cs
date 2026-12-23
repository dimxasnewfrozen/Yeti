using System.Numerics;

namespace Yeti.Graphics;

/// <summary>
/// Screen-space contact shadows for the sun: every lit pixel marches a short ray towards the shadow-casting
/// <see cref="DirectionalLight"/> through the camera's depth and darkens where something stands in the way. They resolve
/// the small contacts the cascades (and ray-traced shadows' bias) miss: grass on the ground, a character's feet, a rock
/// on the terrain. The result is combined with the cascaded or ray-traced shadow (the darker of the two), only for that
/// light; spot, point and other directional lights are unchanged.
/// </summary>
/// <remarks>
/// <para><b>Where.</b> The native Vulkan backend's full tier (renderer v2): the built-in lit and terrain shaders, GPU
/// foliage and surface shaders that call <c>yetiDirectionalShadow</c>, on 3D cameras that draw into a sampled,
/// single-sampled depth target (a camera with a <see cref="PostProcess"/> stack or a render target; not the multisampled
/// window). SDL3 and OpenGL draw without them. The quality tier may turn them off
/// (<see cref="RenderQuality.ContactShadows"/>, off at Low).</para>
/// <para><b>How.</b> The rays read last frame's depth of the same camera, reprojected with last frame's view: a copy made
/// after the camera draws (one compute pass, a full-resolution 32-bit float texture per camera). Still and slowly moving
/// surfaces are exact; a surface moving fast casts its contact shadow where it was one frame ago. The ray's start is
/// jittered per pixel (interleaved gradient noise); with <see cref="PostProcess.TemporalAntiAliasing"/> the jitter
/// changes each frame and the history averages it, without it the pattern is still. A thin surface lit from behind
/// (<see cref="Material.Translucency"/>) keeps its transmitted glow: only light reflected off its lit side is shadowed.</para>
/// <para><b>Cost.</b> <see cref="Steps"/> texel reads in every lit pixel facing the light within <see cref="Distance"/>
/// (not those the cascades already put in full shadow), and the depth copy (about 4 bytes per pixel; 8 MB at 1920x1080).</para>
/// <para>Create it with <c>new ContactShadows()</c> for the defaults (on); <c>default</c> is off.
/// <see cref="Lighting.ContactShadows"/> starts off: they are the game's look to choose. Every field can change at any
/// time.</para>
/// </remarks>
public struct ContactShadows
{
    /// <summary>The most <see cref="Steps"/>: 32.</summary>
    public const int MaxSteps = 32;

    /// <summary>Master switch. On for <c>new ContactShadows()</c>; <see cref="Lighting.ContactShadows"/> starts off.</summary>
    public bool Enabled;

    /// <summary>How far each ray reaches towards the sun, in meters, 0.01..2. Longer finds taller occluders but detaches from small ones. Defaults to 0.3.</summary>
    [Range(0.01, 2), Unit(FieldUnit.Meters)]
    public float Length;

    /// <summary>
    /// How thick an occluder in the depth buffer is assumed to be, in meters, 0.005..2: a ray passing further behind a
    /// surface than this counts as passing behind it, not through it. Thin grass wants a small value; boulders a larger
    /// one. Defaults to 0.15.
    /// </summary>
    [Range(0.005, 2), Unit(FieldUnit.Meters)]
    public float Thickness;

    /// <summary>Depth reads per ray, 1..<see cref="MaxSteps"/>. More is smoother and costs more. Defaults to 12.</summary>
    [Range(1, ContactShadows.MaxSteps)]
    public int Steps;

    /// <summary>How dark a contact is: 0 none, 1 removes all of the sun's light there. Defaults to 1.</summary>
    [Range(0, 1)]
    public float Intensity;

    /// <summary>
    /// How far from the camera they reach, in meters (clamped to at least 1); they fade out over the last 20%. A ray's
    /// fixed length covers fewer pixels far away, where the cascades are enough. Defaults to 40.
    /// </summary>
    [Range(1), Unit(FieldUnit.Meters)]
    public float Distance;

    /// <summary>Creates the default settings: on, 0.3 m rays, 0.15 m thickness, 12 steps, full intensity, out to 40 m.</summary>
    public ContactShadows()
    {
        Enabled = true;
        Length = 0.3f;
        Thickness = 0.15f;
        Steps = 12;
        Intensity = 1f;
        Distance = 40f;
    }

    /// <summary>Whether they do anything: enabled, with a positive intensity and length.</summary>
    internal readonly bool Active => Enabled && Intensity > 0f && Length > 0f && float.IsFinite(Length) && float.IsFinite(Intensity);
}

/// <summary>The contact shadows' shader values (the view constants' <c>yetiContact*</c> members), pure for tests.</summary>
internal static class ContactShadowMath
{
    /// <summary>
    /// The settings as the shader reads them: <c>yetiContact</c> (length, thickness, intensity, steps) and
    /// <c>yetiContactFade</c> (fade start, fade end, the frame's jitter offset 0..1, unused), clamped to their documented ranges.
    /// </summary>
    public static (Vector4 Contact, Vector4 Fade) Pack(in ContactShadows s, long frame, bool temporal)
    {
        var length = Math.Clamp(Finite(s.Length, 0.3f), 0.01f, 2f);
        var thickness = Math.Clamp(Finite(s.Thickness, 0.15f), 0.005f, 2f);
        var intensity = Math.Clamp(Finite(s.Intensity, 1f), 0f, 1f);
        var steps = Math.Clamp(s.Steps, 1, ContactShadows.MaxSteps);
        var end = Math.Max(Finite(s.Distance, 40f), 1f);
        return (new Vector4(length, thickness, intensity, steps), new Vector4(end * 0.8f, end, temporal ? FrameOffset(frame) : 0f, 0f));
    }

    /// <summary>The frame's offset of the per-pixel jitter: the golden ratio's fractional sequence (a still 0 without temporal anti-aliasing).</summary>
    public static float FrameOffset(long frame)
    {
        var x = (frame & 0xFFFF) * 0.618034f;
        return x - MathF.Floor(x);
    }

    /// <summary>
    /// The row of the view matrix (System.Numerics order) that gives a world point's linear view depth (meters in front
    /// of the camera) as <c>dot(row.xyz, p) + row.w</c>.
    /// </summary>
    public static Vector4 DepthRow(in Matrix4x4 view) => new(-view.M13, -view.M23, -view.M33, -view.M43);

    private static float Finite(float value, float fallback) => float.IsFinite(value) ? value : fallback;
}

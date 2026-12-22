using System.Numerics;

namespace Yeti.Graphics;

/// <summary>What a <see cref="Sky"/> draws.</summary>
public enum SkyMode
{
    /// <summary>A gradient from <see cref="Sky.Zenith"/> to <see cref="Sky.Horizon"/> to <see cref="Sky.Ground"/>, with a sun disk and a scattering glow around it.</summary>
    Procedural,

    /// <summary>One equirectangular (latitude-longitude, 2:1) image, <see cref="Sky.Panorama"/>: an image file such as a PNG or JPG (<c>.hdr</c> files don't load).</summary>
    Panorama,

    /// <summary>Six square images, one per cube face (<see cref="Sky.Faces"/>), the classic skybox.</summary>
    Cubemap,
}

/// <summary>
/// The six images of a cube skybox (<see cref="SkyMode.Cubemap"/>), one per world axis, in the OpenGL cube-map
/// convention: seen from inside the cube, each image's top edge points to +Y (to -Z on the +Y face and to +Z on the -Y face).
/// </summary>
public struct SkyFaces
{
    /// <summary>The face seen looking along +X.</summary>
    public Texture PositiveX;

    /// <summary>The face seen looking along -X.</summary>
    public Texture NegativeX;

    /// <summary>The face seen looking up (+Y).</summary>
    public Texture PositiveY;

    /// <summary>The face seen looking down (-Y).</summary>
    public Texture NegativeY;

    /// <summary>The face seen looking along +Z (behind a default camera).</summary>
    public Texture PositiveZ;

    /// <summary>The face seen looking along -Z (in front of a default camera).</summary>
    public Texture NegativeZ;

    /// <summary>Whether all six faces are set.</summary>
    public readonly bool IsComplete => PositiveX.IsValid && NegativeX.IsValid && PositiveY.IsValid && NegativeY.IsValid
                                       && PositiveZ.IsValid && NegativeZ.IsValid;
}

/// <summary>
/// The background of a <see cref="Camera3D"/> on the same entity: a procedural sky with a sun, an equirectangular
/// panorama, or a six-image cube. It is drawn after the camera clears and before anything else, at infinite distance, so
/// it replaces the clear colour. Plain data, saved in scenes and edited in the Inspector.
/// </summary>
/// <remarks>
/// <para><b>The sun</b> (procedural): by default (<see cref="SunFromLight"/>) the sky draws its sun where the
/// shadow-casting <see cref="DirectionalLight"/> (else the first one) comes from, in its colour, so the disk, the glow and
/// the shadows agree. A <see cref="Yeti.Atmosphere.TimeOfDay"/> moves that light and repaints the sky's colours.</para>
/// <para><b>Fog and ambient light</b> can follow the sky: <see cref="FogFromSky"/> (on by default) sets the
/// <see cref="Lighting.Fog"/> colour to the horizon, so distant ground melts into it; <see cref="AmbientFromSky"/> sets
/// hemispheric ambient light from the zenith and ground colours. Lighting is global, so when several cameras have a sky
/// with the flag, the first one found wins: set it on one.</para>
/// <para>Create it with <c>new Sky()</c> for a daytime procedural sky; <c>default(Sky)</c> is disabled.</para>
/// </remarks>
public struct Sky : IComponent
{
    /// <summary>Whether the sky draws. The constructor turns it on.</summary>
    public bool Enabled;

    /// <summary>What to draw. <see cref="SkyMode.Procedural"/> by default.</summary>
    public SkyMode Mode;

    /// <summary>The colour straight up (procedural).</summary>
    public Color Zenith;

    /// <summary>The colour at the horizon (procedural), and the fog colour with <see cref="FogFromSky"/> in every mode.</summary>
    public Color Horizon;

    /// <summary>The colour below the horizon (procedural): the ground seen from above it.</summary>
    public Color Ground;

    /// <summary>How quickly the horizon colour gives way to the zenith going up: lower is a thinner horizon band. 0.1..4, defaults to 0.5.</summary>
    [Range(0.1, 4)]
    public float HorizonCurve;

    /// <summary>Whether the procedural sky shows the sun's disk. On by default.</summary>
    public bool SunDisk;

    /// <summary>The sun disk's angular diameter in degrees (the real sun is about 0.5; games use more). Defaults to 2.</summary>
    [Range(0), Unit(FieldUnit.Degrees)]
    public float SunSize;

    /// <summary>How strong the scattering glow around the sun is, 0 (none) .. 1. Defaults to 0.4.</summary>
    [Range(0, 1)]
    public float SunGlow;

    /// <summary>
    /// Take the sun's direction and colour from the scene's <see cref="DirectionalLight"/> (the shadow caster, else the
    /// first): on by default. Off uses <see cref="SunDirection"/> and <see cref="SunColor"/>.
    /// </summary>
    public bool SunFromLight;

    /// <summary>The direction sunlight travels (from the sun down), when not <see cref="SunFromLight"/>.</summary>
    public Vector3 SunDirection;

    /// <summary>The sun's colour, when not <see cref="SunFromLight"/>.</summary>
    public Color SunColor;

    /// <summary>The equirectangular image for <see cref="SkyMode.Panorama"/>: +Y at the top row, -Z at the centre column.</summary>
    public Texture Panorama;

    /// <summary>The six images for <see cref="SkyMode.Cubemap"/>.</summary>
    public SkyFaces Faces;

    /// <summary>Turns a panorama or cubemap around the vertical axis, in degrees. Defaults to 0.</summary>
    [Unit(FieldUnit.Degrees)]
    public float Rotation;

    /// <summary>Multiplies the sky's colour: above 1 makes it bright enough to bloom. Defaults to 1.</summary>
    [Range(0), Step(0.05)]
    public float Exposure;

    /// <summary>Multiplies the sky's colour (any mode). <see cref="Color.White"/> by default.</summary>
    public Color Tint;

    /// <summary>Set <see cref="Lighting.Fog"/>'s colour to <see cref="Horizon"/> (when there is fog). On by default.</summary>
    public bool FogFromSky;

    /// <summary>
    /// With <see cref="Lighting.Fog"/> on, show the fog colour below the horizon instead of <see cref="Ground"/> (or the
    /// panorama's or faces' lower half): it stands for ground infinitely far away, which the fog covers completely, so
    /// a finite terrain seen from above meets it without a seam. On by default; turn it off to keep a visible ground
    /// colour under the horizon.
    /// </summary>
    public bool FogBelowHorizon;

    /// <summary>
    /// Set the hemispheric ambient light from the sky: <see cref="Lighting.Ambient"/> from a zenith and horizon mix,
    /// <see cref="Lighting.GroundAmbient"/> from <see cref="Ground"/>, at <see cref="AmbientIntensity"/>. Off by default
    /// (a <see cref="Yeti.Atmosphere.TimeOfDay"/> sets the ambient from its profile instead).
    /// </summary>
    public bool AmbientFromSky;

    /// <summary>The ambient intensity with <see cref="AmbientFromSky"/>. Defaults to 0.4.</summary>
    [Range(0), Step(0.05)]
    public float AmbientIntensity;

    /// <summary>Let a <see cref="Yeti.Atmosphere.TimeOfDay"/> repaint the procedural colours. On by default.</summary>
    public bool FollowTimeOfDay;

    /// <summary>Creates an enabled daytime procedural sky with a sun from the scene's light, fog following its horizon.</summary>
    public Sky()
    {
        Enabled = true;
        Mode = SkyMode.Procedural;
        Zenith = new Color(70, 130, 220);
        Horizon = new Color(185, 210, 235);
        Ground = new Color(96, 92, 84);
        HorizonCurve = 0.5f;
        SunDisk = true;
        SunSize = 2f;
        SunGlow = 0.4f;
        SunFromLight = true;
        SunDirection = Vector3.Normalize(new Vector3(-0.4f, -1f, -0.6f));
        SunColor = new Color(255, 246, 230);
        Exposure = 1f;
        Tint = Color.White;
        FogFromSky = true;
        FogBelowHorizon = true;
        AmbientIntensity = 0.4f;
        FollowTimeOfDay = true;
    }

    /// <summary>The colour a procedural sky shows looking along <paramref name="direction"/> (without the sun): the CPU twin of the shader's gradient.</summary>
    public readonly Color Gradient(Vector3 direction)
    {
        if (direction.LengthSquared() < 1e-12f) return Horizon;
        var up = Vector3.Normalize(direction).Y;
        if (up >= 0) return Color.Lerp(Horizon, Zenith, MathF.Pow(up, Math.Clamp(HorizonCurve, 0.1f, 4f)));
        return Color.Lerp(Horizon, Ground, MathF.Pow(MathF.Min(-up * 4f, 1f), 0.5f));
    }
}

using System.Numerics;

namespace Yeti.Graphics;

/// <summary>When the 3D renderer draws volumetric fog (<see cref="VolumetricFog.Mode"/>).</summary>
public enum VolumetricFogMode
{
    /// <summary>Never: surfaces keep the distance fog of <see cref="Lighting.Fog"/>, if any. The default.</summary>
    Off,

    /// <summary>
    /// Where the device can (compute and 3D storage textures: native Vulkan, and SDL3 on Vulkan and on most Metal GPUs)
    /// and the quality tier allows it (<see cref="RenderQuality.VolumetricFog"/>: High and Ultra). Elsewhere, quietly
    /// the distance fog.
    /// </summary>
    Auto,

    /// <summary>
    /// Wherever the device can, whatever the quality tier. On a device that can't (OpenGL 3.3, or a Metal GPU without 3D
    /// storage writes), one warning is logged and the distance fog is used.
    /// </summary>
    On,
}

/// <summary>The froxel grid volumetric fog uses (<see cref="VolumetricFog.Resolution"/>).</summary>
public enum VolumetricFogResolution
{
    /// <summary>The quality tier decides: full on Ultra (<see cref="RenderQuality.VolumetricFogFullResolution"/>), half below. The default.</summary>
    Auto,

    /// <summary>Half the tiles across and up (<see cref="VolumetricFog.TilesX"/> / 2 × <see cref="VolumetricFog.TilesY"/> / 2), every slice.</summary>
    Half,

    /// <summary>The whole grid of <see cref="VolumetricFog.TilesX"/> × <see cref="VolumetricFog.TilesY"/> × <see cref="VolumetricFog.Slices"/>.</summary>
    Full,
}

/// <summary>
/// Volumetric fog and light shafts (<see cref="Lighting.VolumetricFog"/>): the camera's view, out to
/// <see cref="Distance"/>, is cut into a grid of froxels (<see cref="TilesX"/> × <see cref="TilesY"/> screen tiles ×
/// <see cref="Slices"/> logarithmic depth slices, the light clusters' slicing). Compute passes fill each froxel with fog
/// (global height fog with animated noise, plus <see cref="FogVolume"/>s), light it (the sun and other directional lights
/// through their cascaded shadows, which gives god rays; the sky's ambient; and, with
/// <see cref="Lighting.Clustered"/> active, the point and spot lights of its light cluster, which gives lantern halos),
/// and integrate it front to back. Every lit surface, the sky and GPU particles then fade into the fog by the light
/// scattered and absorbed between them and the camera.
/// </summary>
/// <remarks>
/// <para><b>Where.</b> Native Vulkan and SDL3 (compute and 3D storage textures; <see cref="VolumetricFogMode"/>). Elsewhere,
/// and while it is off, surfaces keep the distance fog of <see cref="Lighting.Fog"/>; while it is on, it replaces the
/// distance fog. CPU particles, trails and the 2D world keep the distance fog. Probe and impostor bakes see no fog.</para>
/// <para><b>Physics, roughly.</b> Fog density (extinction, per meter) at height <c>y</c> is
/// <see cref="Density"/> · exp(-<see cref="HeightFalloff"/> · max(y - <see cref="BaseHeight"/>, 0)), times noise; a
/// <see cref="FogVolume"/> adds its own. A froxel scatters <see cref="Albedo"/> of what it removes, with a
/// Henyey-Greenstein phase of <see cref="Anisotropy"/>: forward scattering makes the fog glow towards the sun. Lights scatter
/// in linear light and the result is applied to each surface's colour in linear light.</para>
/// <para><b>Temporal.</b> On a camera with temporal anti-aliasing (<see cref="PostProcess.TemporalAntiAliasing"/>), each
/// frame samples a jittered point in every froxel and blends it with last frame's volume, reprojected
/// (<see cref="TemporalBlend"/>), which smooths noise, shadow edges and banding. Without TAA every frame stands alone.</para>
/// <para><b>Cost.</b> Three compute passes per 3D camera, over every froxel (the defaults: 921,600 at full resolution,
/// 230,400 at half), and in every lit pixel eight texel reads. Memory: five RGBA16F volumes of the grid (7.4 MB each at
/// the full default grid: two shared, three per camera with temporal history; at half, a quarter), and 112 bytes per
/// <see cref="FogVolume"/>. Only the directional shadow-casting light's cascades shadow the fog; spot and point light
/// shadows don't reach it.</para>
/// <para>Create it with <c>new VolumetricFog()</c> for the defaults; <c>default</c> is off. Every field can change at any
/// time; a new grid reallocates the volumes at the next frame.</para>
/// </remarks>
public struct VolumetricFog
{
    /// <summary>The largest grid side, tiles or slices: 256.</summary>
    public const int MaxGridSide = 256;

    /// <summary>The most froxels in a grid: 4,194,304 (32 MB per volume).</summary>
    public const int MaxFroxels = 4_194_304;

    /// <summary>The largest <see cref="MaxVolumes"/>: 1,024.</summary>
    public const int MaxVolumeCapacity = 1_024;

    /// <summary>When it runs. Defaults to <see cref="VolumetricFogMode.Off"/>: fog is the game's look to choose.</summary>
    public VolumetricFogMode Mode;

    /// <summary>The grid's resolution against the quality tier. Defaults to <see cref="VolumetricFogResolution.Auto"/>.</summary>
    public VolumetricFogResolution Resolution;

    /// <summary>Screen tiles across at full resolution, 1..256. Defaults to 160.</summary>
    [Range(1, 256)]
    public int TilesX;

    /// <summary>Screen tiles up at full resolution, 1..256. Defaults to 90.</summary>
    [Range(1, 256)]
    public int TilesY;

    /// <summary>
    /// Depth slices, 1..256, logarithmic from <see cref="FirstSliceDepth"/> to <see cref="Distance"/> (the first slice
    /// also covers everything nearer). Defaults to 64.
    /// </summary>
    [Range(1, 256)]
    public int Slices;

    /// <summary>
    /// Where the fog volume ends, in meters from the camera (along its forward axis), 1..10,000: surfaces beyond take the
    /// fog up to it. Defaults to 120.
    /// </summary>
    [Range(1, 10000, SoftMax = 500), Unit(FieldUnit.Meters)]
    public float Distance;

    /// <summary>The depth the logarithmic slicing starts at, in meters (at least 0.05, below <see cref="Distance"/>). Defaults to 1.</summary>
    [Range(0.05), Unit(FieldUnit.Meters)]
    public float FirstSliceDepth;

    /// <summary>The height fog's extinction at and below <see cref="BaseHeight"/>, per meter, 0..10 (0.02: about half the light is gone after 35 m). Defaults to 0.02.</summary>
    [Range(0, 10, SoftMax = 0.2), Step(0.001)]
    public float Density;

    /// <summary>How fast the height fog thins above <see cref="BaseHeight"/>, per meter, 0..10 (0: uniform fog). Defaults to 0.1.</summary>
    [Range(0, 10, SoftMax = 1), Step(0.01)]
    public float HeightFalloff;

    /// <summary>The height (world Y, meters) below which the height fog has its full <see cref="Density"/>. Defaults to 0.</summary>
    [Unit(FieldUnit.Meters)]
    public float BaseHeight;

    /// <summary>The colour of the light the fog scatters (its albedo; black only absorbs). Defaults to white.</summary>
    public Color Albedo;

    /// <summary>
    /// The Henyey-Greenstein anisotropy, -0.95..0.95: positive scatters forward (a glow around lights and the sun you look
    /// towards, the god rays), 0 evenly, negative back towards the lights. Defaults to 0.6.
    /// </summary>
    [Range(-0.95, 0.95)]
    public float Anisotropy;

    /// <summary>Multiplies the light directional lights scatter into the fog, 0..100. Defaults to 1.</summary>
    [Range(0, 100, SoftMax = 10)]
    public float DirectIntensity;

    /// <summary>Multiplies the light point and spot lights scatter into the fog (clustered lighting only), 0..100. Defaults to 1.</summary>
    [Range(0, 100, SoftMax = 10)]
    public float LocalLightIntensity;

    /// <summary>Multiplies the sky's ambient light the fog scatters (the image-based irradiance, or <see cref="Lighting.Ambient"/>), 0..100. Defaults to 1.</summary>
    [Range(0, 100, SoftMax = 10)]
    public float AmbientIntensity;

    /// <summary>The noise's spatial frequency in cells per meter, 0.001..10 (higher: smaller wisps). Defaults to 0.08.</summary>
    [Range(0.001, 10, SoftMax = 1)]
    public float NoiseScale;

    /// <summary>How much the noise thins and thickens the height fog, 0 (none) ..1 (from nothing to twice as dense). Defaults to 0.6.</summary>
    [Range(0, 1)]
    public float NoiseStrength;

    /// <summary>How fast the noise drifts, in meters per second (world axes; scaled time). Defaults to (0.6, 0, 0.25).</summary>
    public Vector3 Wind;

    /// <summary>
    /// The share of last frame's volume kept each frame on a camera with temporal anti-aliasing, 0..0.98 (0: none; higher
    /// is smoother but lags behind moving lights). Defaults to 0.9.
    /// </summary>
    [Range(0, 0.98)]
    public float TemporalBlend;

    /// <summary>Whether the directional shadow-casting light's cascades shadow the fog (the god rays). Defaults to true.</summary>
    public bool Shadows;

    /// <summary>The most <see cref="FogVolume"/>s used per frame, 0..1,024 (the nearest to the first camera). Defaults to 64.</summary>
    [Range(0, 1024)]
    public int MaxVolumes;

    /// <summary>Creates the defaults (see each field), with <see cref="Mode"/> <see cref="VolumetricFogMode.Off"/>.</summary>
    public VolumetricFog()
    {
        Mode = VolumetricFogMode.Off;
        Resolution = VolumetricFogResolution.Auto;
        TilesX = 160;
        TilesY = 90;
        Slices = 64;
        Distance = 120f;
        FirstSliceDepth = 1f;
        Density = 0.02f;
        HeightFalloff = 0.1f;
        BaseHeight = 0f;
        Albedo = Color.White;
        Anisotropy = 0.6f;
        DirectIntensity = 1f;
        LocalLightIntensity = 1f;
        AmbientIntensity = 1f;
        NoiseScale = 0.08f;
        NoiseStrength = 0.6f;
        Wind = new Vector3(0.6f, 0f, 0.25f);
        TemporalBlend = 0.9f;
        Shadows = true;
        MaxVolumes = 64;
    }

    /// <summary>The settings with every value in its range (non-finite values become the defaults; the grid is cut to <see cref="MaxFroxels"/>, slices first).</summary>
    internal readonly VolumetricFog Clamped()
    {
        var d = new VolumetricFog();
        var c = this;
        c.TilesX = Math.Clamp(c.TilesX, 1, MaxGridSide);
        c.TilesY = Math.Clamp(c.TilesY, 1, MaxGridSide);
        c.Slices = Math.Clamp(c.Slices, 1, MaxGridSide);
        while ((long)c.TilesX * c.TilesY * c.Slices > MaxFroxels && c.Slices > 1) c.Slices--;
        c.Distance = Range(c.Distance, d.Distance, 1f, 10_000f);
        c.FirstSliceDepth = Range(c.FirstSliceDepth, d.FirstSliceDepth, 0.05f, c.Distance * 0.5f);
        c.Density = Range(c.Density, d.Density, 0f, 10f);
        c.HeightFalloff = Range(c.HeightFalloff, d.HeightFalloff, 0f, 10f);
        c.BaseHeight = float.IsFinite(c.BaseHeight) ? c.BaseHeight : 0f;
        c.Anisotropy = Range(c.Anisotropy, d.Anisotropy, -0.95f, 0.95f);
        c.DirectIntensity = Range(c.DirectIntensity, 1f, 0f, 100f);
        c.LocalLightIntensity = Range(c.LocalLightIntensity, 1f, 0f, 100f);
        c.AmbientIntensity = Range(c.AmbientIntensity, 1f, 0f, 100f);
        c.NoiseScale = Range(c.NoiseScale, d.NoiseScale, 0.001f, 10f);
        c.NoiseStrength = Range(c.NoiseStrength, d.NoiseStrength, 0f, 1f);
        c.Wind = float.IsFinite(c.Wind.X) && float.IsFinite(c.Wind.Y) && float.IsFinite(c.Wind.Z) ? c.Wind : Vector3.Zero;
        c.TemporalBlend = Range(c.TemporalBlend, d.TemporalBlend, 0f, 0.98f);
        c.MaxVolumes = Math.Clamp(c.MaxVolumes, 0, MaxVolumeCapacity);
        return c;

        static float Range(float v, float fallback, float min, float max) => Math.Clamp(float.IsFinite(v) ? v : fallback, min, max);
    }

    /// <summary>The grid at <paramref name="full"/> resolution or half (tiles halved, at least 1; slices kept).</summary>
    internal readonly (int X, int Y, int Z) Grid(bool full) => full ? (TilesX, TilesY, Slices) : (Math.Max(1, TilesX / 2), Math.Max(1, TilesY / 2), Slices);
}

/// <summary>The shape of a <see cref="FogVolume"/>.</summary>
public enum FogVolumeShape
{
    /// <summary>A box: the unit cube centred on the entity, scaled and turned by its transform (a scale of 10 is a 10 m box).</summary>
    Box,

    /// <summary>An ellipsoid: the sphere of diameter 1 centred on the entity, scaled and turned by its transform.</summary>
    Sphere,
}

/// <summary>
/// A local patch of fog for <see cref="Lighting.VolumetricFog"/>: put it on an entity with a <c>Transform3D</c>.
/// Its shape is the unit box or sphere scaled and turned by the transform. It adds <see cref="Density"/> to the height fog
/// inside it, softening towards its surface over <see cref="EdgeFalloff"/>, scatters light with its own
/// <see cref="Albedo"/>, and can glow by itself (<see cref="Emission"/>: a smouldering mist, a magic cloud).
/// </summary>
/// <remarks>
/// Only drawn while volumetric fog runs; the distance fog ignores it. At most <see cref="VolumetricFog.MaxVolumes"/>
/// per frame, the nearest to the first 3D camera; every froxel tests every volume, so keep them few. Create it with
/// <c>new FogVolume()</c> for the defaults; <c>default</c> is disabled.
/// </remarks>
public struct FogVolume : IComponent
{
    /// <summary>Whether it adds fog. The constructor turns it on.</summary>
    public bool Enabled;

    /// <summary>Box or sphere. Defaults to <see cref="FogVolumeShape.Box"/>.</summary>
    public FogVolumeShape Shape;

    /// <summary>The extinction it adds inside, per meter, 0..100. Defaults to 0.1.</summary>
    [Range(0, 100, SoftMax = 2), Step(0.01)]
    public float Density;

    /// <summary>The share of its half-size over which the density fades out towards its surface, 0 (a hard edge) ..1 (from its centre). Defaults to 0.3.</summary>
    [Range(0, 1)]
    public float EdgeFalloff;

    /// <summary>The colour of the light it scatters. Defaults to white.</summary>
    public Color Albedo;

    /// <summary>The light it gives off by itself, per meter of fog (colour; black for none). Defaults to black.</summary>
    public Color Emission;

    /// <summary>Multiplies <see cref="Emission"/>, 0..100. Defaults to 1.</summary>
    [Range(0, 100, SoftMax = 10)]
    public float EmissionIntensity;

    /// <summary>Creates an enabled box of density 0.1 with a 30 % soft edge, white, not glowing.</summary>
    public FogVolume()
    {
        Enabled = true;
        Shape = FogVolumeShape.Box;
        Density = 0.1f;
        EdgeFalloff = 0.3f;
        Albedo = Color.White;
        Emission = Color.Black;
        EmissionIntensity = 1f;
    }
}

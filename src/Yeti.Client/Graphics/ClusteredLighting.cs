namespace Yeti.Graphics;

/// <summary>When the 3D renderer lights surfaces from light clusters (<see cref="ClusteredLighting.Mode"/>, M22).</summary>
public enum ClusteredLightingMode
{
    /// <summary>Never: every surface takes the strongest <see cref="Lighting.MaxPointLights"/> and <see cref="Lighting.MaxSpotLights"/> of its camera.</summary>
    Off,

    /// <summary>
    /// Where the device can build clusters (compute and storage buffers: the SDL3 backend) and the quality tier allows
    /// it (<see cref="RenderQuality.ClusteredLighting"/>: High and Ultra). Elsewhere, quietly the uniform path. The default.
    /// </summary>
    Auto,

    /// <summary>
    /// Wherever the device can build clusters, whatever the quality tier. On a device that can't (OpenGL 3.3), one
    /// warning is logged and the uniform path is used.
    /// </summary>
    On,
}

/// <summary>
/// Clustered forward lighting settings (<see cref="Lighting.Clustered"/>, M22 S5, D-076): instead of the strongest few
/// lights per camera, each camera's view is cut into a grid of clusters (<see cref="TilesX"/> × <see cref="TilesY"/>
/// screen tiles × <see cref="Slices"/> logarithmic depth slices), a compute pass lists the point and spot lights that
/// reach each cluster, and every lit surface loops over its own cluster's list. A scene can then have about a thousand
/// small lights (lanterns, embers, fireflies) at once.
/// </summary>
/// <remarks>
/// <para><b>Where.</b> SDL3 only (D-076 D1: it needs compute and storage buffers). On OpenGL 3.3, and when it is off, the
/// lit shaders keep the uniform arrays and the per-camera light selection (<see cref="Lighting.MaxPointLights"/>,
/// <see cref="Lighting.MaxSpotLights"/>). Directional lights, the ambient and every shadow are the same either way: the
/// shadow-casting spot and point lights are still the best <see cref="Lighting.MaxShadowedSpotLights"/> and
/// <see cref="Lighting.MaxShadowedPointLights"/> of the camera, and keep their shadows in the clusters.</para>
/// <para><b>Who uses it.</b> Every surface lit through <c>yeti_lighting.glsl</c>: the built-in lit shader, terrain,
/// GPU foliage, impostors, decals and custom surface shaders that include it, and lit GPU particles (which then take
/// all of their cluster's lights instead of <see cref="GpuParticleSettings.MaxLightsPerEmitter"/>). Reflection probe
/// bakes and CPU particles keep the uniform path.</para>
/// <para><b>Cost.</b> One compute pass per 3D camera (one thread per cluster, testing every light), and per pixel a loop
/// over the lights of its cluster. The lights go to the GPU once per frame, strongest first (by their brightness at the
/// first 3D camera): beyond <see cref="MaxLights"/>, the weakest are left out, and a cluster lists at most
/// <see cref="MaxLightsPerCluster"/>, keeping the strongest. Memory: 64 bytes per light, and 4 bytes per light slot of
/// every cluster (the defaults: 64 KB and 1.7 MB).</para>
/// <para>Create it with <c>new ClusteredLighting()</c> for the defaults; <c>default</c> turns it off. Every field can change
/// at any time; new sizes reallocate the buffers at the next frame.</para>
/// </remarks>
public struct ClusteredLighting
{
    /// <summary>The largest grid side (tiles or slices): 64.</summary>
    public const int MaxGridSide = 64;

    /// <summary>The most clusters in a grid: 32,768.</summary>
    public const int MaxClusters = 32_768;

    /// <summary>The largest <see cref="MaxLights"/>: 65,536 (4 MB of light data).</summary>
    public const int MaxLightCapacity = 65_536;

    /// <summary>The largest <see cref="MaxLightsPerCluster"/>: 1,024.</summary>
    public const int MaxPerClusterCapacity = 1_024;

    /// <summary>When clusters light the scene. Defaults to <see cref="ClusteredLightingMode.Auto"/>.</summary>
    public ClusteredLightingMode Mode;

    /// <summary>Screen tiles across, 1..64. Defaults to 16.</summary>
    public int TilesX;

    /// <summary>Screen tiles up, 1..64. Defaults to 9.</summary>
    public int TilesY;

    /// <summary>
    /// Depth slices, 1..64, logarithmic between the camera's near plane (at least 0.05 m) and its far plane. Defaults
    /// to 24. Together with the tiles at most <see cref="MaxClusters"/>.
    /// </summary>
    public int Slices;

    /// <summary>
    /// The most point and spot lights sent to the GPU per frame, 1..<see cref="MaxLightCapacity"/>: the strongest. Defaults
    /// to 1,024.
    /// </summary>
    public int MaxLights;

    /// <summary>
    /// The most lights one cluster lists, 1..<see cref="MaxPerClusterCapacity"/> (the strongest; a pixel loops over at most
    /// this many). Defaults to 128.
    /// </summary>
    public int MaxLightsPerCluster;

    /// <summary>
    /// Debug: tints every clustered surface by how many lights its cluster lists, from blue (none) through green and
    /// yellow to red at <see cref="HeatmapMaxLights"/>, white beyond. Off by default.
    /// </summary>
    public bool DebugHeatmap;

    /// <summary>The light count the heat map shows as red, 1..1024. Defaults to 32.</summary>
    public int HeatmapMaxLights;

    /// <summary>Creates the defaults: <see cref="ClusteredLightingMode.Auto"/>, a 16 × 9 × 24 grid, 1,024 lights, 128 per cluster, no heat map.</summary>
    public ClusteredLighting()
    {
        Mode = ClusteredLightingMode.Auto;
        TilesX = 16;
        TilesY = 9;
        Slices = 24;
        MaxLights = 1_024;
        MaxLightsPerCluster = 128;
        HeatmapMaxLights = 32;
    }

    /// <summary>The settings with every size clamped to its range (and the grid to <see cref="MaxClusters"/>, slices first).</summary>
    internal readonly ClusteredLighting Clamped()
    {
        var c = this;
        c.TilesX = Math.Clamp(c.TilesX, 1, MaxGridSide);
        c.TilesY = Math.Clamp(c.TilesY, 1, MaxGridSide);
        c.Slices = Math.Clamp(c.Slices, 1, MaxGridSide);
        while (c.TilesX * c.TilesY * c.Slices > MaxClusters && c.Slices > 1) c.Slices--;
        c.MaxLights = Math.Clamp(c.MaxLights, 1, MaxLightCapacity);
        c.MaxLightsPerCluster = Math.Clamp(c.MaxLightsPerCluster, 1, MaxPerClusterCapacity);
        c.HeatmapMaxLights = Math.Clamp(c.HeatmapMaxLights, 1, MaxPerClusterCapacity);
        return c;
    }
}

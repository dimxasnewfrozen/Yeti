using System.Numerics;
using Yeti;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Scatter;
using Yeti.Scenes;

namespace Wildwood.Client;

/// <summary>
/// The level's lighting beyond what <see cref="SceneSettings"/> covers: the mist (volumetric fog, whose sun shafts are
/// the light through the canopy), the distance haze, the shadows and the terrain's detail distance. On an entity in the
/// level; <see cref="LookSystem"/> applies it whenever it changes, so the Inspector edits it live.
/// </summary>
[SceneName("wildwood.look")]
public struct ForestLook : IComponent
{
    /// <summary>The mist: volumetric fog with the sun's shafts (native Vulkan and SDL3; the haze elsewhere).</summary>
    public VolumetricFog Mist;

    /// <summary>The distance haze (all backends): its colour and where it starts and ends (m).</summary>
    public Color HazeColor;

    /// <summary>Where the distance haze starts and ends (m).</summary>
    public float HazeStart, HazeEnd;

    /// <summary>The sun's shadows: distance, cascades, resolution, softness.</summary>
    public ShadowSettings Shadows;

    /// <summary>How far (in terrain chunk sizes) the terrain keeps its full detail.</summary>
    public float TerrainLodDistance;
}

/// <summary>
/// The third-person camera's tuning, on the camera entity in the level (with its <see cref="Camera3D"/>, sky and post
/// stack). <see cref="HuntCameraSystem"/> puts a rig on the hunter from these numbers.
/// </summary>
[SceneName("wildwood.hunt-camera")]
public struct HuntCamera : IComponent
{
    /// <summary>Distance behind the hunter (m), the look target's height over the feet, and the shoulder offset to the right.</summary>
    public float Distance, TargetHeight, Shoulder;

    /// <summary>The same while the bow is raised: closer, over the right shoulder.</summary>
    public float AimDistance, AimTargetHeight, AimShoulder;

    /// <summary>The field of view (degrees), normally and at a full draw.</summary>
    public float FieldOfView, AimFieldOfView;

    /// <summary>Mouse look speed (degrees per pixel), and how far (degrees) the view can look up and down.</summary>
    public float MouseSensitivity, LookUp, LookDown;

    /// <summary>The end shot: distance from the fallen creature and the orbit's speed (degrees per second).</summary>
    public float EndDistance, EndOrbitSpeed;
}

/// <summary>
/// Something a character holds on a bone of its model (the bow in the hunter's hand): the entity follows the bone each
/// frame, offset by <see cref="Offset"/> and turned by <see cref="Rotation"/> in the bone's space.
/// </summary>
[SceneName("wildwood.held-item")]
public struct HeldItem : IComponent
{
    /// <summary>The bone's name in the parent's model.</summary>
    public string? Bone;

    /// <summary>The offset in the bone's space (meters of the model, before the character's scale).</summary>
    public Vector3 Offset;

    /// <summary>The turn in the bone's space, as yaw, pitch and roll in degrees.</summary>
    public Vector3 Rotation;
}

/// <summary>
/// On the level's woods entity (with its <c>ScatterColliders</c>): the dressing that draws the forest. Point it at
/// another <see cref="ForestDressing"/> asset to dress the same level differently.
/// </summary>
[SceneName("wildwood.dressing")]
public struct Dressing : IComponent
{
    /// <summary>The dressing asset.</summary>
    public DataAsset<ForestDressing> Set;
}

/// <summary>
/// How the forest is drawn (<c>dressing.data.json</c>): one model per scatter prototype for the woods (the scatter set's
/// trees, rocks, stumps and logs, which have colliders), and the undergrowth's foliage layers placed by rules around the
/// camera (ferns, shrubs, the clearing's grass). Artists tune it in the Inspector; the game rebuilds the forest when it
/// changes. The foliage fields at the end are hooks for the later M24 foliage steps (translucency, wind).
/// </summary>
[DataAsset]
[SceneName("wildwood.forest-dressing")]
public sealed class ForestDressing
{
    /// <summary>The woods' prototypes, by the scatter set's prototype index.</summary>
    public WoodsKind[] Woods = [];

    /// <summary>The undergrowth's foliage layers.</summary>
    public UndergrowthKind[] Undergrowth = [];
}

/// <summary>One prototype of the woods' scatter set.</summary>
public struct WoodsKind
{
    /// <summary>The model (relative to the asset root).</summary>
    [AssetPath]
    public string? Model;

    /// <summary>Beyond this distance (m) it isn't drawn; it fades out over <see cref="FadeDistance"/> before that.</summary>
    public float DrawDistance, FadeDistance;

    /// <summary>Whether it casts shadows.</summary>
    public bool CastShadows;
}

/// <summary>One foliage layer of the undergrowth.</summary>
public struct UndergrowthKind
{
    /// <summary>A name for the layer's entity.</summary>
    public string? Name;

    /// <summary>The model (relative to the asset root), or null for the built-in grass clump.</summary>
    [AssetPath]
    public string? Model;

    /// <summary>The placement rules: density per m², slope and height limits, scale, yaw, lean, sinking.</summary>
    public ScatterBrushSettings Rules;

    /// <summary>The seed (another seed places the same density elsewhere).</summary>
    public uint Seed;

    /// <summary>The ring around the camera (m) and the fade at its edge (m).</summary>
    public float DrawDistance, FadeDistance;

    /// <summary>The tile size (m) of the placement grid.</summary>
    public float TileSize;

    /// <summary>A terrain texture layer whose weight multiplies the density, or -1 for none.</summary>
    public int TerrainLayer;

    /// <summary>Which bit of a <c>FoliageExclusion</c>'s mask clears this layer (paths clear ferns, not grass).</summary>
    public int ExclusionGroup;

    /// <summary>Whether it casts shadows.</summary>
    public bool CastShadows;

    /// <summary>How hard wind and passing characters bend it (1 grass, ~3 ferns, ~6 shrubs).</summary>
    public float Stiffness;

    /// <summary>The thinnest blade's width (m) for distance-aware blade width; 0 off.</summary>
    public float BladeWidth;

    /// <summary>How much the plants around shade the base, 0..1 (native Vulkan).</summary>
    public float RootOcclusion;

    /// <summary>The grass's colour (the built-in clump only).</summary>
    public Color Tint;

    /// <summary>Hook for the M24 foliage-shading step: how much sunlight shows through the leaves, 0..1 (not used yet).</summary>
    public float Translucency;

    /// <summary>Hook for the M24 wind step: how much the leaves flutter on top of the bend, 0..1 (not used yet).</summary>
    public float Flutter;
}

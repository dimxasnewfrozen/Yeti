using System.Numerics;

namespace Yeti.Graphics;

/// <summary>
/// Foliage settings, a resource added by <see cref="Client.ClientPlugin"/>: the wind, interaction, the
/// GPU budget and culling, and global density and distance scales for every <see cref="FoliageLayer"/>. Change them at
/// any time from the main thread.
/// </summary>
public sealed class FoliageSettings
{
    /// <summary>The most <see cref="FoliageInteractor"/>s (and their trails) that bend foliage in one frame: 32 (shader uniforms).</summary>
    public const int MaxInteractors = 32;

    /// <summary>The most <see cref="FoliageExclusion"/> circles a layer tests: 64 (shader uniforms).</summary>
    public const int MaxExclusions = 64;

    /// <summary>The Hi-Z pyramid's levels: 6, the first at a quarter of the camera's resolution.</summary>
    public const int HiZLevels = 6;

    /// <summary>The default <see cref="MaxGpuInstances"/>: 524,288 (about 38 MB of instance data).</summary>
    public const int DefaultGpuInstances = 524_288;

    /// <summary>The largest <see cref="MaxGpuInstances"/>: 1,800,000 (72 bytes an instance, inside Vulkan's guaranteed 128 MiB buffer).</summary>
    public const int MaxGpuInstanceLimit = 1_800_000;

    private int _maxGpuInstances = DefaultGpuInstances;
    private float _density = 1f, _distanceScale = 1f, _defaultDistance = 80f, _recovery = 1.5f, _windStrength = 0.12f, _minBladePixels = 1f;
    private int _cpuTiles = 64;
    private float _hizMinRadius = 1f;

    /// <summary>
    /// The GPU instance budget: room in the instance lists of every GPU layer's draws together, per camera. When the
    /// layers' estimates add up to more, each list gets its share and the rest is dropped. Capped by the quality tier
    /// (<see cref="RenderQuality.MaxGpuFoliageInstances"/>); 0 after the cap runs every layer on the CPU. Default
    /// <see cref="DefaultGpuInstances"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative or above <see cref="MaxGpuInstanceLimit"/>.</exception>
    public int MaxGpuInstances
    {
        get => _maxGpuInstances;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, MaxGpuInstanceLimit);
            _maxGpuInstances = value;
        }
    }

    /// <summary>
    /// Whether GPU layers also cull against last frame's depth (a Hi-Z pyramid built in compute per camera): hidden
    /// plants behind hills and houses aren't drawn. Needs the camera's depth as a texture (a camera with
    /// post-processing, a render target, or <see cref="WindowCamerasUsePostBuffer"/>). Default true.
    /// </summary>
    public bool HiZCulling { get; set; } = true;

    /// <summary>
    /// The smallest instance (bounding radius, meters, after its scale) the Hi-Z test is run for, 0..100. Testing tiny
    /// instances (grass) costs more than drawing the few it would hide; trees and rocks gain. Default 1.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..100.</exception>
    public float HiZMinRadius
    {
        get => _hizMinRadius;
        set
        {
            if (!(value >= 0f && value <= 100f)) throw new ArgumentOutOfRangeException(nameof(value), "HiZMinRadius must be in 0..100 meters.");
            _hizMinRadius = value;
        }
    }

    /// <summary>
    /// Whether a window camera without post-processing draws through a framebuffer whose depth is a texture while a GPU
    /// layer wants Hi-Z culling (the window's own depth can't be read). Default true.
    /// </summary>
    public bool WindowCamerasUsePostBuffer { get; set; } = true;

    /// <summary>
    /// The fewest pixels a foliage blade is drawn across (M24, distance-aware blade width), 0..8: an instance whose
    /// <see cref="FoliagePrototype.BladeWidth"/> would be thinner on screen widens across (at most 8 times) and keeps that
    /// fraction of its pixels, dithered, so distant grass keeps its coverage instead of shimmering between pixels. Applies
    /// on the native Vulkan backend to cameras with motion vectors, whose temporal anti-aliasing averages the dither,
    /// while <see cref="Lighting.AntiAliasCutouts"/> is on. 0 turns it off. Default 1.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..8.</exception>
    public float MinBladePixels
    {
        get => _minBladePixels;
        set
        {
            if (!(value >= 0f && value <= 8f)) throw new ArgumentOutOfRangeException(nameof(value), "MinBladePixels must be in 0..8.");
            _minBladePixels = value;
        }
    }

    /// <summary>Multiplies every layer's density, 0..4 (above 1 adds candidates). A quality knob for games; default 1.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..4.</exception>
    public float Density
    {
        get => _density;
        set
        {
            if (!(value >= 0f && value <= 4f)) throw new ArgumentOutOfRangeException(nameof(value), "Density must be in 0..4.");
            _density = value;
        }
    }

    /// <summary>Multiplies every layer's ring and its prototypes' draw distances, 0.1..4. Default 1.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0.1..4.</exception>
    public float DistanceScale
    {
        get => _distanceScale;
        set
        {
            if (!(value >= 0.1f && value <= 4f)) throw new ArgumentOutOfRangeException(nameof(value), "DistanceScale must be in 0.1..4.");
            _distanceScale = value;
        }
    }

    /// <summary>The ring radius (meters) of a layer with no <see cref="FoliageLayer.Distance"/> and a prototype without a draw distance. Default 80.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not positive.</exception>
    public float DefaultDistance
    {
        get => _defaultDistance;
        set
        {
            if (!(value > 0f)) throw new ArgumentOutOfRangeException(nameof(value), "DefaultDistance must be positive.");
            _defaultDistance = value;
        }
    }

    /// <summary>
    /// How many tiles the CPU path places per frame at most (the nearest first; the rest wait), 0 for no limit. Keeps a
    /// fast camera from stalling a frame. Default 64.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative.</exception>
    public int CpuTilesPerFrame
    {
        get => _cpuTiles;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _cpuTiles = value;
        }
    }

    /// <summary>The wind's direction on the XZ plane (normalized when used; zero means no wind). Default (1, 0.35).</summary>
    public Vector2 WindDirection { get; set; } = new(1f, 0.35f);

    /// <summary>How far the steady wind pushes the top of a stiffness-1 plant (meters). Default 0.12. 0 for no wind.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative.</exception>
    public float WindStrength
    {
        get => _windStrength;
        set
        {
            if (!(value >= 0f)) throw new ArgumentOutOfRangeException(nameof(value), "WindStrength can't be negative.");
            _windStrength = value;
        }
    }

    /// <summary>How often the wind's sway passes (Hz). Default 0.6.</summary>
    public float WindFrequency { get; set; } = 0.6f;

    /// <summary>The length of the sway's waves along the wind (meters). Default 9.</summary>
    public float WindWaveLength { get; set; } = 9f;

    /// <summary>How far gusts push on top of the steady wind (meters, at stiffness 1). Default 0.18.</summary>
    public float GustStrength { get; set; } = 0.18f;

    /// <summary>How often gusts pass (Hz). Default 0.12.</summary>
    public float GustFrequency { get; set; } = 0.12f;

    /// <summary>The length of a gust front along the wind (meters). Default 40.</summary>
    public float GustWaveLength { get; set; } = 40f;

    /// <summary>The largest bend wind and interaction together give a plant's top (meters, after its stiffness). Default 0.9.</summary>
    public float MaxBend { get; set; } = 0.9f;

    /// <summary>
    /// How long foliage takes to spring back after an interactor has passed (seconds), 0..30. Its trail keeps pushing,
    /// fading smoothly to nothing over this time. Default 1.5; 0 springs back at once.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..30.</exception>
    public float InteractionRecovery
    {
        get => _recovery;
        set
        {
            if (!(value >= 0f && value <= 30f)) throw new ArgumentOutOfRangeException(nameof(value), "InteractionRecovery must be in 0..30 seconds.");
            _recovery = value;
        }
    }

    /// <summary>What foliage did in the last frame, for stats overlays.</summary>
    public FoliageStats LastFrame { get; internal set; }
}

/// <summary>
/// What foliage did in the last frame (<see cref="FoliageSettings.LastFrame"/>). Nothing is read back from the GPU (D-076),
/// so GPU layers report their candidates and budget, not what survived culling.
/// </summary>
/// <param name="GpuAvailable">Whether GPU placement is available (compute on the device, a budget, kernels compiled).</param>
/// <param name="GpuLayers">Layers placed on the GPU.</param>
/// <param name="CpuLayers">Layers placed on the CPU.</param>
/// <param name="GpuCandidates">Candidates the GPU evaluated for the last camera (tiles × cells, before the rules).</param>
/// <param name="GpuCapacity">Room in the GPU instance lists (after the budget).</param>
/// <param name="CpuInstances">Instances the CPU path drew for the last camera (all levels together).</param>
/// <param name="CpuTiles">Tiles the CPU path holds.</param>
/// <param name="ComputePasses">Compute passes the previous frame recorded (Hi-Z, placement, arguments; every camera).</param>
public readonly record struct FoliageStats(bool GpuAvailable, int GpuLayers, int CpuLayers, long GpuCandidates, int GpuCapacity, int CpuInstances, int CpuTiles,
    int ComputePasses);
